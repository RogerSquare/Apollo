using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace ApolloTray;

/// <summary>An installed Steam game, as Steam's own manifests describe it.</summary>
public sealed record SteamGame(int AppId, string Name, string InstallDir, string Library);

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
        return games.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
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
        return new SteamGame(id, name.Trim(), dir, library);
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
    public static string? EnsureCover(string steamPath, int appId, string? coverDir = null)
    {
        var source = CoverSource(steamPath, appId);
        if (source == null) return null;
        coverDir ??= CoverDir;
        var target = Path.Combine(coverDir, $"steam_{appId}.png");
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
            Log.Warn($"Cover for Steam app {appId}: {ex.Message}");
            return File.Exists(target) ? target : null;
        }
    }

    public static string CoverDir => Path.Combine(Log.Dir, "covers");
}
