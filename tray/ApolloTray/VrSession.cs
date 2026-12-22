using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ApolloTray;

/// <summary>
/// The pieces a VR session is run with, in one folder: the endpoint a headset connects to, the
/// SteamVR driver that turns the headset into a SteamVR headset, and NVIDIA's CloudXR beside
/// both. The folder is the owner's to choose (the pieces are large, and NVIDIA's are fetched
/// from NVIDIA under its licence), so it is a setting of the host.
/// </summary>
public sealed record VrKit(string Folder)
{
    public string Endpoint => Path.Combine(Folder, "endpoint", "PythiaVrEndpoint.exe");
    public string Driver => Path.Combine(Folder, "driver");
    /// <summary>The program that asks SteamVR how the game is doing. A kit without it works, with fewer numbers.</summary>
    public string Numbers => Path.Combine(Folder, "endpoint", "PythiaVrStats.exe");

    /// <summary>What a session cannot run without, each with the word a person is told when it is absent.</summary>
    IEnumerable<(string File, string What)> Needed()
    {
        yield return (Endpoint, "endpoint");
        yield return (Path.Combine(Folder, "endpoint", "NvStreamManagerClient.dll"), "cloudxr");
        yield return (Path.Combine(Folder, "endpoint", "Server", "NvStreamManager.exe"), "cloudxr");
        yield return (Path.Combine(Driver, "driver.vrdrivermanifest"), "driver");
        yield return (Path.Combine(Driver, "bin", "win64", "driver_cloudxr.dll"), "driver");
    }

    /// <summary>The parts that are not there: "endpoint", "cloudxr", "driver". Empty when the kit is whole.</summary>
    public IReadOnlyList<string> Missing() => Folder.Length == 0
        ? new[] { "endpoint", "cloudxr", "driver" }
        : Needed().Where(n => !File.Exists(n.File)).Select(n => n.What).Distinct().ToList();

    public bool Whole => Missing().Count == 0;
}

/// <summary>One of this PC's addresses a headset could reach.</summary>
public sealed record VrAddress(string Ip, string Adapter, bool Gateway)
{
    /// <summary>
    /// This PC's IPv4 addresses, the likeliest first: an adapter with a way out to other networks
    /// is the home network as a rule; one without is a virtual switch. Never a link-local one.
    /// </summary>
    public static IReadOnlyList<VrAddress> All()
    {
        var found = new List<VrAddress>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties about;
                try { about = adapter.GetIPProperties(); } catch (NetworkInformationException) { continue; }
                var gateway = about.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var address in about.UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var parts = address.Address.GetAddressBytes();
                    if (parts[0] == 169 && parts[1] == 254) continue;
                    found.Add(new VrAddress(address.Address.ToString(), adapter.Name, gateway));
                }
            }
        }
        catch (NetworkInformationException) { }
        return found.OrderByDescending(a => a.Gateway).ToList();
    }

    /// <summary>The address to listen on: the one asked for if this PC still has it, else the likeliest.</summary>
    public static string? Choose(string? asked, IReadOnlyList<VrAddress> all) =>
        !string.IsNullOrWhiteSpace(asked) && all.Any(a => a.Ip == asked) ? asked : all.FirstOrDefault()?.Ip;
}

/// <summary>Where a VR session is.</summary>
public enum VrStage
{
    /// <summary>No session. SteamVR is as the owner left it.</summary>
    Idle,
    /// <summary>Closing SteamVR, switching its driver, starting the endpoint.</summary>
    Preparing,
    /// <summary>The endpoint is listening: the headset can connect.</summary>
    Waiting,
    /// <summary>The headset is connected and the game has been asked to start.</summary>
    Starting,
    /// <summary>The game runs.</summary>
    Playing,
    /// <summary>Closing the game and putting SteamVR back.</summary>
    Ending,
    /// <summary>The session could not go on. SteamVR has been put back; the message says why.</summary>
    Failed,
}

