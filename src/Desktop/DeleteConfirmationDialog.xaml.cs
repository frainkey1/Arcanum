using System.Windows;
using System.Windows.Automation;

namespace Arcanum.Desktop;

internal partial class DeleteConfirmationDialog : Window
{
    public DeleteConfirmationDialog(Window? owner, string action, string message, string? title = null, string cancelAction = "Cancel")
    {
        InitializeComponent();
        Owner = owner;
        Title = title ?? action;
        DeleteButton.Content = action;
        CancelButton.Content = cancelAction;
        ConfirmationMessage.ContentText = message;
        AutomationProperties.SetName(ConfirmationMessage, message);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
