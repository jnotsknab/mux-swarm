"""Office: convert and connect. LibreOffice runs without a window, with its own profile, only while it converts.
A file becomes a PDF and the PDF becomes pages. A sheet becomes a chart in the panel and a table in the report."""
import hashlib
import os
import re
import shutil
import subprocess
import threading
import time
from pathlib import Path

import muxapp as m
import odf

m.contain()
SAMPLES, PAGES, PROFILE = m.DATA / "files", m.DATA / "pages", m.DATA / "profile"
KINDS = {".fodt", ".fods", ".fodp", ".odt", ".ods", ".odp", ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt", ".rtf", ".csv"}
SHEETS = {".fods", ".ods", ".xlsx", ".xls", ".csv"}
REPORT, MAX_PAGES = "Report.fodt", 30
status = {"busy": "", "log": [], "current": "", "by": ""}
lock, proc, stopping = threading.Lock(), None, False
shown = {"file": None, "note": ""}                            # what the terminal view shows


def find():
    return m.find("MUX_BRIDGE_SOFFICE", ["soffice", "libreoffice"], ["soffice.exe"], "LibreOffice",
                  [("ProgramFiles", "LibreOffice/program/soffice.exe"), ("/Applications", "LibreOffice.app/Contents/MacOS/soffice")])


def rasterizer():
    return m.find("MUX_BRIDGE_PDFTOPPM", ["pdftoppm"])


# -- the files ----------------------------------------------------------------------------------
def folder():
    chosen = m.load("settings.json", {}).get("folder")
    return Path(chosen) if chosen else SAMPLES


def seed():
    with m.exclusive():
        if SAMPLES.exists():
            return
        SAMPLES.mkdir(parents=True)
        sales = [["Month", "Feeders sold", "Income"], ["Jan", "12", "240"], ["Feb", "18", "360"], ["Mar", "31", "620"],
                 ["Apr", "44", "880"], ["May", "39", "780"], ["Jun", "27", "540"]]
        wood = [["Part", "Count", "Length cm"], ["Side", "2", "24"], ["Roof", "2", "28"], ["Perch", "2", "15"], ["Floor", "1", "22"]]
        (SAMPLES / "Sales.fods").write_text(odf.spreadsheet([("Sales", sales), ("Wood", wood)]), encoding="utf-8")
        (SAMPLES / "Pitch.fodp").write_text(odf.slides([("Bird feeders", ["Sample slides", "Cedar, two perches"]),
            ("Plan", ["Build 40 in spring", "Sell at the market"])]), encoding="utf-8")


def source(name):
    root = folder().resolve()
    p = (root / str(name)).resolve()
    if not p.is_relative_to(root) or not p.is_file() or p.suffix.lower() not in KINDS:
        raise ValueError(f"no document called {name} in {root}")
    return p


def stamps():
    try:
        return {p.name: p.stat().st_mtime_ns for p in folder().iterdir()
                if p.is_file() and p.suffix.lower() in KINDS and not p.name.startswith(("~$", ".~"))}
    except OSError:
        return {}


def listing():
    return sorted(stamps())


def key(p):
    st = p.stat()
    return hashlib.sha256(f"{p}|{st.st_mtime_ns}|{st.st_size}".encode()).hexdigest()[:14]


# -- the program --------------------------------------------------------------------------------
def end_tree(pid):
    """The starter and the program behind it; both are ours."""
    if m.WINDOWS:
        subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], stdin=subprocess.DEVNULL, capture_output=True, creationflags=m.NOWINDOW)
        return
    for child in subprocess.run(["pgrep", "-P", str(pid)], stdin=subprocess.DEVNULL, capture_output=True, text=True).stdout.split():
        end_tree(int(child))
    try:
        os.kill(pid, 9)
    except OSError:
        pass


