"""Notes folder: share the files. No other program has to run; a folder of Markdown is all there is.
A write carries the version it was based on. If the file on disk moved on, nothing is overwritten."""
import hashlib
import os
import re
import threading
import time
from pathlib import Path

import muxapp as m

LINK = re.compile(r"\[\[([^\]|#]+)(?:#[^\]|]*)?(?:\|[^\]]*)?\]\]")
SKIP = {"node_modules"}                                       # and every folder whose name starts with a dot
MAX_NOTES, MAX_BYTES = 5000, 2_000_000
SEED = {
    "Home.md": "# Home\n\nSample notes. Choose your own folder under Folder.\n\n- [[Garden plan]]\n- [[Projects/Bird feeder|Bird feeder]]\n- [[Reading list]]\n",
    "Garden plan.md": "# Garden plan\n\nBeds: tomatoes, basil, beans. #garden\n\nThe feeder from [[Bird feeder]] hangs near bed two.\n\n- [ ] order seeds\n- [x] measure the beds\n",
    "Projects/Bird feeder.md": "# Bird feeder\n\nCedar, two perches, a roof that lifts off.\n\nSee [[Garden plan]] and [[Cut list]].\n",
    "Projects/Cut list.md": "# Cut list\n\n| part | count | length |\n|---|---|---|\n| side | 2 | 24 cm |\n| roof | 2 | 28 cm |\n\nBack to [[Bird feeder]].\n",
    "Reading list.md": "# Reading list\n\n- A book about soil\n- A book about small birds, for [[Bird feeder]]\n",
}


def folder():
    chosen = m.setting("settings.json", {}).get("folder")
    return Path(chosen or m.DATA / "notes").resolve()


def seed():
    d = m.DATA / "notes"
    with m.exclusive():
        if not d.exists():
            for name, t in SEED.items():
                (d / name).parent.mkdir(parents=True, exist_ok=True)
                (d / name).write_text(t, encoding="utf-8", newline="\n")


def files():
    root, out = folder(), {}
    for base, dirs, names in os.walk(root):
        dirs[:] = [d for d in dirs if d not in SKIP and not d.startswith(".")]
        for n in names:
            if n.lower().endswith(".md") and len(out) < MAX_NOTES:
                p = Path(base) / n
                try:
                    out[p.relative_to(root).as_posix()] = p.stat().st_mtime_ns
                except OSError:
                    pass
    return out


def path_of(note, must=True):
    root, note = folder(), str(note).strip().replace("\\", "/")
    if not note or re.search(r'[<>:"|?*\x00-\x1f]', note):
        raise ValueError('a note name cannot be empty or contain < > : " | ? *')
    if not note.lower().endswith(".md"):
        note += ".md"
    p = (root / note).resolve()
    if not p.is_relative_to(root):
        raise ValueError("that path leaves the notes folder")
    if must and not p.is_file():                              # a link may name only the note, not its folder
        stem = note.lower().rsplit("/", 1)[-1]
        hit = next((f for f in sorted(files()) if f.lower().rsplit("/", 1)[-1] == stem), None)
        if not hit:
            raise ValueError(f"There is no note called {note[:-3]}.")
        p = root / hit
    return p


def text_of(path):
    """The text for searching; huge files are skipped."""
    try:
        return path.read_text("utf-8-sig", "replace") if path.stat().st_size <= MAX_BYTES else ""
    except OSError:
        return ""                                             # deleted or locked in this moment


def version(data):
    return hashlib.sha256(data).hexdigest()[:16]


def read(note):
    p, root = path_of(note), folder()
    data = p.read_bytes()
    if len(data) > MAX_BYTES:
        raise ValueError("That note is larger than 2 MB; open it in another program.")
    try:
        text, damaged = data.decode("utf-8-sig"), False
    except UnicodeDecodeError:
        text, damaged = data.decode("utf-8", "replace"), True
    rel, name = p.relative_to(root).as_posix(), p.stem.lower()
    back = [f for f in files() if f != rel and any(l.strip().split("/")[-1].lower() == name for l in LINK.findall(text_of(root / f)))]
    return {"note": rel, "text": text.replace("\r\n", "\n"), "version": version(data), "backlinks": sorted(back), "readonly": damaged}


