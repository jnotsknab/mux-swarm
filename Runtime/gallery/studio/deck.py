"""The document: a plain dict saved as deck.json in the app's data folder. Every change is a list of small operations, so
two writers never overwrite each other's whole document. Layouts, the sample deck and the conflict rules live here."""
import copy
import json
import os
import secrets
import shutil
import threading
import time
from pathlib import Path

from muxapp import DATA

ROOT = Path(__file__).resolve().parent
FILE = DATA / "deck.json"
lock = threading.RLock()
TYPES = {"text", "rect", "ellipse", "line", "image"}
NUMBERS = {"x", "y", "w", "h", "rot", "size", "strokeW", "radius", "iw", "ih"}
FIELDS = NUMBERS | {"type", "text", "font", "bold", "italic", "align", "valign", "color", "bullets", "fill", "stroke", "arrow", "src", "preview", "fit", "group", "id"}


def nid(prefix):
    return prefix + secrets.token_hex(3)


# -- layouts -------------------------------------------------------------------------------------
def T(x, y, w, h, text, size=28, **kw):
    return {"id": nid("e"), "type": "text", "x": x, "y": y, "w": w, "h": h, "text": str(text), "size": size, **kw}


def R(x, y, w, h, **kw):
    return {"id": nid("e"), "type": "rect", "x": x, "y": y, "w": w, "h": h, **kw}


def layout(name, c=None):
    c = c or {}
    title, body = c.get("title", "Title"), c.get("body", "")
    items = c.get("items") or []
    head = lambda: T(80, 88, 1120, 84, title, 52, font="head")
    if name == "title":
        els = [T(80, 180, 960, 240, title, 84, font="head", valign="bottom"), T(80, 450, 800, 110, body or "Subtitle", 30, color="muted")]
    elif name == "section":
        els = [T(80, 220, 1000, 200, title, 72, font="head", valign="bottom"), R(80, 452, 160, 6, fill="accent"), T(80, 480, 800, 90, body, 26, color="muted")]
    elif name == "bullets":
        els = [head(), T(80, 220, 1040, 420, body or "First point\nSecond point\nThird point", 32, bullets=True)]
    elif name in ("two", "compare"):
        items = items or [{"heading": f"Option {i + 1}", "body": "What it costs\nWhat it gives"} for i in range(2 if name == "two" else 3)]
        n = max(1, min(4, len(items)))
        w = (1120 - 32 * (n - 1)) / n
        els = [head()]
        for i, it in enumerate(items[:n]):
            x, g = 80 + i * (w + 32), nid("g")
            els += [R(x, 208, w, 432, fill="surface", group=g), R(x, 208, w, 6, fill="accent" if i % 2 == 0 else "accent2", group=g),
                    T(x + 24, 240, w - 48, 90, it.get("heading", ""), 32 if n < 4 else 26, font="head", group=g),
                    T(x + 24, 344, w - 48, 272, it.get("body", ""), 23 if n < 4 else 20, color="ink", bullets=True, group=g)]
    elif name == "number":
        els = [head(), T(80, 210, 1120, 260, body or "42%", 210, font="head", color="accent"), T(80, 500, 900, 120, c.get("caption", "what the number means"), 30, color="muted")]
    elif name == "quote":
        els = [T(140, 150, 1000, 330, title, 52, font="head", italic=True, valign="bottom"), R(140, 510, 80, 4, fill="accent"), T(140, 534, 800, 60, body, 24, color="muted")]
    elif name == "image":
        els = [R(680, 0, 600, 720, fill="surface"), T(80, 180, 540, 200, title, 56, font="head", valign="bottom"), T(80, 410, 520, 220, body, 26, color="muted")]
    elif name == "blank":
        els = []
    else:
        raise ValueError(f"unknown layout {name}")
    return {"id": nid("p"), "notes": str(c.get("notes", "")), "els": els}


