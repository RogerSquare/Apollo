using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ApolloTray;

/// <summary>
/// SteamVR's own files for the signed-in user, for the length of one of our VR sessions.
///
/// SteamVR loads every headset driver it is told about, and two headsets in one SteamVR do not
/// work. Other VR software (KRVR, ALVR, Virtual Desktop) registers its driver in the same list and
/// must find it there again afterwards. So a session takes a copy of the files it is about to
/// change, changes them, and puts the copy back when it ends: byte for byte, checked.
///
/// Three files: the list of drivers (openvrpaths.vrpath), SteamVR's settings (steamvr.vrsettings,
/// which SteamVR itself rewrites while it runs with our driver) and the room (chaperone_info.vrchap).
/// The copy is taken once and never overwritten: while it exists it is the state to go back to,
/// also after a crash.
/// </summary>
public sealed class VrSteamFiles
{
    /// <summary>The tracking universe of the CloudXR driver: the name SteamVR keeps its room under.</summary>
    public const string Universe = "18978049406294098";

    static readonly string[] Programs = { "vrserver", "vrmonitor", "vrcompositor", "vrdashboard", "vrwebhelper", "vrstartup", "steamvr_room_setup" };

    readonly string _pathsFile;
    readonly string _keep;

    /// <param name="pathsFile">Where SteamVR keeps its list of places. Given only by tests.</param>
    /// <param name="keep">Where the copy to go back to is kept. Given only by tests.</param>
    public VrSteamFiles(string? pathsFile = null, string? keep = null)
    {
        _pathsFile = pathsFile ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");
        _keep = keep ?? Path.Combine(Log.Dir, "vr-before");
    }

    /// <summary>Whether SteamVR has ever run for this user: without its list there is nothing to work with.</summary>
    public bool Known => File.Exists(_pathsFile);

    JsonObject Paths() => JsonNode.Parse(File.ReadAllText(_pathsFile))!.AsObject();

    static string? First(JsonObject paths, string key) =>
        paths[key] is JsonArray { Count: > 0 } list ? list[0]?.GetValue<string>() : null;

    /// <summary>The folder SteamVR is installed in.</summary>
    public string? Runtime => Known ? First(Paths(), "runtime") : null;

    string? ConfigDir => Known ? First(Paths(), "config") : null;

    /// <summary>The headset drivers SteamVR is told to load besides its own.</summary>
    public IReadOnlyList<string> ExtraDrivers()
    {
        if (!Known || Paths()["external_drivers"] is not JsonArray list) return Array.Empty<string>();
        return list.Select(d => d?.GetValue<string>()).Where(d => !string.IsNullOrEmpty(d)).Select(d => d!.TrimEnd('\\')).ToList();
    }

    /// <summary>The files a session changes, by the name each is kept under.</summary>
    IEnumerable<(string Name, string File)> Changed()
    {
        yield return ("openvrpaths.vrpath", _pathsFile);
        if (ConfigDir is string config)
        {
            yield return ("steamvr.vrsettings", Path.Combine(config, "steamvr.vrsettings"));
            yield return ("chaperone_info.vrchap", Path.Combine(config, "chaperone_info.vrchap"));
        }
    }

    /// <summary>Whether a copy is waiting to be put back: a session is running, or one ended badly.</summary>
    public bool HasCopy => File.Exists(Path.Combine(_keep, "kept.json"));

    /// <summary>Whether any of SteamVR's programs is among these process names.</summary>
    public static bool IsOpen(IEnumerable<string> runningNames) =>
        runningNames.Any(n => Programs.Contains(Path.GetFileNameWithoutExtension(n), StringComparer.OrdinalIgnoreCase));

    /// <summary>The names of SteamVR's programs, for closing them.</summary>
    public static IReadOnlyList<string> ProgramNames => Programs;

    /// <summary>
    /// Takes the copy, unless one is already there. SteamVR has to be closed: it writes these
    /// files when it exits, and a copy taken while it runs would not be what it leaves behind.
    /// </summary>
    public void TakeCopy()
    {
        if (HasCopy) return;
        if (!Known) throw new InvalidOperationException("SteamVR has never been started on this PC for this user.");
        Directory.CreateDirectory(_keep);
        var kept = new JsonObject();
        foreach (var (name, file) in Changed())
        {
            var there = File.Exists(file);
            kept[name] = there;
            if (there) File.Copy(file, Path.Combine(_keep, name), overwrite: true);
        }
        // Written last: only a complete copy counts as one.
        File.WriteAllText(Path.Combine(_keep, "kept.json"), kept.ToJsonString());
    }

