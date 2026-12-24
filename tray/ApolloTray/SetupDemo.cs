using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ApolloTray;

/// <summary>
/// A setup backend that answers from what it is given, so the window can be drawn and put
/// through its steps with no host, no Steam account and no headset. Used by the two hidden
/// modes below and by nothing a person installing the product reaches.
/// </summary>
public sealed class DemoSetupBackend : ISetupBackend
{
    public HostAnswer Host = HostAnswer.Offline;
    public PcReport Report = new(Array.Empty<CheckRow>(), null);
    public SteamFacts SteamNow = SteamFacts.None;
    public PolicyFacts? Policy = new("stock", false);
    public bool DeskAudio;
    public bool StartsWithWindowsNow = true;
    public bool SaveWorks = true;
    /// <summary>What a key check answers, and what Steam looks like afterwards when it passes.</summary>
    public KeyResult KeyAnswer = new(true, "");
    public SteamFacts? SteamAfterKey;
    /// <summary>Whether a device was waiting when digits were typed, and what the host lists afterwards.</summary>
    public bool PinPassedOn = true;
    public HostAnswer? HostAfterPin;

    public readonly List<string> Calls = new();

    public Task<HostAnswer> HostAsync() => Task.FromResult(Host);
    public Task<PcReport> CheckAsync() { Calls.Add("check"); return Task.FromResult(Report); }
    public Task<SteamFacts> SteamAsync() => Task.FromResult(SteamNow);
    public Task<PolicyFacts?> PolicyAsync() => Task.FromResult(Policy);
    public bool HasDeskAudioControl => DeskAudio;

    public Task<bool> SavePolicyAsync(string? display, bool? muteDesk)
    {
        Calls.Add($"save display={display ?? "-"} mute={muteDesk?.ToString() ?? "-"}");
        if (SaveWorks && Policy != null) Policy = new PolicyFacts(display ?? Policy.Display, muteDesk ?? Policy.MuteDesk);
        return Task.FromResult(SaveWorks);
    }

    public Task<KeyResult> CheckKeyAsync(string typed)
    {
        // Never the key itself: these lines end up in a report.
        Calls.Add($"key ({typed.Trim().Length} characters)");
        if (KeyAnswer.Ok && SteamAfterKey != null) SteamNow = SteamAfterKey;
        return Task.FromResult(KeyAnswer);
    }

    public void RemoveKey()
    {
        Calls.Add("remove key");
        SteamNow = SteamNow with { HasKey = false, Owned = 0, NotInstalled = 0 };
    }

    public Task<bool> PairAsync(string pin)
    {
        Calls.Add($"pin {pin}");
        if (PinPassedOn && HostAfterPin != null) Host = HostAfterPin;
        return Task.FromResult(PinPassedOn);
    }

    public void Open(string address) => Calls.Add($"open {address}");
    public bool StartsWithWindows => StartsWithWindowsNow;
}

/// <summary>Made-up PCs for the pictures and the checks.</summary>
static class SetupScenes
{
    public static HostDevice Vision(bool canPlay = true) => new("11111111-aaaa", "Apple Vision Pro", canPlay);
    public static HostDevice Deck => new("22222222-bbbb", "Steam Deck", false);

    public static HostInfo Info(string encoder = "nvenc", bool hardware = true, bool hevc = true, bool av1 = true, bool hdr = true,
        bool virtualDisplay = true, int waiting = 0, int waitingFor = 0, HostDevice[]? devices = null) =>
        new("GAMING-PC", "0.1.0", "192.168.1.20", encoder, hardware, hevc, av1, hdr, virtualDisplay,
            waiting, waiting > 0 ? "Apple Vision Pro" : "", waitingFor, devices ?? Array.Empty<HostDevice>());

    public static HostAnswer Answer(HostInfo info) => new(true, info);