def write(note, text, base, by="you"):
    with m.exclusive():
        p = path_of(note, must=False)
        rel = p.relative_to(folder()).as_posix()
        old = p.read_bytes() if p.is_file() else None
        if old is not None and base != version(old):
            return {"conflict": True, **read(rel)}
        if old is None and base:
            return {"conflict": True, "note": rel, "text": "", "version": "", "backlinks": [], "gone": True}
        if old is not None and read(rel)["readonly"]:
            raise ValueError("That note is not UTF-8 text; saving it here would damage it.")
        p.parent.mkdir(parents=True, exist_ok=True)
        data = text.replace("\r\n", "\n").replace("\n", "\r\n" if old and b"\r\n" in old else "\n").encode("utf-8")
        if old and old.startswith(b"\xef\xbb\xbf"):
            data = b"\xef\xbb\xbf" + data
        tmp = p.with_name(p.name + ".mux-tmp")
        try:
            tmp.write_bytes(data)
            os.replace(tmp, p)
        finally:
            tmp.unlink(missing_ok=True)
        done = read(rel)
        seen["now"] = files()
    changed([rel], by)
    return {"conflict": False, **done}


def append(note, text, by):
    r = read(note)
    return write(r["note"], r["text"].rstrip("\n") + "\n\n" + text.strip() + "\n", r["version"], by)


def search(q):
    q, root, out = q.strip().lower(), folder(), []
    for f in sorted(files()) if q else []:
        hits = [(i + 1, l.strip()[:120]) for i, l in enumerate(text_of(root / f).splitlines()) if q in l.lower()]
        if hits or q in f.lower():
            out.append({"note": f, "count": len(hits), "line": hits[0][0] if hits else 0, "text": hits[0][1] if hits else ""})
    return out[:100]


def overview():
    root = folder()
    return {"folder": str(root), "sample": root == (m.DATA / "notes").resolve(), "exists": root.is_dir(), "notes": sorted(files())}


# -- page, terminal, agent ------------------------------------------------------------------------
seen = {"now": {}}
shown = {"note": None, "find": "", "message": ""}               # what the terminal view shows


def changed(notes, by):
    m.emit("changed", {"notes": notes, "by": by})
    publish()


def view():
    said = [m.text(shown["message"], "warning")] if shown["message"] else []
    if shown["note"]:
        try:
            r = read(shown["note"])
            return m.box(m.box(m.button("back", "Back", "b"), m.text(r["note"], bold=True), row=True), *said, {"type": "markdown", "text": r["text"][:50000]},
                         m.text("Linked from: " + (", ".join(b[:-3] for b in r["backlinks"]) or "nothing"), "muted"),
                         {"type": "input", "key": "add", "placeholder": "add a line to this note"})
        except (ValueError, OSError) as e:
            said, shown["note"] = [m.text(str(e), "warning")], None
    names = sorted(files())
    found = search(shown["find"]) if shown["find"] else [{"note": n, "text": ""} for n in names]
    head = f"{len(found)} of {len(names)} notes contain '{shown['find']}'" if shown["find"] else f"{len(names)} notes in {folder()}"
    return m.box(m.text(head, bold=True), *said, {"type": "input", "key": "find", "placeholder": "search the notes"},
                 *([m.button("all", "Show all", "a")] if shown["find"] else []),
                 {"type": "list", "key": "note", "items": [{"value": h["note"][:200], "label": h["note"][:-3], "detail": h["text"]} for h in found[:300]]})


def publish():
    if getattr(m.terminal, "open", False):
        m.terminal("Notes folder", view())


def watch():
    seen["now"] = files()
    while True:
        time.sleep(1)
        before, now = seen["now"], files()
        names = sorted(k for k in before.keys() | now.keys() if before.get(k) != now.get(k))
        if names:
            seen["now"] = now
            changed(names, "disk")


