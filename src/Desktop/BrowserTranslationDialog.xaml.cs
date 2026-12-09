using System.Runtime.InteropServices;
using System.Windows;

namespace Arcanum.Desktop;

internal partial class BrowserTranslationDialog : Window
{
    private static readonly string[] Languages =
    [
        "Arabic", "Bengali", "Chinese (Simplified)", "Chinese (Traditional)", "Dutch", "English", "French", "German",
        "Greek", "Hebrew", "Hindi", "Indonesian", "Italian", "Japanese", "Korean", "Polish", "Portuguese",
        "Russian", "Spanish", "Swedish", "Thai", "Turkish", "Ukrainian", "Vietnamese"
    ];

    private readonly string sourceText;
    private readonly Func<string, string, CancellationToken, Task<string>> translate;
    private CancellationTokenSource? active;

    internal BrowserTranslationDialog(Window owner, string sourceText, Func<string, string, CancellationToken, Task<string>> translate)
    {
        this.sourceText = sourceText;
        this.translate = translate;
        InitializeComponent();
        Owner = owner;
        TargetLanguage.ItemsSource = Languages;
        TargetLanguage.SelectedItem = "English";
        Loaded += (_, _) => TargetLanguage.Focus();
        Closed += (_, _) => active?.Cancel();
    }

    private async void Translate_Click(object sender, RoutedEventArgs e)
    {
        if (active is not null || TargetLanguage.SelectedItem is not string language)
            return;
        using var request = new CancellationTokenSource();
        active = request;
        TargetLanguage.IsEnabled = Translate.IsEnabled = CopyTranslation.IsEnabled = false;
        TranslatedText.Clear();
        Status.Text = "Translating with the local model…";
        try
        {
            var result = await translate(sourceText, language, request.Token);
            if (IsVisible)
            {
                TranslatedText.Text = result;
                CopyTranslation.IsEnabled = true;
                Status.Text = "";
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidOperationException error)
        {
            if (IsVisible)
                Status.Text = error.Message;
        }
        finally
        {
            active = null;
            if (IsVisible)
                TargetLanguage.IsEnabled = Translate.IsEnabled = true;
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TranslatedText.Text, TextDataFormat.UnicodeText);
            Status.Text = "Translation copied.";
        }
        catch (ExternalException)
        {
            Status.Text = "The clipboard is unavailable. Try again.";
        }
    }
}
