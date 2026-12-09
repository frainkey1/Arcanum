using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private BrowserExtensionOptionsDialog? extensionOptionsDialog;

    private Uri? GetExtensionOptionsAddress(CoreWebView2BrowserExtension extension)
    {
        var source = ReadChromeStorePath(extension.Id);
        return extension.IsEnabled && source is not null ? BrowserExtensionOptionsDialog.FindAddress(extension.Id, source) : null;
    }

    private Button? CreateExtensionOptionsButton(CoreWebView2BrowserExtension extension)
    {
        if (GetExtensionOptionsAddress(extension) is not { } address)
            return null;
        var button = new Button { Content = "Options…", Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(button, $"Options for {extension.Name}");
        button.Click += (_, _) => OpenBrowserExtensionOptions(extension.Name, address);
        return button;
    }

    private void OpenBrowserExtensionOptions(string name, Uri address)
    {
        if (closing || extensionOperation is not null || extensionOptionsDialog is not null)
            return;
        extensionOptionsDialog = new BrowserExtensionOptionsDialog(this, name, address, GetBrowserEnvironmentAsync);
        try { extensionOptionsDialog.ShowDialog(); }
        finally { extensionOptionsDialog = null; }
    }
}
