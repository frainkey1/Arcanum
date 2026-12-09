using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer archiveTimer = new() { Interval = TimeSpan.FromMinutes(15) };

    private IReadOnlySet<Guid> ReadArchivedIds() => store is SqliteConversationStore sqlite
        ? sqlite.ListArchived().Select(item => item.Id).ToHashSet()
        : new HashSet<Guid>();

    private int ArchiveAgeDays => desktopPreferences.ArchiveAge switch { 1 => 30, 2 => 90, 3 => 180, _ => 0 };

    private IReadOnlyList<Conversation> ArchiveCandidates(SqliteConversationStore sqlite, int days)
    {
        if (days <= 0)
            return [];
        return sqlite.ListArchiveCandidates(DateTimeOffset.UtcNow.AddDays(-days), selected?.Id)
            .Where(item => pendingFollowUps.All(queued => queued.ConversationId != item.Id)).ToArray();
    }

    private void ArchiveInactiveChats()
    {
        if (closing || cancellation is not null || ArchiveAgeDays == 0 || store is not SqliteConversationStore sqlite || !FlushDraft())
            return;
        PerformHistoryAction("Archive inactive chats", () =>
        {
            var candidates = ArchiveCandidates(sqlite, ArchiveAgeDays);
            foreach (var candidate in candidates)
                sqlite.SetArchived(candidate.Id, true);
            if (candidates.Count == 0)
                return;
            RefreshHistory(selected?.Id);
            RefreshSearch();
        });
    }

    private void ArchiveChat_Click(object sender, RoutedEventArgs e)
    {
        if (closing || cancellation is not null || store is not SqliteConversationStore sqlite ||
            sender is not MenuItem { Tag: Conversation item } ||
            pendingFollowUps.Any(queued => queued.ConversationId == item.Id) || !FlushDraft())
            return;
        PerformHistoryAction("Archive chat", () =>
        {
            sqlite.SetArchived(item.Id, true);
            var current = selected?.Id;
            RefreshHistory(current);
            if (current == item.Id)
                DisplaySelected();
            RefreshSearch();
        });
    }

    private void ManageArchive_Click(object sender, RoutedEventArgs e)
    {
        if (closing || cancellation is not null || store is not SqliteConversationStore sqlite || !FlushDraft())
            return;
        PerformHistoryAction("Manage archived chats", () =>
        {
            var archived = new ListBox { DisplayMemberPath = nameof(Conversation.Title), Height = 128 };
            var preview = new ListBox { DisplayMemberPath = nameof(Conversation.Title), Height = 95 };
            System.Windows.Automation.AutomationProperties.SetName(archived, "Archived chats");
            System.Windows.Automation.AutomationProperties.SetName(preview, "Eligible inactive chats");
            var restore = new Button { Content = "Restore selected chat", HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 12) };
            var filter = new TextBox { Margin = new Thickness(0, 4, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetName(filter, "Search archived chat titles");
            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new TextBlock { Text = "Search archived chat titles" });
            panel.Children.Add(filter);
            panel.Children.Add(archived);
            panel.Children.Add(restore);
            panel.Children.Add(new TextBlock { Text = ArchiveAgeDays == 0 ? "Automatic archiving is off" :
                $"Eligible for automatic archiving after {ArchiveAgeDays} days", Margin = new Thickness(0, 0, 0, 6) });
            panel.Children.Add(preview);
            var window = new Window { Owner = this, Title = "Archived chats", Content = panel, Width = 450,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                Background = (System.Windows.Media.Brush)FindResource("Page"),
                Foreground = (System.Windows.Media.Brush)FindResource("Text") };

            void RefreshLists()
            {
                archived.ItemsSource = sqlite.ListArchived()
                    .Where(item => item.Workspace == chatWorkspace &&
                        item.Title.Contains(filter.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();
                preview.ItemsSource = ArchiveCandidates(sqlite, ArchiveAgeDays);
            }
            restore.Click += (_, _) =>
            {
                if (archived.SelectedItem is not Conversation restored)
                    return;
                PerformHistoryAction("Restore chat", () =>
                {
                    sqlite.SetArchived(restored.Id, false);
                    RefreshLists();
                    RefreshHistory(selected?.Id);
                    RefreshSearch();
                });
            };
            filter.TextChanged += (_, _) => RefreshLists();
            RefreshLists();
            window.ShowDialog();
        });
    }
}
