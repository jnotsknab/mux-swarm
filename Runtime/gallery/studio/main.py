"""Slides: the process owns the document. The page, the terminal view and the agent all change it through commit()."""
import base64
import copy
import json
import re
import shutil
import threading
import time

import deck as D
import export as X
import muxapp

history, redo_stack = [], []
tui = {"page": 0, "el": None, "text": "", "timer": None}
ASSET = re.compile(r"^[a-z0-9]{6,32}(-s)?\.(png|jpg|gif|webp)$")
exporting = threading.Lock()

muxapp.contain()                                                 # a browser started for an export dies with this process
with muxapp.exclusive():
    doc = D.load()
    if not D.FILE.exists():
        D.save(doc)
    on_disk = D.stamp()


def fresh():
    """Take over what another process of this app saved. True when there was something new. Call it holding D.lock."""
    global doc, on_disk
    now = D.stamp()
    if now == on_disk:
        return False
    if now is None:                                              # someone deleted it: what we hold is the document
        return False
    try:
        doc = D.read(D.FILE)
    except D.BROKEN:
        D.set_aside(D.FILE)
        D.save(doc)
        now = D.stamp()
    on_disk = now
    return True


def changes(done, rev_before):
    """What a page needs to catch up: the page order and only the pages that changed."""
    ids = set()
    for op in done:
        if op["t"] == "page.add":
            ids.add(op["page"]["id"])
        elif op["t"] in ("page.set", "page.move"):
            ids.add(op["id"])
        elif op["t"] == "add":
            ids.add(op["page"])
        elif "id" in op:
            p, _, _ = D.find(doc, op["id"])
            ids.add(p["id"] if p else op.get("_page"))           # a deleted element: the page that held it
    return {"rev": doc["rev"], "from": rev_before, "title": doc["title"], "theme": doc["theme"], "order": [p["id"] for p in doc["pages"]],
            "pages": {p["id"]: p for p in doc["pages"] if p["id"] in ids}}


def commit(ops, who, base=None, coalesce=None, client=None, record=True, batch=None):
    """batch: the page's name for these operations. It sends them again when it got no answer; they count once."""
    global doc, on_disk
    with D.lock, muxapp.exclusive():
        fresh()
        if batch and batch in doc["seen"]:
            return {**changes([], -1), "refused": [], "applied": 0}
        before, new = doc["rev"], copy.deepcopy(doc)
        where = {e["id"]: p["id"] for p in doc["pages"] for e in p["els"]}
        done, inverse, refused = D.apply(new, ops, who, base)
        if done:
            if batch:
                new["seen"] = (new["seen"] + [batch])[-400:]
            D.save(new)                                          # on disk before anyone is told; if it fails nothing has changed
            doc, on_disk = new, D.stamp()
        for op in done:
            if op["t"] == "del":
                op["_page"] = where.get(op["id"])
        out = changes(done, before)
        if done:
            if record:
                top = history[-1] if history else None
                if coalesce and top and top["key"] == coalesce and top["who"] == who and time.time() - top["at"] < 2:
                    top["undo"], top["redo"], top["at"] = inverse + top["undo"], top["redo"] + done, time.time()
                else:
                    history.append({"who": who, "undo": inverse, "redo": done, "key": coalesce, "at": time.time()})
                    del history[:-200]
                redo_stack.clear()
            out["who"], out["client"] = who, client
            out["focus"] = next(iter(out["pages"]), None)
            muxapp.emit("changed", out)
            refresh_tui()
        return {**out, "refused": refused, "applied": len(done)}


def step(back):
    with D.lock:
        src, dst = (history, redo_stack) if back else (redo_stack, history)
        if not src:
            return {**changes([], doc["rev"]), "applied": 0, "message": "Nothing to " + ("undo" if back else "redo")}
        entry = src[-1]
        r = commit(copy.deepcopy(entry["undo" if back else "redo"]), "user", record=False)
        dst.append(src.pop())
        r["message"] = f"{'Undid' if back else 'Redid'} {'the agent’s' if entry['who'] == 'agent' else 'your'} change"
        return r


def elsewhere():
    """Another process saved the file: show it here too."""
    with D.lock, muxapp.exclusive():                             # not while the other one is writing
        if fresh():
            muxapp.emit("changed", {**changes([], -1), "who": "other"})
            refresh_tui()


# -- files ----------------------------------------------------------------------------------------
def asset(name):
    if not ASSET.match(name):
        raise ValueError("bad file name")
    final = X.ASSETS / name
    return final, final.with_name(name + ".part")


def asset_size(a):
    """How much of a picture is here, so that an interrupted upload goes on where it stopped."""
    final, part = asset(a["name"])
    return {"done": final.is_file(), "size": part.stat().st_size if part.is_file() else 0}


def asset_put(a):
    final, part = asset(a["name"])
    if final.is_file():
        return {"done": True, "size": a["total"]}
    if a["total"] > 60 * 1024 * 1024:
        raise ValueError("images up to 60 MB")
    X.ASSETS.mkdir(parents=True, exist_ok=True)
    with open(part, "r+b" if part.is_file() else "w+b") as f:
        if a["offset"] > f.seek(0, 2):
            raise ValueError("a part of the picture is missing")
        f.seek(a["offset"])
        f.write(base64.b64decode(a.get("base64", "")))
        size = f.tell()
        f.truncate()
    if size == a["total"]:
        part.replace(final)
    return {"done": size == a["total"], "size": size}


def export(fmt, page=1):
    snap = doc                                                   # commit() replaces it and never changes it
    with exporting:
        if fmt == "png":
            return X.png(snap, D.page_index(snap, page))
        return {"pdf": X.pdf, "pptx": X.pptx}[fmt](snap)