def run(cmd, what):
    global proc
    if stopping:
        raise RuntimeError("Stopped.")
    proc = p = m.popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, cwd=m.DATA)
    try:
        out, _ = p.communicate(timeout=180)
    except subprocess.TimeoutExpired:
        end_tree(p.pid)
        raise RuntimeError(f"{what} took longer than 3 minutes and was stopped") from None
    finally:
        proc = None
    if stopping:
        raise RuntimeError("Stopped.")
    said = out.decode("utf-8", "replace").strip()
    status["log"] = (status["log"] + [f"$ {Path(cmd[0]).name} {Path(cmd[-1]).name}", said[-300:]])[-30:]
    if p.returncode:
        raise RuntimeError(f"{what} failed ({p.returncode}): {said[-200:]}")


def convert(src, fmt, out):
    path, how = find()
    if not path:
        raise RuntimeError(f"LibreOffice is not installed ({how}).")
    com = Path(path).with_suffix(".com")                      # Windows: the console starter waits for the work to finish
    with m.heavy.take(20):
        run([com if com.is_file() else path, f"-env:UserInstallation={PROFILE.as_uri()}", "--headless", "--norestore", "--nolockcheck",
             "--convert-to", fmt, "--outdir", out, src], "LibreOffice")
    if not (out / f"{src.stem}.{fmt}").is_file():
        raise RuntimeError(f"LibreOffice could not read {src.name}")


def made(src, name, make):
    """A cache folder for this version of the file. Built beside it and renamed, so nobody sees half of it."""
    global stopping
    out = PAGES / name
    if not out.is_dir():
        stopping = False
        work = PAGES / f"{name}-{os.getpid()}"
        shutil.rmtree(work, ignore_errors=True)
        work.mkdir(parents=True)
        status.update(busy=f"Converting {src.name}")
        publish()
        try:
            make(work)
            try:
                work.rename(out)
            except OSError:
                if not out.is_dir():                          # another Mux on this install may have made the same pages
                    raise
        finally:
            status.update(busy="")
            shutil.rmtree(work, ignore_errors=True)
            publish()
        for old in sorted((d for d in PAGES.iterdir() if d.is_dir()), key=lambda d: d.stat().st_mtime)[:-20]:
            shutil.rmtree(old, ignore_errors=True)
    return out


def pages(name, by="you"):
    src, started = source(name), time.time()

    def make(out):
        convert(src, "pdf", out)
        tool, _ = rasterizer()
        if tool:
            run([tool, "-png", "-r", "80", "-l", str(MAX_PAGES), out / f"{src.stem}.pdf", out / "page"], "pdftoppm")

    with lock:
        out = made(src, key(src), make)
        status.update(current=name, by=by)
    publish()
    files = [p.relative_to(m.DATA) for p in sorted(out.glob("page*.png"))]
    return {"file": name, "pages": [m.url(p) for p in files], "pdf": m.url((out / f"{src.stem}.pdf").relative_to(m.DATA)),
            "path": str(out / f"{src.stem}.pdf"), "more": len(files) == MAX_PAGES, "seconds": round(time.time() - started, 1)}


# -- tables -------------------------------------------------------------------------------------
def table(name, sheet=None):
    src = source(name)
    kind = src.suffix.lower()
    if kind not in SHEETS:
        raise ValueError(f"{name} is not a spreadsheet")
    if kind in (".fods", ".ods"):
        sheets = odf.tables(src)
    else:
        with lock:
            sheets = odf.tables(made(src, "t" + key(src), lambda out: convert(src, "ods", out)) / f"{src.stem}.ods")
    if not sheets:
        raise ValueError(f"{name} has no sheets")
    pick = next((t for t in sheets if t[0] == sheet), sheets[0])
    why = "" if kind == ".fods" and not odf.formulas(src) else \
        "This file has formulas; change it in LibreOffice, which works them out again." if kind == ".fods" else \
        "Only .fods files are changed here. Save it as Flat XML ODF Spreadsheet to edit it."
    return {"file": name, "sheets": [n for n, _ in sheets], "sheet": pick[0], "rows": pick[1], "editable": not why, "why": why}


