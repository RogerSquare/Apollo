using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ApolloTray;

public sealed record StreamInfo(string Uuid, string Name, int Width, int Height, int Fps, int BitrateKbps, string Codec, bool Hdr, DateTimeOffset StartedAt);

/// <summary>The running app and the host policy it is using (Apollo's /api/session "app").</summary>
/// <param name="ClientManagesPolicy">The device has its own desk monitor / desk audio controls (it used Apollo's /hostpolicy).</param>
/// <param name="GameState">What Apollo holds about the game behind the app: none, starting, running or ended. Null on an Apollo without the feature.</param>
public sealed record AppInfo(string Name, string ClientName, bool VirtualDisplay, bool Paused, string Display, bool MuteDesk, int TouchScale, string? DisplayName, bool ClientManagesPolicy = false, string? GameState = null);

/// <param name="InstallRequests">Installs that streaming devices have asked for and nobody has taken yet. 0 on an Apollo without the feature.</param>
public sealed record ApolloStatus(bool Reachable, StreamInfo? Stream, AppInfo? App, string GlobalDisplay, bool GlobalMuteDesk, int GlobalTouchScale, int InstallRequests = 0)
{
    public static readonly ApolloStatus Offline = new(false, null, null, "stock", false, 0);
    /// <summary>Something is running, so toggles change it live (also while paused between clients).</summary>
    public bool Live => App != null;
    public string Display => App?.Display ?? GlobalDisplay;
    public bool MuteDesk => App?.MuteDesk ?? GlobalMuteDesk;
    /// <summary>Touch mode scaling in percent, 0 = off.</summary>
    public int TouchScale => App?.TouchScale ?? GlobalTouchScale;
}

/// <summary>A paired device, and whether it may list and start games.</summary>
public sealed record HostDevice(string Uuid, string Name, bool CanPlay);

/// <summary>
/// What the host says about the PC it runs on (its /api/host), for the setup window.
/// </summary>
/// <param name="Name">The name devices see for this PC.</param>
/// <param name="Address">This PC's address on the home network, for a device that cannot find it by name.</param>
/// <param name="Encoder">The video encoder in use: nvenc, quicksync, amdvce, software, or empty when none works.</param>
/// <param name="PairingSeconds">How long ago the device that waits for its PIN asked.</param>
public sealed record HostInfo(string Name, string Version, string Address, string Encoder, bool Hardware, bool Hevc, bool Av1, bool Hdr,
    bool VirtualDisplay, int PairingWaiting, string PairingName, int PairingSeconds, IReadOnlyList<HostDevice> Devices);

/// <param name="Reachable">The host answered at all.</param>
/// <param name="Info">Null when it did not, or when it is a host from before it could say these things.</param>
public sealed record HostAnswer(bool Reachable, HostInfo? Info)
{
    public static readonly HostAnswer Offline = new(false, null);
}

/// <summary>
/// Talks to the Apollo fork's config API on loopback, authenticated with the per-start token Apollo
/// writes to %ProgramData%\ApolloFork\api.token (no web UI password needed).
/// </summary>
/// <summary>One thing asked of the PC about VR: start a game in it, or end the session.</summary>
/// <param name="Address">Where the device asked from. Empty when the host does not say.</param>
public sealed record VrOrder(bool Start, int AppId, string Device, string Address = "");

/// <summary>What the host hands the tray about VR: what was asked, and the owner's settings.</summary>
/// <param name="Kit">The folder the VR parts are in. Empty: not set.</param>
/// <param name="Address">The address headsets are to connect to. Empty: the tray chooses.</param>
/// <param name="OpenXrSwitch">The owner lets the host make SteamVR the PC's OpenXR runtime for a session.</param>
/// <param name="OpenXrReady">It is SteamVR's now, or need not be.</param>
public sealed record VrOrders(IReadOnlyList<VrOrder> Asked, string Kit, string Address, bool OpenXrSwitch = false, bool OpenXrReady = true);

public sealed class ApolloApi : IDisposable
{
    public const string WebUi = "https://localhost:47990";
    /// <summary>Where the host leaves its token. A host from before the rename leaves it in its old folder.</summary>
    static string TokenPath
    {
        get
        {
            var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var fresh = Path.Combine(common, Brand.DataFolder, "api.token");
            return File.Exists(fresh) ? fresh : Path.Combine(common, Brand.LegacyTokenFolder, "api.token");
        }
    }

    readonly HttpClient _http;
    string? _token;

