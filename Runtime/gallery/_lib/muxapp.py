"""Shared by the extensions that come with Mux: JSON-RPC on stdio, the data folder, finding and containing other programs.
Mux copies this file into an extension when it is opened, so every folder is complete on its own."""
import atexit
import base64
import contextlib
import itertools
import json
import os
import shutil
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
NAME = HERE.name
WINDOWS = os.name == "nt"
NOWINDOW = 0x08000000 if WINDOWS else 0            # no console window, so nothing can take the focus

sys.stdin.reconfigure(encoding="utf-8")
_lock, _ids, _job, _waiting = threading.Lock(), itertools.count(1), [], {}
# The first message is initialize; it says where the app keeps its files. Everything else can rely on DATA from the start.
_first = json.loads(sys.stdin.readline() or '{"method": "initialize"}')
DATA = Path((_first.get("params") or {}).get("dataDir") or HERE / "data")
DATA.mkdir(parents=True, exist_ok=True)
FOLDERS = (_first.get("params") or {}).get("folders") or []    # where agents may work; the user may choose any folder


# -- stopping a request -------------------------------------------------------------------------
# The user pressed Esc or stopped the turn: Mux sends $/cancelRequest with the request's id. A handler that does
# something long registers what ends it.
_requests, _here, _cancel = {}, threading.local(), threading.Lock()


def on_cancel(stop):
    """Run stop() when the request being handled on this thread is cancelled (at once if it already was)."""
    entry = _requests.get(getattr(_here, "rid", None))
    if not entry:
        return
    with _cancel:
        if not entry[0]:
            entry[1].append(stop)
            return
    stop()


def cancelled():
    entry = _requests.get(getattr(_here, "rid", None))
    return bool(entry and entry[0])


def cancel(rid):
    entry = _requests.get(rid)
    if not entry:
        return
    with _cancel:
        entry[0], stops, entry[1] = True, entry[1], []

    def run():                                               # beside the reader: ending a program can take a moment
        for stop in stops:
            try:
                stop()
            except Exception as e:  # noqa: BLE001 - logged; the other stops still run
                print(f"cancel: {e}", file=sys.stderr, flush=True)
    threading.Thread(target=run, daemon=True).start()


def end_tree(pid):
    """End a program this app started, and what that program started."""
    if WINDOWS:
        subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], stdin=subprocess.DEVNULL, capture_output=True, creationflags=NOWINDOW)
        return
    for child in subprocess.run(["pgrep", "-P", str(pid)], stdin=subprocess.DEVNULL, capture_output=True, text=True).stdout.split():
        end_tree(int(child))
    with contextlib.suppress(OSError):
        os.kill(pid, 9)


# -- the protocol ------------------------------------------------------------------------------
def send(msg):
    with _lock:
        sys.stdout.write(json.dumps({"jsonrpc": "2.0", **msg}) + "\n")
        sys.stdout.flush()


def request(method, **params):
    send({"id": f"e{next(_ids)}", "method": method, "params": params})


def ask(method, timeout=20, **params):
    """A request whose answer matters."""
    rid, done = f"a{next(_ids)}", threading.Event()
    _waiting[rid] = [done, None]
    send({"id": rid, "method": method, "params": params})
    ok, reply = done.wait(timeout), _waiting.pop(rid)[1]
    if not ok or "error" in reply:
        raise RuntimeError(reply["error"]["message"] if ok else f"no answer to {method}")
    return reply["result"]


def emit(event, data=None, raw=None, socket=False):
    """Push to the open panels: useEvent(host, 'ext:<name>/<event>'), or host.connect() with socket=True (pictures)."""
    extra = {"base64": base64.b64encode(raw).decode()} if raw is not None else {}
    send({"method": "app/emit", "params": {"event": event, "data": data, **({"socket": True} if socket else {}), **extra}})


