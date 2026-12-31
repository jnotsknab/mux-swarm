"""Jobs: tasks in plain words that the agent does in the background. The list is one file in the app's data folder, so the web
page, the terminal and a second Mux window see the same jobs. Exactly one process, the owner, runs them."""
import threading
import time

import muxapp as m
from runner import Run

ACTIVE, FINISHED = ("running", "asks"), ("done", "failed", "stopped", "interrupted")
WORDS = {"waiting": "Waiting", "running": "Running", "asks": "Needs you", "done": "Done", "failed": "Failed", "stopped": "Stopped", "interrupted": "Interrupted"}
COLORS = {"running": "accent", "asks": "warning", "done": "success", "failed": "error", "interrupted": "warning"}
MUX = (m._first.get("params") or {}).get("mux")               # how to start another Mux; missing in a sandbox or an older Mux
INSIDE = bool(m.os.environ.get("MUX_JOB"))                    # this Mux is itself a job: it shows the list and runs nothing
MAX_JOBS, MAX_TASK = 200, 20_000
lock, wake, runs, owner = threading.RLock(), threading.Event(), {}, []
shown = {"job": None, "message": "", "rev": 0, "picked": {}}                # the terminal view


# -- the list --------------------------------------------------------------------------------------
def read():
    f = m.DATA / "jobs.json"
    state = m.load("jobs.json", None)
    if state is None and f.exists() and f.stat().st_size:
        f.replace(m.DATA / f"jobs-unreadable-{int(time.time())}.json")
    return state or {"next": 1, "limit": 1, "jobs": []}


def snapshot():
    with lock, m.exclusive():
        return read()


def change(fn):
    """One change to the list; fn gets it and may refuse by raising."""
    with lock, m.exclusive():
        state = read()
        result = fn(state)
        m.save("jobs.json", state)
        shown["mine"] = (m.DATA / "jobs.json").stat().st_mtime_ns
    tell(state)
    wake.set()
    return result


def find(state, job_id):
    job = next((j for j in state["jobs"] if str(j["id"]) == str(job_id)), None)
    if job is None:
        raise ValueError(f"there is no job {job_id}")
    return job


def for_page(state):
    return {**state, "now": time.time(), "ready": bool(MUX)}


def tell(state):
    m.emit("changed", for_page(state))
    asks, busy = (sum(j["state"] == s for j in state["jobs"]) for s in ("asks", "running"))
    text = f"{asks} job{'s' * (asks != 1)} need{'s' * (asks == 1)} you" if asks else f"{busy} job{'s' * (busy != 1)} running" if busy else ""
    m.send({"method": "footer/set", "params": {"id": "jobs", "text": text}})
    publish(state)


def add(task, by="you"):
    task = str(task or "").strip()
    if not task:
        raise ValueError("write what the job should do")
    if task[0] in "/!":
        raise ValueError("a job is a task in plain words; it cannot start with / or !")
    if len(task) > MAX_TASK:
        raise ValueError(f"the task is longer than {MAX_TASK} characters; put it into a file and name the file")
    if INSIDE:
        raise ValueError("a job cannot queue other jobs")
    if not MUX:
        raise ValueError("Jobs cannot start Mux here: this app runs in a sandbox, or Mux is too old for it")

    def fn(state):
        if len(state["jobs"]) >= MAX_JOBS:
            old = next((j for j in state["jobs"] if j["state"] in FINISHED), None)
            if old is None:
                raise ValueError(f"there are already {MAX_JOBS} jobs waiting")
            drop(state, [old])
        job = {"id": state["next"], "task": task, "title": task.splitlines()[0][:120], "by": by, "state": "waiting", "added": time.time()}
        state["next"] += 1
        state["jobs"].append(job)
        return job
    return change(fn)


def drop(state, gone):
    ids = [j["id"] for j in gone]
    state["jobs"] = [j for j in state["jobs"] if j["id"] not in ids]
    for i in ids:
        (m.DATA / f"output-{i}.json").unlink(missing_ok=True)


def stop(job_id):
    def fn(state):
        job = find(state, job_id)
        if job["state"] == "waiting":
            job.update(state="stopped", ended=time.time())
        elif job["state"] in ACTIVE:
            job["stop"] = True                               # the owner does it
        return job
    return change(fn)


