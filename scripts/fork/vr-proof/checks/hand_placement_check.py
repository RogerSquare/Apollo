"""Checks, in DirectXMath's conventions (row vectors, p @ M), the sums driver-pythia.patch uses to place the
tracked point from SteamVR's Touch pose: both hands, the adjustment on top, and the glove staying on the gun.

    python hand_placement_check.py      needs numpy, and SteamVR installed in its usual folder

Every line it prints should end in True. It reads SteamVR's pose file from this PC; nothing of it is kept here."""
import math, sys
import numpy as np
import os
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from glb_poses import poses
rad = math.radians

def rx(a): c, s = math.cos(a), math.sin(a); return np.array([[1, 0, 0], [0, c, s], [0, -s, c]])
def ry(a): c, s = math.cos(a), math.sin(a); return np.array([[c, 0, -s], [0, 1, 0], [s, 0, c]])
def rz(a): c, s = math.cos(a), math.sin(a); return np.array([[c, s, 0], [-s, c, 0], [0, 0, 1]])
def affine(r, t): m = np.eye(4); m[:3, :3] = r; m[3, :3] = t; return m
def quat_rows(q):
    x, y, z, w = q
    col = np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
                    [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                    [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])
    return col.T
def roll_pitch_yaw(pitch, yaw, roll):               # XMQuaternionRotationRollPitchYaw, as a quaternion
    def q(axis, a): v = [0, 0, 0, math.cos(a / 2)]; v[axis] = math.sin(a / 2); return np.array(v)
    def mul(a, b):                                   # Hamilton a (x) b
        ax, ay, az, aw = a; bx, by, bz, bw = b
        return np.array([aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
                         aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz])
    return mul(q(1, yaw), mul(q(0, pitch), q(2, roll)))
def place(side, pitch=0, yaw=0, roll=0, x=0, y=0, z=0):
    return affine(rz(rad(roll) * side) @ rx(rad(pitch)) @ ry(rad(yaw) * side), [x * side, y, z])

doc, tracks = poses("C:/Program Files (x86)/Steam/steamapps/common/SteamVR/drivers/oculus/resources/anims/touch_poses_right.glb")
p = tracks["REF:wrist_r"]["translation"][0][1]
q = tracks["REF:wrist_r"]["rotation"][0][1]
# What build.ps1 will write: the wrist bone as a driver gives it (the file's half turn about y applied).
WRIST = {"p": (-p[0], p[1], -p[2]), "q": (q[2], q[3], -q[0], -q[1])}
print("to write into the driver's settings:", [round(v, 5) for v in WRIST["p"] + WRIST["q"]])

def stored_root(side):
    """The driver's own root turn for a hand, after its axis swap: bone -> wrist."""
    magic = roll_pitch_yaw(rad(90 if side > 0 else -270), rad(180), 0)
    stored = (magic[2], magic[1], -magic[0], magic[3]) if side > 0 else (-magic[2], -magic[1], -magic[0], magic[3])
    return affine(quat_rows(stored), [0, 0, 0])

MIRROR = np.diag([-1.0, 1, 1, 1])

def base(side):
    """Controller point -> wrist. Worked out for the right hand from the Touch pose; the left is its mirror image."""
    wrist_bone = affine(quat_rows(WRIST["q"]), WRIST["p"])                  # right wrist bone -> controller point
    right = np.linalg.inv(wrist_bone) @ stored_root(+1)
    return right if side > 0 else MIRROR @ right @ MIRROR

def offset(side, adjust=(0, 0, 0, 0, 0, 0)):
    touch = place(1, pitch=-39.4, x=-0.007, y=-0.00182941, z=0.1019482)     # pointing frame at the grip -> controller point
    right = np.linalg.inv(touch) @ place(1, *adjust) @ touch @ base(+1)
    return right if side > 0 else MIRROR @ right @ MIRROR

np.set_printoptions(precision=3, suppress=True)
right, left = offset(+1), offset(-1)
mirror = np.diag([-1.0, 1, 1, 1])
print("left is the mirror image of right:", np.allclose(left, mirror @ right @ mirror, atol=1e-6))
print("right: controller point from the wrist", right[3, :3], " forward", np.array([0, 0, -1]) @ right[:3, :3])
print("left:  controller point from the wrist", left[3, :3], " forward", np.array([0, 0, -1]) @ left[:3, :3])

# The glove: with the skeleton undone by the base only, the wrist bone lands where the Touch pose has it,
# whatever the adjustment is. Emulates the driver: root turn = stored magic then base's turn undone, wrist shifted.
seen = {}
for side in (+1, -1):
    b, bone = base(side), stored_root(side)
    full = offset(side, (12, -20, 7, 0.01, 0.02, -0.015))
    root_new = bone[:3, :3] @ np.linalg.inv(b[:3, :3])                       # rows: first the root as stored, then base undone
    shift = (-b[3, :3]) @ np.linalg.inv(bone[:3, :3])                        # base's shift undone, as the stored root sees it
    wrist_in_device = affine(np.eye(3), shift) @ affine(root_new, [0, 0, 0]) # wrist bone -> controller point, as the game composes it
    seen[side] = wrist_in_device
    in_room_plain = bone                                                     # wrist bone -> wrist, with no offset at all
    in_room_base = wrist_in_device @ b                                       # the same with the base offset and its undo
    print("side", side, "glove on the real hand when nothing is adjusted:", np.allclose(in_room_plain, in_room_base, atol=1e-6),
          "| wrist bone from the controller point:", np.round(wrist_in_device[3, :3], 4))
right_pose = affine(quat_rows(WRIST["q"]), WRIST["p"])
print("right glove sits exactly as SteamVR's Touch pose has it:", np.allclose(seen[+1], right_pose, atol=1e-6))
# The adjustment turns about the grip centre: that point does not move under a pure turn.
grip = np.array([-0.007, -0.00182941, 0.1019482, 1.0])
print("a turn keeps the grip centre in place:", np.allclose(grip @ offset(+1, (15, 25, -10, 0, 0, 0)), grip @ offset(+1), atol=1e-6))