def sample():
    pages = [
        layout("title", {"title": "How we should ship the next version of the desktop app", "body": "Three options, one recommendation. Team review, spring.", "notes": "Open with the question, not the answer."}),
        layout("bullets", {"title": "Where we are", "body": "Releases take most of a day of one person's time\nInstallers are built by hand on three systems\nTwo of the last five releases needed a fix the same day"}),
        layout("compare", {"title": "Three options", "items": [
            {"heading": "Keep it manual", "body": "No new work\nA day per release\nMistakes repeat"},
            {"heading": "Script the build", "body": "About a week of work\nOne hour per release\nSigning stays manual"},
            {"heading": "Full pipeline", "body": "About a month of work\nMinutes per release\nSomeone must own it"}]}),
        layout("number", {"title": "What a release costs today", "body": "6.5 h", "caption": "of hands-on time, averaged over the last five releases"}),
        layout("section", {"title": "Recommendation", "body": "Script the build first, decide on the pipeline in summer."}),
    ]
    return {"title": "Release plan", "theme": "ledger", "rev": 1, "pages": pages, "touched": {}, "seen": [], "gone": {}}


# -- storage -------------------------------------------------------------------------------------
def stamp():
    """Changes when anyone, also another process, saves the file."""
    try:
        s = FILE.stat()
        return s.st_mtime_ns, s.st_size
    except FileNotFoundError:
        return None


def read(path):
    for attempt in range(20):                                    # the other process may be replacing it right now
        try:
            text = path.read_text(encoding="utf-8")
            break
        except PermissionError:
            if attempt == 19:
                raise
            time.sleep(0.05)
    d = json.loads(text)
    d["pages"][0]["els"]
    return {"touched": {}, "gone": {}, "seen": [], **d}


BROKEN = (ValueError, KeyError, TypeError, IndexError)


def set_aside(path):
    path.replace(path.with_name(f"{path.stem}.broken-{time.time_ns()}.json"))     # keep it, never overwrite it


def load():
    backup = FILE.with_suffix(".bak")
    for p in (FILE, backup):
        try:
            d = read(p)
        except FileNotFoundError:
            continue
        except BROKEN:
            set_aside(p)
            continue
        if p == FILE:
            shutil.copyfile(FILE, backup)
        return d
    return sample()


def save(d):
    tmp = FILE.with_suffix(".tmp")
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        json.dump(d, f, indent=1, ensure_ascii=False)
        f.flush()
        os.fsync(f.fileno())
    for attempt in range(20):                                    # a scanner or editor can hold the file for a moment
        try:
            os.replace(tmp, FILE)
            return
        except PermissionError:
            if attempt == 19:
                raise
            time.sleep(0.05)


# -- text typed by two writers at once ------------------------------------------------------------
def span(a, b):
    """The one stretch that differs: a[i:j] became the returned text."""
    i, n = 0, min(len(a), len(b))
    while i < n and a[i] == b[i]:
        i += 1
    s = 0
    while s < n - i and a[-1 - s] == b[-1 - s]:
        s += 1
    return i, len(a) - s, b[i:len(b) - s]


def merge(was, mine, now):
    """I changed `was` to `mine` while it became `now`: keep what both wrote. The same rule is in web/sync.js."""
    if now == was:
        return mine
    if mine in (was, now):
        return now
    (i, j, a), (k, m, b) = span(was, mine), span(was, now)
    if j <= k:
        return was[:i] + a + was[j:k] + b + was[m:]
    if m <= i:
        return was[:k] + b + was[m:i] + a + was[j:]
    return was[:min(i, k)] + b + a + was[max(j, m):]


# -- operations ----------------------------------------------------------------------------------
def clean(el):
    out = {}
    for k, v in el.items():
        if k not in FIELDS or v is None:
            continue
        out[k] = max(-20000, min(20000, round(float(v), 2))) if k in NUMBERS else whole(v)
    return out


def whole(v):
    """Half of a character pair (a cut emoji) cannot be saved as UTF-8; it would stop every later save."""
    return v.encode("utf-16", "surrogatepass").decode("utf-16", "replace") if isinstance(v, str) else v


def find(d, eid):
    for p in d["pages"]:
        for i, e in enumerate(p["els"]):
            if e["id"] == eid:
                return p, i, e
    return None, None, None


