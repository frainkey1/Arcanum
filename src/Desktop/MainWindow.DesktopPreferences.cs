using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private DesktopPreferences desktopPreferences = new();
    private bool readingDesktopPreferences;
    private bool closingFromShortcut;
    private bool quittingFromTray;
    private HwndSource? shortcutSource;
    private System.Windows.Forms.NotifyIcon? trayIcon;
    private Window? quickChat;
    private int registeredQuickChat;

    private string DataDirectory => Path.GetDirectoryName(Path.GetFullPath(preferencesFile))!;
    private string DefaultStandaloneFiles => Path.Combine(DataDirectory, "ChatFiles");
    private string StandaloneFilesRoot => desktopPreferences.StandaloneFiles ?? DefaultStandaloneFiles;

    private void GeneralSettings_Click(object sender, RoutedEventArgs e)
    {
        ReadStartupRegistration();
        ShowPage(GeneralSettingsView);
    }

    private void ComposerSettings_Click(object sender, RoutedEventArgs e) => ShowPage(ComposerSettingsView);

    private void ShowStoredDesktopPreferences()
    {
        readingDesktopPreferences = true;
        StartNewChatOption.IsChecked = desktopPreferences.StartNewChat;
        RememberWindowOption.IsChecked = desktopPreferences.RememberWindow;
        CloseConfirmationOption.SelectedIndex = Math.Clamp(desktopPreferences.CloseConfirmation, 0, 2);
        TrayOption.IsChecked = desktopPreferences.UseTray;
        QuickChatOption.SelectedIndex = Math.Clamp(desktopPreferences.QuickChat, 0, 2);
        ExpandedContentOption.IsChecked = desktopPreferences.ExpandContent;
        FileOpenerOption.SelectedIndex = desktopPreferences.OpenFilesInWindows ? 1 : 0;
        TerminalShellOption.SelectedIndex = desktopPreferences.UseCommandPrompt ? 1 : 0;
        PlainComposerOption.IsChecked = desktopPreferences.PlainComposer;
        TypingAssistOption.IsChecked = desktopPreferences.TypingAssistance;
        ContextMeterOption.IsChecked = desktopPreferences.ShowContextUsage;
        SendShortcutOption.SelectedIndex = desktopPreferences.ControlEnterSends ? 1 : 0;
        FollowUpOption.SelectedIndex = desktopPreferences.PreferSteer ? 1 : 0;
        ArchiveAgeOption.SelectedIndex = Math.Clamp(desktopPreferences.ArchiveAge, 0, 3);
        PerformanceProfileOption.SelectedIndex = Math.Clamp(desktopPreferences.Performance, 0, 2);
        EngineLogOption.SelectedIndex = Math.Clamp(desktopPreferences.EngineLog, 0, 2);
        StandaloneFilesLocation.Text = StandaloneFilesRoot;
        readingDesktopPreferences = false;
        BrowserSearchSuggestions.SetIsEnabled(this, desktopPreferences.BrowserSearchPredictions);
        UpdateComposerPreferences();
    }

    private void DesktopChoice_Changed(object sender, SelectionChangedEventArgs e) => ApplyDesktopPreferences();
    private void DesktopOption_Changed(object sender, RoutedEventArgs e) => ApplyDesktopPreferences();

    private void ApplyDesktopPreferences()
    {
        if (!ready || readingDesktopPreferences || closing)
            return;

        var previous = desktopPreferences;
        var requested = desktopPreferences with
        {
            StartNewChat = StartNewChatOption.IsChecked == true,
            RememberWindow = RememberWindowOption.IsChecked == true,
            CloseConfirmation = CloseConfirmationOption.SelectedIndex,
            UseTray = TrayOption.IsChecked == true,
            QuickChat = QuickChatOption.SelectedIndex,
            ExpandContent = ExpandedContentOption.IsChecked == true,
            OpenFilesInWindows = FileOpenerOption.SelectedIndex == 1,
            UseCommandPrompt = TerminalShellOption.SelectedIndex == 1,
            PlainComposer = PlainComposerOption.IsChecked == true,
            TypingAssistance = TypingAssistOption.IsChecked == true,
            ShowContextUsage = ContextMeterOption.IsChecked == true,
            ControlEnterSends = SendShortcutOption.SelectedIndex == 1,
            PreferSteer = FollowUpOption.SelectedIndex == 1,
            ArchiveAge = ArchiveAgeOption.SelectedIndex,
            Performance = PerformanceProfileOption.SelectedIndex,
            EngineLog = EngineLogOption.SelectedIndex
        };
        var shortcutChanged = requested.QuickChat != previous.QuickChat;
        if (shortcutChanged && !TrySetQuickChat(requested.QuickChat))
        {
            ShowStoredDesktopPreferences();
            GeneralSettingsStatus.Text = "This shortcut is unavailable. Choose another shortcut.";
            return;
        }
        desktopPreferences = requested;
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            if (shortcutChanged)
                TrySetQuickChat(previous.QuickChat);
            ShowStoredDesktopPreferences();
            GeneralSettingsStatus.Text = ComposerSettingsStatus.Text = "Settings could not be saved.";
            return;
        }
        ApplyTrayPreference();
        UpdateRuntimePreferenceDescription();
        UpdateComposerPreferences();
        GeneralSettingsStatus.Text = ComposerSettingsStatus.Text = "";
    }

    private void InitializeDesktopServices()
    {
        shortcutSource = PresentationSource.FromVisual(this) as HwndSource;
        shortcutSource?.AddHook(DesktopWindowMessage);
        if (!TrySetQuickChat(desktopPreferences.QuickChat))
            GeneralSettingsStatus.Text = "The saved Quick Chat shortcut is unavailable.";
        ApplyTrayPreference();
        archiveTimer.Tick += (_, _) => ArchiveInactiveChats();
        archiveTimer.Start();
        ArchiveInactiveChats();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && desktopPreferences.UseTray && trayIcon is not null)
                Hide();
        };
    }

    private void RestoreSavedWindow()
    {
        if (!desktopPreferences.RememberWindow || desktopPreferences.SavedWindow is not { } bounds)
            return;
        var work = SystemParameters.WorkArea;
        if (!double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top))
            return;
        Width = Math.Clamp(bounds.Width, MinWidth, Math.Max(MinWidth, work.Width));
        Height = Math.Clamp(bounds.Height, MinHeight, Math.Max(MinHeight, work.Height));
        Left = Math.Clamp(bounds.Left, work.Left, Math.Max(work.Left, work.Right - Width));
        Top = Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
        if (bounds.Maximized)
            WindowState = WindowState.Maximized;
    }

    private void SaveCurrentWindow()
    {
        var bounds = RestoreBounds;
        RememberWorkspaceChat();
        desktopPreferences = desktopPreferences with
        {
            SidebarCollapsed = sidebarCollapsed,
            SavedWindow = desktopPreferences.RememberWindow && !bounds.IsEmpty
                ? new DesktopWindowBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized)
                : null
        };
        SavePreferences();
    }

    private void ApplyTrayPreference()
    {
        if (!desktopPreferences.UseTray)
        {
            trayIcon?.Dispose();
            trayIcon = null;
            return;
        }
        if (trayIcon is not null)
            return;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Arcanum", null, (_, _) => Dispatcher.InvokeAsync(BringMainWindowForward));
        menu.Items.Add("Quick Chat", null, (_, _) => Dispatcher.InvokeAsync(OpenQuickChat));
        menu.Items.Add("Quit Arcanum", null, (_, _) => Dispatcher.InvokeAsync(() =>
        {
            quittingFromTray = true;
            Close();
            quittingFromTray = false;
        }));
        trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "Arcanum", Icon = System.Drawing.SystemIcons.Application, ContextMenuStrip = menu, Visible = true
        };
        trayIcon.DoubleClick += (_, _) => Dispatcher.InvokeAsync(BringMainWindowForward);
        trayIcon.Disposed += (_, _) => menu.Dispose();
    }

    private void BringMainWindowForward()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OpenQuickChat()
    {
        if (closing)
            return;
        if (quickChat is { } current)
        {
            current.Activate();
            return;
        }
        var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 85,
            Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(8) };
        TypingAssist.SetIsTarget(input, true);
        System.Windows.Data.BindingOperations.SetBinding(input, TypingAssist.IsEnabledProperty,
            new System.Windows.Data.Binding { Source = this, Path = new PropertyPath("(0)", TypingAssist.IsEnabledProperty) });
        System.Windows.Automation.AutomationProperties.SetName(input, "Quick Chat draft");
        var open = new Button { Content = "Open in composer", HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(input);
        panel.Children.Add(open);
        var window = new Window { Title = "Arcanum · Quick Chat", Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = (System.Windows.Media.Brush)FindResource("Page"),
            Content = panel, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        quickChat = window;
        window.Closed += (_, _) => quickChat = null;
        open.Click += (_, _) =>
        {
            BringMainWindowForward();
            ShowPage(ChatView);
            RevealComposer();
            if (!string.IsNullOrWhiteSpace(input.Text))
                Composer.AppendText(Composer.Text.Length == 0 ? input.Text : "\n\n" + input.Text);
            Composer.CaretIndex = Composer.Text.Length;
            window.Close();
            Composer.Focus();
        };
        window.Show();
        input.Focus();
    }

    private bool TrySetQuickChat(int selection)
    {
        if (shortcutSource is null)
            return selection == 0;
        if (selection == registeredQuickChat)
            return true;
        var hwnd = shortcutSource.Handle;
        var previous = registeredQuickChat;
        if (previous != 0)
            UnregisterHotKey(hwnd, 41);
        registeredQuickChat = 0;
        if (selection == 0)
            return true;
        if (RegisterHotKey(hwnd, 41, QuickChatModifiers(selection), 0x4C))
        {
            registeredQuickChat = selection;
            return true;
        }
        if (previous != 0 && RegisterHotKey(hwnd, 41, QuickChatModifiers(previous), 0x4C))
            registeredQuickChat = previous;
        return false;
    }

    private static uint QuickChatModifiers(int selection) => 0x4003u | (selection == 2 ? 0x0004u : 0u);

    private nint DesktopWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam == 41)
        {
            handled = true;
            OpenQuickChat();
        }
        return 0;
    }

    private void DisposeDesktopServices()
    {
        archiveTimer.Stop();
        DisposeSidebarInfo();
        quickChat?.Close();
        trayIcon?.Dispose();
        TrySetQuickChat(0);
        shortcutSource?.RemoveHook(DesktopWindowMessage);
    }

    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupEntry = "Arcanum";

    private void ReadStartupRegistration()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
            readingDesktopPreferences = true;
            StartupRegistrationOption.IsChecked = key?.GetValue(StartupEntry) is string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        {
            GeneralSettingsStatus.Text = "Windows did not allow reading startup settings.";
        }
        finally { readingDesktopPreferences = false; }
    }

    private void StartupRegistration_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || readingDesktopPreferences)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (StartupRegistrationOption.IsChecked == true && Environment.ProcessPath is { } executable)
                key.SetValue(StartupEntry, $"\"{executable}\" --data-dir \"{DataDirectory.TrimEnd(Path.DirectorySeparatorChar)}\"");
            else
                key.DeleteValue(StartupEntry, throwOnMissingValue: false);
            GeneralSettingsStatus.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ReadStartupRegistration();
            GeneralSettingsStatus.Text = "Windows did not allow changing startup settings.";
        }
    }

    private void OpenStartupApps_Click(object sender, RoutedEventArgs e) =>
        TryOpenFromDesktop("ms-settings:startupapps");

    private void OpenLicenses_Click(object sender, RoutedEventArgs e) =>
        TryOpenFromDesktop(Path.Combine(App.InstallDirectory, "licenses"));

    private bool TryOpenFromDesktop(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            GeneralSettingsStatus.Text = ChatStatus.Text = "Windows could not open the selected item.";
            return false;
        }
    }

    private void ChooseStandaloneFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder for new standalone chat files" };
        if (dialog.ShowDialog(this) == true)
            SaveStandaloneFolder(dialog.FolderName);
    }

    private void ResetStandaloneFolder_Click(object sender, RoutedEventArgs e) => SaveStandaloneFolder(null);

    private void SaveStandaloneFolder(string? folder)
    {
        var previous = desktopPreferences;
        desktopPreferences = desktopPreferences with { StandaloneFiles = folder };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            GeneralSettingsStatus.Text = "The chat files folder could not be saved.";
        }
        else
            GeneralSettingsStatus.Text = "The folder applies to new standalone chats.";
        StandaloneFilesLocation.Text = StandaloneFilesRoot;
    }

    private string GetChatFolder()
    {
        var project = EffectiveProject();
        if (project is not null)
            return Path.Combine(DataDirectory, "ProjectFiles", project.Id.ToString("N"));
        if (selected is not { } current)
            return StandaloneFilesRoot;
        if (desktopPreferences.StandaloneChatFolders?.TryGetValue(current.Id, out var root) != true)
            root = DefaultStandaloneFiles;
        return Path.Combine(root ?? DefaultStandaloneFiles, current.Id.ToString("N"));
    }

    private void RememberNewChatFolder(Guid id)
    {
        if (projectFilter is not null || desktopPreferences.StandaloneFiles is not { } root)
            return;
        var folders = desktopPreferences.StandaloneChatFolders ?? [];
        folders[id] = root;
        desktopPreferences = desktopPreferences with { StandaloneChatFolders = folders };
        if (!SavePreferences())
            ChatStatus.Text = "The chat’s files folder could not be saved.";
    }

    private void OpenExternalChatTerminal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Directory.CreateDirectory(GetChatFolder()).FullName;
            var shell = desktopPreferences.UseCommandPrompt
                ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                : Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            Process.Start(new ProcessStartInfo(shell) { WorkingDirectory = folder, UseShellExecute = true })?.Dispose();
            GeneralSettingsStatus.Text = folder;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            GeneralSettingsStatus.Text = "The selected shell or chat folder could not be opened.";
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);

    private sealed record DesktopWindowBounds(double Left, double Top, double Width, double Height, bool Maximized);

    private sealed record DesktopPreferences(
        bool StartNewChat = false, bool RememberWindow = true, bool UseTray = false, int CloseConfirmation = 0, int QuickChat = 0,
        bool ExpandContent = false, bool OpenFilesInWindows = false, bool UseCommandPrompt = false, string? StandaloneFiles = null,
        bool PlainComposer = true, bool ShowContextUsage = true, bool ControlEnterSends = false, bool PreferSteer = false,
        Guid? LastChat = null, bool SidebarCollapsed = false, DesktopWindowBounds? SavedWindow = null,
        Dictionary<Guid, string>? StandaloneChatFolders = null, int ArchiveAge = 0,
        int Performance = 0, int EngineLog = 0, bool ReplyNotificationEnabled = true, int ReplyNotificationVolume = 50,
        bool RuntimeAutoUpdate = false, bool RuntimeUpdateMonthly = false,
        DateTimeOffset? CpuRuntimeUpdateCheck = null, DateTimeOffset? VulkanRuntimeUpdateCheck = null,
        bool HappyBirthdayEnabled = true, bool ShowSidebarInfo = true,
        bool ShowSidebarTime = true, bool ShowSidebarDate = true, bool ShowSidebarWeather = false,
        SidebarWeatherLocation? SidebarWeatherPlace = null, bool? SidebarFahrenheit = null,
        ModelLoadDefaults? ModelDefaults = null, bool ChatMemoryEnabled = false,
        bool ChatToolMemoryEnabled = false, bool ChatWritingStyleEnabled = false,
        bool AllowModelBrowser = false, bool UseBrowserSiteTools = true, bool BrowserDevTools = false, bool LightTheme = false,
        bool TypingAssistance = true, bool BrowserSearchPredictions = true,
        IntroductionStyle ChatIntroduction = IntroductionStyle.Workspace,
        IntroductionStyle CodeIntroduction = IntroductionStyle.Workspace,
        IntroductionStyle WorkIntroduction = IntroductionStyle.Workspace,
        bool AppAutoUpdate = false, bool AppUpdateMonthly = false,
        DateTimeOffset? AppUpdateCheck = null, string? LatestAppRelease = null,
        string[]? PinnedBrowserExtensions = null);
}