def serve(handlers, ordered=False):
    """method -> fn(params). Every request runs on its own thread, so a long job does not stop the panel.
    ordered: app calls run one after another, in the order they were sent, except those a handler marks with @slow."""
    def run(fn, m):
        rid = _here.rid = m.get("id")
        try:
            if fn is None:
                raise LookupError(f"unknown method {m['method']}")
            result = fn(m.get("params") or {})
            if rid is not None:
                send({"id": rid, "result": result if result is not None else {}})
        except Exception as e:  # noqa: BLE001 - the text goes to the panel or the agent
            if rid is not None:
                send({"id": rid, "error": {"code": 1, "message": str(e)}})
            elif fn is not None:
                print(f"{m['method']}: {e}", file=sys.stderr, flush=True)
        finally:
            _requests.pop(rid, None)

    run(handlers.get("initialize", lambda _: None), _first)
    for line in sys.stdin:                                   # ends when the host closes the pipe or dies
        m = json.loads(line)
        if m.get("method") is None:
            if m.get("id") in _waiting:
                _waiting[m["id"]][1] = m
                _waiting[m["id"]][0].set()
            elif "error" in m:
                print("host:", m["error"].get("message"), file=sys.stderr, flush=True)
            continue
        fn, p = handlers.get(m["method"]), m.get("params") or {}
        if m["method"] == "$/cancelRequest":
            cancel(p.get("id"))
            continue
        if m.get("id") is not None:
            _requests[m["id"]] = [False, []]                  # here, so that a cancel that follows at once finds it
        if ordered and not (fn and getattr(fn, "slow", lambda _: False)(p)):
            run(fn, m)
        else:
            threading.Thread(target=run, args=(fn, m), daemon=True).start()