def page_index(d, pid):
    for i, p in enumerate(d["pages"]):
        if p["id"] == pid or str(i + 1) == str(pid):
            return i
    raise ValueError(f"no page {pid}")


def bury(d, key, entry):
    """Remember what was deleted, so that text still being typed into it finds its place."""
    d["gone"][key] = copy.deepcopy(entry)
    for old in list(d["gone"])[:-300]:
        del d["gone"][old]


def revive(d, key):
    """Bring back the element or slide `key`. Returns the operations that did it and their inverse, or None."""
    entry = next(((g, v) for g, v in d["gone"].items() if g == key or any(e["id"] == key for e in v.get("page", {}).get("els", []))), None)
    if entry is None:
        return None
    gid, v = entry
    del d["gone"][gid]
    if "page" in v:
        at = min(v["at"], len(d["pages"]))
        d["pages"].insert(at, v["page"])
        return [{"t": "page.add", "page": copy.deepcopy(v["page"]), "at": at}], [{"t": "page.del", "id": gid}]
    done, inverse = [], []
    if not any(p["id"] == v["on"] for p in d["pages"]):
        done, inverse = revive(d, v["on"]) or ([], [])
    page = next((p for p in d["pages"] if p["id"] == v["on"]), d["pages"][-1])
    page["els"].insert(v["at"], v["el"])
    return done + [{"t": "add", "page": page["id"], "el": copy.deepcopy(v["el"]), "at": v["at"]}], [{"t": "del", "id": gid}] + inverse