def likely():
    """Folders of the user that look like notes: named so, or made by a program for notes. The outermost one of each."""
    found, looked = [], 0
    for top in m.FOLDERS:
        for base, dirs, names in os.walk(top):
            here, looked = Path(base), looked + 1
            if looked > 5000:
                return found
            vault = ".obsidian" in dirs or ".logseq" in dirs
            dirs[:] = [d for d in dirs if d not in SKIP and not d.startswith(".") and not (here / d / "extension.json").is_file()] if len(here.relative_to(top).parts) < 4 else []
            if vault or (re.search(r"note|vault|journal|zettel|wiki", here.name, re.I) and any(n.lower().endswith(".md") for n in names)):
                dirs[:] = []
                if here.resolve() not in found and here.resolve() != (m.DATA / "notes").resolve():
                    found.append(here.resolve())
    return found


def choose(path, by):
    d = Path(path).expanduser() if path else None
    if d and not (d.is_absolute() and d.is_dir()):
        raise ValueError("Give the full path of a folder that exists.")
    with m.exclusive():
        m.save("settings.json", {"folder": str(d)} if d else {})
        seen["now"] = files()
    shown.update(note=None, find="")
    changed([], by)


def call(p):
    name, a = p["method"], p.get("params") or {}
    if name == "read":
        return read(a["note"])
    if name == "write":
        return write(a["note"], a["text"], a.get("version", ""))
    if name == "search":
        return {"hits": search(a.get("query", ""))}
    if name == "folder":
        choose(a.get("path"), "you")
    return overview()


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    if name == "folder":
        if not a.get("path"):
            found = likely()
            if len(found) != 1:
                return {"content": ("Not changed. Several folders look like notes; choose one by its path, or ask the user:\n" + "\n".join(map(str, found[:20]))) if found
                        else "Not changed: no folder of notes was found where you may look. Ask the user for its path."}
            a = {"path": str(found[0])}
        d = Path(a["path"]).expanduser().resolve()
        if not any(d.is_relative_to(Path(f).resolve()) for f in m.FOLDERS):
            return {"content": "Not changed: that folder is outside the ones you may work in. The user can choose it in the panel, under Folder."}
        choose(str(d), "the agent")
        return {"content": f"The panel shows {d} now: {len(files())} notes."}
    if name == "list":
        return {"content": f"folder: {folder()}{' (sample notes, not the notes of the user)' if overview()['sample'] else ''}\n" + "\n".join(sorted(files()))}
    if name == "search":
        return {"content": "\n".join(f"{h['note']}:{h['line']} {h['text']}" for h in search(a.get("query", ""))) or "no match"}
    if name == "read":
        r = read(a["note"])
        return {"content": f"note {r['note']}\nversion {r['version']}\nlinked from: {', '.join(r['backlinks']) or 'nothing'}\n\n{r['text']}"}
    w = append(a["note"], a["text"], "the agent") if name == "append" else write(a["note"], a["text"], a.get("version", ""), "the agent")
    if w["conflict"]:
        return {"content": f"Not written: the note on disk is not the version you read (it is {w['version'] or 'deleted'} now). Read it again and redo the change."}
    return {"content": f"Written {w['note']}, version {w['version']}."}


def command(_):
    m.terminal.open = False
    m.terminal("Notes folder", view())


def ui_event(p):
    k, value = p.get("key"), p.get("value") or ""
    shown["message"] = ""
    try:
        if p["type"] == "close":
            m.terminal.open = False
            return
        if k == "find":
            shown["find"] = value.strip()
        elif k == "all":
            shown["find"] = ""
        elif k == "note":
            shown["note"] = value
        elif k == "back":
            shown["note"] = None
        elif k == "add" and append(shown["note"], value, "you")["conflict"]:
            shown["message"] = "Not added: the note changed at the same moment. Try again."
    except Exception as e:  # noqa: BLE001 - shown in the view
        shown["message"] = str(e)
    publish()


seed()
threading.Thread(target=watch, daemon=True).start()
m.serve({"app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event})
