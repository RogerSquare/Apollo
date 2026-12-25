# Pythia Host (a fork of Apollo)

The PC half of Pythia, the game streaming app for Apple Vision Pro. Built on
[Apollo](https://github.com/ClassicOldSong/Apollo), which is built on
[Sunshine](https://github.com/LizardByte/Sunshine); it speaks Moonlight's streaming protocol, so
Moonlight clients connect to it as well. GPL-3.0, like all three.

## The product's names

What a person sees or finds on their PC is called Pythia Host. All of those names are in one
place, `cmake/prep/branding.cmake`:

| | |
|---|---|
| Program | `PythiaHost.exe`, service program `tools\PythiaHostService.exe` |
| Windows service | `PythiaHostService`, shown as "Pythia Host" |
| Install folder | `C:\Program Files\Pythia Host` |
| Settings folder | `config\` in the install folder: `pythia-host.conf`, `pythia-host-state.json` (this PC's identity and the paired devices), `pythia-host.log`, `apps.json` |
| Other folders | `%ProgramData%\Pythia Host` (local API token, NVIDIA undo file), `%LOCALAPPDATA%\Pythia Host` (the tray's files) |
| Tray program | `PythiaHostTray.exe` (its names are in `tray/ApolloTray/Brand.cs`) |

- The C++ source reads the names from a generated `branding.h` (`src/branding.h.in`), the install
  scripts under `src_assets/windows/misc` have them filled in when they are copied into the build
  (`@BRAND_...@`), and the installer's settings take them from the same file.
- **Kept on purpose**: the source's own identifiers (CMake targets `sunshine` and `sunshinesvc`,
  namespaces, file names in this repository, the tray's `ApolloTray` namespace and folder), so
  that fixes from Apollo and Sunshine can still be carried over; driver ids
  (`root\sudomaker\sudovda`, ViGEm, WinUHid); the protocol's constants; the keys inside the
  settings file (`sunshine_name` and the rest); the `SUNSHINE_` and `APOLLO_` variables handed
  to launched commands (the same values are also handed over as `PYTHIA_`).
- **Read but never written**, for what was set up before the rename: a settings folder with
  `sunshine.conf`, `sunshine_state.json` and `sunshine.log` has those files renamed at the first
  start (a state or log file the settings name outright is left where they say); the local API
  token is also written to `%ProgramData%\ApolloFork` where that folder exists, and the
  `X-Apollo-Token` and `X-Apollo-Companion` headers are accepted beside `X-Pythia-Token` and
  `X-Pythia-Companion`; the tray copies its stored Steam key, library list, touch-mode record
  and settings from `%LOCALAPPDATA%\ApolloTray` and `HKCU\Software\ApolloTray` once.
- Icons: `scripts/fork/make-icons.py` draws them (the wisps mark of the Vision Pro app).
- The build keeps this machine's folder names out of the programs (`-ffile-prefix-map`).

### Moving an Apollo install across

```powershell
.\scripts\fork\move-from-apollo.ps1      # UAC prompt; see the script's header for its seven steps
.\scripts\fork\move-back-to-apollo.ps1   # undoes it from the record the move left
```

The move copies the old install into the new folder (settings and paired devices included),
puts the renamed build over it, rewrites the old folder's path inside the copied app list,
gives the old program's firewall rules to the new one with the same scope, creates the new
service and disables the old one. It deletes nothing, and refuses while a device is streaming.

---

The rest of this file was written while the fork was still called Apollo and uses that name for
the host throughout.


Personal fork of [ClassicOldSong/Apollo](https://github.com/ClassicOldSong/Apollo), based on tag `v0.4.6`.
Progress is tracked in the Atrium project **Apollo Fork**.

Planned additions: per-device host policy (detach / keep the physical monitor, mute Wave Link
while streaming), a live session API, a Windows 11 style web UI, and a quick-settings tray app.

## Build (Windows)

Prerequisites: MSYS2 at `C:\msys64` with the UCRT64 packages from `docs/building.md`
(plus `mingw-w64-ucrt-x86_64-ninja`).

```powershell
.\scripts\fork\build.ps1            # configure on first run, then incremental ninja build
.\scripts\fork\build.ps1 -Reconfigure
```

Output: `build\PythiaHost.exe`, `build\tools\PythiaHostService.exe` and `build\assets\` (web console, shaders, images).

Toolchain known to work (2026-10): GCC 16.2, CMake 4.4, mingw-w64 15.

## Deploy into the installed Pythia Host

```powershell
.\scripts\fork\deploy.ps1     # UAC prompt; stops the service, swaps the programs and assets, restarts
```

- The first deploy snapshots the original install (minus `config\`) to
  `%ProgramData%\Pythia Host\backup-original`.
- `config\` (settings, app list, state with the paired devices, credentials) is never touched.
- Deploy log: `%ProgramData%\Pythia Host\deploy.log`.

### Close the Steam game when the session ends

The Steam app only launches Big Picture (`detached`), so a game started from it belongs to
Steam and Apollo has nothing to terminate on quit. `scripts\fork\close-steam-game.ps1` reads
Steam's `RunningAppID`, finds the game's install folder from the library manifests, and closes
every process running from it (WM_CLOSE, then force after 8 s). Log:
`%LOCALAPPDATA%\ApolloTray\close-steam-game.log`.

```powershell
.\scripts\fork\add-steam-close.ps1   # one-time, while not streaming: UAC, adds the undo command
                                     # to the Steam app (backs up apps.json), restarts Apollo
```

It runs on quit (or on disconnect only if the app has terminate-on-pause), not on a plain
disconnect, so a paused session can still be resumed into the game.

## Host policy (per-device display/audio automation)

A global default plus optional per-client overrides decide what the host does while a client streams.

| Field | Values | Meaning |
|---|---|---|
| `display` | `stock` (default) | Apollo's existing behavior |
| | `primary` | Virtual display becomes primary, physical monitor stays extended |
| | `exclusive` | Virtual display becomes primary, physical monitor is detached |
| `mute_wavelink` | `false` (default) / `true` | Mute the Wave Link output while streaming |

Defaults equal stock Apollo, so an unconfigured install behaves exactly like upstream.

Display behavior (only when Apollo uses a virtual display for the session):
- `primary`: libdisplaydevice EnsurePrimary on the virtual display, then every other active display is
  placed touching it on its left, top-aligned (`VDISPLAY::arrangeOthersLeftOf`, not saved to the Windows DB).
- `exclusive`: libdisplaydevice EnsureOnlyDisplay; physical monitors are detached for the session.
- The initial topology is persisted (`config\display_device.state`) and restored synchronously on
  terminate *before* the virtual display is removed, on pause (re-applied on resume using the resuming
  client's policy), and on the next start if Apollo crashed mid-session.
- Fork change: `display_device::init` no longer deletes that state file when `dd_configuration_option`
  is disabled, since host policy uses it regardless.

Storage:
- Global: `sunshine.conf` keys `host_display_policy = stock|primary|exclusive`, `host_mute_wavelink = enabled|disabled`,
  `host_touch_scale = off|100-300` (steps of 25; see Touch mode below).
- Per client: `host_display` / `host_mute_wavelink` on each `named_devices` entry in `sunshine_state.json`,
  only written when overridden. Stock Apollo ignores these keys (and drops them if it rewrites the file).

API (same cookie auth as the rest of `/api`):

```text
GET  /api/host-policy            -> { global: {display, mute_wavelink},
                                      clients: [{uuid, name, override: {display, mute_wavelink}, effective: {...}}] }
POST /api/host-policy            {display?, mute_wavelink?}  partial update, persisted, live for next session
POST /api/clients/host-policy    {uuid, display?, mute_wavelink?}  replaces the override;
                                  omitted fields = "inherit"; mute_wavelink is "inherit"|"on"|"off"
```

Live session (for the tray app and Handoff):

```text
GET  /api/session                -> { streaming, sessions: [{uuid, name, address, width, height, fps,
                                      bitrate_kbps, codec, hdr, running, started_at_ms}],
                                      app: null | {name, client_uuid, client_name, virtual_display, paused,
                                                   policy: {display, mute_wavelink}, applied_display},
                                      global: {...} }
POST /api/session/host-policy    {display?, mute_wavelink?}  applies to the running session now AND saves it
                                  as that device's override (web-UI launches: live only). status false when idle.
```

About this PC, for the tray's setup window (reads only):

```text
GET  /api/host                   -> { name, version, address,
                                      encoder: {name, hardware, hevc, av1, hdr},
                                      virtual_display,
                                      pairing: {waiting, name, seconds},
                                      devices: [{uuid, name, can_play}] }
POST /api/pin                    {pin, name, rights?}  rights: "play" gives the device every input and
                                  list, view and launch. Left out: upstream's rule (everything for the
                                  first device, view and list for the rest, whose game starts are refused)
```

`encoder` is what the last probe chose; `hardware` is false for the software encoder and when nothing
worked. `pairing` is a device that asked to pair and waits for its PIN: `name` is what it called itself,
`seconds` how long ago it asked. A device that gives up while its PIN is on screen is never heard from
again, so whoever reads this should stop believing an old request. An empty `name` in `/api/pin` keeps
the device's own. The PIN goes to the device that asked last, and a new attempt replaces one left behind
(Moonlight clients all send the same `uniqueid`; upstream kept the old session, with the old device's
certificate, so the attempt after a wrong PIN failed once more).

`app.policy` is what the session wants; `app.applied_display` is the topology right now (stock while paused).
Live changes switch topology in place (stock <-> primary <-> exclusive); a change made while paused is
applied on resume. `mute_wavelink` is state only in Apollo; Handoff acts on it.

Where nothing acts on it (any PC without Handoff), its controls are left out everywhere, since they
would change nothing: the host already moves the game's sound to the device by itself. The tray is
what knows (`PcCheck.HandoffPresent`), and says so in the library it reports: `setup.desk.sound`,
true or false. From there:
- a streaming device reads it in `GET /library` and leaves out its own desk speakers control;
- the host keeps it (`nvhttp::desk_sound`) and `GET /api/session` carries `desk_sound` once a tray
  has said; the web UI then leaves out the Desk audio tile on Home and the Desk audio rows on Devices;
- the tray's flyout leaves out its Desk audio tile, and the setup window its speakers question.
A host that no tray has reported to says nothing, and everything shows as before.

### A device's own policy (`/hostpolicy`, paired HTTPS port)

The endpoints above only answer on loopback, so a streaming device could not change its own settings.
`GET /hostpolicy` is served on the pairing-authenticated HTTPS port (47984), next to `/launch` and
`/cancel`. The client certificate identifies the device, so a device can only ever read or change its
own policy, and nothing new listens on the network.

```text
GET /hostpolicy                               -> <root status_code="200"><display>stock|primary|exclusive</display>
                                                 <mutedesk>0|1</mutedesk><live>0|1</live></root>
GET /hostpolicy?display=primary&mutedesk=1    same reply after the change. Either parameter may be omitted.
```

- A change is saved as that device's override and, when that device is the one streaming (`live` 1),
  applied to the running session at once, exactly like `POST /api/session/host-policy`.
- Reading needs the view or launch permission; changing needs launch. Otherwise status_code 403.
  Bad values give 400.
- Any call marks the device as managing its own policy until Apollo restarts. `/api/session` reports
  it as `app.client_manages_policy`, and the tray app then leaves its connect flyout closed for that
  device. A client that wants this asks before every launch (Pythia does).
- Stock Moonlight clients never call it, so nothing changes for them.

### Changing the video data rate while playing (`/bitrate`, paired HTTPS port)

The streaming protocol fixes the video data rate when a stream starts. A client that sees its
network struggling can only put up with it or reconnect. The fork lets the streaming device ask
for a different rate for its own stream, and the encoder changes without a key frame, so the
picture carries on.

```
GET /bitrate           -> <root status_code="200"><live>0|1</live><asked>0</asked><encoder>KBPS</encoder></root>
GET /bitrate?kbps=N    -> the same, after asking for N
```

- `N` is what the client would have asked for at launch. Apollo makes the same allowances it makes
  then (error correction, sound, packet overhead, and `max_bitrate` if set), and `encoder` is the
  rate the encoder was given. Anything under 1000 is raised to 1000.
- `live` is 1 only with the NVENC encoder, which can be reconfigured in place. With any other
  encoder the call changes nothing and reports `live` 0, so a client can tell and stop asking.
- The change lands on the next frame and is logged at info level. `/api/session` reports the new
  rate as `bitrate_kbps`.
- Needs the view permission and a running stream from the asking device (404 without one).
- Stock Moonlight clients never call it.

### Is the game up yet (`/gamestate`, paired HTTPS port)

Apollo cannot tell when a game started through a launcher such as Steam is actually on screen, so
a client that opens the stream at once shows the desktop while the launcher works. The tray app
can tell, and reports it; the streaming device asks Apollo.

```
POST /api/session/game-state  {"state": "starting|running|ended"}   web UI port, tray token
GET  /gamestate   -> <root status_code="200"><managed>0|1</managed><state>none|starting|running|ended</state></root>
```

- `managed` is 1 when the running app carries a source marker (`pythia-source` in apps.json, which
  the tray's Steam catalog writes). The same marker is sent in `/applist` as `<Source>`, so a client
  knows before launching which entries are games that will be reported on.
- `state` is what was last reported for the running app. It is forgotten at every launch, so a new
  launch always starts at `none`. Kept in memory only.
- `/api/session` carries `app.source` and `app.game_state`, so the reporter can see what Apollo
  holds and send again after a launch.
- The tray reports `running` once Steam names the game as its running game and the window in front
  belongs to a program in the game's install folder, or after 15 seconds of Steam naming it if no
  such window can be attributed. A game that drops out goes back to `starting` at once and to
  `ended` after 6 seconds away. It checks twice a second while such a game is the running app.

### Another screen shape while a game runs (`/resume`, paired HTTPS port)

A client that leaves a game and rejoins it asking for another size (16:9 to 21:9, say) is given a
virtual display of that size. Stock Apollo keeps the display the game was launched on and scales
the picture into the size asked for, with bars: the display driver offers a virtual display only
the size it was made with, plus the common 16:9 sizes, and has no call to add one.

- On `/resume`, when the app is on a virtual display and the size asked for (after the app's or
  the client's scale factor) differs from the display's: a second display of the new size is
  added, set up as at launch (mode, the "isolated" arrangement), and only then is the old one
  removed. The host policy's topology is given back first if it is still in force, and applied
  again, to the new display, when the stream starts.
- Before the old display is removed, the windows on it are moved to the new one: a window that
  filled the old display (a game without a border) fills the new one, a maximized one is
  maximized there, others keep their place as far as they fit. Left to itself Windows puts them
  on the primary display, which at that moment is the desk's monitor: seen on 2026-12-19, the
  game stayed behind and the stream showed an empty desktop.
- Only with no client streaming. The handler waits up to 2.5 seconds for the rejoining client's
  own earlier session to finish closing; if a client is still streaming after that, the display
  stays as it is and the log says so.
- Each size is a monitor of its own to Windows, at launch as well as at a rejoin: the size is
  mixed into the whole id the display is made with (`display_identity`). The driver builds a
  display's EDID from the first bytes of that id and the EDID is all Windows knows a monitor by,
  so a display made at another size under the same id is the same monitor, and Windows puts it
  back at the resolution it last saw that monitor at whenever the set of active displays
  changes. While two such displays exist the driver also hands the new one the old one's list
  of modes. Seen on 2026-12-19, when only the last bytes of the id carried the size: a game
  launched at 2560x1080 came up on a 1920x1080 display, and the change back to 1920x1080 then
  gave 2560x1080.
- After every change of the set of displays (launch, the old display's removal, the host
  policy's topology at a rejoin or changed while streaming) the display's size is read back and
  set again if Windows has it at another (`ensure_virtual_display_mode`). With a game already on
  the display this is done only if the size was right before the change: a game that has put the
  display at a resolution of its own is left alone.
- If the old display had HDR on, it is turned on for the new one a second later.
- `/gamestate` gains `<screenwidth>`, `<screenheight>` (the size the stream's virtual display
  was made for, zeros when the app is not on one) and `<screenreshape>1</screenreshape>`, so a
  client can tell that this Apollo does it and can check afterwards that it did. It also gains
  `<screennowwidth>` and `<screennowheight>`: the size Windows has that display at this moment.
  They differ when something has changed the display's resolution since, a game in exclusive
  full screen at a resolution of its own most often, and then the picture has bars whatever
  shape was asked for.
- What a game makes of its display being swapped is the game's business. A borderless window
  follows the display; a game in exclusive full screen may need its own resolution setting.

### Local API token

Companion apps authenticate without the web UI password: on every start Apollo writes a random token to
`%ProgramData%\ApolloFork\api.token` (protected DACL: SYSTEM + Administrators full, INTERACTIVE read) and
accepts it in the `X-Apollo-Token` header **from loopback only**. Re-read the file on 401 (it rotates on
restart). Browsers can't read the file, and a page can't send the custom header cross-origin without a
CORS preflight Apollo never grants.

`/api/clients/list` also returns `host_display`, `host_mute_wavelink` and `host_touch_scale` per client. The existing
`/api/clients/update` endpoint is unchanged and never touches the override.

## Tray app (`tray/ApolloTray`)

C# .NET 10 WPF (Fluent) tray app in the same style as Handoff: left-click opens a Windows 11 flyout,
right-click a native menu. Talks to Apollo only through the local token API above.

- Flyout: who's streaming (resolution, fps, codec, bitrate, duration) + Disconnect; **Desk monitor**
  tile (on = `primary`, off = `exclusive`) and **Desk audio** tile (`mute_wavelink`, acted on by Handoff;
  left out where Handoff is not installed).
  While something runs the tiles change the session live and save it for that device; when idle they
  set the global defaults. Pair a device: PIN + name -> `POST /api/pin`.
- When a device connects the flyout opens by itself on the **streamed display** (from `app.display_name`
  in `/api/session`, placed per monitor in pixels), so it can be adjusted from the device; it closes
  after 15 s unless used. Toggle: menu > "Show when a device connects" (HKCU\Software\ApolloTray).
  It stays closed for a device that manages its own policy (`app.client_manages_policy`, see
  `/hostpolicy`), because that device already has these controls on its own screen.
- **Touch mode** tile (`touch_scale`): see below. The menu's Touch mode submenu picks the scale.
- **Pause media when a game starts** (menu toggle, default on): when Steam's `RunningAppID` changes to
  a game, everything playing in Windows' media controls (a browser video, Spotify) is paused. Works
  streaming or not. `--pause-media` runs the pause once and exits (testing).
- **Show Steam games in Apollo** (menu toggle, default off): see "Steam catalog" below.
- Menu: the same toggles, Disconnect, Setup, Open Apollo settings, Start with Windows, Quit.
- **Setup window** (`SetupWindow`, `Setup.cs`): five steps in the product's black and gold. What this
  PC can do (`/api/host`; no hardware encoder stops here with the reason), what happens to the desk
  monitor while playing (the global host policy; the speakers question only where Handoff is
  installed, since nothing else acts on it), Steam and the optional library key (tried before it is
  saved, never shown), pairing (four digit boxes; says who is asking, gives this PC's address, and
  tells a wrong PIN from nobody asking by whether a new device appears), and a summary.
  It opens by itself on the first start of the tray for a Windows account, never on a PC that has
  used the tray before, and is in the menu after that. `--setup` opens it in the running tray;
  `--setup=play|games|pair|ready` opens it at that step.
  Everything it shows comes through `ISetupBackend`, so it can be drawn and stepped through with no
  host, Steam account or headset (all three modes show no window and change nothing):
  `--setup-shots <folder>` draws every screen and state into PNG files, `--setup-selftest <file>`
  steps through them against made-up PCs, `--check-pc <file>` writes what the first step would say
  about this PC.
- Log: `%LOCALAPPDATA%\ApolloTray\apollotray.log`. Re-launching the exe opens the flyout; `--menu` opens the menu.

```powershell
# install / update (quit the running tray first)
Get-Process ApolloTray -EA SilentlyContinue | Stop-Process
dotnet publish tray/ApolloTray -c Release -r win-x64 --self-contained false -o "$env:LOCALAPPDATA\Programs\ApolloTray"
```

Installed copies add themselves to HKCU Run on first start; builds under `bin\` never do.

### Steam catalog

With "Show Steam games in Apollo" on, the tray keeps Apollo's app list in step with the installed
Steam library, so Moonlight clients (and Pythia on the Vision Pro) list the games without anyone
adding them by hand. It lives in the tray, not in Apollo, because Steam's state is per user and
Apollo runs as SYSTEM.

- **What is scanned**: every `appmanifest_*.acf` in each library from `libraryfolders.vdf` that is
  fully installed (`StateFlags` bit 4). Runtimes, redistributables and dedicated servers are left
  out (`SteamLibrary.IsTool`). Other software Steam sells (Wallpaper Engine) is not told apart.
- **The app each game gets**: empty `cmd`, `detached: ["steam://rungameid/<id>"]`, an undo command
  that runs `close-steam-game.ps1 -AppId <id>`, and three extra keys: `pythia-source`
  (`steam:<id>`), `pythia-library`, `pythia-template`. Only apps with `pythia-source` are
  ever changed or removed; hand-made apps are left alone, and a game whose name matches one is skipped.
- **Covers**: Steam's cached portrait capsule (`appcache\librarycache\<id>\...`) converted to PNG in
  `%LOCALAPPDATA%\ApolloTray\covers`, because Apollo only serves PNG.
- **Wide art**: beside each cover the tray also exports, unconverted, Steam's banner for the game
  (`library_hero`) as `<cover>.wide.jpg` and the game's name as a picture (`logo`) as
  `<cover>.logo.png`, for a client that shows a game in a wide frame and lays one over the other
  (Pythia's library row). A game with no banner, or no name picture, gets Steam's header as the
  wide file and no logo; a shortcut gets its wide grid art (`config\grid\<id>.png`), or its hero
  and logo. `/appasset` serves them as `AssetIdx=1` (wide) and `AssetIdx=2` (logo) and answers
  404 for a game that has none; `AssetIdx=0`, the only one stock clients ask for, is the cover as
  before. Nothing in `apps.json` changes.
- **When it writes**: only while nothing is running. Apollo reloads its app list on every save and
  that ends the running session, so the sync waits for an idle poll (start-up, then every 5 minutes,
  and right after the setting changes).
- **A game on an unplugged drive** is kept, not removed. Turning the setting off removes every
  entry the tray created.
- **Game exit**: Apollo cannot see a Steam game exit (it only started the URL handler). While one of
  these apps is running the tray watches `RunningAppID`; once Steam has reported the game and then
  nothing for about 8 seconds, it ends the stream (`POST /api/apps/close`).
- **Programs the owner added to Steam** ("Add a Non-Steam Game") are listed too, read from the
  signed-in account's `userdata\<account>\config\shortcuts.vdf` (the account used last when Steam is
  not running). Hidden entries are left out, and so are entries whose program is not a file on the
  PC. Such an entry is marked `steam:shortcut:<id>`, launches with Steam's 64-bit id for it
  (`steam://rungameid/<id << 32 | 0x02000000>`), and takes its cover from the art set for it in
  Steam (`config\grid\<id>p.png`).
  Steam's `RunningAppID` says nothing useful for these, so the tray follows the processes
  (`GameFamily`): whatever runs from the program's folder, plus everything those start, because
  many such entries are launchers that start the real game from elsewhere and exit. The game is
  up when one of them has a window, and gone when none is left. A program that sits in a folder
  unrelated programs share (Windows, Downloads, a drive's root) is followed by itself, not by
  folder. On quit, Apollo's undo command closes by folder as far as that is safe, and the tray
  closes whatever else the family left running. It does not do that after Apollo itself restarts.
- **The whole library, installed or not** (menu: "Steam library key…"). The files on the PC only say
  what is installed, so the tray asks Steam's web service (`IPlayerService/GetOwnedGames`) with a
  key the owner makes for their own account at steamcommunity.com/dev/apikey and pastes into that
  window. The key is kept in `%LOCALAPPDATA%\ApolloTray\steam-web-key.bin`, encrypted for the
  Windows user (DPAPI), sent to api.steampowered.com and nowhere else, never logged, and never
  given to Apollo or a client. A new key is tried before it replaces the old one. The list is kept
  in `steam-owned.json` (app id, name, minutes played, last played) for the account it was fetched
  for, and fetched again when half a day old, only while nothing is streaming. "Remove the key"
  deletes both files.
  The games on it that are not installed here go on to Apollo (`POST /api/library`, names and
  numbers only), whenever that set changes and again after Apollo restarts, since Apollo keeps
  it in memory. A paired client reads it at `GET /library` on the paired port (JSON,
  `{"games":[{"appid","name","minutes","last"}]}`; needs the List Apps permission) and may ask
  for one to be installed with `GET /library/install?appid=N` (needs Launch Apps; only an id on
  the list is accepted). Apollo queues the request and counts it in `/api/session`
  (`install_requests`); the tray takes it (`POST /api/library/requests/take`), checks the game
  is on its own list and not installed, and hands it to Steam (`steam://install/N`), which
  shows its install window on the PC. Nothing is installed without that window being answered.
  The same post carries `"played": [{"source", "last"}]`: when Steam last saw each installed
  game played (`LastPlayed` in its manifest, `LastPlayTime` for a shortcut), by the marker its
  entry has in Apollo's app list. A client can order its list by it. This part needs no key.
  It also carries `"favorites": [number, ...]`: the owner's Favorites collection in Steam, read
  from the account's `config\cloudstorage\cloud-storage-namespace-1.json` (the record named
  `user-collections.favorite`), by Steam's number for each game. No key needed for this either.
- **Testing**: `ApolloTray.exe --scan-steam` and `--plan-steam` write
  `%LOCALAPPDATA%\ApolloTray\steam-report.json` (the games found; with `--plan`, also what would be
  added, updated or removed) and exit. Neither writes to Apollo.

### Touch mode

For small touch screens (the Switch). Apollo only stores `touch_scale` (global default + per device, also
settable live); the tray applies it, because these are per-user settings and Apollo runs as SYSTEM.
While a device with touch mode is streaming to a virtual display (not while paused):

- the stream's display scaling is set to the chosen percent (DisplayConfig's undocumented DPI get/set,
  relative to the display's recommended step; clamped to what Windows allows for that resolution,
  e.g. 175% max at 1080p)
