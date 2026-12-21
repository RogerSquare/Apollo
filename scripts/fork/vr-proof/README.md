# VR proof run

One SteamVR game from this PC in the headset, through Apple's Foveated Streaming and NVIDIA
CloudXR, before anything is built on that route (`feat-playhouse-vr-proof-001`). These scripts are
for that test only. They are not how Pythia Host will do it.

Everything lives in one folder, `D:\Pythia-VR` by default. Nothing is installed.

| Script | What it does | Changes on the PC |
| --- | --- | --- |
| `build.ps1` | Fetches Apple's sample and builds its Windows endpoint | Files in `D:\Pythia-VR` |
| `build.ps1 -AcceptNvidiaLicense` | Also downloads NVIDIA's runtime and Stream Manager and builds the SteamVR driver. The switch says the PC's owner has accepted NVIDIA's CloudXR licence | Files in `D:\Pythia-VR` |
| `firewall.ps1 add` / `remove` | Lets the three programs be reached from the local subnet, and takes that away | Six rules named "Pythia VR test: ..."; one administrator prompt each way |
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

## What comes from where

- Apple's endpoint: github.com/apple/StreamingSession (MIT), commit pinned in `build.ps1`. Built
  from an unchanged copy with `Endpoint.csproj`; the copy gets our bundle ID as its default and
  the "Fix" button switched off.
- The SteamVR driver: github.com/mbucchia/OpenVR-CloudXR (MIT). Its source pulls in NVIDIA's
  CloudXR SDK as a submodule.
- NVIDIA's runtime and Stream Manager: NVIDIA's NGC, under the NVIDIA CloudXR Software License
  Agreement. Not redistributed by this repository.
- `steamvr.ps1` follows the approach of github.com/jbeanexAI/avp-cloudxr (MIT).