def answer(job_id, ask_id, value):
    def fn(state):
        job = find(state, job_id)
        ask = job.get("ask")
        if job["state"] != "asks" or not ask or ask["id"] != ask_id:
            raise ValueError("this question is no longer open")
        if isinstance(value, list):
            if not value or any(type(i) is not int or not 0 <= i < len(ask["options"]) for i in value) or (len(value) > 1 and ask["kind"] != "multi_select"):
                raise ValueError("choose one of the answers")
        elif value is not None and (not isinstance(value, str) or not value.strip()):
            raise ValueError("write an answer")
        job["reply"] = {"ask": ask_id, "value": value}
        return job
    return change(fn)


def remove(job_id):
    def fn(state):
        job = find(state, job_id)
        if job["state"] in ACTIVE:
            raise ValueError("stop the job first")
        drop(state, [job])
    change(fn)


def clear():
    change(lambda state: drop(state, [j for j in state["jobs"] if j["state"] in FINISHED]))


def again(job_id):
    return add(find(snapshot(), job_id)["task"])


def limit(n):
    if n not in (1, 2, 3):
        raise ValueError("1, 2 or 3 jobs at once")
    change(lambda state: state.update(limit=n))


def output(job_id):
    return m.load(f"output-{int(job_id)}.json", {"parts": [], "cut": False})


# -- running them (the owner only) -----------------------------------------------------------------
def own():
    """True in the one process that runs the jobs. The system lets go of the lock when that process ends in any way."""
    if owner:
        return True
    f = open(m.DATA / "owner.lock", "a+b")
    try:
        if m.WINDOWS:
            import msvcrt
            f.seek(0)
            msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        f.close()
        return False
    owner.append(f)
    interrupt()                                               # what an earlier owner left running ended with it
    return True


def interrupt():
    if any(j["state"] in ACTIVE for j in snapshot()["jobs"]):
        def fn(state):
            for j in state["jobs"]:
                if j["state"] in ACTIVE:
                    run = runs.get(j["id"])
                    end(j, "interrupted", "Mux or this app was closed or restarted while the job ran. What it had done until then stays done.")
                    j["saved"] = bool(run and run.saved())
        change(fn)


def end(job, state, error=""):
    job.update(state=state, ended=time.time(), error=error)
    for k in ("ask", "reply", "stop", "now"):
        job.pop(k, None)


def progress(run):
    run.dirty = True
    if run.ask != getattr(run, "told", None):                 # a question is shown at once, the rest twice a second
        flush(run)


def flush(run):
    with lock:
        run.dirty, ask = False, run.ask
        news = ask and ask != getattr(run, "told", None)
        run.told = ask
        m.save(f"output-{run.id}.json", {"parts": run.parts, "cut": run.cut})

        def fn(state):
            job = find(state, run.id)
            if job["state"] not in ACTIVE:
                return
            job.update(state="asks" if ask else "running", now=run.now, session=run.session)
            job.pop("ask", None)
            if ask:
                job["ask"] = {k: ask[k] for k in ("id", "kind", "text", "options")}
            return job
        job = change(fn)
    if news and job:
        m.request("ui/toast", text=f"Job {run.id} needs you: {ask['text'][:160]}")


def work(run):
    state, error = run.run()
    if closing.is_set():
        return run.close()
    with lock:
        m.save(f"output-{run.id}.json", {"parts": run.parts, "cut": run.cut})

        def fn(s):
            job = find(s, run.id)
            end(job, state, error)
            job.update(session=run.session, saved=run.saved(), result=run.result()[:20_000])
            return job
        job = change(fn)
    if state in ("done", "failed"):
        m.request("ui/toast", text=f"Job {run.id} {'is done' if state == 'done' else 'failed'}: {job['title'][:120]}")
    run.close()
    runs.pop(run.id, None)                                    # only now may the next one start
    wake.set()


closing = threading.Event()


