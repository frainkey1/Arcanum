using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Arcanum.Desktop;

public sealed class EmojiTextBox : TextBox
{
    public static readonly DependencyProperty EmojiBackgroundProperty = DependencyProperty.Register(
        nameof(EmojiBackground), typeof(Brush), typeof(EmojiTextBox));

    private AdornerLayer? layer;
    private EmojiOverlay? overlay;
    private bool redrawQueued;

    public EmojiTextBox()
    {
        Loaded += (_, _) => UpdateEmoji();
        Unloaded += (_, _) => RemoveOverlay();
        SelectionChanged += (_, _) => QueueEmojiRedraw();
        SizeChanged += (_, _) => QueueEmojiRedraw();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueEmojiRedraw()));
    }

    public Brush EmojiBackground
    {
        get => (Brush)GetValue(EmojiBackgroundProperty);
        set => SetValue(EmojiBackgroundProperty, value);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (IsLoaded)
            UpdateEmoji();
    }

    private void UpdateEmoji()
    {
        var glyphs = EmojiArtwork.FindAll(Text).ToArray();
        if (glyphs.Length == 0)
        {
            RemoveOverlay();
            return;
        }

        if (overlay is null && AdornerLayer.GetAdornerLayer(this) is { } available)
        {
            layer = available;
            overlay = new EmojiOverlay(this);
            layer.Add(overlay);
        }
        if (overlay is not null)
        {
            overlay.Glyphs = glyphs;
            QueueEmojiRedraw();
        }
    }

    private void QueueEmojiRedraw()
    {
        if (overlay is null || redrawQueued)
            return;

        // The Windows input service can change text before WPF updates character bounds.
        redrawQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            redrawQueued = false;
            overlay?.InvalidateVisual();
        }, DispatcherPriority.Background);
    }

    private void RemoveOverlay()
    {
        if (overlay is not null)
            layer?.Remove(overlay);
        overlay = null;
        layer = null;
    }

    private sealed class EmojiOverlay : Adorner
    {
        private readonly EmojiTextBox editor;

        public EmojiOverlay(EmojiTextBox editor) : base(editor)
        {
            this.editor = editor;
            IsHitTestVisible = false;
        }

        public (int Index, int Length, BitmapSource Image)[] Glyphs { get; set; } = [];

        protected override void OnRender(DrawingContext drawing)
        {
            if (editor.Template?.FindName("PART_ContentHost", editor) is not ScrollViewer host)
                return;

            // Match the presenter's actual clip in the text box's coordinate space.
            var presenter = host.Template?.FindName("PART_ScrollContentPresenter", host) as FrameworkElement ?? host;
            var viewport = presenter.TransformToAncestor(editor).TransformBounds(new Rect(presenter.RenderSize));
            drawing.PushClip(new RectangleGeometry(viewport));
            foreach (var (index, length, image) in Glyphs)
            {
                if (editor.SelectionLength > 0 &&
                    index < editor.SelectionStart + editor.SelectionLength && index + length > editor.SelectionStart)
                    continue;

                var start = editor.GetRectFromCharacterIndex(index);
                var end = editor.GetRectFromCharacterIndex(index + length - 1, trailingEdge: true);
                if (start.IsEmpty || end.IsEmpty || Math.Abs(start.Top - end.Top) > 1)
                    continue;

                var bounds = new Rect(Math.Min(start.X, end.X), start.Y, Math.Abs(end.X - start.X), start.Height);
                var size = Math.Min(bounds.Width, bounds.Height);
                if (size == 0 || !bounds.IntersectsWith(viewport))
                    continue;

                drawing.DrawRectangle(editor.EmojiBackground, null, bounds);
                drawing.DrawImage(image, new Rect(
                    bounds.Left + (bounds.Width - size) / 2, bounds.Top + (bounds.Height - size) / 2, size, size));
            }
            drawing.Pop();
        }
    }
}
