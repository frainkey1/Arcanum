using System.Windows;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly string[] ReasoningLabels = ["Fast", "Light", "Balanced", "Deep", "Extended", "Maximum"];
    private readonly Dictionary<string, ReasoningEffort> reasoningByModel = new(StringComparer.OrdinalIgnoreCase);
    private string? reasoningModelPath;
    private bool updatingReasoningSlider;
    private int reasoningCardRevision;

    private ReasoningEffort ReplyEffort(string path) =>
        reasoningByModel.GetValueOrDefault(path, LlamaWorker.DefaultReasoningEffort);

    private async void OpenReasoningCard_Click(object sender, RoutedEventArgs e)
    {
        var path = EffectiveChatModelPath;
        var revision = ++reasoningCardRevision;
        reasoningModelPath = null;
        ModelSelectionCard.Visibility = Visibility.Collapsed;
        ReasoningCard.Visibility = Visibility.Visible;
        ReasoningModelLabel.Text = path is null ? "Choose a model first" : ChatModelDisplayName(path);
        ReasoningControls.Visibility = Visibility.Collapsed;
        ReasoningStatus.Text = path is null ? "" : "Checking model support…";
        ReasoningBackButton.Focus();
        if (path is null)
            return;

        var activeWorker = worker;
        var supported = activeWorker is not null && WorkerMatches(path)
            ? activeWorker.SupportsReasoningEffort
            : await Task.Run(() =>
            {
                var model = ModelLibrary.Inspect(path);
                return model.State == LocalModelState.Available && model.SupportsReasoningEffort;
            });
        if (!ModelMenu.IsOpen || revision != reasoningCardRevision ||
            !string.Equals(path, EffectiveChatModelPath, StringComparison.OrdinalIgnoreCase))
            return;
        ReasoningStatus.Text = supported ? "" : "Reasoning levels are unavailable for this model.";
        if (!supported)
            return;

        reasoningModelPath = path;
        SetReasoningSlider(ReplyEffort(path));
        ReasoningControls.Visibility = Visibility.Visible;
        ReasoningSlider.Focus();
    }

    private void ShowModelSelectionCard()
    {
        reasoningCardRevision++;
        reasoningModelPath = null;
        ReasoningCard.Visibility = Visibility.Collapsed;
        ModelSelectionCard.Visibility = Visibility.Visible;
    }

    private void ReasoningBack_Click(object sender, RoutedEventArgs e)
    {
        ShowModelSelectionCard();
        OpenReasoningCardButton.Focus();
    }

    private void ResetReasoning_Click(object sender, RoutedEventArgs e) =>
        ReasoningSlider.Value = (int)LlamaWorker.DefaultReasoningEffort;

    private void ReasoningSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingReasoningSlider || reasoningModelPath is not { } path)
            return;
        var next = (ReasoningEffort)(int)e.NewValue;
        var previous = ReplyEffort(path);
        if (!Enum.IsDefined(next) || next == previous)
            return;
        SetReasoningPreference(path, next);
        if (!SavePreferences())
        {
            SetReasoningPreference(path, previous);
            SetReasoningSlider(previous);
            ReasoningStatus.Text = "Windows could not save the reasoning level.";
            return;
        }
        ReasoningStatus.Text = "";
        ReasoningLevelLabel.Text = ReasoningLabels[(int)next];
    }

    private void SetReasoningSlider(ReasoningEffort effort)
    {
        updatingReasoningSlider = true;
        ReasoningSlider.Value = (int)effort;
        ReasoningLevelLabel.Text = ReasoningLabels[(int)effort];
        updatingReasoningSlider = false;
    }

    private void SetReasoningPreference(string path, ReasoningEffort effort)
    {
        if (effort == LlamaWorker.DefaultReasoningEffort)
            reasoningByModel.Remove(path);
        else
            reasoningByModel[path] = effort;
    }
}