/// <summary>What is told about a VR session: to the host, and through it to the headset and the web page.</summary>
public sealed record VrStatus(VrStage Stage, int AppId = 0, string? Ip = null, int Port = 0, bool Headset = false, bool Game = false,
    bool Pairing = false, string? Message = null)
{
    public static readonly VrStatus Idle = new(VrStage.Idle);
}

/// <summary>
/// Runs a VR session on this PC from start to end, with nobody at it.
///
/// To start: SteamVR is closed, a copy is taken of its files, ours becomes its only extra driver,
/// and the endpoint is started. The headset then connects, and only then is SteamVR started, and
/// the game once SteamVR is up: CloudXR may start afresh for a new connection, and a SteamVR that
/// was already running loses it and quits. For the same reason a SteamVR that goes away under a
/// connected headset is started again, and the game after it.
///
/// To end: the game and SteamVR are closed, the endpoint is told to stop, and the copy is put
/// back, so that whatever VR software the owner has finds SteamVR as it left it. The same is
/// done when the endpoint dies, when no headset comes, and at the tray's start if a session was
/// cut short.
/// </summary>
public sealed class VrSession : IDisposable
{
    public const int Port = 55000;
    public const string BundleId = "dev.rogersquare.pythia";

    /// <summary>How long the endpoint may take to say it is ready (CloudXR starting, mostly).</summary>
    static readonly TimeSpan ReadyWithin = TimeSpan.FromSeconds(90);
    /// <summary>How long a session waits for a headset that never comes, or does not come back.</summary>
    static readonly TimeSpan HeadsetWithin = TimeSpan.FromMinutes(5);
    /// <summary>
    /// How long Steam is left alone with a game it was asked to start. Steam checks files, syncs
    /// saves and may start the game twice by itself; asking again in the middle of that only
    /// closes what it had just got running (seen with Beat Saber, 2026-12-21).
    /// </summary>
    static readonly TimeSpan BetweenLaunches = TimeSpan.FromSeconds(90);
    const int LaunchTries = 3;
    /// <summary>How long SteamVR may take to come up before it is started again.</summary>
    static readonly TimeSpan BetweenSteamVrStarts = TimeSpan.FromSeconds(45);
    const int SteamVrTries = 3;
    /// <summary>SteamVR is given this long with its programs up before a game is started into it.</summary>
    static readonly TimeSpan SteamVrSettles = TimeSpan.FromSeconds(4);
    /// <summary>A game gone sooner than this after it came up closed itself; later, the wearer quit it.</summary>
    static readonly TimeSpan PlayedForReal = TimeSpan.FromSeconds(90);
    const int QuickExits = 2;

    readonly VrSteamFiles _files;
    readonly object _gate = new();
    readonly SemaphoreSlim _busy = new(1, 1);

    VrStatus _status = VrStatus.Idle;
    Process? _endpoint;
    CancellationTokenSource? _watch;
    string? _pairPicture;
    /// <summary>The game's folder in Steam's library: what runs from it is the game.</summary>
    string? _gameFolder;
    volatile bool _headset;
    DateTime _headsetSeen;
    DateTime _launched;
    int _launches;
    DateTime _steamVrAsked;
    int _steamVrStarts;
    DateTime? _steamVrUp;
    /// <summary>Since when the game has been seen running, for the start it is on now.</summary>
    DateTime? _gameUp;
    int _quickExits;
    /// <summary>Where the headset asked from: the delay to it is measured.</summary>
    string? _headsetAddress;
    Process? _gpuWatch;
    Process? _gameWatch;
    volatile IReadOnlyDictionary<string, double> _stats = new Dictionary<string, double>();
    double? _gpu, _encoder, _ping, _fps, _frameMs;
    bool _pingSaid;
    DateTime _gameNumbersAt = DateTime.MinValue;

