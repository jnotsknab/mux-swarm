"""The process owns the parameters. The panel, the terminal view, the command and the agent's tools all go through it."""
import base64
import json
import struct
import sys
import threading

import muxapp
from geometry import PARAMS, build, clean, defaults, stl

STORE = muxapp.DATA / "pot.json"
params, rev, cache, lock = defaults(), 1, {}, threading.RLock()


def read():
    """Another Mux on this install may have changed the numbers. Raises Unreadable when they cannot be read."""
    global params, rev
    saved = muxapp.load(STORE.name, None)
    if saved is None and not STORE.exists():
        return False
    try:
        new = clean(saved["params"], defaults()), int(saved["rev"])
    except (ValueError, KeyError, TypeError) as e:
        raise muxapp.Unreadable(f"{STORE.name} cannot be read, so nothing was changed. The file was left as it is: {STORE} ({e})") from e
    different, (params, rev) = new != (params, rev), new
    return different


def model():
    if cache.get("of") != params:
        verts, tris, info = build(params)
        cache.update(of=params, verts=verts, tris=tris, info=info)
    return cache


def current(by=None, changed=()):
    return {"rev": rev, "params": params, "info": model()["info"], "by": by, "changed": list(changed)}


def size_text():
    return " x ".join(f"{v:g}" for v in model()["info"]["size"]) + " mm"


def view():
    info = model()["info"]
    rows = [[PARAMS[k][0], f"{params[k]:g} {PARAMS[k][1]}".strip()] for k in PARAMS]
    return muxapp.box(
        muxapp.text(f"{size_text()}   {info['cm3']:g} cm3   {info['triangles']} triangles", bold=True),
        {"type": "table", "columns": ["Parameter", "Value"], "rows": rows},
        muxapp.box(muxapp.button("narrower", "Narrower", "n"), muxapp.button("wider", "Wider", "w"), muxapp.button("lower", "Lower", "l"),
                   muxapp.button("taller", "Taller", "t"), muxapp.button("reset", "Reset", "r"), row=True),
        muxapp.text("The 3D view and the STL file are in the web page. Ask the agent to change any value.", "muted"), gap=1)


def told(by=None, changed=()):
    state = current(by, changed)
    muxapp.emit("changed", state)
    if getattr(muxapp.terminal, "open", False):
        muxapp.terminal("3D studio", view())
    return state


def change(values, by):
    global params, rev
    with lock, muxapp.exclusive():
        read()
        new = clean(values(params) if callable(values) else values, params)
        changed = [k for k in PARAMS if new[k] != params[k]]
        if not changed:
            return current(by)
        muxapp.save(STORE.name, {"params": new, "rev": rev + 1})
        params, rev = new, rev + 1
        return told(by, changed)


def elsewhere():
    with lock, muxapp.exclusive():                               # not while the other one is writing
        if read():
            told("another window")


def mesh(_):
    m = model()
    flat = [c for v in m["verts"] for c in v]
    index = [i for t in m["tris"] for i in t]
    return {"rev": rev, "vertices": base64.b64encode(struct.pack(f"<{len(flat)}f", *flat)).decode(),
            "triangles": base64.b64encode(struct.pack(f"<{len(index)}I", *index)).decode()}


def app_call(p):
    with lock:
        return answer(p)


def answer(p):
    method, args = p["method"], p.get("params") or {}
    if method == "state":
        return {**current(), "schema": PARAMS}
    if method == "set":
        return change(args, "you")
    if method == "reset":
        keys = args.get("keys") or list(PARAMS)
        return change({k: defaults()[k] for k in keys}, "you")
    if method == "mesh":
        return mesh(args)
    if method == "stl":
        m = model()
        name = "twist-pot-" + "x".join(f"{v:g}" for v in m["info"]["size"]) + ".stl"
        return {"name": name, "data": base64.b64encode(stl(m["verts"], m["tris"])).decode()}
    raise LookupError(f"unknown method {method}")


def tool_call(p):
    args = p.get("arguments") or {}
    with lock:
        state = change(args, "agent") if p["name"] == "set" else current()
    return {"content": json.dumps({"params": state["params"], "size_mm": state["info"]["size"], "cm3": state["info"]["cm3"], "wall_mm": state["info"]["wall"], "changed": state["changed"]})}


def ui_event(p):
    key = p.get("key")
    if p.get("type") == "close":
        muxapp.terminal.open = False
    elif key == "reset":
        change(defaults(), "you")
    elif key in ("narrower", "wider"):
        d = 5 if key == "wider" else -5
        change(lambda now: {"width": now["width"] + d, "depth": now["depth"] + d}, "you")
    elif key in ("lower", "taller"):
        change(lambda now: {"height": now["height"] + (5 if key == "taller" else -5)}, "you")


def command(_):
    muxapp.terminal.open = True                                  # from now on changes update it
    with lock:
        return {"open": {"id": "view", "title": "3D studio", "view": view()}}


try:
    read()
except muxapp.Unreadable as e:                                # shown with the first change; the numbers stay in the file
    print(e, file=sys.stderr, flush=True)
muxapp.watch(STORE, elsewhere)
muxapp.serve({"app/call": app_call, "tool/call": tool_call, "ui/event": ui_event, "command/run": command}, ordered=True)