# -- two Mux windows on one install: each runs its own process of this app on the same files ------
@contextlib.contextmanager
def exclusive():
    """One process at a time. Read the file again inside it before changing it."""
    with open(DATA / ".lock", "a+b") as f:
        if WINDOWS:
            import msvcrt
            f.seek(0)
            for _ in range(200):
                try:
                    msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
                    break
                except OSError:
                    time.sleep(0.05)
            else:
                raise RuntimeError("its files are busy")
            try:
                yield
            finally:
                f.seek(0)
                msvcrt.locking(f.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            fcntl.flock(f, fcntl.LOCK_EX)
            yield


def watch(path, changed, every=1.0):
    """Call changed() when another process wrote the file."""
    def stamp():
        try:
            return path.stat().st_mtime_ns
        except OSError:
            return 0

    def loop():
        last = stamp()
        while True:
            time.sleep(every)
            now = stamp()
            if now != last:
                try:
                    changed()
                    last = now
                except Exception as e:  # noqa: BLE001 - a half-written or locked file: the next change tries again
                    print(f"watch: {e}", file=sys.stderr, flush=True)
    threading.Thread(target=loop, daemon=True).start()


# -- the other program --------------------------------------------------------------------------
def registry(exe_names=(), display=None):
    """Windows only: App Paths, then the uninstall list. Yields (path, how)."""
    if not WINDOWS:
        return
    import winreg
    hives = (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE)
    for hive in hives:
        for exe in exe_names:
            try:
                key = rf"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}"
                yield winreg.QueryValue(hive, key).strip('"'), "Windows App Paths registry"
            except OSError:
                pass
    if not display:
        return
    for hive in hives:
        for branch in (r"SOFTWARE\Microsoft\Windows", r"SOFTWARE\WOW6432Node\Microsoft\Windows"):
            try:
                key = winreg.OpenKey(hive, branch + r"\CurrentVersion\Uninstall")
                for i in range(winreg.QueryInfoKey(key)[0]):
                    sub = winreg.OpenKey(key, winreg.EnumKey(key, i))
                    try:
                        if not winreg.QueryValueEx(sub, "DisplayName")[0].startswith(display):
                            continue
                        try:
                            folder = winreg.QueryValueEx(sub, "InstallLocation")[0].strip('"')
                        except OSError:                       # some installers only register an icon
                            folder = str(Path(winreg.QueryValueEx(sub, "DisplayIcon")[0].split(",")[0].strip('"')).parent)
                    except OSError:
                        continue
                    for exe in exe_names:
                        yield str(Path(folder) / exe), "Windows uninstall registry"
            except OSError:
                pass


def find(env, commands, exe_names=(), display=None, globs=()):
    """(path, how) or (None, why). Order: override variable, PATH, registry, usual folders."""
    if os.environ.get(env):
        p = os.environ[env]
        return (p, f"the {env} variable") if Path(p).is_file() else (None, f"{env} points to a file that does not exist")
    for c in commands:
        p = shutil.which(c)
        if p:
            return p, "PATH"
    for p, how in registry(exe_names, display):
        if Path(p).is_file():
            return p, how
    for base, pattern in globs:
        root = os.environ.get(base) or base
        for p in sorted(Path(root).glob(pattern), reverse=True) if Path(root).is_dir() else []:
            return str(p), "the usual install folder"
    return None, f"not found: looked at {env}, PATH, the registry and the usual folders"


# -- processes ----------------------------------------------------------------------------------
def contain():
    """Every process this one starts dies with it: turned off, reloaded, crashed or killed.
    Windows: put ourselves into a kill-on-close job; children inherit it and the only handle is ours."""
    if not WINDOWS:
        # Our own process group, and a small guard outside it: it holds a pipe that closes when this process ends in any way.
        import signal
        try:
            os.setsid()
        except PermissionError:                              # already the leader of a group
            pass
        group = os.getpgrp()
        if group != os.getpid():
            return
        gone, _held = os.pipe()
        _job.append(_held)
        if os.fork() == 0:
            os.setsid()
            os.close(_held)
            for fd in (0, 1, 2):
                os.close(fd)
            os.read(gone, 1)
            for sig in (signal.SIGTERM, signal.SIGKILL):
                try:
                    os.killpg(group, sig)
                except OSError:
                    break
                time.sleep(1)
            os._exit(0)
        os.close(gone)
        return
    import ctypes
    from ctypes import wintypes as w
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.CreateJobObjectW.restype = w.HANDLE
    k.GetCurrentProcess.restype = w.HANDLE
    k.AssignProcessToJobObject.argtypes = (w.HANDLE, w.HANDLE)
    k.SetInformationJobObject.argtypes = (w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD)

    class Basic(ctypes.Structure):
        _fields_ = [("a", ctypes.c_int64), ("b", ctypes.c_int64), ("flags", w.DWORD), ("c", ctypes.c_size_t),
                    ("d", ctypes.c_size_t), ("e", w.DWORD), ("f", ctypes.c_size_t), ("g", w.DWORD), ("h", w.DWORD)]

    class Extended(ctypes.Structure):
        _fields_ = [("basic", Basic), ("io", ctypes.c_uint64 * 6), ("m", ctypes.c_size_t * 4)]

    job = k.CreateJobObjectW(None, None)
    info = Extended()
    info.basic.flags = 0x2000                                                   # KILL_ON_JOB_CLOSE
    if not (job and k.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info))
            and k.AssignProcessToJobObject(job, k.GetCurrentProcess())):
        print("job object failed: children may outlive this bridge", file=sys.stderr, flush=True)
    _job.append(job)


def popen(cmd, **kw):
    kw.setdefault("stdin", subprocess.DEVNULL)
    kw.setdefault("creationflags", NOWINDOW)
    return subprocess.Popen([str(c) for c in cmd], **kw)


def alive(pid):
    if not WINDOWS:
        try:
            os.kill(pid, 0)
            return True
        except OSError:
            return False
    import ctypes
    k = ctypes.windll.kernel32
    h = k.OpenProcess(0x1000, False, pid)
    if not h:
        return False
    code = ctypes.c_ulong()
    k.GetExitCodeProcess(h, ctypes.byref(code))
    k.CloseHandle(h)
    return code.value == 259


