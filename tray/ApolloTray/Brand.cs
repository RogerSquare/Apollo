using System;
using System.IO;
using Microsoft.Win32;

namespace ApolloTray;

/// <summary>
/// The product's names as the tray uses them, in one place. The host's own list is
/// cmake/prep/branding.cmake: keep the two in step. The namespace, the class names and this
/// folder keep the name the tray began under; nobody installing it sees those.
/// </summary>
static class Brand
{
    /// <summary>As read: windows, tooltips, the menu.</summary>
    public const string Name = "Pythia Host";
    /// <summary>As one word: the program's file name, window classes, kernel objects.</summary>
    public const string Token = "PythiaHostTray";
    /// <summary>Under %LOCALAPPDATA% (the tray's own files) and %ProgramData% (the host's token).</summary>
    public const string DataFolder = "Pythia Host";
    public const string LogName = "pythia-host-tray.log";
    public const string SettingsKey = @"Software\Pythia Host";
    public const string RunValue = "Pythia Host";
    public const string HostExe = "PythiaHost.exe";

    /// <summary>
    /// Where the host is installed. The installer puts the tray in a folder of the host's own,
    /// so it is the folder above this program; a tray run from anywhere else assumes the usual place.
    /// </summary>
    public static string InstallFolder
    {
        get
        {
            var above = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            return File.Exists(Path.Combine(above, HostExe)) ? above : @"C:\Program Files\Pythia Host";
        }
    }

    // What a set-up from before the rename used. Read to carry it over, never written.
    public const string LegacyDataFolder = "ApolloTray";
    public const string LegacySettingsKey = @"Software\ApolloTray";
    public const string LegacyRunValue = "ApolloTray";
    public const string LegacyTokenFolder = "ApolloFork";

    static string Local(string folder) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folder);

    /// <summary>
    /// Carries the tray's own things over from a set-up made before the rename, once: the stored
    /// Steam key and library list, the record touch mode needs to undo itself after a crash, and
    /// the settings. Each only when the new place does not have it yet. Nothing old is deleted
    /// except the autostart entry, which would otherwise start the old program beside this one.
    /// Returns what it did, for the log (the log's own folder is among what this sets up).
    /// </summary>
    public static string AdoptLegacy()
    {
        var done = new System.Collections.Generic.List<string>();
        try
        {
            var from = Local(LegacyDataFolder);
            var to = Local(DataFolder);
            if (Directory.Exists(from))
            {
                Directory.CreateDirectory(to);
                foreach (var name in new[] { "steam-web-key.bin", "steam-owned.json", "touch-restore.json" })
                {
                    var source = Path.Combine(from, name);
                    var target = Path.Combine(to, name);
                    if (File.Exists(source) && !File.Exists(target))
                    {
                        File.Copy(source, target);
                        done.Add(name);
                    }
                }
            }

            using (var old = Registry.CurrentUser.OpenSubKey(LegacySettingsKey))
            {
                if (old != null && Registry.CurrentUser.OpenSubKey(SettingsKey) == null)
                {
                    using var fresh = Registry.CurrentUser.CreateSubKey(SettingsKey);
                    foreach (var value in old.GetValueNames())
                        fresh.SetValue(value, old.GetValue(value)!, old.GetValueKind(value));
                    done.Add("settings");
                }
            }

            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (run?.GetValue(LegacyRunValue) != null)
            {
                run.DeleteValue(LegacyRunValue, throwOnMissingValue: false);
                done.Add("old autostart entry removed");
            }
        }
        catch (Exception e)
        {
            done.Add($"stopped early: {e.Message}");
        }
        return done.Count == 0 ? "" : string.Join(", ", done);
    }
}