    /// <summary>
    /// Numbers about the stream while a headset is connected, for the panel it shows in VR:
    /// "fps" and "frame_ms" (the game's own frame rate and how long the card takes over a frame,
    /// from SteamVR), "gpu" and "encoder" (percent of the graphics card), "ping_ms" (to the
    /// headset and back). The headset's own VR streaming tells an app nothing, so they come from here.
    /// </summary>
    public IReadOnlyDictionary<string, double> Stats => _stats;

    /// <summary>The owner lets the host make SteamVR the PC's OpenXR runtime for a session.</summary>
    public bool OpenXrSwitch { get; set; }
    /// <summary>The host has done so (or it is not wanted): a game that uses OpenXR will find SteamVR.</summary>
    public bool OpenXrReady { get; set; } = true;

    public VrSession(VrSteamFiles? files = null) { _files = files ?? new VrSteamFiles(); }

    /// <summary>Raised, on any thread, when <see cref="Status"/> has changed.</summary>
    public event Action? Changed;

    /// <summary>Raised with the picture a new headset looks at to pair, and with null when it is no longer wanted.</summary>
    public event Action<string?>? PairingPicture;

    public VrStatus Status { get { lock (_gate) return _status; } }

    public bool Running => Status.Stage is not (VrStage.Idle or VrStage.Failed);

    void Set(VrStatus status)
    {
        lock (_gate)
        {
            if (_status == status) return;
            _status = status;
        }
        Log.Info($"VR: {status.Stage}" + (status.AppId != 0 ? $", game {status.AppId}" : "") + (status.Headset ? ", headset connected" : "")
            + (status.Message != null ? $". {status.Message}" : ""));
        Changed?.Invoke();
    }

    void Change(Func<VrStatus, VrStatus> change)
    {
        VrStatus next;
        lock (_gate) next = change(_status);
        Set(next);
    }

    /// <summary>
    /// At the tray's start: a copy of SteamVR's files that is still there means a session did not
    /// end as it should have (the tray was closed, the PC restarted). Put it back.
    /// </summary>
    public void Recover()
    {
        if (!_files.HasCopy) return;
        try
        {
            CloseSteamVr();
            StopStrayCloudXr(null);
            var wrong = _files.PutBack();
            Log.Info(wrong.Count == 0
                ? "VR: an earlier session was cut short; SteamVR's files have been put back as they were"
                : "VR: an earlier session was cut short, and not all of SteamVR's files could be put back: " + string.Join(", ", wrong));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Error("VR: putting SteamVR's files back after a cut-short session", ex);
        }
    }

    /// <summary>Starts a session for a game. One that is already running for it is left alone.</summary>
    /// <param name="headset">Where the headset asked from, when the host says.</param>
    public async Task StartAsync(int appId, VrKit kit, string? address, string? headset = null)
    {
        await _busy.WaitAsync();
        try
        {
            var now = Status;
            if (Running && now.AppId == appId && now.Stage != VrStage.Ending) return;
            if (Running) await EndLockedAsync(null);
            _headsetAddress = string.IsNullOrWhiteSpace(headset) ? null : headset;
            _pingSaid = false;
            await Task.Run(() => Begin(appId, kit, address));
        }
        finally { _busy.Release(); }
    }

    /// <summary>Ends the session, if there is one. <paramref name="failure"/> says why, when it did not end by being asked.</summary>
    public async Task EndAsync(string? failure = null)
    {
        await _busy.WaitAsync();
        try { await EndLockedAsync(failure); }
        finally { _busy.Release(); }
    }

