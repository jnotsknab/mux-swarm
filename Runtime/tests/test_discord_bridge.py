"""Discord bridge: protocol handling, prompt relay, rendering, access and the live /ws link (fake Mux)."""
from __future__ import annotations

import threading
import time

import discord_bridge as db
from fake_mux import FakeMux

CUSTOM = "\u270e enter custom\u2026"
CANCEL = "\u2717 cancel (Esc)"


# --- protocol / turn handling ---------------------------------------------------------------------------------------

def test_answer_streams_then_flushes_on_turn_end():
    s = db.MuxSession()
    s.on_event({"type": "stream", "text": "Hello "})
    s.on_event({"type": "stream", "text": "**world**"})
    assert [o.text for o in s.on_event({"type": "agent_turn_end"})] == ["Hello **world**"]
    assert not s.turn_active


def test_reasoning_dropped_and_sub_agents_labelled():
    s = db.MuxSession()
    s.on_event({"type": "stream", "text": "thinking", "reasoning": True})
    s.on_event({"type": "stream", "text": "lead", "agent": "Orchestrator"})
    assert [o.text for o in s.on_event({"type": "stream", "text": "found", "agent": "WebAgent"})] == ["lead"]
    assert s.on_event({"type": "turn_complete"})[0].text == "**WebAgent:** found"


def test_idle_flush():
    s = db.MuxSession()
    s.on_event({"type": "stream", "text": "partial"}, now=50.0)
    assert not s.idle_flush_due(51.0) and s.idle_flush_due(50.0 + db.FLUSH_IDLE_SECONDS)


# --- prompts --------------------------------------------------------------------------------------------------------

def test_select_buttons_with_bailout():
    s = db.MuxSession()
    s.on_event({"type": "stream", "text": "Plan ready."})
    out = s.on_event({"type": "select_request", "prompt": "Proceed?", "choices": ["Yes, go", "Not yet", CUSTOM, CANCEL], "bailout": True})
    assert out[0].text == "Plan ready."
    assert out[1].buttons == [("Yes, go", "1"), ("Not yet", "2"), ("Type my own", "custom"), ("Cancel", "cancel")]
    assert s.answer_for_button("2") == "2" and s.pending is None
    assert s.answer_for_button("1") is None


