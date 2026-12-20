using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ApolloTray;

// What the setup window knows and decides, apart from how it looks. Everything the window shows
// comes through ISetupBackend, so every screen and state can be drawn and checked without a
// host, a Steam account or a headset.

public enum CheckState { Ready, Note, Problem }

/// <summary>One line of the "Checking this PC" screen.</summary>
public sealed record CheckRow(string Title, string Detail, CheckState State, string Badge);

/// <param name="Stop">Why setting up cannot go on from here; null when it can.</param>
public sealed record PcReport(IReadOnlyList<CheckRow> Rows, string? Stop);

public sealed record NetworkFacts(bool Connected, bool Wireless, long BitsPerSecond);

/// <param name="Games">Installed games Steam knows on this PC, programs added to Steam included.</param>
/// <param name="Owned">Games Steam listed for the account with the stored key; 0 without one.</param>
/// <param name="NotInstalled">How many of those are not installed here.</param>
public sealed record SteamFacts(bool Installed, bool SignedIn, int Games, bool HasKey, int Owned, int NotInstalled)
{
    public static readonly SteamFacts None = new(false, false, 0, false, 0, 0);
}

/// <summary>The defaults every device starts from: stock, primary or exclusive, and whether the desk's sound is muted.</summary>
public sealed record PolicyFacts(string Display, bool MuteDesk);

public sealed record KeyResult(bool Ok, string Message);

public interface ISetupBackend
{
    Task<HostAnswer> HostAsync();
    Task<PcReport> CheckAsync();
    Task<SteamFacts> SteamAsync();
    /// <summary>Null when the host cannot be reached.</summary>
    Task<PolicyFacts?> PolicyAsync();
    /// <summary>Whether anything on this PC acts on the desk sound setting (the owner's Wave Link set-up).</summary>
    bool HasDeskAudioControl { get; }
    Task<bool> SavePolicyAsync(string? display, bool? muteDesk);
    Task<KeyResult> CheckKeyAsync(string typed);
    void RemoveKey();
    Task<bool> PairAsync(string pin);
    void Open(string address);
    bool StartsWithWindows { get; }
}

public static class PcCheck
{
    /// <summary>A hardware encoder is needed; the rest is said and left to the person.</summary>
    public static PcReport Build(HostAnswer host, IReadOnlyList<string> cards, NetworkFacts net, SteamFacts steam, int windowsBuild)
    {
        var rows = new List<CheckRow>();
        string? stop = null;
        var info = host.Info;

        if (!host.Reachable)
        {
            rows.Add(new("Streaming service", "It is not running, so nothing can be sent to the headset.", CheckState.Problem, "Not running"));
            stop = "The streaming service on this PC is not running. Restart the PC. If this shows again, run the "
                 + Brand.Name + " installer once more: it repairs the service and keeps your settings.";
        }

        var card = CardFor(info?.Encoder, cards);
        if (info == null)
        {
            var why = host.Reachable
                ? "This version of the streaming service cannot say what it can send."
                : "What it can send is known once the streaming service runs.";
            rows.Add(new("Graphics card", card == null ? why : $"{card}. {why}", CheckState.Note, "Not checked"));
        }
        else if (!info.Hardware)
        {
            rows.Add(new("Graphics card", card == null ? "No graphics card that can make video was found" : $"{card} · cannot make video itself",
                CheckState.Problem, "Can't stream"));
            stop ??= Brand.Name + " sends the game as video, and the graphics card has to make that video. This one cannot, "
                 + "and without it the picture stutters, so setup stops here. A graphics card from NVIDIA, AMD or Intel "
                 + "with a current driver is needed. If this PC has one, update its driver, then check again.";
        }
        else
        {
            var formats = new List<string>();
            if (info.Hevc) formats.Add("HEVC");
            if (info.Av1) formats.Add("AV1");
            var name = card ?? "Graphics card";
            rows.Add(formats.Count == 0
                ? new("Graphics card", $"{name} · can send H.264 only. A newer card sends a sharper picture at the same speed.", CheckState.Note, "Works")
                : new("Graphics card", $"{name} · can send {string.Join(" and ", formats)}{(info.Hdr ? ", with HDR" : "")}", CheckState.Ready, "Ready"));
        }

        if (!net.Connected)
            rows.Add(new("Network", "Not connected. The headset reaches this PC over your home network.", CheckState.Problem, "Offline"));
        else if (net.Wireless)
            rows.Add(new("Network", "On Wi-Fi. A cable to the router gives a steadier picture.", CheckState.Note, "Works"));
        else if (net.BitsPerSecond is > 0 and <= 100_000_000)
            rows.Add(new("Network", $"Wired, at {Speed(net.BitsPerSecond)}. A faster cable or router port allows a sharper picture.", CheckState.Note, "Works"));
        else
            rows.Add(new("Network", net.BitsPerSecond > 0 ? $"Wired, {Speed(net.BitsPerSecond)}" : "Wired", CheckState.Ready, "Ready"));

        if (!steam.Installed)
            rows.Add(new("Steam", "Not found. Pythia will offer the desktop, and your Steam games once Steam is installed.", CheckState.Note, "Not found"));
        else if (!steam.SignedIn)
            rows.Add(new("Steam", "Installed, but nobody has signed in yet. Your games appear once you sign in to Steam.", CheckState.Note, "Sign in"));
        else
            rows.Add(new("Steam", "Installed and signed in", CheckState.Ready, "Found"));

        var windows = windowsBuild >= 22000 ? "Version 11" : "Version 10";
        if (info == null)
            rows.Add(new("Windows", windows, CheckState.Ready, "Ready"));
        else if (info.VirtualDisplay)
            rows.Add(new("Windows", $"{windows}, virtual screen driver running", CheckState.Ready, "Ready"));
        else
            rows.Add(new("Windows", $"{windows}. The virtual screen driver is not running, so the headset would get your desk monitor's "
                + "picture in that monitor's shape. Running the installer again repairs it.", CheckState.Note, "Limited"));

        return new PcReport(rows, stop);
    }

