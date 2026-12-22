"""Receives Pythia's test readings from the headset and keeps them in files next to this script.

    python sink.py [port, default 47995]

Two doors, everything else is refused:

  POST /pythia-log     a small text body: a test reading. Kept in log.txt (every reading, newest
                       last) and latest.txt (the last one alone).
  GET  /pythia-hands   where the "controller" sits in each bare hand, as SteamVR's driver has it now.
  POST /pythia-hands   the same numbers, changed: lines of name=value. pitch, yaw, roll (degrees) and
                       x, y, z (metres) are the right hand's; with "left." in front, the left hand's
                       own (given in the same right-hand terms; until set, the left uses the right's).
                       like=touch|estimate|wrist chooses the placement the numbers adjust.
                       glove=grip|fingers|hidden chooses the hand the game draws: one holding the
                       controller, the wearer's own fingers, or none in sight.
                       grip=middle|fist|none chooses the gesture that stands in for the grip: the
                       middle finger against the thumb, a closed fist, or nothing.
                       pause=1 keeps the hands' trigger, grip and menu from the game for the next
                       eight seconds (the headset repeats it while its adjust window is open);
                       pause=0 gives them back at once. All numbers are kept within limits. Answers
                       with everything as it now is. Needs SteamVR running and the OpenVR bindings on
                       PYTHONPATH.
"""
import datetime
import os
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 47995
LIMIT = 64 * 1024

SECTION = "driver_cloudxr"
TURNS = {"pitch": 89.0, "yaw": 180.0, "roll": 180.0}        # degrees, either way
SHIFTS = {"x": 0.15, "y": 0.15, "z": 0.15}                  # metres, either way
LIKE = {"wrist": 0, "estimate": 1, "touch": 2}             # touch: SteamVR's own pose of a hand on a Touch
GLOVE = {"fingers": 0, "grip": 1, "hidden": 2}
GRIP = {"none": 0, "middle": 1, "fist": 2}
PAUSE_SECONDS = 8
ONE_AT_A_TIME = threading.Lock()


def note(address, text):
    stamp = datetime.datetime.now().strftime("%H:%M:%S.%f")[:-3]
    with open(os.path.join(HERE, "log.txt"), "a", encoding="utf-8") as f:
        f.write("===== %s from %s\n%s\n" % (stamp, address, text.rstrip()))
    return stamp


LAST_HANDS = {"timer": None}


def remember_hands(address, status, result):
    """Writes where the numbers stand once changes stop for a second: a drag sends dozens."""
    if LAST_HANDS["timer"]:
        LAST_HANDS["timer"].cancel()
    timer = threading.Timer(1.0, note, (address, "HANDS now (%d): %s" % (status, " ".join(result.split()))))
    timer.daemon = True
    LAST_HANDS["timer"] = timer
    timer.start()


def steamvr_is_running():
    """Never start SteamVR from here: only talk to one that is already up."""
    import ctypes
    from ctypes import wintypes

    class Entry(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD),
                    ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                    ("pcPriClassBase", wintypes.LONG), ("dwFlags", wintypes.DWORD),
                    ("szExeFile", wintypes.WCHAR * 260)]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    kernel.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(Entry)]
    kernel.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(Entry)]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    snapshot = kernel.CreateToolhelp32Snapshot(0x2, 0)       # the list of processes
    if snapshot in (None, wintypes.HANDLE(-1).value):
        return False
    try:
        entry = Entry()
        entry.dwSize = ctypes.sizeof(Entry)
        found = kernel.Process32FirstW(snapshot, ctypes.byref(entry))
        while found:
            if entry.szExeFile.lower() == "vrserver.exe":
                return True
            found = kernel.Process32NextW(snapshot, ctypes.byref(entry))
        return False
    finally:
        kernel.CloseHandle(snapshot)


class SteamVR:
    """The line to SteamVR's settings. Kept open for ten seconds after each use: a drag on the
    headset sends many changes a second, and opening the line each time costs a tenth of a second."""
    openvr = None
    is_open = False
    closer = None

    @classmethod
    def settings(cls):
        if cls.closer:
            cls.closer.cancel()
            cls.closer = None
        if not cls.is_open:
            if not steamvr_is_running():
                raise RuntimeError("SteamVR is not running")
            cls.openvr.init(cls.openvr.VRApplication_Utility)
            cls.is_open = True
        return cls.openvr.VRSettings()

    @classmethod
    def close_soon(cls):
        cls.closer = threading.Timer(10.0, cls.close_now)
        cls.closer.daemon = True
        cls.closer.start()

    @classmethod
    def close_now(cls):
        with ONE_AT_A_TIME:
            if cls.is_open:
                cls.is_open = False
                try:
                    cls.openvr.shutdown()
                except Exception:
                    pass


