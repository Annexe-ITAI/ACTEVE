using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using EAN.Client.Avalonia.Platform;
using System.Diagnostics;
using System.Text.Json;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private sealed class DesktopPreferences
    {
        public bool StartMinimized { get; set; }
        public bool CloseToTray { get; set; }
    }
    private static string DesktopFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACTEVE", "Avalonia", "desktop.json");
    private DesktopPreferences _desktop = new();
    private TrayIcon? _desktopTray;
    private readonly List<NativeMenuItem> _trayModes = new();
    private DispatcherTimer? _desktopTimer;
    private bool _desktopLoading, _exitRequested, _trayReady, _trayProbeBusy, _hiddenToTray;
    private bool _startupHidePending = Environment.GetCommandLineArgs().Contains("--desktop-startup", StringComparer.OrdinalIgnoreCase);
    private void InitializeDesktop()
    {
        try { _desktop = JsonSerializer.Deserialize<DesktopPreferences>(File.ReadAllText(DesktopFile)) ?? new(); } catch { }
        try
        {
            if (DesktopStartup.Supported && Application.Current is { } app)
            {
                var menu = new NativeMenu();
                NativeMenuItem Add(string label, Action action)
                {
                    var item = new NativeMenuItem { Header = label };
                    item.Click += (_, _) => Dispatcher.UIThread.Post(action);
                    menu.Items.Add(item); return item;
                }
                Add("Open ACTEVE", ReopenFromDesktop);
                menu.Items.Add(new NativeMenuItemSeparator());
                string[] labels = ["Enabled", "Notifications Only", "Disable for 1 hour", "Disable for 6 hours", "Disable until turned back on"];
                for (int i = 0; i < Modes.Length; i++)
                {
                    string mode = Modes[i];
                    var item = Add(labels[i], () => { if (CanChangeTrayMode()) { ApplyParticipationMode(mode); ParticipationTick(); RefreshTrayMenu(); } });
                    item.ToggleType = MenuItemToggleType.Radio;
                    _trayModes.Add(item);
                }
                menu.Items.Add(new NativeMenuItemSeparator());
                Add("Exit ACTEVE", () => { _exitRequested = true; Close(); });
                _desktopTray = new TrayIcon { Icon = new WindowIcon(global::Avalonia.Platform.AssetLoader.Open(new Uri("avares://EAN.Client.Avalonia/Assets/AppIcon.ico"))), Menu = menu, ToolTipText = "ACTEVE", IsVisible = true };
                _desktopTray.Clicked += (_, _) => Dispatcher.UIThread.Post(ReopenFromDesktop);
                TrayIcon.SetIcons(app, new TrayIcons { _desktopTray });
                _trayReady = OperatingSystem.IsWindows();
            }
        }
        catch { _desktopTray = null; _trayReady = false; }
        _desktopLoading = true;
        try { C<ToggleSwitch>("WindowsStartLoginToggle").IsChecked = DesktopStartup.IsEnabled(); } catch { }
        C<ToggleSwitch>("WindowsStartLoginToggle").IsEnabled = DesktopStartup.Supported;
        C<ToggleSwitch>("WindowsStartMinimizedToggle").IsChecked = _desktop.StartMinimized;
        C<ToggleSwitch>("WindowsCloseToTrayToggle").IsChecked = _desktop.CloseToTray;
        _desktopLoading = false;
        C<ToggleSwitch>("WindowsStartLoginToggle").IsCheckedChanged += (_, _) => ChangeDesktopStartup();
        C<ToggleSwitch>("WindowsStartMinimizedToggle").IsCheckedChanged += (_, _) => SaveDesktopPreferences();
        C<ToggleSwitch>("WindowsCloseToTrayToggle").IsCheckedChanged += (_, _) => SaveDesktopPreferences();
        RefreshTrayMenu();
        _desktopTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _desktopTimer.Tick += DesktopTick;
        _desktopTimer.Start();
        Closed += (_, _) => DisposeDesktop();
    }
    private bool CanChangeTrayMode() => !_closing && !_busy && !_characterEdit && !_invitationAction && _session != null && _participationReady && !_participationPromptPending;
    private void RefreshTrayMenu()
    {
        for (int i = 0; i < _trayModes.Count; i++)
        {
            _trayModes[i].IsEnabled = CanChangeTrayMode();
            _trayModes[i].IsChecked = _participation.Mode == Modes[i];
        }
        if (_desktopTray != null)
        {
            string tip = "ACTEVE — " + (C<TextBlock>("CharacterStatusText").Text ?? "Not connected");
            if (_desktopTray.ToolTipText != tip) _desktopTray.ToolTipText = tip;
        }
        C<ToggleSwitch>("WindowsStartMinimizedToggle").IsEnabled = _trayReady;
        C<ToggleSwitch>("WindowsCloseToTrayToggle").IsEnabled = _trayReady;
        SetText("DesktopTrayStatus", _trayReady ? "System tray available. Use Exit ACTEVE in the tray menu to fully close the application." : "System tray unavailable or not detected. ACTEVE will remain accessible from the desktop taskbar. Linux requires a compatible tray host and gdbus.");
    }
    private async void DesktopTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        if (OperatingSystem.IsLinux() && _desktopTray != null && !_trayProbeBusy)
        {
            _trayProbeBusy = true;
            try { _trayReady = await LinuxTrayHostAsync(); }
            finally { _trayProbeBusy = false; }
        }
        if (_closing) return;
        if (!_trayReady && _hiddenToTray) RestoreDesktopWindow();
        RefreshTrayMenu();
        // Never hide an authentication screen or pending startup participation prompt.
        if (_startupHidePending && CanChangeTrayMode())
        {
            _startupHidePending = false;
            if (_desktop.StartMinimized && _trayReady) HideToDesktopTray();
        }
    }
    private static async Task<bool> LinuxTrayHostAsync()
    {
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo("gdbus") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
            foreach (var arg in new[] { "call", "--session", "--dest", "org.kde.StatusNotifierWatcher", "--object-path", "/StatusNotifierWatcher", "--method", "org.freedesktop.DBus.Properties.Get", "org.kde.StatusNotifierWatcher", "IsStatusNotifierHostRegistered" }) process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                await error;
                return process.ExitCode == 0 && (await output).Contains("true", StringComparison.OrdinalIgnoreCase);
            }
            catch { try { if (!process.HasExited) process.Kill(); } catch { } return false; }
        }
        catch { return false; }
    }
    private void ChangeDesktopStartup()
    {
        if (_desktopLoading) return;
        try { DesktopStartup.SetEnabled(C<ToggleSwitch>("WindowsStartLoginToggle").IsChecked == true); SetText("WindowsSettingsMessage", "Desktop startup preference saved."); }
        catch { _desktopLoading = true; try { C<ToggleSwitch>("WindowsStartLoginToggle").IsChecked = DesktopStartup.IsEnabled(); } catch { C<ToggleSwitch>("WindowsStartLoginToggle").IsChecked = false; } finally { _desktopLoading = false; } SetText("WindowsSettingsMessage", "Unable to change desktop startup registration."); }
    }
    private void SaveDesktopPreferences()
    {
        if (_desktopLoading) return;
        _desktop.StartMinimized = C<ToggleSwitch>("WindowsStartMinimizedToggle").IsChecked == true;
        _desktop.CloseToTray = C<ToggleSwitch>("WindowsCloseToTrayToggle").IsChecked == true;
        string? temp = null;
        try { Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!); temp = DesktopFile + "." + Guid.NewGuid().ToString("N") + ".tmp"; File.WriteAllText(temp, JsonSerializer.Serialize(_desktop)); if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); File.Move(temp, DesktopFile, true); SetText("WindowsSettingsMessage", "Desktop preferences saved."); }
        catch { SetText("WindowsSettingsMessage", "Unable to save desktop preferences. Changes apply only to this session."); }
        finally { if (temp != null) try { File.Delete(temp); } catch { } }
    }
    private bool TryCloseToTray(WindowClosingEventArgs e)
    {
        if (_exitRequested || _closing || !_desktop.CloseToTray || !_trayReady || !CanChangeTrayMode() || e.CloseReason != WindowCloseReason.WindowClosing) return false;
        e.Cancel = true;
        Dispatcher.UIThread.Post(() => { if (!_closing && !_exitRequested && _trayReady && CanChangeTrayMode()) HideToDesktopTray(); });
        return true;
    }
    private void HideToDesktopTray() { _hiddenToTray = true; Hide(); }
    internal void ReopenFromDesktop()
    {
        // Preserve visible work and authentication/participation prompts.
        if (!_closing && (!IsVisible || WindowState == WindowState.Minimized) && CanChangeTrayMode())
            ShowOverview();
        RestoreDesktopWindow();
    }
    internal void RestoreDesktopWindow()
    {
        if (_closing) return;
        _startupHidePending = false; _hiddenToTray = false;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    private void DisposeDesktop()
    {
        if (_desktopTimer != null) { _desktopTimer.Stop(); _desktopTimer.Tick -= DesktopTick; _desktopTimer = null; }
        if (_desktopTray != null) { _desktopTray.IsVisible = false; if (Application.Current is { } app) TrayIcon.SetIcons(app, null); else _desktopTray.Dispose(); _desktopTray = null; }
    }
}
