using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class ChatImagePackView : UserControl
{
    private bool hasOverride;

    public ChatImagePackView() => InitializeComponent();

    internal event Action<string?>? PackChanged;

    internal void SetPack(string folder, bool hasOverride, string? status)
    {
        this.hasOverride = hasOverride;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        ImagePackPicker.Content = hasOverride
            ? string.IsNullOrEmpty(name) ? "Custom Image gen" : name
            : "Bundled Image gen";
        ImagePackPicker.ToolTip = folder;
        UseBundledPackItem.IsChecked = !hasOverride;
        SetStatus(status);
    }

    internal void SetStatus(string? status)
    {
        PackStatus.Text = status ?? "";
        PackStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ImagePackPicker_Click(object sender, RoutedEventArgs e)
    {
        var menu = ImagePackPicker.ContextMenu;
        menu.PlacementTarget = ImagePackPicker;
        menu.IsOpen = true;
    }

    private void ChoosePack_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose the Z-Image-Turbo pack folder" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            PackChanged?.Invoke(picker.FolderName);
    }

    private void OpenModelFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ImagePackPicker.ToolTip is string folder)
            {
                PrepareModelFolder(folder, hasOverride);
                ModelLibraryView.OpenFolder(folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessagePrompt.Show(Window.GetWindow(this), error.Message, "Open model folder", image: MessageBoxImage.Warning);
        }
    }

    internal static void PrepareModelFolder(string folder, bool hasOverride)
    {
        if (!hasOverride)
            Directory.CreateDirectory(folder);
        else if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException(
                "The selected image pack folder is unavailable. Reconnect its drive or use Choose pack folder… to select it again.");
    }

    private void UseBundledPack_Click(object sender, RoutedEventArgs e)
    {
        if (hasOverride)
            PackChanged?.Invoke(null);
        UseBundledPackItem.IsChecked = !hasOverride;
    }
}
