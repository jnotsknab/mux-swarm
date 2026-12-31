"""Owns the checklist, so every browser and terminal shows the same ticks. Saved in state.json."""
import json
import sys
from pathlib import Path

FILE = Path(__file__).with_name("state.json")
START = ["Tests green on Windows and Linux", "Version and changelog updated", "All four platforms built", "Files compared with the last release", "Published, downloaded back and checked"]
items = json.loads(FILE.read_text("utf-8")) if FILE.exists() else [{"text": t, "done": False} for t in START]
ids = 0


def send(**m):
    print(json.dumps({"jsonrpc": "2.0", **m}), flush=True)


def request(method, **params):
    global ids
    ids += 1
    send(id=f"c{ids}", method=method, params=params)


def view():
    done = sum(i["done"] for i in items)
    return {"type": "box", "children": [{"type": "progress", "value": done / max(1, len(items)), "label": f"{done} of {len(items)}"},
            {"type": "list", "key": "items", "items": [{"value": str(n), "label": ("[x] " if i["done"] else "[ ] ") + i["text"]} for n, i in enumerate(items)]},
            {"type": "input", "key": "new", "placeholder": "add a step"}]}


def changed():
    FILE.write_text(json.dumps(items), "utf-8")
    send(method="app/emit", params={"event": "changed", "data": items})
    request("ui/update", id="view", view=view())


def act(name, p):
    if name == "toggle":
        items[int(p["index"])]["done"] ^= True
    elif name == "add" and p["text"].strip():
        items.append({"text": p["text"].strip(), "done": False})
    elif name == "reset":
        for i in items:
            i["done"] = False
    if name != "list":
        changed()
    return items


for line in sys.stdin:
    m = json.loads(line)
    p, method = m.get("params") or {}, m.get("method")
    if method == "initialize":
        request("ui/open", id="view", title="__TITLE__", view=view())
    elif method == "app/call":                                         # from the browser view
        try:
            send(id=m["id"], result=act(p["method"], p.get("params") or {}))
        except Exception as e:
            send(id=m["id"], error={"code": 1, "message": str(e)})
    elif method == "ui/event":                                         # from the terminal view
        if p["type"] == "select":
            act("toggle", {"index": p["value"]})
        elif p["type"] == "submit":
            act("add", {"text": p["value"]})