def set_cell(name, sheet, row, col, old, value, by="you"):
    """old is the value the change was based on; if the file says something else by now, nothing is written."""
    with m.exclusive():
        t = table(name, sheet)
        if not t["editable"]:
            raise ValueError(t["why"])
        if t["sheet"] != sheet or not (0 <= row < len(t["rows"]) and 0 <= col < len(t["rows"][row])):
            raise ValueError("that cell does not exist any more")
        now = t["rows"][row][col]
        if now != str(old):
            raise ValueError(f"Not written: the cell was changed to '{now}' in the meantime.")
        odf.set_cell(source(name), sheet, row, col, str(value))
    changed([name], by)
    return table(name, sheet)


def send_table(name, sheet=None, title=None, by="you"):
    t = table(name, sheet)
    title, target = title or t["sheet"], folder() / REPORT
    digest = lambda: hashlib.sha256(target.read_bytes()).hexdigest()
    with m.exclusive():
        report = m.load("report.json", {})
        if report.get("folder") != str(folder()) or not target.exists():
            report = {"folder": str(folder()), "tables": []}
        if target.exists() and report.get("wrote") != digest():
            raise ValueError(f"{REPORT} was made or changed by another program, so it was left alone. Rename it, and the next table starts a new report.")
        report["tables"] = [r for r in report["tables"] if r["title"] != title] + [{"title": title, "file": name, "rows": t["rows"]}]
        target.write_text(odf.document([("h", "Report")] + [("table", r["title"], r["rows"]) for r in report["tables"]]), encoding="utf-8", newline="\n")
        m.save("report.json", {**report, "wrote": digest()})
    changed([REPORT], by)
    return {"file": REPORT, "title": title, "rows": len(t["rows"])}


# -- page, terminal, agent ------------------------------------------------------------------------
def changed(names, by):
    seen["now"] = stamps()
    m.emit("changed", {"names": names, "by": by})
    publish()


def overview():
    (path, how), (tool, thow) = find(), rasterizer()
    return {"program": {"found": bool(path), "path": path, "how": how}, "pages": {"found": bool(tool), "how": thow}, "files": listing(),
            "folder": str(folder()), "sample": folder() == SAMPLES, "exists": folder().is_dir(), "report": REPORT, **status}


def view():
    top = [m.text(status["busy"] or f"{len(listing())} documents in {folder()}", bold=True)]
    path, how = find()
    if not path:
        top.append(m.text(f"LibreOffice is not installed ({how}). Tables of .ods and .fods files still work.", "error"))
    if shown["note"]:
        top.append(m.text(shown["note"], "muted"))
    if not shown["file"]:
        return m.box(*top, {"type": "list", "key": "file", "items": [{"value": n, "label": n} for n in listing()[:200]]})
    buttons = [m.button("back", "Back", "b")]
    try:
        t = table(shown["file"], shown.get("sheet"))
        shown["sheet"] = t["sheet"]
        rows = [r[:12] for r in t["rows"][:60]]
        if len(t["sheets"]) > 1:
            buttons.append(m.button("sheet", "Next sheet", "n"))
        buttons.append(m.button("send", "Put into the report", "r"))
        body = [m.text(f"{t['file']}, {t['sheet']}"), {"type": "table", "columns": ["", *(chr(65 + i) for i in range(len(rows[0]) if rows else 0))],
                "rows": [[str(i + 1), *r] for i, r in enumerate(rows)]}]
        body.append({"type": "input", "key": "cell", "placeholder": "change a cell, for example: B2 = 21"} if t["editable"] else m.text(t["why"], "muted"))
    except (ValueError, RuntimeError) as e:
        body = [m.text(str(e), "error")]
    return m.box(*top, m.box(*buttons, row=True), *body)


