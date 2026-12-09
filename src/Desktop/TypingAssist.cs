using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Arcanum.Desktop;

public static class TypingAssist
{
    public static readonly DependencyProperty IsTargetProperty = DependencyProperty.RegisterAttached(
        "IsTarget", typeof(bool), typeof(TypingAssist), new PropertyMetadata(false, OnTargetChanged));

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(TypingAssist),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, OnEnabledChanged));

    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached(
        "Session", typeof(Session), typeof(TypingAssist));

    public static bool GetIsTarget(DependencyObject element) => (bool)element.GetValue(IsTargetProperty);
    public static void SetIsTarget(DependencyObject element, bool value) => element.SetValue(IsTargetProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not TextBox box)
            return;
        if ((bool)args.NewValue)
            box.SetValue(SessionProperty, new Session(box));
        else if (box.GetValue(SessionProperty) is Session session)
        {
            session.Detach();
            box.ClearValue(SessionProperty);
        }
    }

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element.GetValue(SessionProperty) is Session session)
            session.ApplyEnabled();
    }

    internal static string? WordAtCaret(string text, int caret, int minimumLength = 3)
    {
        if (caret == 0 || caret < text.Length && !char.IsWhiteSpace(text[caret]))
            return null;

        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            start--;

        return EligibleWord(text, start, caret, minimumLength);
    }

    internal static (int Start, string Word)? WordAtPoint(string text, int index)
    {
        if (index < 0 || index >= text.Length || !char.IsAsciiLetter(text[index]))
            return null;
        var start = index;
        var end = index + 1;
        while (start > 0 && char.IsAsciiLetter(text[start - 1]))
            start--;
        while (end < text.Length && char.IsAsciiLetter(text[end]))
            end++;

        if (start > 0 && !char.IsWhiteSpace(text[start - 1]) && !"(\"“".Contains(text[start - 1]))
            return null;
        var suffix = end;
        while (suffix < text.Length && ".,!?;:)\"”".Contains(text[suffix]))
            suffix++;
        if (suffix < text.Length && !char.IsWhiteSpace(text[suffix]))
            return null;

        return EligibleWord(text, start, end, minimumLength: 2) is { } word ? (start, word) : null;
    }

    private static string? EligibleWord(string text, int start, int end, int minimumLength)
    {
        var length = end - start;
        if (length < minimumLength || length > 32)
            return null;
        var word = text.AsSpan(start, length);
        foreach (var letter in word)
        {
            if (!char.IsAsciiLetter(letter))
                return null;
        }

        var lineStart = start;
        while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
            lineStart--;
        var linePrefix = text.AsSpan(lineStart, start - lineStart).TrimStart();
        if (linePrefix.StartsWith("/", StringComparison.Ordinal) ||
            linePrefix.IndexOfAny("=<>}{;") >= 0)
            return null;

        var prefix = text.AsSpan(0, start);
        var inCode = false;
        while (prefix.IndexOf('\x60') is var marker && marker >= 0)
        {
            inCode = !inCode;
            prefix = prefix[(marker + 1)..];
        }
        return inCode ? null : word.ToString();
    }

    private sealed class Session
    {
        private readonly TextBox box;
        private readonly DispatcherTimer timer;
        private Popup? popup;
        private StackPanel? options;
        private string? suggestedWord;
        private string? firstSuggestion;
        private int suggestedCaret;
        private int revision;
        private int menuRequest;
        private ContextMenu? suggestionMenu;
        private readonly List<Control> menuEntries = [];

        public Session(TextBox box)
        {
            this.box = box;
            timer = new DispatcherTimer(DispatcherPriority.Background, box.Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(140) };
            timer.Tick += Suggest;
            box.PreviewTextInput += OnTextInput;
            box.PreviewKeyDown += OnKeyDown;
            box.ContextMenuOpening += OnContextMenuOpening;
            box.SelectionChanged += OnEditorChanged;
            box.TextChanged += OnEditorChanged;
            box.LostKeyboardFocus += OnLostFocus;
            box.Unloaded += OnUnloaded;
            ApplyEnabled();
        }

        public void ApplyEnabled()
        {
            var enabled = GetIsEnabled(box);
            SpellCheck.SetIsEnabled(box, enabled);
            if (!enabled)
                ClearMenuSuggestions();
            Reset();
        }

        public void Detach()
        {
            box.PreviewTextInput -= OnTextInput;
            box.PreviewKeyDown -= OnKeyDown;
            box.ContextMenuOpening -= OnContextMenuOpening;
            ClearMenuSuggestions();
            box.SelectionChanged -= OnEditorChanged;
            box.TextChanged -= OnEditorChanged;
            box.LostKeyboardFocus -= OnLostFocus;
            box.Unloaded -= OnUnloaded;
            SpellCheck.SetIsEnabled(box, false);
            Reset();
        }

        private bool CanAssist => GetIsEnabled(box) && box.IsKeyboardFocusWithin && !box.IsReadOnly && box.SelectionLength == 0;
        private bool CanShowFloatingSuggestions => box.ContextMenu is null && CanAssist;
        private static bool EnglishInput => InputLanguageManager.Current.CurrentInputLanguage.TwoLetterISOLanguageName == "en";

        private void OnTextInput(object sender, TextCompositionEventArgs args)
        {
            Reset();
            if (!CanAssist || args.Handled)
                return;
            if (args.Text == " " && EnglishInput && WordAtCaret(box.Text, box.CaretIndex) is { } word &&
                TypingLexicon.Correct(word) is { } correction && ReplaceWord(word, correction + " "))
            {
                args.Handled = true;
                return;
            }
            if (CanShowFloatingSuggestions && args.Text.Length == 1 && char.IsAsciiLetter(args.Text[0]))
                timer.Start();
        }

        private void OnKeyDown(object sender, KeyEventArgs args)
        {
            if (popup?.IsOpen != true)
                return;
            if (args.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && firstSuggestion is { } first)
                args.Handled = Accept(first);
            else if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Reset();
            }
        }

        private async void OnContextMenuOpening(object sender, ContextMenuEventArgs args)
        {
            var request = ++menuRequest;
            ClearMenuSuggestions();
            Reset();
            if (!GetIsEnabled(box) || box.IsReadOnly || box.ContextMenu is not { } menu)
                return;

            var text = box.Text;
            var keyboard = args.CursorLeft < 0 && args.CursorTop < 0;
            var index = keyboard
                ? box.CaretIndex == text.Length || char.IsWhiteSpace(text[box.CaretIndex])
                    ? box.CaretIndex - 1 : box.CaretIndex
                : box.GetCharacterIndexFromPoint(Mouse.GetPosition(box), snapToText: false);
            if (WordAtPoint(text, index) is not { } target)
                return;

            var native = box.GetSpellingError(index);
            var correction = EnglishInput ? TypingLexicon.Correct(target.Word) : null;
            if (native is null && correction is null)
                return;

            string[] candidates;
            if (correction is not null)
                candidates = [correction];
            else if (EnglishInput)
            {
                var dictionary = TypingLexicon.Words;
                var wasLoading = !dictionary.IsCompleted;
                candidates = TypingLexicon.Complete(await dictionary, target.Word).ToArray();
                if (request != menuRequest || !GetIsEnabled(box) || box.IsReadOnly || box.Text != text ||
                    !ReferenceEquals(box.ContextMenu, menu) || wasLoading && !menu.IsOpen)
                    return;
            }
            else
                candidates = [];

            if (candidates.Length == 0)
                candidates = SpellingSuggestions(native, target.Word);
            if (candidates.Length == 0)
                return;

            suggestionMenu = menu;
            foreach (var candidate in candidates)
            {
                var entry = new MenuItem { Header = candidate };
                entry.Click += (_, _) =>
                {
                    if (GetIsEnabled(box) && !box.IsReadOnly && box.Text == text)
                        ReplaceWord(target.Start, target.Word.Length, candidate);
                };
                menu.Items.Insert(menuEntries.Count, entry);
                menuEntries.Add(entry);
            }
            var separator = new Separator();
            if (box.TryFindResource("ChatMenuDivider") is Style style)
                separator.Style = style;
            menu.Items.Insert(menuEntries.Count, separator);
            menuEntries.Add(separator);
        }

        private void ClearMenuSuggestions()
        {
            if (suggestionMenu is null)
                return;
            foreach (var entry in menuEntries)
                suggestionMenu.Items.Remove(entry);
            menuEntries.Clear();
            suggestionMenu = null;
        }

        private static string[] SpellingSuggestions(SpellingError? error, string word) =>
            error?.Suggestions.Where(value => !string.Equals(value, word, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray() ?? [];

        private void OnEditorChanged(object sender, RoutedEventArgs args)
        {
            revision++;
            if (popup?.IsOpen == true)
                Hide();
        }

        private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs args) => Reset();
        private void OnUnloaded(object sender, RoutedEventArgs args) => Reset();

        private void Reset()
        {
            timer.Stop();
            revision++;
            Hide();
        }

        private void Hide()
        {
            if (popup is not null)
                popup.IsOpen = false;
        }

        private async void Suggest(object? sender, EventArgs args)
        {
            timer.Stop();
            if (!CanShowFloatingSuggestions || WordAtCaret(box.Text, box.CaretIndex) is not { } word)
                return;

            var request = revision;
            var caret = box.CaretIndex;
            string[] candidates = [];
            if (EnglishInput)
            {
                if (TypingLexicon.Correct(word) is { } correction)
                    candidates = [correction];
                else
                {
                    var dictionary = await TypingLexicon.Words;
                    if (!CanShowFloatingSuggestions || revision != request || box.CaretIndex != caret ||
                        WordAtCaret(box.Text, caret) != word)
                        return;
                    candidates = TypingLexicon.Complete(dictionary, word).ToArray();
                }
            }
            if (candidates.Length == 0)
                candidates = SpellingSuggestions(box.GetSpellingError(caret - 1), word);
            if (candidates.Length == 0)
                return;

            EnsurePopup();
            suggestedWord = word;
            suggestedCaret = caret;
            firstSuggestion = candidates[0];
            options!.Children.Clear();
            foreach (var candidate in candidates)
            {
                var button = new Button
                {
                    Content = candidate, Focusable = false, Margin = new Thickness(2),
                    Padding = new Thickness(8, 3, 8, 3),
                    ToolTip = candidate == firstSuggestion ? "Insert suggestion (Tab)" : "Insert suggestion"
                };
                AutomationProperties.SetName(button, $"Insert {candidate}");
                button.Click += (_, _) => Accept(candidate);
                options.Children.Add(button);
            }
            popup!.IsOpen = true;
        }

        private bool Accept(string suggestion)
        {
            if (!CanShowFloatingSuggestions || box.CaretIndex != suggestedCaret || suggestedWord is not { } word ||
                WordAtCaret(box.Text, box.CaretIndex) != word)
                return false;

            var appendSpace = box.CaretIndex == box.Text.Length;
            var replaced = ReplaceWord(word, appendSpace ? suggestion + " " : suggestion);
            Reset();
            return replaced;
        }

        private bool ReplaceWord(string word, string replacement) =>
            ReplaceWord(box.CaretIndex - word.Length, word.Length, replacement);

        private bool ReplaceWord(int start, int length, string replacement)
        {
            if (box.MaxLength > 0 && box.Text.Length - length + replacement.Length > box.MaxLength)
                return false;
            using (box.DeclareChangeBlock())
            {
                box.Select(start, length);
                box.SelectedText = replacement;
                box.CaretIndex = start + replacement.Length;
            }
            return true;
        }

        private void EnsurePopup()
        {
            if (popup is not null)
                return;
            options = new StackPanel { Orientation = Orientation.Horizontal };
            var surface = new Border
            {
                Child = options, CornerRadius = new CornerRadius(10), Padding = new Thickness(3),
                BorderThickness = new Thickness(1)
            };
            surface.SetResourceReference(Border.BackgroundProperty, "Panel");
            surface.SetResourceReference(Border.BorderBrushProperty, "Line");
            AutomationProperties.SetName(surface, "Typing suggestions");
            popup = new Popup { PlacementTarget = box, Placement = PlacementMode.Top, AllowsTransparency = true, Child = surface };
        }
    }
}
