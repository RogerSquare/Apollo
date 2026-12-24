using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ApolloTray;

public partial class App : Application
{
    Mutex? _single;
    ApolloApi _api = null!;
    FlyoutWindow _flyout = null!;
    TrayIcon _tray = null!;
    NativeMenu? _menu;
    DispatcherTimer _poll = null!;
    ApolloStatus _status = ApolloStatus.Offline;
    TouchMode _touch = null!;
    readonly GameMediaPause _gameMedia = new();
    readonly SteamCatalog _catalog = new();
    readonly SteamExitWatch _exitWatch = new();
    readonly GameStateReporter _gameState = new();
    DispatcherTimer _gameStateFast = null!;
    Dictionary<int, string> _installDirs = new();
    /// <summary>The processes of the running app when it is a program the owner added to Steam.</summary>
    GameFamily? _family;
    string? _familyApp;
    string? _gameStateSent;
    DateTime _nextCatalogSync = DateTime.MinValue;
    bool _syncingCatalog;
    /// <summary>What Apollo was last given as the not-installed list, so it is only sent when it changes. Null: send it.</summary>
    string? _librarySent;
    bool _installing;
    bool _polling;
    /// <summary>The VR session this PC runs for a headset, when it runs one.</summary>
    readonly VrSession _vr = new();
    DispatcherTimer _vrTimer = null!;
    bool _vrSyncing;
    /// <summary>The folder the host says the VR parts are in, and whether they all are.</summary>
    string _vrKitFolder = "";
    bool _vrKitWhole;
    DateTime _vrKitLooked = DateTime.MinValue;
    VrPairWindow? _vrPair;

