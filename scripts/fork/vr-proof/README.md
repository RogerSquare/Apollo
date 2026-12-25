# VR proof run

One SteamVR game from this PC in the headset, through Apple's Foveated Streaming and NVIDIA
CloudXR, before anything was built on that route (`feat-playhouse-vr-proof-001`). The proof said
"go on", and Pythia Host now runs VR sessions itself: see "VR games" in `FORK.md` for how.

What is still used from here: `build.ps1`, which builds the pieces Pythia Host's tray runs (the
endpoint without a window in `endpoint\`, the SteamVR driver with `driver-pythia.patch`, the
numbers program in `stats\`) into the VR folder, and `firewall.ps1`. The rest (`steamvr.ps1`,
`host.ps1`, `hands.py`, `test-receiver.py`, Apple's sample window) is the hand-run rig the proof
was made with, kept for looking into things. Do not use `steamvr.ps1` on a PC where the tray is
running sessions: both take a copy of SteamVR's files and neither knows of the other's.

Everything lives in one folder, `D:\Pythia-VR` by default. Nothing is installed.

| Script | What it does | Changes on the PC |
| --- | --- | --- |
| `build.ps1` | Fetches Apple's sample and builds its Windows endpoint | Files in `D:\Pythia-VR` |
| `build.ps1 -AcceptNvidiaLicense` | Also downloads NVIDIA's runtime and Stream Manager and builds the SteamVR driver. The switch says the PC's owner has accepted NVIDIA's CloudXR licence | Files in `D:\Pythia-VR` |
| `firewall.ps1 add` / `remove` | Lets the three programs be reached from the local subnet, and takes that away | Six rules named "Pythia VR test: ..."; one administrator prompt each way |
| `host.ps1 stop` / `start` | Stops and starts the Pythia Host service. Not needed for a test: CloudXR listens on TCP 48322, not on Pythia Host's 48010. Kept for the case that the two ever do clash | The service; one administrator prompt each way |
| `steamvr.ps1 snapshot` | Copies SteamVR's two files, once | Files in `D:\Pythia-VR\steamvr-before` |
| `steamvr.ps1 use-cloudxr` | Makes our driver the only extra driver SteamVR loads | `openvrpaths.vrpath`, through Valve's `vrpathreg` |
| `steamvr.ps1 restore` | Puts SteamVR's two files back byte for byte, checked by SHA-256 | Back as before |
| `steamvr.ps1 status` | Says where things stand | None |

## A test, in order

1. Close SteamVR. The scripts refuse to run while it is open.
2. `firewall.ps1 add`, then `steamvr.ps1 snapshot` (first time only), then `steamvr.ps1 use-cloudxr`.
3. Start `D:\Pythia-VR\endpoint\FoveatedStreamingSample.exe` and press Start. The bundle ID is
   filled in. Its "Fix" button is switched off on purpose: it would change the OpenXR runtime for
   the whole PC.
4. On the headset: Pythia, Stream quality, VR test, Connect. The first time, look at the code on
   the PC's screen.
5. Start the game from Steam. It has to be one that talks to SteamVR directly (OpenVR), such as
   Space Pirate Trainer. A game that uses OpenXR, such as Beat Saber, goes to the system's OpenXR
   runtime and never reaches this driver.
6. Afterwards: quit the game, close SteamVR, Disconnect in the endpoint and close it, then
   `steamvr.ps1 restore` and `firewall.ps1 remove`.

## What the first run found (2026-12-21)

Space Pirate Trainer ran in a Vision Pro through this chain, at 90 frames a second with frames
encoded in about 2.5 ms, eye-tracked foveation on, played with bare hands. Three things had to be
dealt with, and `build.ps1` now does all three:

- The driver guesses the refresh rate from frame timing and told SteamVR a new rate 105 times in
  three minutes, which showed as stutter. `driver-pythia.patch` makes it hold one rate
  (`fixed_refresh_rate`, 90).
- Bare-hand input only comes through the driver's own hand tracking, which ships off. With it on,
  CloudXR's second copy of each hand (a "hand interaction" controller) kept taking the hand over.
  The patch adds `prefer_hands`: a tracked hand stays in control. A hand out of the cameras' view
  still drops out.
- SteamVR opens Room Setup for a headset it has not seen, which pushes the game out. Close Room
  Setup and start the game again. The floor height is then a guess.

Do not start a game from Pythia's library during a test: that is the flat streaming path.

## Where a bare hand holds things

A game that has no bindings for bare hands (most of them) is told by SteamVR that each hand is an
Oculus Touch controller, and draws its gun and its glove where a Touch would put them. The driver
gives SteamVR the wrist, and a wrist is not where a Touch's tracked point sits: the gun came out a
quarter turn off, at the wrist, pointing about 40 degrees low. `driver-pythia.patch` adds:

- `hand_pose_like` 2 (in our copy's settings): the tracked point is placed exactly as SteamVR's own
  pose of a hand on a Touch has it. `build.ps1` reads that pose (seven numbers, `touch_wrist_...`)
  from the SteamVR on this PC, so Valve's figures are not kept in this repo. 1 is the same from an
  estimate, used when the pose file is not there (it was 14 degrees and 3 cm off SteamVR's own).
- `hand_skeleton`: the hand the game draws from the finger skeleton. 1 (ours): a hand holding the
  controller, SteamVR's own pose of a hand on a Touch with the index finger pulling the trigger as
  the wearer pinches (`touch_hand_pose`, `touch_hand_trigger`: 31 bones each, read by `build.ps1`
  from the same file). It is given exactly as a Touch's driver gives it, root bone at rest, so the
  glove holds the game's gun as the game's makers saw it. 0: the wearer's own fingers, with the wrist
  where that pose has it. 2: out of sight. Space Pirate Trainer takes the glove's place and turn
  from the wrist bone and nothing from the root bone: with a turn kept in the root bone its glove
  lay backwards on a gun that was itself in the right place.
- `hand_pose_pitch`, `_yaw`, `_roll` (degrees) and `hand_pose_x`, `_y`, `_z` (metres): the wearer's
  adjustment on top, about the middle of the controller's grip. The right hand's; the left hand
  uses them mirrored until it has its own (`hand_pose_left_...`). Read again every few frames, so
  the held thing follows a drag in Pythia's adjust window.
- Gestures. Upstream gives a game one input from a bare hand, the index finger's pinch (a Touch's
  trigger). Added: the middle, ring and little finger against the thumb (`/input/middle_pinch`,
  `ring_pinch`, `pinky_pinch`), where only the finger nearest the thumb counts, so a closed hand
  does not press everything; and a grip, which nothing else supplies from a bare hand
  (`hand_grip_gesture`: 1 the middle finger's pinch, 2 a closed fist, 0 nothing). SteamVR's own
  mapping for a tracked hand hands a Touch game the grip and, as its B or Y button, the little
  finger's pinch. It has no place for a thumbstick or for A and X.
- `hand_profile` 1: the hand goes by a controller profile of our own (`hand-profile\`: the profile
  and its mapping onto a Touch, an Index controller and the generic one) with a thumbstick, which
  SteamLink's hand profile has no place for. `build.ps1` puts them beside the driver's other
  profiles and makes the two binding files a profile needs (SteamVR's own menus, old games) from
  SteamVR's own for a tracked hand. 0 or unset: SteamLink's profile, as upstream. Read when SteamVR
  starts.
- The thumbstick, two ways. A pad on the back of the hand: the other hand's index fingertip, laid
  on the back of this hand (within 2 cm of the skin, 6 cm of its middle), takes hold of the stick
  where it touches; dragging from there pushes it (0.6 cm to leave the middle, 3 cm all the way,
  directions as the wearer sees the back of the hand), lifting lets go, a short touch with no drag
  clicks. Pythia draws the pad on the hands. Or in the air: hold the ring finger against the thumb
  and move the hand (1.2 cm, 6 cm). The owner found the second "really hard to trigger and
  navigate" and proposed the first; while the pad is held it has the stick.
- `hand_inputs_paused_until`: until that time (seconds since 1970) the hands give the game no
  trigger, grip or menu. Pythia's adjust window keeps moving it on while it is open, so the pinches
  that work the window are not shots; it runs out by itself if the headset goes away.

## Hands or the headset's controllers

The driver has upstream's support for a headset's own tracked controllers (PlayStation VR2 Sense on
a Vision Pro): it reads them from CloudXR as Oculus Touch controllers and gives them to SteamVR as
"PlayStation VR2 Sense", or as Oculus Touch (`motion_controllers_personality` 1). What it cannot do
is tell them from bare hands, which CloudXR presents as controllers too. So Pythia Host says which
the game gets, in the same small file it keeps the hand numbers in (`hand_settings_file`), and the
driver follows it while a game runs (`PythiaHost.h`, which the patch adds):

- `input_now=controllers`: the hand never has the role. `input_now=hands`: the hand always has it,
  as with `hands_only`. Without the line the driver's own settings decide, as before.
- `controller_like=sense|touch`: what games are told the controllers are, ahead of the setting.
  Read when SteamVR starts.
- `pause_until` holds the controllers' buttons back as it does the hands', and a trigger or grip
  still held when the pause ends is waited out.

For reading after a test, in SteamVR's `vrserver.txt` (all begin `Pythia:`): what Pythia Host says
the game gets, whenever that changes; on each side what CloudXR presents (`.../oculus/touch_controller`,
or nothing), whether the controller is tracked while it is the game's, and whether its buttons
arrive; what the controllers were presented to games as.

A game reads how fast a controller moves from SteamVR, for a flick of the wrist (the gravity gloves of
Half-Life: Alyx) or a throw. Upstream passes CloudXR's velocity on when CloudXR says it has one, and
otherwise leaves it at nothing. The patch works the speed out from the poses themselves for that
case, and for a velocity that is called valid and stays at nothing while the pose moves, for
controllers and for a bare hand's wrist alike. The log says which is in use on each side
(`controller's speed is taken from CloudXR` / `worked out here`), and the fastest a controller went
and turned in any five seconds it went over 1.5 m/s.

