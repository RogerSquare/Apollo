using System;
using System.Collections.Generic;
using System.Linq;

namespace ApolloTray;

/// <summary>One running process, as much as the family needs to know of it.</summary>
public readonly record struct ProcessInfo(uint Pid, uint ParentPid, string? Path, DateTime Started);

/// <summary>
/// Follows a game Steam does not report on: a program the owner added to Steam themselves.
/// Steam's "running app" says nothing useful for those, so the tray watches the processes.
///
/// The family starts with whatever runs from the entry's folder (or, where that folder is shared
/// with unrelated programs, the entry's one program). Anything a member starts joins it, because
/// many such entries are launchers: they start the real game from somewhere else and then exit.
/// The game is running for as long as any member is alive.
/// </summary>
public sealed class GameFamily
{
    // pid -> when that process started. The start time tells a member from a later, unrelated
    // process that was handed the same id.
    Dictionary<uint, DateTime> _members = new();

    public GameFamily(string scope) { Scope = scope; }

    /// <summary>A folder, or one program's full path.</summary>
    public string Scope { get; }

    /// <summary>The ids of the members alive at the last look.</summary>
    public IReadOnlyCollection<uint> Members => _members.Keys;

    /// <summary>The same members with when each started, for closing them without mistaking another process for one.</summary>
    public IReadOnlyDictionary<uint, DateTime> MembersWithStart => _members;

    /// <summary>Takes a look at what is running. Returns whether any of the family is alive.</summary>
    public bool Refresh(IReadOnlyList<ProcessInfo> running)
    {
        var alive = new Dictionary<uint, DateTime>();
        foreach (var p in running)
        {
            var known = _members.TryGetValue(p.Pid, out var started) && started == p.Started;
            if (known || InScope(p.Path)) alive[p.Pid] = p.Started;
        }

        // Children of members, including of members that have exited since the last look: a child
        // keeps its parent's id after the parent is gone. A child is never older than its parent.
        var parents = new Dictionary<uint, DateTime>(_members);
        foreach (var (pid, started) in alive) parents[pid] = started;
        bool grew;
        do
        {
            grew = false;
            foreach (var p in running)
            {
                if (alive.ContainsKey(p.Pid)) continue;
                if (!parents.TryGetValue(p.ParentPid, out var parentStarted) || p.Started < parentStarted) continue;
                alive[p.Pid] = p.Started;
                parents[p.Pid] = p.Started;
                grew = true;
            }
        } while (grew);

        _members = alive;
        return alive.Count > 0;
    }

    bool InScope(string? path)
    {
        if (path == null) return false;
        if (path.Equals(Scope, StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWith(Scope.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
