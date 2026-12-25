// Tries the driver's reading of Pythia Host's file (PythiaHost.h, which driver-pythia.patch adds to the
// driver) without SteamVR: the text below is what the host writes (tests/unit/test_vr_session.cpp holds
// the same lines from the host's side).
//
// From a Visual Studio x64 prompt, with the patched driver source at D:\Pythia-VR\src\OpenVR-CloudXR:
//   cl /nologo /std:c++17 /EHsc /I D:\Pythia-VR\src\OpenVR-CloudXR\driver_cloudxr host_file_check.cpp
//   host_file_check.exe
// Prints "host file check: all N hold" and exits 0, or says what does not.
#define NOMINMAX
#define PYTHIA_HOST_ALONE
#include "PythiaHost.h"

#include <cstdio>
#include <sstream>

namespace {
    int checks = 0;
    int failed = 0;

    void expect(bool holds, const char* what) {
        checks++;
        if (!holds) {
            failed++;
            std::printf("DOES NOT HOLD: %s\n", what);
        }
    }

    pythia::HostSays parsed(const char* text) {
        std::istringstream in(text);
        return pythia::Parse(in);
    }

    void write(const std::string& place, const char* text) {
        std::ofstream out(place, std::ios::binary | std::ios::trunc);
        out << text;
    }
} // namespace

int main() {
    using pythia::Input;

    // As the host writes it for someone playing with hands, and with controllers.
    auto says = parsed("pitch=-2.0000\nyaw=13.5000\nroll=0.0000\nx=0.0000\ny=0.0000\nz=-0.0080\n"
                       "glove=grip\ngrip=middle\npause_until=0\ninput_now=hands\ncontroller_like=sense\n");
    expect(says.input == Input::Hands, "hands are read as hands");
    expect(says.controllerLike == 0, "sense is the driver's 0");
    expect(says.pauseUntil == 0, "no pause");

    says = parsed("glove=grip\r\ngrip=middle\r\npause_until=1800000008\r\ninput_now=controllers\r\ncontroller_like=touch\r\n");
    expect(says.input == Input::Controllers, "controllers are read as controllers, also with Windows line ends");
    expect(says.controllerLike == 1, "touch is the driver's 1");
    expect(says.pauseUntil == 1800000008ll, "the pause's time is read");

    // A file from a Pythia Host that knows nothing of controllers, and lines that make no sense.
    says = parsed("pitch=0.0000\nglove=grip\ngrip=middle\npause_until=0\n");
    expect(says.input == Input::NotSaid && says.controllerLike == -1, "an older host's file says nothing about input");
    says = parsed("input_now=feet\ncontroller_like=wand\nnot a line\n=\ninput_now\n");
    expect(says.input == Input::NotSaid && says.controllerLike == -1, "words that are none of the choices count as not said");
    says = parsed(" input_now = controllers \n");
    expect(says.input == Input::Controllers, "blanks around a name and a value do not matter");

    // The file itself: nothing until it is there, then what it says, then what it says next.
    char folder[MAX_PATH] = {};
    GetTempPathA(MAX_PATH, folder);
    const std::string place = std::string(folder) + "pythia-host-file-check.txt";
    DeleteFileA(place.c_str());
    {
        pythia::HostFile file;
        expect(file.Read("").input == Input::NotSaid, "no file named: nothing said");
        expect(file.Read(place).input == Input::NotSaid, "a file that is not there: nothing said");
        write(place, "input_now=hands\ncontroller_like=sense\n");
        Sleep(150);
        expect(file.Read(place).input == Input::Hands, "the file once it is there");
        Sleep(1100); // A file's time is not always finer than a second.
        file.Read(place); // Looked at now: the next look is a tenth of a second away.
        write(place, "input_now=controllers\ncontroller_like=sense\n");
        expect(file.Read(place).input == Input::Hands, "asked again at once: not looked at yet");
        Sleep(150);
        expect(file.Read(place).input == Input::Controllers, "a change is seen within a moment");
        DeleteFileA(place.c_str());
        Sleep(150);
        expect(file.Read(place).input == Input::Controllers, "gone for a moment (being rewritten): what was read last stays");
    }

    if (failed) {
        std::printf("host file check: %d of %d do not hold\n", failed, checks);
        return 1;
    }
    std::printf("host file check: all %d hold\n", checks);
    return 0;
}
