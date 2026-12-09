using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Arcanum.Desktop;

public sealed class EmojiLabel : TextBlock
{
    public static readonly DependencyProperty ContentTextProperty = DependencyProperty.Register(
        nameof(ContentText), typeof(string), typeof(EmojiLabel),
        new PropertyMetadata("", (owner, change) => ((EmojiLabel)owner).Render((string?)change.NewValue ?? "")));

    public string ContentText
    {
        get => (string)GetValue(ContentTextProperty);
        set => SetValue(ContentTextProperty, value);
    }

    private void Render(string text)
    {
        Inlines.Clear();
        var plainStart = 0;
        foreach (var (index, length, image) in EmojiArtwork.FindAll(text))
        {
            if (index > plainStart)
                Inlines.Add(new Run(text[plainStart..index]));
            Inlines.Add(new InlineUIContainer(new Image { Source = image, Width = FontSize, Height = FontSize })
                { BaselineAlignment = BaselineAlignment.Center });
            plainStart = index + length;
        }
        if (plainStart < text.Length)
            Inlines.Add(new Run(text[plainStart..]));
    }
}