    public static readonly string[] Nvidia = { "NVIDIA GeForce RTX 4070", "SudoMaker Virtual Display Adapter" };
    public static readonly string[] Laptop = { "Intel(R) Iris(R) Xe Graphics", "NVIDIA GeForce RTX 4060 Laptop GPU", "SudoMaker Virtual Display Adapter" };
    public static readonly string[] Machine = { "Microsoft Hyper-V Video", "SudoMaker Virtual Display Adapter" };

    public static readonly NetworkFacts Wired = new(true, false, 2_500_000_000);
    public static readonly NetworkFacts WiFi = new(true, true, 866_000_000);
    public static readonly SteamFacts Steam23 = new(true, true, 23, false, 0, 0);
    public static readonly SteamFacts Steam23Key = new(true, true, 23, true, 250, 227);

    public static PcReport Good() => PcCheck.Build(Answer(Info()), Nvidia, Wired, Steam23, 26100);
}

/// <summary>
/// --setup-shots &lt;folder&gt;: draws every screen and state of the setup window into PNG files,
/// without showing a window.
/// </summary>
static class SetupShots
{
    public static async Task RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var n = 0;
        async Task Shot(string name, DemoSetupBackend backend, SetupWindow.Page page, Func<SetupWindow, Task>? then = null)
        {
            var window = new SetupWindow(backend, () => { }, page) { ConfirmEvery = TimeSpan.Zero };
            await window.Settled;
            if (then != null) await then(window);
            window.SaveAsPicture(Path.Combine(folder, $"{++n:00}-{name}.png"));
            window.Close();
        }

        var vision = SetupScenes.Vision();
        var paired = SetupScenes.Answer(SetupScenes.Info(devices: new[] { vision }));
        DemoSetupBackend Pc(Action<DemoSetupBackend>? change = null)
        {
            var b = new DemoSetupBackend { Host = SetupScenes.Answer(SetupScenes.Info()), Report = SetupScenes.Good(), SteamNow = SetupScenes.Steam23 };
            change?.Invoke(b);
            return b;
        }

