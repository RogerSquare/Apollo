using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ApolloTray;

/// <summary>
/// Testing aid behind the hidden --scan-steam / --plan-steam switches: writes what the Steam
/// catalog sees, and what it would change in Apollo, to steam-report.json next to the log.
/// It never writes to Apollo.
/// </summary>
static class SteamReport
{
    public static readonly string FilePath = Path.Combine(Log.Dir, "steam-report.json");

    public static async Task RunAsync(bool withPlan)
    {
        var report = new JsonObject { ["generated"] = DateTime.Now.ToString("s") };
        try
        {
            var steam = SteamLibrary.SteamPath();
            report["steamPath"] = steam;
            if (steam != null)
            {
                report["libraries"] = new JsonArray(SteamLibrary.LibraryFolders(steam)
                    .Select(l => (JsonNode)new JsonObject { ["path"] = l, ["present"] = Directory.Exists(Path.Combine(l, "steamapps")) }).ToArray());
                var games = SteamLibrary.Scan(steam);
                report["games"] = new JsonArray(games.Select(g => (JsonNode)new JsonObject
                {
                    ["appId"] = g.AppId,
                    ["name"] = g.Name,
                    ["library"] = g.Library,
                    ["shortcut"] = g.Shortcut != null,
                    ["hasCover"] = (g.Shortcut != null ? SteamLibrary.ShortcutCoverSource(g.Shortcut) : SteamLibrary.CoverSource(steam, g.AppId)) != null,
                }).ToArray());
            }

            if (withPlan)
            {
                using var api = new ApolloApi();
                var plan = await new SteamCatalog().PlanAsync(api, enabled: true);
                report["plan"] = plan == null ? "Apollo not reachable" : new JsonObject
                {
                    ["summary"] = plan.Summary,
                    ["add"] = new JsonArray(plan.Add.Select(a => (JsonNode)a.DeepClone()).ToArray()),
                    ["update"] = new JsonArray(plan.Update.Select(a => (JsonNode)(a["name"]?.GetValue<string>() ?? "")).ToArray()),
                    ["remove"] = new JsonArray(plan.Remove.Select(r => (JsonNode)r.Name).ToArray()),
                    ["skipped"] = new JsonArray(plan.Skipped.Select(s => (JsonNode)s).ToArray()),
                };
            }
        }
        catch (Exception ex)
        {
            report["error"] = $"{ex.GetType().Name}: {ex.Message}";
        }
        Directory.CreateDirectory(Log.Dir);
        File.WriteAllText(FilePath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