def step(started):
    """Pass on what the user asked for, then start what may start. Returns when the last job was started."""
    state = snapshot()
    for job in state["jobs"]:
        run = runs.get(job["id"])
        if run and job.get("stop"):
            run.stop()
        elif run and job.get("reply"):
            reply = job["reply"]
            change(lambda s: find(s, job["id"]).pop("reply", None))
            run.answer(reply["ask"], reply["value"])
        if run and getattr(run, "dirty", False) and not run.finished.is_set():
            flush(run)
    waiting = next((j for j in state["jobs"] if j["state"] == "waiting"), None)
    if not waiting or not MUX or len(runs) >= state["limit"] or time.time() - started < 2:      # two Mux starting at once get in each other's way
        return started

    def take(s):
        job = find(s, waiting["id"])
        if job["state"] != "waiting":
            return None
        job.update(state="running", started=time.time(), now="Starting")
        return job
    job = change(take)
    if job:
        run = runs[job["id"]] = Run(job["id"], job["task"], MUX, progress)
        threading.Thread(target=work, args=(run,), daemon=True).start()
    return time.time()


def loop():
    started = 0.0
    while not closing.is_set():
        wake.wait(0.5)
        wake.clear()
        try:
            if own():
                started = step(started)
        except Exception as e:  # noqa: BLE001 - a busy file: the next round tries again
            print(f"jobs: {e}", file=m.sys.stderr, flush=True)
            time.sleep(0.5)


# -- the terminal ----------------------------------------------------------------------------------
def clock(job):
    s = int((job.get("ended") or time.time()) - job["started"]) if job.get("started") else 0
    return "" if not job.get("started") else f"{s}s" if s < 60 else f"{s // 60}m {s % 60:02}s"


def view(state):
    jobs = list(reversed(state["jobs"]))
    job = next((j for j in jobs if j["id"] == shown["job"]), None)
    rows = [m.text("New task for the background, in plain words:", "muted"), {"type": "input", "key": f"add_{shown['rev']}", "placeholder": "what should be done?"},
            m.box(m.button("clear", "Clear finished", "c"), m.button("limit", f"At once: {state['limit']}", "n"), row=True)]
    if shown["message"]:
        rows.append(m.text(shown["message"], "warning"))
    if not jobs:
        return m.box(*rows, m.text("No jobs yet.", "muted"))
    rows.append({"type": "list", "key": "jobs", "selected": str(shown["job"]), "items": [
        {"value": str(j["id"]), "label": f"{j['id']}  {WORDS[j['state']]}  {j['title'][:90]}", "detail": clock(j)} for j in jobs]})
    if not job:
        return m.box(*rows, m.text("Choose a job with Enter.", "muted"))
    rows.append(m.text(f"{WORDS[job['state']]}  {clock(job)}  {job.get('now', '')}", COLORS.get(job["state"], "muted"), True))
    rows.append(m.text(job["task"][:600], "muted"))
    for p in output(job["id"])["parts"][-8:]:
        rows.append(m.text(f"{'x' if p['state'] == 'failed' else '-'} {p['text']}", "muted") if p["kind"] == "tool" else {"type": "markdown", "text": p["text"][-3000:]})
    if job.get("error"):
        rows.append(m.text(job["error"], "error"))
    ask = job.get("ask")
    if ask:
        rows.append(m.text(ask["text"], "warning", True))
        for i, o in enumerate(ask["options"][:9]):
            on = "[x] " if i in shown["picked"].get((job["id"], ask["id"]), []) else "[ ] "
            rows.append(m.button(f"pick_{ask['id']}_{i}", (on if ask["kind"] == "multi_select" else "") + o[:100], str(i + 1)))
        if ask["kind"] == "multi_select":
            rows.append(m.button(f"send_{ask['id']}", "Send the choice", "y"))
        rows += [{"type": "input", "key": f"reply_{ask['id']}", "placeholder": "or your own answer" if ask["options"] else "your answer"}, m.button(f"skip_{ask['id']}", "No answer", "f")]
    rows.append(m.button("stop", "Stop", "s") if job["state"] in ("waiting", *ACTIVE) else m.box(m.button("again", "Run again", "r"), m.button("remove", "Remove", "d"), row=True))
    if job.get("saved"):
        rows.append(m.text(f"Session: /resume {job['session']}", "muted"))
    return m.box(*rows)


