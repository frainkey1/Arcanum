using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

internal partial class ModelLibraryView
{
    private Func<ModelLoadDefaults, bool>? persistModelDefaults;

    internal void ConfigureModelDefaults(ModelLoadDefaults defaults, Func<ModelLoadDefaults, bool> save)
    {
        persistModelDefaults = save;
        MinimumModelContext.Value = defaults.MinimumContext;
        CustomModelLimit.Text = defaults.CustomLimitGiB.ToString(CultureInfo.CurrentCulture);
        ModelGuardrailChoice.SelectedIndex = (int)defaults.Guardrail;
    }

    private void ModelGuardrail_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CustomModelLimitRow is null || ModelGuardrailDescription is null)
            return;
        var guardrail = (ModelLoadGuardrail)ModelGuardrailChoice.SelectedIndex;
        CustomModelLimitRow.Visibility = guardrail == ModelLoadGuardrail.Custom ? Visibility.Visible : Visibility.Collapsed;
        ModelGuardrailDescription.Text = guardrail switch
        {
            ModelLoadGuardrail.Off => "Skip the memory estimate. Large models may slow down or freeze the system.",
            ModelLoadGuardrail.Relaxed => "Reserve less memory for other apps.",
            ModelLoadGuardrail.Strict => "Reserve more memory for Windows and other apps.",
            ModelLoadGuardrail.Custom => "Keep the Balanced reserve and set a maximum combined model and projector file size.",
            _ => "Leave room for Windows and other apps during model loading."
        };
    }

    private void SaveModelDefaults_Click(object sender, RoutedEventArgs e)
    {
        var guardrail = (ModelLoadGuardrail)ModelGuardrailChoice.SelectedIndex;
        if (!double.TryParse(CustomModelLimit.Text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite, CultureInfo.CurrentCulture, out var limit) || !double.IsFinite(limit) ||
            limit is < 0.25 or > 1024)
        {
            if (guardrail == ModelLoadGuardrail.Custom)
            {
                ModelDefaultsStatus.Text = "Enter a size between 0.25 and 1,024 GiB.";
                CustomModelLimit.Focus();
                return;
            }

            limit = 8;
        }

        var defaults = new ModelLoadDefaults((int)MinimumModelContext.Value, guardrail, limit).Normalize();
        ModelDefaultsStatus.Text = persistModelDefaults?.Invoke(defaults) == true
            ? "Saved. Applies the next time a model loads."
            : "Model defaults couldn't be saved.";
    }
}
