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
/// and the endpoint is started. The headset then connects, and only then is the game started:
/// CloudXR may start afresh for a new connection, and a SteamVR that was already running loses it
/// and quits. For the same reason a SteamVR that goes away under a connected headset is started
/// again with the game.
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
    /// <summary>Between two tries at starting the game: SteamVR alone takes half of this.</summary>
    static readonly TimeSpan BetweenLaunches = TimeSpan.FromSeconds(40);
    const int LaunchTries = 4;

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
    public async Task StartAsync(int appId, VrKit kit, string? address)
    {
        await _busy.WaitAsync();
        try
        {
            var now = Status;
            if (Running && now.AppId == appId && now.Stage != VrStage.Ending) return;
            if (Running) await EndLockedAsync(null);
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
            _launches = 0;
            _launched = DateTime.MinValue;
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
                }
            }
            catch (OperationCanceledException) { }
        });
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
                    // A new connection gets a new count of tries, and the game straight away.
                    if (headset) { _launches = 0; _launched = DateTime.MinValue; }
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

        // Steam's "running app" may name SteamVR itself while a VR game runs: look for the game.
        var steamVr = names.Contains("vrserver", StringComparer.OrdinalIgnoreCase);
        var game = steamVr && _gameFolder != null && new GameFamily(_gameFolder).Refresh(Native.Processes());
        if (game)
        {
            Change(s => s with { Stage = VrStage.Playing, Game = true });
            return;
        }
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
