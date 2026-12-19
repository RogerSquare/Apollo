using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ApolloTray;

/// <summary>
/// Works out what to tell Apollo about the Steam game behind the running app: "starting" until
/// the game is up, "running" while it is, "ended" once it has gone. Apollo cannot see this for a
/// game started through Steam, and the streaming device asks Apollo for it so it can keep the
/// desktop out of sight whenever the game is not what is on screen.
///
/// A game that drops out after running goes back to "starting" at once, and to "ended" only when
/// it has stayed away for <see cref="GoneForGood"/>: a game restarting itself (launcher, then the
/// real program) is away for a moment, and the desktop shows in between either way.
///
/// "Running" means Steam reports the game as its running game and either the window in front
/// belongs to a program in the game's install folder, or Steam has reported it for
/// <see cref="GiveUpWaitingForWindow"/> (a game whose window cannot be attributed, such as one
/// started through a second launcher, must not hold the cover up for good).
/// </summary>
public sealed class GameStateReporter
{
    public static readonly TimeSpan GiveUpWaitingForWindow = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan GoneForGood = TimeSpan.FromSeconds(6);

    string? _app;
    int _gameId;
    string? _installDir;
    DateTime? _steamRunningSince;
    bool _wasRunning;
    DateTime? _goneSince;

    /// <summary>The running app is a game we report on, so it is worth checking often.</summary>
    public bool Watching => _gameId != 0;

    /// <summary>
    /// The state Apollo should hold for the running app, or null when there is nothing to report
    /// (no app, an app we do not manage, or an Apollo without the feature).
    /// </summary>
    /// <param name="foregroundExe">Full path of the program whose window is in front, or null.</param>
    /// <param name="installDirOf">Install folder of a Steam game by app id, or null when unknown.</param>
    public string? Desired(ApolloStatus status, int runningAppId, IReadOnlyDictionary<string, int> managedByName,
        Func<int, string?> installDirOf, string? foregroundExe, DateTime now)
    {
        var name = status.App?.Name;
        if (name != _app)
        {
            _app = name;
            _gameId = name != null && managedByName.TryGetValue(name, out var id) ? id : 0;
            _installDir = _gameId != 0 ? installDirOf(_gameId) : null;
            _steamRunningSince = null;
            _wasRunning = false;
            _goneSince = null;
        }
        if (_gameId == 0 || status.App?.GameState == null) return null;

        if (runningAppId == _gameId)
        {
            _goneSince = null;
            _steamRunningSince ??= now;
            if (_wasRunning || InFront(foregroundExe) || now - _steamRunningSince >= GiveUpWaitingForWindow)
                _wasRunning = true;
            return _wasRunning ? "running" : "starting";
        }

        _steamRunningSince = null;
        if (!_wasRunning) return "starting";
        _goneSince ??= now;
        return now - _goneSince >= GoneForGood ? "ended" : "starting";
    }

    bool InFront(string? foregroundExe) =>
        _installDir != null && foregroundExe != null &&
        foregroundExe.StartsWith(_installDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Install folders of the installed Steam games, by app id.</summary>
    public static Dictionary<int, string> InstallDirs()
    {
        var steam = SteamLibrary.SteamPath();
        if (steam == null) return new Dictionary<int, string>();
        return SteamLibrary.Scan(steam).ToDictionary(g => g.AppId, g => Path.Combine(g.Library, "steamapps", "common", g.InstallDir));
    }
}
