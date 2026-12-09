using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class OfficeMediaView : UserControl
{
    private readonly Func<OfficeDraftKind, string, string, CancellationToken, Task<OfficeDraft>> generate;
    private OfficeDraft? draft;
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;

    internal OfficeMediaView(Func<OfficeDraftKind, string, string, CancellationToken, Task<OfficeDraft>> generate)
    {
        this.generate = generate;
        InitializeComponent();
    }

    private OfficeDraftKind Kind => OfficeFormat.SelectedIndex == 1 ? OfficeDraftKind.Workbook : OfficeDraftKind.Presentation;

    internal Task StopAsync()
    {
        job?.Cancel();
        return operation;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => job?.Cancel();

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewPanel is null)
            return;
        var workbook = Kind == OfficeDraftKind.Workbook;
        ImportTable.Visibility = workbook ? Visibility.Visible : Visibility.Collapsed;
        WorkbookOptions.Visibility = ImportTable.Visibility;
        SaveOffice.Content = workbook ? "Save Excel…" : "Save PowerPoint…";
        PreviewPanel.Visibility = Visibility.Collapsed;
        OfficeStatus.Text = "";
        draft = null;
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        var title = OfficeTitle.Text.Trim();
        var brief = OfficeBrief.Text.Trim();
        if (title.Length == 0 || brief.Length == 0)
        {
            OfficeStatus.Text = "Enter a title and instructions.";
            return;
        }
        await GenerateDraftAsync(title, brief);
    }

    internal Task GenerateDraftAsync(string title, string brief) => RunAsync("Generating Office draft…", async token =>
    {
        var result = await generate(Kind, title, brief, token);
        ShowDraft(result);
        return "Draft ready to export.";
    });

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open a CSV table", Filter = "CSV tables (*.csv)|*.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await ImportCsvAsync(dialog.FileName);
    }

    internal Task ImportCsvAsync(string path) => RunAsync("Reading table…", async token =>
    {
        var result = await Task.Run(() => OfficeDraft.FromCsv(path, token), token);
        OfficeTitle.Text = result.Title;
        ShowDraft(result);
        return "CSV imported. The first row supplies the headers.";
    });

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (draft is not { } result)
            return;
        var workbook = result.Kind == OfficeDraftKind.Workbook;
        var extension = workbook ? ".xlsx" : ".pptx";
        var dialog = new SaveFileDialog
        {
            Title = workbook ? "Save Excel workbook" : "Save PowerPoint presentation",
            FileName = new string(result.Title.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '-' : character).ToArray()),
            Filter = workbook ? "Excel workbook (*.xlsx)|*.xlsx" : "PowerPoint presentation (*.pptx)|*.pptx",
            DefaultExt = extension, AddExtension = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await ExportAsync(dialog.FileName);
    }

    internal Task ExportAsync(string path) => RunAsync("Saving Office file…", async token =>
    {
        if (draft is not { } result)
            throw new InvalidOperationException("Generate a draft or import a table first.");
        var totals = OfficeTotals.IsChecked == true;
        var chart = OfficeChart.IsChecked == true;
        await Task.Run(() => ArtifactExports.WriteOffice(path, result, totals, chart), token);
        return $"Saved {Path.GetFileName(path)}.";
    }, canCancel: false);

    private void ShowDraft(OfficeDraft result)
    {
        draft = result;
        PreviewPanel.Visibility = Visibility.Visible;
        if (result.Kind == OfficeDraftKind.Presentation)
        {
            PreviewHeading.Text = $"{result.Slides.Count + 1} slides · includes title slide";
            OfficePreview.Text = result.Title + "\n\n" + string.Join("\n\n", result.Slides.Select((slide, i) =>
                $"{i + 2}. {slide.Title}\n" + string.Join("\n", slide.Bullets.Select(point => "• " + point)) +
                (slide.Notes.Length == 0 ? "" : "\nNotes: " + slide.Notes)));
            return;
        }

        PreviewHeading.Text = $"{result.Rows.Count:N0} rows · {result.Columns.Count} columns";
        var numeric = result.NumericColumns;
        OfficeTotals.IsEnabled = numeric.Count > 0;
        OfficeChart.IsEnabled = result.CanChart;
        OfficePreview.Text = string.Join("  |  ", result.Columns) + "\n" +
            string.Join("\n", result.Rows.Take(12).Select(row => string.Join("  |  ", row.Select(PreviewCell)))) +
            (result.Rows.Count > 12 ? $"\n… {result.Rows.Count - 12:N0} additional rows" : "");

        static string PreviewCell(OfficeCell cell)
        {
            if (cell.Kind == TableCellKind.Boolean)
                return cell.Value == "1" ? "TRUE" : "FALSE";
            return cell.Value.Length <= 90 ? cell.Value : cell.Value[..90] + "…";
        }
    }

    private Task RunAsync(string status, Func<CancellationToken, Task<string>> task, bool canCancel = true)
    {
        if (job is not null)
            return operation;
        var stop = new CancellationTokenSource();
        job = stop;
        Fields.IsEnabled = false;
        StopOffice.IsEnabled = canCancel;
        OfficeStatus.Text = status;
        OfficeJobProgress.Value = 0;
        OfficeJobProgress.IsIndeterminate = true;
        OfficeJobProgress.Visibility = Visibility.Visible;
        operation = ExecuteAsync();
        return operation;

        async Task ExecuteAsync()
        {
            await Task.Yield();
            try { OfficeStatus.Text = await task(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { OfficeStatus.Text = "Stopped."; }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) || error is TimeoutException)
            {
                OfficeStatus.Text = error.Message;
            }
            finally
            {
                job = null;
                stop.Dispose();
                Fields.IsEnabled = true;
                StopOffice.IsEnabled = false;
                OfficeJobProgress.Visibility = Visibility.Collapsed;
            }
        }
    }
}