    const string ShowEvent = @"Local\" + Brand.Token + ".Show";
    const string MenuEvent = @"Local\" + Brand.Token + ".Menu";
    const string SetupEvent = @"Local\" + Brand.Token + ".Setup";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = Brand.RunValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var wantMenu = Array.IndexOf(e.Args, "--menu") >= 0;
        // --setup opens the setup window, in the running tray when there is one. --setup=play
        // (or games, pair, ready) opens it at that step, which is how the steps after the first
        // are reached on a test PC whose graphics card stops the first.
        SetupWindow.Page? wantSetup = null;
        foreach (var a in e.Args)
        {
            if (a == "--setup") wantSetup = SetupWindow.Page.Check;
            else if (a.StartsWith("--setup=", StringComparison.Ordinal) && Enum.TryParse<SetupWindow.Page>(a["--setup=".Length..], true, out var asked)) wantSetup = asked;
        }
        // Hidden, all for testing; none shows a window or changes anything on the PC.
        // --setup-shots <folder> draws every screen of the setup window into pictures;
        // --setup-selftest <file> puts the window through its steps against made-up PCs;
        // --check-pc <file> writes what the first setup screen would say about this PC.
        if (ArgAfter(e.Args, "--setup-shots") is string shots)
        {
            // WPF draws nothing while the session has no display (signed in but disconnected,
            // as a PC reached remotely often is). The pictures are wanted all the same.
            AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
            RunThenExit(() => SetupShots.RunAsync(shots), shots + @"\error.txt");
            return;
        }
        if (ArgAfter(e.Args, "--setup-selftest") is string selfTest)
        {
            RunThenExit(async () => Environment.ExitCode = await SetupSelfTest.RunAsync(selfTest), selfTest + ".error.txt");
            return;
        }
        // --vr-selftest <file> checks the reading of VR game lists against made-up input.
        if (ArgAfter(e.Args, "--vr-selftest") is string vrTest)
        {
            RunThenExit(() => { Environment.ExitCode = SteamVrSelfTest.Run(vrTest); return Task.CompletedTask; }, vrTest + ".error.txt");
            return;
        }
        if (ArgAfter(e.Args, "--check-pc") is string checkFile)
        {
            RunThenExit(() => WriteCheckAsync(checkFile), checkFile + ".error.txt");
            return;
        }
        // Hidden: --pause-media pauses what's playing, as a game start would, then exits (testing).
        if (Array.IndexOf(e.Args, "--pause-media") >= 0)
        {
            GameMediaPause.PauseAllAsync().ContinueWith(_ => Dispatcher.Invoke(Shutdown));
            return;
        }
        // Hidden: --scan-steam lists the installed Steam games; --plan-steam also compares them
        // with Apollo's app list. Both only read, write a report next to the log, and exit (testing).
        var planSteam = Array.IndexOf(e.Args, "--plan-steam") >= 0;
        if (planSteam || Array.IndexOf(e.Args, "--scan-steam") >= 0)
        {
            SteamReport.RunAsync(planSteam).ContinueWith(_ => Dispatcher.Invoke(Shutdown));
            return;
        }
        _single = new Mutex(true, @"Local\" + Brand.Token + ".SingleInstance", out var first);
        if (!first)
        {
            // Launching again (Start menu, shortcut) pops the running instance's flyout instead.
            try { EventWaitHandle.OpenExisting(wantSetup != null ? $"{SetupEvent}.{wantSetup}" : wantMenu ? MenuEvent : ShowEvent).Set(); } catch { }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) => { Log.Error("Unhandled", ex.Exception); ex.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("Unobserved task", ex.Exception); ex.SetObserved(); };
        // Asked before anything is carried over or logged, since both leave what this looks for.
        var firstStart = !IsDevBuild && SetupState.FirstStartForThisAccount();
        // Before anything reads a setting or a stored file: bring them over from before the rename.
        var adopted = IsDevBuild ? "" : Brand.AdoptLegacy();
        Log.Info($"{Brand.Name} tray {typeof(App).Assembly.GetName().Version} starting");
        if (adopted.Length > 0) Log.Info($"Carried over from before the rename: {adopted}");

        // Installed copies start with Windows; dev builds under bin\ never touch the Run key.
        if (!IsDevBuild && !StartsWithWindows) SetStartWithWindows(true);

        _api = new ApolloApi();
        _touch = new TouchMode();
        _flyout = new FlyoutWindow(_api, PcCheck.HandoffPresent());
        _flyout.RefreshRequested += () => _ = PollAsync();

        _tray = new TrayIcon();
        _tray.LeftClick += () => Dispatcher.Invoke(_flyout.Toggle);
        _tray.RightClick += () => Dispatcher.Invoke(ShowMenu);
        ListenForSignal(ShowEvent, () => _flyout.Toggle());
        ListenForSignal(MenuEvent, ShowMenu);
        foreach (var page in Enum.GetValues<SetupWindow.Page>())
            ListenForSignal($"{SetupEvent}.{page}", () => OpenSetup(page, "asked for"));

        _poll = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _gameMedia.Check();
            _ = PollAsync();
        }, Dispatcher);
        // While a game we report on is the running app, check twice a second, so the device shows
        // it as soon as it is up and hides the desktop as soon as it is gone.
        _gameStateFast = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            if (_gameState.Watching) ReportGameState(_status, fresh: false);
        }, Dispatcher);
        UpdateTray();
        _ = PollAsync();

        // VR: put SteamVR back if a session was cut short, then listen for what headsets ask.
        _ = Task.Run(_vr.Recover);
        _vr.PairingPicture += picture => Dispatcher.BeginInvoke(() => ShowVrPairing(picture));
        _vrTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => _ = SyncVrAsync(), Dispatcher);

        // A Windows account that has not had the tray before is walked through setting up. One
        // that has is not interrupted: the window is in the menu.
        if (firstStart || wantSetup != null)
            Dispatcher.BeginInvoke(() => OpenSetup(wantSetup, firstStart ? "first start" : "asked for"), DispatcherPriority.ApplicationIdle);

        // Hidden: --show-on=\\.\DISPLAYn opens the flyout as a connection would (placement testing).
        foreach (var a in e.Args)
            if (a.StartsWith("--show-on=", StringComparison.Ordinal))
                Dispatcher.BeginInvoke(() => _flyout.ShowOnConnect(a["--show-on=".Length..]), DispatcherPriority.ApplicationIdle);
    }

    static string? ArgAfter(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>For the testing modes: do the work on this thread, say why if it fails, and leave.</summary>
    void RunThenExit(Func<Task> work, string errorFile)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            try { await work(); }
            catch (Exception ex)
            {
                Environment.ExitCode = 2;
                try { File.WriteAllText(errorFile, ex.ToString()); } catch { }
            }
            Shutdown();
        });
    }

    /// <summary>The Steam games that could be VR games: the installed ones and the rest of the owner's list. Not shortcuts.</summary>
    static IReadOnlyList<int> VrCandidates(IEnumerable<SteamGame> installed, IEnumerable<OwnedGame> owned) =>
        installed.Where(g => g.Shortcut == null).Select(g => g.AppId).Concat(owned.Select(g => g.AppId)).Distinct().ToList();

    static string VrNames(IReadOnlyDictionary<int, VrKind> vr, VrKind kind, IReadOnlyDictionary<int, string> names)
    {
        var found = vr.Where(g => g.Value == kind).Select(g => names.TryGetValue(g.Key, out var name) ? name : $"app {g.Key}").OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        return found.Count == 0 ? "none" : string.Join(" | ", found);
    }

    /// <summary>What the first setup screen would say about this PC, as text. Reads only, but for asking Steam's store which games are VR games.</summary>
    static async Task WriteCheckAsync(string file)
    {
        using var api = new ApolloApi();
        var host = await api.GetHostAsync();
        var cards = await PcCheck.GraphicsCardsAsync();
        var net = PcCheck.Network(host.Info?.Address);
        var steam = PcCheck.Steam();
        var report = PcCheck.Build(host, cards, net, steam, Environment.OSVersion.Version.Build);
        // The VR games, asked for the way the running tray asks: the store only about games it has not answered for.
        var steamPath = SteamLibrary.SteamPath();
        IReadOnlyList<SteamGame> here = steamPath == null ? Array.Empty<SteamGame>() : SteamLibrary.Scan(steamPath);
        IReadOnlyList<OwnedGame> owned = steamPath != null && SteamOwned.HasKey ? SteamOwned.Stored(SteamOwned.AccountId(steamPath)).Games : Array.Empty<OwnedGame>();
        var ids = VrCandidates(here, owned);
        var (asked, vrError) = steamPath == null ? (0, null) : await SteamVr.RefreshAsync(ids);
        IReadOnlySet<int> listed = steamPath == null ? new HashSet<int>() : SteamVr.ListedBySteamVr(steamPath);
        IReadOnlyDictionary<int, VrKind> vr = steamPath == null ? new Dictionary<int, VrKind>() : SteamVr.Among(ids, steamPath);
        var vrFacts = SteamVr.Facts(steamPath, here, vr);
        var names = here.Where(g => g.Shortcut == null).Select(g => (g.AppId, g.Name)).Concat(owned.Select(g => (g.AppId, g.Name)))
            .GroupBy(g => g.AppId).ToDictionary(g => g.Key, g => g.First().Name);
        var lines = new List<string>
        {
            $"host reachable: {host.Reachable}; says what it encodes: {host.Info != null}",
            host.Info is { } i ? $"host: encoder={i.Encoder} hardware={i.Hardware} hevc={i.Hevc} av1={i.Av1} hdr={i.Hdr} virtual display={i.VirtualDisplay} devices={i.Devices.Count} waiting={i.PairingWaiting}" : "host: -",
            $"display adapters: {string.Join(" | ", cards)}",
            $"network: connected={net.Connected} wireless={net.Wireless} speed={net.BitsPerSecond}",
            $"steam: installed={steam.Installed} signed in={steam.SignedIn} games={steam.Games} key stored={steam.HasKey} owned={steam.Owned} not installed={steam.NotInstalled}",
            $"desk sound control present: {PcCheck.HandoffPresent()}",
            $"vr: SteamVR installed={vrFacts.SteamVr} card={VrPc.Card?.Name ?? "none that CloudXR runs on"} driver={(VrPc.Card is { } c ? VrPc.NvidiaVersion(c.WindowsDriver)?.ToString() ?? c.WindowsDriver : "-")} new enough={vrFacts.Driver}",
            $"vr games: SteamVR lists {listed.Count} installed; Steam's store was asked about {asked} game(s) just now{(vrError == null ? "" : " (" + vrError + ")")}; answers are kept for {SteamVr.Stored().Kinds.Count}",
            $"vr games, only in a headset: {VrNames(vr, VrKind.Only, names)}",
            $"vr games, also on a screen: {VrNames(vr, VrKind.Supported, names)}",
            $"streaming devices are told: {System.Text.Json.JsonSerializer.Serialize(ApolloApi.SetupFor(steam, vrFacts, PcCheck.HandoffPresent()))}",
            $"streaming devices are told, vr: {System.Text.Json.JsonSerializer.Serialize(ApolloApi.VrFor(vr))}",
            $"first start for this account: {SetupState.FirstStartForThisAccount()}",
            "",
        };
        lines.AddRange(report.Rows.Select(r => $"[{r.State}] {r.Title}: {r.Detail}  ({r.Badge})"));
        lines.Add(report.Stop == null ? "may go on" : $"STOP: {report.Stop}");
        File.WriteAllLines(file, lines);
    }

    /// <param name="page">The step to open at. Null: the first, or wherever a window that is already open is.</param>
    void OpenSetup(SetupWindow.Page? page = null, string why = "menu")
    {
        Log.Info($"Setup window: {page?.ToString() ?? "open"} ({why})");
        SetupWindow.Open(
            new LiveSetupBackend(_api, () => StartsWithWindows, () =>
            {
                _librarySent = null;
                _ = PublishLibraryAsync();
            }),
            () => _ = PollAsync(),
            page);
    }

    async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var next = await _api.GetStatusAsync();
            if (next.Reachable != _status.Reachable)
            {
                Log.Info(next.Reachable ? "Host reachable" : "Host not reachable");
                // Apollo keeps the not-installed list in memory only: after a restart it needs it again.
                _librarySent = null;
                if (next.Reachable) _nextCatalogSync = DateTime.MinValue;
            }
            if (next.Reachable && next.InstallRequests > 0) _ = InstallRequestedAsync();
            if ((next.Stream?.Name) != (_status.Stream?.Name))
            {
                Log.Info(next.Stream != null ? $"Streaming to {next.Stream.Name}" : "Not streaming");
                // A game was just played: tell Apollo the new order at the next idle moment.
                if (next.Stream == null) _nextCatalogSync = DateTime.MinValue;
            }
            var connected = next.Stream != null && next.Stream.Uuid != _status.Stream?.Uuid;
            var previous = _status;
            _status = next;
            // Before showing the flyout, so it opens already at the device's scale.
            if (next.Reachable) _touch.Sync(next);
            if (next.Reachable)
            {
                CloseFamilyIfAppEnded(previous, next);
                ReportGameState(next, fresh: true);
                if (_exitWatch.ShouldEnd(next, RunningGameId(next), _catalog.ManagedByName))
                {
                    Log.Info($"The Steam game behind \"{next.App?.Name}\" exited: ending the stream");
                    _ = _api.EndStreamAsync();
                }
                // Apollo ends a running session when its app list is saved, so only sync when idle.
                if (next.App == null && DateTime.UtcNow >= _nextCatalogSync) _ = SyncCatalogAsync();
            }
            _flyout.SetStatus(next);
            // A device with its own controls (Pythia) does not need ours popping up on its screen.
            if (connected && ShowOnConnect && next.App?.ClientManagesPolicy == true)
                Log.Info($"{next.Stream?.Name} manages its own monitor and audio settings: not showing the flyout");
            if (connected && ShowOnConnect && next.App?.ClientManagesPolicy != true)
            {
                // Open where the device is looking, so the monitor/audio can be set from the device.
                Log.Info($"Showing flyout on {next.App?.DisplayName ?? "the primary display"}");
                _flyout.ShowOnConnect(next.App?.DisplayName);
            }
            UpdateTray();
        }
        finally { _polling = false; }
    }

    /// <summary>
    /// Tells Apollo whether the Steam game behind the running app is up yet, whenever that differs
    /// from what Apollo holds. A device such as Pythia keeps the desktop out of sight until then.
    /// </summary>
    void ReportGameState(ApolloStatus status, bool fresh)
    {
        if (status.App == null) { _gameStateSent = null; return; }
        var state = _gameState.Desired(status, RunningGameId(status), _catalog.ManagedByName, InstallDirOf, HasGameWindow, DateTime.UtcNow);
        if (state == null) return;
        // A fresh status says what Apollo holds, and Apollo forgets it at every launch, so that is
        // what to compare with. Between polls the status is up to two seconds old: then only send
        // when our own answer has changed.
        var held = fresh ? status.App.GameState : _gameStateSent;
        _gameStateSent = state;
        if (state == held) return;
        Log.Info($"\"{status.App.Name}\": game is {state}");
        _ = _api.SetGameStateAsync(state);
    }

    /// <summary>
    /// The catalog game that is running, 0 when none. Steam says so itself for its own games.
    /// For a program the owner added to Steam it does not, so the tray follows that program and
    /// everything it starts.
    /// </summary>
    int RunningGameId(ApolloStatus status)
    {
        var name = status.App?.Name;
        var id = name != null && _catalog.ManagedByName.TryGetValue(name, out var managed) ? managed : 0;
        if (id >= 0) return SteamLibrary.RunningAppId();
        var scope = InstallDirOf(id);
        if (scope == null) return 0;
        if (_family == null || _familyApp != name || _family.Scope != scope)
        {
            _family = new GameFamily(scope);
            _familyApp = name;
        }
        return _family.Refresh(Native.Processes()) ? id : 0;
    }

    /// <summary>Whether the game whose programs live at <paramref name="scope"/> has a window on screen.</summary>
    bool HasGameWindow(string scope) =>
        _family != null && _family.Scope == scope ? Native.HasWindowOf(_family.Members) : Native.HasWindowFrom(scope);

    /// <summary>
    /// When the app is quit, closes what is left of a shortcut game. Apollo's own quit command can
    /// only close by folder, and a launcher may have started the game from somewhere else. Only
    /// when Apollo was seen running the app a moment ago: after Apollo itself restarts, a game
    /// the owner is still playing is left alone.
    /// </summary>
    void CloseFamilyIfAppEnded(ApolloStatus previous, ApolloStatus next)
    {
        if (_family == null || next.App?.Name == _familyApp) return;
        var family = _family;
        var wasRunning = previous.Reachable && previous.App?.Name == _familyApp;
        _family = null;
        var app = _familyApp;
        _familyApp = null;
        if (!wasRunning || family.Members.Count == 0) return;
        var members = new Dictionary<uint, DateTime>(family.MembersWithStart);
        Log.Info($"\"{app}\" was quit: closing {members.Count} process(es) it left running");
        _ = Task.Run(() =>
        {
            var forced = Native.CloseProcesses(members, TimeSpan.FromSeconds(8));
            Log.Info($"\"{app}\": closed ({forced} forced)");
        });
    }

    string? InstallDirOf(int appId)
    {
        if (!_installDirs.ContainsKey(appId)) _installDirs = GameStateReporter.InstallDirs();
        return _installDirs.TryGetValue(appId, out var dir) ? dir : null;
    }

    /// <summary>
    /// Brings Apollo's app list in step with the Steam library (or removes our entries when the
    /// setting is off). Runs at start, every few minutes and after the setting changes, and only
    /// while nothing is streaming.
    /// </summary>
    async Task SyncCatalogAsync()
    {
        if (_syncingCatalog) return;
        _syncingCatalog = true;
        _nextCatalogSync = DateTime.UtcNow.AddMinutes(5);
        try
        {
            await RefreshOwnedIfDueAsync();
            await RefreshVrAsync();
            await PublishLibraryAsync();
            var enabled = SteamCatalog.Enabled;
            var plan = await Task.Run(() => _catalog.PlanAsync(_api, enabled));
            if (plan == null || plan.IsEmpty) return;
            Log.Info($"Steam catalog: {plan.Summary}");
            foreach (var note in plan.Skipped) Log.Info($"Steam catalog: {note}");
            var done = await _catalog.ApplyAsync(_api, plan);
            Log.Info($"Steam catalog: {done} change(s) applied");
            // Read our entries back so the exit watch knows their names.
            await Task.Run(() => _catalog.PlanAsync(_api, enabled));
        }
        catch (Exception ex) { Log.Error("Steam catalog", ex); }
        finally { _syncingCatalog = false; }
    }

    /// <summary>
    /// Fetches the owner's Steam library again once the list kept is half a day old. Only with a
    /// key stored, and only from here, where nothing is being streamed.
    /// </summary>
    static async Task RefreshOwnedIfDueAsync()
    {
        if (!SteamOwned.HasKey || SteamLibrary.SteamPath() is not string steam) return;
        var (_, fetched) = SteamOwned.Stored(SteamOwned.AccountId(steam));
        if (DateTime.UtcNow - fetched.ToUniversalTime() < SteamOwned.Fresh) return;
        var answer = await SteamOwned.RefreshAsync(steam);
        Log.Info(answer.Error == null
            ? $"Steam library: {answer.Games.Count} games listed for the account"
            : $"Steam library: not refreshed. {answer.Error}");
    }

    /// <summary>Why the store could not be asked last time, so it is said once and not every few minutes.</summary>
    static string? _vrStoreError;

    /// <summary>
    /// Asks Steam's store which of the owner's games are VR games, for the ones it has not been
    /// asked about yet. By game number only. Only from here, where nothing is being streamed.
    /// </summary>
    static async Task RefreshVrAsync()
    {
        if (SteamLibrary.SteamPath() is not string steam) return;
        var here = await Task.Run(() => SteamLibrary.Scan(steam));
        IReadOnlyList<OwnedGame> owned = SteamOwned.HasKey ? SteamOwned.Stored(SteamOwned.AccountId(steam)).Games : Array.Empty<OwnedGame>();
        var (asked, error) = await SteamVr.RefreshAsync(VrCandidates(here, owned));
        if (error != null && error != _vrStoreError) Log.Info($"VR games: Steam's store was not asked. {error}");
        _vrStoreError = error;
        if (error == null && asked > 0) Log.Info($"VR games: asked Steam's store about {asked} game(s); {SteamVr.Stored().Kinds.Count(g => g.Value != VrKind.No)} of the owner's games are VR games");
    }

    /// <summary>
    /// Gives Apollo what devices are shown about the Steam library, whenever it has changed: the
    /// games not installed here (a new fetch, a game installed or removed, the key taken away),
    /// and when each installed game was last played, which changes every time one is.
    /// </summary>
    async Task PublishLibraryAsync()
    {
        // A PC without Steam reports too: a device can then say so, where it would show nothing.
        var steam = SteamLibrary.SteamPath();
        var account = steam == null ? (ulong?)null : SteamOwned.AccountId(steam);
        var hasKey = SteamOwned.HasKey;
        var (owned, fetched) = steam != null && hasKey ? SteamOwned.Stored(account) : (Array.Empty<OwnedGame>(), default(DateTime));
        IReadOnlyList<SteamGame> here = steam == null ? Array.Empty<SteamGame>() : await Task.Run(() => SteamLibrary.Scan(steam));
        var missing = SteamOwned.NotInstalled(owned, here.Where(g => g.Shortcut == null).Select(g => g.AppId));
        IReadOnlySet<long> favorites = steam == null ? new HashSet<long>() : SteamLibrary.Favorites(steam);
        var facts = new SteamFacts(steam != null, account != null, here.Count, hasKey, owned.Count, missing.Count);
        IReadOnlyDictionary<int, VrKind> vr = steam == null ? new Dictionary<int, VrKind>() : SteamVr.Among(VrCandidates(here, owned), steam);
        var vrFacts = SteamVr.Facts(steam, here, vr, _vrKitWhole);
        // Whether the desk sound setting does anything on this PC goes with it: a device leaves the control out where it does not.
        var deskSound = PcCheck.HandoffPresent();
        var mark = $"{deskSound}|{facts}|{fetched:o}|{missing.Count}|{string.Join(",", here.OrderBy(g => g.Source, StringComparer.Ordinal).Select(g => $"{g.Source}@{g.LastPlayed}"))}|{string.Join(",", favorites.OrderBy(f => f))}|{vrFacts}|{string.Join(",", vr.Select(g => $"{g.Key}:{g.Value}"))}";
        if (mark == _librarySent) return;
        if (await _api.SetLibraryAsync(missing, here, favorites, facts, vr, vrFacts, deskSound))
        {
            var first = _librarySent == null;
            _librarySent = mark;
            // Not a line for every game played: the first time, and when the not-installed count is worth saying.
            if (first) Log.Info($"Steam library: gave the host {missing.Count} game(s) that are not installed here, when {here.Count(g => g.LastPlayed > 0)} installed one(s) were last played, {favorites.Count} favorite(s), and {vr.Count} VR game(s)");
        }
    }

    /// <summary>
    /// Once a second: tell the host where the VR session is, and do what has been asked of this
    /// PC since: start a game in VR for a headset, or end the session.
    /// </summary>
    async Task SyncVrAsync()
    {
        if (_vrSyncing || !_status.Reachable) return;
        _vrSyncing = true;
        try
        {
            // The parts are looked for now and then, not every second: they are files on a disk.
            var kit = new VrKit(_vrKitFolder);
            var looked = DateTime.UtcNow - _vrKitLooked > TimeSpan.FromSeconds(15);
            var missing = looked || _vrMissing == null ? await Task.Run(kit.Missing) : _vrMissing;
            if (looked) _vrKitLooked = DateTime.UtcNow;
            _vrMissing = missing;
            var whole = missing.Count == 0;
            if (whole != _vrKitWhole)
            {
                _vrKitWhole = whole;
                _librarySent = null;    // devices are told whether VR games can be started
                Log.Info(whole ? $"VR: the parts are in {_vrKitFolder}; VR games can be started from a headset"
                    : "VR: parts missing (" + string.Join(", ", missing) + ")" + (_vrKitFolder.Length > 0 ? $" in {_vrKitFolder}" : "; no folder is set"));
            }

            var steamVr = SteamLibrary.SteamPath() is string steam && SteamVr.Installed(steam);
            if (looked || _steamVrOpenXr == null) _steamVrOpenXr = await Task.Run(SteamVrOpenXr);
            var orders = await _api.SyncVrAsync(_vr.Status, missing, steamVr, VrAddress.All(), _vr.Stats, _steamVrOpenXr);
            if (orders == null) return;
            _vr.OpenXrSwitch = orders.OpenXrSwitch;
            _vr.OpenXrReady = orders.OpenXrReady;
            if (!orders.Kit.Equals(_vrKitFolder, StringComparison.OrdinalIgnoreCase))
            {
                _vrKitFolder = orders.Kit;
                _vrMissing = null;
                _vrKitLooked = DateTime.MinValue;
            }
            // Only the last thing asked counts: a start followed by a stop is a stop.
            if (orders.Asked.Count == 0) return;
            var order = orders.Asked[^1];
            if (order.Start)
            {
                Log.Info($"VR: {(order.Device.Length > 0 ? order.Device : "a device")} asked for game {order.AppId} in VR"
                    + (order.Address.Length > 0 ? $" from {order.Address}" : ""));
                _ = _vr.StartAsync(order.AppId, new VrKit(orders.Kit), orders.Address, order.Address);
            }
            else
            {
                Log.Info("VR: asked to end the session");
                _ = _vr.EndAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error("VR sync", ex);
        }
        finally
        {
            _vrSyncing = false;
        }
    }

    IReadOnlyList<string>? _vrMissing;
    string? _steamVrOpenXr;

    /// <summary>SteamVR's own OpenXR runtime file, in the SteamVR this user's Steam runs. Empty when not found.</summary>
    static string SteamVrOpenXr()
    {
        try
        {
            if (new VrSteamFiles().Runtime is string runtime)
            {
                var file = Path.Combine(runtime, "steamxr_win64.json");
                if (File.Exists(file)) return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        return "";
    }

    /// <summary>Shows the picture a headset that has not met this PC looks at, or takes it away.</summary>
    void ShowVrPairing(string? picture)
    {
        _vrPair?.Close();
        _vrPair = null;
        if (picture == null) return;
        try
        {
            _vrPair = new VrPairWindow(picture);
            _vrPair.Show();
        }
        catch (Exception ex) { Log.Error("VR: showing the pairing picture", ex); }
    }

    /// <summary>
    /// A streaming device asked for games to be installed. Hand each to Steam, which shows its
    /// own install window on this PC. Only games on the owner's fetched list that are in fact
    /// not installed are passed on.
    /// </summary>
    async Task InstallRequestedAsync()
    {
        if (_installing) return;
        _installing = true;
        try
        {
            var asked = await _api.TakeInstallRequestsAsync();
            if (asked.Count == 0 || SteamLibrary.SteamPath() is not string steam) return;
            var (owned, _) = SteamOwned.Stored(SteamOwned.AccountId(steam));
            var installed = SteamLibrary.Scan(steam).Where(g => g.Shortcut == null).Select(g => g.AppId);
            var missing = SteamOwned.NotInstalled(owned, installed).ToDictionary(g => g.AppId);
            foreach (var id in asked.Distinct())
            {
                if (!missing.TryGetValue(id, out var game))
                {
                    Log.Warn($"Steam library: a device asked to install app {id}, which is not on the list of games not installed. Ignored");
                    continue;
                }
                Log.Info($"Steam library: a device asked to install \"{game.Name}\" ({id}); handing it to Steam");
                Process.Start(new ProcessStartInfo($"steam://install/{id}") { UseShellExecute = true });
            }
        }
        catch (Exception ex) { Log.Error("Steam library install request", ex); }
        finally { _installing = false; }
    }

    void UpdateTray()
    {
        var s = _status;
        var glyph = !s.Reachable ? "" : s.Stream != null ? "" : "";
        var tip = !s.Reachable ? Brand.Name + " · not running"
            : s.Stream != null ? $"{Brand.Name} · streaming to {s.Stream.Name}{(s.Display == "exclusive" ? " · monitor off" : "")}{(s.MuteDesk ? " · desk muted" : "")}"
            : s.App != null ? $"{Brand.Name} · {s.App.Name} paused"
            : Brand.Name + " · ready";
        _tray.Update(glyph, tip);
    }

    void ShowMenu()
    {
        var s = _status;
        var items = new List<NativeMenu.Item>
        {
            new("Desk monitor on", () => _ = Toggle(display: s.Display == "exclusive" ? "primary" : "exclusive"),
                Enabled: s.Reachable, Checked: s.Display != "exclusive", Radio: false),
            new("Desk audio on", () => _ = Toggle(mute: !s.MuteDesk),
                Enabled: s.Reachable, Checked: !s.MuteDesk, Radio: false),
            new("Touch mode", null, Enabled: s.Reachable, Children: TouchMode.Choices
                .Select(v => new NativeMenu.Item(v == 0 ? "Off" : $"On · {v}% scaling", () => _ = Toggle(touch: v), Checked: s.TouchScale == v))
                .ToList()),
            NativeMenu.Item.Separator,
        };
        if (s.Live) items.Add(new("Disconnect", () => _ = EndAsync()));
        items.Add(new("Setup\u2026", () => OpenSetup()));
        // Straight to the PIN: it is what a headset that shows one sends its user here for.
        items.Add(new("Pair a device\u2026", () => OpenSetup(SetupWindow.Page.Pair)));
        items.Add(new("Open the web console", () => Process.Start(new ProcessStartInfo(ApolloApi.WebUi) { UseShellExecute = true })));
        items.Add(new("Show when a device connects", () => ShowOnConnect = !ShowOnConnect, Checked: ShowOnConnect, Radio: false));
        items.Add(new("Pause media when a game starts", () => GameMediaPause.Enabled = !GameMediaPause.Enabled,
            Checked: GameMediaPause.Enabled, Radio: false));
        items.Add(new("Show Steam games on devices", () =>
        {
            SteamCatalog.Enabled = !SteamCatalog.Enabled;
            _nextCatalogSync = DateTime.MinValue; // apply at the next idle poll
            _ = PollAsync();
        }, Checked: SteamCatalog.Enabled, Radio: false));
        // The owner's whole Steam library, for the games that are not installed: needs their key.
        // That step lives in the setup window.
        items.Add(new("Steam library key\u2026", () => OpenSetup(SetupWindow.Page.Games)));
        if (!IsDevBuild) items.Add(new("Start with Windows", () => SetStartWithWindows(!StartsWithWindows), Checked: StartsWithWindows, Radio: false));
        items.Add(NativeMenu.Item.Separator);
        items.Add(new("Quit", Quit));
        (_menu ??= new NativeMenu()).Show(items);
    }

    async Task Toggle(string? display = null, bool? mute = null, int? touch = null)
    {
        var ok = await _api.SetPolicyAsync(_status.Live, display, mute, touch);
        Log.Info($"Menu {(_status.Live ? "live" : "default")} display={display ?? "-"} mute={mute?.ToString() ?? "-"} touch={touch?.ToString() ?? "-"}: {(ok ? "ok" : "FAILED")}");
        await PollAsync();
    }

    async Task EndAsync()
    {
        Log.Info($"Menu end stream: {(await _api.EndStreamAsync() ? "ok" : "FAILED")}");
        await PollAsync();
    }

    void ListenForSignal(string name, Action act)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        new Thread(() =>
        {
            while (ev.WaitOne()) Dispatcher.Invoke(act);
        }) { IsBackground = true, Name = name }.Start();
    }

    const string SettingsKey = Brand.SettingsKey;

    /// <summary>Open the flyout on the streamed display when a device connects (default on).</summary>
    static bool ShowOnConnect
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(SettingsKey);
            return k?.GetValue("ShowOnConnect") is not int v || v != 0;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(SettingsKey);
            k.SetValue("ShowOnConnect", value ? 1 : 0, RegistryValueKind.DWord);
            Log.Info($"Show when a device connects: {value}");
        }
    }

    static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, Brand.Token + ".exe");
    static bool IsDevBuild => ExePath.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase);

    static bool StartsWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) is string v && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    static void SetStartWithWindows(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(RunValue, $"\"{ExePath}\"");
            else k.DeleteValue(RunValue, false);
            Log.Info($"Start with Windows: {on}");
        }
        catch (Exception ex) { Log.Error("Start with Windows", ex); }
    }

    void Quit()
    {
        Log.Info("Quitting");
        _poll.Stop();
        _vrTimer.Stop();
        // A VR session does not outlive the tray: the game is closed and SteamVR put back.
        _vr.Dispose();
        _touch.Shutdown();
        _tray.Dispose();
        _menu?.Dispose();
        _api.Dispose();
        Shutdown();
    }
}
