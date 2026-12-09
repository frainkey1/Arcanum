using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private const string BackupFilter = "Arcanum data backup (*.arcanum.zip)|*.arcanum.zip";
    private const string ImportBackupFilter = "Arcanum and LocalChat backups|*.arcanum.zip;*.localchat.zip";

    private void RefreshDataBackupControls()
    {
        var pending = ArcanumDataBackup.HasPendingRestore(DataDirectory);
        ImportDataButton.IsEnabled = !pending;
        if (pending)
            DataBackupStatus.Text = "Backup verified. Close and reopen Arcanum to restore it.";
    }

    private void ExportData_Click(object sender, RoutedEventArgs e)
    {
        if (!CanTransferData() || !FlushDraft())
            return;
        var picker = new SaveFileDialog
        {
            Title = "Export Arcanum data", Filter = BackupFilter,
            FileName = $"Arcanum-{DateTime.Now:yyyy-MM-dd}.arcanum.zip",
            AddExtension = true, DefaultExt = ".arcanum.zip", OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != true)
            return;
        RunDataTransfer("Exporting Arcanum data", token => ArcanumDataBackup.Export(DataDirectory, picker.FileName, token),
            "Backup exported.");
    }

    private void ImportData_Click(object sender, RoutedEventArgs e)
    {
        if (!CanTransferData() || ArcanumDataBackup.HasPendingRestore(DataDirectory))
            return;
        var picker = new OpenFileDialog
        {
            Title = "Import Arcanum data", Filter = ImportBackupFilter, CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true)
            return;
        if (MessagePrompt.Show(this,
                "The backup will replace your Arcanum data when you reopen the app. Your previous data folder will be kept. Only restore a backup you trust.",
                "Restore Arcanum data?", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        RunDataTransfer("Verifying Arcanum backup", token => ArcanumDataBackup.StageImport(DataDirectory, picker.FileName, token),
            "Backup verified. Close and reopen Arcanum to restore it.");
    }

    private bool CanTransferData()
    {
        if (!closing && cancellation is null && !LocalRuntimeBusy && !runtimeMaintenanceOpen)
            return true;
        DataBackupStatus.Text = "Wait for the current local job to finish.";
        return false;
    }

    private void RunDataTransfer(string title, Action<CancellationToken> transfer, string success)
    {
        using var stop = new CancellationTokenSource();
        var completed = false;
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right };
        var progress = new ProgressBar { IsIndeterminate = true, Height = 5, Margin = new Thickness(0, 0, 0, 16) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(progress);
        panel.Children.Add(cancel);
        var dialog = new Window
        {
            Owner = this, Title = title, Content = panel, Width = 400, SizeToContent = SizeToContent.Height,
            ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("Page")
        };

        cancel.Click += (_, _) => RequestStop();
        dialog.Closing += (_, e) =>
        {
            e.Cancel = !completed;
            if (!completed)
                RequestStop();
        };
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                await Task.Run(() => transfer(stop.Token));
                DataBackupStatus.Text = success;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                DataBackupStatus.Text = "Data transfer canceled.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                                       JsonException or SqliteException or ArgumentException or NotSupportedException)
            {
                DataBackupStatus.Text = $"Data transfer failed. {error.Message}";
            }
            finally
            {
                completed = true;
                dialog.Close();
            }
        };
        dialog.ShowDialog();
        RefreshDataBackupControls();

        void RequestStop()
        {
            stop.Cancel();
            cancel.IsEnabled = false;
            dialog.Title = "Canceling data transfer…";
        }
    }
}