- taskbar: search box -> search icon, Task View hidden (`WM_SETTINGCHANGE "TraySettings"` applies it live)
- touch keyboard opens on tap even with a keyboard attached (`TabletTip\1.7` TouchKeyboardTapInvoke=2)

Originals go to `%LOCALAPPDATA%\ApolloTray\touch-restore.json` before anything changes and are put back
when the stream stops or touch mode is turned off; a leftover file (crash, reboot) is restored on the
next tray start. Scaling is restored live if the display still exists, otherwise in
`HKCU\Control Panel\Desktop\PerMonitorSettings`.

## VR games

A VR game chosen in the headset's library starts on the PC with nobody at it, plays in the
headset, and the PC is put back afterwards. The picture goes through Apple's Foveated Streaming
(visionOS 26.4 and later) and NVIDIA's CloudXR, not through this host's own video path.

Who does what:

| Part | Runs as | Does |
| --- | --- | --- |
| Host (`src/vr_session.*`) | the service | Stands between the headset and the tray: takes requests, reports where the session is, keeps the settings and how each game's hands are held. Makes SteamVR the PC's OpenXR runtime for a session when the owner allows it |
| Tray (`VrSession.cs`, `VrSteamFiles.cs`) | the signed-in user | Runs the session: SteamVR, the endpoint, the game, and putting SteamVR back |
| Endpoint (`scripts/fork/vr-proof/endpoint`) | started by the tray | What the headset connects to: Apple's sample endpoint classes without the window, driving NVIDIA's CloudXR |
| SteamVR driver (`driver-pythia.patch`) | inside SteamVR | Makes the headset a SteamVR headset and bare hands its controllers |
| Numbers (`scripts/fork/vr-proof/stats`) | started by the tray | Asks SteamVR for the game's frame rate, for the headset's panel |

