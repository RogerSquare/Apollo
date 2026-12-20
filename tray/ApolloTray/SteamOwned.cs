using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ApolloTray;

/// <summary>One game the Steam account owns, as Steam's web service lists it.</summary>
public sealed record OwnedGame(int AppId, string Name, int MinutesPlayed, long LastPlayed);

/// <summary>
/// The owner's whole Steam library, installed or not. The files on this PC only say what is
/// installed; the rest comes from Steam's web service, which wants a key the owner makes for
/// their own account at steamcommunity.com/dev/apikey.
///
/// The key stays on this PC. It is kept encrypted for this Windows user (DPAPI), sent to
/// api.steampowered.com and nowhere else, never written to the log, and never handed to Apollo
/// or to a streaming device: those only ever get the list of games.
/// </summary>
public static class SteamOwned
{
    /// <summary>Where the key and the last list are kept. Changed only by tests.</summary>
    public static string Dir = Log.Dir;

    static string KeyFile => Path.Combine(Dir, "steam-web-key.bin");
    static string ListFile => Path.Combine(Dir, "steam-owned.json");
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ApolloTray Steam library key");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>How long a fetched list is good for before it is fetched again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    public static bool HasKey => File.Exists(KeyFile);

    /// <summary>Steam's keys are 32 hexadecimal characters.</summary>
    public static bool LooksLikeKey(string text) => text.Length == 32 && text.All(Uri.IsHexDigit);

    public static void SaveKey(string key)
    {
        Directory.CreateDirectory(Dir);
        var sealedKey = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser);
        var temp = KeyFile + ".tmp";
        File.WriteAllBytes(temp, sealedKey);
        File.Move(temp, KeyFile, overwrite: true);
    }

    /// <summary>Forgets the key and the list fetched with it.</summary>
    public static void RemoveKey()
    {
        foreach (var file in new[] { KeyFile, ListFile })
            if (File.Exists(file)) File.Delete(file);
    }

    static string? ReadKey()
    {
        try
        {
            return File.Exists(KeyFile)
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), Entropy, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null; // made by another Windows user, or damaged: as good as no key
        }
    }

    /// <summary>
    /// The 64-bit id of the Steam account in use. Steam names each account's folder under
    /// userdata by the low half of it.
    /// </summary>
    public static ulong? AccountId(string steamPath)
    {
        var config = SteamLibrary.ActiveConfigDir(steamPath);
        var folder = config != null ? Path.GetFileName(Path.GetDirectoryName(config)) : null;
        return uint.TryParse(folder, out var low) && low != 0 ? 76561197960265728UL + low : null;
    }

    public sealed record Answer(IReadOnlyList<OwnedGame> Games, string? Error);

    /// <summary>Asks Steam for the account's games with the stored key and keeps the answer.</summary>
    public static async Task<Answer> RefreshAsync(string steamPath)
    {
        var key = ReadKey();
        if (key == null) return new(Array.Empty<OwnedGame>(), "No key is stored");
        if (AccountId(steamPath) is not ulong account) return new(Array.Empty<OwnedGame>(), "No Steam account has signed in on this PC");
        var answer = await FetchAsync(key, account);
        if (answer.Error == null) Keep(account, answer.Games);
        return answer;
    }

    /// <summary>
    /// Asks Steam's web service. The address carries the key, so nothing built from the request
    /// (the address, an exception's text) is ever returned or logged: only these fixed sentences.
    /// </summary>
    public static async Task<Answer> FetchAsync(string key, ulong account)
    {
        var none = Array.Empty<OwnedGame>();
        var address = "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/"
            + $"?key={key}&steamid={account}&include_appinfo=1&include_played_free_games=1&format=json";
        try
        {
            using var response = await Http.GetAsync(address);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(none, "Steam did not accept that key");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new(none, "Steam is refusing requests for now. Try again later");
            if (!response.IsSuccessStatusCode)
                return new(none, $"Steam answered with an error ({(int)response.StatusCode})");
            return new(Parse(await response.Content.ReadAsStringAsync()), null);
        }
        catch (HttpRequestException) { return new(none, "Steam could not be reached"); }
        catch (TaskCanceledException) { return new(none, "Steam took too long to answer"); }
        catch (JsonException) { return new(none, "Steam's answer could not be read"); }
    }

    /// <summary>Reads Steam's answer. An account with nothing to show answers with an empty object.</summary>
    public static IReadOnlyList<OwnedGame> Parse(string json)
    {
        var games = new List<OwnedGame>();
        if (JsonNode.Parse(json)?["response"]?["games"] is not JsonArray list) return games;
        foreach (var item in list)
        {
            if (item?["appid"]?.GetValue<int>() is not int id || id <= 0) continue;
            var name = item["name"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            games.Add(new OwnedGame(id, name,
                item["playtime_forever"]?.GetValue<int>() ?? 0,
                item["rtime_last_played"]?.GetValue<long>() ?? 0));
        }
        return games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Keeps a fetched list for the account, with the time.</summary>
    public static void Keep(ulong account, IReadOnlyList<OwnedGame> games)
    {
        var root = new JsonObject
        {
            ["fetched"] = DateTime.UtcNow.ToString("o"),
            ["account"] = account.ToString(),
            ["games"] = new JsonArray(games.Select(g => (JsonNode)new JsonObject
            {
                ["appid"] = g.AppId, ["name"] = g.Name, ["minutes"] = g.MinutesPlayed, ["last"] = g.LastPlayed,
            }).ToArray()),
        };
        Directory.CreateDirectory(Dir);
        var temp = ListFile + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, ListFile, overwrite: true);
    }

    /// <summary>The list fetched last, for the account in use, and when. Empty when there is none.</summary>
    public static (IReadOnlyList<OwnedGame> Games, DateTime Fetched) Stored(ulong? account)
    {
        try
        {
            if (!File.Exists(ListFile) || JsonNode.Parse(File.ReadAllText(ListFile)) is not JsonObject root) return (Array.Empty<OwnedGame>(), default);
            // A list fetched for another account is not this one's library.
            if (account == null || root["account"]?.GetValue<string>() != account.ToString()) return (Array.Empty<OwnedGame>(), default);
            var games = (root["games"] as JsonArray ?? new JsonArray())
                .Select(g => new OwnedGame(g!["appid"]!.GetValue<int>(), g["name"]!.GetValue<string>(),
                    g["minutes"]?.GetValue<int>() ?? 0, g["last"]?.GetValue<long>() ?? 0))
                .ToList();
            var fetched = DateTime.TryParse(root["fetched"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when : default;
            return (games, fetched);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NullReferenceException)
        {
            return (Array.Empty<OwnedGame>(), default);
        }
    }

    /// <summary>Owned games that are not installed on this PC, tools and servers left out.</summary>
    public static IReadOnlyList<OwnedGame> NotInstalled(IEnumerable<OwnedGame> owned, IEnumerable<int> installed)
    {
        var have = installed.ToHashSet();
        return owned
            .Where(g => !have.Contains(g.AppId) && !SteamLibrary.IsTool(new SteamGame(g.AppId, g.Name, "", "")))
            .ToList();
    }
}
