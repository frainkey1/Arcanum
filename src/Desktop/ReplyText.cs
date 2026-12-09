using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace Arcanum.Desktop;

public sealed class ReplyText : RichTextBox
{
    public static readonly DependencyProperty ContentTextProperty = DependencyProperty.Register(
        nameof(ContentText), typeof(string), typeof(ReplyText),
        new PropertyMetadata("", (owner, change) => ((ReplyText)owner).Render((string?)change.NewValue ?? "")));

    internal const double InlineEmojiSize = 19;
    private Paragraph paragraph = new() { Margin = new Thickness(0) };
    private string renderedText = "";

    public static string PalettePreview => EmojiArtwork.FacePreview;

    public ReplyText()
    {
        Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
        IsReadOnly = true;
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, CopySelection, (_, e) =>
        {
            e.CanExecute = !Selection.IsEmpty;
            e.Handled = true;
        }));
    }

    public string ContentText
    {
        get => (string)GetValue(ContentTextProperty);
        set => SetValue(ContentTextProperty, value);
    }

    private void Render(string text)
    {
        var previous = renderedText;
        if (previous == text)
            return;
        renderedText = text;

        // An ASCII boundary is safe to append. A split CRLF or a Unicode grapheme may need to be reshaped.
        if (previous.Length > 0 && text.Length > previous.Length &&
            char.IsAscii(previous[^1]) && char.IsAscii(text[previous.Length]) &&
            !(previous[^1] == '\r' && text[previous.Length] == '\n') &&
            text.StartsWith(previous, StringComparison.Ordinal))
        {
            BeginChange();
            try { AppendInlines(paragraph, text, previous.Length); }
            finally { EndChange(); }
            return;
        }

        var updated = new Paragraph { Margin = new Thickness(0) };
        AppendInlines(updated, text, 0);
        paragraph = updated;
        Document = new FlowDocument(updated) { PagePadding = new Thickness(0) };
    }

    private static void AppendInlines(Paragraph target, string text, int plainStart)
    {
        foreach (var (index, length, source) in EmojiArtwork.FindAll(text, plainStart))
        {
            if (index > plainStart)
                target.Inlines.Add(new Run(text[plainStart..index]));

            var original = text.Substring(index, length);
            var image = new Image { Source = source, Width = InlineEmojiSize, Height = InlineEmojiSize, Tag = original };
            AutomationProperties.SetName(image, original);
            target.Inlines.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center });
            plainStart = index + length;
        }
        if (plainStart < text.Length)
            target.Inlines.Add(new Run(text[plainStart..]));
    }

    private void CopySelection(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        var text = SelectedPlainText();
        if (text.Length == 0)
            return;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { /* The system clipboard is busy. */ }
    }

    internal string SelectedPlainText()
    {
        if (Selection.IsEmpty)
            return "";

        var text = new StringBuilder();
        foreach (var inline in paragraph.Inlines)
        {
            if (Selection.Start.CompareTo(inline.ElementEnd) >= 0 || Selection.End.CompareTo(inline.ElementStart) <= 0)
                continue;
            if (inline is InlineUIContainer { Child: Image { Tag: string original } } glyph)
            {
                if (Selection.Start.CompareTo(glyph.ContentEnd) < 0 && Selection.End.CompareTo(glyph.ContentStart) > 0)
                    text.Append(original);
            }
            else if (inline is Run run)
            {
                var start = Selection.Start.CompareTo(run.ContentStart) > 0 ? Selection.Start : run.ContentStart;
                var end = Selection.End.CompareTo(run.ContentEnd) < 0 ? Selection.End : run.ContentEnd;
                if (start.CompareTo(end) < 0)
                    text.Append(run.Text.AsSpan(run.ContentStart.GetOffsetToPosition(start), start.GetOffsetToPosition(end)));
            }
        }
        return text.ToString();
    }
}