A game that draws hands asks SteamVR for a hand skeleton, and Valve's own controllers, which sense
each finger, give one. Upstream's profile for the headset's controllers has a place for one and
nothing fills it. The patch does: the hand that holds a controller is given as SteamVR itself poses a
hand on a Touch, with each finger turned from SteamVR's open hand toward that pose by how far the
wearer's own finger is closed. The hand driver measures that from the joints it already tracks (a
fingertip's distance from its knuckle against the finger's length; the thumb by its reach from the
index knuckle against the palm's width). With the hand out of the cameras' sight the trigger, the
grip and the touch of stick and buttons say what they can, and they overrule tracking where it says
a pulled trigger has no finger on it. `build.ps1` reads the open hand from the SteamVR on the PC
(`open_hand_pose`, from `resources\anims\hand_right_poses.glb`); `controller_fingers` 0 switches the
skeleton off. The log says on each side whether the fingers follow the hand or the buttons.

The first session with it (Half-Life: Alyx, 2026-12-24) showed that the runtime gives no hand joints
for a hand that holds a controller: twenty minutes of "the hand is not seen", so the fingers followed
the trigger and grip alone. The headset itself goes on seeing that hand. So the driver also opens the
runtime's data channel (`XR_NV_opaque_data_channel`, under the sixteen bytes `k_HeadsetChannel`) and
reads what Pythia on the headset sends over it: 'P' 'F', a version, which hands it sees, and five
bytes a hand for how far each finger is closed. Those come first, the runtime's own hand tracking
second, the buttons last; the log says which ("the hand as the headset's app sees it"), and when the
line opens and closes.