    public static string Speed(long bitsPerSecond) => bitsPerSecond >= 1_000_000_000
        ? $"{bitsPerSecond / 1_000_000_000.0:0.#} Gbps"
        : $"{bitsPerSecond / 1_000_000.0:0} Mbps";

    static readonly string[] NotACard = { "virtual", "sudomaker", "basic display", "basic render", "remote display", "mirror", "parsec", "indirect" };

    /// <summary>
    /// The card to name: the one whose maker goes with the encoder in use, else the first real
    /// one, else whatever Windows lists. Null when it lists nothing.
    /// </summary>
    public static string? CardFor(string? encoder, IReadOnlyList<string> cards)
    {
        var real = cards.Where(c => !NotACard.Any(n => c.Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
        var makers = encoder switch
        {
            "nvenc" => new[] { "nvidia", "geforce", "quadro" },
            "amdvce" => new[] { "amd", "radeon" },
            "quicksync" => new[] { "intel" },
            _ => Array.Empty<string>(),
        };
        return real.FirstOrDefault(c => makers.Any(m => c.Contains(m, StringComparison.OrdinalIgnoreCase)))
            ?? real.FirstOrDefault()
            ?? cards.FirstOrDefault();
    }

    /// <summary>The device that was not there before a pairing, when one has been added.</summary>
    public static HostDevice? NewDevice(IReadOnlyCollection<string> before, IReadOnlyList<HostDevice> now) =>
        now.FirstOrDefault(d => !before.Contains(d.Uuid));

    /// <summary>
    /// The name of the device that is asking to pair, null when none is. A device that gave up
    /// while its PIN was on screen is never heard from again, so an old request is not believed.
    /// </summary>
    public static string? Asking(HostInfo? info) =>
        info is { PairingWaiting: > 0, PairingSeconds: < 300 } ? (info.PairingName.Length > 0 ? info.PairingName : "A device") : null;

    /// <summary>"A", "A and B", "A, B and 2 more".</summary>
    public static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        3 => $"{names[0]}, {names[1]} and {names[2]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };

    // ---- what this PC says about itself -------------------------------------------------------

    /// <summary>The display adapters that are present, by the names Windows shows in Device Manager.</summary>
    public static async Task<IReadOnlyList<string>> GraphicsCardsAsync()
    {
        try
        {
            // Every display adapter that is present, also one with no monitor of its own (a
            // laptop's second chip). Asked for as devices: asked for as interfaces, Windows names
            // each by what it sits in, which for a built-in card is the PC.
            const string adapters = "System.Devices.ClassGuid:=\"{4d36e968-e325-11ce-bfc1-08002be10318}\""
                                  + " AND System.Devices.Present:=System.StructuredQueryType.Boolean#True";
            var found = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(adapters, null, Windows.Devices.Enumeration.DeviceInformationKind.Device);
            var names = found.Select(d => d.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 0) return names;
        }
        catch (Exception ex) { Log.Warn($"Setup: listing display adapters: {ex.Message}"); }
        return AdaptersWithScreens();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice info, uint flags);

    static IReadOnlyList<string> AdaptersWithScreens()
    {
        var names = new List<string>();
        try
        {
            for (uint i = 0; i < 64; i++)
            {
                var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, i, ref device, 0)) break;
                const int mirroring = 0x8;
                if ((device.StateFlags & mirroring) != 0 || string.IsNullOrWhiteSpace(device.DeviceString)) continue;
                if (!names.Contains(device.DeviceString, StringComparer.OrdinalIgnoreCase)) names.Add(device.DeviceString);
            }
        }
        catch { }
        return names;
    }

