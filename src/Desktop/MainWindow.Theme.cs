using System.Windows;
using System.Windows.Interop;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var previous = desktopPreferences;
        desktopPreferences = previous with { LightTheme = ThemeToggleButton.IsChecked != true };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            ChatStatus.Text = "Windows could not save the theme setting.";
        }
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        var light = desktopPreferences.LightTheme;
        ((App)Application.Current).ApplyPalette(light);
        ThemeToggleButton.IsChecked = !light;
        ThemeToggleButton.Content = light ? "Light" : "Dark";
        ThemeToggleButton.ToolTip = light ? "Switch to dark mode" : "Switch to light mode";
        if (new WindowInteropHelper(this).Handle != 0)
            WindowAppearance.MatchCaptionToContent(this);
        if (calculator is { } open)
            WindowAppearance.MatchCaptionToContent(open);
    }
}