    void Begin(int appId, VrKit kit, string? address)
    {
        Set(new VrStatus(VrStage.Preparing, appId));
        try
        {
            var missing = kit.Missing();
            if (missing.Count > 0) throw new InvalidOperationException("The VR parts are not all on this PC (" + string.Join(", ", missing) + "). See VR in Pythia Host's settings.");
            if (!_files.Known) throw new InvalidOperationException("SteamVR has not been started on this PC yet. Start it once from Steam, close it, and try again.");
            var ip = VrAddress.Choose(address, VrAddress.All())
                ?? throw new InvalidOperationException("This PC has no network address a headset could reach.");

            _gameFolder = GameFolder(appId)
                ?? throw new InvalidOperationException("That game is not installed in Steam on this PC.");
            CloseGame(_gameFolder);
            CloseSteamVr();
            _files.TakeCopy();
            _files.UseOnly(kit.Driver);
            _files.SetRoom();

            _headset = false;
            ForgetStarts();
            _headsetSeen = DateTime.UtcNow;
            StartEndpoint(kit, ip, appId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            Log.Error("VR: could not start a session", ex);
            CleanUp();
            Set(new VrStatus(VrStage.Failed, appId, Message: ex.Message));
        }
    }

    void StartEndpoint(VrKit kit, string ip, int appId)
    {
        var start = new ProcessStartInfo(kit.Endpoint)
        {
            WorkingDirectory = Path.GetDirectoryName(kit.Endpoint)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "--ip", ip, "--port", Port.ToString(), "--bundle-id", BundleId, "--take-over" }) start.ArgumentList.Add(argument);
        var endpoint = Process.Start(start) ?? throw new InvalidOperationException("The VR endpoint did not start.");
        _endpoint = endpoint;
        _watch = new CancellationTokenSource();
        var watch = _watch.Token;
        Change(s => s with { Ip = ip, Port = Port });

        // What the endpoint tells, a line at a time, for as long as it runs.
        _ = Task.Run(async () =>
        {
            try
            {
                while (await endpoint.StandardOutput.ReadLineAsync(watch) is string line) Heard(line, appId);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            if (!watch.IsCancellationRequested) _ = EndAsync("The VR endpoint on the PC stopped.");
        });
        // The things nobody tells: time passing, and SteamVR going away.
        _ = Task.Run(async () =>
        {
            var began = DateTime.UtcNow;
            try
            {
                while (!watch.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), watch);
                    Look(appId, began);
                    await MeasureAsync();
                }
            }
            catch (OperationCanceledException) { }
        });
        WatchGpu(watch);
        WatchGame(kit, watch);
    }

    /// <summary>
    /// The game's frame rate, from a small program of the kit that asks SteamVR's compositor
    /// (scripts/fork/vr-proof/stats). It waits by itself for SteamVR to be up, follows it through
    /// restarts, and prints a line every two seconds. A program of its own so that nothing it
    /// does inside SteamVR's library can take this one down with it.
    /// </summary>
    void WatchGame(VrKit kit, CancellationToken watch)
    {
        try
        {
            var library = _files.Runtime is string runtime ? Path.Combine(runtime, "bin", "win64", "openvr_api.dll") : null;
            if (library == null || !File.Exists(library) || !File.Exists(kit.Numbers)) return;
            var start = new ProcessStartInfo(kit.Numbers)
            {
                WorkingDirectory = Path.GetDirectoryName(kit.Numbers)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            start.ArgumentList.Add("--openvr");
            start.ArgumentList.Add(library);
            var tool = Process.Start(start);
            if (tool == null) return;
            _gameWatch = tool;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await tool.StandardOutput.ReadLineAsync(watch) is string line)
                    {
                        JsonElement said;
                        try
                        {
                            using var document = JsonDocument.Parse(line);
                            said = document.RootElement.Clone();
                        }
                        catch (JsonException) { continue; }
                        if (said.ValueKind != JsonValueKind.Object || !said.TryGetProperty("event", out var name) || name.GetString() != "numbers") continue;
                        double? Read(string key, double most) =>
                            said.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.GetDouble() is >= 0 and var number && number <= most ? number : null;
                        _fps = Read("fps", 400);
                        _frameMs = Read("frame_ms", 1000);
                        _gameNumbersAt = DateTime.UtcNow;
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Log.Info("VR: no game numbers (" + ex.Message + ")");
        }
    }

    /// <summary>
    /// The graphics card's load, from NVIDIA's own tool, which prints a line every two seconds
    /// for as long as the session runs. Without the tool there are no such numbers.
    /// </summary>
    void WatchGpu(CancellationToken watch)
    {
        try
        {
            var start = new ProcessStartInfo("nvidia-smi")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (var argument in new[] { "--query-gpu=utilization.gpu,utilization.encoder", "--format=csv,noheader,nounits", "-l", "2" }) start.ArgumentList.Add(argument);
            var tool = Process.Start(start);
            if (tool == null) return;
            _gpuWatch = tool;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await tool.StandardOutput.ReadLineAsync(watch) is string line)
                    {
                        // "46, 31": the first card's load and its encoder's.
                        var parts = line.Split(',');
                        if (parts.Length >= 2 && double.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gpu)
                            && double.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var encoder))
                        {
                            _gpu = gpu;
                            _encoder = encoder;
                        }
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Info("VR: no graphics card numbers (nvidia-smi was not found)");
        }
    }

    /// <summary>Every two seconds: the delay to the headset, and the numbers put together.</summary>
    async Task MeasureAsync()
    {
        if (!_headset)
        {
            if (_stats.Count > 0) _stats = new Dictionary<string, double>();
            return;
        }
        if (_headsetAddress != null)
        {
            try
            {
                using var ping = new Ping();
                var answer = await ping.SendPingAsync(_headsetAddress, 400);
                // Whole milliseconds are all Windows gives: 0 is "under one".
                _ping = answer.Status == IPStatus.Success ? Math.Max(answer.RoundtripTime, 0.5) : null;
                // Said once a session: whether this headset answers at all decides whether the number can be shown.
                if (!_pingSaid)
                {
                    _pingSaid = true;
                    Log.Info(_ping != null ? $"VR: the headset at {_headsetAddress} answers pings ({_ping:0.#} ms)" : $"VR: the headset at {_headsetAddress} does not answer pings ({answer.Status})");
                }
            }
            catch (Exception ex) when (ex is PingException or InvalidOperationException or SocketException or ArgumentException)
            {
                _ping = null;
            }
        }
        var numbers = new Dictionary<string, double>();
        // The game's own numbers only while they are fresh: a game that has gone has no frame rate.
        if (DateTime.UtcNow - _gameNumbersAt < TimeSpan.FromSeconds(6))
        {
            if (_fps is double fps) numbers["fps"] = fps;
            if (_frameMs is double frame) numbers["frame_ms"] = frame;
        }
        if (_gpu is double gpu) numbers["gpu"] = gpu;
        if (_encoder is double encoder) numbers["encoder"] = encoder;
        if (_ping is double delay) numbers["ping_ms"] = delay;
        _stats = numbers;
    }

    void Heard(string line, int appId)
    {
        JsonElement said;
        try
        {
            using var document = JsonDocument.Parse(line);
            said = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;     // NVIDIA's own notes share the output; ours are whole JSON objects
        }
        if (said.ValueKind != JsonValueKind.Object || !said.TryGetProperty("event", out var name)) return;
        string? Text(string key) => said.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool Flag(string key) => said.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

        switch (name.GetString())
        {
            case "ready":
                Change(s => s.Stage == VrStage.Preparing ? s with { Stage = VrStage.Waiting } : s);
                break;
            case "cloudxr":
                var headset = Flag("headset");
                if (headset != _headset)
                {
                    _headset = headset;
                    _headsetSeen = DateTime.UtcNow;
                    // A new connection gets a new count of tries, and SteamVR straight away.
                    if (headset) ForgetStarts();
                }
                Change(s => s with { Headset = headset });
                break;
            case "pair":
                _pairPicture = Text("picture");
                Change(s => s with { Pairing = true });
                PairingPicture?.Invoke(_pairPicture);
                break;
            case "paired-or-moved-on":
                _pairPicture = null;
                Change(s => s with { Pairing = false });
                PairingPicture?.Invoke(null);
                break;
            case "error":
                Log.Warn($"VR endpoint ({Text("where")}): {Text("message")}");
                if (Text("where") == "start") _ = EndAsync(Text("message") ?? "The VR endpoint could not start.");
                break;
            case "session":
                Log.Info($"VR endpoint: session {Text("status")}");
                break;
        }
    }

    /// <summary>Every two seconds while a session runs.</summary>
    void Look(int appId, DateTime began)
    {
        var status = Status;
        if (status.Stage is VrStage.Ending or VrStage.Idle or VrStage.Failed) return;
        var now = DateTime.UtcNow;

        if (status.Stage == VrStage.Preparing)
        {
            if (now - began > ReadyWithin) _ = EndAsync("NVIDIA's CloudXR did not start on the PC.");
            return;
        }
        if (!_headset)
        {
            // The game is left running for a headset that looks away for a moment. Not for ever.
            if (now - _headsetSeen > HeadsetWithin)
                _ = EndAsync(status.Stage == VrStage.Waiting ? "No headset connected, so VR was closed again on the PC." : null);
            return;
        }

        var names = Process.GetProcesses().Select(p => { using (p) return p.ProcessName; }).ToList();
        // SteamVR opens Room Setup over everything when it does not like its room. Ours is given
        // to it before it starts, so this is a second line of defence, not the way it is meant to go.
        if (names.Contains("steamvr_room_setup", StringComparer.OrdinalIgnoreCase)) CloseByName("steamvr_room_setup");

        // SteamVR first. The headset then has SteamVR's own scene to look at within seconds, where
        // it would otherwise look into nothing until the game is up; and a game started into a
        // SteamVR that is already there finds its headset at once.
        var steamVr = names.Contains("vrserver", StringComparer.OrdinalIgnoreCase) && names.Contains("vrcompositor", StringComparer.OrdinalIgnoreCase);
        if (!steamVr)
        {
            _steamVrUp = null;
            _gameUp = null;         // a game does not outlive its SteamVR in any way worth keeping
            if (now - _steamVrAsked < BetweenSteamVrStarts) return;
            if (_steamVrStarts >= SteamVrTries)
            {
                _ = EndAsync("SteamVR did not start on the PC.");
                return;
            }
            _steamVrStarts++;
            _steamVrAsked = now;
            Change(s => s with { Stage = VrStage.Starting, Game = false });
            StartSteamVr();
            return;
        }
        _steamVrUp ??= now;

        // Steam's "running app" names SteamVR itself while a VR game runs: look for the game's own programs.
        var game = _gameFolder != null && new GameFamily(_gameFolder).Refresh(Native.Processes());
        if (game)
        {
            _gameUp ??= now;
            Change(s => s with { Stage = VrStage.Playing, Game = true });
            return;
        }

        if (_gameUp is DateTime up)
        {
            // It was running and is gone.
            _gameUp = null;
            var ran = now - up;
            if (ran >= PlayedForReal)
            {
                Log.Info($"VR: the game was closed after {ran.TotalMinutes:0} min; ending the session with it");
                _ = EndAsync();
                return;
            }
            _quickExits++;
            Log.Info($"VR: the game closed itself {ran.TotalSeconds:0} s after it came up ({_quickExits} time(s))");
            if (_quickExits >= QuickExits)
            {
                _ = EndAsync(OpenXrSwitch
                    ? "The game closes itself right after it starts on the PC."
                    : "The game closes itself right after it starts. If it uses OpenXR, it needs SteamVR to be the PC's OpenXR runtime while it runs: turn on OpenXR games under VR in Pythia Host's web console on the PC.");
                return;
            }
            // Steam often starts such a game again by itself: see whether it does before asking.
            _launched = now - BetweenLaunches + TimeSpan.FromSeconds(20);
            Change(s => s with { Stage = VrStage.Starting, Game = false });
            return;
        }

        if (now - _steamVrUp < SteamVrSettles) return;
        // A game that uses OpenXR goes wherever the PC's OpenXR runtime points when it starts:
        // give the host its moment to point it at SteamVR. Not for ever: a game that does not
        // use OpenXR does not care.
        if (OpenXrSwitch && !OpenXrReady && now - _steamVrUp < TimeSpan.FromSeconds(15)) return;
        if (now - _launched < BetweenLaunches) return;
        if (_launches >= LaunchTries)
        {
            _ = EndAsync("The game did not start in VR on the PC.");
            return;
        }
        _launches++;
        _launched = now;
        Change(s => s with { Stage = VrStage.Starting, Game = false });
        Log.Info($"VR: asking Steam to start game {appId} in VR (try {_launches})");
        try
        {
            using var asked = Process.Start(new ProcessStartInfo($"steam://launch/{appId}/VR") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _ = EndAsync("Steam could not be asked to start the game: " + ex.Message);
        }
    }

    void ForgetStarts()
    {
        _launches = 0;
        _launched = DateTime.MinValue;
        _steamVrStarts = 0;
        _steamVrAsked = DateTime.MinValue;
        _steamVrUp = null;
        _gameUp = null;
        _quickExits = 0;
    }

    /// <summary>Starts SteamVR by its own starter where that is found, else through Steam.</summary>
    void StartSteamVr()
    {
        try
        {
            var starter = _files.Runtime is string runtime ? Path.Combine(runtime, "bin", "win64", "vrstartup.exe") : null;
            if (starter != null && File.Exists(starter))
            {
                Log.Info($"VR: starting SteamVR (try {_steamVrStarts})");
                using var started = Process.Start(new ProcessStartInfo(starter) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(starter)! });
            }
            else
            {
                Log.Info($"VR: asking Steam to start SteamVR (try {_steamVrStarts})");
                using var asked = Process.Start(new ProcessStartInfo($"steam://run/{SteamVr.SteamVrAppId}") { UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Log.Error("VR: starting SteamVR", ex);
        }
    }

    async Task EndLockedAsync(string? failure)
    {
        var status = Status;
        if (status.Stage is VrStage.Idle or VrStage.Failed)
        {
            // Asked to end what already failed: that clears the message.
            if (failure == null && status.Stage == VrStage.Failed) Set(VrStatus.Idle);
            return;
        }
        Set(status with { Stage = VrStage.Ending, Message = failure });
        await Task.Run(() =>
        {
            CloseGame(_gameFolder);
            CleanUp();
        });
        Set(failure == null ? VrStatus.Idle : new VrStatus(VrStage.Failed, status.AppId, Message: failure));
    }

    /// <summary>Everything a session started or changed, undone. Safe to call when nothing was.</summary>
    void CleanUp()
    {
        _watch?.Cancel();
        _stats = new Dictionary<string, double>();
        _gpu = _encoder = _ping = _fps = _frameMs = null;
        if (_gameWatch is Process game)
        {
            // Before SteamVR is closed: it waits for the programs that have joined it.
            _gameWatch = null;
            try
            {
                if (!game.HasExited)
                {
                    game.StandardInput.WriteLine("stop");
                    game.StandardInput.Flush();
                    if (!game.WaitForExit(2_000)) game.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            game.Dispose();
        }
        if (_gpuWatch is Process tool)
        {
            _gpuWatch = null;
            try { if (!tool.HasExited) tool.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            tool.Dispose();
        }
        if (_pairPicture != null)
        {
            _pairPicture = null;
            PairingPicture?.Invoke(null);
        }
        try { CloseSteamVr(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { Log.Error("VR: closing SteamVR", ex); }

        var endpoint = _endpoint;
        _endpoint = null;
        string? folder = null;
        if (endpoint != null)
        {
            try
            {
                folder = Path.GetDirectoryName(endpoint.StartInfo.FileName);
                if (!endpoint.HasExited)
                {
                    endpoint.StandardInput.WriteLine("stop");
                    endpoint.StandardInput.Flush();
                    if (!endpoint.WaitForExit(25_000))
                    {
                        Log.Warn("VR: the endpoint did not stop when asked; ending it");
                        endpoint.Kill();
                        endpoint.WaitForExit(5_000);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { Log.Error("VR: stopping the endpoint", ex); }
            endpoint.Dispose();
        }
        StopStrayCloudXr(folder);

        try
        {
            var wrong = _files.PutBack();
            if (wrong.Count > 0) Log.Warn("VR: not all of SteamVR's files could be put back: " + string.Join(", ", wrong));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { Log.Error("VR: putting SteamVR's files back", ex); }
        _watch?.Dispose();
        _watch = null;
    }

    static string? GameFolder(int appId)
    {
        if (appId == 0 || SteamLibrary.SteamPath() is not string steam) return null;
        return SteamLibrary.Scan(steam).FirstOrDefault(g => g.Shortcut == null && g.AppId == appId)?.Folder;
    }

    /// <summary>Closes the game: whatever runs from its folder in Steam's library.</summary>
    static void CloseGame(string? folder)
    {
        if (folder == null) return;
        var family = new GameFamily(folder);
        if (!family.Refresh(Native.Processes())) return;
        var forced = Native.CloseProcesses(family.MembersWithStart, TimeSpan.FromSeconds(6));
        Log.Info("VR: closed the game" + (forced > 0 ? $" ({forced} process(es) had to be ended)" : ""));
    }

    /// <summary>Closes SteamVR and waits for it to be gone: it writes its settings as it goes.</summary>
    static void CloseSteamVr()
    {
        var open = new Dictionary<uint, DateTime>();
        foreach (var process in Native.Processes())
        {
            if (process.Path == null) continue;
            if (VrSteamFiles.ProgramNames.Contains(Path.GetFileNameWithoutExtension(process.Path), StringComparer.OrdinalIgnoreCase)) open[process.Pid] = process.Started;
        }
        if (open.Count == 0) return;
        // vrmonitor is the one with a window: closing it closes the rest in order.
        var forced = Native.CloseProcesses(open, TimeSpan.FromSeconds(10));
        Log.Info("VR: closed SteamVR" + (forced > 0 ? $" ({forced} process(es) had to be ended)" : ""));
        Thread.Sleep(500);
    }

    static void CloseByName(string name)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
    }

    /// <summary>
    /// Ends NVIDIA's CloudXR programs that outlived their endpoint. Only ones that run from a
    /// kit's folder (or, with no folder given, from a folder laid out as one): a CloudXR that
    /// something else on this PC started is not ours to end.
    /// </summary>
    static void StopStrayCloudXr(string? endpointFolder)
    {
        foreach (var process in Native.Processes())
        {
            if (process.Path == null) continue;
            var name = Path.GetFileNameWithoutExtension(process.Path);
            if (!name.Equals("NvStreamManager", StringComparison.OrdinalIgnoreCase) && !name.Equals("CloudXrService", StringComparison.OrdinalIgnoreCase)) continue;
            var parent = Path.GetDirectoryName(Path.GetDirectoryName(process.Path)) ?? "";
            var ours = endpointFolder != null
                ? process.Path.StartsWith(endpointFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                : File.Exists(Path.Combine(parent, "PythiaVrEndpoint.exe")) && Process.GetProcessesByName("PythiaVrEndpoint").Length == 0;
            if (!ours) continue;
            try
            {
                using var stray = Process.GetProcessById((int)process.Pid);
                stray.Kill();
                Log.Info($"VR: ended a leftover {name}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    /// <summary>The tray is closing: do not leave the PC in the middle of a session.</summary>
    public void Dispose()
    {
        if (!Running) return;
        try
        {
            CloseGame(_gameFolder);
            CleanUp();
        }
        catch (Exception ex) { Log.Error("VR: ending the session as the tray closes", ex); }
        lock (_gate) _status = VrStatus.Idle;
    }
}
