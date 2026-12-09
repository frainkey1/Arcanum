using System.Globalization;
using System.Windows;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void RefreshHappyBirthdayOption()
    {
        HappyBirthdayOption.IsEnabled = profileBirthDate.HasValue;
        HappyBirthdayOption.IsChecked = profileBirthDate.HasValue && desktopPreferences.HappyBirthdayEnabled;
    }

    private void HappyBirthday_Click(object sender, RoutedEventArgs e)
    {
        if (!profileBirthDate.HasValue)
            return;

        var previous = desktopPreferences;
        desktopPreferences = previous with { HappyBirthdayEnabled = HappyBirthdayOption.IsChecked == true };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            RefreshHappyBirthdayOption();
        }
    }

    internal string? WithBirthdaySuggestion(string? prompt, DateOnly today)
    {
        if (!desktopPreferences.HappyBirthdayEnabled || profileBirthDate is not { } birthDate)
            return prompt;

        // Search only the next five days, including birthdays across New Year's.
        for (var offset = 0; offset <= 5 && offset <= DateOnly.MaxValue.DayNumber - today.DayNumber; offset++)
        {
            var date = today.AddDays(offset);
            if (date.Month != birthDate.Month || date.Day != birthDate.Day)
                continue;

            var monthAndDay = date.ToString("MMMM d", CultureInfo.InvariantCulture);
            var suggestion = $"The user's birthday is on {monthAndDay}. A birthday wish may be a nice gesture if it fits the conversation.";
            return string.IsNullOrWhiteSpace(prompt) ? suggestion : $"{prompt}\n\n{suggestion}";
        }

        return prompt;
    }
}
