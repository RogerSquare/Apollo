using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace ApolloTray;

/// <summary>
/// An installed Steam game, as Steam's own manifests describe it, or a program the owner added
/// to Steam themselves (then <see cref="Shortcut"/> is set and <see cref="AppId"/> is negative).
/// </summary>
public sealed record SteamGame(int AppId, string Name, string InstallDir, string Library)
{
    /// <summary>Set for a program the owner added to Steam ("Add a Non-Steam Game").</summary>
    public SteamShortcut? Shortcut { get; init; }

    /// <summary>When Steam last saw it played, in seconds since 1970. 0 when never, or not recorded.</summary>
    public long LastPlayed { get; init; }

    /// <summary>How the entry is marked in Apollo's app list.</summary>
    public string Source => Shortcut != null ? $"steam:shortcut:{Shortcut.AppId}" : $"steam:{AppId}";

    /// <summary>The link that makes Steam start it.</summary>
    public string LaunchUrl => Shortcut != null ? $"steam://rungameid/{Shortcut.GameId}" : $"steam://rungameid/{AppId}";

    /// <summary>Where its programs run from: a folder, or for some shortcuts one program's path.</summary>
    public string Folder => Shortcut?.Scope ?? Path.Combine(Library, "steamapps", "common", InstallDir);
}

/// <summary>What Steam keeps about a program the owner added to it.</summary>
/// <param name="AppId">Steam's 32-bit id for the shortcut.</param>
/// <param name="Exe">Full path of the program it starts.</param>
/// <param name="ConfigDir">The Steam account's config folder the shortcut was read from.</param>
public sealed record SteamShortcut(uint AppId, string Exe, string ConfigDir)
{
    /// <summary>Steam's 64-bit id for a shortcut, the one its own links use.</summary>
    public ulong GameId => ((ulong)AppId << 32) | 0x02000000;

    /// <summary>
    /// The id the catalog keys it by: the same bits read as a signed number. Shortcut ids have
    /// the top bit set, so this is negative and can never be a real Steam app id.
    /// </summary>
    public int CatalogId => unchecked((int)(AppId | 0x80000000));

    /// <summary>
    /// What counts as this game's own programs: everything in the program's folder, unless that
    /// folder is one unrelated programs share (Windows, Downloads, a drive's root), in which case
    /// only the program itself.
    /// </summary>
    public string Scope
    {
        get
        {
            var folder = Path.GetDirectoryName(Exe);
            return folder == null || SteamLibrary.IsSharedFolder(folder) ? Exe : folder;
        }
    }
}

/// <summary>
/// Reads the local Steam install: which games are installed and where their cover art is.
/// Everything here only reads files and the registry.
/// </summary>
public static class SteamLibrary
{
    const string SteamKey = @"Software\Valve\Steam";

    /// <summary>Steam's install folder, or null when Steam is not installed for this user.</summary>
    public static string? SteamPath()
    {
        using var k = Registry.CurrentUser.OpenSubKey(SteamKey);
        var path = (k?.GetValue("SteamPath") as string)?.Replace('/', '\\');
        return !string.IsNullOrEmpty(path) && Directory.Exists(path) ? path : null;
    }

    /// <summary>The game Steam says is running right now, 0 when none.</summary>
    public static int RunningAppId()
    {
        using var k = Registry.CurrentUser.OpenSubKey(SteamKey);
        return k?.GetValue("RunningAppID") is int v ? v : 0;
    }

