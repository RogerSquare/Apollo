using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ApolloTray;

/// <summary>What a sync would change in Apollo's app list.</summary>
public sealed record CatalogPlan(IReadOnlyList<JsonObject> Add, IReadOnlyList<JsonObject> Update, IReadOnlyList<(string Uuid, string Name)> Remove, IReadOnlyList<string> Skipped)
{
    public bool IsEmpty => Add.Count == 0 && Update.Count == 0 && Remove.Count == 0;
    public string Summary => $"{Add.Count} to add, {Update.Count} to update, {Remove.Count} to remove, {Skipped.Count} skipped";
}

/// <summary>
/// Keeps Apollo's app list in step with the installed Steam library, so any Moonlight client sees
/// the games without adding them by hand. Apps this class creates carry a "pythia-source" key;
/// apps without it are never touched.
///
/// Apollo ends the running session whenever its app list is saved, so nothing is written while
/// an app is running. The sync simply waits for the next idle moment.
/// </summary>
public sealed class SteamCatalog
{
    public const string SourceKey = "pythia-source";      // "steam:<appid>"
    const string LibraryKey = "pythia-library";           // library folder the game was found in
    const string TemplateKey = "pythia-template";         // bump to rewrite existing entries
    const int Template = 2;
    // Template 1 wrote these keys under the app's working name. Still recognised, so entries made
    // then are rewritten in place (same uuid) instead of being added a second time.
    const string LegacySourceKey = "playhouse-source";
    const string LegacyLibraryKey = "playhouse-library";
    const string SettingsKey = Brand.SettingsKey;
    static readonly string DefaultCloseScript = Path.Combine(Brand.InstallFolder, "scripts", "close-steam-game.ps1");

    /// <summary>Names of the games we manage and their Steam app ids, as of the last look at Apollo.</summary>
    public IReadOnlyDictionary<string, int> ManagedByName { get; private set; } = new Dictionary<string, int>();

