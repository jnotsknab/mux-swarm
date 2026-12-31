"""One job = one `mux --acp` process: the same agent, tools and rules as the conversation, but its own process and its own
saved session. This file speaks that protocol; main.py decides what runs and keeps the list."""
import json
import os
import subprocess
import threading
import time
from pathlib import Path

import muxapp as m

MAX_OUTPUT = 200_000                                          # characters kept for the panel; the session has everything


class Run:
    def __init__(self, job_id, task, mux, changed):
        self.id, self.task, self.mux, self.changed = job_id, task, mux, changed
        self.parts, self.now, self.session, self.ask = [], "Starting", None, None
        self.stopping, self.proc = False, None
        self.lock, self.ids, self.asks = threading.Lock(), 0, 0
        self.prompt_id, self.log, self.cut = None, [], False
        self.finished = threading.Event()

    # -- what main.py calls ---------------------------------------------------------------------
    def stop(self):
        """End the turn the normal way, so that the session keeps what was done; then make sure the process is gone."""
        if self.stopping:
            return
        self.stopping = True
        if self.session and self.prompt_id:
            self.send({"method": "session/cancel", "params": {"sessionId": self.session}})
        threading.Thread(target=self._force, args=(8 if self.session else 0,), daemon=True).start()

    def _force(self, wait):
        if not self.finished.wait(wait) and self.proc:
            m.end_tree(self.proc.pid)

    def answer(self, ask_id, value):
        """value: a list of option numbers, the text, or None for no answer."""
        ask = self.ask
        if not ask or ask["id"] != ask_id:
            return
        self.ask, self.now = None, "Working"
        self.send({"id": ask["rpc"], "result": {"cancelled": True} if value is None else {"selected": value} if isinstance(value, list) else {"text": value}})
        self.changed(self)

    # -- the protocol ---------------------------------------------------------------------------
    def send(self, msg):
        with self.lock:
            try:
                self.proc.stdin.write(json.dumps({"jsonrpc": "2.0", **msg}) + "\n")
                self.proc.stdin.flush()
            except (OSError, ValueError):
                pass                                         # it ended: the reader below notices

    def call(self, method, **params):
        self.ids += 1
        self.send({"id": self.ids, "method": method, "params": params})
        return self.ids

    def wait_for(self, rid):
        """Read until the answer to rid. None when the process ended first."""
        for line in self.proc.stdout:
            try:
                msg = json.loads(line)
            except ValueError:
                continue
            if "method" not in msg:
                if msg.get("id") == rid:
                    if "error" in msg:
                        raise RuntimeError(msg["error"].get("message", "the job was refused"))
                    return msg.get("result") or {}
            elif msg["method"] == "session/update":
                self.update(msg["params"]["update"])
            elif msg["method"] == "_mux/ask_user":
                self.question(msg)
            elif "id" in msg:
                self.send({"id": msg["id"], "error": {"code": -32601, "message": "not supported"}})
        return None

    def question(self, msg):
        p = msg["params"]
        self.asks += 1
        self.ask = {"id": self.asks, "rpc": msg["id"], "kind": p["type"], "text": p["question"], "options": p["options"]}
        self.changed(self)

    def update(self, u):
        kind = u.get("sessionUpdate")
        if kind == "agent_message_chunk":
            if not self.parts or self.parts[-1]["kind"] != "text":
                self.parts.append({"kind": "text", "text": ""})
            self.parts[-1]["text"] += u["content"].get("text", "")
            self.now = "Writing"
        elif kind == "agent_thought_chunk":
            if self.now == "Thinking":
                return
            self.now = "Thinking"
        elif kind == "tool_call":
            title = u.get("title") or "Tool"
            self.parts.append({"kind": "tool", "id": u.get("toolCallId"), "text": title[:300], "state": "running"})
            self.now = title[:120]
        elif kind == "tool_call_update":
            part = next((x for x in reversed(self.parts) if x.get("id") == u.get("toolCallId")), None)
            if part and u.get("status") in ("completed", "failed"):
                part["state"] = u["status"]
                self.now = "Working"
        else:
            return
        self.trim()
        self.changed(self)

    def trim(self):
        size = sum(len(p["text"]) for p in self.parts)
        while size > MAX_OUTPUT and len(self.parts) > 1:
            size -= len(self.parts.pop(0)["text"])
            self.cut = True
        if size > MAX_OUTPUT:
            self.parts[0]["text"], self.cut = self.parts[0]["text"][-MAX_OUTPUT:], True

    def result(self):
        """The answer: what was written after the last tool call."""
        return self.parts[-1]["text"].strip() if self.parts and self.parts[-1]["kind"] == "text" else ""

    # -- the whole run --------------------------------------------------------------------------
    def run(self):
        """Returns (state, error)."""
        try:
            return self._run()
        except Exception as e:  # noqa: BLE001 - shown at the job
            return ("stopped", "") if self.stopping else ("failed", str(e))
        finally:
            self.finished.set()
            if self.stopping and self.proc:                  # the session was saved before the turn's answer came
                m.end_tree(self.proc.pid)

    def _run(self):
        # --serve 0: start arguments saved in the config must not open a second server. MUX_JOB: this app runs no jobs inside a job.
        self.proc = m.popen([*self.mux["command"], "--serve", "0", "--acp"], cwd=self.mux["cwd"], env={**os.environ, "MUX_JOB": "1"}, stdin=subprocess.PIPE,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace")
        errors = threading.Thread(target=self._errors, daemon=True)
        errors.start()
        slow = threading.Timer(120, lambda: self.session or m.end_tree(self.proc.pid))
        slow.daemon = True
        slow.start()
        self.wait_for(self.call("initialize", protocolVersion=1, clientCapabilities={"_meta": {"mux": {"askUser": True}}}))
        new = self.wait_for(self.call("session/new", cwd=self.mux["cwd"], mcpServers=[]))
        slow.cancel()
        end = None
        if new and not self.stopping:
            self.session, self.now = new["sessionId"], "Thinking"
            self.changed(self)
            self.prompt_id = self.call("session/prompt", sessionId=self.session, prompt=[{"type": "text", "text": self.task}])
            if self.stopping:                                # asked for in this moment: stop() may have missed the prompt
                self.send({"method": "session/cancel", "params": {"sessionId": self.session}})
            end = self.wait_for(self.prompt_id)
        if self.stopping:
            return "stopped", ""
        if end is None:
            errors.join(2)
            return "failed", self.last_error() or ("The job's process ended unexpectedly." if new else "Mux could not start for this job.")
        mux = end.get("_meta", {}).get("mux", {})
        if end.get("stopReason") == "cancelled" or mux.get("outcome") == "interrupted":
            return "stopped", ""
        if mux.get("outcome") in ("failed", "timeout"):
            return "failed", " ".join(str(mux.get("error") or "The turn did not finish.").split())[:600]
        return "done", ""

    def _errors(self):
        for line in self.proc.stderr:
            self.log = [*self.log[-30:], line.rstrip()]

    def last_error(self):
        said = [x.split("error:", 1)[1].strip() for x in self.log if "error:" in x]
        return (said or self.log or [""])[-1][:600]

    def saved(self):
        return bool(self.session and (Path(self.mux["sessions"]) / self.session / "agent_session.json").is_file())

    def close(self):
        """The turn is over and saved; Mux takes some seconds more to end its own programs."""
        if not self.proc:
            return
        try:
            self.proc.stdin.close()                          # the normal way out: the session is closed and the process ends
        except OSError:
            pass
        try:
            self.proc.wait(10)
        except subprocess.TimeoutExpired:
            m.end_tree(self.proc.pid)
