using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class TableAnalysisView : UserControl
{
    private readonly string snapshotPath;
    private readonly string displayName;
    private readonly Action<string, string>? saveAsArtifact;
    private TableAnalysisSource? source;
    private TableAnalysisData? table;
    private TableAnalysisResult? result;
    internal string AppliedRecipe { get; private set; } = "";
    private bool changingWorksheet;

    internal TableAnalysisView(string snapshotPath, string displayName, Action<string, string>? saveAsArtifact = null)
    {
        this.snapshotPath = snapshotPath;
        this.displayName = displayName;
        this.saveAsArtifact = saveAsArtifact;
        InitializeComponent();
        SourceLocation.Text = displayName;
        SaveProjectButton.Visibility = saveAsArtifact is null ? Visibility.Collapsed : Visibility.Visible;
        FilterOperator.ItemsSource = new[]
        {
            new FilterChoice(TableFilterOperator.Contains, "Contains"),
            new FilterChoice(TableFilterOperator.Equals, "Equals"),
            new FilterChoice(TableFilterOperator.AtLeast, "At least"),
            new FilterChoice(TableFilterOperator.AtMost, "At most"),
            new FilterChoice(TableFilterOperator.IsBlank, "Is blank"),
            new FilterChoice(TableFilterOperator.IsNotBlank, "Is filled")
        };
        FilterOperator.DisplayMemberPath = nameof(FilterChoice.Label);
        FilterOperator.SelectedIndex = 0;
        Loaded += OpenSnapshot;
    }

    private async void OpenSnapshot(object sender, RoutedEventArgs eventArgs)
    {
        Loaded -= OpenSnapshot;
        TableStatus.Text = "Opening snapshot…";
        try
        {
            source = await Task.Run(() => TableAnalysisSource.Open(snapshotPath, displayName));
            WorksheetField.Visibility = RangeField.Visibility = source.IsWorkbook ? Visibility.Visible : Visibility.Collapsed;
            changingWorksheet = true;
            Worksheet.ItemsSource = source.Sheets;
            Worksheet.SelectedIndex = 0;
            changingWorksheet = false;
            await LoadSelectionAsync();
        }
        catch (Exception error) when (IsReadError(error))
        {
            TableStatus.Text = error.Message;
        }
    }

    private async void Worksheet_Changed(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (changingWorksheet || source is null || !ScopeControls.IsEnabled)
            return;
        CellRange.Clear();
        await LoadSelectionAsync();
    }

    private async void LoadTable_Click(object sender, RoutedEventArgs eventArgs) => await LoadSelectionAsync();

    private async void Range_KeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key != Key.Enter)
            return;
        eventArgs.Handled = true;
        await LoadSelectionAsync();
    }

    private async Task LoadSelectionAsync()
    {
        if (source is not { } currentSource || Worksheet.SelectedItem is not string worksheet)
            return;
        var range = CellRange.Text.Trim();
        var header = FirstRowHeader.IsChecked == true;
        table = null;
        result = null;
        ScopeControls.IsEnabled = AnalysisControls.IsEnabled = ExportControls.IsEnabled = false;
        Results.Visibility = Visibility.Hidden;
        FormulaNotice.Visibility = Visibility.Collapsed;
        SourceLocation.Text = displayName;
        TableStatus.Text = "Reading table…";
        ExportStatus.Text = "";
        try
        {
            var loaded = await Task.Run(() =>
            {
                var selection = currentSource.Read(worksheet, range, header);
                return (Table: selection, Profiles: selection.Profile());
            });
            table = loaded.Table;
            SourceLocation.Text = loaded.Table.Provenance;
            AutomationProperties.SetName(SourceLocation, loaded.Table.Provenance);
            if (currentSource.IsWorkbook)
            {
                // The default uses the populated area again after a header change.
                CellRange.ToolTip = loaded.Table.SelectedRange.Length == 0
                    ? "Enter an Excel cell range such as B3:D20."
                    : $"Current range {loaded.Table.SelectedRange}. Clear the field to use the populated cells.";
                if (range.Length > 0)
                    CellRange.Text = loaded.Table.SelectedRange;
            }
            ConfigureColumns(loaded.Table);
            ProfileGrid.ItemsSource = loaded.Profiles;
            FormulaNotice.Visibility = loaded.Table.HeaderHasFormula || loaded.Profiles.Any(profile => profile.FormulaCount > 0)
                ? Visibility.Visible : Visibility.Collapsed;
            AnalysisControls.IsEnabled = loaded.Table.Columns.Count > 0;
            ApplyAnalysis();
            Results.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (IsReadError(error))
        {
            TableStatus.Text = error.Message;
        }
        finally
        {
            ScopeControls.IsEnabled = true;
        }
    }

    private void ConfigureColumns(TableAnalysisData loaded)
    {
        RowsGrid.Columns.Clear();
        RowsGrid.Columns.Add(new DataGridTextColumn { Header = "Source row", Binding = new Binding(nameof(TableRow.SourceRow)), MinWidth = 82 });
        for (var index = 0; index < loaded.Columns.Count; index++)
        {
            RowsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = loaded.Columns[index].DisplayName,
                Binding = new Binding($"Cells[{index}].DisplayText"),
                MinWidth = 92,
                MaxWidth = 270
            });
        }
        SetChoices(FilterColumn, "All rows");
        SetChoices(GroupColumn, "No grouping");
        SetChoices(ValueColumn, "Row count");
        FilterValue.Clear();
        FilterOperator.SelectedIndex = 0;
        UpdateFilterInput();

        void SetChoices(ComboBox picker, string defaultLabel)
        {
            ColumnChoice[] choices = [new(null, defaultLabel), .. loaded.Columns.Select((column, index) => new ColumnChoice(index, column.DisplayName))];
            picker.DisplayMemberPath = nameof(ColumnChoice.Label);
            picker.ItemsSource = choices;
            picker.SelectedIndex = 0;
        }
    }

    private void FilterChoice_Changed(object sender, SelectionChangedEventArgs eventArgs) => UpdateFilterInput();

    private void UpdateFilterInput()
    {
        if (FilterValue is null)
            return;
        var hasColumn = (FilterColumn.SelectedItem as ColumnChoice)?.Index.HasValue == true;
        FilterOperator.IsEnabled = hasColumn;
        FilterValue.IsEnabled = hasColumn
            && (FilterOperator.SelectedItem as FilterChoice)?.Operator is not (TableFilterOperator.IsBlank or TableFilterOperator.IsNotBlank);
    }

    private void ApplyAnalysis_Click(object sender, RoutedEventArgs eventArgs) => ApplyAnalysis();

    private void Filter_KeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key != Key.Enter)
            return;
        eventArgs.Handled = true;
        ApplyAnalysis();
    }

    private void ApplyAnalysis()
    {
        if (table is not { } currentTable)
            return;
        var selectedFilter = (FilterColumn.SelectedItem as ColumnChoice)?.Index;
        var selectedGroup = (GroupColumn.SelectedItem as ColumnChoice)?.Index;
        var selectedValue = (ValueColumn.SelectedItem as ColumnChoice)?.Index;
        var operation = (FilterOperator.SelectedItem as FilterChoice)?.Operator ?? TableFilterOperator.Contains;
        var filter = selectedFilter is int column ? new TableFilter(column, operation, FilterValue.Text) : null;
        ExportStatus.Text = "";
        try
        {
            var analysis = currentTable.Analyze(filter, selectedGroup, selectedValue);
            result = analysis;
            var filterDescription = filter is null ? "All rows" :
                $"{currentTable.Columns[filter.ColumnIndex].DisplayName} · {FilterOperator.Text}" +
                (operation is TableFilterOperator.IsBlank or TableFilterOperator.IsNotBlank ? "" : $" · {filter.Value}");
            var groupDescription = selectedGroup is int grouping ? currentTable.Columns[grouping].DisplayName : "None";
            var measureDescription = selectedValue is int measure ? $"Sum of {currentTable.Columns[measure].DisplayName}" : "Row count";
            AppliedRecipe = $"{currentTable.Provenance}\nFilter: {filterDescription}\nGroup column: {groupDescription}\nMeasure: {measureDescription}";
            const int previewLimit = 250;
            RowsGrid.ItemsSource = analysis.Rows.Take(previewLimit).ToArray();
            var previewStatus = analysis.Rows.Count > previewLimit ? $" Showing the first {previewLimit:N0}." : "";
            TableStatus.Text = $"{analysis.Rows.Count:N0} of {currentTable.Rows.Count:N0} data rows · {currentTable.Columns.Count:N0} columns.{previewStatus}";
            SummaryGrid.ItemsSource = analysis.Groups.Select(group => new GroupDisplay(TableAnalysisData.GroupLabel(group.Label),
                group.RowCount, analysis.HasMeasure ? group.NumericCount : null, group.NumericCount > 0 ? group.Sum : null)).ToArray();
            Totals.Text = analysis.HasMeasure
                ? $"{analysis.Totals.RowCount:N0} matching rows · {analysis.Totals.NumericCount:N0} numeric values · "
                    + (analysis.Totals.NumericCount > 0 ? $"Total {analysis.Totals.Sum:G29}" : "No numeric total")
                : $"{analysis.Totals.RowCount:N0} matching rows";
            if (selectedGroup is null && currentTable.Columns.Count > 0)
                Totals.Text += ". Choose a group column for a breakdown.";
            UpdateChart(analysis);
            ExportControls.IsEnabled = currentTable.Columns.Count > 0;
        }
        catch (ArgumentException error)
        {
            TableStatus.Text = $"{error.Message} Showing the last applied results.";
            ExportControls.IsEnabled = false;
        }
        catch (OverflowException)
        {
            TableStatus.Text = "The total exceeds the numeric analysis limit. Showing the last applied results.";
            ExportControls.IsEnabled = false;
        }
    }

    private void UpdateChart(TableAnalysisResult analysis)
    {
        ChartValues.ItemsSource = analysis.Chart;
        ExportChartButton.IsEnabled = analysis.Chart.Count > 0;
        ChartValuesLabel.Visibility = ChartValues.Visibility = analysis.Chart.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ChartImage, analysis.ChartTitle);
        if (analysis.Chart.Count == 0)
        {
            ChartImage.Source = null;
            ChartCaption.Text = "No values to chart for this selection.";
        }
        else
        {
            ChartImage.Source = BuildChart(analysis.Chart, analysis.ChartTitle, table!.Provenance);
            ChartCaption.Text = analysis.ChartGroupCount > analysis.Chart.Count
                ? $"Showing the {analysis.Chart.Count} largest values by magnitude out of {analysis.ChartGroupCount:N0} groups."
                : "";
        }
        ChartCaption.Visibility = ChartCaption.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ExportRows_Click(object sender, RoutedEventArgs eventArgs) => ExportCsv(summary: false, toProject: false);
    private void ExportSummary_Click(object sender, RoutedEventArgs eventArgs) => ExportCsv(summary: true, toProject: false);
    private void SaveRowsProject_Click(object sender, RoutedEventArgs eventArgs) => ExportCsv(summary: false, toProject: true);
    private void SaveSummaryProject_Click(object sender, RoutedEventArgs eventArgs) => ExportCsv(summary: true, toProject: true);

    private void SaveProject_Click(object sender, RoutedEventArgs eventArgs)
    {
        var menu = SaveProjectButton.ContextMenu;
        menu.PlacementTarget = SaveProjectButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ExportCsv(bool summary, bool toProject)
    {
        if (table is not { } currentTable || result is not { } analysis)
            return;
        WriteExport(summary ? "summary" : "rows", "csv", "CSV documents (*.csv)|*.csv", toProject, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
            if (summary)
                TableAnalysisData.WriteSummary(writer, analysis);
            else
                currentTable.WriteRows(writer, analysis);
        });
    }

    private void ExportChart_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (result is { Chart.Count: > 0 } analysis)
            WriteExport("chart", "png", "PNG images (*.png)|*.png", toProject: false,
                stream => WriteChart(stream, analysis.Chart, analysis.ChartTitle, table!.Provenance));
    }

    private void WriteExport(string kind, string extension, string filter, bool toProject, Action<Stream> write)
    {
        var name = SuggestedName(kind, extension);
        string? temporary = null;
        try
        {
            if (toProject)
            {
                temporary = Path.Combine(Path.GetTempPath(), $"Arcanum-{Guid.NewGuid():N}.{extension}");
                using (var stream = new FileStream(temporary, FileMode.CreateNew))
                    write(stream);
                saveAsArtifact!(temporary, name);
                ExportStatus.Text = $"Saved {name} to project artifacts.";
                return;
            }
            var picker = new SaveFileDialog { FileName = name, Filter = filter, DefaultExt = extension, AddExtension = true };
            if (picker.ShowDialog(Window.GetWindow(this)) != true)
                return;
            temporary = Path.Combine(Path.GetDirectoryName(picker.FileName)!, $".Arcanum-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                write(stream);
            File.Move(temporary, picker.FileName, overwrite: true);
            temporary = null;
            ExportStatus.Text = $"Exported {Path.GetFileName(picker.FileName)}.";
        }
        catch (Exception error) when (IsReadError(error) || error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            ExportStatus.Text = $"Could not export {kind}. {error.Message}";
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private string SuggestedName(string kind, string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(displayName);
        var location = source?.IsWorkbook == true
            ? $"{Worksheet.SelectedItem} {table!.SelectedRange}".Trim()
            : table!.SelectedRange.Replace(" · ", " ");
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string($"{stem} {location}".Select(character => invalid.Contains(character) ? '-' : character).Take(120).ToArray());
        return $"{clean.TrimEnd()} {kind}.{extension}";
    }

    private static bool IsReadError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException or XmlException;

    internal static void WriteChart(Stream stream, IReadOnlyList<TableChartBar> bars, string title, string provenance)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BuildChart(bars, title, provenance)));
        encoder.Save(stream);
    }

    private static BitmapSource BuildChart(IReadOnlyList<TableChartBar> bars, string title, string provenance)
    {
        const int width = 850;
        var height = 143 + bars.Count * 36;
        var chart = new DrawingVisual();
        using (var drawing = chart.RenderOpen())
        {
            var surface = new SolidColorBrush(Color.FromRgb(248, 250, 255));
            var ink = new SolidColorBrush(Color.FromRgb(18, 26, 59));
            var muted = new SolidColorBrush(Color.FromRgb(66, 80, 118));
            var positive = new SolidColorBrush(Color.FromRgb(32, 89, 198));
            var negative = new SolidColorBrush(Color.FromRgb(156, 55, 93));
            drawing.DrawRectangle(surface, null, new Rect(0, 0, width, height));
            DrawText(title, 20, 18, 810, 22, ink, emphasized: true);
            DrawText(provenance, 20, 47, 810, 14, muted);
            var low = Math.Min(0, bars.Count == 0 ? 0 : (double)bars.Min(bar => bar.Value));
            var high = Math.Max(0, bars.Count == 0 ? 0 : (double)bars.Max(bar => bar.Value));
            var span = high - low == 0 ? 1 : high - low;
            const double chartStart = 284;
            const double chartWidth = 378;
            var zero = chartStart + (0 - low) / span * chartWidth;
            drawing.DrawLine(new Pen(muted, 1), new Point(zero, 81), new Point(zero, height - 40));
            DrawText("0", Math.Max(chartStart, zero - 4), height - 36, 22, 13, muted);
            for (var index = 0; index < bars.Count; index++)
            {
                var bar = bars[index];
                var y = 90 + index * 36;
                var end = chartStart + ((double)bar.Value - low) / span * chartWidth;
                DrawText(bar.Label, 20, y, 248, 15, ink);
                if (bar.Value != 0)
                    drawing.DrawRectangle(bar.Value < 0 ? negative : positive, null,
                        new Rect(Math.Min(end, zero), y, Math.Max(1, Math.Abs(end - zero)), 18));
                DrawText(bar.Value.ToString("G29", CultureInfo.InvariantCulture), 676, y, 156, 14, ink);
            }

            void DrawText(string value, double x, double y, double maxWidth, double size, Brush brush, bool emphasized = false)
            {
                var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                    emphasized ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
                var formatted = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, 1)
                {
                    MaxTextWidth = maxWidth,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                drawing.DrawText(formatted, new Point(x, y));
            }
        }
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(chart);
        image.Freeze();
        return image;
    }

    private sealed record ColumnChoice(int? Index, string Label);
    private sealed record FilterChoice(TableFilterOperator Operator, string Label);
    private sealed record GroupDisplay(string Label, int RowCount, int? NumericCount, decimal? Sum);
}