    /// <summary>Every library folder Steam knows about, whether or not its drive is present.</summary>
    public static IReadOnlyList<string> LibraryFolders(string steamPath)
    {
        var folders = new List<string> { steamPath };
        var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\""))
                folders.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        return folders
            .Select(f => f.TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Fully installed games across every library that is present, sorted by name.</summary>
    public static IReadOnlyList<SteamGame> Scan(string steamPath)
    {
        var games = new Dictionary<int, SteamGame>();
        foreach (var library in LibraryFolders(steamPath))
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps)) continue; // removable drive not plugged in
            foreach (var file in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    var game = ParseManifest(File.ReadAllText(file), library);
                    if (game != null && !IsTool(game)) games.TryAdd(game.AppId, game);
                }
                catch (IOException) { /* Steam is rewriting it; next scan picks it up */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        foreach (var shortcut in Shortcuts(steamPath)) games.TryAdd(shortcut.AppId, shortcut);
        return games.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// The config folder of the Steam account in use: the one signed in now, or when Steam is not
    /// running the one that was used last.
    /// </summary>
    public static string? ActiveConfigDir(string steamPath)
    {
        var userdata = Path.Combine(steamPath, "userdata");
        if (!Directory.Exists(userdata)) return null;
        using (var k = Registry.CurrentUser.OpenSubKey(SteamKey + @"\ActiveProcess"))
        {
            if (k?.GetValue("ActiveUser") is int user && user != 0)
            {
                var signedIn = Path.Combine(userdata, unchecked((uint)user).ToString(), "config");
                if (Directory.Exists(signedIn)) return signedIn;
            }
        }
        return Directory.EnumerateDirectories(userdata)
            .Select(d => Path.Combine(d, "config"))
            .Where(c => File.Exists(Path.Combine(c, "localconfig.vdf")))
            .OrderByDescending(c => File.GetLastWriteTimeUtc(Path.Combine(c, "localconfig.vdf")))
            .FirstOrDefault();
    }

    /// <summary>
    /// The games in the owner's Favorites collection in Steam, by Steam's number for each (a
    /// shortcut's is its 32-bit id). Steam keeps its collections, synced between the owner's
    /// machines, in a file of [name, record] pairs; a record's value is itself JSON text.
    /// </summary>
    public static IReadOnlySet<long> Favorites(string steamPath)
    {
        var config = ActiveConfigDir(steamPath);
        var file = config != null ? Path.Combine(config, "cloudstorage", "cloud-storage-namespace-1.json") : null;
        if (file == null || !File.Exists(file)) return new HashSet<long>();
        try
        {
            return ParseFavorites(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Warn($"Steam favorites: {ex.Message}");
            return new HashSet<long>();
        }
    }

    public static IReadOnlySet<long> ParseFavorites(string json)
    {
        var ids = new HashSet<long>();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return ids;
        foreach (var pair in doc.RootElement.EnumerateArray())
        {
            if (pair.ValueKind != System.Text.Json.JsonValueKind.Array || pair.GetArrayLength() < 2) continue;
            if (pair[0].GetString() != "user-collections.favorite") continue;
            var record = pair[1];
            if (record.TryGetProperty("is_deleted", out var gone) && gone.ValueKind == System.Text.Json.JsonValueKind.True) continue;
            if (!record.TryGetProperty("value", out var value) || value.GetString() is not { Length: > 0 } text) continue;
            using var collection = System.Text.Json.JsonDocument.Parse(text);
            if (!collection.RootElement.TryGetProperty("added", out var added) || added.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
            foreach (var id in added.EnumerateArray())
                if (id.ValueKind == System.Text.Json.JsonValueKind.Number && id.TryGetInt64(out var number)) ids.Add(number);
        }
        return ids;
    }

    /// <summary>The programs the owner added to Steam themselves, for the account in use.</summary>
    public static IReadOnlyList<SteamGame> Shortcuts(string steamPath)
    {
        var config = ActiveConfigDir(steamPath);
        var file = config != null ? Path.Combine(config, "shortcuts.vdf") : null;
        if (file == null || !File.Exists(file)) return Array.Empty<SteamGame>();
        try
        {
            return ParseShortcuts(File.ReadAllBytes(file), config!, File.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Log.Warn($"Steam shortcuts: {ex.Message}");
            return Array.Empty<SteamGame>();
        }
    }

    /// <summary>
    /// Reads Steam's shortcuts file. Hidden entries are left out, and so are entries whose program
    /// is not a file on this PC: without it there is no telling when the game is up or gone.
    /// </summary>
    public static IReadOnlyList<SteamGame> ParseShortcuts(byte[] data, string configDir, Func<string, bool> fileExists)
    {
        var games = new List<SteamGame>();
        var position = 0;
        var root = ReadBinaryBlock(data, ref position);
        var list = root.FirstOrDefault(p => p.Key.Equals("shortcuts", StringComparison.OrdinalIgnoreCase)).Value as Dictionary<string, object>;
        if (list == null) return games;
        foreach (var item in list.Values.OfType<Dictionary<string, object>>())
        {
            var fields = new Dictionary<string, object>(item, StringComparer.OrdinalIgnoreCase);
            var name = (fields.GetValueOrDefault("appname") as string)?.Trim();
            var exe = (fields.GetValueOrDefault("exe") as string)?.Trim().Trim('"');
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(exe)) continue;
            if (fields.GetValueOrDefault("appid") is not int id || id == 0) continue;
            if (fields.GetValueOrDefault("ishidden") is int hidden && hidden != 0) continue;
            if (!Path.IsPathFullyQualified(exe) || !fileExists(exe)) continue;
            var shortcut = new SteamShortcut(unchecked((uint)id), exe, configDir);
            // Steam keeps this one as a signed 32-bit number.
            var played = fields.GetValueOrDefault("LastPlayTime") is int time && time > 0 ? time : 0;
            games.Add(new SteamGame(shortcut.CatalogId, name, "", "") { Shortcut = shortcut, LastPlayed = played });
        }
        return games;
    }

    /// <summary>
    /// One block of Valve's binary KeyValues: each entry is a type byte, a name, then a nested
    /// block (0), a string (1) or a 32-bit number (2); 8 ends the block.
    /// </summary>
    static Dictionary<string, object> ReadBinaryBlock(byte[] data, ref int position)
    {
        var block = new Dictionary<string, object>();
        while (position < data.Length)
        {
            var type = data[position++];
            if (type == 8) break;
            var key = ReadBinaryString(data, ref position);
            switch (type)
            {
                case 0: block[key] = ReadBinaryBlock(data, ref position); break;
                case 1: block[key] = ReadBinaryString(data, ref position); break;
                case 2:
                    if (position + 4 > data.Length) throw new FormatException("shortcuts.vdf ends inside a number");
                    block[key] = BitConverter.ToInt32(data, position);
                    position += 4;
                    break;
                default: throw new FormatException($"shortcuts.vdf: unknown entry type {type}");
            }
        }
        return block;
    }

    static string ReadBinaryString(byte[] data, ref int position)
    {
        var end = Array.IndexOf(data, (byte)0, position);
        if (end < 0) throw new FormatException("shortcuts.vdf ends inside a string");
        var text = System.Text.Encoding.UTF8.GetString(data, position, end - position);
        position = end + 1;
        return text;
    }

    /// <summary>
    /// Folders that hold unrelated programs, where "everything running from here" would take in
    /// far more than one game.
    /// </summary>
    public static bool IsSharedFolder(string folder)
    {
        var path = folder.TrimEnd('\\');
        if (path.Length <= 2) return true; // a drive's root
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (windows.Length > 0 && (path.Equals(windows, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase))) return true;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var shared = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            profile,
            profile.Length > 0 ? Path.Combine(profile, "Downloads") : "",
        };
        return shared.Any(s => s.Length > 0 && path.Equals(s.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Null unless the manifest describes a fully installed app.</summary>
    public static SteamGame? ParseManifest(string text, string library)
    {
        var keys = TopLevelKeys(text);
        if (!keys.TryGetValue("appid", out var idText) || !int.TryParse(idText, out var id)) return null;
        if (!keys.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name)) return null;
        if (!keys.TryGetValue("installdir", out var dir) || string.IsNullOrWhiteSpace(dir)) return null;
        // StateFlags bit 4 = fully installed. Anything else is still downloading or broken.
        if (!keys.TryGetValue("StateFlags", out var flagsText) || !int.TryParse(flagsText, out var flags) || (flags & 4) == 0) return null;
        var played = keys.TryGetValue("LastPlayed", out var playedText) && long.TryParse(playedText, out var when) && when > 0 ? when : 0;
        return new SteamGame(id, name.Trim(), dir, library) { LastPlayed = played };
    }

    /// <summary>
    /// The "key" "value" pairs directly inside the outer block of a Valve KeyValues file. Nested
    /// blocks (depots, user config) are skipped so their keys cannot shadow the app's own.
    /// </summary>
    public static Dictionary<string, string> TopLevelKeys(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var depth = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "{") { depth++; continue; }
            if (line == "}") { depth--; continue; }
            if (depth != 1) continue;
            var m = Regex.Match(line, "^\"([^\"]+)\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"$");
            if (m.Success) result[m.Groups[1].Value] = m.Groups[2].Value.Replace(@"\\", @"\").Replace("\\\"", "\"");
        }
        return result;
    }

    // Steam lists runtimes and redistributables as installed apps. They are not games.
    static readonly HashSet<int> ToolIds = new()
    {
        228980,  // Steamworks Common Redistributables
        250820,  // SteamVR
        1070560, 1391110, 1628350, // Steam Linux Runtime (scout, soldier, sniper)
        1493710, 2180100,          // Proton Experimental, Proton Hotfix
        1161040, 1826330,          // Proton BattlEye / EasyAntiCheat runtimes
        480,                       // Spacewar (Steamworks test app)
    };

    static readonly Regex ToolName = new(@"^(Proton\b|Steam Linux Runtime|Steamworks Common|Steam Controller Configs)|(Dedicated Server|Redistributables?)$", RegexOptions.IgnoreCase);

    public static bool IsTool(SteamGame game) => ToolIds.Contains(game.AppId) || ToolName.IsMatch(game.Name);

    /// <summary>
    /// Steam's own cover for an app, if it has cached one. Prefers the portrait capsule; newer
    /// Steam clients keep each image one folder down, under a content hash.
    /// </summary>
    public static string? CoverSource(string steamPath, int appId)
    {
        var cache = Path.Combine(steamPath, "appcache", "librarycache");
        var perApp = Path.Combine(cache, appId.ToString());
        if (Directory.Exists(perApp))
        {
            // Portrait first, then the landscape header as a last resort.
            foreach (var pattern in new[] { "library_600x900*.jpg", "library_capsule*.jpg", "library_header*.jpg", "header*.jpg" })
            {
                var found = Directory.EnumerateFiles(perApp, pattern, SearchOption.AllDirectories)
                    .OrderBy(f => f.Length) // the copy directly in the app folder wins over a nested one
                    .FirstOrDefault();
                if (found != null) return found;
            }
        }
        var flat = Path.Combine(cache, $"{appId}_library_600x900.jpg"); // older Steam clients
        return File.Exists(flat) ? flat : null;
    }

    /// <summary>
    /// Apollo only serves PNG box art, so convert Steam's JPEG once and keep the result under
    /// %LOCALAPPDATA%\ApolloTray\covers. Returns the PNG's path, or null when Steam has no cover.
    /// </summary>
    public static string? EnsureCover(string steamPath, int appId, string? coverDir = null) =>
        EnsureCover(CoverSource(steamPath, appId), $"steam_{appId}.png", coverDir);

    /// <summary>The same for any catalog entry: a shortcut's cover is the art the owner gave it in Steam.</summary>
    public static string? EnsureCover(string steamPath, SteamGame game, string? coverDir = null) =>
        game.Shortcut is { } shortcut
            ? EnsureCover(ShortcutCoverSource(shortcut), $"steam_shortcut_{shortcut.AppId}.png", coverDir)
            : EnsureCover(steamPath, game.AppId, coverDir);

    /// <summary>
    /// The art set for a shortcut in Steam's library, if any: the portrait cover first, then the
    /// wide one. Steam keeps custom art in the account's grid folder under the shortcut's id.
    /// </summary>
    public static string? ShortcutCoverSource(SteamShortcut shortcut)
    {
        var grid = Path.Combine(shortcut.ConfigDir, "grid");
        if (!Directory.Exists(grid)) return null;
        foreach (var stem in new[] { $"{shortcut.AppId}p", $"{shortcut.AppId}" })
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg" })
            {
                var file = Path.Combine(grid, stem + extension);
                if (File.Exists(file)) return file;
            }
        return null;
    }

    static string? EnsureCover(string? source, string targetName, string? coverDir)
    {
        if (source == null) return null;
        coverDir ??= CoverDir;
        var target = Path.Combine(coverDir, targetName);
        try
        {
            if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)) return target;
            Directory.CreateDirectory(coverDir);
            BitmapFrame frame;
            using (var input = File.OpenRead(source))
                frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(frame);
            var temp = target + ".tmp";
            using (var output = File.Create(temp)) encoder.Save(output);
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            Log.Warn($"Cover {targetName}: {ex.Message}");
            return File.Exists(target) ? target : null;
        }
    }

    public static string CoverDir => Path.Combine(Log.Dir, "covers");

    /// <summary>
    /// Wide art for a game, exported beside its cover for the client to show where a wide picture
    /// fits better than an upright one. Steam keeps a banner without the game's name
    /// (library_hero) and the name as a separate picture (logo). Both go out, as
    /// "&lt;cover&gt;.wide.jpg" and "&lt;cover&gt;.logo.png", and the client lays one over the other: that stays
    /// sharp where Steam's small header image would not. A game with no banner, or no name
    /// picture to go on it, gets the header as it is and no logo. A shortcut gets the wide art
    /// the owner gave it in Steam. Apollo serves these files to a client that asks (AssetIdx 1, 2).
    /// </summary>
    public static void EnsureWide(string steamPath, SteamGame game, string? coverDir = null)
    {
        coverDir ??= CoverDir;
        string stem;
        string? wide, logo = null;
        if (game.Shortcut is { } shortcut)
        {
            stem = $"steam_shortcut_{shortcut.AppId}";
            var grid = Path.Combine(shortcut.ConfigDir, "grid");
            wide = GridArt(grid, $"{shortcut.AppId}");
            if (wide == null)
            {
                wide = GridArt(grid, $"{shortcut.AppId}_hero");
                if (wide != null) logo = GridArt(grid, $"{shortcut.AppId}_logo");
            }
        }
        else
        {
            stem = $"steam_{game.AppId}";
            var perApp = Path.Combine(steamPath, "appcache", "librarycache", game.AppId.ToString());
            var banner = CachedArt(perApp, "library_hero*.jpg");
            var name = CachedArt(perApp, "logo*.png");
            var header = CachedArt(perApp, "library_header*.jpg") ?? CachedArt(perApp, "header*.jpg");
            if (banner != null && name != null) (wide, logo) = (banner, name);
            else wide = header ?? banner;
        }

        try
        {
            Directory.CreateDirectory(coverDir);
            // One wide file at most: a game whose art changed kind must not keep the old one.
            foreach (var ending in new[] { ".wide.jpg", ".wide.png" })
            {
                var target = Path.Combine(coverDir, stem + ending);
                var wanted = wide != null && ending == WideEnding(wide);
                if (wanted) CopyIfNewer(wide!, target);
                else if (File.Exists(target)) File.Delete(target);
            }
            var logoTarget = Path.Combine(coverDir, stem + ".logo.png");
            if (logo != null && Path.GetExtension(logo).Equals(".png", StringComparison.OrdinalIgnoreCase)) CopyIfNewer(logo, logoTarget);
            else if (File.Exists(logoTarget)) File.Delete(logoTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Wide art {stem}: {ex.Message}");
        }
    }

    static string WideEnding(string source) =>
        Path.GetExtension(source).Equals(".png", StringComparison.OrdinalIgnoreCase) ? ".wide.png" : ".wide.jpg";

    /// <summary>A picture in Steam's art cache for one app, never the blurred copy Steam keeps of a banner.</summary>
    static string? CachedArt(string perApp, string pattern) =>
        !Directory.Exists(perApp) ? null : Directory.EnumerateFiles(perApp, pattern, SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Contains("blur", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Length) // the copy directly in the app folder wins over a nested one
            .FirstOrDefault();

    static string? GridArt(string grid, string stem)
    {
        if (!Directory.Exists(grid)) return null;
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" })
        {
            var file = Path.Combine(grid, stem + extension);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    static void CopyIfNewer(string source, string target)
    {
        if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)
            && new FileInfo(target).Length == new FileInfo(source).Length) return;
        var temp = target + ".tmp";
        File.Copy(source, temp, overwrite: true);
        File.Move(temp, target, overwrite: true);
    }
}
