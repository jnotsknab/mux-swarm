"""Live window: an ordinary desktop program on a virtual screen, streamed into a panel.
It runs in a container, here or on another computer over ssh. The container has no network: pictures and input travel on
the pipe of `docker run -i`, and the container ends when that pipe closes. This computer's own desktop is never touched."""
import io
import json
import re
import struct
import subprocess
import tarfile
import threading
import time

import muxapp as m

m.contain()
IMAGE = "mux-bridge-window"
state = {"running": False, "starting": False, "preparing": False, "w": 800, "h": 560, "error": "", "stats": {}, "log": []}
proc, lock, starting = None, threading.Lock(), threading.Lock()
picture, pongs = [b""], {}
fresh, shown = threading.Event(), threading.Event()           # a new picture is there; a page drew the last one
shown.set()
seen, watching = [0.0], [True]                                # when a visible page last asked for pictures


# -- where it runs --------------------------------------------------------------------------------
def host():
    return m.setting("settings.json", {}).get("ssh", "")


def docker():
    """(command, how) or (None, why). Over ssh nothing is contacted until the program is started."""
    buildable[0] = False
    if host():
        ssh, how = m.find("MUX_BRIDGE_SSH", ["ssh"])
        return ([ssh, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", host(), "docker"], f"Docker on {host()}, over ssh") if ssh else (None, f"ssh is not installed ({how})")
    exe, how = m.find("MUX_BRIDGE_DOCKER", ["docker"])
    if not exe:
        return None, f"Docker is not installed ({how})"
    try:
        r = subprocess.run([exe, "image", "inspect", IMAGE], stdin=subprocess.DEVNULL, capture_output=True, text=True, creationflags=m.NOWINDOW, timeout=15)
    except subprocess.TimeoutExpired:
        return None, "Docker does not answer"
    if r.returncode == 0:
        return [exe], "Docker on this computer"
    if "no such image" in r.stderr.lower():
        buildable[0] = True
        return None, "The image is not built yet. Prepare builds it (this downloads a base image once)"
    return None, "Docker is installed but not running. Start it yourself, then check again"


where = {"found": False, "how": "not checked yet", "canPrepare": False}
buildable = [False]                                            # Docker runs and only the image is missing


def check():
    cmd, how = docker()
    # Over ssh nothing is known before something is asked for: Prepare is offered and says what went wrong.
    where.update(found=bool(cmd), how=how, canPrepare=buildable[0] or bool(cmd and host()))
    return cmd


def prepare():
    """Build the image, after a click. The folder goes to Docker on its input, so this works over ssh too."""
    with starting:
        check()
        if not where["canPrepare"]:
            raise RuntimeError(where["how"] + ".")
        cmd = docker()[0] or [m.find("MUX_BRIDGE_DOCKER", ["docker"])[0]]
        context = io.BytesIO()
        with tarfile.open(fileobj=context, mode="w") as t:
            for f in sorted((m.HERE / "linux").iterdir()):
                if f.is_file():
                    t.add(f, f.name)
        state.update(preparing=True, error="", log=[])
        publish()
        try:
            p = m.popen(cmd + ["build", "-t", IMAGE, "-"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            threading.Thread(target=feed, args=(p, context.getvalue()), daemon=True).start()
            for raw in p.stdout:
                state["log"] = (state["log"] + [raw.decode("utf-8", "replace").rstrip()[-200:]])[-20:]
                publish()
            if p.wait() != 0:
                state["error"] = "The image was not built: " + (" / ".join(state["log"][-3:]) or f"exit code {p.returncode}")
                raise RuntimeError(state["error"])
        finally:
            state["preparing"] = False
            check()
            publish()


def prepare_reported():
    try:
        prepare()
    except Exception as e:  # noqa: BLE001 - shown in the panel
        state.update(error=str(e), preparing=False)
        publish()


def feed(p, data):
    try:
        p.stdin.write(data)
        p.stdin.close()
    except OSError:
        pass                                                   # the output says why


def snapshot():
    return {**state, "where": where, "ssh": host(), "build": f'docker build -t {IMAGE} "{m.HERE / "linux"}"'}


def view():
    s = state["stats"]
    return m.box(
        m.text(f"The program is {'running' if state['running'] else 'starting' if state['starting'] else 'stopped'}. {where['how']}.", bold=True),
        m.text(state["error"], "error") if state["error"] else m.text("Its window is shown in the web UI." + (f" {s['bytes'] // 1024} KB a picture." if s else ""), "muted"),
        m.box(*([m.button("prepare", "Preparing..." if state["preparing"] else "Prepare (build the image)", "b")]
                if where["canPrepare"] else []),
              *([] if where["found"] else [m.button("check", "Check again", "c")]),
              m.button("start", "Start", "s"), m.button("stop", "Stop", "x"), m.button("look", "Save a picture", "p"), row=True),
        {"type": "input", "key": "type", "placeholder": "type into the program"},
        {"type": "input", "key": "ssh", "placeholder": "run it on another computer: ssh host (- for this one)"},
        m.text("\n".join(state["log"][-4:]), "muted"))


def publish():
    m.emit("changed", snapshot())
    if getattr(m.terminal, "open", False):
        m.terminal("Live window", view())


# -- the pipe to the container ----------------------------------------------------------------------
def send(event):
    p = proc
    if p:
        try:
            with lock:
                p.stdin.write((json.dumps(event) + "\n").encode())
                p.stdin.flush()
        except (OSError, ValueError):
            pass                                              # it just ended; the reader says so


def read_exact(f, n):
    out = b""
    while len(out) < n:
        part = f.read(n - len(out))
        if not part:
            raise EOFError
        out += part
    return out


def pump(p):
    try:
        while True:
            n, kind = struct.unpack(">IB", read_exact(p.stdout, 5))
            if n > 8_000_000:
                raise ValueError("unexpected data from the container")
            data = read_exact(p.stdout, n)
            if kind == ord("J"):
                picture[0] = data
                fresh.set()
                continue
            said = json.loads(data)
            if "ready" in said:
                if proc is p:
                    state.update(running=True, starting=False, w=said["w"], h=said["h"])
                    publish()
            elif "pong" in said:
                pongs.pop(said["pong"], threading.Event()).set()
            else:
                state["stats"] = said
    except (EOFError, ValueError, OSError):
        pass
    if proc is p:
        time.sleep(.2)                                        # its last words arrive on the other pipe
        stop("The program ended. " + " / ".join(state["log"][-3:]))


def errors(p):
    for raw in p.stderr:
        state["log"] = (state["log"] + [raw.decode("utf-8", "replace").rstrip()[-200:]])[-20:]


def pictures():
    """One picture on its way at a time: the page answers when it drew it, and only the newest one follows."""
    while True:
        fresh.wait()
        shown.wait(1)                                         # a page that was closed never answers
        fresh.clear()
        shown.clear()
        if state["running"] and time.time() - seen[0] < 4:
            m.emit("picture", None, raw=picture[0], socket=True)
        else:
            shown.set()


def idle():
    """Nobody looks: the container stops taking pictures."""
    while True:
        time.sleep(1)
        on = time.time() - seen[0] < 4
        if state["running"] and on != watching[0]:
            watching[0] = on
            send({"t": "watch", "on": on})


def start():
    global proc
    with starting:
        if state["running"]:
            return
        state.update(error="", starting=True, stats={}, log=[])
        picture[0], watching[0] = b"", True
        publish()
        try:
            cmd = check()
            if not cmd:
                raise RuntimeError(where["how"] + ".")
            # never: without the image Docker would look for one of that name on the internet
            p = proc = m.popen(cmd + ["run", "-i", "--rm", "--pull", "never", "--network", "none", "--memory", "300m", "--cpus", "2", IMAGE],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            threading.Thread(target=errors, args=(p,), daemon=True).start()
            threading.Thread(target=pump, args=(p,), daemon=True).start()
            end = time.time() + 30
            while state["starting"] and proc is p and time.time() < end:
                time.sleep(.05)
            if not state["running"]:
                raise RuntimeError("The program did not start: " + (" / ".join(state["log"][-3:]) or "no answer"))
        except Exception as e:
            stop(str(e))
            raise


def stop(why=""):
    global proc
    p, proc = proc, None
    state.update(running=False, starting=False, error=why)
    if p:
        try:
            with lock:
                p.stdin.close()                               # the container ends itself when its input closes
        except OSError:
            pass
        try:
            p.wait(timeout=6)
        except subprocess.TimeoutExpired:
            p.kill()
    publish()


# -- page, terminal, agent ------------------------------------------------------------------------
def act(event):
    if not state["running"]:
        raise RuntimeError("Start the program first.")
    send(event)


def ping():
    n, done, t = f"p{time.time_ns()}", threading.Event(), time.perf_counter()
    pongs[n] = done
    act({"t": "ping", "id": n})
    if not done.wait(5):
        pongs.pop(n, None)
        raise RuntimeError("no answer")
    return {"ms": round((time.perf_counter() - t) * 1000)}


def look():
    act({"t": "watch", "on": True})
    watching[0] = True                                        # idle() turns it off again
    time.sleep(.4)
    if not picture[0]:
        raise RuntimeError("There is no picture yet.")
    p = m.DATA / "look.jpg"
    p.write_bytes(picture[0])
    return p


def set_host(value):
    if value and not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.@:-]*", value):
        raise ValueError("That is not an ssh host name.")
    if state["running"]:
        stop()
    with m.exclusive():
        m.save("settings.json", {"ssh": value} if value else {})
    state["error"] = ""
    check()
    publish()


def call(p):
    name, a = p["method"], p.get("params") or {}
    if name == "input":
        if state["running"] and a.get("t") in ("move", "down", "up", "wheel", "key", "text"):
            send(a)
        return None
    if name == "watch":
        seen[0] = time.time()
        if a.get("first") and picture[0]:                     # a page that just opened gets the present picture at once
            shown.set()
            fresh.set()
        return None
    if name == "drawn":
        shown.set()
        return None
    if name == "ping":
        return ping()
    if name == "start":
        start()
    elif name == "prepare":
        if not where["canPrepare"]:
            check()
        if not state["preparing"] and where["canPrepare"]:
            state["preparing"] = True                              # a build takes longer than a page waits: it reports as it goes
            threading.Thread(target=prepare_reported, daemon=True).start()
    elif name == "stop":
        stop()
    elif name == "host":
        set_host(str(a.get("ssh", "")).strip())
    elif name == "state" and not state["running"]:
        check()
    return snapshot()


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    if name == "start":
        if not state["running"]:
            m.on_cancel(lambda: stop("Stopped."))
        start()
        return {"content": f"The program is running, {state['w']}x{state['h']}. The panel shows it; look saves a picture."}
    if name == "stop":
        stop()
        return {"content": "Stopped."}
    if name == "look":
        return {"content": f"Picture saved at {look()}"}
    if name == "click":
        for t in ("down", "up"):
            act({"t": t, "x": a["x"], "y": a["y"], "button": 1})
        return {"content": f"Clicked {a['x']},{a['y']}."}
    act({"t": "text", "text": str(a["text"])})
    return {"content": "Typed."}


def command(_):
    if not state["running"]:
        check()
    m.terminal.open = False
    m.terminal("Live window", view())


def ui_event(p):
    k, value = p.get("key"), p.get("value") or ""
    try:
        if p["type"] == "close":
            m.terminal.open = False
        elif k == "start":
            start()
        elif k == "prepare":
            prepare()
        elif k == "check":
            state["error"] = ""
            check()
            publish()
        elif k == "stop":
            stop()
        elif k == "look":
            m.request("ui/toast", text=f"Picture saved at {look()}")
        elif k == "ssh":
            set_host("" if value.strip() == "-" else value.strip())
        elif k == "type":
            act({"t": "text", "text": value + "\n"})
    except Exception as e:  # noqa: BLE001 - shown in the terminal view
        m.request("ui/toast", text=str(e))


# Mouse and keys must arrive in the order they were made; everything that can take long runs beside them.
call.slow = lambda p: p["method"] not in ("input", "watch", "drawn")
tool.slow = command.slow = ui_event.slow = lambda p: True
threading.Thread(target=pictures, daemon=True).start()
threading.Thread(target=idle, daemon=True).start()
m.serve({"app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event}, ordered=True)
