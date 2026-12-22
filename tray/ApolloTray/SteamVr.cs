using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ApolloTray;

/// <summary>How a game relates to VR, as Steam's store lists it.</summary>
public enum VrKind
{
    /// <summary>Not a VR game.</summary>
    No,
    /// <summary>Plays on a screen and in a headset.</summary>
    Supported,
    /// <summary>Only runs in a headset.</summary>
    Only,
}

/// <summary>
/// What a streaming device is told about VR on this PC: yes-or-no facts and a count.
/// <paramref name="Ready"/>: SteamVR, the card, its driver and the VR parts are all here, so a
/// VR game can be started from a headset.
/// </summary>
/// <param name="SteamVr">SteamVR is installed.</param>
/// <param name="Card">A graphics card of a generation NVIDIA's CloudXR runs on is present.</param>
/// <param name="Driver">That card's driver is new enough for CloudXR.</param>
/// <param name="Games">Installed games that are VR games.</param>
public sealed record VrFacts(bool SteamVr, bool Card, bool Driver, bool Ready, int Games)
{
    public static readonly VrFacts None = new(false, false, false, false, 0);
}

/// <summary>
/// Which Steam games are VR games. Two sources, neither of which needs the owner's key:
/// SteamVR's own list of the installed ones, a file on this PC, and Steam's store, which says
/// for any game whether it plays in a headset and whether it plays nowhere else.
///
/// The store is asked by game number only: no key, no account. What it answers is kept, so a
/// game is asked about once and then again after <see cref="Fresh"/>.
/// </summary>
public static class SteamVr
{
    public const int SteamVrAppId = 250820;

    /// <summary>Where the store's answers are kept. Changed only by tests.</summary>
    public static string Dir = Log.Dir;

    static string AnswersFile => Path.Combine(Dir, "steam-vr.json");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>How long the store's answers are good for. A game gaining a VR mode is rare.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromDays(30);

    /// <summary>Games asked about in one request; the list travels in the address.</summary>
    const int Batch = 50;

    public static bool Installed(string steamPath) => SteamLibrary.LibraryFolders(steamPath)
        .Any(library => File.Exists(Path.Combine(library, "steamapps", $"appmanifest_{SteamVrAppId}.acf")));

    // ---- SteamVR's own list ---------------------------------------------------------------------

    /// <summary>
    /// The installed games SteamVR lists as VR games. Steam writes the file; it is absent on a
    /// PC that never had SteamVR.
    /// </summary>
    public static IReadOnlySet<int> ListedBySteamVr(string steamPath)
    {
        try
        {
            var file = Path.Combine(steamPath, "config", "steamapps.vrmanifest");
            return File.Exists(file) ? ParseList(File.ReadAllText(file)) : new HashSet<int>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<int>(); // Steam is rewriting it; the next look finds it
        }
    }

