"""Twisted pot: one closed triangle mesh (outer wall, inner wall, rim, underside, inner floor). Millimetres, z up."""
import math
import struct

AROUND, LAYERS = 120, 48

# name: (label, unit, min, max, step, default)
PARAMS = {
    "width": ("Width", "mm", 20, 200, 1, 70), "depth": ("Depth", "mm", 20, 200, 1, 70), "height": ("Height", "mm", 10, 250, 1, 90),
    "lobes": ("Lobes", "", 3, 12, 1, 6), "ripple": ("Lobe depth", "", 0, 0.3, 0.01, 0.12), "twist": ("Twist", "deg", -180, 180, 1, 60),
    "flare": ("Flare", "x", 0.6, 1.6, 0.01, 1.25), "wall": ("Wall", "mm", 0.8, 6, 0.1, 2), "floor": ("Base", "mm", 0.8, 10, 0.1, 3),
}


def defaults():
    return {k: v[5] for k, v in PARAMS.items()}


def clean(values, base):
    """Apply values on top of base. Unknown names and non-numbers are errors; numbers are clamped to their range."""
    out = dict(base)
    for k, v in values.items():
        if k not in PARAMS:
            raise ValueError(f"unknown parameter {k}; known: {', '.join(PARAMS)}")
        v = float(v)
        if not math.isfinite(v):
            raise ValueError(f"{k} must be a number")
        _, _, lo, hi, step, _ = PARAMS[k]
        v = min(hi, max(lo, v))
        out[k] = int(round(v)) if step == 1 and k == "lobes" else round(v, 3)
    return out


def build(p):
    """Return (vertices, triangles, info)."""
    twist = math.radians(p["twist"])

    def shape(i, t):
        a = 2 * math.pi * i / AROUND
        r = (1 - p["ripple"] * (0.5 - 0.5 * math.cos(p["lobes"] * a))) * (1 + (p["flare"] - 1) * t)
        return r * math.cos(a + twist * t), r * math.sin(a + twist * t)

    height, floor = p["height"], min(p["floor"], p["height"] / 2)
    raw = [[shape(i, j / LAYERS) for i in range(AROUND)] for j in range(LAYERS + 1)]
    xs, ys = [x for ring in raw for x, _ in ring], [y for ring in raw for _, y in ring]
    sx, sy = p["width"] / (max(xs) - min(xs)), p["depth"] / (max(ys) - min(ys))
    mx, my = (max(xs) + min(xs)) / 2, (max(ys) + min(ys)) / 2
    ax, ay = -mx * sx, -my * sy                                   # where the turning axis lands

    def outer(i, t):
        x, y = shape(i, t)
        return (x - mx) * sx, (y - my) * sy

    narrowest = min(math.hypot(x - mx, y - my) * min(sx, sy) for ring in raw for x, y in ring)
    wall = min(p["wall"], narrowest * 0.45)

    def inner(i, t):
        x, y = outer(i, t)
        d = math.hypot(x - ax, y - ay)
        k = (d - wall) / d
        return ax + (x - ax) * k, ay + (y - ay) * k

    verts, tris = [], []

    def ring(fn, z, t):
        start = len(verts)
        verts.extend((*fn(i, t), z) for i in range(AROUND))
        return start

    def band(a, b, flip=False):
        for i in range(AROUND):
            j = (i + 1) % AROUND
            for tri in ((a + i, a + j, b + j), (a + i, b + j, b + i)):
                tris.append(tri[::-1] if flip else tri)

    def cap(start, z, flip=False):
        c = len(verts)
        verts.append((ax, ay, z))
        for i in range(AROUND):
            tri = (c, start + i, start + (i + 1) % AROUND)
            tris.append(tri[::-1] if flip else tri)

    out = [ring(outer, height * j / LAYERS, j / LAYERS) for j in range(LAYERS + 1)]
    zs = [floor + (height - floor) * j / LAYERS for j in range(LAYERS + 1)]
    ins = [ring(inner, z, z / height) for z in zs]
    for j in range(LAYERS):
        band(out[j], out[j + 1])
        band(ins[j], ins[j + 1], flip=True)
    band(out[-1], ins[-1])                                        # rim
    cap(out[0], 0.0, flip=True)                                   # underside faces down
    cap(ins[0], floor)                                            # inner floor faces up
    volume = 0.0
    for a, b, c in tris:
        (x1, y1, z1), (x2, y2, z2), (x3, y3, z3) = verts[a], verts[b], verts[c]
        volume += (x1 * (y2 * z3 - y3 * z2) - x2 * (y1 * z3 - y3 * z1) + x3 * (y1 * z2 - y2 * z1)) / 6
    size = [round(max(v[k] for v in verts) - min(v[k] for v in verts), 2) for k in range(3)]
    return verts, tris, {"size": size, "triangles": len(tris), "cm3": round(volume / 1000, 1), "wall": round(wall, 2)}


def stl(verts, tris):
    out = bytearray(b"Twisted pot, millimetres".ljust(80, b" "))
    out += struct.pack("<I", len(tris))
    for t in tris:
        a, b, c = (verts[i] for i in t)
        u, v = [b[k] - a[k] for k in range(3)], [c[k] - a[k] for k in range(3)]
        n = (u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0])
        d = math.hypot(*n) or 1.0
        out += struct.pack("<12fH", *(x / d for x in n), *a, *b, *c, 0)
    return bytes(out)