    public ApolloApi()
    {
        var handler = new HttpClientHandler
        {
            // Apollo's web UI cert is self-signed; we only ever talk to loopback.
            ServerCertificateCustomValidationCallback = (req, _, _, _) => req.RequestUri is { IsLoopback: true },
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri(WebUi + "/"), Timeout = TimeSpan.FromSeconds(4) };
        // The host's log names whoever asks it to end a running app: say who this is.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PythiaHostTray/" + (typeof(ApolloApi).Assembly.GetName().Version?.ToString(3) ?? "0"));
    }

    public async Task<ApolloStatus> GetStatusAsync()
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, "api/session", null);
            if (doc == null) return ApolloStatus.Offline;
            var root = doc.RootElement;

            StreamInfo? stream = null;
            foreach (var s in root.GetProperty("sessions").EnumerateArray())
            {
                if (!s.GetProperty("running").GetBoolean()) continue;
                stream = new StreamInfo(
                    s.GetProperty("uuid").GetString() ?? "",
                    s.GetProperty("name").GetString() ?? "Device",
                    s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32(), s.GetProperty("fps").GetInt32(),
                    s.GetProperty("bitrate_kbps").GetInt32(), s.GetProperty("codec").GetString() ?? "", s.GetProperty("hdr").GetBoolean(),
                    DateTimeOffset.FromUnixTimeMilliseconds(s.GetProperty("started_at_ms").GetInt64()));
                break;
            }

            AppInfo? app = null;
            if (root.GetProperty("app") is { ValueKind: JsonValueKind.Object } a)
            {
                var p = a.GetProperty("policy");
                app = new AppInfo(a.GetProperty("name").GetString() ?? "", a.GetProperty("client_name").GetString() ?? "",
                    a.GetProperty("virtual_display").GetBoolean(), a.GetProperty("paused").GetBoolean(),
                    p.GetProperty("display").GetString() ?? "stock", p.GetProperty("mute_wavelink").GetBoolean(), TouchScaleOf(p),
                    a.TryGetProperty("display_name", out var dn) && dn.GetString() is { Length: > 0 } d ? d : null,
                    a.TryGetProperty("client_manages_policy", out var cm) && cm.ValueKind == JsonValueKind.True,
                    a.TryGetProperty("game_state", out var gs) ? gs.GetString() : null);
            }

            var g = root.GetProperty("global");
            var installs = root.TryGetProperty("install_requests", out var ir) && ir.ValueKind == JsonValueKind.Number ? ir.GetInt32() : 0;
            return new ApolloStatus(true, stream, app, g.GetProperty("display").GetString() ?? "stock", g.GetProperty("mute_wavelink").GetBoolean(), TouchScaleOf(g), installs);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            return ApolloStatus.Offline;
        }
    }

    // Older Apollo builds have no touch mode.
    static int TouchScaleOf(JsonElement policy) => policy.TryGetProperty("touch_scale", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;

    /// <summary>Live (running session, remembered for its device) or the global default when idle.</summary>
    public Task<bool> SetPolicyAsync(bool live, string? display = null, bool? muteDesk = null, int? touchScale = null)
    {
        var body = new System.Collections.Generic.Dictionary<string, object>();
        if (display != null) body["display"] = display;
        if (muteDesk != null) body["mute_wavelink"] = muteDesk.Value;
        if (touchScale != null) body["touch_scale"] = touchScale.Value;
        return PostOkAsync(live ? "api/session/host-policy" : "api/host-policy", body);
    }

    /// <summary>
    /// Complete a pairing the client started (it shows the PIN). An empty name keeps the one the
    /// device gave for itself. The device gets the rights to list, start and control games:
    /// someone at this PC is typing its PIN. (A host from before that option gives its usual rights.)
    /// </summary>
    public Task<bool> PairAsync(string pin, string name) => PostOkAsync("api/pin", new { pin, name, rights = "play" });

    /// <summary>What the host says about this PC, its encoder, and its paired and waiting devices.</summary>
    public async Task<HostAnswer> GetHostAsync()
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, "api/host", null);
            if (doc == null) return HostAnswer.Offline;
            var root = doc.RootElement;
            if (!root.TryGetProperty("status", out var ok) || ok.ValueKind != JsonValueKind.True) return new HostAnswer(true, null);
            var enc = root.GetProperty("encoder");
            var pairing = root.GetProperty("pairing");
            var devices = root.GetProperty("devices").EnumerateArray()
                .Select(d => new HostDevice(d.GetProperty("uuid").GetString() ?? "", d.GetProperty("name").GetString() ?? "", d.GetProperty("can_play").GetBoolean()))
                .ToList();
            return new HostAnswer(true, new HostInfo(
                root.GetProperty("name").GetString() ?? "", root.GetProperty("version").GetString() ?? "", root.GetProperty("address").GetString() ?? "",
                enc.GetProperty("name").GetString() ?? "", enc.GetProperty("hardware").GetBoolean(), enc.GetProperty("hevc").GetBoolean(),
                enc.GetProperty("av1").GetBoolean(), enc.GetProperty("hdr").GetBoolean(),
                root.TryGetProperty("virtual_display", out var vd) && vd.ValueKind == JsonValueKind.True,
                pairing.GetProperty("waiting").GetInt32(), pairing.GetProperty("name").GetString() ?? "", pairing.GetProperty("seconds").GetInt32(),
                devices));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return HostAnswer.Offline;
        }
    }

    /// <summary>Tell Apollo whether the game behind the running app is up: starting, running or ended.</summary>
    public Task<bool> SetGameStateAsync(string state) => PostOkAsync("api/session/game-state", new { state });

    /// <summary>End the stream: closes the running app, which also restores the desk.</summary>
    public Task<bool> EndStreamAsync() => PostOkAsync("api/apps/close", new { });

    /// <summary>Apollo's app list as it is stored in apps.json, or null when Apollo can't be reached.</summary>
    public async Task<JsonArray?> GetAppsAsync()
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Get, "api/apps", null);
            if (doc == null || !doc.RootElement.TryGetProperty("apps", out var apps) || apps.ValueKind != JsonValueKind.Array) return null;
            return JsonNode.Parse(apps.GetRawText()) as JsonArray;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds an app (empty uuid) or replaces the one with the same uuid. Apollo reloads its app list
    /// on every save, which ends a running session: only call this while nothing is running.
    /// </summary>
    public Task<bool> SaveAppAsync(JsonObject app) => PostOkAsync("api/apps", app);

    /// <summary>Removes an app. Ends a running session, like <see cref="SaveAppAsync"/>.</summary>
    public Task<bool> DeleteAppAsync(string uuid) => PostOkAsync("api/apps/delete", new { uuid });

    /// <summary>
    /// Gives Apollo what streaming devices are shown about the owner's Steam library: the games
    /// they have but have not installed, and when Steam last saw each installed one played, by
    /// the marker its entry carries in Apollo's app list. Names and numbers only: the key the
    /// list was fetched with is not part of it.
    /// </summary>
    public Task<bool> SetLibraryAsync(IEnumerable<OwnedGame> notInstalled, IEnumerable<SteamGame> installed, IEnumerable<long> favorites, SteamFacts steam, IReadOnlyDictionary<int, VrKind> vr, VrFacts vrFacts, bool deskSound) => PostOkAsync("api/library", new
    {
        games = notInstalled.Select(g => new { appid = g.AppId, name = g.Name, minutes = g.MinutesPlayed, last = g.LastPlayed }).ToArray(),
        played = installed.Where(g => g.LastPlayed > 0).Select(g => new { source = g.Source, last = g.LastPlayed }).ToArray(),
        // The owner's Favorites collection in Steam, by Steam's number for each game.
        favorites = favorites.OrderBy(f => f).ToArray(),
        // VR games, installed or not, by Steam's number: the ones that only run in a headset, and
        // the ones that also play on a screen. A device that does not know the field ignores it.
        vr = VrFor(vr),
        setup = SetupFor(steam, vrFacts, deskSound),
    });

    /// <summary>
    /// What a streaming device is told about this PC's setup, so it can say what is still to do
    /// here (no Steam, nobody signed in, no library key) where it would otherwise show nothing.
    /// Yes-or-no facts and counts: no account, no key. The host hands it on as it is.
    /// </summary>
    /// <param name="deskSound">
    /// Whether anything on this PC acts on the desk sound setting (see <see cref="PcCheck.HandoffPresent"/>).
    /// Where nothing does, a device leaves its desk speakers control out: it would change nothing.
    /// </param>
    public static object SetupFor(SteamFacts steam, VrFacts vr, bool deskSound) => new
    {
        steam = new { installed = steam.Installed, signed_in = steam.SignedIn, key = steam.HasKey, games = steam.Games, owned = steam.Owned },
        vr = new { steamvr = vr.SteamVr, card = vr.Card, driver = vr.Driver, ready = vr.Ready, games = vr.Games },
        desk = new { sound = deskSound },
    };

    /// <summary>The VR games as two lists of Steam numbers, each in order.</summary>
    public static object VrFor(IReadOnlyDictionary<int, VrKind> vr) => new
    {
        only = vr.Where(g => g.Value == VrKind.Only).Select(g => g.Key).OrderBy(id => id).ToArray(),
        supported = vr.Where(g => g.Value == VrKind.Supported).Select(g => g.Key).OrderBy(id => id).ToArray(),
    };

    /// <summary>
    /// Tells the host where the VR session is and what this PC has for VR, and takes back what
    /// has been asked of it since last time (start a game, end the session) and the owner's VR
    /// settings. Null when the host cannot be reached or is one from before it knew about VR.
    /// </summary>
    /// <param name="stats">Numbers about the stream, by name, for the headset's panel.</param>
    /// <param name="steamVrOpenXr">SteamVR's own OpenXR runtime file, where found. The host checks it before it uses it.</param>
    public async Task<VrOrders?> SyncVrAsync(VrStatus status, IReadOnlyList<string> missing, bool steamVr, IReadOnlyList<VrAddress> addresses,
        IReadOnlyDictionary<string, double>? stats = null, string? steamVrOpenXr = null)
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Post, "api/vr/sync", JsonSerializer.Serialize(new
            {
                state = new
                {
                    stage = status.Stage.ToString().ToLowerInvariant(),
                    appid = status.AppId,
                    ip = status.Ip ?? "",
                    port = status.Port,
                    headset = status.Headset,
                    game = status.Game,
                    pairing = status.Pairing,
                    message = status.Message ?? "",
                    stats = stats ?? new Dictionary<string, double>(),
                },
                pc = new
                {
                    missing,
                    steamvr = steamVr,
                    steamvr_openxr = steamVrOpenXr ?? "",
                    addresses = addresses.Select(a => new { ip = a.Ip, adapter = a.Adapter, gateway = a.Gateway }).ToArray(),
                },
            }));
            if (doc == null || !doc.RootElement.TryGetProperty("status", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            var root = doc.RootElement;
            var asked = new List<VrOrder>();
            if (root.TryGetProperty("requests", out var requests) && requests.ValueKind == JsonValueKind.Array)
            {
                foreach (var request in requests.EnumerateArray())
                {
                    if (request.ValueKind != JsonValueKind.Object) continue;
                    var action = request.TryGetProperty("action", out var a) ? a.GetString() : null;
                    var appId = request.TryGetProperty("appid", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : 0;
                    var device = request.TryGetProperty("device", out var d) ? d.GetString() : null;
                    var from = request.TryGetProperty("address", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    if (action is "start" or "stop") asked.Add(new VrOrder(action == "start", appId, device ?? "", from ?? ""));
                }
            }
            string Setting(string name) =>
                root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
                && settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            bool Flag(string name, bool otherwise) =>
                root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
                && settings.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : otherwise;
            return new VrOrders(asked, Setting("kit"), Setting("address"), Flag("openxr_switch", false), Flag("openxr_ready", true));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The installs streaming devices have asked for since last asked. Each is handed out once.</summary>
    public async Task<IReadOnlyList<int>> TakeInstallRequestsAsync()
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Post, "api/library/requests/take", "{}");
            if (doc == null || !doc.RootElement.TryGetProperty("appids", out var ids) || ids.ValueKind != JsonValueKind.Array) return Array.Empty<int>();
            return ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Number).Select(i => i.GetInt32()).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return Array.Empty<int>();
        }
    }

    async Task<bool> PostOkAsync(string path, object body)
    {
        try
        {
            using var doc = await SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body));
            return doc?.RootElement.TryGetProperty("status", out var s) == true && s.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            Log.Warn($"POST {path}: {ex.Message}");
            return false;
        }
    }

    async Task<JsonDocument?> SendAsync(HttpMethod method, string path, string? json)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            _token ??= ReadToken();
            if (_token == null) return null;
            using var req = new HttpRequestMessage(method, path);
            // Under both names: a host from before the rename knows only the old ones.
            req.Headers.Add("X-Pythia-Token", _token);
            req.Headers.Add("X-Apollo-Token", _token);
            // While we poll, the host mutes its own informational toasts (our flyout replaces them).
            req.Headers.Add("X-Pythia-Companion", "tray");
            req.Headers.Add("X-Apollo-Companion", "tray");
            if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                _token = null; // Apollo restarted and rotated it: re-read once
                continue;
            }
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        }
        return null;
    }

    static string? ReadToken()
    {
        try { return File.Exists(TokenPath) ? File.ReadAllText(TokenPath).Trim() : null; }
        catch { return null; }
    }

    public void Dispose() => _http.Dispose();
}
