using System.Windows;
using System.Windows.Controls;

namespace Arcanum.Desktop;

internal partial class EditPromptDialog : Window
{
    public EditPromptDialog(Window owner, string prompt)
    {
        InitializeComponent();
        Owner = owner;
        PromptInput.Text = prompt;
    }

    public string Prompt => PromptInput.Text.Trim();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private void PromptChanged(object sender, TextChangedEventArgs e)
    {
        if (SendEdit is not null)
            SendEdit.IsEnabled = !string.IsNullOrWhiteSpace(PromptInput.Text);
    }

    private void Send_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
