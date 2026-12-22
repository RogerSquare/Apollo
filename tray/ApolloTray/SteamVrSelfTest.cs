using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ApolloTray;

/// <summary>
/// Checks the reading of SteamVR's list and of the store's answers against made-up input, and the
/// keeping of answers in a folder of its own. Asks nothing of Steam and touches nothing the tray uses.
/// </summary>
public static class SteamVrSelfTest
{
    /// <summary>Writes one line per check to <paramref name="file"/>. Returns how many failed.</summary>
    public static int Run(string file)
    {
        var lines = new List<string>();
        var failed = 0;
        void Check(string what, bool ok)
        {
            if (!ok) failed++;
            lines.Add($"{(ok ? "ok  " : "FAIL")} {what}");
        }

        // SteamVR's own list
        var list = SteamVr.ParseList("""
            {"applications":[
              {"app_key":"steam.app.620980","launch_type":"url","url":"steam://launch/620980/VR"},
              {"app_key":"steam.app.418650"},
              {"app_key":"steam.overlay.250820"},
              {"app_key":"steam.app.notanumber"},
              {"launch_type":"url"},
              "not an entry"
            ],"source":"builtin"}
            """);
        Check("SteamVR's list: the two games, nothing else", list.SetEquals(new[] { 620980, 418650 }));
        Check("SteamVR's list: no applications", SteamVr.ParseList("{}").Count == 0);
        Check("SteamVR's list: not JSON", SteamVr.ParseList("half a fi").Count == 0);

        // The store's answer
        var store = SteamVr.ParseStore("""
            {"response":{"store_items":[
              {"appid":620980,"success":1,"platforms":{"windows":true,"vr_support":{"vrhmd":true,"vrhmd_only":true}}},
              {"appid":275850,"success":1,"platforms":{"windows":true,"vr_support":{"vrhmd":true,"show_optional_vr_mode_notice":true}}},
              {"appid":220,"success":1,"platforms":{"windows":true,"vr_support":{}}},
              {"appid":999,"success":1,"platforms":{"vr_support":{"vrhmd":true}}},
              {"appid":570,"success":1}
            ]}}
            """, new[] { 620980, 275850, 220, 570, 12345 });
        Check("store: only in a headset", store[620980] == VrKind.Only);
        Check("store: also on a screen", store[275850] == VrKind.Supported);
        Check("store: not VR", store[220] == VrKind.No && store[570] == VrKind.No);
        Check("store: a game it did not list counts as not VR", store[12345] == VrKind.No);
        Check("store: a game that was not asked about is left out", !store.ContainsKey(999));
        Check("store: an empty answer", SteamVr.ParseStore("{\"response\":{}}", new[] { 7 })[7] == VrKind.No);

        // Putting the two together
        var among = SteamVr.Among(new[] { 620980, 275850, 220, 418650, 518580 },
            new Dictionary<int, VrKind> { [620980] = VrKind.Only, [275850] = VrKind.Supported, [220] = VrKind.No, [518580] = VrKind.No },
            new HashSet<int> { 418650, 518580 });
        Check("together: the store's answers stand", among[620980] == VrKind.Only && among[275850] == VrKind.Supported && !among.ContainsKey(220));
        Check("together: listed by SteamVR, not answered for yet, plays both ways", among[418650] == VrKind.Supported);
        Check("together: listed by SteamVR beats a store 'no'", among[518580] == VrKind.Supported);

        // What devices are sent
        var sent = System.Text.Json.JsonSerializer.Serialize(ApolloApi.VrFor(among));
        Check($"sent: two lists in order ({sent})", sent == "{\"only\":[620980],\"supported\":[275850,418650,518580]}");

        // Answers kept, in a folder of their own
        var before = SteamVr.Dir;
        var folder = Path.Combine(Path.GetTempPath(), "pythia-vr-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            SteamVr.Dir = folder;
            Check("kept: nothing yet", SteamVr.Stored().Kinds.Count == 0 && SteamVr.Stored().Since == default);
            Check("kept: nothing to ask about asks nothing", SteamVr.RefreshAsync(Array.Empty<int>()).GetAwaiter().GetResult() == (0, null));
        }
        finally
        {
            SteamVr.Dir = before;
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { }
        }

        // The graphics card
        Check("card: RTX 5090", VrPc.IsEnough("NVIDIA GeForce RTX 5090"));
        Check("card: RTX 4070 SUPER", VrPc.IsEnough("NVIDIA GeForce RTX 4070 SUPER"));
        Check("card: RTX 6000 Ada", VrPc.IsEnough("NVIDIA RTX 6000 Ada Generation"));
        Check("card: RTX 3080 is too old", !VrPc.IsEnough("NVIDIA GeForce RTX 3080"));
        Check("card: not NVIDIA", !VrPc.IsEnough("AMD Radeon RX 7900 XTX") && !VrPc.IsEnough("Intel(R) Arc(TM) A770"));
        Check("card: a virtual display is not a card", !VrPc.IsEnough("SudoMaker Virtual Display Adapter"));
        Check("driver: 32.0.16.2147 is 621.47", VrPc.NvidiaVersion("32.0.16.2147") == new Version(621, 47));
        Check("driver: 32.0.15.7342 is 573.42", VrPc.NvidiaVersion("32.0.15.7342") == new Version(573, 42));
        Check("driver: too short to read", VrPc.NvidiaVersion("1.2") == null);

        // SteamVR's files for a session: copied, changed, put back as they were
        var steam = Path.Combine(Path.GetTempPath(), "pythia-vr-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = Path.Combine(steam, "config");
            Directory.CreateDirectory(config);
            var pathsFile = Path.Combine(steam, "openvrpaths.vrpath");
            string Json(string path) => path.Replace("\\", "\\\\");
            var pathsBefore = "{\n\t\"config\" : [ \"" + Json(config) + "\" ],\n\t\"external_drivers\" : [ \"C:\\\\Other VR\\\\driver\" ],\n\t\"jsonid\" : \"vrpathreg\",\n\t\"runtime\" : [ \"C:\\\\SteamVR\" ],\n\t\"version\" : 1\n}\n";
            var settingsBefore = "{ \"steamvr\" : { \"lastVersionNotice\" : \"2.9\" } }";
            var roomBefore = "{\"jsonid\":\"chaperone_info\",\"universes\":[{\"universeID\":\"2\",\"play_area\":[3,2]}],\"version\":5}";
            File.WriteAllText(pathsFile, pathsBefore);
            File.WriteAllText(Path.Combine(config, "steamvr.vrsettings"), settingsBefore);
            File.WriteAllText(Path.Combine(config, "chaperone_info.vrchap"), roomBefore);
            var files = new VrSteamFiles(pathsFile, Path.Combine(steam, "keep"));

            Check("files: SteamVR is known, with the other software's driver", files.Known && files.ExtraDrivers().SequenceEqual(new[] { @"C:\Other VR\driver" }) && files.Runtime == @"C:\SteamVR");
            Check("files: nothing to put back before a copy", !files.HasCopy && files.PutBack().Count == 0);
            files.TakeCopy();
            files.UseOnly(@"D:\Kit\driver\");
            files.SetRoom();
            File.WriteAllText(Path.Combine(config, "steamvr.vrsettings"), "{ \"written\" : \"by SteamVR while ours ran\" }");
            Check("files: ours is the only extra driver", files.ExtraDrivers().SequenceEqual(new[] { @"D:\Kit\driver" }));
            var room = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(config, "chaperone_info.vrchap")))!["universes"]!.AsArray();
            Check("files: our room is added beside the other one", room.Count == 2 && room[0]!["universeID"]!.GetValue<string>() == "2"
                && room[1]!["universeID"]!.GetValue<string>() == VrSteamFiles.Universe && room[1]!["collision_bounds"]!.AsArray().Count == 4);
            files.SetRoom();
            Check("files: a room that is there is left alone", System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(config, "chaperone_info.vrchap")))!["universes"]!.AsArray().Count == 2);
            // A second copy must not take the changed files as the ones to go back to.
            files.TakeCopy();
            Check("files: put back, nothing wrong", files.HasCopy && files.PutBack().Count == 0 && !files.HasCopy);
            Check("files: byte for byte as before", File.ReadAllText(pathsFile) == pathsBefore
                && File.ReadAllText(Path.Combine(config, "steamvr.vrsettings")) == settingsBefore
                && File.ReadAllText(Path.Combine(config, "chaperone_info.vrchap")) == roomBefore);

            // A PC whose SteamVR never wrote a room: ours is made for the session and removed after it.
            File.Delete(Path.Combine(config, "chaperone_info.vrchap"));
            files.TakeCopy();
            files.SetRoom();
            Check("files: a room is made where there was none", File.Exists(Path.Combine(config, "chaperone_info.vrchap")));
            Check("files: and removed again", files.PutBack().Count == 0 && !File.Exists(Path.Combine(config, "chaperone_info.vrchap")));

            Check("files: SteamVR never started", !new VrSteamFiles(Path.Combine(steam, "absent.vrpath"), Path.Combine(steam, "keep2")).Known);
            Check("files: SteamVR's programs are known by name", VrSteamFiles.IsOpen(new[] { "explorer.exe", "VRServer.exe" }) && !VrSteamFiles.IsOpen(new[] { "steam.exe", "vrchat.exe" }));

            // The kit
            var kit = new VrKit(Path.Combine(steam, "kit"));
            Check("kit: an empty folder has nothing", kit.Missing().SequenceEqual(new[] { "endpoint", "cloudxr", "driver" }) && !kit.Whole);
            Check("kit: no folder set", new VrKit("").Missing().Count == 3);
            foreach (var part in new[] { @"endpoint\PythiaVrEndpoint.exe", @"endpoint\NvStreamManagerClient.dll", @"endpoint\Server\NvStreamManager.exe", @"driver\driver.vrdrivermanifest" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(kit.Folder, part))!);
                File.WriteAllText(Path.Combine(kit.Folder, part), "");
            }
            Check("kit: the driver's own file is still wanted", kit.Missing().SequenceEqual(new[] { "driver" }));
            Directory.CreateDirectory(Path.Combine(kit.Driver, "bin", "win64"));
            File.WriteAllText(Path.Combine(kit.Driver, "bin", "win64", "driver_cloudxr.dll"), "");
            Check("kit: whole", kit.Whole);
        }
        finally
        {
            try { if (Directory.Exists(steam)) Directory.Delete(steam, true); } catch (IOException) { }
        }

        // The address a headset is sent to
        var addresses = new[] { new VrAddress("10.0.0.250", "Wi-Fi", true), new VrAddress("172.24.80.1", "vEthernet", false) };
        Check("address: the one asked for, while the PC has it", VrAddress.Choose("172.24.80.1", addresses) == "172.24.80.1");
        Check("address: one the PC no longer has falls back to the likeliest", VrAddress.Choose("192.168.1.9", addresses) == "10.0.0.250");
        Check("address: none asked for", VrAddress.Choose("", addresses) == "10.0.0.250" && VrAddress.Choose(null, addresses) == "10.0.0.250");
        Check("address: a PC with none", VrAddress.Choose("10.0.0.250", Array.Empty<VrAddress>()) == null);
        Check("address: this PC's own never include a link-local one", VrAddress.All().All(a => !a.Ip.StartsWith("169.254.")));

        // What devices are told about readiness
        var facts = SteamVr.Facts(null, Array.Empty<SteamGame>(), new Dictionary<int, VrKind>(), kitWhole: true);
        Check("ready: never without Steam", !facts.Ready);

        lines.Add(failed == 0 ? "all passed" : $"{failed} failed");
        File.WriteAllLines(file, lines);
        return failed;
    }
}
