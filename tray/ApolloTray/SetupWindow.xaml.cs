using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ApolloTray;

/// <summary>
/// Setting this PC up for a headset, in five steps: what the PC can do, what happens to the desk
/// while playing, Steam, pairing, and what was set. It opens by itself the first time the tray
/// runs for a Windows account and stays in the tray's menu after that, so nothing in it is a
/// choice made once and for ever. What it knows and decides is in Setup.cs.
/// </summary>
public partial class SetupWindow : Window
{
    public enum Page { Check, Play, Games, Pair, Ready }

    static SetupWindow? _open;

    readonly ISetupBackend _backend;
    readonly Action _changed;
    readonly DispatcherTimer _pairPoll;
    readonly TextBox[] _digits;
    /// <summary>Between asking the host whether a pairing went through. Shortened by tests.</summary>
    internal TimeSpan ConfirmEvery = TimeSpan.FromMilliseconds(500);

    Page _page;
    Task _loading = Task.CompletedTask;
    bool _busy;
    PcReport? _report;
    SteamFacts _steam = SteamFacts.None;
    bool _steamKnown;
    HostInfo? _host;
    PolicyFacts? _policy;
    bool _deskAudio;
    string? _pairNote;
    readonly HashSet<string> _pairedHere = new();

    /// <summary>
    /// Opens the window at a step, or brings it forward if it is open already, turning to the
    /// step when one was asked for by name.
    /// </summary>
    public static void Open(ISetupBackend backend, Action changed, Page? page = null)
    {
        if (_open != null)
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
            if (page is Page turnTo && turnTo != _open._page && !_open._busy) _open.Go(turnTo);
            return;
        }
        _open = new SetupWindow(backend, changed, page ?? Page.Check);
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    internal SetupWindow(ISetupBackend backend, Action changed, Page page = Page.Check)
    {
        InitializeComponent();
        _backend = backend;
        _changed = changed;
        _digits = new[] { D1, D2, D3, D4 };
        foreach (var box in _digits)
        {
            box.PreviewTextInput += Digit_PreviewTextInput;
            box.PreviewKeyDown += Digit_PreviewKeyDown;
            box.TextChanged += Digit_TextChanged;
            box.GotKeyboardFocus += (_, _) => box.SelectAll();
            DataObject.AddPastingHandler(box, Digit_Pasting);
        }
        _pairPoll = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) =>
        {
            if (_busy || _page != Page.Pair) return;
            try { await RefreshHostAsync(); } catch (Exception ex) { Log.Error("Setup: asking the host", ex); }
        }, Dispatcher) { IsEnabled = false };
        SourceInitialized += (_, _) => Native.BrandTitleBar(this, Color.FromRgb(0x14, 0x13, 0x10), Color.FromRgb(0xEF, 0xE9, 0xDA), Color.FromRgb(0x32, 0x2E, 0x23));
        Closed += (_, _) => _pairPoll.Stop();
        _loading = GoAsync(page);
    }

    /// <summary>Done when the page that was asked for has everything it shows.</summary>
    internal Task Settled => _loading;
    internal Page Current => _page;

    // ---- moving between the steps -------------------------------------------------------------

    /// <summary>The steps this PC gets. Without Steam there is nothing to say about games.</summary>
    IReadOnlyList<Page> Flow => _steamKnown && !_steam.Installed
        ? new[] { Page.Check, Page.Play, Page.Pair, Page.Ready }
        : new[] { Page.Check, Page.Play, Page.Games, Page.Pair, Page.Ready };

    Page Neighbour(int by)
    {
        var flow = Flow;
        var at = flow.ToList().IndexOf(_page);
        // A page that is not among this PC's steps (the games page, opened from the menu on a PC
        // without Steam) leads on to pairing and back to the choices.
        if (at < 0) return by > 0 ? Page.Pair : Page.Play;
        return flow[Math.Clamp(at + by, 0, flow.Count - 1)];
    }

    internal async Task GoAsync(Page page)
    {
        _pairPoll.Stop();
        _page = page;
        _busy = false;
        PageCheck.Visibility = Shown(page == Page.Check);
        PagePlay.Visibility = Shown(page == Page.Play);
        PageGames.Visibility = Shown(page == Page.Games);
        PagePair.Visibility = Shown(page == Page.Pair);
        PageReady.Visibility = Shown(page == Page.Ready);
        Footer();
        if (!_steamKnown)
        {
            _steam = await _backend.SteamAsync();
            _steamKnown = true;
            if (_page != page) return;
        }
        switch (page)
        {
            case Page.Check: await EnterCheckAsync(); break;
            case Page.Play: await EnterPlayAsync(); break;
            case Page.Games: await EnterGamesAsync(); break;
            case Page.Pair: await EnterPairAsync(); break;
            case Page.Ready: await EnterReadyAsync(); break;
        }
    }

    void Go(Page page) => _loading = Guard(GoAsync(page));

    /// <summary>Nothing a button starts may take the tray down with it.</summary>
    async Task Guard(Task work)
    {
        try { await work; }
        catch (Exception ex)
        {
            Log.Error("Setup", ex);
            _busy = false;
            Footer();
        }
    }

    void Footer()
    {
        var flow = Flow.ToList();
        var at = flow.IndexOf(_page);
        var step = at < 0 ? "" : $"Step {at + 1} of {flow.Count}";
        BackButton.Visibility = Shown(_page != Page.Check);
        BackButton.IsEnabled = !_busy;
        switch (_page)
        {
            case Page.Check:
                StatusText.Text = step;
                SetOther(_report != null && _report.Rows.Any(r => r.State != CheckState.Ready) ? "Check again" : null);
                SetMain("Next", _report is { Stop: null });
                break;
            case Page.Play:
                StatusText.Text = step + (_deskAudio ? " · You can change both from the headset" : " · You can change this from the headset");
                SetOther(null);
                SetMain("Next", !_busy);
                break;
            case Page.Games:
                StatusText.Text = step;
                SetOther(_steam.HasKey || !(_steam.Installed && _steam.SignedIn) ? null : "Skip");
                SetMain("Next", !_busy);
                CheckKey.IsEnabled = !_busy && (KeyBox.Password.Length > 0 || _steam.HasKey);
                break;
            case Page.Pair:
                var asking = PcCheck.Asking(_host);
                var paired = _host?.Devices.Count > 0;
                StatusText.Text = Join(step, _pairNote ?? (asking != null ? $"{asking} is asking to pair"
                    : paired ? "To pair another device, choose this PC on it" : "Waiting for the headset"));
                StatusText.Foreground = (Brush)FindResource(asking != null && _pairNote == null ? "Gold" : "Dim");
                if (Pin.Length == 4) { SetMain("Pair", !_busy); SetOther(paired ? null : "Later"); }
                else if (paired) { SetMain("Next", !_busy); SetOther(null); }
                else { SetMain("Pair", false); SetOther("Later"); }
                break;
            case Page.Ready:
                StatusText.Text = Join(step, "Setup stays in the tray icon's menu");
                SetOther(null);
                SetMain("Done", true);
                break;
        }
        if (_page != Page.Pair) StatusText.Foreground = (Brush)FindResource("Dim");
    }

    static string Join(string step, string rest) => step.Length == 0 ? rest : $"{step} · {rest}";

    void SetMain(string text, bool enabled)
    {
        MainButton.Content = text;
        MainButton.IsEnabled = enabled;
    }

    void SetOther(string? text)
    {
        OtherButton.Visibility = Shown(text != null);
        if (text != null) OtherButton.Content = text;
        OtherButton.IsEnabled = !_busy;
    }

    static Visibility Shown(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    void Main_Click(object sender, RoutedEventArgs e) => _loading = Guard(MainAsync());
    void Other_Click(object sender, RoutedEventArgs e) => _loading = Guard(OtherAsync());
    void Back_Click(object sender, RoutedEventArgs e) => Go(Neighbour(-1));

    internal async Task MainAsync()
    {
        switch (_page)
        {
            case Page.Check:
                await GoAsync(Neighbour(+1));
                break;
            case Page.Play:
                if (await SavePlayAsync()) await GoAsync(Neighbour(+1));
                break;
            case Page.Games:
                // A key that was pasted but not checked is checked now, and has to pass to go on.
                if (KeyBox.Password.Trim().Length > 0 && !await CheckKeyAsync()) return;
                await GoAsync(Neighbour(+1));
                break;
            case Page.Pair:
                if (Pin.Length == 4) await PairAsync();
                else await GoAsync(Neighbour(+1));
                break;
            case Page.Ready:
                Close();
                break;
        }
    }

    internal async Task OtherAsync()
    {
        switch (_page)
        {
            case Page.Check:
                await EnterCheckAsync();
                break;
            case Page.Games:
                KeyBox.Clear();
                await GoAsync(Neighbour(+1));
                break;
            case Page.Pair:
                await GoAsync(Neighbour(+1));
                break;
        }
    }

    // ---- 1 · Checking this PC -----------------------------------------------------------------

    async Task EnterCheckAsync()
    {
        _report = null;
        CheckRows.Children.Clear();
        foreach (var title in new[] { "Graphics card", "Network", "Steam", "Windows" })
            CheckRows.Children.Add(Row(null, title, "Checking\u2026"));
        StopBox.Visibility = Visibility.Collapsed;
        Footer();

        var report = await _backend.CheckAsync();
        if (_page != Page.Check) return;
        _report = report;
        CheckRows.Children.Clear();
        foreach (var row in report.Rows) CheckRows.Children.Add(Row(row.State, row.Title, row.Detail, row.Badge));
        StopText.Text = report.Stop ?? "";
        StopBox.Visibility = Shown(report.Stop != null);
        Footer();
    }

    // ---- 2 · While you play -------------------------------------------------------------------

    async Task EnterPlayAsync()
    {
        PlayError.Visibility = Visibility.Collapsed;
        _deskAudio = _backend.HasDeskAudioControl;
        SpeakerQuestion.Visibility = Shown(_deskAudio);
        SoundNote.Children.Clear();
        // On an ordinary PC the host itself moves the sound to the device, and there is nothing to choose.
        if (!_deskAudio) SoundNote.Children.Add(Row(CheckState.Ready, "Sound plays in the headset", "This PC's speakers stay quiet while you play"));
        Footer();

        _policy = await _backend.PolicyAsync();
        if (_page != Page.Play) return;
        // A PC that has never been asked starts on what most people playing in a headset want.
        (_policy?.Display == "primary" ? MonitorOn : MonitorOff).IsChecked = true;
        (_policy?.MuteDesk == false ? SpeakersPlay : SpeakersMute).IsChecked = true;
    }

    async Task<bool> SavePlayAsync()
    {
        var display = MonitorOn.IsChecked == true ? "primary" : "exclusive";
        bool? mute = _deskAudio ? SpeakersMute.IsChecked == true : null;
        var newDisplay = _policy?.Display == display ? null : display;
        var newMute = mute == null || _policy?.MuteDesk == mute ? null : mute;
        if (_policy != null && newDisplay == null && newMute == null) return true;

        _busy = true;
        Footer();
        var ok = await _backend.SavePolicyAsync(newDisplay, newMute);
        _busy = false;
        Footer();
        if (!ok)
        {
            PlayError.Text = "That could not be saved: the streaming service did not answer. Try again in a moment.";
            PlayError.Visibility = Visibility.Visible;
            return false;
        }
        PlayError.Visibility = Visibility.Collapsed;
        _policy = new PolicyFacts(display, mute ?? _policy?.MuteDesk ?? false);
        _changed();
        return true;
    }

    // ---- 3 · Your games -----------------------------------------------------------------------

    async Task EnterGamesAsync()
    {
        _steam = await _backend.SteamAsync();
        if (_page != Page.Games) return;
        RenderGames(null);
    }

    void RenderGames(KeyResult? last)
    {
        GamesTop.Children.Clear();
        if (!_steam.Installed)
            GamesTop.Children.Add(Row(CheckState.Note, "Steam was not found on this PC", "Install Steam and sign in, and its games appear in Pythia by themselves"));
        else if (!_steam.SignedIn)
            GamesTop.Children.Add(Row(CheckState.Note, "Nobody has signed in to Steam yet", "Sign in to Steam on this PC and your games appear in Pythia"));
        else if (_steam.Games == 0)
            GamesTop.Children.Add(Row(CheckState.Note, "No Steam games are installed yet", "They appear in Pythia as you install them"));
        else
            GamesTop.Children.Add(Row(CheckState.Ready, _steam.Games == 1 ? "installed Steam game will appear in Pythia" : "installed Steam games will appear in Pythia",
                "With their art, your favourites and what you played last", lead: _steam.Games.ToString()));

        KeySteps.Visibility = Shown(_steam.Installed && _steam.SignedIn);
        KeyPrompt.Text = _steam.HasKey ? "A key is stored. To replace it, paste the new one here" : "Copy the key it shows and paste it here";

        KeyState.Children.Clear();
        if (last is { Ok: false })
            KeyState.Children.Add(Row(CheckState.Problem, last.Message));
        else if (last is { Ok: true, Message.Length: > 0 })
            KeyState.Children.Add(Row(CheckState.Note, last.Message, trailing: RemoveKeyButton()));
        else if (_steam.HasKey && _steam.Owned == 0)
            KeyState.Children.Add(Row(CheckState.Note, "A key is stored, but Steam has listed no games with it yet", "Press Check to ask Steam again", trailing: RemoveKeyButton()));
        else if (_steam.HasKey)
            KeyState.Children.Add(_steam.NotInstalled > 0
                ? Row(CheckState.Ready, _steam.NotInstalled == 1 ? "more game found" : "more games found",
                    "The key stays on this PC, encrypted, and goes only to Steam", lead: _steam.NotInstalled.ToString(), trailing: RemoveKeyButton())
                : Row(CheckState.Ready, "Everything you own on Steam is installed here",
                    "The key stays on this PC, encrypted, and goes only to Steam", trailing: RemoveKeyButton()));
        Footer();
    }

    Button RemoveKeyButton()
    {
        var remove = new Button { Style = (Style)FindResource("Quiet"), Content = "Remove the key", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        AutomationProperties.SetAutomationId(remove, "RemoveKey");
        remove.Click += (_, _) => _loading = Guard(RemoveKeyAsync());
        return remove;
    }

    async Task RemoveKeyAsync()
    {
        _backend.RemoveKey();
        KeyBox.Clear();
        _steam = await _backend.SteamAsync();
        RenderGames(null);
    }

    internal async Task<bool> CheckKeyAsync()
    {
        _busy = true;
        KeyState.Children.Clear();
        KeyState.Children.Add(Row(null, "Asking Steam\u2026"));
        Footer();
        var result = await _backend.CheckKeyAsync(KeyBox.Password);
        _busy = false;
        if (result.Ok) KeyBox.Clear();
        _steam = await _backend.SteamAsync();
        RenderGames(result);
        return result.Ok;
    }

    void OpenKeyPage_Click(object sender, RoutedEventArgs e) => _backend.Open(SteamKey.KeyPage);
    void CheckKey_Click(object sender, RoutedEventArgs e) => _loading = Guard(CheckKeyAsync());
    void KeyBox_PasswordChanged(object sender, RoutedEventArgs e) => Footer();

    void KeyBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !CheckKey.IsEnabled) return;
        e.Handled = true;
        _loading = Guard(CheckKeyAsync());
    }

    // ---- 4 · Pair your Vision Pro -------------------------------------------------------------

    string Pin => string.Concat(_digits.Select(d => d.Text));

    async Task EnterPairAsync()
    {
        ClearDigits();
        PairResult.Children.Clear();
        _pairNote = null;
        HostName.Text = Environment.MachineName;
        await RefreshHostAsync();
        if (_page != Page.Pair) return;
        _pairPoll.Start();
        if (IsActive) D1.Focus();
    }

    async Task RefreshHostAsync()
    {
        var answer = await _backend.HostAsync();
        if (_page != Page.Pair) return;
        _host = answer.Info;
        HostName.Text = _host is { Name.Length: > 0 } ? _host.Name : Environment.MachineName;
        PairHelp.Text = !answer.Reachable
            ? "The streaming service on this PC is not answering, so nothing can be paired right now."
            : _host is { Address.Length: > 0 }
                ? $"Can't see this PC on the headset? In Pythia, under Add by address, type {_host.Address}"
                : "The headset has to be on the same network as this PC.";
        RenderPaired();
        Footer();
    }

    void RenderPaired()
    {
        PairedRows.Children.Clear();
        var before = _host?.Devices.Where(d => !_pairedHere.Contains(d.Uuid)).ToList() ?? new List<HostDevice>();
        if (before.Count == 0) return;
        PairedRows.Children.Add(Row(CheckState.Ready, $"Already paired: {PcCheck.Names(before.Select(d => d.Name).ToList())}"));
        var lookOnly = before.Where(d => !d.CanPlay).Select(d => d.Name).ToList();
        if (lookOnly.Count > 0)
            PairedRows.Children.Add(Row(CheckState.Note, $"{PcCheck.Names(lookOnly)} may connect but not start games",
                "To allow it, open the web console from the tray icon: PIN, then Device Management"));
    }

    internal async Task PairAsync()
    {
        var pin = Pin;
        var before = (_host?.Devices ?? Array.Empty<HostDevice>()).Select(d => d.Uuid).ToHashSet();
        var canConfirm = _host != null;
        _busy = true;
        _pairNote = "Pairing\u2026";
        foreach (var box in _digits) box.IsEnabled = false;
        Footer();

        var passedOn = await _backend.PairAsync(pin);
        HostDevice? added = null;
        // The host answers as soon as it has handed the digits to the headset. Whether they were
        // the right ones shows a moment later: a new device in its list, or none.
        for (var i = 0; passedOn && canConfirm && added == null && i < 20; i++)
        {
            await Task.Delay(ConfirmEvery);
            var answer = await _backend.HostAsync();
            if (answer.Info == null) continue;
            _host = answer.Info;
            added = PcCheck.NewDevice(before, answer.Info.Devices);
        }

        _busy = false;
        _pairNote = null;
        foreach (var box in _digits) box.IsEnabled = true;
        ClearDigits();
        PairResult.Children.Clear();
        if (!passedOn)
            PairResult.Children.Add(Row(CheckState.Problem, "No headset is asking to pair",
                "Choose this PC in Pythia on the headset first, then type the digits it shows"));
        else if (added != null)
        {
            _pairedHere.Add(added.Uuid);
            PairResult.Children.Add(Row(CheckState.Ready, $"{added.Name} is paired",
                added.CanPlay ? "It can list and start your games" : "It can connect. To let it start games, open the web console: PIN, then Device Management"));
            _changed();
        }
        else if (!canConfirm)
            PairResult.Children.Add(Row(CheckState.Note, "The digits were passed on", "If the headset now shows this PC's games, it is paired"));
        else
            PairResult.Children.Add(Row(CheckState.Problem, "That did not pair",
                "The digits did not match, or the headset stopped waiting. Choose this PC on the headset again: it shows new digits"));
        RenderPaired();
        Footer();
        if (IsActive && _page == Page.Pair) D1.Focus();
    }

    void ClearDigits()
    {
        foreach (var box in _digits) box.Clear();
    }

    /// <summary>Puts digits in the boxes from <paramref name="first"/> on, as typing or pasting them would.</summary>
    internal void TypeDigits(string digits, int first = 0)
    {
        foreach (var c in digits.Where(char.IsDigit))
        {
            if (first >= _digits.Length) break;
            _digits[first++].Text = c.ToString();
        }
        if (IsActive) _digits[Math.Min(first, _digits.Length - 1)].Focus();
        Footer();
    }

    void Digit_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = true;
        if (e.Text.Length == 0 || !e.Text.All(char.IsDigit)) return;
        TypeDigits(e.Text, Array.IndexOf(_digits, (TextBox)sender));
    }

    void Digit_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        e.CancelCommand();
        if (e.DataObject.GetData(DataFormats.UnicodeText) is string text)
            TypeDigits(text, Array.IndexOf(_digits, (TextBox)sender));
    }

    void Digit_TextChanged(object sender, TextChangedEventArgs e) => Footer();

    void Digit_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var at = Array.IndexOf(_digits, (TextBox)sender);
        switch (e.Key)
        {
            case Key.Back when _digits[at].Text.Length == 0 && at > 0:
                _digits[at - 1].Clear();
                _digits[at - 1].Focus();
                e.Handled = true;
                break;
            case Key.Left when at > 0:
                _digits[at - 1].Focus();
                e.Handled = true;
                break;
            case Key.Right when at < _digits.Length - 1:
                _digits[at + 1].Focus();
                e.Handled = true;
                break;
            case Key.Space:
                e.Handled = true;
                break;
            case Key.Enter when Pin.Length == 4 && MainButton.IsEnabled:
                e.Handled = true;
                _loading = Guard(PairAsync());
                break;
        }
    }

    // ---- 5 · Ready ----------------------------------------------------------------------------

    async Task EnterReadyAsync()
    {
        ReadyRows.Children.Clear();
        var answer = await _backend.HostAsync();
        _host = answer.Info ?? _host;
        _steam = await _backend.SteamAsync();
        _policy = await _backend.PolicyAsync() ?? _policy;
        if (_page != Page.Ready) return;
        _deskAudio = _backend.HasDeskAudioControl;

        var devices = _host?.Devices.Select(d => d.Name).ToList() ?? new List<string>();
        ReadyLead.Text = devices.Count > 0 ? "Put the headset on and pick a game." : "This PC is set. Pair your headset and you can play.";
        ReadyRows.Children.Clear();
        ReadyRows.Children.Add(devices.Count > 0
            ? Row(CheckState.Ready, $"{PcCheck.Names(devices)} paired")
            : Row(CheckState.Note, "No headset is paired yet", "Open this window again from the tray icon when you have the headset at hand"));

        if (!_steam.Installed)
            ReadyRows.Children.Add(Row(CheckState.Ready, "The desktop is ready to play", "Your Steam games appear once Steam is installed"));
        else if (_steam.HasKey && _steam.Owned > 0)
            ReadyRows.Children.Add(Row(CheckState.Ready, $"{_steam.Games + _steam.NotInstalled} games, {_steam.Games} ready to play"));
        else if (_steam.Games > 0)
            ReadyRows.Children.Add(Row(CheckState.Ready, _steam.Games == 1 ? "1 Steam game ready to play" : $"{_steam.Games} Steam games ready to play"));
        else
            ReadyRows.Children.Add(Row(CheckState.Note, "No Steam games are installed yet", "They appear in Pythia as you install them"));

        if (_policy != null)
        {
            var monitor = _policy.Display == "exclusive" ? "Desk monitor off" : "Desk monitor stays on";
            var sound = !_deskAudio ? "" : _policy.MuteDesk ? " and speakers muted" : " and speakers playing";
            ReadyRows.Children.Add(Row(CheckState.Ready, $"{monitor}{sound} while you play"));
        }

        ReadyRows.Children.Add(_backend.StartsWithWindows
            ? Row(CheckState.Ready, $"{Brand.Name} starts with Windows", "It lives in the system tray, next to the clock")
            : Row(CheckState.Note, $"{Brand.Name} does not start with Windows", "The tray icon's menu turns that on"));
        Footer();
    }

    // ---- drawing ------------------------------------------------------------------------------

    /// <summary>
    /// One line: a mark for how it stands, what it is, a word more about it, and to the right a
    /// short verdict or something to press. <paramref name="lead"/> is a number said in gold
    /// before the title. A null state is something still being found out.
    /// </summary>
    Border Row(CheckState? state, string title, string? detail = null, string? badge = null, string? lead = null, UIElement? trailing = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mark = Mark(state);
        mark.Margin = new Thickness(0, 1, 12, 0);
        mark.VerticalAlignment = detail == null ? VerticalAlignment.Center : VerticalAlignment.Top;
        grid.Children.Add(mark);

        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (lead != null)
        {
            heading.Inlines.Add(new Run(lead) { Foreground = (Brush)FindResource("Gold"), FontWeight = FontWeights.SemiBold });
            heading.Inlines.Add(new Run(" "));
        }
        heading.Inlines.Add(new Run(title));
        words.Children.Add(heading);
        if (detail != null) words.Children.Add(new TextBlock { Style = (Style)FindResource("Detail"), Text = detail });
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);

        if (badge != null)
        {
            var colour = StateBrush(state);
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(colour.Color) { Opacity = 0.5 },
                Padding = new Thickness(9, 2, 9, 3),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = badge, FontSize = 11.5, Foreground = colour },
            };
            Grid.SetColumn(pill, 2);
            grid.Children.Add(pill);
        }
        else if (trailing != null)
        {
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        return new Border { Style = (Style)FindResource("Card"), Child = grid };
    }

    SolidColorBrush StateBrush(CheckState? state) => (SolidColorBrush)FindResource(state switch
    {
        CheckState.Ready => "Good",
        CheckState.Note => "Warn",
        CheckState.Problem => "Stop",
        _ => "Dim",
    });

    Grid Mark(CheckState? state)
    {
        var mark = new Grid { Width = 18, Height = 18 };
        if (state == null)
        {
            mark.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = (Brush)FindResource("LineOver"), StrokeThickness = 1.5 });
            return mark;
        }
        var ink = new SolidColorBrush(Color.FromRgb(0x14, 0x13, 0x10));
        mark.Children.Add(new System.Windows.Shapes.Ellipse { Fill = StateBrush(state) });
        mark.Children.Add(new System.Windows.Shapes.Path
        {
            Stroke = ink,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse(state switch
            {
                CheckState.Ready => "M 5,9.4 L 7.9,12.2 L 13,6.3",
                CheckState.Note => "M 9,4.8 L 9,10 M 9,13 L 9,13.1",
                _ => "M 6,6 L 12,12 M 12,6 L 6,12",
            }),
        });
        return mark;
    }

    /// <summary>
    /// The window's content as a picture, without the window ever being shown: how every screen
    /// and state is looked at on a PC whose owner is at work on it.
    /// </summary>
    internal void SaveAsPicture(string file)
    {
        const double width = 584, height = 662;   // what a 600 by 700 window leaves inside its frame
        Root.Measure(new Size(width, height));
        Root.Arrange(new Rect(0, 0, width, height));
        Root.UpdateLayout();
        var picture = new RenderTargetBitmap((int)(width * 2), (int)(height * 2), 192, 192, PixelFormats.Pbgra32);
        picture.Render(Root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        using var stream = File.Create(file);
        png.Save(stream);
    }

    /// <summary>Every word on the page that is showing, for the checks that read it.</summary>
    internal string TextShown()
    {
        var page = _page switch { Page.Check => PageCheck, Page.Play => PagePlay, Page.Games => PageGames, Page.Pair => PagePair, _ => PageReady };
        var words = new List<string>();
        Collect(page, words);
        return string.Join(" | ", words);
    }

    static void Collect(DependencyObject from, List<string> words)
    {
        if (from is UIElement { Visibility: not Visibility.Visible }) return;
        if (from is TextBlock text)
        {
            var said = text.Inlines.Count > 0 ? string.Concat(text.Inlines.OfType<Run>().Select(r => r.Text)) : text.Text;
            if (!string.IsNullOrWhiteSpace(said)) words.Add(said.Trim());
            return;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(from).OfType<DependencyObject>()) Collect(child, words);
    }

    internal string Status => StatusText.Text;
    internal (string Text, bool Enabled) Main => ((string)MainButton.Content, MainButton.IsEnabled);
    internal string? Other => OtherButton.Visibility == Visibility.Visible ? (string)OtherButton.Content : null;
    internal bool BackShown => BackButton.Visibility == Visibility.Visible;
    internal void ChooseMonitor(bool on) => (on ? MonitorOn : MonitorOff).IsChecked = true;
    internal void ChooseSpeakers(bool mute) => (mute ? SpeakersMute : SpeakersPlay).IsChecked = true;
    internal bool MonitorOffChosen => MonitorOff.IsChecked == true;
    internal bool SpeakersAsked => SpeakerQuestion.Visibility == Visibility.Visible;
    internal void TypeKey(string key) => KeyBox.Password = key;
    internal bool KeyBoxEmpty => KeyBox.Password.Length == 0;
}
