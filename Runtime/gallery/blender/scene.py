"""Runs inside Blender: blender --background --factory-startup --python scene.py -- scene.json out.png
Builds the whole scene from the JSON, renders, and prints MUX lines the bridge reads."""
import json
import math
import sys

import bpy

src, out = sys.argv[sys.argv.index("--") + 1:][:2]
s = json.loads(open(src, encoding="utf-8").read())
bpy.ops.wm.read_factory_settings(use_empty=True)
sc = bpy.context.scene


def linear(hex_):
    c = [int(hex_[i:i + 2], 16) / 255 for i in (1, 3, 5)]
    return [x / 12.92 if x <= .04045 else ((x + .055) / 1.055) ** 2.4 for x in c] + [1.0]


def material(name, color, metallic, rough):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    b = m.node_tree.nodes["Principled BSDF"]
    b.inputs["Base Color"].default_value = linear(color)
    b.inputs["Metallic"].default_value = metallic
    b.inputs["Roughness"].default_value = rough
    return m


kind = s["object"]
if kind == "monkey":
    bpy.ops.mesh.primitive_monkey_add(size=2.2)
elif kind == "torus":
    bpy.ops.mesh.primitive_torus_add(major_radius=1.0, minor_radius=.38, major_segments=96, minor_segments=32)
elif kind == "sphere":
    bpy.ops.mesh.primitive_uv_sphere_add(radius=1.2, segments=96, ring_count=48)
else:
    bpy.ops.mesh.primitive_cube_add(size=1.9)
obj = bpy.context.object
if kind == "cube":
    mod = obj.modifiers.new("bevel", "BEVEL")
    mod.width, mod.segments = .12, 5
else:
    bpy.ops.object.shade_smooth()
if kind == "monkey":
    obj.modifiers.new("sub", "SUBSURF").render_levels = 2
obj.data.materials.append(material("object", s["color"], s["metallic"], s["roughness"]))
bpy.context.view_layer.update()
dg = bpy.context.evaluated_depsgraph_get()
low = min((obj.matrix_world @ v.co).z for v in obj.evaluated_get(dg).data.vertices)
bpy.ops.mesh.primitive_plane_add(size=40, location=(0, 0, low))
bpy.context.object.data.materials.append(material("floor", "#d9d5cc", 0, .8))

a, h, d = math.radians(s["orbit"]), math.radians(s["height"]), s["distance"]
cam = bpy.data.objects.new("camera", bpy.data.cameras.new("camera"))
cam.location = (d * math.cos(h) * math.sin(a), -d * math.cos(h) * math.cos(a), d * math.sin(h))
cam.rotation_euler = (-cam.location).to_track_quat("-Z", "Y").to_euler()
cam.data.lens = s["lens"]
sc.collection.objects.link(cam)
sc.camera = cam

sun = bpy.data.objects.new("sun", bpy.data.lights.new("sun", "SUN"))
sun.data.energy = s["sun"]
sun.data.angle = math.radians(8)
sun.rotation_euler = (math.radians(48), 0, math.radians(s["sun_angle"]))
sc.collection.objects.link(sun)
sc.world = bpy.data.worlds.new("world")
sc.world.use_nodes = True
bg = sc.world.node_tree.nodes["Background"]
bg.inputs["Color"].default_value = (.55, .58, .62, 1)
bg.inputs["Strength"].default_value = .6

sc.render.engine = "CYCLES"
sc.cycles.device = "CPU"                      # the graphics card may be busy with something else
sc.cycles.samples = s["samples"]
sc.cycles.use_denoising = True
sc.render.resolution_x, sc.render.resolution_y = s["size"], s["size"] * 3 // 4
sc.render.threads_mode, sc.render.threads = "FIXED", 6
sc.render.filepath = out
print("MUX scene built", flush=True)
bpy.ops.render.render(write_still=True)
print("MUX done", flush=True)