    /// <summary>
    /// How this PC is connected: by the adapter that carries the address the host gives out, else
    /// the first one that is up and has a way out.
    /// </summary>
    public static NetworkFacts Network(string? hostAddress)
    {
        try
        {
            NetworkInterface? pick = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                var own = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList();
                if (own.Count == 0) continue;
                if (!string.IsNullOrEmpty(hostAddress) && own.Contains(hostAddress)) { pick = nic; break; }
                var wayOut = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                if (wayOut) pick ??= nic;
            }
            return pick == null
                ? new NetworkFacts(false, false, 0)
                : new NetworkFacts(true, pick.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, pick.Speed);
        }
        catch (Exception ex)
        {
            Log.Warn($"Setup: reading the network: {ex.Message}");
            return new NetworkFacts(true, false, 0);
        }
    }

    public static SteamFacts Steam()
    {
        var steam = SteamLibrary.SteamPath();
        if (steam == null) return SteamFacts.None;
        var account = SteamOwned.AccountId(steam);
        var here = SteamLibrary.Scan(steam);
        var hasKey = SteamOwned.HasKey;
        IReadOnlyList<OwnedGame> owned = hasKey ? SteamOwned.Stored(account).Games : Array.Empty<OwnedGame>();
        var missing = SteamOwned.NotInstalled(owned, here.Where(g => g.Shortcut == null).Select(g => g.AppId)).Count;
        return new SteamFacts(true, account != null, here.Count, hasKey, owned.Count, missing);
    }

    /// <summary>
    /// Handoff is what acts on the desk sound setting, on the PC this began on. Where it is not
    /// installed the setting does nothing, and the host's own handling of sound applies.
    /// </summary>
    public static bool HandoffPresent()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (run?.GetValue("Handoff") != null) return true;
            return Process.GetProcessesByName("Handoff").Length > 0;
        }
        catch { return false; }
    }
}

/// <summary>The Steam key step: try a key, and keep it only when Steam accepts it.</summary>
public static class SteamKey
{
    public const string KeyPage = "https://steamcommunity.com/dev/apikey";

    public static async Task<KeyResult> CheckAndSaveAsync(string typed)
    {
        typed = typed.Trim();
        if (typed.Length == 0 && !SteamOwned.HasKey) return new(false, "Paste the key first.");
        if (typed.Length > 0 && !SteamOwned.LooksLikeKey(typed))
            return new(false, "That does not look like a Steam key: it should be 32 letters and digits. Nothing was saved.");
        var steam = SteamLibrary.SteamPath();
        if (steam == null || SteamOwned.AccountId(steam) is not ulong account)
            return new(false, "Steam is not installed for this Windows account, or nobody has signed in to it yet.");

        // A new key is tried before it replaces anything: a mistyped one must not cost the old.
        SteamOwned.Answer answer;
        if (typed.Length > 0)
        {
            answer = await SteamOwned.FetchAsync(typed, account);
            if (answer.Error != null) return new(false, answer.Error + ". Nothing was saved.");
            SteamOwned.SaveKey(typed);
            SteamOwned.Keep(account, answer.Games);
        }
        else
        {
            answer = await SteamOwned.RefreshAsync(steam);
            if (answer.Error != null) return new(false, answer.Error + ".");
        }
        var installed = SteamLibrary.Scan(steam).Where(g => g.Shortcut == null).Select(g => g.AppId);
        var missing = SteamOwned.NotInstalled(answer.Games, installed).Count;
        Log.Info($"Steam library: {answer.Games.Count} games listed for the account, {missing} not installed here");
        return new(true, answer.Games.Count == 0
            ? "Steam accepted the key but listed no games for the account signed in on this PC."
            : "");
    }
}

