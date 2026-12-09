using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Arcanum.Desktop;

internal partial class MessagePrompt : Window
{
    private readonly MessageBoxResult closeResult;
    private MessageBoxResult result;

    private MessagePrompt(Window? owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult)
    {
        InitializeComponent();
        if (owner is not null && new WindowInteropHelper(owner).Handle != 0)
            Owner = owner;
        else
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Title = title;
        PromptMessage.Text = message;

        if (image != MessageBoxImage.None)
        {
            var (glyph, brush) = image switch
            {
                MessageBoxImage.Error => ("!", Brushes.LightPink),
                MessageBoxImage.Warning => ("!", Brushes.PeachPuff),
                MessageBoxImage.Question => ("?", (Brush)FindResource("Accent")),
                _ => ("i", (Brush)FindResource("Accent"))
            };
            PromptGlyph.Text = glyph;
            PromptGlyph.Foreground = brush;
            PromptIcon.BorderBrush = brush;
            PromptIcon.Visibility = Visibility.Visible;
        }

        closeResult = buttons switch
        {
            MessageBoxButton.OK => MessageBoxResult.OK,
            MessageBoxButton.YesNo => MessageBoxResult.None,
            _ => MessageBoxResult.Cancel
        };
        (string Label, MessageBoxResult Result)[] choices = buttons switch
        {
            MessageBoxButton.OKCancel => [("_OK", MessageBoxResult.OK), ("_Cancel", MessageBoxResult.Cancel)],
            MessageBoxButton.YesNo => [("_Yes", MessageBoxResult.Yes), ("_No", MessageBoxResult.No)],
            MessageBoxButton.YesNoCancel => [("_Yes", MessageBoxResult.Yes), ("_No", MessageBoxResult.No), ("_Cancel", MessageBoxResult.Cancel)],
            _ => [("_OK", MessageBoxResult.OK)]
        };
        if (!choices.Any(choice => choice.Result == defaultResult))
            defaultResult = choices[0].Result;

        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = choice.Label,
                MinWidth = 82,
                Margin = new Thickness(Actions.Children.Count == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = choice.Result == defaultResult,
                IsCancel = choice.Result == closeResult
            };
            button.Click += (_, _) =>
            {
                result = choice.Result;
                DialogResult = true;
            };
            Actions.Children.Add(button);
            if (button.IsDefault)
                FocusManager.SetFocusedElement(this, button);
        }
    }

    public static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var app = Application.Current;
        if (app is null || app.MainWindow is not null)
            return ShowPrompt();

        // WPF registers the first window as MainWindow, including startup error prompts.
        var shutdownMode = app.ShutdownMode;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            return ShowPrompt();
        }
        finally
        {
            if (app.MainWindow is MessagePrompt)
                app.MainWindow = null;
            app.ShutdownMode = shutdownMode;
        }

        MessageBoxResult ShowPrompt()
        {
            var prompt = new MessagePrompt(owner, message, title, buttons, image, defaultResult);
            prompt.ShowDialog();
            return prompt.result;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
        if (closeResult == MessageBoxResult.None)
            WindowAppearance.DisableCloseCommand(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (result != MessageBoxResult.None)
            return;
        if (closeResult == MessageBoxResult.None)
            e.Cancel = true;
        else
            result = closeResult;
    }
}