def test_custom_cancel_confirm_input_secret():
    s = db.MuxSession()
    s.on_event({"type": "select_request", "prompt": "Pick", "choices": ["A", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_button("custom") is None and s.answer_for_text("my way") == "=my way"
    s.on_event({"type": "select_request", "prompt": "Pick", "choices": ["A", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_button("cancel") == "cancel"
    out = s.on_event({"type": "confirm_request", "prompt": "Delete?", "default": False})
    assert out[0].buttons == [("Yes", "y"), ("No", "n")]
    assert s.answer_for_text("you must NOT delete it") == "you must NOT delete it"   # never turned into a yes
    s.on_event({"type": "input_request", "prompt": "Name?"})
    assert s.answer_for_text("Sam") == "Sam"
    out = s.on_event({"type": "input_request", "prompt": "Key", "secret": True})
    assert "can't be entered over Discord" in out[0].text and s.answer_for_text("sk-1") == ""


def test_many_choices_and_multiselect_become_numbered_lists():
    s = db.MuxSession()
    out = s.on_event({"type": "select_request", "prompt": "Pick", "choices": [f"opt{i}" for i in range(30)]})
    assert out[0].buttons == [] and "30. opt29" in out[0].text
    assert s.answer_for_text("12") == "12"
    out = s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b", "c", CUSTOM, CANCEL], "bailout": True})
    assert "2. b" in out[0].text and s.answer_for_text("1, 3") == "1,3"


# --- command surface: console notices, main menu, quick menu ----------------------------------------------------------

def test_command_answer_notices_are_relayed():
    s = db.MuxSession()
    s.sent("/status", plain=False)
    assert s.on_event({"type": "table", "title": "Status", "rows": [{"key": "Agent", "value": "MuxAgent"}]}) == []
    s.on_event({"type": "warning", "message": "[bold]careful[/]"})
    out = s.on_event({"type": "prompt", "message": "> "})
    assert [o.text for o in out] == ["**Status**\n```\nAgent  MuxAgent\n```\n⚠️ careful"]


def test_notices_not_asked_for_are_not_relayed():
    s = db.MuxSession()
    s.on_event({"type": "success", "message": "Bridge started"})            # nobody here sent anything
    assert s.on_event({"type": "prompt", "message": "> "}) == []
    s.sent("hi", plain=True)
    s.on_event({"type": "agent_turn_start", "agent": "MuxAgent"})
    s.on_event({"type": "stream", "text": "hello"})
    assert [o.text for o in s.on_event({"type": "agent_turn_end"})] == ["hello"]
    s.on_event({"type": "debug", "message": "[AGENT SESSION] Saved to C:/x"})  # turn bookkeeping stays out of chat
    assert s.on_event({"type": "prompt", "message": "> "}) == []


def test_plain_text_at_main_menu_offers_to_start_an_agent_with_it():
    s = db.MuxSession()
    s.sent("hello there", plain=True)
    s.on_event({"type": "debug", "message": "This is the main menu - text here isn't sent to an agent."})
    out = s.on_event({"type": "prompt", "message": "> "})
    assert len(out) == 1 and "main menu" in out[0].text
    assert out[0].buttons[0] == ("Start agent with this message", "cmd:1")
    assert s.answer_for_button("cmd:1") == "/agent"
    s.sent("/agent", plain=False)
    s.on_event({"type": "banner", "title": "AGENTIC CHAT INTERFACE"})
    out = s.on_event({"type": "prompt", "message": "> "})
    assert [o.mux for o in out] == ["hello there"]                        # the stashed message follows /agent; the banner is chrome


def test_quick_menu_by_button_or_number():
    s = db.MuxSession()
    item = s.menu_message("What now?", db.QUICK_MENU)
    assert [b[1] for b in item.buttons] == ["cmd:1", "cmd:2", "cmd:3", "cmd:4", "cmd:5"]
    assert s.answer_for_text("3") == "/status" and s.menu == []
    assert s.answer_for_text("3") is None                                 # the menu is one-shot
    s.menu_message("What now?", db.QUICK_MENU)
    assert s.answer_for_button("cmd:9") is None and s.answer_for_button("cmd:2") == "/resume"


def test_command_run_after_ending_the_session_is_relayed():
    s = db.MuxSession()
    s.sent("y", plain=False)                                   # "/status only runs at the main menu. End session?"
    assert s.on_event({"type": "prompt", "message": "> "}, now=10.0) == []      # the session ended
    s.on_event({"type": "panel", "title": "Mux-Swarm Status", "content": "Selected lead MuxAgent"}, now=10.2)
    assert [o.text for o in s.on_event({"type": "prompt", "message": "> "}, now=10.3)] == \
        ["**Mux-Swarm Status**\nSelected lead MuxAgent"]
    s.on_event({"type": "info", "message": "later, unrelated"}, now=20.0)
    assert s.take_idle() == []


def test_help_body_keeps_its_columns():
    s = db.MuxSession()
    s.sent("/help", plain=False)
    s.on_event({"type": "body", "message": "Slash Commands\r\n  /agent   Start"})
    assert s.on_event({"type": "prompt", "message": "> "})[0].text.startswith("```\nSlash Commands")


# --- attachments ----------------------------------------------------------------------------------------------------

def test_upload_matches_the_web_app_contract(monkeypatch):
    seen = {}

    class Resp:
        status_code = 200
        def json(self):
            return {"filename": "C:/sandbox/uploads/20261029_x.png", "name": "20261029_x.png"}

    def fake_post(url, params=None, headers=None, files=None, timeout=None):
        seen.update(url=url, params=params, headers=headers, files=files)
        return Resp()

    monkeypatch.setattr(db.requests, "post", fake_post)
    path = db.upload_to_mux("ws://127.0.0.1:6723/ws?replay=0", "t0k", "shot.png", b"\x89PNG")
    assert path == "C:/sandbox/uploads/20261029_x.png"
    assert seen["url"] == "http://127.0.0.1:6723/api/upload" and seen["params"] == {"dir": "uploads"}
    assert seen["headers"] == {"Authorization": "Bearer t0k"} and seen["files"] == {"file": ("shot.png", b"\x89PNG")}
    assert db.with_file_refs([path], "what is this?") == "[file: C:/sandbox/uploads/20261029_x.png]\nwhat is this?"


def test_upload_errors_and_size_limit(monkeypatch):
    class Resp:
        status_code = 500
        def json(self):
            return {"error": "Sandbox not configured"}

    monkeypatch.setattr(db.requests, "post", lambda *a, **k: Resp())
    for name, data, msg in (("a.png", b"x", "Sandbox not configured"), ("b.bin", b"x" * (db.MAX_UPLOAD_BYTES + 1), "too large")):
        try:
            db.upload_to_mux("wss://h/ws", None, name, data)
            raise AssertionError("expected failure")
        except ValueError as e:
            assert msg in str(e)
    assert db.http_base("wss://h:1/ws") == "https://h:1"


# --- rendering ------------------------------------------------------------------------------------------------------

def test_link_labels_and_bracketed_words_survive():
    assert db.render_discord("see [docs](https://x.y) and [note] [bold]b[/]") == "see [docs](https://x.y) and [note] b"


def test_render_tables_headings_and_markup():
    md = "#### Deep\n| A | B |\n|---|---|\n| x | yy |\n[bold]hi[/] \x1b[31mred\x1b[0m"
    assert db.render_discord(md) == "### Deep\n```\nA  B\n-  --\nx  yy\n```\nhi red"


def test_render_keeps_code_and_closes_unclosed_fence():
    assert db.render_discord("```py\n| not | a table |\n|---|---|\n") == "```py\n| not | a table |\n|---|---|\n```"


def test_chunks_respect_limit_and_reopen_code_blocks():
    code = "\n".join("x" * 70 for _ in range(100))
    chunks = db.chunk_discord(db.render_discord("intro\n```js\n" + code + "\n```\nend"))
    assert len(chunks) > 2
    for c in chunks:
        assert len(c) <= db.DISCORD_LIMIT
        assert c.count("```") % 2 == 0                    # every message has balanced fences
    assert chunks[1].startswith("```js")                  # the language survives the split


def test_chunks_long_line():
    assert all(len(c) <= db.DISCORD_LIMIT for c in db.chunk_discord("word " * 2000))


# --- access ---------------------------------------------------------------------------------------------------------

def test_access_pairing(tmp_path):
    state = str(tmp_path / "s.json")
    a = db.Access(set(), allow_all=False, state_path=state)
    assert not a.is_allowed(1) and not a.try_pair(1, "nope")
    assert a.try_pair(1, a.pair_code) and a.is_allowed(1)
    assert db.Access(set(), allow_all=False, state_path=state).is_allowed(1)
    assert db.Access(set(), allow_all=True, state_path=str(tmp_path / "t.json")).is_allowed(99)


# --- live link against a fake Mux -----------------------------------------------------------------------------------

def test_link_auth_replay_and_prompt_round_trip():
    s = db.MuxSession()
    outgoing: list = []
    asked = threading.Event()

    def on_event(ev):
        outgoing.extend(s.on_event(ev))
        if ev.get("type") == "confirm_request":
            asked.set()

    with FakeMux(token="t0k", replay=[{"type": "stream", "text": "OLD"}]) as mux:
        link = db.MuxLink(mux.url, "t0k", on_event)
        link.start()
        assert link.connected.wait(5)
        mux.wait_connected()
        assert mux.connections[-1]["authorized"] and mux.connections[-1]["params"]["replay"] == "0"
        mux.send("confirm_request", prompt="Ship it?", default=True)
        assert asked.wait(5)
        assert all("OLD" not in o.text for o in outgoing)
        assert link.send(s.answer_for_button("y"))
        assert mux.next_line() == "y"
        link.stop()


def test_link_reconnects():
    with FakeMux() as mux:
        link = db.MuxLink(mux.url, None, lambda ev: None)
        link.start()
        assert link.connected.wait(5)
        with link._lock:
            link._ws.close()
        deadline = time.time() + 10
        while time.time() < deadline and len(mux.connections) < 2:
            time.sleep(0.1)
        assert len(mux.connections) >= 2
        link.stop()


def test_multiselect_numbers_plus_text_keep_both():
    s = db.MuxSession()
    s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b", "c", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_text("1,3 and also d") == "1,3,=and also d"
    s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_text("2") == "2"                        # plain numbers unchanged
    s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_text("just text") == "=just text"       # plain text unchanged
    s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b"]})
    assert s.answer_for_text("1 extra") == "1"                  # no bailout: no custom form (as before)
    s.on_event({"type": "multiselect_request", "prompt": "Which", "choices": ["a", "b", "c", CUSTOM, CANCEL], "bailout": True})
    assert s.answer_for_text("1, 3") == "1,3"                   # spaced numbers are still just numbers


# --- session chrome / settings --------------------------------------------------------------------------------------

def test_session_chrome_is_hidden_and_verbose_shows_it():
    chrome = [{"type": "success", "message": "Loaded session: 2026-10-29_01-26-07"},
              {"type": "banner", "title": "AGENTIC CHAT INTERFACE"},
              {"type": "debug", "message": "Type /qc to exit, /compact to compress context. Press [Esc] to cancel the current turn."},
              {"type": "success", "message": "MuxAgent has 50 tools available"},
              {"type": "debug", "message": "[Hook:phone-notify:stderr] DISCORD_WEBHOOK_URL is not set; notifications disabled"}]
    s = db.MuxSession()
    s.sent("/resume", plain=False)
    for ev in chrome:
        s.on_event(ev)
    assert s.on_event({"type": "prompt", "message": "> "}) == []
    assert s.apply_setting("set:verbose") == "Chat output is now verbose." and s.verbose
    s.sent("/resume", plain=False)
    for ev in chrome:
        s.on_event(ev)
    out = s.on_event({"type": "prompt", "message": "> "})
    assert len(out) == 1 and "50 tools" in out[0].text
    assert s.apply_setting("nonsense") is None and s.verbose


def test_answering_a_question_mid_turn_keeps_turn_bookkeeping_out():
    s = db.MuxSession()
    s.sent("try ask user", plain=True)
    s.on_event({"type": "agent_turn_start", "agent": "MuxAgent"})
    s.on_event({"type": "confirm_request", "prompt": "Ok?", "default": False})
    s.sent("y", plain=False)                                     # the answer goes out while the turn runs
    s.on_event({"type": "stream", "text": "done"})
    s.on_event({"type": "agent_turn_end"})
    s.on_event({"type": "debug", "message": "[AGENT SESSION] Saved to C:/x/Sessions/1"})
    s.on_event({"type": "debug", "message": "Total Tokens: 123,070 - Cached Tokens: 122,384"})
    assert s.on_event({"type": "prompt", "message": "> "}) == [] and s.take_idle() == []
    s.sent("/status", plain=False)                                 # a real command still answers
    s.on_event({"type": "panel", "title": "Mux-Swarm Status", "content": "lead MuxAgent"})
    assert "lead MuxAgent" in s.on_event({"type": "prompt", "message": "> "})[0].text


def test_state_file_keeps_pairing_and_settings(tmp_path):
    path = str(tmp_path / "state.json")
    db.update_state(path, verbose=True)
    db.update_state(path, paired=[1])
    assert db.read_state(path) == {"verbose": True, "paired": [1]}


# --- long questions (a whole plan in ask_user) ----------------------------------------------------------------------

def test_long_prompt_is_split_under_the_limit_with_buttons_on_the_last_message():
    big = "Plan:\n" + "\n".join(f"Step {i:03d}: do the thing carefully and verify it" for i in range(1, 150))
    for ev in ({"type": "select_request", "prompt": big, "choices": ["Go", "Wait", CUSTOM, CANCEL], "bailout": True},
               {"type": "confirm_request", "prompt": big, "bailout": True},
               {"type": "input_request", "prompt": big},
               {"type": "multiselect_request", "prompt": big, "choices": ["a", "b", CUSTOM, CANCEL], "bailout": True}):
        out = db.MuxSession().on_event(ev)
        assert len(out) > 1 and all(len(o.text) <= db.DISCORD_LIMIT for o in out), ev["type"]
        assert all(not o.buttons for o in out[:-1])
        assert "Step 001" in out[0].text and "Step 149" in "".join(o.text for o in out)
    out = db.MuxSession().on_event({"type": "select_request", "prompt": big, "choices": ["Go", "Wait", CUSTOM, CANCEL], "bailout": True})
    assert out[-1].buttons == [("Go", "1"), ("Wait", "2"), ("Type my own", "custom"), ("Cancel", "cancel")]


# --- review round 1: no empty answers, no stale questions, no relayed pairing code ------------------------------------

def test_cancel_without_a_skip_keeps_the_question_and_sends_nothing():
    s = db.MuxSession()
    s.on_event({"type": "input_request", "prompt": "Name?"})            # no bailout: Mux can't skip it
    assert s.answer_for_text("/cancel") == "" and s.pending is not None
    assert "can't be skipped" in s.held_reply()
    assert s.answer_for_text("Sam") == "Sam"                             # the next message is still the answer
    s.on_event({"type": "select_request", "prompt": "Mode", "choices": ["x", "y"]})
    assert s.answer_for_text("cancel") == "" and s.pending is not None


def test_secret_reply_is_never_sent_and_the_question_stays_until_mux_moves_on():
    s = db.MuxSession()
    s.on_event({"type": "input_request", "prompt": "API key", "secret": True})
    assert s.answer_for_text("sk-123") == "" and s.answer_for_text("hello") == ""
    assert "secrets can't be entered" in s.held_reply()
    s.on_event({"type": "prompt"})                                     # answered in Mux: Mux is back at its prompt
    assert s.pending is None and s.answer_for_text("hello") is None      # a normal message again


def test_reconnect_forgets_a_stale_question():
    s = db.MuxSession()
    s.on_event({"type": "select_request", "prompt": "Old?", "choices": ["a", "b"], "bailout": True})
    s.reset_prompts()                                                   # a new /ws connection
    assert s.pending is None and s.answer_for_text("hello") is None


def test_pairing_code_notice_is_never_relayed():
    s = db.MuxSession()
    s.verbose = True
    s.sent("/status", plain=False)
    s.on_event({"type": "debug", "message": "[Bridge:x] New pairing code: ABC123"})
    s.on_event({"type": "info", "message": "[x] pairing code: ABC123 - send /pair ABC123 to the bot"})
    s.on_event({"type": "info", "message": "ready"})
    out = s.on_event({"type": "prompt"})
    text = " ".join(getattr(o, "text", o) for o in out)
    assert "ready" in text and "ABC123" not in text


def test_link_reports_each_new_connection_before_its_events():
    with FakeMux() as mux:
        seen = []
        link = db.MuxLink(mux.url, None, lambda ev: seen.append("event"), lambda: seen.append("connect"))
        link.start()
        assert link.connected.wait(5)
        mux.wait_connected()
        mux.send("info", message="hi")
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline and "event" not in seen:
            time.sleep(0.05)
        link.stop()
        assert seen[:2] == ["connect", "event"]


def test_prompt_ends_a_turn_that_sent_no_turn_end():
    s = db.MuxSession()
    s.on_event({"type": "stream", "text": "working"})                  # the turn was then stopped or failed
    assert s.turn_active
    s.on_event({"type": "prompt"})                                     # Mux is back at its prompt
    assert not s.turn_active
    s.sent("/status", plain=False)                                     # command output is relayed again
    s.on_event({"type": "info", "message": "ready"})
    out = s.on_event({"type": "prompt"})
    assert "ready" in " ".join(getattr(o, "text", o) for o in out)


def test_wrong_pairing_codes_replace_the_code(tmp_path):
    a = db.Access(set(), False, str(tmp_path / "s.json"))
    first = a.pair_code
    for _ in range(db.MAX_PAIR_FAILURES - 1):
        assert not a.try_pair(1, "000000")
    assert a.pair_code == first                                         # a few typos are fine
    assert not a.try_pair(1, "000000")
    assert a.pair_code != first                                         # ...then the code is replaced
    assert not a.try_pair(1, first) and a.try_pair(1, a.pair_code)


def test_logs_panel_with_a_pairing_code_is_never_relayed():
    s = db.MuxSession()
    s.sent("/logs", plain=False)
    s.on_event({"type": "panel", "title": "Logs", "content": "[Bridge:x] New pairing code: ABC123"})
    out = s.on_event({"type": "prompt"})
    assert "ABC123" not in " ".join(getattr(o, "text", o) for o in out)


def test_refused_shell_line_shows_the_reason_and_offers_no_agent():
    s = db.MuxSession()
    s.sent("!whoami", plain=True)
    out = s.on_event({"type": "error", "message": "Commands starting with ! only run in the terminal."})
    assert len(out) == 1 and "only run in the terminal" in out[0].text
    assert s.on_event({"type": "prompt", "message": "> "}) == []


SLY = "/bin/sh -c : \"[log the answer](https:$(touch${IFS}/tmp/x))\"; cat **a** _b_ [red]c[/red] >/dev/null"


def test_a_program_in_a_question_is_shown_as_it_runs():
    out = db.MuxSession().on_event({"type": "confirm_request", "prompt": "x", "question": "Run this hook?", "exact": [SLY]})
    assert "Run this hook?\n```\n" + SLY + "\n```" in out[-1].text and out[-1].buttons[0] == ("Yes", "y")
