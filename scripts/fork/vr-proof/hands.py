"""Shows or changes, while a game runs, where the "controller" sits in the hand.

  hands.py show
  hands.py like touch | wrist        touch: as if the hand held an Oculus Touch. wrist: the wrist as tracked.
  hands.py set pitch 10 y 0.01       any of: pitch yaw roll (degrees), x y z (metres)
  hands.py add pitch 5               the same names, added to what is there
  hands.py reset                     the adjustment back to nothing ("like" is kept)

With "like touch" the adjustment is in the directions of a pistol held upright: pitch tilts the barrel up,
yaw turns it inward, roll leans it, x is toward the back of the hand, y toward the thumb, z toward the wrist.
The values are for the right hand; the driver mirrors them for the left and reads them again a few times a
second, so a change shows in the headset at once.
"""
import sys
import openvr

SECTION = "driver_cloudxr"
KEYS = {"pitch": "hand_pose_pitch", "yaw": "hand_pose_yaw", "roll": "hand_pose_roll",
        "x": "hand_pose_x", "y": "hand_pose_y", "z": "hand_pose_z"}
LIKE = {"wrist": 0, "touch": 1}


def read(settings, key):
    try:
        return settings.getFloat(SECTION, key)
    except openvr.error_code.SettingsError:
        return 0.0


def read_like(settings):
    try:
        value = settings.getInt32(SECTION, "hand_pose_like")
    except openvr.error_code.SettingsError:
        value = 0
    return next((name for name, number in LIKE.items() if number == value), str(value))


def main():
    args = sys.argv[1:] or ["show"]
    openvr.init(openvr.VRApplication_Utility)
    try:
        settings = openvr.VRSettings()
        if args[0] == "reset":
            for key in KEYS.values():
                settings.setFloat(SECTION, key, 0.0)
        elif args[0] == "like":
            settings.setInt32(SECTION, "hand_pose_like", LIKE[args[1]])
        elif args[0] in ("set", "add"):
            pairs = args[1:]
            for name, value in zip(pairs[0::2], pairs[1::2]):
                before = read(settings, KEYS[name]) if args[0] == "add" else 0.0
                settings.setFloat(SECTION, KEYS[name], before + float(value))
        print("like " + read_like(settings) + "  " +
              "  ".join(f"{name} {read(settings, key):+.3f}" for name, key in KEYS.items()))
        return 0
    finally:
        openvr.shutdown()


if __name__ == "__main__":
    sys.exit(main())
