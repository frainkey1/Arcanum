using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

internal partial class PermissionsView : UserControl
{
    private readonly ProjectPermissionStore permissions;
    private readonly Func<Guid, string> projectName;
    private readonly Func<(bool Enabled, int Volume)> readReplySound;
    private readonly Action<bool, int> saveReplySound;
    private bool refreshingReplySound;

    internal PermissionsView(ProjectPermissionStore permissions, Func<Guid, string> projectName,
        Func<(bool Enabled, int Volume)> readReplySound, Action<bool, int> saveReplySound)
    {
        this.permissions = permissions;
        this.projectName = projectName;
        this.readReplySound = readReplySound;
        this.saveReplySound = saveReplySound;
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void Refresh()
    {
        try
        {
            RefreshReplySound();
            FullAccessToggle.IsChecked = permissions.IsFullAccessEnabled;
            Policies.Children.Clear();
            foreach (var capability in Enum.GetValues<ProjectCapability>())
            {
                var toggle = new CheckBox
                {
                    Content = ProjectPermissionStore.DisplayName(capability), IsChecked = permissions.IsEnabled(capability),
                    Margin = new Thickness(0, 2, 14, 7)
                };
                toggle.SetResourceReference(ForegroundProperty, "Text");
                toggle.Click += (_, _) => Apply(() => permissions.SetEnabled(capability, toggle.IsChecked == true));
                Policies.Children.Add(toggle);
            }

            GrantList.ItemsSource = permissions.Grants().Select(grant => new GrantRow(grant.Id,
                $"{projectName(grant.ProjectId)} · {ProjectPermissionStore.DisplayName(grant.Capability)} · {grant.Resource}")).ToArray();
            ActivityList.ItemsSource = permissions.Activity().Take(100).Select(item =>
                $"{item.Time:g} · {(item.ProjectId is { } id ? projectName(id) : "App")} · " +
                $"{ProjectPermissionStore.DisplayName(item.Capability)} · {item.Message}").ToArray();
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    private void FullAccess_Click(object sender, RoutedEventArgs e)
    {
        var enabled = FullAccessToggle.IsChecked == true;
        try
        {
            permissions.SetFullAccess(enabled);
            Status.Text = "";
            Refresh();
        }
        catch (Exception error)
        {
            FullAccessToggle.IsChecked = !enabled;
            Status.Text = error.Message;
        }
    }

    private void RefreshReplySound()
    {
        var (enabled, volume) = readReplySound();
        refreshingReplySound = true;
        ReplySoundToggle.IsChecked = enabled;
        ReplySoundVolume.Value = volume;
        ReplySoundVolume.IsEnabled = enabled;
        refreshingReplySound = false;
    }

    private void ReplySound_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || refreshingReplySound)
            return;
        try
        {
            saveReplySound(ReplySoundToggle.IsChecked == true, (int)ReplySoundVolume.Value);
            Status.Text = "";
        }
        catch (InvalidOperationException error)
        {
            RefreshReplySound();
            Status.Text = error.Message;
        }
        ReplySoundVolume.IsEnabled = ReplySoundToggle.IsChecked == true;
    }

    private void Apply(Action edit)
    {
        try
        {
            edit();
            Refresh();
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    private void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (GrantList.SelectedItem is GrantRow row)
            Apply(() => permissions.Revoke(row.Id));
    }

    private sealed record GrantRow(Guid Id, string Label);
}
