using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Arcanum.Desktop;

internal partial class CalculatorWindow : Window
{
    private readonly CultureInfo culture = CultureInfo.CurrentCulture;
    private decimal left;
    private string? operation;
    private bool replaceEntry = true;
    private bool failed;

    public CalculatorWindow()
    {
        InitializeComponent();
        DecimalButton.Content = culture.NumberFormat.NumberDecimalSeparator;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private void Key_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
            Accept(key);
    }

    private void Calculator_TextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Text is "+" or "-" or "*" or "/" or "=" or "." or "," or "c" or "C" ||
            (e.Text.Length == 1 && char.IsAsciiDigit(e.Text[0])))
        {
            Accept(e.Text);
            e.Handled = true;
        }
    }

    private void Calculator_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Accept("="); break;
            case Key.Delete: Accept("C"); break;
            case Key.Back: Accept("backspace"); break;
            case Key.F9: Accept("sign"); break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Accept(string key)
    {
        if (key is "c" or "C")
        {
            Clear();
            return;
        }

        if (key is "." or "," || (key.Length == 1 && char.IsAsciiDigit(key[0])))
        {
            EnterDigit(key);
            return;
        }

        if (failed)
            return;

        switch (key)
        {
            case "backspace":
                if (!replaceEntry)
                {
                    Display.Text = Display.Text[..^1];
                    if (Display.Text is "" or "-")
                        Display.Text = "0";
                }
                break;
            case "sign":
                if (replaceEntry && operation is not null)
                {
                    Display.Text = "0";
                    replaceEntry = false;
                }
                Display.Text = Display.Text.StartsWith('-') ? Display.Text[1..] : "-" + Display.Text;
                break;
            case "+" or "-" or "*" or "/" or "=":
                ApplyOperation(key);
                break;
        }
    }

    private void EnterDigit(string key)
    {
        if (failed)
            Clear();
        if (replaceEntry)
        {
            Display.Text = "0";
            replaceEntry = false;
        }

        var separator = culture.NumberFormat.NumberDecimalSeparator;
        if (key is "." or ",")
        {
            if (!Display.Text.Contains(separator, StringComparison.Ordinal))
                Display.Text += separator;
        }
        else if (Display.Text is "0" or "-0")
        {
            Display.Text = Display.Text[..^1] + key;
        }
        else if (Display.Text.Count(char.IsAsciiDigit) < 28)
        {
            Display.Text += key;
        }
    }

    private void ApplyOperation(string next)
    {
        var value = decimal.Parse(Display.Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, culture);
        try
        {
            if (operation is not null && !replaceEntry)
            {
                value = operation switch
                {
                    "+" => left + value,
                    "-" => left - value,
                    "*" => left * value,
                    _ => left / value
                };
            }
            left = value;
            operation = next == "=" ? null : next;
            Display.Text = value.ToString("0.############################", culture);
            replaceEntry = true;
        }
        catch (DivideByZeroException)
        {
            ShowError("Cannot divide by zero");
        }
        catch (OverflowException)
        {
            ShowError("Result is too large");
        }
    }

    private void ShowError(string message)
    {
        failed = true;
        operation = null;
        Display.Text = message;
    }

    private void Clear()
    {
        failed = false;
        operation = null;
        replaceEntry = true;
        Display.Text = "0";
    }
}
