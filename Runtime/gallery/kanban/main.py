"""Kanban board: the cards live in the app's data folder, so the web page, the terminal view and the agent see one
board. Every change is one operation on the file, so two writers do not undo each other."""
import threading
import uuid

import muxapp as m

COLS = [("todo", "To do"), ("doing", "In progress"), ("done", "Done")]
LABELS = ["none", "red", "amber", "green", "blue"]
INITIAL = [{"id": "a1", "col": "todo", "text": "Try moving this card"}, {"id": "a2", "col": "doing", "text": "Add your own cards"}]
shown = {"card": None, "message": "", "rev": 0}                # what the terminal view shows
lock = threading.Lock()


def load():
    board = m.load("board.json", None)
    if board is None and not (m.DATA / "board.json").exists():
        return {"cards": INITIAL, "new": True}
    if not isinstance(board, dict) or not isinstance(board.get("cards"), list):
        raise m.Unreadable(f"board.json cannot be read, so nothing was changed. The file was left as it is: {m.DATA / 'board.json'} (it holds no cards)")
    return board


def apply(op):
    """One change. Returns the board after it."""
    with lock, m.exclusive():
        board = load()
        new, cards = board.pop("new", False), [dict(c) for c in board["cards"]]
        kind, card = op.get("op"), next((c for c in cards if c["id"] == op.get("id")), None)
        col = op.get("col")
        if col is not None and col not in dict(COLS):
            raise ValueError("a column is todo, doing or done")
        if kind == "import":                                   # cards an earlier version kept in the browser
            if not new:
                return board
            cards = [{k: str(c[k]) for k in ("id", "col", "text", "label") if c.get(k)} for c in op["cards"] if c.get("col") in dict(COLS)]
        elif kind == "add":
            text = str(op.get("text", "")).strip()
            if not text:
                raise ValueError("a card needs some text")
            cards.append({"id": op.get("id") or uuid.uuid4().hex[:8], "col": col or "todo", "text": text[:2000]})
        elif kind == "clear":
            cards = [c for c in cards if c["col"] != "done"]
        elif card is None:
            raise ValueError("there is no such card (any more)")
        elif kind == "delete":
            cards.remove(card)
        elif kind == "edit":
            text = str(op.get("text", "")).strip()
            if not text:
                raise ValueError("a card needs some text")
            card["text"] = text[:2000]
        elif kind == "label":
            card["label"] = LABELS[(LABELS.index(card.get("label", "none")) + 1) % len(LABELS)]
        elif kind == "move":                                   # before: a card of the target column, else its end
            cards.remove(card)
            card["col"] = col or card["col"]
            at = next((i for i, c in enumerate(cards) if c["id"] == op.get("before")), None)
            if at is None:
                at = max((i for i, c in enumerate(cards) if c["col"] == card["col"]), default=len(cards) - 1) + 1
            cards.insert(at, card)
        else:
            raise ValueError("op is add, edit, move, delete, label or clear")
        board = {"cards": cards}
        m.save("board.json", board)
    m.emit("changed", board)
    publish()
    return board


def step(card_id, sideways=0, down=0):
    """Move a card one column or one place, as the terminal buttons do."""
    cards = load()["cards"]
    card = next((c for c in cards if c["id"] == card_id), None)
    if card is None:
        raise ValueError("choose a card first")
    keys = [k for k, _ in COLS]
    col = keys[max(0, min(len(keys) - 1, keys.index(card["col"]) + sideways))]
    if sideways:
        return apply({"op": "move", "id": card_id, "col": col}) if col != card["col"] else None
    mine = [c["id"] for c in cards if c["col"] == col]
    at = mine.index(card_id) + down
    if not 0 <= at < len(mine):
        return None
    rest = [i for i in mine if i != card_id]
    return apply({"op": "move", "id": card_id, "col": col, "before": rest[at] if at < len(rest) else None})


def view():
    try:
        cards = load()["cards"]
    except m.Unreadable as e:
        return m.box(m.text(str(e), "error"), m.text("Close this view and open it again to try once more.", "muted"))
    said = [m.text(shown["message"], "warning")] if shown["message"] else []
    card = next((c for c in cards if c["id"] == shown["card"]), None)
    columns = []
    for key, title in COLS:
        mine = [c for c in cards if c["col"] == key]
        columns.append(m.box(m.text(f"{title} ({len(mine)})", bold=True), {"type": "list", "key": key, "items": [
            {"value": c["id"], "label": ("* " if c["id"] == shown["card"] else "") + c["text"][:200]} for c in mine[:300]]}))
    chosen = [m.text(f"Chosen card: {card['text']}", "accent"),
              m.box(m.button("left", "Column left", "h"), m.button("right", "Column right", "l"), m.button("up", "Up", "k"),
                    m.button("down", "Down", "j"), m.button("delete", "Delete", "d"), row=True, gap=1),
              # A new key after each change makes the box show the card's present text.
              {"type": "input", "key": f"edit_{shown['rev']}", "value": card["text"], "placeholder": "change the text"}] \
        if card else [m.text("Choose a card with Enter to move or edit it.", "muted")]
    return m.box(m.box(*columns, row=True, gap=2), *said, *chosen,
                 {"type": "input", "key": "add", "placeholder": "add a card to To do"})


def publish():
    if getattr(m.terminal, "open", False):
        m.terminal("Kanban board", view())


def call(p):
    name, a = p["method"], p.get("params") or {}
    return apply(a) if name == "apply" else load()


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    board = load() if name == "list" else apply({"op": name, **a})
    return {"content": "\n".join(f"{c['id']}  [{c['col']}]  {c['text']}" for c in board["cards"]) or "the board is empty"}


def command(_):
    m.terminal.open = False
    m.terminal("Kanban board", view())


def ui_event(p):
    k, value = str(p.get("key") or ""), p.get("value") or ""
    shown["message"] = ""
    try:
        if p["type"] == "close":
            m.terminal.open = False
            return
        if k in dict(COLS):
            shown["card"] = value
        elif k == "add":
            if value.strip():
                shown["card"] = apply({"op": "add", "text": value})["cards"][-1]["id"]
        elif k.startswith("edit_"):
            shown["rev"] += 1
            apply({"op": "edit", "id": shown["card"], "text": value})
        elif k == "delete":
            apply({"op": "delete", "id": shown["card"]})
            shown["card"] = None
        elif k in ("left", "right", "up", "down"):
            step(shown["card"], **{"left": {"sideways": -1}, "right": {"sideways": 1}, "up": {"down": -1}, "down": {"down": 1}}[k])
    except Exception as e:  # noqa: BLE001 - shown in the view
        shown["message"] = str(e)
    publish()


def changed():                                                 # another Mux window on this install wrote the board
    m.emit("changed", load())
    publish()


m.watch(m.DATA / "board.json", changed)
m.serve({"app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event}, ordered=True)
