using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ApolloTray;

/// <summary>
/// Where the owner gives the tray their Steam Web API key, checks that it works, or takes it
/// away again. The key is typed or pasted into a password box, so it is never on screen.
/// </summary>
public sealed class SteamKeyWindow : Window
{
    const string KeyPage = "https://steamcommunity.com/dev/apikey";

    static SteamKeyWindow? _open;

    readonly PasswordBox _key = new() { MaxLength = 64, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) };
    readonly Button _save = new() { Content = "Save and check", IsDefault = true, Padding = new Thickness(14, 5, 14, 5) };
    readonly Button _remove = new() { Content = "Remove the key", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
    readonly Action _changed;

    /// <summary>Opens the window, or brings it forward if it is open already.</summary>
    public static void Open(Action changed)
    {
        if (_open != null)
        {
            _open.Activate();
            return;
        }
        _open = new SteamKeyWindow(changed);
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    SteamKeyWindow(Action changed)
    {
        _changed = changed;
        Title = "Steam library";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;

        var getKey = new Button { Content = "Open Steam's key page", Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        getKey.Click += (_, _) => Process.Start(new ProcessStartInfo(KeyPage) { UseShellExecute = true });
        _save.Click += async (_, _) => await SaveAsync();
        _remove.Click += (_, _) => Remove();

        var close = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(_save);
        buttons.Children.Add(_remove);
        buttons.Children.Add(close);

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "To show the games you own but have not installed, " + Brand.Name + " asks Steam for your library. "
                 + "Steam wants a key for that, which you make for your own account on Steam's site (any domain name will do).",
        });
        panel.Children.Add(getKey);
        panel.Children.Add(new TextBlock { Text = "Steam Web API key", Margin = new Thickness(0, 16, 0, 0), FontWeight = FontWeights.SemiBold });
        panel.Children.Add(_key);
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Opacity = 0.75,
            Text = "The key stays on this PC, encrypted for your Windows account. It is sent to Steam and nowhere else: "
                 + "not to the streaming service on this PC, and not to the device you stream to.",
        });
        panel.Children.Add(_state);
        panel.Children.Add(buttons);
        Content = panel;

        ShowState();
    }

    void ShowState(string? message = null)
    {
        _remove.IsEnabled = SteamOwned.HasKey;
        if (message != null)
        {
            _state.Text = message;
            return;
        }
        if (!SteamOwned.HasKey)
        {
            _state.Text = "No key is stored.";
            return;
        }
        var steam = SteamLibrary.SteamPath();
        var (games, fetched) = SteamOwned.Stored(steam != null ? SteamOwned.AccountId(steam) : null);
        _state.Text = fetched == default
            ? "A key is stored. The library has not been fetched yet."
            : $"A key is stored. Steam listed {games.Count} games on {fetched.ToLocalTime():d MMM} at {fetched.ToLocalTime():HH:mm}.";
    }

    async Task SaveAsync()
    {
        var typed = _key.Password.Trim();
        if (typed.Length == 0 && !SteamOwned.HasKey)
        {
            ShowState("Paste the key first.");
            return;
        }
        if (typed.Length > 0 && !SteamOwned.LooksLikeKey(typed))
        {
            ShowState("That does not look like a Steam key: it should be 32 letters and digits.");
            return;
        }
        var steam = SteamLibrary.SteamPath();
        if (steam == null || SteamOwned.AccountId(steam) is not ulong account)
        {
            ShowState("Steam is not installed for this Windows account, or nobody has signed in to it yet.");
            return;
        }

        _save.IsEnabled = false;
        ShowState("Asking Steam…");
        try
        {
            // A new key is tried before it replaces anything: a mistyped one must not cost the old.
            SteamOwned.Answer answer;
            if (typed.Length > 0)
            {
                answer = await SteamOwned.FetchAsync(typed, account);
                if (answer.Error != null)
                {
                    ShowState(answer.Error + ". Nothing was changed.");
                    return;
                }
                SteamOwned.SaveKey(typed);
                SteamOwned.Keep(account, answer.Games);
                _key.Clear();
            }
            else
            {
                answer = await SteamOwned.RefreshAsync(steam);
                if (answer.Error != null)
                {
                    ShowState(answer.Error + ".");
                    return;
                }
            }
            var installed = SteamLibrary.Scan(steam).Where(g => g.Shortcut == null).Select(g => g.AppId);
            var missing = SteamOwned.NotInstalled(answer.Games, installed).Count;
            Log.Info($"Steam library: {answer.Games.Count} games listed for the account, {missing} not installed here");
            ShowState(answer.Games.Count == 0
                ? "Steam accepted the key but listed no games for the account signed in on this PC."
                : $"Saved. Steam lists {answer.Games.Count} games for this account; {missing} of them are not installed on this PC.");
            _changed();
        }
        finally
        {
            _save.IsEnabled = true;
        }
    }

    void Remove()
    {
        SteamOwned.RemoveKey();
        _key.Clear();
        Log.Info("Steam library: key removed");
        ShowState("The key and the list fetched with it have been removed from this PC.");
        _changed();
    }
}
