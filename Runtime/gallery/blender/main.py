"""Blender: driven in the background, the result is a picture.
The scene is one small JSON that the panel, the terminal and the agent all change. Blender only runs while it renders."""
import os
import re
import subprocess
import threading
import time

import muxapp as m

m.contain()
DEFAULT = {"object": "monkey", "color": "#2f6db0", "metallic": 0.1, "roughness": 0.35, "orbit": 30, "height": 18,
           "distance": 7.0, "lens": 50, "sun": 3.0, "sun_angle": 35, "samples": 24, "size": 640}
LIMITS = {"metallic": (0, 1), "roughness": (0, 1), "orbit": (-180, 180), "height": (2, 85), "distance": (3, 20),
          "lens": (20, 120), "sun": (0, 12), "sun_angle": (-180, 180), "samples": (4, 128), "size": (240, 1280)}
OBJECTS = ["monkey", "torus", "sphere", "cube"]
state = {"running": False, "progress": 0.0, "step": "", "error": "", "log": [], "by": ""}
proc, stopping, lock = None, False, threading.Lock()


def scene():
    return {**DEFAULT, **m.load("scene.json", {})}


def find():
    path, how = m.find("MUX_BRIDGE_BLENDER", ["blender"], ["blender-launcher.exe", "blender.exe"], "Blender",
                       [("ProgramFiles", "Blender Foundation/*/blender.exe"), ("/Applications", "Blender.app/Contents/MacOS/Blender")])
    if path and path.lower().endswith("blender-launcher.exe"):        # the launcher does not wait for the work to finish
        path = path[:-len("blender-launcher.exe")] + "blender.exe"
    return path, how


program = find()


def exe():
    global program
    if not program[0]:
        program = find()                                              # it may have been installed since
    if not program[0]:
        raise RuntimeError(f"Blender is not installed ({program[1]}).")
    return program[0]


def snapshot():
    last = m.setting("last.json", {})
    return {**state, "scene": scene(), "objects": OBJECTS, "limits": LIMITS, "seconds": last.get("seconds"),
            "image": m.url(last["image"]) if last.get("image") else None,
            "program": {"found": bool(program[0]), "path": program[0], "how": program[1]}}


def view():
    s, last = scene(), m.setting("last.json", {})
    note = state["error"] or (f"last render took {last['seconds']} s: {m.DATA / last['image']}" if last.get("image") else "not rendered yet")
    return m.box(
        m.text(f"{s['object']}  {s['color']}  orbit {s['orbit']}  sun {s['sun']}  {s['samples']} samples", bold=True),
        {"type": "progress", "value": round(state["progress"], 3), "label": state["step"]},
        m.text(note if program[0] else f"Blender is not installed ({program[1]}).", "error" if state["error"] or not program[0] else "muted"),
        m.box(m.button("render", "Render", "r"), m.button("orbit", "Turn 30 degrees", "t"), m.button("next", "Next object", "n"),
              m.button("stop", "Stop", "x"), row=True),
        {"type": "input", "key": "set", "placeholder": "change a setting, for example: samples 64"},
        m.text("\n".join(state["log"][-5:]), "muted"))


def publish():
    m.emit("changed", snapshot())
    if getattr(m.terminal, "open", False):
        m.terminal("Blender", view())


def change(changes):
    new = {}
    for k, v in (changes or {}).items():
        if k == "object":
            if v not in OBJECTS:
                raise ValueError(f"object must be one of {', '.join(OBJECTS)}")
        elif k == "color":
            if not re.fullmatch(r"#[0-9a-fA-F]{6}", str(v)):
                raise ValueError("color must look like #2f6db0")
        elif k in LIMITS:
            lo, hi = LIMITS[k]
            v = max(lo, min(hi, float(v)))
            v = int(v) if k in ("samples", "size", "orbit", "height", "lens", "sun_angle") else round(v, 2)
        else:
            raise ValueError(f"unknown setting {k}; known: {', '.join(DEFAULT)}")
        new[k] = v
    with m.exclusive():
        m.save("scene.json", {**scene(), **new})
    publish()
    return scene()


def begin(by):
    """Refuses at once when it cannot render, so the panel and the agent see why."""
    global stopping
    with lock:
        if state["running"]:
            raise RuntimeError("a render is already running")
        exe()
        m.heavy.take()
        stopping = False
        state.update(running=True, progress=.02, step="starting Blender", error="", log=[], by=by)