def publish(state=None):
    if getattr(m.terminal, "open", False):
        m.terminal("Jobs", view(state or snapshot()))


def ui_event(p):
    k, value = str(p.get("key") or ""), p.get("value") or ""
    if p["type"] == "close":
        m.terminal.open = False
        return
    shown["message"] = ""
    try:
        word, _, rest = k.partition("_")
        if k == "jobs":
            shown["job"] = int(value)
        elif word == "add":
            shown["job"] = add(value)["id"]
            shown["rev"] += 1
        elif word == "pick":
            ask, i = map(int, rest.split("_"))
            if (find(snapshot(), shown["job"]).get("ask") or {}).get("kind") == "multi_select":
                picked = shown["picked"].setdefault((shown["job"], ask), [])
                picked.remove(i) if i in picked else picked.append(i)
            else:
                answer(shown["job"], ask, [i])
        elif word == "send":
            answer(shown["job"], int(rest), sorted(shown["picked"].get((shown["job"], int(rest)), [])))
        elif word == "reply":
            answer(shown["job"], int(rest), value)
        elif word == "skip":
            answer(shown["job"], int(rest), None)
        elif k == "limit":
            limit(snapshot()["limit"] % 3 + 1)
        elif k == "clear":
            clear()
        elif k in ("stop", "again", "remove"):
            r = {"stop": stop, "again": again, "remove": remove}[k](shown["job"])
            shown["job"] = r["id"] if r else None
    except Exception as e:  # noqa: BLE001 - shown in the view
        shown["message"] = str(e)
    publish()


# -- the page, the command and the agent -----------------------------------------------------------
def call(p):
    a = p.get("params") or {}
    fn = {"list": lambda: None, "add": lambda: add(a.get("task")), "stop": lambda: stop(a["id"]), "again": lambda: again(a["id"]),
          "answer": lambda: answer(a["id"], a["ask"], a.get("value")), "remove": lambda: remove(a["id"]), "clear": clear,
          "limit": lambda: limit(a["n"])}
    if p["method"] == "output":
        return output(a["id"])
    if p["method"] not in fn:
        raise ValueError(f"unknown method {p['method']}")
    fn[p["method"]]()
    return for_page(snapshot())


def command(p):
    word, _, rest = str(p.get("args") or "").strip().partition(" ")
    if word == "add":
        return {"output": f"Queued as job {add(rest)['id']}."}
    if word == "stop":
        return {"output": f"Job {stop(rest.strip())['id']} is being stopped."}
    if word == "clear":
        clear()
        return {"output": "Finished jobs removed from the list. Their sessions stay."}
    if word:
        raise ValueError("use /jobs, /jobs add <task>, /jobs stop <number> or /jobs clear")
    m.terminal.open = False
    m.terminal("Jobs", view(snapshot()))


def tool(p):
    a = p.get("arguments") or {}
    if p["name"] == "add":
        return {"content": f"Queued as job {add(a.get('task'), 'agent')['id']}. The user follows it in Jobs."}
    state = snapshot()
    if p["name"] == "list":
        return {"content": "\n".join(f"{j['id']}  [{WORDS[j['state']]}]  {j['title']}" for j in state["jobs"]) or "there are no jobs"}
    j = find(state, a.get("id"))
    return {"content": "\n\n".join(x for x in (f"Job {j['id']}: {WORDS[j['state']]}", j["task"], j.get("error"), j.get("result")) if x)}


def start(_):
    m.contain()                                               # first: on Linux it forks, and that copy must not hold the owner's lock
    if not INSIDE:
        threading.Thread(target=loop, daemon=True).start()


def changed():
    if (m.DATA / "jobs.json").stat().st_mtime_ns == shown.get("mine"):
        return                                                # our own change was told already
    tell(snapshot())
    wake.set()


m.watch(m.DATA / "jobs.json", changed)
m.serve({"initialize": start, "app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event})

# Mux closed the pipe: let the running sessions be saved in the moment that is left, and say what happened.
closing.set()
if owner:
    for r in list(runs.values()):
        r.stop()
    end_by = time.time() + 1.2
    for r in list(runs.values()):
        r.finished.wait(max(0, end_by - time.time()))
    interrupt()
