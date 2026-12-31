"""A small ordinary desktop program (Tk): draw with the mouse, type, press buttons. It knows nothing about streaming."""
import sys
import tkinter as tk

W, H = int(sys.argv[1]), int(sys.argv[2])
root = tk.Tk()
root.title("Sketch")
root.geometry(f"{W}x{H}+0+0")
bar = tk.Frame(root)
bar.pack(fill="x")
colors, ink = ["#1f3a5f", "#b23a32", "#2f7a4b"], [0]
count, moving = tk.IntVar(value=0), tk.BooleanVar(value=False)
label = tk.Label(bar, text="Clicks: 0", font=("DejaVu Sans", 13), width=10)


def press():
    count.set(count.get() + 1)
    label.config(text=f"Clicks: {count.get()}")


tk.Button(bar, text="Count", font=("DejaVu Sans", 13), command=press).pack(side="left", padx=4, pady=4)
label.pack(side="left")
tk.Button(bar, text="Clear", font=("DejaVu Sans", 13), command=lambda: canvas.delete("ink")).pack(side="left", padx=4)
tk.Checkbutton(bar, text="Animate", font=("DejaVu Sans", 13), variable=moving).pack(side="left", padx=8)
entry = tk.Entry(bar, font=("DejaVu Sans", 13), width=24)
entry.pack(side="left", padx=4)
canvas = tk.Canvas(root, bg="white", highlightthickness=0)
canvas.pack(fill="both", expand=True)
probe = canvas.create_rectangle(W - 60, 10, W - 10, 60, fill="#000000", outline="")
ball = canvas.create_oval(20, 420, 80, 480, fill="#86570d", outline="")
last, flip, step = [None], [0], [6]


def down(e):
    last[0] = (e.x, e.y)
    flip[0] ^= 1                                       # the square flips on every press: used to measure the delay
    canvas.itemconfig(probe, fill="#ffffff" if flip[0] else "#000000", outline="#000000")


def drag(e):
    canvas.create_line(*last[0], e.x, e.y, width=4, fill=colors[ink[0]], capstyle="round", tags="ink")
    last[0] = (e.x, e.y)


canvas.bind("<Button-1>", down)
canvas.bind("<B1-Motion>", drag)
canvas.bind("<Button-3>", lambda e: ink.__setitem__(0, (ink[0] + 1) % 3))


def tick():
    if moving.get():
        x0, _, x1, _ = canvas.coords(ball)
        if x1 > canvas.winfo_width() - 5 or x0 < 5:
            step[0] = -step[0]
        canvas.move(ball, step[0], 0)
    root.after(16, tick)


entry.focus_set()
tick()
root.mainloop()