def render():
    global proc
    started = time.time()
    job, tmp, image = f"job-{os.getpid()}.json", m.DATA / f"new-{os.getpid()}.png", f"render-{time.time_ns() // 1000000}.png"
    try:
        publish()
        m.save(job, scene())
        proc = m.popen([exe(), "--background", "--factory-startup", "--python-exit-code", "1", "--python", m.HERE / "scene.py", "--",
                        m.DATA / job, tmp], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, cwd=m.DATA)
        if stopping:
            proc.kill()
        last = 0
        for raw in proc.stdout:
            line = raw.decode("utf-8", "replace").rstrip()
            if not line:
                continue
            state["log"] = (state["log"] + [line[-160:]])[-30:]
            at = re.search(r"Sample (\d+)/(\d+)", line)
            if at:
                state.update(progress=.15 + .8 * int(at[1]) / int(at[2]), step=f"sample {at[1]} of {at[2]}")
            elif "MUX scene built" in line:
                state.update(progress=.15, step="scene built")
            if time.time() - last > .25:
                last = time.time()
                publish()
        code = proc.wait(timeout=30)
        if stopping:
            raise RuntimeError("Stopped.")
        if code or not tmp.is_file():
            raise RuntimeError(f"Blender ended with code {code}. Its last lines are under Terminal.")
        tmp.replace(m.DATA / image)                                   # a new name each time: a page may still be reading the old picture
        with m.exclusive():
            m.save("last.json", {"image": image, "seconds": round(time.time() - started, 1)})
        for old in m.DATA.glob("render-*.png"):
            if old.name != image:
                try:
                    old.unlink()
                except OSError:
                    pass                                              # still being read; the next render removes it
        state.update(progress=1, step="done")
    except Exception as e:
        state.update(error=str(e), step="", progress=0)
        raise
    finally:
        if proc and proc.poll() is None:
            proc.kill()
        proc = None
        tmp.unlink(missing_ok=True)
        (m.DATA / job).unlink(missing_ok=True)
        state.update(running=False)
        m.heavy.drop()
        publish()
    return m.setting("last.json", {})


def background():
    begin("you")

    def run():
        try:
            render()
        except Exception:  # noqa: BLE001 - state["error"] has it, and the panel shows it
            pass
    threading.Thread(target=run, daemon=True).start()


def stop():
    global stopping
    if state["running"]:
        stopping = True
        state["step"] = "stopping"
        if proc:
            proc.kill()


def call(p):
    global program
    name, a = p["method"], p.get("params") or {}
    if name == "state" and not program[0]:
        program = find()
    elif name == "set":
        change(a)
    elif name == "render":
        background()
    elif name == "stop":
        stop()
    return snapshot()


def tool(p):
    name, a = p["name"], p.get("arguments") or {}
    if name == "scene":
        return {"content": f"{scene()}\nBlender: {program[0] or program[1]}"}
    if name == "set_scene":
        return {"content": f"The scene is now {change(a.get('changes') or a)}"}
    begin("the agent")
    m.on_cancel(stop)
    r = render()
    return {"content": f"Rendered {m.DATA / r['image']} in {r['seconds']} s. The panel shows it."}


def command(_):
    m.terminal.open = False                                           # open it again even if the user closed it
    m.terminal("Blender", view())


def ui_event(p):
    k, s = p.get("key"), scene()
    try:
        if p["type"] == "close":
            m.terminal.open = False
        elif k == "render":
            background()
        elif k == "orbit":
            change({"orbit": (s["orbit"] + 30 + 180) % 360 - 180})
        elif k == "next":
            change({"object": OBJECTS[(OBJECTS.index(s["object"]) + 1) % len(OBJECTS)]})
        elif k == "stop":
            stop()
        elif k == "set":
            name, _, value = p["value"].strip().replace("=", " ").partition(" ")
            change({name: value.strip()})
    except Exception as e:  # noqa: BLE001 - shown in the terminal view
        m.request("ui/toast", text=str(e))


m.watch(m.DATA / "scene.json", publish)                               # another Mux on this install changed the scene
m.watch(m.DATA / "last.json", publish)                                # or rendered it
m.serve({"app/call": call, "tool/call": tool, "command/run": command, "ui/event": ui_event})
