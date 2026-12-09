using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void CanPasteComposer(object sender, CanExecuteRoutedEventArgs e)
    {
        e.Handled = true;
        if (!Composer.IsEnabled || Composer.IsReadOnly || closing)
            return;
        try { e.CanExecute = Clipboard.ContainsText(); }
        catch (Exception error) when (error is UnauthorizedAccessException or ExternalException) { e.CanExecute = false; }
    }

    private void PasteComposer(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!Composer.IsEnabled || Composer.IsReadOnly || closing)
            return;
        try
        {
            var text = Clipboard.GetText();
            if (text.Length == 0)
                return;
            var start = Composer.SelectionStart;
            var remaining = Composer.Text.Length - Composer.SelectionLength;
            Composer.SelectedText = text;
            Composer.CaretIndex = start + Composer.Text.Length - remaining;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ExternalException)
        {
            ChatStatus.Text = "The clipboard is unavailable. Try pasting again.";
        }
    }
}