def hands(body):
    """Reads the hand numbers, after changing those named in `body`. Returns (status, text)."""
    if SteamVR.openvr is None:
        try:
            import openvr
        except ImportError:
            return 503, "no OpenVR bindings for this Python"
        SteamVR.openvr = openvr
    with ONE_AT_A_TIME:
        try:
            settings = SteamVR.settings()
        except Exception as error:
            return 503, str(error) if isinstance(error, RuntimeError) else "SteamVR did not answer: " + type(error).__name__
        try:
            for line in (body or "").splitlines():
                name, _, value = line.strip().partition("=")
                key = "hand_pose_left_" if name.startswith("left.") else "hand_pose_"
                plain = name[5:] if name.startswith("left.") else name
                try:
                    if name == "like" and value in LIKE:
                        settings.setInt32(SECTION, "hand_pose_like", LIKE[value])
                    elif name == "glove" and value in GLOVE:
                        settings.setInt32(SECTION, "hand_skeleton", GLOVE[value])
                    elif name == "grip" and value in GRIP:
                        settings.setInt32(SECTION, "hand_grip_gesture", GRIP[value])
                    elif name == "pause":
                        # A time, not a switch: if the headset goes away, the pause ends by itself.
                        until = int(time.time()) + PAUSE_SECONDS if value == "1" else 0
                        settings.setInt32(SECTION, "hand_inputs_paused_until", until)
                    elif plain in TURNS or plain in SHIFTS:
                        most = TURNS.get(plain) or SHIFTS[plain]
                        number = float(value)
                        if number != number:        # not a number
                            continue
                        settings.setFloat(SECTION, key + plain, max(-most, min(most, number)))
                except ValueError:
                    continue

            def read(name, left=False):
                if left:
                    try:
                        return settings.getFloat(SECTION, "hand_pose_left_" + name)
                    except Exception:
                        pass
                try:
                    return settings.getFloat(SECTION, "hand_pose_" + name)
                except Exception:
                    return 0.0

            def whole(key, otherwise=0):
                try:
                    return settings.getInt32(SECTION, key)
                except Exception:
                    return otherwise

            like = whole("hand_pose_like")
            words = next((word for word, number in LIKE.items() if number == like), "wrist")
            names = list(TURNS) + list(SHIFTS)
            glove = next((word for word, number in GLOVE.items() if number == whole("hand_skeleton", 1)), "grip")
            grip = next((word for word, number in GRIP.items() if number == whole("hand_grip_gesture", 1)), "middle")
            return 200, "\n".join(["like=" + words, "glove=" + glove, "grip=" + grip]
                                  + ["%s=%.4f" % (name, read(name)) for name in names]
                                  + ["left.%s=%.4f" % (name, read(name, left=True)) for name in names]
                                  + ["pause=%d" % (1 if whole("hand_inputs_paused_until") > time.time() else 0)])
        except Exception as error:
            # SteamVR went away while the line was open: drop the line, the next request opens a new one.
            SteamVR.is_open = False
            try:
                SteamVR.openvr.shutdown()
            except Exception:
                pass
            return 503, "SteamVR stopped answering: " + type(error).__name__
        finally:
            if SteamVR.is_open:
                SteamVR.close_soon()


class Sink(BaseHTTPRequestHandler):
    def answer(self, status, text=""):
        data = text.encode("utf-8")
        self.send_response(status)
        if data:
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if data:
            self.wfile.write(data)

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        if self.path not in ("/pythia-log", "/pythia-hands") or length <= 0 or length > LIMIT:
            return self.answer(404)
        text = self.rfile.read(length).decode("utf-8", "replace")
        if self.path == "/pythia-hands":
            status, result = hands(text)
            remember_hands(self.client_address[0], status, result)
            return self.answer(status, result)
        stamp = note(self.client_address[0], text)
        with open(os.path.join(HERE, "latest.txt"), "w", encoding="utf-8") as f:
            f.write("received %s\n%s\n" % (stamp, text.rstrip()))
        self.answer(204)

    def do_GET(self):
        if self.path != "/pythia-hands":
            return self.answer(404)
        status, result = hands(None)
        self.answer(status, result)

    def log_message(self, *args):
        pass


print("listening on port %d" % PORT, flush=True)
ThreadingHTTPServer(("0.0.0.0", PORT), Sink).serve_forever()