The last three are built by `scripts/fork/vr-proof/build.ps1` into a folder of the owner's
choosing (the "VR folder", set on the web UI's VR page). They are MIT-licensed programs of their
own and NVIDIA's files sit beside them, downloaded from NVIDIA with its licence accepted by the
PC's owner: none of that is part of this GPL host or of its installer yet.

### A session

1. The headset asks: `GET /vr/start?appid=<Steam app id>` (paired HTTPS port; the device needs
   the right to launch, and the game has to be in the host's app list as `steam:<id>`).
2. The tray, which reports to the host once a second (`POST /api/vr/sync`), collects the request.
   It closes SteamVR, takes a copy of three of its files (the driver list
   `openvrpaths.vrpath`, `steamvr.vrsettings`, `chaperone_info.vrchap`) into
   `%LOCALAPPDATA%\Pythia Host\vr-before`, makes ours the only extra driver, gives SteamVR a room
   for it, and starts the endpoint.
3. The headset reads `GET /vr` until the stage is `waiting`, then connects to the address and
   port given there (TCP 55000 by default; a headset that has not met the PC is shown a pairing
   code in a small window).
4. Once the headset is connected the tray starts SteamVR, and then the game
   (`steam://launch/<id>/VR`). Steam is left alone for 90 seconds with a game it was asked to
   start. A game that closes itself within 90 seconds twice ends the session with a message; a
   game closed later was quit by the wearer, and the session ends with it.
5. The session ends on `GET /vr/stop`, from the web UI, when the endpoint dies, or when no
   headset has been connected for five minutes. The game and SteamVR are closed, the endpoint
   stopped, and the copy put back byte for byte (checked by SHA-256).

Stages reported by `/vr`: `idle`, `preparing`, `waiting`, `starting`, `playing`, `ending`,
`failed` (with `message`, in words for the wearer).

### What is put back, and when things go wrong

Other VR software on the PC registers its own SteamVR driver and often owns the OpenXR runtime.
It has to find both as it left them.

- SteamVR's three files: put back by the tray at the end of every session, and at the tray's
  next start if a session was cut short (the copy still being there is the sign).
- The OpenXR runtime (`HKLM\SOFTWARE\Khronos\OpenXR\1\ActiveRuntime`): changed only when "OpenXR
  games" is on. Put back when the tray reports the session over, when the tray has been silent
  for 20 seconds, and when the host starts and finds it still changed. Only ever from the value
  the host set: a change made by something else meanwhile is left alone. The file it is set to
  comes from the tray and is checked: it has to be `steamxr_win64.json` in the SteamVR folder of
  a library of the Steam the machine's registry names.
- Tried by taking things away from a waiting session (2026-12-22): with the endpoint ended, the
  tray closed the session within a second and said why; with the tray ended, the endpoint and
  NVIDIA's programs closed by themselves, and the tray put SteamVR's files back when it was
  started again.

### Hands

Someone without controllers plays with bare hands. The driver places the game's controller
where SteamVR itself poses a hand on a Touch controller, and the wearer can turn and shift it
from the headset. The host keeps those numbers, one set for every game and one of its own for
any game that was adjusted while it ran, and writes the set in use to
`%ProgramData%\Pythia Host\vr-hands.txt`, which the driver reads while a game runs (SteamVR's
own settings are put back after every session, so nothing of ours can live there).

`GET /vr/hands` reads them and, for a device with the right to launch, changes what its
arguments name: `pitch`, `yaw`, `roll` (degrees), `x`, `y`, `z` (metres), the same with `left.`
in front, `glove` (`grip`, `fingers`, `hidden`), `grip` (`middle`, `fist`, `none`), `input`,
`controller_like` and `controllers` (see Controllers below), and `pause` (`1` keeps the hands' and the
controllers' buttons from the game for eight seconds, `0` gives them back).

### Controllers

A headset can have tracked controllers of its own (PlayStation VR2 Sense on a Vision Pro). The
driver has always known them: it reads them from CloudXR as Oculus Touch controllers and gives
them to SteamVR as PlayStation VR2 Sense, with its own bindings and pictures. What it cannot do
is tell them from hands. CloudXR presents a bare hand as a controller as well, so going by what
is tracked, hand and "controller" kept taking each other's place, and with it the game's hands
and guns. So which of the two a game gets is said, not seen:

- `input` (saved): `auto`, `hands` or `controllers`. On `auto` it is the controllers while the
  headset says it has any switched on, and the hands when it has none.
- `controllers=<n>` on `/vr/hands`: the headset saying how many it has on, as that changes and
  every so often while it plays. Kept for the session it was said in, not saved.
- `controller_like` (saved): `sense` or `touch`, what games are told the controllers are. For
  a game with no bindings for PlayStation controllers. Read by the driver when SteamVR starts.
  Settable from the web console and, on `/vr/hands`, from the headset's panel.

The answer of `/vr/hands` carries `input`, `controllers` and `using` (`hands` or `controllers`),
and the driver's file two more lines: `input_now` (`hands` or `controllers`) and
`controller_like`. The driver follows `input_now` while a game runs (`PythiaHost.h` in
`driver-pythia.patch`); a driver from before, or one with nothing said, plays with hands only as
it did. A pause holds the controllers' buttons back as it does the hands', and on each side the
driver writes into SteamVR's log what CloudXR presents there, whether it is tracked and whether
its buttons arrive (`Pythia:` lines in `vrserver.txt`).

Not yet seen with real controllers (written 2026-12-24): whether a Vision Pro sends them to
CloudXR through Apple's streaming session at all, how they sit in a game, and vibration.

### Local API and the web UI

| Route | Does |
| --- | --- |
| `GET /api/vr` | Settings, every hold, the session, what the tray found on the PC, the OpenXR runtime now |
| `POST /api/vr/sync` | The tray's report in; requests and settings out |
| `POST /api/vr/settings` | `kit` (the VR folder), `address`, `glove`, `grip`, `input`, `controller_like`, `openxr_switch` |
| `POST /api/vr/hold` | Set a game's hold (`key`, `right`, `left`) or remove it (`remove`) |
| `POST /api/vr/stop` | End the session |

Saved in `config\pythia-host-vr.json`. The web UI's VR page shows all of it.

### Not there yet

- The installer does not set up VR: the VR folder is built with `build.ps1` on a PC with the
  build tools, and the firewall rules for CloudXR are added by `firewall.ps1`.
- Game sound in the headset has not been checked.
- The headset's controllers are built in and not yet tried on a headset (see Controllers).
  A gamepad during a VR session is not there.
- Whether the PC's desk monitor and desk audio rules should apply to VR sessions.

## Places (`/places`, paired HTTPS port)

The headset app can draw a 360-degree picture all round its wearer while a game plays on a
screen (a "place"). Such pictures are made on the PC, and this is how they reach the headset
without anyone carrying a file: the PC's owner puts them in one folder, and a paired device
lists that folder and fetches from it. `src/places.{h,cpp}`, handlers in `src/nvhttp.cpp`.

- **The folder**: `Pythia Places` in the PC's shared pictures folder
  (`C:\Users\Public\Pictures\Pythia Places`), which every user of the PC can write to and the
  host, running as the system, can read. `places_dir = D:\Somewhere` in the settings file moves
  it. The default folder is made the first time a device asks for the list.
- **A place** is one picture file directly in the folder (`.jpg`, `.jpeg`, `.png`, `.heic`,
  `.heif`), up to 512 MB: `Crypt room.jpg`. Folders inside the folder, names starting with a dot
  and every other kind of file are not offered.
- **Its parts** sit beside it, named after it: `Crypt room.card.jpg` (a small picture for the
  headset's list, part `card`), `Crypt room.depth.png` (how far away everything is, `depth`),
  `Crypt room.motion.mp4` (a looping film of what moves, `motion`) and `Crypt room.motion.json`
  (where each part of the film belongs, `motion-map`). Any other file called
  `Crypt room.<part>.<ending>` is a part too, by the name `<part>` (lower-case letters, digits,
  hyphens; endings jpg, jpeg, png, heic, heif, mp4, json, bin): the headset app's solid model
  of a place comes that way (`scan`, `scan-picture`), and a new kind of part needs no change
  here. A picture named after a place in this way is that place's part, not a place.
- `GET /places` answers `{"folder":"...","places":[{"id":"Crypt room.jpg","name":"Crypt room",
  "bytes":15546699,"modified":1766690000,"card":true,"parts":{"depth":{"bytes":2738643,
  "modified":1766690000}}}]}`, by name.
- `GET /places/file?id=Crypt%20room.jpg&part=picture` answers the file; `part=<name>` that
  part. `id` is looked up in the list and `part` among the files found beside the place;
  neither is joined to a path, so nothing outside the folder can be asked for
  (`tests/unit/test_places.cpp`).
- **Who may ask**: a paired device with the right to list this PC's games. Nothing is sent
  anywhere unasked.
- The headset app's capture tools put a finished place there
  (`tools/environments/publish_place.py` in the app's repository).

Not there: a setting for the folder in the web console, and sound for a place.

## Tests

```powershell
# separate build dir so the release build stays untouched
C:\msys64\usr\bin\bash.exe -lc "cmake -B build-tests -G Ninja -S . -DBUILD_TESTS=ON -DBUILD_DOCS=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 && ninja -C build-tests test_sunshine"
build-tests\tests\test_sunshine.exe --gtest_filter=HostPolicy*
```

## Fork changes vs upstream v0.4.6

- `src/platform/windows/input.cpp`: skip local synthetic-pointer declarations on mingw-w64 >= 15,
  which now ships them in `winuser.h`.
- `tests/CMakeLists.txt`: exclude upstream's `test_http_pairing.cpp`, which no longer compiles against
  Apollo's own nvhttp signatures.
- Host policy: `src/host_policy.{h,cpp}` (new), `config.{h,cpp}`, `crypto.h`, `nvhttp.{h,cpp}`,
  `confighttp.cpp`, `tests/unit/test_host_policy.cpp`.
- Places: `src/places.{h,cpp}` (new), two handlers in `nvhttp.cpp`, the `places_dir` setting in
  `config.{h,cpp}`, `BRAND_VENDOR_W` in `branding.h.in`, `tests/unit/test_places.cpp`.
- Pairing (`nvhttp.{h,cpp}`, `confighttp.cpp`, `video.{h,cpp}`): `/api/host`, the `rights` option of
  `/api/pin`, the list of devices waiting for a PIN (its own lock: it is read from the web console's
  thread while pairings come and go on nvhttp's), and `insert_or_assign` where upstream's `emplace`
  kept a pairing session a device had left behind.
- `src/process.cpp`: one thread at a time ends the running app or replaces the app list
  (`lifecycle_mutex`). Upstream lets a second thread run `terminate()` beside the first and lets
  an app saved through the API (`refresh`) move a new `proc_t` over the one being ended.
  `running()` reports nothing running from the first moment of `terminate()`, while the undo
  commands still have seconds to go, so a companion that waits for "nothing running" before it
  saves an app (the tray's Steam catalog) arrives exactly then. Seen 2026-12-19 23:38: the undo
  commands ran twice, then an access violation, and the service restarted Apollo.
- `src/stream.cpp`: a stream that ends leaves the device's virtual Steam Controller alone when the
  same device has another stream connected. A device that gives up on a launch and starts another
  leaves the first stream behind until its ping timeout, seconds into the second. Seen 2026-12-20
  18:53:07: the controller of the live stream was removed four seconds in.
- `src/nvhttp.cpp`, `src/confighttp.cpp`: the log says who asked to end the running app
  (`Quit asked for by [device]`; `Ending the running app, asked for over the local API from
  [address] by [program]`). The tray names itself (`PythiaHostTray/<version>`) in its requests.
  Before, an app ended seconds after its launch left no trace of who had asked.
