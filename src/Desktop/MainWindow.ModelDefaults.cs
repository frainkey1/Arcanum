using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private ModelLoadDefaults? loadedModelDefaults;
    private ModelLoadDefaults CurrentModelDefaults => (desktopPreferences.ModelDefaults ?? new()).Normalize();

    private bool SaveModelLoadDefaults(ModelLoadDefaults defaults)
    {
        var previous = desktopPreferences;
        desktopPreferences = previous with { ModelDefaults = defaults };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            return false;
        }

        RefreshControls();
        return true;
    }
}
