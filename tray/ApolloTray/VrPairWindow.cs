using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ApolloTray;

/// <summary>
/// The picture a headset that has not met this PC looks at to pair with it for VR. It is on the
/// PC's own screen on purpose: being able to see the screen is what shows the headset belongs here.
/// The picture is for one connection and is taken away as soon as the headset has read it.
/// </summary>
public sealed class VrPairWindow : Window
{
    public VrPairWindow(string pictureFile)
    {
        Title = Brand.Name;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // It appears because a headset asked, not because someone at the PC did: it must not
        // take the keyboard from whoever is working here.
        ShowActivated = false;
        Topmost = true;

        // Read into memory: the file is removed while the window may still be open.
        var picture = new BitmapImage();
        using (var file = File.OpenRead(pictureFile))
        {
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.StreamSource = file;
            picture.EndInit();
        }
        picture.Freeze();

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            Text = "Pair your Vision Pro for VR",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Look at this code through the headset. It is asked for once for each headset.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16),
        });
        // A white card whatever the theme: the code is read by a camera.
        panel.Children.Add(new Border
        {
            Background = Brushes.White,
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Image { Source = picture, Width = 300, Height = 300 },
        });
        Content = panel;
    }
}