        await Shot("check-ready", Pc(), SetupWindow.Page.Check);
        await Shot("check-notes", Pc(b => b.Report = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("quicksync", hevc: true, av1: false, hdr: false, virtualDisplay: false)),
            SetupScenes.Laptop, SetupScenes.WiFi, SetupScenes.Steam23 with { SignedIn = false }, 19045)), SetupWindow.Page.Check);
        await Shot("check-no-encoder", Pc(b =>
        {
            b.SteamNow = SteamFacts.None;
            b.Report = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("software", hardware: false, hevc: false, av1: false, hdr: false)),
                SetupScenes.Machine, SetupScenes.Wired, SteamFacts.None, 26100);
        }), SetupWindow.Page.Check);
        await Shot("check-service-down", Pc(b => b.Report = PcCheck.Build(HostAnswer.Offline, SetupScenes.Nvidia, SetupScenes.Wired, SetupScenes.Steam23, 26100)), SetupWindow.Page.Check);

        await Shot("play", Pc(), SetupWindow.Page.Play);
        await Shot("play-with-speakers", Pc(b => { b.DeskAudio = true; b.Policy = new("exclusive", true); }), SetupWindow.Page.Play);
        await Shot("play-not-saved", Pc(b => b.SaveWorks = false), SetupWindow.Page.Play, w => w.MainAsync());

        await Shot("games", Pc(), SetupWindow.Page.Games);
        await Shot("games-key-stored", Pc(b => b.SteamNow = SetupScenes.Steam23Key), SetupWindow.Page.Games);
        await Shot("games-key-refused", Pc(b => b.KeyAnswer = new(false, "Steam did not accept that key. Nothing was saved.")), SetupWindow.Page.Games, async w =>
        {
            w.TypeKey(new string('0', 32));
            await w.CheckKeyAsync();
        });
        await Shot("games-not-signed-in", Pc(b => b.SteamNow = new(true, false, 0, false, 0, 0)), SetupWindow.Page.Games);

        await Shot("pair-waiting", Pc(), SetupWindow.Page.Pair);
        await Shot("pair-asking", Pc(b => b.Host = SetupScenes.Answer(SetupScenes.Info(waiting: 1, waitingFor: 4))), SetupWindow.Page.Pair, w =>
        {
            w.TypeDigits("47");
            return Task.CompletedTask;
        });
        await Shot("pair-done", Pc(b => b.HostAfterPin = paired), SetupWindow.Page.Pair, async w =>
        {
            w.TypeDigits("4712");
            await w.PairAsync();
        });
        await Shot("pair-wrong-digits", Pc(), SetupWindow.Page.Pair, async w =>
        {
            w.TypeDigits("4712");
            await w.PairAsync();
        });
        await Shot("pair-nobody-asking", Pc(b => b.PinPassedOn = false), SetupWindow.Page.Pair, async w =>
        {
            w.TypeDigits("4712");
            await w.PairAsync();
        });
        await Shot("pair-others-already", Pc(b => b.Host = SetupScenes.Answer(SetupScenes.Info(devices: new[] { vision, SetupScenes.Deck }))), SetupWindow.Page.Pair);

        await Shot("ready", Pc(b => { b.Host = paired; b.SteamNow = SetupScenes.Steam23Key; b.Policy = new("exclusive", false); }), SetupWindow.Page.Ready);
        await Shot("ready-nothing-yet", Pc(b => { b.SteamNow = SteamFacts.None; b.Policy = new("primary", false); b.StartsWithWindowsNow = false; }), SetupWindow.Page.Ready);

        // The popup by the clock, on a PC where the desk audio setting does something and on one
        // where it does not (most PCs: the tile is left out).
        foreach (var (name, deskSound) in new[] { ("popup-with-desk-audio", true), ("popup-without-desk-audio", false) })
        {
            var popup = new FlyoutWindow(new ApolloApi(), deskSound);
            popup.SetStatus(new ApolloStatus(true, null, null, "exclusive", true, 0));
            popup.SaveAsPicture(Path.Combine(folder, $"{++n:00}-{name}.png"));
            popup.Close();
        }
    }
}