The session after (2026-12-25) showed the channel opening at both ends and nothing coming over it: the
headset's hand tracking gave no tracked hand while both controllers were held. And with no hand seen
the three lower fingers were shown closed whatever the grip did, so a game's hand hardly moved. So,
with no hand seen, the hand is now shown as games show one on a controller that feels where fingers
rest: a finger pressing is closed, one resting on its place half closed, one off it held out, the
ring and little fingers going with the middle one. What a controller feels of resting fingers comes
from CloudXR where it brings it, and from Pythia on the headset, which reads it off the controller and
sends it at the end of the same message (a byte a controller). The log says once which fingers a
controller was found to feel and by which way ("feels a resting finger"), every half minute between
what and what each finger was shown, and if SteamVR refuses the skeleton.

What the sessions with that showed (2026-12-25, 00:58 and 01:00): the headset follows a hand only
while it holds no controller. With a controller held there is no hand at all, from the runtime or from
the app; the moment one was put down the hand was there, with every joint, and the driver's fingers
followed it. CloudXR brings the thumb's and the index finger's touch; the app is given none of the
controllers' inputs while a game is on. And a controller that has been put down is no use to a game:
left with it, the game's hand hung where the controller lay ("all glitching and moving sporadically").

So while the controllers are in play and the wearer's choice is on Automatic, **a hand that is seen
plays as itself**, as a bare hand with all its fingers, and its controller has the hand back when it
is picked up (`HandPlays` in `PythiaHost.h`, used in `HmdDriver`'s `UpdateHandRole`; a third of a
second either way; with neither in sight nothing changes hands). The app says the choice is on
Automatic with one more byte at the end of its finger message; without that word, or with
"Controllers" chosen outright, the controller keeps the hand as before. The log says
"a hand that lets go of its controller plays as itself", the role changes as before ("Left hand role:
hand tracking"), and every ten seconds, for whichever of the two is the game's, how often its poses
jumped or stopped coming, if they did.

A game may bind the press of a trigger and not its pull: DeoVR binds the right trigger's "click" to
choose what is pointed at (its left one goes by the pull). The stream brings the pull; the press was
a boolean action bound to the same pull and left to the runtime to convert, and nothing recorded
whether it did. The driver now makes the press of the trigger and of the grip itself as well, from
three quarters of the pull, and lets go below six tenths (`Pressed` in `PythiaHost.h`). Every half
minute a controller was used the log says what was used, and for trigger and grip whether CloudXR's
own press arrived: "left controller in the last half minute: trigger pulled to 1.00 (CloudXR's own
press: never), grip to 0.00 ..., stick moved, lower button". Not there at all: the Create and Options
buttons. The driver feeds nothing to `/input/create` and `/input/options`, because the Touch profile
it reads has only a menu button on the left and CloudXR has not been seen to send that either (the
log's "menu button" will say if it ever does); a game's "menu" bound there stays unpressed.

What DeoVR was actually doing came out of its own log (`%USERPROFILE%\AppData\LocalLow\Deo VR\Deo VR\
Player.log`): it decides by the headset's name whether there are controllers at all, looking for
"oculus", "rift", "quest", "vive", "cosmos", "mixed" or "index" in it, and for anything else says "No
controller support on this platform" and shows a dot fixed to the head. The headset's name was the
runtime's, "NVIDIA CloudXR Runtime (based on Monado)". So **while games are told the controllers are
Oculus Touch, they are told the headset is an Oculus Quest2** (`HeadsetName` in `PythiaHost.h`; the log
says "headset presented to games as ..."). With the controllers as themselves the headset keeps its own
name, which leaves the wearer a way back in the panel's "Games see". Only the model's name changes: the
tracking system's and the maker's stay, since SteamVR keeps things by those.

And a bare hand that plays as a Touch controller had no press either: `/input/index_pinch` and
`/input/grip` were pulls only, and SteamVR threw out a binding of their "click" ("Invalid input type
button::click"). The hand's profile and driver now have a press for both, made from how far each is
closed.

With that, DeoVR took the controllers (2026-12-25, 02:04). Bare hands in it did not work: "they are
spazzing and nothing triggers when I do the pinch". Two separate things, both in the logs:

- The hand's place as the stream brings it jumps while the headset's controllers are switched on: 14
  to 27 jumps in every ten seconds on each hand, by the driver's own count, in the very seconds in
  which Pythia on the headset counted ninety hand-tracking updates a second, every one tracked. So
  the tracking is sound and the stream's copy of it is not (NVIDIA's release notes speak of the same,
  "hand-tracking stability when controllers or styli are connected"). The hand driver now does not
  believe a sample that lands away from where the hand was going, and shows the last believed one
  again, joints and all, for up to five samples (`Steady` in `PythiaHost.h`). The ten-second line says
  how many were not believed and how far off the furthest was.
- SteamVR threw out DeoVR's binding of the trigger's press for the hand, also after the hand had a
  press: "Invalid input type button::click for path (/user/hand/right/input/trigger)". The path named
  is the Touch controller's, so the hand's remapping had not been applied to it. That remapping listed
  its pairs as "autoremappings"; the controllers' own remapping, which DeoVR's same binding goes through
  without complaint, lists them outright with `parameters_mode: copy`. The hand's now does the same
  (`hand-profile/pythia_hand_remapping.json`), and the little finger's pinch has a press as well. Every
  half minute a hand pinched or gripped, the log says how far and how often it pressed.

Not tried: bare hands with the controllers switched off, which would say whether the jumps are theirs.

The session with those two changes (02:25): pointing "seems more stable", and "the pinch input doesnt
work". The counts: the left hand clean (0 to 11 samples not believed in ten seconds), the right hand
with 54 to 222 of 900 not believed, the furthest 60 cm off, which is not shake: the stream has the right
hand in two places. And the pinch was pressed, by this driver's count, twelve times in the first half
minute, with SteamVR taking DeoVR's bindings for the hand without complaint (the "Invalid input type"
warnings about `/input/trigger` turned out to be about SteamVR's own dashboard binding for the Touch
controllers, not DeoVR's: the reasoning above about the remapping was wrong, though the remapping is
no worse for being said outright). What DeoVR does is in its code: it sends buttons only to the device
its OpenVR plugin has made an `OpenVRController` of, and that plugin goes by the maker's name: any
"OpenVR Controller" made by "Oculus", and some of HTC's, Valve's and Windows Mixed Reality's by name.
The hand said it was made by "Hand Tracking". It now says "Oculus" while games are told the
controllers are Oculus Touch (`HandMaker` in `PythiaHost.h`), and keeps its own otherwise. DeoVR also
goes by the trigger's pull (over half), not its press.