def apply(d, ops, who, base=None):
    """Applies what it can. Returns (done ops in resolved form, inverse ops, refusals).
    who='agent' with base: anything the user changed after that revision is refused.
    'was' in a user's operation is the text the change started from; what others wrote since then is kept."""
    done, inverse, refused = [], [], []
    touched, rev = d["touched"], d["rev"] + 1
    newer = lambda key: who == "agent" and touched.get(key, 0) > (base or 0)
    mark = lambda key: touched.__setitem__(key, rev) if who == "user" else None

    def back(key):
        r = revive(d, key) if who == "user" else None
        if r:
            done.extend(r[0])
            inverse.extend(r[1][::-1])

    def assign(obj, key, op, allowed, head):
        """The three operations that set fields."""
        was, new, old = op.get("was") or {}, {}, {}
        for k in op["set"]:
            if k not in allowed:
                raise ValueError(f"cannot set {k}")
        for k, v in op["set"].items():
            if newer(f"{key}.{k}"):
                refused.append(f"{key}.{k}: the user changed it (now {json.dumps(obj.get(k), ensure_ascii=False)[:120]})")
                continue
            old[k] = obj.get(k)
            if v is None:
                obj.pop(k, None)
            else:
                v = clean({k: v})[k] if k in FIELDS else whole(v)
                obj[k] = merge(was[k], v, obj.get(k) or "") if isinstance(was.get(k), str) and isinstance(v, str) else v
            new[k] = obj.get(k)
            mark(f"{key}.{k}")
        if new:
            typed = [k for k in new if k in ("text", "notes", "title") and isinstance(new[k], str) and isinstance(old[k], str)]
            done.append({**head, "set": new, "was": {k: old[k] for k in typed}})
            inverse.append({**head, "set": old, "was": {k: new[k] for k in typed}})

    for op in ops:
        try:
            t = op["t"]
            if t == "set":
                if find(d, op["id"])[2] is None and op.get("was"):
                    back(op["id"])
                e = find(d, op["id"])[2]
                if e is None:
                    raise ValueError(f"element {op['id']} no longer exists")
                assign(e, e["id"], op, FIELDS - {"id", "type"}, {"t": "set", "id": e["id"]})
            elif t == "add":
                if who == "user" and not any(p["id"] == op["page"] for p in d["pages"]):
                    back(op["page"])
                p = d["pages"][page_index(d, op["page"])]
                el = clean(op["el"])
                if el.get("type") not in TYPES:
                    raise ValueError(f"type must be one of {sorted(TYPES)}")
                el.setdefault("id", nid("e"))
                if find(d, el["id"])[2] is not None:
                    continue
                for k, v in (("x", 80), ("y", 80), ("w", 400), ("h", 20 if el["type"] == "line" else 100)):
                    el.setdefault(k, v)
                at = op.get("at", len(p["els"]))
                p["els"].insert(at, el)
                mark(f"{el['id']}.id")
                done.append({"t": "add", "page": p["id"], "el": copy.deepcopy(el), "at": at})
                inverse.append({"t": "del", "id": el["id"]})
            elif t == "del":
                p, i, e = find(d, op["id"])
                if e is None:
                    continue
                if any(newer(f"{e['id']}.{k}") for k in FIELDS):
                    refused.append(f"{e['id']}: not deleted, the user changed it after you read it")
                    continue
                p["els"].pop(i)
                bury(d, e["id"], {"el": e, "on": p["id"], "at": i})
                done.append({"t": "del", "id": e["id"]})
                inverse.append({"t": "add", "page": p["id"], "el": e, "at": i})
            elif t == "order":
                p, i, e = find(d, op["id"])
                if e is None:
                    continue
                at = max(0, min(len(p["els"]) - 1, int(op["at"])))
                p["els"].insert(at, p["els"].pop(i))
                done.append({"t": "order", "id": e["id"], "at": at})
                inverse.append({"t": "order", "id": e["id"], "at": i})
            elif t == "page.add":
                if "page" in op:
                    page = {"id": op["page"].get("id") or nid("p"), "notes": str(op["page"].get("notes", "")), "els": [clean(e) for e in op["page"].get("els", [])]}
                    if op["page"].get("bg"):
                        page["bg"] = op["page"]["bg"]
                    for e in page["els"]:
                        e.setdefault("id", nid("e"))
                else:
                    page = layout(op.get("layout", "blank"), op.get("content"))
                if any(p["id"] == page["id"] for p in d["pages"]):
                    continue
                at = max(0, min(len(d["pages"]), int(op.get("at", len(d["pages"])))))
                d["pages"].insert(at, page)
                done.append({"t": "page.add", "page": copy.deepcopy(page), "at": at})
                inverse.append({"t": "page.del", "id": page["id"]})
            elif t == "page.del":
                if not any(p["id"] == op["id"] for p in d["pages"]):
                    continue
                i = page_index(d, op["id"])
                p = d["pages"][i]
                if newer(f"{p['id']}.notes") or any(newer(f"{e['id']}.{k}") for e in p["els"] for k in FIELDS):
                    refused.append(f"page {i + 1}: not deleted, the user changed it after you read it")
                    continue
                if len(d["pages"]) == 1:
                    raise ValueError("a document keeps at least one page")
                d["pages"].pop(i)
                bury(d, p["id"], {"page": p, "at": i})
                done.append({"t": "page.del", "id": p["id"]})
                inverse.append({"t": "page.add", "page": p, "at": i})
            elif t == "page.move":
                i = page_index(d, op["id"])
                at = max(0, min(len(d["pages"]) - 1, int(op["at"])))
                p = d["pages"].pop(i)
                d["pages"].insert(at, p)
                done.append({"t": "page.move", "id": p["id"], "at": at})
                inverse.append({"t": "page.move", "id": p["id"], "at": i})
            elif t == "page.set":
                if op.get("was") and not any(p["id"] == op["id"] for p in d["pages"]):
                    back(op["id"])
                p = d["pages"][page_index(d, op["id"])]
                assign(p, p["id"], op, {"notes", "bg"}, {"t": t, "id": p["id"]})
            elif t == "doc.set":
                assign(d, "doc", op, {"title", "theme"}, {"t": t})
            else:
                raise ValueError(f"unknown op {t}")
        except Exception as e:  # noqa: BLE001 - one bad operation must not hold up the others, or every later save
            refused.append(str(e))
    if done:
        d["rev"] = rev
    return done, inverse[::-1], refused