/// <summary>
/// --setup-selftest &lt;file&gt;: puts the window through its steps against made-up PCs and writes
/// what held and what did not. The tray has no test project; this is where its setup is checked.
/// </summary>
static class SetupSelfTest
{
    public static async Task<int> RunAsync(string file)
    {
        var lines = new List<string>();
        var failed = 0;
        void Check(string what, bool held, string? saw = null)
        {
            if (!held) failed++;
            lines.Add($"{(held ? "ok  " : "FAIL")} {what}{(held || saw == null ? "" : $"   (saw: {saw})")}");
        }
        async Task<SetupWindow> Open(DemoSetupBackend backend, SetupWindow.Page page = SetupWindow.Page.Check)
        {
            var window = new SetupWindow(backend, () => backend.Calls.Add("changed"), page) { ConfirmEvery = TimeSpan.Zero };
            await window.Settled;
            return window;
        }
        DemoSetupBackend Pc() => new() { Host = SetupScenes.Answer(SetupScenes.Info()), Report = SetupScenes.Good(), SteamNow = SetupScenes.Steam23 };

        try
        {
            // ---- the desk audio setting, only where something acts on it -----------------------
            var told = System.Text.Json.JsonSerializer.Serialize(ApolloApi.SetupFor(SetupScenes.Steam23, VrFacts.None, false));
            Check("devices are told when the desk sound setting does nothing here", told.Contains("\"desk\":{\"sound\":false}"), told);
            told = System.Text.Json.JsonSerializer.Serialize(ApolloApi.SetupFor(SetupScenes.Steam23, VrFacts.None, true));
            Check("devices are told when it does", told.Contains("\"desk\":{\"sound\":true}"), told);
            var popup = new FlyoutWindow(new ApolloApi(), false);
            Check("popup: no desk audio tile where nothing acts on it", popup.TilesShown() == "Desk monitor, Touch mode", popup.TilesShown());
            popup.Close();
            popup = new FlyoutWindow(new ApolloApi(), true);
            Check("popup: the desk audio tile where something does", popup.TilesShown() == "Desk monitor, Desk audio, Touch mode", popup.TilesShown());
            popup.Close();

            // ---- what the check says --------------------------------------------------------
            var good = SetupScenes.Good();
            Check("a PC with a hardware encoder may go on", good.Stop == null);
            Check("its card is named with what it can send", good.Rows[0].Detail == "NVIDIA GeForce RTX 4070 · can send HEVC and AV1, with HDR", good.Rows[0].Detail);
            Check("wired at 2.5 Gbps reads as such", good.Rows[1].Detail == "Wired, 2.5 Gbps", good.Rows[1].Detail);

            var software = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("software", hardware: false, hevc: false, av1: false, hdr: false)),
                SetupScenes.Machine, SetupScenes.Wired, SteamFacts.None, 26100);
            Check("the software encoder stops setup", software.Stop != null && software.Rows[0].State == CheckState.Problem);
            var none = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("", hardware: false, hevc: false, av1: false, hdr: false)),
                Array.Empty<string>(), SetupScenes.Wired, SteamFacts.None, 26100);
            Check("no encoder at all stops setup", none.Stop != null);
            Check("no Steam is a note, not a stop", software.Rows.Single(r => r.Title == "Steam").State == CheckState.Note);

            var down = PcCheck.Build(HostAnswer.Offline, SetupScenes.Nvidia, SetupScenes.Wired, SetupScenes.Steam23, 26100);
            Check("a service that is not running stops setup and says so first", down.Stop != null && down.Rows[0].Title == "Streaming service");
            Check("with the service down the card is not judged", down.Rows.Single(r => r.Title == "Graphics card").State == CheckState.Note);

            var older = PcCheck.Build(new HostAnswer(true, null), SetupScenes.Nvidia, SetupScenes.Wired, SetupScenes.Steam23, 26100);
            Check("a host that cannot say what it encodes does not stop setup", older.Stop == null);

            var laptop = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("nvenc")), SetupScenes.Laptop, SetupScenes.WiFi, SetupScenes.Steam23, 22631);
            Check("a laptop with two chips names the one that encodes", laptop.Rows[0].Detail.StartsWith("NVIDIA GeForce RTX 4060 Laptop GPU"), laptop.Rows[0].Detail);
            Check("Wi-Fi is a note", laptop.Rows[1].State == CheckState.Note && laptop.Stop == null);
            var h264 = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info("quicksync", hevc: false, av1: false, hdr: false)), SetupScenes.Laptop, SetupScenes.Wired, SetupScenes.Steam23, 19045);
            Check("H.264 only is a note naming the Intel chip", h264.Rows[0].State == CheckState.Note && h264.Rows[0].Detail.StartsWith("Intel"), h264.Rows[0].Detail);
            Check("Windows 10 is named by its build", h264.Rows.Last().Detail.StartsWith("Version 10"), h264.Rows.Last().Detail);
            var noDriver = PcCheck.Build(SetupScenes.Answer(SetupScenes.Info(virtualDisplay: false)), SetupScenes.Nvidia, SetupScenes.Wired, SetupScenes.Steam23, 26100);
            Check("a missing virtual screen driver is a note", noDriver.Stop == null && noDriver.Rows.Last().State == CheckState.Note);
            Check("100 Mbps wired is a note", PcCheck.Build(SetupScenes.Answer(SetupScenes.Info()), SetupScenes.Nvidia, new(true, false, 100_000_000), SetupScenes.Steam23, 26100).Rows[1].State == CheckState.Note);
            Check("no network is said, and does not stop setup", PcCheck.Build(SetupScenes.Answer(SetupScenes.Info()), SetupScenes.Nvidia, new(false, false, 0), SetupScenes.Steam23, 26100) is { Stop: null } offline && offline.Rows[1].State == CheckState.Problem);

            Check("a request to pair from five minutes ago is not believed", PcCheck.Asking(SetupScenes.Info(waiting: 1, waitingFor: 300)) == null);
            Check("a fresh one is, by the device's name", PcCheck.Asking(SetupScenes.Info(waiting: 1, waitingFor: 3)) == "Apple Vision Pro");
            Check("names join as a sentence", PcCheck.Names(new[] { "A", "B", "C", "D" }) == "A, B and 2 more" && PcCheck.Names(new[] { "A", "B" }) == "A and B");

            // ---- the check page -------------------------------------------------------------
            var b = Pc();
            var w = await Open(b);
            Check("check page: all ready offers Next and no Check again", w.Main == ("Next", true) && w.Other == null && !w.BackShown, $"{w.Main} {w.Other}");
            Check("check page: says step 1 of 5", w.Status == "Step 1 of 5", w.Status);
            w.Close();

            b = Pc(); b.Report = software; b.SteamNow = SteamFacts.None;
            w = await Open(b);
            Check("check page: a stop disables Next and offers Check again", w.Main == ("Next", false) && w.Other == "Check again", $"{w.Main} {w.Other}");
            Check("check page: without Steam there are four steps", w.Status == "Step 1 of 4", w.Status);
            Check("check page: the reason is on the page", w.TextShown().Contains("setup stops here"), w.TextShown());
            b.Report = SetupScenes.Good();
            await w.OtherAsync();
            Check("check page: Check again asks again and Next opens up", b.Calls.Count(c => c == "check") == 2 && w.Main == ("Next", true), string.Join(",", b.Calls));
            await w.MainAsync();
            Check("Next leads to While you play", w.Current == SetupWindow.Page.Play);
            await w.MainAsync();
            Check("without Steam the games page is passed over", w.Current == SetupWindow.Page.Pair && w.Status.StartsWith("Step 3 of 4"), $"{w.Current} {w.Status}");
            w.Close();

            // ---- while you play -------------------------------------------------------------
            b = Pc();
            w = await Open(b, SetupWindow.Page.Play);
            Check("play page: a PC never asked starts on monitor off", w.MonitorOffChosen);
            Check("play page: no speaker question on an ordinary PC", !w.SpeakersAsked && w.TextShown().Contains("Sound plays in the headset"), w.TextShown());
            await w.MainAsync();
            Check("play page: Next saves the choice", b.Calls.Contains("save display=exclusive mute=-") && w.Current == SetupWindow.Page.Games, string.Join(",", b.Calls));
            w.Close();

            b = Pc(); b.Policy = new("primary", false);
            w = await Open(b, SetupWindow.Page.Play);
            Check("play page: a PC set to keep its monitor shows that", !w.MonitorOffChosen);
            await w.MainAsync();
            Check("play page: nothing changed, nothing saved", !b.Calls.Any(c => c.StartsWith("save")) && w.Current == SetupWindow.Page.Games, string.Join(",", b.Calls));
            w.Close();

            b = Pc(); b.DeskAudio = true; b.Policy = new("exclusive", true);
            w = await Open(b, SetupWindow.Page.Play);
            Check("play page: the speaker question shows where something acts on it", w.SpeakersAsked);
            w.ChooseSpeakers(mute: false);
            await w.MainAsync();
            Check("play page: only what changed is sent", b.Calls.Contains("save display=- mute=False"), string.Join(",", b.Calls));
            w.Close();

            b = Pc(); b.SaveWorks = false;
            w = await Open(b, SetupWindow.Page.Play);
            await w.MainAsync();
            Check("play page: a failed save stays on the page and says so", w.Current == SetupWindow.Page.Play && w.TextShown().Contains("could not be saved"), w.TextShown());
            w.Close();

            // ---- your games -----------------------------------------------------------------
            b = Pc();
            w = await Open(b, SetupWindow.Page.Games);
            Check("games page: counts the installed games", w.TextShown().Contains("23 installed Steam games will appear in Pythia"), w.TextShown());
            Check("games page: offers Skip while there is no key", w.Other == "Skip");
            b.KeyAnswer = new(false, "Steam did not accept that key. Nothing was saved.");
            w.TypeKey(new string('a', 32));
            await w.MainAsync();
            Check("games page: Next with a key that fails stays and says why", w.Current == SetupWindow.Page.Games && w.TextShown().Contains("did not accept"), w.TextShown());
            Check("games page: the failed key is still in the box to correct", !w.KeyBoxEmpty);
            b.KeyAnswer = new(true, ""); b.SteamAfterKey = SetupScenes.Steam23Key;
            await w.CheckKeyAsync();
            Check("games page: a key that passes shows what it found and empties the box", w.TextShown().Contains("227 more games found") && w.KeyBoxEmpty, w.TextShown());
            Check("games page: with a key there is nothing to skip", w.Other == null);
            Check("games page: the key is never in what was recorded", !b.Calls.Any(c => c.Contains("aaaa")), string.Join(",", b.Calls));
            await w.MainAsync();
            Check("games page: Next goes on to pairing", w.Current == SetupWindow.Page.Pair);
            w.Close();

            b = Pc();
            w = await Open(b, SetupWindow.Page.Games);
            w.TypeKey("half-typed");
            await w.OtherAsync();
            Check("games page: Skip goes on without checking what was typed", w.Current == SetupWindow.Page.Pair && !b.Calls.Any(c => c.StartsWith("key")), string.Join(",", b.Calls));
            w.Close();

            // ---- pairing --------------------------------------------------------------------
            b = Pc();
            w = await Open(b, SetupWindow.Page.Pair);
            Check("pair page: names the PC as the headset shows it", w.TextShown().Contains("GAMING-PC"), w.TextShown());
            Check("pair page: gives the address for a headset that cannot find it", w.TextShown().Contains("192.168.1.20"), w.TextShown());
            Check("pair page: nothing typed, nothing paired: Pair is off, Later is offered", w.Main == ("Pair", false) && w.Other == "Later", $"{w.Main} {w.Other}");
            Check("pair page: waits for the headset", w.Status == "Step 4 of 5 · Waiting for the headset", w.Status);
            w.TypeDigits("47");
            Check("pair page: two digits are not enough", w.Main == ("Pair", false));
            w.TypeDigits("12", 2);
            Check("pair page: four digits turn Pair on", w.Main == ("Pair", true));
            await w.MainAsync();
            Check("pair page: digits that do not lead to a new device are said to have failed", w.TextShown().Contains("That did not pair") && b.Calls.Contains("pin 4712"), w.TextShown());
            Check("pair page: the boxes are empty for the next try", w.Main == ("Pair", false));
            b.HostAfterPin = SetupScenes.Answer(SetupScenes.Info(devices: new[] { SetupScenes.Vision() }));
            w.TypeDigits("9034");
            await w.MainAsync();
            Check("pair page: a new device in the host's list is the proof", w.TextShown().Contains("Apple Vision Pro is paired") && w.TextShown().Contains("list and start your games"), w.TextShown());
            Check("pair page: once paired, the way on is Next", w.Main == ("Next", true) && w.Other == null, $"{w.Main} {w.Other}");
            Check("pair page: the tray is told", b.Calls.Contains("changed"));
            await w.MainAsync();
            Check("pair page: Next leads to Ready, which names the headset", w.Current == SetupWindow.Page.Ready && w.TextShown().Contains("Apple Vision Pro paired"), w.TextShown());
            w.Close();

            b = Pc(); b.PinPassedOn = false;
            w = await Open(b, SetupWindow.Page.Pair);
            w.TypeDigits("1234");
            await w.MainAsync();
            Check("pair page: digits typed before the headset asked are answered plainly", w.TextShown().Contains("No headset is asking to pair"), w.TextShown());
            w.Close();

            b = Pc(); b.Host = SetupScenes.Answer(SetupScenes.Info(waiting: 1, waitingFor: 2));
            w = await Open(b, SetupWindow.Page.Pair);
            Check("pair page: says who is asking", w.Status == "Step 4 of 5 · Apple Vision Pro is asking to pair", w.Status);
            w.Close();

            b = Pc(); b.Host = SetupScenes.Answer(SetupScenes.Info(devices: new[] { SetupScenes.Vision(), SetupScenes.Deck }));
            w = await Open(b, SetupWindow.Page.Pair);
            Check("pair page: lists who is paired and who may only look", w.TextShown().Contains("Already paired: Apple Vision Pro and Steam Deck") && w.TextShown().Contains("Steam Deck may connect but not start games"), w.TextShown());
            Check("pair page: with a device paired the way on is Next", w.Main == ("Next", true));
            w.Close();

            b = Pc(); b.Host = SetupScenes.Answer(SetupScenes.Info(devices: new[] { SetupScenes.Vision() }));
            w = await Open(b, SetupWindow.Page.Pair);
            w.TypeDigits("1234");
            await w.MainAsync();
            Check("pair page: a device paired before is not taken for the new one", w.TextShown().Contains("That did not pair"), w.TextShown());
            w.Close();

            b = Pc(); b.Host = new HostAnswer(true, null);
            w = await Open(b, SetupWindow.Page.Pair);
            w.TypeDigits("1234");
            await w.MainAsync();
            Check("pair page: a host that cannot list devices gets an honest answer", w.TextShown().Contains("The digits were passed on"), w.TextShown());
            w.Close();

            // ---- ready ----------------------------------------------------------------------
            b = Pc(); b.Host = SetupScenes.Answer(SetupScenes.Info(devices: new[] { SetupScenes.Vision() })); b.SteamNow = SetupScenes.Steam23Key; b.Policy = new("exclusive", false);
            w = await Open(b, SetupWindow.Page.Ready);
            var ready = w.TextShown();
            Check("ready page: sums up games with a key", ready.Contains("250 games, 23 ready to play"), ready);
            Check("ready page: says what happens to the desk", ready.Contains("Desk monitor off while you play"), ready);
            Check("ready page: Done is the only way on, Back the way back", w.Main == ("Done", true) && w.Other == null && w.BackShown);
            w.Close();

            b = Pc(); b.SteamNow = SteamFacts.None; b.Policy = new("primary", false); b.StartsWithWindowsNow = false;
            w = await Open(b, SetupWindow.Page.Ready);
            ready = w.TextShown();
            Check("ready page: without a headset it says so and how to come back", ready.Contains("No headset is paired yet") && ready.Contains("Pair your headset and you can play"), ready);
            Check("ready page: without Steam the desktop is what is ready", ready.Contains("The desktop is ready to play"), ready);
            Check("ready page: says when it does not start with Windows", ready.Contains("does not start with Windows"), ready);
            w.Close();
        }
        catch (Exception ex)
        {
            failed++;
            lines.Add($"FAIL stopped by {ex.GetType().Name}: {ex.Message}");
            lines.Add(ex.StackTrace ?? "");
        }

        lines.Add("");
        lines.Add(failed == 0 ? $"All {lines.Count(l => l.StartsWith("ok"))} checks held." : $"{failed} did not hold.");
        File.WriteAllText(file, string.Join(Environment.NewLine, lines), new UTF8Encoding(false));
        return failed;
    }
}