/// <summary>The setup window against the real host, Steam and this PC.</summary>
public sealed class LiveSetupBackend : ISetupBackend
{
    readonly ApolloApi _api;
    readonly Func<bool> _startsWithWindows;
    readonly Action _libraryChanged;

    public LiveSetupBackend(ApolloApi api, Func<bool> startsWithWindows, Action libraryChanged)
    {
        _api = api;
        _startsWithWindows = startsWithWindows;
        _libraryChanged = libraryChanged;
    }

    public Task<HostAnswer> HostAsync() => _api.GetHostAsync();

    public async Task<PcReport> CheckAsync()
    {
        var host = await _api.GetHostAsync();
        var cards = await PcCheck.GraphicsCardsAsync();
        var net = await Task.Run(() => PcCheck.Network(host.Info?.Address));
        var steam = await Task.Run(PcCheck.Steam);
        var report = PcCheck.Build(host, cards, net, steam, Environment.OSVersion.Version.Build);
        Log.Info("Setup check: " + string.Join("; ", report.Rows.Select(r => $"{r.Title}: {r.Badge}")) + (report.Stop != null ? " (stops here)" : ""));
        return report;
    }

    public Task<SteamFacts> SteamAsync() => Task.Run(PcCheck.Steam);

    public async Task<PolicyFacts?> PolicyAsync()
    {
        var status = await _api.GetStatusAsync();
        return status.Reachable ? new PolicyFacts(status.GlobalDisplay, status.GlobalMuteDesk) : null;
    }

    public bool HasDeskAudioControl => PcCheck.HandoffPresent();

    public async Task<bool> SavePolicyAsync(string? display, bool? muteDesk)
    {
        var ok = await _api.SetPolicyAsync(live: false, display, muteDesk);
        Log.Info($"Setup default display={display ?? "-"} mute={muteDesk?.ToString() ?? "-"}: {(ok ? "ok" : "FAILED")}");
        return ok;
    }

    public async Task<KeyResult> CheckKeyAsync(string typed)
    {
        var result = await SteamKey.CheckAndSaveAsync(typed);
        if (result.Ok) _libraryChanged();
        return result;
    }

    public void RemoveKey()
    {
        SteamOwned.RemoveKey();
        Log.Info("Steam library: key removed");
        _libraryChanged();
    }

    public async Task<bool> PairAsync(string pin)
    {
        var ok = await _api.PairAsync(pin, "");
        Log.Info($"Setup pair: {(ok ? "PIN passed on" : "no device was waiting")}");
        return ok;
    }

    public void Open(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Setup: open " + address, ex); }
    }

    public bool StartsWithWindows => _startsWithWindows();
}

/// <summary>Whether the setup window opens by itself.</summary>
public static class SetupState
{
    /// <summary>
    /// True on the first start of the tray for a Windows account: nothing of it is there yet,
    /// under this name or the one before the rename. Ask before anything is logged or carried
    /// over, since both leave traces this looks for. A PC that already uses the tray is never
    /// shown the window uninvited; it is in the menu.
    /// </summary>
    public static bool FirstStartForThisAccount()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (File.Exists(Log.FilePath)) return false;
            if (Directory.Exists(Path.Combine(local, Brand.LegacyDataFolder))) return false;
            using var settings = Registry.CurrentUser.OpenSubKey(Brand.SettingsKey);
            using var legacy = Registry.CurrentUser.OpenSubKey(Brand.LegacySettingsKey);
            return settings == null && legacy == null;
        }
        catch { return false; }
    }
}