    /// <summary>On unless turned off from the tray menu: a PC with Steam shows its games on devices.</summary>
    public static bool Enabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(SettingsKey);
            return k?.GetValue("SteamCatalog") is not int v || v != 0;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(SettingsKey);
            k.SetValue("SteamCatalog", value ? 1 : 0, RegistryValueKind.DWord);
            Log.Info($"Steam games on devices: {value}");
        }
    }

    /// <summary>Compares Steam with Apollo. Reads only; converts covers into our own cache folder.</summary>
    public async Task<CatalogPlan?> PlanAsync(ApolloApi api, bool enabled)
    {
        var apps = await api.GetAppsAsync();
        if (apps == null) return null; // Apollo not reachable

        var managed = new Dictionary<int, JsonObject>();
        var otherNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? closeScript = null;
        foreach (var node in apps)
        {
            if (node is not JsonObject app) continue;
            if (SteamIdOf(app) is int id) managed[id] = app;
            else otherNames.Add(app["name"]?.GetValue<string>() ?? "");
            closeScript ??= CloseScriptIn(app);
        }
        closeScript ??= File.Exists(DefaultCloseScript) ? DefaultCloseScript : null;
        ManagedByName = managed.ToDictionary(p => p.Value["name"]?.GetValue<string>() ?? "", p => p.Key, StringComparer.OrdinalIgnoreCase);

        var add = new List<JsonObject>();
        var update = new List<JsonObject>();
        var remove = new List<(string, string)>();
        var skipped = new List<string>();

        var steamPath = SteamLibrary.SteamPath();
        var games = enabled && steamPath != null ? SteamLibrary.Scan(steamPath) : Array.Empty<SteamGame>();
        var wanted = new HashSet<int>();
        foreach (var game in games)
        {
            wanted.Add(game.AppId);
            var cover = SteamLibrary.EnsureCover(steamPath!, game) ?? "";
            SteamLibrary.EnsureWide(steamPath!, game);
            if (managed.TryGetValue(game.AppId, out var existing))
            {
                if (NeedsUpdate(existing, game, cover, closeScript))
                    update.Add(BuildApp(game, cover, closeScript, existing));
            }
            else if (otherNames.Contains(game.Name))
            {
                skipped.Add($"{game.Name}: an app with this name already exists");
            }
            else
            {
                add.Add(BuildApp(game, cover, closeScript, null));
            }
        }

        foreach (var (id, app) in managed)
        {
            if (wanted.Contains(id)) continue;
            var name = app["name"]?.GetValue<string>() ?? $"Steam app {id}";
            // A game on a drive that is unplugged right now is not uninstalled.
            var library = (app[LibraryKey] ?? app[LegacyLibraryKey])?.GetValue<string>();
            // (A shortcut has no library folder: when it is gone from Steam, it is gone.)
            if (enabled && !string.IsNullOrEmpty(library) && !Directory.Exists(Path.Combine(library, "steamapps")))
            {
                skipped.Add($"{name}: its library {library} is not available, keeping it");
                continue;
            }
            remove.Add((app["uuid"]?.GetValue<string>() ?? "", name));
        }

        return new CatalogPlan(add, update, remove, skipped);
    }

    /// <summary>
    /// Applies a plan one app at a time, re-checking before each write that nothing is running.
    /// Returns how many changes were made; fewer than planned means a session started part-way.
    /// </summary>
    public async Task<int> ApplyAsync(ApolloApi api, CatalogPlan plan)
    {
        var done = 0;
        async Task<bool> Idle()
        {
            var status = await api.GetStatusAsync();
            return status.Reachable && status.App == null;
        }

        foreach (var app in plan.Add.Concat(plan.Update))
        {
            if (!await Idle()) return done;
            var name = app["name"]?.GetValue<string>();
            if (await api.SaveAppAsync(app)) done++;
            else Log.Warn($"Steam catalog: could not save {name}");
        }
        foreach (var (uuid, name) in plan.Remove)
        {
            if (uuid.Length == 0) continue;
            if (!await Idle()) return done;
            if (await api.DeleteAppAsync(uuid)) done++;
            else Log.Warn($"Steam catalog: could not remove {name}");
        }
        return done;
    }

    static int? SteamIdOf(JsonObject app)
    {
        var source = (app[SourceKey] ?? app[LegacySourceKey])?.GetValue<string>();
        if (source == null) return null;
        // "steam:shortcut:<id>" is a program the owner added to Steam; it is keyed like SteamShortcut.CatalogId.
        const string shortcut = "steam:shortcut:";
        if (source.StartsWith(shortcut, StringComparison.Ordinal))
            return uint.TryParse(source.AsSpan(shortcut.Length), out var shortcutId) ? unchecked((int)(shortcutId | 0x80000000)) : null;
        return source.StartsWith("steam:", StringComparison.Ordinal) && int.TryParse(source.AsSpan(6), out var id) ? id : null;
    }

    /// <summary>The close-game script an existing app (the owner's "Steam" entry) already uses.</summary>
    static string? CloseScriptIn(JsonObject app)
    {
        if (app["prep-cmd"] is not JsonArray prep) return null;
        foreach (var step in prep)
        {
            var undo = step?["undo"]?.GetValue<string>();
            if (undo == null) continue;
            var at = undo.IndexOf("close-steam-game.ps1", StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var start = undo.LastIndexOf('"', at);
            if (start < 0) continue;
            var path = undo[(start + 1)..(at + "close-steam-game.ps1".Length)];
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>
    /// What Apollo runs when the app is quit, so the game does not stay open on the PC. A Steam
    /// game is found through its manifest. A shortcut is closed by its folder; one that sits in a
    /// shared folder gets no command, and the tray, which follows its processes, closes it.
    /// </summary>
    static string? UndoCommand(string? script, SteamGame game)
    {
        if (script == null) return null;
        const string run = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File";
        if (game.Shortcut == null) return $"{run} \"{script}\" -AppId {game.AppId}";
        return game.Shortcut.Scope == game.Shortcut.Exe ? null : $"{run} \"{script}\" -Folder \"{game.Shortcut.Scope}\"";
    }

    static bool NeedsUpdate(JsonObject existing, SteamGame game, string cover, string? closeScript)
    {
        if ((existing[TemplateKey]?.GetValue<int>() ?? 0) != Template) return true;
        if (existing["name"]?.GetValue<string>() != game.Name) return true;
        if ((existing["image-path"]?.GetValue<string>() ?? "") != cover) return true;
        if ((existing[LibraryKey]?.GetValue<string>() ?? "") != game.Library) return true;
        var launch = (existing["detached"] as JsonArray)?.FirstOrDefault()?.GetValue<string>();
        if (launch != game.LaunchUrl) return true;
        var undo = (existing["prep-cmd"] as JsonArray)?.FirstOrDefault()?["undo"]?.GetValue<string>();
        return undo != UndoCommand(closeScript, game);
    }

    /// <summary>
    /// One Apollo app for a Steam game. Steam is asked to start the game ("detached", because the
    /// steam:// handler exits at once), and the session stays up until the tray sees the game exit
    /// or the client quits; quitting closes the game through the undo command.
    /// </summary>
    static JsonObject BuildApp(SteamGame game, string cover, string? closeScript, JsonObject? existing)
    {
        var app = new JsonObject
        {
            ["name"] = game.Name,
            ["uuid"] = existing?["uuid"]?.GetValue<string>() ?? "",
            ["cmd"] = "",
            ["detached"] = new JsonArray(game.LaunchUrl),
            ["image-path"] = cover,
            ["output"] = "",
            ["gamepad"] = "",
            ["elevated"] = false,
            ["auto-detach"] = true,
            ["wait-all"] = true,
            ["exit-timeout"] = 5,
            ["allow-client-commands"] = true,
            ["exclude-global-prep-cmd"] = false,
            ["exclude-global-state-cmd"] = false,
            ["per-client-app-identity"] = false,
            ["use-app-identity"] = false,
            ["terminate-on-pause"] = false,
            ["virtual-display"] = existing?["virtual-display"]?.GetValue<bool>() ?? false,
            ["scale-factor"] = existing?["scale-factor"]?.GetValue<int>() ?? 100,
            ["state-cmd"] = new JsonArray(),
            [SourceKey] = game.Source,
            [LibraryKey] = game.Library,
            [TemplateKey] = Template,
        };
        if (UndoCommand(closeScript, game) is string undo)
            app["prep-cmd"] = new JsonArray(new JsonObject { ["do"] = "", ["undo"] = undo, ["elevated"] = false });
        return app;
    }
}

/// <summary>
/// Ends the stream when a Steam game started from our catalog exits. Apollo cannot see that by
/// itself: it only launched Steam's URL handler, and the game is Steam's child.
/// </summary>
public sealed class SteamExitWatch
{
    string? _app;
    int _gameId;
    bool _seenRunning;
    int _quietPolls;

    /// <summary>Called every poll. Returns true once, when the stream should be ended.</summary>
    public bool ShouldEnd(ApolloStatus status, int runningAppId, IReadOnlyDictionary<string, int> managedByName)
    {
        var name = status.App?.Name;
        if (name != _app)
        {
            _app = name;
            _seenRunning = false;
            _quietPolls = 0;
            _gameId = name != null && managedByName.TryGetValue(name, out var id) ? id : 0;
        }
        if (_gameId == 0) return false;

        if (runningAppId == _gameId)
        {
            _seenRunning = true;
            _quietPolls = 0;
            return false;
        }
        // Wait for Steam to report nothing running for a few polls: a game restarting itself
        // (launcher, then the real executable) drops to 0 for a moment.
        if (!_seenRunning || runningAppId != 0) return false;
        if (++_quietPolls < 4) return false;
        _gameId = 0; // fire once
        return true;
    }
}
