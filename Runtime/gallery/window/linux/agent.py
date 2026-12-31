"""Inside the container: a virtual display, a small program, its picture out on stdout, mouse and keys in on stdin.
No network port is opened. Out: 4-byte big-endian length, 1 byte kind (J picture, M json), payload."""
import io
import json
import os
import struct
import subprocess
import sys
import threading
import time
import zlib

W, H = 800, 560
os.environ["DISPLAY"] = ":99"
kids = [subprocess.Popen(["Xvfb", ":99", "-screen", "0", f"{W}x{H}x24", "-nolisten", "tcp"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)]
for _ in range(200):
    if os.path.exists("/tmp/.X11-unix/X99"):
        break
    time.sleep(0.05)
kids.append(subprocess.Popen([sys.executable, "/sketch.py", str(W), str(H)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=sys.stderr))
# one xdotool process for all input: starting one per event costs more than the event
xdo = subprocess.Popen(["xdotool", "-"], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True)
kids.append(xdo)
from PIL import ImageGrab  # noqa: E402

out, lock = sys.stdout.buffer, threading.Lock()
watching, wake = [True], threading.Event()
KEYS = {"Enter": "Return", "Backspace": "BackSpace", "Tab": "Tab", "Escape": "Escape", "ArrowLeft": "Left", "ArrowRight": "Right",
        "ArrowUp": "Up", "ArrowDown": "Down", "Delete": "Delete", "Home": "Home", "End": "End", " ": "space"}


def send(kind, data):
    with lock:
        out.write(struct.pack(">IB", len(data), ord(kind)) + data)
        out.flush()


def cmd(line):
    xdo.stdin.write(line + "\n")
    xdo.stdin.flush()


def xy(e):
    return f"{max(0, min(W - 1, int(e['x'])))} {max(0, min(H - 1, int(e['y'])))}"


def inputs():
    for line in sys.stdin:
        e = json.loads(line)
        t = e["t"]
        if t == "move":
            cmd(f"mousemove {xy(e)}")
        elif t == "down":
            cmd(f"mousemove {xy(e)}\nmousedown {int(e.get('button', 1))}")
        elif t == "up":
            cmd(f"mousemove {xy(e)}\nmouseup {int(e.get('button', 1))}")
        elif t == "wheel":
            cmd(f"click {4 if e['dy'] < 0 else 5}")
        elif t == "key":
            k = e["key"]
            name = KEYS.get(k) or (f"U{ord(k):04X}" if len(k) == 1 else None)
            if name:
                mods = "".join(m + "+" for m in ("ctrl", "alt") if e.get(m))
                cmd(f"key {mods}{name}")
        elif t == "text":
            for ch in e["text"][:2000]:
                cmd("key " + ("Return" if ch == "\n" else f"U{ord(ch):04X}"))
                time.sleep(0.004)
        elif t == "watch":
            watching[0] = e["on"]
        elif t == "ping":
            send("M", json.dumps({"pong": e["id"]}).encode())
        elif t == "quit":
            break
        wake.set()
    os._exit(0)                        # the pipe closed: the container ends with this process


threading.Thread(target=inputs, daemon=True).start()
send("M", json.dumps({"ready": True, "w": W, "h": H}).encode())
last, frames, grab_ms, enc_ms = None, 0, 0.0, 0.0
while True:
    started = time.perf_counter()
    if watching[0]:
        img = ImageGrab.grab(xdisplay=":99")
        t1 = time.perf_counter()
        sig = zlib.adler32(img.tobytes())
        if sig != last:
            last = sig
            buf = io.BytesIO()
            img.save(buf, "JPEG", quality=70)
            frames += 1
            grab_ms += (t1 - started) * 1000
            enc_ms += (time.perf_counter() - t1) * 1000
            send("J", buf.getvalue())
            if frames % 30 == 0:
                send("M", json.dumps({"grab_ms": round(grab_ms / 30, 1), "encode_ms": round(enc_ms / 30, 1), "bytes": buf.tell()}).encode())
                grab_ms = enc_ms = 0.0
    wake.wait(max(0.004, 1 / 30 - (time.perf_counter() - started)) if watching[0] else 1)
    wake.clear()