    /// <summary>Makes ours the only extra driver SteamVR loads.</summary>
    public void UseOnly(string driver)
    {
        var paths = Paths();
        paths["external_drivers"] = new JsonArray(JsonValue.Create(driver.TrimEnd('\\')));
        File.WriteAllText(_pathsFile, paths.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Gives SteamVR a room for our driver, so it does not open Room Setup over the game. The
    /// driver's positions already have the floor at zero and the wearer at the middle (the headset
    /// knows where the floor is), so the room is that. A room that is already there for our driver
    /// is left as it is: someone may have set it up to their liking.
    /// </summary>
    public void SetRoom()
    {
        if (ConfigDir is not string config) return;
        var file = Path.Combine(config, "chaperone_info.vrchap");
        JsonObject room;
        try
        {
            room = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))!.AsObject() : new JsonObject();
        }
        catch (JsonException)
        {
            room = new JsonObject();
        }
        room["jsonid"] ??= "chaperone_info";
        room["version"] ??= 5;
        if (room["universes"] is not JsonArray universes)
        {
            universes = new JsonArray();
            room["universes"] = universes;
        }
        if (universes.Any(u => u?["universeID"]?.GetValue<string>() == Universe)) return;

        // The numbers of the room that was tried and found good with a Vision Pro: the floor where
        // the headset says it is, a seated head 1.6 m above it, and the bounds SteamVR draws kept small.
        const double half = 0.5, height = 2.43;
        JsonArray Corner(double x, double y, double z) => new(x, y, z);
        JsonArray Wall(double x1, double z1, double x2, double z2) =>
            new(Corner(x1, 0, z1), Corner(x1, height, z1), Corner(x2, height, z2), Corner(x2, 0, z2));
        universes.Add(new JsonObject
        {
            ["collision_bounds"] = new JsonArray(
                Wall(-half, -half, -half, half), Wall(-half, half, half, half),
                Wall(half, half, half, -half), Wall(half, -half, -half, -half)),
            ["play_area"] = new JsonArray(2, 2),
            ["seated"] = new JsonObject { ["translation"] = new JsonArray(0, -1.6, 0), ["yaw"] = 0 },
            ["standing"] = new JsonObject { ["translation"] = new JsonArray(0, 0, 0), ["yaw"] = 0 },
            ["time"] = DateTime.Now.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture),
            ["universeID"] = Universe,
        });
        File.WriteAllText(file, room.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Puts the copy back and forgets it. A file that was not there when the copy was taken is
    /// removed again. Returns what does not match the copy afterwards (nothing, when all is well).
    /// </summary>
    public IReadOnlyList<string> PutBack()
    {
        if (!HasCopy) return Array.Empty<string>();
        var kept = JsonNode.Parse(File.ReadAllText(Path.Combine(_keep, "kept.json")))!.AsObject();
        var wrong = new List<string>();
        // The list of places first: where the other two files are is written in it.
        var restoredPaths = Path.Combine(_keep, "openvrpaths.vrpath");
        if (File.Exists(restoredPaths)) File.Copy(restoredPaths, _pathsFile, overwrite: true);
        foreach (var (name, file) in Changed())
        {
            var copy = Path.Combine(_keep, name);
            var wasThere = kept[name]?.GetValue<bool>() ?? File.Exists(copy);
            try
            {
                if (wasThere)
                {
                    File.Copy(copy, file, overwrite: true);
                    if (!Same(copy, file)) wrong.Add(name);
                }
                else if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                wrong.Add(name + " (" + ex.Message + ")");
            }
        }
        if (wrong.Count == 0) Directory.Delete(_keep, recursive: true);
        return wrong;
    }

    static bool Same(string a, string b)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(File.ReadAllBytes(a)).AsSpan().SequenceEqual(sha.ComputeHash(File.ReadAllBytes(b)));
    }
}
