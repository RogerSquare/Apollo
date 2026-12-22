"""Reads the poses in one of SteamVR's hand pose files (.glb): for each key time, each bone's
position and turn relative to its parent. Reads only; run with -I."""
import json, struct, sys

COUNT = {"SCALAR": 1, "VEC3": 3, "VEC4": 4}

def load(path):
    data = open(path, "rb").read()
    magic, version, length = struct.unpack_from("<4sII", data, 0)
    assert magic == b"glTF"
    offset, doc, binary = 12, None, b""
    while offset < length:
        size, kind = struct.unpack_from("<I4s", data, offset)
        chunk = data[offset + 8: offset + 8 + size]
        if kind == b"JSON":
            doc = json.loads(chunk.decode("utf-8"))
        elif kind.startswith(b"BIN"):
            binary = chunk
        offset += 8 + size
    return doc, binary

def accessor(doc, binary, index):
    a = doc["accessors"][index]
    view = doc["bufferViews"][a["bufferView"]]
    assert a["componentType"] == 5126, "floats only"
    n = COUNT[a["type"]]
    start = view.get("byteOffset", 0) + a.get("byteOffset", 0)
    stride = view.get("byteStride") or 4 * n
    return [struct.unpack_from("<%df" % n, binary, start + i * stride) for i in range(a["count"])]

def poses(path):
    """{node name: {"translation": [(time, xyz)], "rotation": [(time, xyzw)]}}, and the rest pose."""
    doc, binary = load(path)
    names = [n.get("name", "?") for n in doc["nodes"]]
    out = {}
    for anim in doc.get("animations", []):
        for ch in anim["channels"]:
            s = anim["samplers"][ch["sampler"]]
            times = [t[0] for t in accessor(doc, binary, s["input"])]
            values = accessor(doc, binary, s["output"])
            out.setdefault(names[ch["target"]["node"]], {})[ch["target"]["path"]] = list(zip(times, values))
    return doc, out

if __name__ == "__main__":
    doc, out = poses(sys.argv[1])
    for node in doc["nodes"][:3]:
        print(node.get("name"), "scale", node.get("scale"), "t", node.get("translation"), "r", node.get("rotation"))
    times = sorted({t for tracks in out.values() for track in tracks.values() for t, _ in track})
    print("key times:", [round(t, 3) for t in times][:40], "count", len(times))
    for name in ("REF:Root", "REF:wrist_r", "REF:finger_index_0_r", "REF:finger_index_1_r"):
        for path, track in out.get(name, {}).items():
            print(name, path, [(round(t, 3), [round(v, 4) for v in value]) for t, value in track][:8])
