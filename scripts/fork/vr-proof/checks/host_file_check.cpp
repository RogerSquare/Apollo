// Tries what driver-pythia.patch adds to the driver in PythiaHost.h, without SteamVR: its reading of
// Pythia Host's file (the text below is what the host writes; tests/unit/test_vr_session.cpp holds the
// same lines from the host's side), and the speed it works out for a controller from its poses.
//
// From a Visual Studio x64 prompt, with the patched driver source at D:\Pythia-VR\src\OpenVR-CloudXR:
//   cl /nologo /std:c++17 /EHsc /I D:\Pythia-VR\src\OpenVR-CloudXR\driver_cloudxr host_file_check.cpp
//   host_file_check.exe
// Prints "host file check: all N hold" and exits 0, or says what does not.
#define NOMINMAX
#define PYTHIA_HOST_ALONE
#include "PythiaHost.h"

#include <algorithm>
#include <cmath>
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

    // ---- the speed of a tracked thing, from its poses ------------------------------------------
    {
        using pythia::Motion;
        const long long frame = 11'111'111; // 90 poses a second, in nanoseconds
        const auto about = [](double value, double wanted, double within) { return std::fabs(value - wanted) <= within; };

        // Straight along x at 2 m/s.
        Motion motion;
        long long time = 1'000'000'000;
        for (int i = 0; i < 30; i++, time += frame) {
            motion.Update(time, {2.0 * i * frame / 1e9, 1.2, -0.3}, {0, 0, 0, 1});
        }
        expect(motion.valid, "two poses are enough to say a speed");
        expect(about(motion.linear.x, 2.0, 0.02) && about(motion.linear.y, 0, 0.01) && about(motion.linear.z, 0, 0.01),
               "a steady 2 m/s along x is read as that");
        expect(motion.angular.Length() < 0.01, "moving straight is not turning");

        // Turning about y at 3 radians a second, on the spot.
        motion.Reset();
        for (int i = 0; i < 30; i++, time += frame) {
            const double angle = 3.0 * i * frame / 1e9;
            motion.Update(time, {0, 1, 0}, {0, std::sin(angle / 2), 0, std::cos(angle / 2)});
        }
        expect(about(motion.angular.y, 3.0, 0.03) && about(motion.angular.x, 0, 0.01) && about(motion.angular.z, 0, 0.01),
               "a steady turn of 3 rad/s about y is read as that");
        expect(motion.linear.Length() < 0.01, "turning on the spot is not moving");

        // The same turn the long way written down: a quaternion and its negative are one turn.
        motion.Reset();
        for (int i = 0; i < 30; i++, time += frame) {
            const double angle = 3.0 * i * frame / 1e9;
            const double sign = i % 2 ? -1 : 1;
            motion.Update(time, {0, 1, 0}, {0, sign * std::sin(angle / 2), 0, sign * std::cos(angle / 2)});
        }
        expect(about(motion.angular.y, 3.0, 0.03), "a turn given with its sign flipped every other pose is the same turn");

        // A flick: from rest to 4 m/s and back within a fifth of a second. The evening-out must not hide it.
        motion.Reset();
        double place = 0, fastest = 0;
        for (int i = 0; i < 40; i++, time += frame) {
            const double t = i * frame / 1e9;
            const double speed = t < 0.2 ? 4.0 * std::sin(3.14159265 * t / 0.2) : 0;
            place += speed * frame / 1e9;
            motion.Update(time, {0, 1, place}, {0, 0, 0, 1});
            fastest = std::max(fastest, motion.linear.Length());
        }
        expect(fastest > 3.2, "a flick that peaks at 4 m/s still reads over 3.2 m/s");
        expect(motion.linear.Length() < 0.3, "and it has died down a quarter second after it ended");

        // Held still, with the tracking's own shake of half a millimetre.
        motion.Reset();
        fastest = 0;
        for (int i = 0; i < 90; i++, time += frame) {
            motion.Update(time, {0.0005 * ((i * 7) % 3 - 1), 1 + 0.0005 * ((i * 5) % 3 - 1), 0}, {0, 0, 0, 1});
            if (i > 5) fastest = std::max(fastest, motion.linear.Length());
        }
        expect(fastest < 0.15, "a hand held still does not read as moving");

        // The pose jumps ten centimetres in one frame (tracking found the thing again) while the hand
        // moves at a walk: that is not a speed of nine metres a second.
        motion.Reset();
        motion.TakeTally();
        fastest = 0;
        place = 0;
        for (int i = 0; i < 40; i++, time += frame) {
            place += 0.5 * frame / 1e9;
            if (i == 20) place += 0.10;
            motion.Update(time, {place, 1, 0}, {0, 0, 0, 1});
            fastest = std::max(fastest, motion.linear.Length());
        }
        expect(fastest < 1.0, "a jump of the pose is not read as speed");
        {
            const pythia::Motion::Tally tally = motion.TakeTally();
            expect(tally.poses == 40 && tally.jumps == 1 && tally.gaps == 0, "and it is counted: forty poses, one jump, none missing");
            expect(motion.TakeTally().poses == 0, "a count that was taken starts again");
        }
        expect(about(motion.linear.x, 0.5, 0.05), "and the speed from before goes on after it");

        // Lost from sight for half a second: the next pose starts afresh.
        motion.Update(time + 500'000'000, {3, 3, 3}, {0, 0, 0, 1});
        expect(!motion.valid && motion.linear.Length() == 0, "a jump after half a second out of sight is not a speed");
        motion.Update(time + 500'000'000 + frame, {3, 3, 3}, {0, 0, 0, 1});
        expect(motion.valid, "and the pose after that says one again");

        // Which speed to use.
        pythia::SpeedSource source;
        Motion moving;
        moving.Update(0, {0, 0, 0}, {0, 0, 0, 1});
        moving.Update(frame, {0.02, 0, 0}, {0, 0, 0, 1}); // 1.8 m/s
        bool own = false;
        for (int i = 0; i < 20; i++) own = source.UseOwn(true, 1.8, moving);
        expect(!own, "a runtime that gives a speed is believed");
        for (int i = 0; i < 9; i++) own = source.UseOwn(false, 0, moving);
        expect(!own, "nine poses without one are not yet a reason");
        for (int i = 0; i < 3; i++) own = source.UseOwn(false, 0, moving);
        expect(own, "a tenth of a second without one is");
        own = source.UseOwn(true, 1.8, moving);
        expect(!own, "and it is believed again the moment it gives one");
        for (int i = 0; i < 12; i++) own = source.UseOwn(true, 0, moving);
        expect(own, "'valid' with nothing in it while the pose moves counts as none");
        Motion still;
        still.Update(0, {0, 0, 0}, {0, 0, 0, 1});
        still.Update(frame, {0, 0, 0}, {0, 0, 0, 1});
        pythia::SpeedSource resting;
        for (int i = 0; i < 30; i++) own = resting.UseOwn(true, 0, still);
        expect(!own, "nothing while the pose is still is just standing still");
    }

    // ---- the fingers of a hand that holds a controller ------------------------------------------
    {
        // A finger 8 cm long from its knuckle: straight, round a controller's grip, in a fist.
        expect(pythia::FingerCurl(0.080, 0.080) == 0.f, "a straight finger is not closed at all");
        expect(pythia::FingerCurl(0.058, 0.080) == 1.f, "a finger round a controller's grip is fully closed");
        expect(pythia::FingerCurl(0.024, 0.080) == 1.f, "and so is one in a fist: there is nothing further to close onto");
        const float half = pythia::FingerCurl(0.068, 0.080);
        expect(half > 0.35f && half < 0.65f, "half way between is about half closed");
        expect(pythia::FingerCurl(0.05, 0) == 0.f, "a finger with no length says nothing");
        // A thumb beside a palm 7 cm wide: resting on the stick, and held out.
        expect(pythia::ThumbCurl(0.035, 0.070) == 1.f, "a thumb resting by the index knuckle is down");
        expect(pythia::ThumbCurl(0.085, 0.070) == 0.f, "a thumb held well out is up");

        float shown[5];
        pythia::ControllerTouch idle;
        // The hand not seen, nothing pressed, and nothing known of resting fingers: a loose hand.
        pythia::FingerTargets(nullptr, idle, shown);
        expect(shown[2] < 0.5f && shown[3] < 0.5f && shown[4] < 0.5f, "unseen with the grip let go, the three lower fingers are loose, not shut");
        expect(shown[3] >= 0.35f && shown[4] >= 0.35f, "and the last two never quite let go of the handle");
        expect(shown[1] < 0.5f, "unseen and off the trigger, the index finger is shown lifted");
        pythia::ControllerTouch pulling;
        pulling.trigger = 1.f;
        pulling.thumbDown = true;
        pythia::FingerTargets(nullptr, pulling, shown);
        expect(shown[1] == 1.f && shown[0] == 1.f, "unseen, a pulled trigger and a touched stick close the index finger and the thumb");
        pythia::ControllerTouch gripping;
        gripping.grip = 1.f;
        pythia::FingerTargets(nullptr, gripping, shown);
        expect(shown[2] == 1.f && shown[3] == 1.f && shown[4] == 1.f, "unseen, a pressed grip closes the three lower fingers");
        // A controller found to feel resting fingers: one it does not feel is off its place.
        pythia::ControllerTouch feeling;
        feeling.knowsThumb = feeling.knowsIndex = feeling.knowsGrip = true;
        pythia::FingerTargets(nullptr, feeling, shown);
        expect(shown[0] == 0.f && shown[1] == 0.f && shown[2] < 0.2f, "felt nowhere, the thumb and index finger are held out and the middle finger is open");
        feeling.triggerTouched = feeling.gripTouched = feeling.thumbDown = true;
        pythia::FingerTargets(nullptr, feeling, shown);
        expect(shown[0] == 1.f && shown[1] == 0.5f && shown[2] > 0.5f && shown[2] < 0.7f, "resting on their places, the fingers are half closed and the thumb down");

        // The hand seen with every finger straight.
        pythia::Fingers open;
        open.seen = true;
        pythia::FingerTargets(&open, idle, shown);
        expect(shown[0] == 0.f && shown[1] == 0.f && shown[2] == 0.f && shown[4] == 0.f, "seen open, it is shown open");
        // Tracking says open, the controller says otherwise: the controller is believed.
        pythia::ControllerTouch squeezing;
        squeezing.trigger = 0.5f;
        squeezing.grip = 1.f;
        squeezing.thumbDown = true;
        pythia::FingerTargets(&open, squeezing, shown);
        expect(shown[1] >= 0.8f, "a half-pulled trigger has a finger on it, whatever tracking says");
        expect(shown[2] >= 0.9f && shown[3] == 0.f, "a pressed grip closes the middle finger, and only that one");
        expect(shown[0] == 1.f, "a touched stick has the thumb on it");

        // The fingers as the headset's own app sends them.
        const uint8_t message[14] = {'P', 'F', 1, 0x02, 9, 9, 9, 9, 9, 0, 255, 128, 51, 204};
        expect(pythia::ReadFingerMessage(message, sizeof(message), 1234), "a finger message from the headset's app is read");
        expect(!pythia::FingersFromHeadset(0).seen, "a hand it says it does not see is not seen");
        const pythia::Fingers& right = pythia::FingersFromHeadset(1);
        expect(right.seen && right.time == 1234 && right.curl[0] == 0.f && right.curl[1] == 1.f, "the hand it sees has its fingers, thumb first");
        expect(right.curl[2] > 0.49f && right.curl[2] < 0.51f && right.curl[3] > 0.19f && right.curl[3] < 0.21f, "each from straight to closed");
        expect(!pythia::ReadFingerMessage(message, 13, 1) && !pythia::ReadFingerMessage((const uint8_t*)"XF\1...........", 14, 1),
               "a short message or one of another kind is left alone");
        const uint8_t newer[14] = {'P', 'F', 2, 0x03};
        expect(!pythia::ReadFingerMessage(newer, sizeof(newer), 1), "and so is one of a version this does not know");

        // What the controllers feel, at the end of a longer message.
        const uint8_t felt[16] = {'P', 'F', 1, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80 | 2, 0x80 | 1 | 4};
        expect(pythia::ReadFingerMessage(felt, sizeof(felt), 2000), "a message with what the controllers feel is read");
        expect(pythia::TouchFromHeadset(0).read && pythia::TouchFromHeadset(0).index && !pythia::TouchFromHeadset(0).thumb &&
                   !pythia::TouchFromHeadset(0).middle,
               "the left controller feels the index finger and nothing else");
        expect(pythia::TouchFromHeadset(1).thumb && pythia::TouchFromHeadset(1).middle && !pythia::TouchFromHeadset(1).index &&
                   pythia::TouchFromHeadset(1).time == 2000,
               "the right one the thumb and the middle finger");
        expect(!pythia::FingersFromHeadset(1).seen, "and a hand that message does not see is no longer seen");
        const uint8_t unread[16] = {'P', 'F', 1, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
        pythia::ReadFingerMessage(unread, sizeof(unread), 3000);
        expect(!pythia::TouchFromHeadset(0).read && pythia::TouchFromHeadset(0).time == 2000, "a controller the app does not read says nothing new");

        // What the wearer chose, at the end of a longer message still.
        expect(!pythia::FreeHandsPlay(3000), "nothing said of a free hand: it is left to the controller");
        const uint8_t automatic[17] = {'P', 'F', 1, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0x80, 1};
        expect(pythia::ReadFingerMessage(automatic, sizeof(automatic), 4000) && pythia::FreeHandsPlay(4100),
               "the app says the choice is on Automatic: a free hand plays");
        expect(!pythia::FreeHandsPlay(4000 + 2'500'000'000LL), "and not once the app has been silent for two seconds");
        const uint8_t forced[17] = {'P', 'F', 1, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0x80, 0};
        pythia::ReadFingerMessage(forced, sizeof(forced), 5000);
        expect(!pythia::FreeHandsPlay(5100), "the app says controllers were chosen: it does not");

        // A hand and its controller, while the controllers are in play.
        expect(!pythia::HandPlays(false, true, false, false) && !pythia::HandPlays(false, true, false, true),
               "not on Automatic, a hand never takes over");
        expect(pythia::HandPlays(true, true, false, false), "a hand that is seen takes over from the controller it put down");
        expect(pythia::HandPlays(true, true, true, false), "also while the controller lies in sight");
        expect(!pythia::HandPlays(true, false, true, true), "a controller picked up again has the hand back");
        expect(pythia::HandPlays(true, false, false, true) && !pythia::HandPlays(true, false, false, false),
               "with neither in sight nothing changes hands");

        // The press of a trigger, made from how far it is pulled.
        expect(!pythia::Pressed(0.5f, false) && pythia::Pressed(0.75f, false) && pythia::Pressed(1.f, false),
               "a trigger is pressed from three quarters of the way");
        expect(pythia::Pressed(0.65f, true) && !pythia::Pressed(0.59f, true), "and stays pressed until it is let go below six tenths");

        // What the headset says it is.
        expect(std::string(pythia::HeadsetName(1, "Own name")) == "Oculus Quest2", "with the controllers as Touch, the headset is the one they belong to");
        expect(std::string(pythia::HeadsetName(0, "Own name")) == "Own name" && std::string(pythia::HeadsetName(-1, "Own name")) == "Own name",
               "with the controllers as themselves, or nothing said, it keeps its own name");

        // Which samples of a hand's place are believed.
        {
            pythia::Steady steady;
            const long long frame = 11'111'111;
            long long at = 1'000'000'000;
            double x = 0;
            int kept = 0;
            // A hand moving at half a metre a second, with every tenth sample ten centimetres off.
            for (int i = 0; i < 100; i++, at += frame) {
                x += 0.5 * frame / 1e9;
                const bool off = i > 5 && i % 10 == 0;
                kept += !steady.Believes(at, {off ? x + 0.10 : x, 1, 0}, {0, 0, 0, 1});
            }
            expect(kept == 9 && steady.notBelieved == 9, "a sample that jumps away and comes back is not believed, and the rest are");
            expect(steady.furthest > 0.09 && steady.furthest < 0.11, "and how far off the furthest was is kept for the log");
            // The hand really goes somewhere else: believed once it has stayed there.
            int waited = 0;
            for (int i = 0; i < 10; i++, at += frame) {
                if (!steady.Believes(at, {x + 0.5, 1, 0}, {0, 0, 0, 1})) waited++;
            }
            expect(waited == 5, "a hand that really is somewhere else is believed after five samples");
            // A turn of forty degrees in one sample is not believed; a quick flick of the wrist is.
            pythia::Steady turning;
            turning.Believes(at, {0, 1, 0}, {0, 0, 0, 1});
            expect(!turning.Believes(at + frame, {0, 1, 0}, {0, 0.342, 0, 0.940}), "a turn of forty degrees in one sample is not believed");
            pythia::Steady flicking;
            flicking.Believes(at, {0, 1, 0}, {0, 0, 0, 1});
            expect(flicking.Believes(at + frame, {0, 1, 0}, {0, 0.139, 0, 0.990}), "a flick of sixteen degrees in one sample is");
            // A fast hand (four metres a second) with one sample off: only that one is kept back.
            pythia::Steady fast;
            int held = 0;
            double place = 0;
            for (int i = 0; i < 40; i++) {
                place += 4.0 * frame / 1e9;
                held += !fast.Believes(at + i * frame, {i == 20 ? place + 0.15 : place, 1, 0}, {0, 0, 0, 1});
            }
            expect(held == 1, "a fast hand loses the one sample that was off and no other");
            // Seen again after a while: believed at once.
            expect(steady.Believes(at + 400'000'000, {3, 1, 0}, {0, 0, 0, 1}), "a hand seen again after a while is believed at once");
        }

        // Who a bare hand says made it.
        expect(std::string(pythia::HandMaker(1, "Own maker")) == "Oculus", "with the controllers as Touch, a hand in their place says the same maker");
        expect(std::string(pythia::HandMaker(0, "Own maker")) == "Own maker" && std::string(pythia::HandMaker(-1, "Own maker")) == "Own maker",
               "with the controllers as themselves, or nothing said, it keeps its own");

        // One store for each hand.
        pythia::FingersOf(0).curl[1] = 0.25f;
        pythia::FingersOf(1).curl[1] = 0.75f;
        expect(pythia::FingersOf(0).curl[1] == 0.25f && pythia::FingersOf(1).curl[1] == 0.75f, "left and right are kept apart");
    }

    if (failed) {
        std::printf("host file check: %d of %d do not hold\n", failed, checks);
        return 1;
    }
    std::printf("host file check: all %d hold\n", checks);
    return 0;
}