def publish():
    m.emit("status", status)
    if getattr(m.terminal, "open", False):
        m.terminal("Office", view())


seen = {"now": {}}


def watch():
    seen["now"] = stamps()
    while True:
        time.sleep(1)
        before, now = seen["now"], stamps()
        names = [n for n in before.keys() | now.keys() if before.get(n) != now.get(n)]
        if names:
            changed(names, "disk")


def stop():
    global stopping
    stopping = True
    if proc:
        end_tree(proc.pid)


def call(p):
    name, a = p["method"], p.get("params") or {}
    if name == "open":
        return pages(a["file"])
    if name == "table":
        return table(a["file"], a.get("sheet"))
    if name == "cell":
        return set_cell(a["file"], a["sheet"], int(a["row"]), int(a["col"]), a["old"], a["value"])
    if name == "send":
        return send_table(a["file"], a.get("sheet"))
    if name == "stop":
        stop()
    if name == "folder":
        d = Path(a["path"]).expanduser() if a.get("path") else None
        if d and not (d.is_absolute() and d.is_dir()):
            raise ValueError("Give the full path of a folder that exists.")
        with m.exclusive():
            m.save("settings.json", {"folder": str(d)} if d else {})
        changed([], "you")
    return overview()


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    if name == "files":
        return {"content": "\n".join(listing()) + f"\nfolder: {folder()}\nLibreOffice: {find()[0] or find()[1]}"}
    if name == "open":
        r = pages(a["file"], "the agent")
        m.emit("show", {"file": a["file"]})
        return {"content": f"The panel shows {a['file']} ({len(r['pages'])} pages). PDF: {r['path']}"}
    if name == "set_cell":
        set_cell(a["file"], a["sheet"], int(a["row"]) - 1, int(a["col"]) - 1, a.get("old", ""), a["value"], "the agent")
        return {"content": "Written."}
    if name == "table":
        t = table(a["file"], a.get("sheet"))
        return {"content": f"sheet {t['sheet']} of {', '.join(t['sheets'])}\n" + "\n".join(" | ".join(r) for r in t["rows"])}
    r = send_table(a["file"], a.get("sheet"), a.get("title"), "the agent")
    return {"content": f"Put the table '{r['title']}' ({r['rows']} rows) with a chart into {r['file']}."}


def command(_):
    m.terminal.open = False
    m.terminal("Office", view())


def ui_event(p):
    k, value = p.get("key"), p.get("value") or ""
    shown["note"] = ""
    try:
        if p["type"] == "close":
            m.terminal.open = False
            return
        if k == "back":
            shown.update(file=None, sheet=None)
        elif k == "file" and Path(value).suffix.lower() in SHEETS:
            shown.update(file=value, sheet=None)
        elif k == "file":
            r = pages(value)
            shown["note"] = f"{value} as PDF: {r['path']}. The web UI shows its pages."
        elif k == "sheet":
            names = table(shown["file"])["sheets"]
            shown["sheet"] = names[(names.index(shown["sheet"]) + 1) % len(names)]
        elif k == "send":
            r = send_table(shown["file"], shown["sheet"])
            shown["note"] = f"{r['title']} is now in {r['file']}, with a chart."
        elif k == "cell":
            at = re.fullmatch(r"\s*([A-Za-z])(\d+)\s*=(.*)", value)
            if not at:
                raise ValueError("Write it like B2 = 21")
            row, col = int(at[2]) - 1, ord(at[1].upper()) - 65
            rows = table(shown["file"], shown["sheet"])["rows"]
            old = rows[row][col] if 0 <= row < len(rows) and col < len(rows[row]) else ""
            set_cell(shown["file"], shown["sheet"], row, col, old, at[3].strip())
    except Exception as e:  # noqa: BLE001 - shown in the view
        shown["note"] = str(e)
    publish()


seed()
threading.Thread(target=watch, daemon=True).start()
m.serve({"app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event})