class Heavy:
    """At most one heavy program runs at a time, over all bridges. A dead owner's claim is ignored."""
    path = DATA.parent / "heavy.lock"
    mine = threading.Lock()

    def take(self, wait=0.0):
        if not self.mine.acquire(timeout=max(wait, 0.01)):
            raise RuntimeError("this bridge is still busy with the last job")
        end = time.time() + wait
        while True:
            try:
                fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
                os.write(fd, json.dumps({"owner": NAME, "pid": os.getpid()}).encode())
                os.close(fd)
                return self
            except FileExistsError:
                try:
                    o = json.loads(self.path.read_text())
                except (OSError, ValueError):
                    o = {"owner": "?", "pid": 0}
                    time.sleep(0.2)
                if not alive(o["pid"]):
                    self.path.unlink(missing_ok=True)
                    continue
                if time.time() > end:
                    self.mine.release()
                    raise RuntimeError(f"'{o['owner']}' is running a heavy program. Stop it first; this PC runs one at a time.")
                time.sleep(0.3)

    def drop(self):
        try:
            if json.loads(self.path.read_text()).get("pid") == os.getpid():
                self.path.unlink()
        except (OSError, ValueError):
            pass
        if self.mine.locked():
            self.mine.release()

    def __enter__(self):
        return self

    def __exit__(self, *a):
        self.drop()


heavy = Heavy()
atexit.register(heavy.drop)


class Unreadable(RuntimeError):
    """A file is there but cannot be read. Never go on with a default then: saving that would replace what the user made."""


def load(name, default):
    """What was saved, or default when nothing was. Raises Unreadable, after a second of trying, instead of guessing."""
    path, why = DATA / name, None
    for _ in range(20):                                      # half-written, or held by a scanner: usually gone in a moment
        try:
            return json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            return default
        except (OSError, ValueError) as e:
            why = e
            time.sleep(0.05)
    raise Unreadable(f"{name} cannot be read, so nothing was changed. The file was left as it is: {path} ({why})")


def setting(name, default):
    """Like load, for small things the user can simply set again."""
    try:
        return load(name, default)
    except Unreadable as e:
        print(e, file=sys.stderr, flush=True)
        return default


def save(name, value):
    path = DATA / name
    try:
        json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        pass
    except (OSError, ValueError):                            # not ours to throw away
        path.replace(DATA / f"{name}.broken-{time.time_ns()}")
    tmp = DATA / (name + ".tmp")
    tmp.write_text(json.dumps(value, indent=1), encoding="utf-8")
    for attempt in range(20):                                # a scanner or another process can hold the file for a moment
        try:
            tmp.replace(DATA / name)
            return
        except PermissionError:
            if attempt == 19:
                raise
            time.sleep(0.05)


def url(path):
    """A file in the data folder, for the page: host.dataUrl(it)."""
    p = DATA / path
    return f"{p.relative_to(DATA).as_posix()}?v={p.stat().st_mtime_ns}" if p.is_file() else None


def terminal(title, view):
    if not getattr(terminal, "open", False):
        terminal.open = True

        def show():                                          # on a thread: the answer comes in through the caller's own loop
            try:
                ask("ui/open", id="view", title=title, view=view)
            except RuntimeError as e:
                terminal.open = False
                print(f"terminal view: {e}", file=sys.stderr, flush=True)
        threading.Thread(target=show, daemon=True).start()
    else:
        request("ui/update", id="view", view=view)


def box(*children, row=False, gap=0):
    return {"type": "box", "dir": "row" if row else "col", "gap": gap or (2 if row else 0), "children": list(children)}


def text(t, color=None, bold=False):
    return {"type": "text", "text": str(t), **({"color": color} if color else {}), **({"bold": True} if bold else {})}


def button(key, label, hotkey):
    return {"type": "button", "key": key, "label": label, "hotkey": hotkey}