The same session showed CloudXR gives these controllers no velocity (the log's "speed is worked out
here: CloudXR gives none"), and three readings of 12 m/s and over, which no hand does: a pose that
jumps for one frame is no longer read as speed.

`checks\host_file_check.cpp` tries the file's reading, the working-out of speed, the finger measures
and the headset's message without SteamVR (how to build it is at its top).

Not yet seen with real controllers (2026-12-24): whether a Vision Pro sends them through Apple's
streaming session to CloudXR, where a game then draws them, and vibration. Upstream notes that
CloudXR does not pass a menu button, and takes both thumbsticks pressed together for it.

`hands.py` shows and changes the numbers while SteamVR runs (`hands.py set pitch 10`). It needs the
OpenVR bindings for Python (`pip install --target <folder> openvr`, then `PYTHONPATH=<folder>`).

`test-receiver.py` is the small program the headset's VR test screen talks to on TCP 47995: it
keeps Pythia's test readings in files beside itself, and its second door (`/pythia-hands`) takes
both hands' numbers and the pause from the adjust window and hands them to the driver, within
limits, keeping its line to SteamVR open for ten seconds so a drag's many changes are quick. It
never starts SteamVR. Plain text over the home network, no sign-in: for the owner's tests only,
not for Pythia Host. It needs the same OpenVR bindings.

## What comes from where

- Apple's endpoint: github.com/apple/StreamingSession (MIT), commit pinned in `build.ps1`. Built
  from an unchanged copy with `Endpoint.csproj`; the copy gets our bundle ID as its default and
  the "Fix" button switched off.
- The SteamVR driver: github.com/mbucchia/OpenVR-CloudXR (MIT). Its source pulls in NVIDIA's
  CloudXR SDK as a submodule.
- NVIDIA's runtime and Stream Manager: NVIDIA's NGC, under the NVIDIA CloudXR Software License
  Agreement. Not redistributed by this repository.
- `steamvr.ps1` follows the approach of github.com/jbeanexAI/avp-cloudxr (MIT).
