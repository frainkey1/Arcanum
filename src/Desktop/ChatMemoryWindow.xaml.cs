using System.Windows;
using System.Windows.Controls;

namespace Arcanum.Desktop;

internal partial class ChatMemoryWindow : Window
{
    private readonly ChatPersonalizationStore store;
    private readonly Func<Guid, string> scopeName;
    private readonly Action changed;

    internal ChatMemoryWindow(ChatPersonalizationStore store, Func<Guid, string> scopeName, Action changed)
    {
        this.store = store;
        this.scopeName = scopeName;
        this.changed = changed;
        InitializeComponent();
        TrySave(() =>
        {
            InstructionsText.Text = store.Instructions;
            RefreshEntries();
        });
    }

    private void RefreshEntries()
    {
        MemoryEntries.ItemsSource = store.Entries.Select(entry =>
        {
            var scope = entry.ProjectId is { } id ? scopeName(id) : "All chats";
            var kind = entry.IsStyle ? "Writing style" : "Memory";
            return new MemoryRow(entry, $"{scope} · {kind} · {entry.Text}");
        }).ToArray();
        MemoryText.Text = "";
        MemoryStatus.Text = store.Entries.Count == 0 ? "No saved memories yet." : "";
    }

    private void MemoryEntry_Changed(object sender, SelectionChangedEventArgs e)
    {
        var row = MemoryEntries.SelectedItem as MemoryRow;
        MemoryText.Text = row?.Entry.Text ?? "";
        DeleteMemoryButton.IsEnabled = row is not null;
    }

    private void NewMemory_Click(object sender, RoutedEventArgs e)
    {
        MemoryEntries.SelectedIndex = -1;
        MemoryText.Clear();
        MemoryText.Focus();
    }

    private void SaveInstructions_Click(object sender, RoutedEventArgs e) => TrySave(() =>
    {
        store.SaveInstructions(InstructionsText.Text);
        changed();
        MemoryStatus.Text = "Custom instructions saved.";
    });

    private void SaveMemory_Click(object sender, RoutedEventArgs e) => TrySave(() =>
    {
        store.SaveEntry((MemoryEntries.SelectedItem as MemoryRow)?.Entry.Id, MemoryText.Text);
        changed();
        RefreshEntries();
        MemoryStatus.Text = "Memory note saved.";
    });

    private void DeleteMemory_Click(object sender, RoutedEventArgs e)
    {
        if (MemoryEntries.SelectedItem is not MemoryRow row)
            return;
        TrySave(() =>
        {
            store.Delete(row.Entry.Id);
            changed();
            RefreshEntries();
            MemoryStatus.Text = "Memory deleted.";
        });
    }

    private void TrySave(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) { MemoryStatus.Text = error.Message; }
        catch (Exception error) when (MainWindow.IsPersonalizationFileError(error))
        {
            MemoryStatus.Text = "Arcanum couldn't read or save the memory summary.";
        }
    }

    private sealed record MemoryRow(ChatMemoryEntry Entry, string Caption);
}
