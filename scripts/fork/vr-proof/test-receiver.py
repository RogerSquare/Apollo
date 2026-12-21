"""Receives Pythia's test readings from the headset and keeps them in files next to this script.

    python sink.py [port, default 47995]

Two doors, everything else is refused:

  POST /pythia-log     a small text body: a test reading. Kept in log.txt (every reading, newest
                       last) and latest.txt (the last one alone).
  GET  /pythia-hands   where the "controller" sits in a bare hand, as SteamVR's driver has it now.
  POST /pythia-hands   the same numbers, changed: lines of name=value (like, pitch, yaw, roll in
                       degrees, x, y, z in metres). Kept within limits. Answers with the numbers as
                       they now are. Needs SteamVR running and the OpenVR bindings on PYTHONPATH.
"""
import datetime
import os
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 47995
LIMIT = 64 * 1024

SECTION = "driver_cloudxr"
TURNS = {"pitch": 60.0, "yaw": 60.0, "roll": 90.0}          # degrees, either way
SHIFTS = {"x": 0.15, "y": 0.15, "z": 0.15}                  # metres, either way
LIKE = {"wrist": 0, "touch": 1}
ONE_AT_A_TIME = threading.Lock()


def note(address, text):
    stamp = datetime.datetime.now().strftime("%H:%M:%S.%f")[:-3]
    with open(os.path.join(HERE, "log.txt"), "a", encoding="utf-8") as f:
        f.write("===== %s from %s\n%s\n" % (stamp, address, text.rstrip()))
    return stamp


def steamvr_is_running():
    """Never start SteamVR from here: only talk to one that is already up."""
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq vrserver.exe", "/NH"], capture_output=True, text=True,
                         creationflags=0x08000000).stdout
    return "vrserver.exe" in out


def hands(body):
    """Reads the hand numbers, after changing those named in `body`. Returns (status, text)."""
    try:
        import openvr
    except ImportError:
        return 503, "no OpenVR bindings for this Python"
    with ONE_AT_A_TIME:
        if not steamvr_is_running():
            return 503, "SteamVR is not running"
        try:
            openvr.init(openvr.VRApplication_Utility)
        except Exception as error:
            return 503, "SteamVR did not answer: " + type(error).__name__
        try:
            settings = openvr.VRSettings()
            for line in (body or "").splitlines():
                name, _, value = line.strip().partition("=")
                try:
                    if name == "like" and value in LIKE:
                        settings.setInt32(SECTION, "hand_pose_like", LIKE[value])
                    elif name in TURNS or name in SHIFTS:
                        most = TURNS.get(name) or SHIFTS[name]
                        number = float(value)
                        if number != number:        # not a number
                            continue
                        settings.setFloat(SECTION, "hand_pose_" + name, max(-most, min(most, number)))
                except ValueError:
                    continue

            def read(name):
                try:
                    return settings.getFloat(SECTION, "hand_pose_" + name)
                except Exception:
                    return 0.0

            try:
                like = settings.getInt32(SECTION, "hand_pose_like")
            except Exception:
                like = 0
            words = next((word for word, number in LIKE.items() if number == like), "wrist")
            return 200, "\n".join(["like=" + words] + ["%s=%.4f" % (name, read(name))
                                                        for name in list(TURNS) + list(SHIFTS)])
        finally:
            openvr.shutdown()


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
            note(self.client_address[0], "HANDS asked: %s\nHANDS now (%d): %s"
                 % (" ".join(text.split()), status, " ".join(result.split())))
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