# -- the agent ------------------------------------------------------------------------------------
def outline(page=None):
    pages = doc["pages"]
    if page:
        i = D.page_index(doc, page)
        return {"rev": doc["rev"], "page": i + 1, **pages[i]}
    return {"rev": doc["rev"], "title": doc["title"], "theme": doc["theme"], "size": [1280, 720], "pages": [
        {"n": i + 1, "id": p["id"], "text": [{"id": e["id"], "size": e.get("size", 28), "text": e["text"]} for e in p["els"] if e["type"] == "text"],
         "other": [f"{e['type']}:{e['id']}" for e in p["els"] if e["type"] != "text"], **({"notes": p["notes"]} if p.get("notes") else {})}
        for i, p in enumerate(pages)]}


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    try:
        if name == "read":
            text = json.dumps(outline(a.get("page")), ensure_ascii=False)
        elif name == "edit":
            ops = a["ops"] if isinstance(a["ops"], list) else json.loads(a["ops"])
            r = commit(ops, "agent", base=int(a["base"]))
            text = json.dumps({"rev": r["rev"], "applied": r["applied"], "refused": r["refused"], "changed_pages": list(r["pages"])}, ensure_ascii=False)
        elif name == "see":
            text = f"Page {a['page']} rendered to {export('png', a['page'])}"
        elif name == "export":
            text = f"Written to {export(a['format'], a.get('page', 1))}"
        else:
            raise ValueError(f"unknown tool {name}")
        return {"content": text}
    except (KeyError, ValueError, TypeError, RuntimeError, OSError) as e:
        raise ValueError(f"{name}: {e}") from None


# -- terminal view --------------------------------------------------------------------------------
def title_of(p):
    texts = sorted((e for e in p["els"] if e["type"] == "text"), key=lambda e: -e.get("size", 28))
    return texts[0]["text"].replace("\n", " ")[:60] if texts else "(no text)"


def view():
    tui["page"] = max(0, min(tui["page"], len(doc["pages"]) - 1))
    page = doc["pages"][tui["page"]]
    texts = sorted((e for e in page["els"] if e["type"] == "text"), key=lambda e: (e["y"], e["x"]))
    if tui["el"] not in [e["id"] for e in texts]:
        tui["el"] = texts[0]["id"] if texts else None
    sel = next((e for e in texts if e["id"] == tui["el"]), None)
    kids = [muxapp.text(f"{doc['title']}  ·  {len(doc['pages'])} slides  ·  {doc['theme']}", bold=True),
            {"type": "list", "key": "page", "selected": page["id"], "items": [{"value": p["id"], "label": f"{i + 1:2}  {title_of(p)}"} for i, p in enumerate(doc["pages"])]},
            muxapp.text(f"Text on slide {tui['page'] + 1}", "muted"),
            {"type": "list", "key": "el", "selected": tui["el"] or "", "items": [{"value": e["id"], "label": e["text"].replace("\n", " / ")[:90] or "(empty)"} for e in texts]}]
    if sel:
        tui["text"] = sel["text"]
        kids.append({"type": "input", "key": "text", "placeholder": "New text, \\n for a new line: " + sel["text"].replace("\n", " / ")[:60]})
    if page.get("notes"):
        kids.append(muxapp.text("Notes: " + page["notes"][:300], "muted"))
    kids.append(muxapp.box(muxapp.button("undo", "Undo", "u"), muxapp.button("redo", "Redo", "r"), row=True))
    return muxapp.box(*kids)


def refresh_tui():
    if not getattr(muxapp.terminal, "open", False):
        return
    if tui["timer"]:
        tui["timer"].cancel()

    def run():
        with D.lock:
            muxapp.terminal("Slides", view())
    tui["timer"] = threading.Timer(0.25, run)
    tui["timer"].daemon = True
    tui["timer"].start()


def ui_event(p):
    key, value = p.get("key"), p.get("value")
    if p.get("type") == "close":
        muxapp.terminal.open = False
    elif key == "page":
        tui["page"], tui["el"] = D.page_index(doc, value), None
    elif key == "el":
        tui["el"] = value
    elif key == "text" and value and tui["el"]:
        commit([{"t": "set", "id": tui["el"], "set": {"text": value.replace("\\n", "\n")}, "was": {"text": tui["text"]}}], "user")
    elif key in ("undo", "redo"):
        step(key == "undo")
    refresh_tui()


def command(_):
    muxapp.terminal.open = True                                  # from now on changes update it
    with D.lock:
        return {"open": {"id": "view", "title": "Slides", "view": view()}}


# -- calls from the page --------------------------------------------------------------------------
def call(p):
    m, a = p["method"], p.get("params") or {}
    if m == "open":
        return {k: doc[k] for k in ("rev", "title", "theme", "pages", "seen")}
    if m == "rev":
        return doc["rev"]
    if m == "ops":
        return commit(a["ops"], "user", coalesce=a.get("key"), client=a.get("client"), batch=a.get("batch"))
    if m in ("undo", "redo"):
        return step(m == "undo")
    if m == "asset.size":
        return asset_size(a)
    if m == "asset.put":
        return asset_put(a)
    if m == "export":
        path = export(a["format"], a.get("page", 1))
        shutil.copyfile(path, path.with_name(path.name + ".bin"))    # Mux does not serve .pptx; as .bin every format downloads
        return {"name": path.name, "url": muxapp.url(f"exports/{path.name}.bin")}
    raise ValueError(f"unknown method {m}")


# Renders take seconds, so they get their own thread; everything else keeps the order it was sent in.
call.slow = lambda p: p.get("method") == "export"
tool.slow = lambda p: p.get("name") in ("see", "export")
muxapp.watch(D.FILE, elsewhere)
muxapp.serve({"app/call": call, "command/run": command, "ui/event": ui_event, "tool/call": tool}, ordered=True)