    /// <summary>Reads SteamVR's list: each entry is keyed "steam.app.&lt;number&gt;".</summary>
    public static IReadOnlySet<int> ParseList(string json)
    {
        var ids = new HashSet<int>();
        try
        {
            if (JsonNode.Parse(json)?["applications"] is not JsonArray apps) return ids;
            const string prefix = "steam.app.";
            foreach (var app in apps)
            {
                var key = (app as JsonObject)?["app_key"]?.GetValue<string>();
                if (key != null && key.StartsWith(prefix, StringComparison.Ordinal)
                    && int.TryParse(key.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                    ids.Add(id);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return ids;
    }

    // ---- Steam's store --------------------------------------------------------------------------

    /// <summary>
    /// Reads the store's answer for a batch. Every game asked about gets an entry: one the store
    /// does not list (withdrawn, or not sold in this region) counts as not VR until asked again.
    /// </summary>
    public static IReadOnlyDictionary<int, VrKind> ParseStore(string json, IEnumerable<int> asked)
    {
        var kinds = asked.ToDictionary(id => id, _ => VrKind.No);
        if (JsonNode.Parse(json)?["response"]?["store_items"] is not JsonArray items) return kinds;
        foreach (var item in items)
        {
            if (item is not JsonObject game || game["appid"]?.GetValue<int>() is not int id || !kinds.ContainsKey(id)) continue;
            if (game["platforms"]?["vr_support"] is not JsonObject vr) continue;
            var headset = vr["vrhmd"]?.GetValue<bool>() ?? false;
            var only = vr["vrhmd_only"]?.GetValue<bool>() ?? false;
            kinds[id] = only ? VrKind.Only : headset ? VrKind.Supported : VrKind.No;
        }
        return kinds;
    }

    static string StoreAddress(IEnumerable<int> ids)
    {
        var ask = new JsonObject
        {
            ["ids"] = new JsonArray(ids.Select(id => (JsonNode)new JsonObject { ["appid"] = id }).ToArray()),
            ["context"] = new JsonObject { ["language"] = "english", ["country_code"] = "US" },
            ["data_request"] = new JsonObject { ["include_platforms"] = true },
        };
        return "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(ask.ToJsonString());
    }

    /// <summary>Asks the store about these games. Null with a sentence when it could not be asked.</summary>
    public static async Task<(IReadOnlyDictionary<int, VrKind>? Kinds, string? Error)> AskStoreAsync(IReadOnlyCollection<int> ids)
    {
        var all = new Dictionary<int, VrKind>();
        try
        {
            foreach (var batch in ids.Chunk(Batch))
            {
                using var response = await Http.GetAsync(StoreAddress(batch));
                if (!response.IsSuccessStatusCode) return (null, $"Steam's store answered with an error ({(int)response.StatusCode})");
                foreach (var (id, kind) in ParseStore(await response.Content.ReadAsStringAsync(), batch)) all[id] = kind;
            }
            return (all, null);
        }
        catch (HttpRequestException) { return (null, "Steam's store could not be reached"); }
        catch (TaskCanceledException) { return (null, "Steam's store took too long to answer"); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return (null, "Steam's store answered with something that could not be read"); }
    }

    // ---- the answers kept -----------------------------------------------------------------------

    /// <summary>The store's answers so far, and when the oldest of them was asked for.</summary>
    public static (IReadOnlyDictionary<int, VrKind> Kinds, DateTime Since) Stored()
    {
        var none = new Dictionary<int, VrKind>();
        try
        {
            if (!File.Exists(AnswersFile) || JsonNode.Parse(File.ReadAllText(AnswersFile)) is not JsonObject root) return (none, default);
            var kinds = new Dictionary<int, VrKind>();
            foreach (var (key, value) in root["games"] as JsonObject ?? new JsonObject())
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && Enum.TryParse<VrKind>(value?.GetValue<string>(), true, out var kind))
                    kinds[id] = kind;
            var since = DateTime.TryParse(root["since"]?.GetValue<string>(), null, DateTimeStyles.RoundtripKind, out var when) ? when : default;
            return (kinds, since);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return (none, default);
        }
    }

    static void Keep(IReadOnlyDictionary<int, VrKind> kinds, DateTime since)
    {
        var games = new JsonObject();
        foreach (var (id, kind) in kinds.OrderBy(p => p.Key)) games[id.ToString(CultureInfo.InvariantCulture)] = kind.ToString().ToLowerInvariant();
        var root = new JsonObject { ["since"] = since.ToString("o"), ["games"] = games };
        Directory.CreateDirectory(Dir);
        var temp = AnswersFile + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, AnswersFile, overwrite: true);
    }

    /// <summary>
    /// Asks the store about the games it has not been asked about yet, or about all of them once
    /// the answers are old. Returns how many were asked about; an error leaves what is kept alone.
    /// </summary>
    public static async Task<(int Asked, string? Error)> RefreshAsync(IEnumerable<int> games)
    {
        var wanted = games.Where(id => id > 0).Distinct().ToList();
        var (kept, since) = Stored();
        var stale = since == default || DateTime.UtcNow - since.ToUniversalTime() > Fresh;
        var ask = stale ? wanted : wanted.Where(id => !kept.ContainsKey(id)).ToList();
        if (ask.Count == 0) return (0, null);
        var (answers, error) = await AskStoreAsync(ask);
        if (answers == null) return (0, error);
        // Old answers for games no longer asked about go when everything is asked again.
        var merged = stale ? new Dictionary<int, VrKind>() : new Dictionary<int, VrKind>(kept);
        foreach (var (id, kind) in answers) merged[id] = kind;
        Keep(merged, stale ? DateTime.UtcNow : since);
        return (ask.Count, null);
    }

    /// <summary>
    /// The VR games among these, from what is kept. A game SteamVR lists that the store has not
    /// answered for yet counts as playing both ways, which is how it starts today.
    /// </summary>
    public static IReadOnlyDictionary<int, VrKind> Among(IEnumerable<int> games, string steamPath) =>
        Among(games, Stored().Kinds, ListedBySteamVr(steamPath));

    public static IReadOnlyDictionary<int, VrKind> Among(IEnumerable<int> games, IReadOnlyDictionary<int, VrKind> store, IReadOnlySet<int> listed)
    {
        var vr = new SortedDictionary<int, VrKind>();
        foreach (var id in games.Distinct())
        {
            var kind = store.TryGetValue(id, out var known) ? known : VrKind.No;
            if (kind == VrKind.No && listed.Contains(id)) kind = VrKind.Supported;
            if (kind != VrKind.No) vr[id] = kind;
        }
        return vr;
    }

    /// <summary>What devices are told about VR on this PC.</summary>
    /// <param name="kitWhole">The endpoint, the SteamVR driver and NVIDIA's CloudXR are in the folder the host is set to.</param>
    public static VrFacts Facts(string? steamPath, IEnumerable<SteamGame> installed, IReadOnlyDictionary<int, VrKind> vr, bool kitWhole = false)
    {
        if (steamPath == null) return VrFacts.None with { Card = VrPc.Card != null, Driver = VrPc.DriverIsEnough };
        var games = installed.Count(g => g.Shortcut == null && vr.ContainsKey(g.AppId));
        var steamVr = Installed(steamPath);
        return new VrFacts(steamVr, VrPc.Card != null, VrPc.DriverIsEnough, Ready: steamVr && VrPc.Card != null && VrPc.DriverIsEnough && kitWhole, games);
    }
}

/// <summary>
/// Whether this PC's graphics card can run NVIDIA's CloudXR, which is what streams VR. NVIDIA
/// asks for a card of its Ada or Blackwell generation and driver 573.42 or later. Read once:
/// a card does not change while the tray runs.
/// </summary>
public static class VrPc
{
    public sealed record Adapter(string Name, string WindowsDriver);

    const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    static readonly Version Needed = new(573, 42);
    static readonly Regex Enough = new(@"\bRTX\s*(40|50)\d\d\b|\b(Ada|Blackwell)\b|\bL40S?\b", RegexOptions.IgnoreCase);
    static readonly Lazy<Adapter?> Found = new(() => Adapters().FirstOrDefault(a => IsEnough(a.Name)));

    /// <summary>The card CloudXR could use, null when there is none.</summary>
    public static Adapter? Card => Found.Value;

    public static bool DriverIsEnough => Card != null && NvidiaVersion(Card.WindowsDriver) is Version v && v >= Needed;

    public static bool IsEnough(string cardName) => cardName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && Enough.IsMatch(cardName);

    /// <summary>
    /// NVIDIA's own number for a driver, from the one Windows shows: the last five digits.
    /// "32.0.16.2147" is driver 621.47.
    /// </summary>
    public static Version? NvidiaVersion(string windowsDriver)
    {
        var digits = new string(windowsDriver.Where(char.IsDigit).ToArray());
        if (digits.Length < 5) return null;
        var last = digits[^5..];
        return new Version(int.Parse(last[..3], CultureInfo.InvariantCulture), int.Parse(last[3..], CultureInfo.InvariantCulture));
    }

    /// <summary>Display adapters with their driver versions, as Windows keeps them. Reads only.</summary>
    public static IReadOnlyList<Adapter> Adapters()
    {
        var found = new List<Adapter>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(DisplayClass);
            if (cls == null) return found;
            foreach (var name in cls.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsDigit)) continue;
                try
                {
                    using var device = cls.OpenSubKey(name);
                    if (device?.GetValue("DriverDesc") is string card && device.GetValue("DriverVersion") is string driver)
                        found.Add(new Adapter(card, driver));
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return found;
    }
}
