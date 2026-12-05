using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EAN.Client.Avalonia.Authentication;
using EAN.Client.Avalonia.Platform;
using Microsoft.AspNetCore.SignalR.Client;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private static readonly int[] FirstOptions = [5, 10, 15, 30, 60];
    private static readonly int[] SecondOptions = [30, 60, 120, 240, 0];
    private static readonly int[] ManualOptions = [30, 60, 120, 240, 0];
    private static readonly string[] Modes = ["enabled", "opportunities", "1h", "6h", "manual"];
    private readonly ParticipationSettings _participation = ParticipationSettings.Load();
    private bool _loadingParticipation = true;
    private bool _participationReady;
    private bool _participationPromptPending;
    private DateTimeOffset? _manualStarted;
    private HubConnection? _publishedHub;
    private string? _publishedPresence;
    private string? _publishedAudience;
    private Task _presenceTask = Task.CompletedTask;
    private DispatcherTimer? _presenceTimer;
    private bool _presenceStorageWarning;
    private LinuxIdleDetector.Backend _linuxIdleBackend;
    private bool _linuxIdleProbePending = OperatingSystem.IsLinux();
    private CancellationTokenSource? _linuxIdleCancellation;
    private (int First, int Second)? _linuxIdleThresholds;
    private string? _linuxIdlePresence;
    private long _linuxIdleSampleTick;
    private bool IdleSupported => OperatingSystem.IsWindows() || _linuxIdleBackend != LinuxIdleDetector.Backend.None;


    private void InitializeParticipation()
    {
        var p = _participation;
        if (!FirstOptions.Contains(p.FirstMinutes)) p.FirstMinutes = 15;
        if (!SecondOptions.Contains(p.SecondMinutes) || (p.SecondMinutes != 0 && p.SecondMinutes <= p.FirstMinutes)) p.SecondMinutes = 120;
        if (!ManualOptions.Contains(p.ManualMinutes)) p.ManualMinutes = 60;
        if (!Modes.Contains(p.Mode) || ((p.Mode is "1h" or "6h") && p.DisabledUntil == null)) p.Mode = "manual";
        if (p.StartupMode is not ("enabled" or "opportunities" or "manual")) p.StartupMode = "opportunities";
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) p.UseIdle = false;
        C<ToggleSwitch>("IdleExpiryToggle").IsEnabled = IdleSupported;
        C<ToggleSwitch>("IdleExpiryToggle").IsChecked = p.UseIdle;
        C<ComboBox>("IdleThresholdCombo").SelectedIndex = Array.IndexOf(FirstOptions, p.FirstMinutes);
        C<ComboBox>("AvailabilityCombo").SelectedIndex = Array.IndexOf(SecondOptions, p.SecondMinutes);
        C<ComboBox>("ManualAvailabilityCombo").SelectedIndex = Array.IndexOf(ManualOptions, p.ManualMinutes);
        C<ToggleSwitch>("StartupPromptToggle").IsChecked = p.StartupPrompt;
        C<ComboBox>("StartupModeCombo").SelectedIndex = p.StartupMode switch { "enabled" => 0, "manual" => 2, _ => 1 };
        C<ComboBox>("NetworkModeCombo").SelectionChanged += ParticipationSelectionChanged;
        C<ToggleSwitch>("IdleExpiryToggle").IsCheckedChanged += (_, _) => UpdateAvailabilityControls();
        C<ToggleSwitch>("StartupPromptToggle").IsCheckedChanged += (_, _) => SaveStartupPreferences();
        C<ComboBox>("StartupModeCombo").SelectionChanged += (_, _) => SaveStartupPreferences();
        _loadingParticipation = false;
        UpdateAvailabilityControls();
        UpdateIdleSupportText();
        if (OperatingSystem.IsLinux()) _ = DetectLinuxIdleAsync();
    }

    private async Task DetectLinuxIdleAsync()
    {
        try { _linuxIdleBackend = await LinuxIdleDetector.ProbeAsync(CancellationToken.None); }
        catch { _linuxIdleBackend = LinuxIdleDetector.Backend.None; }
        if (_closing) return;
        _linuxIdleProbePending = false;
        // On an unsupported desktop, use the saved manual timer (finite if previously unlimited).
        if (!IdleSupported && _participation.UseIdle)
        {
            _participation.UseIdle = false;
            if (_participation.ManualMinutes == 0) _participation.ManualMinutes = 60;
            _manualStarted = null;
            SaveParticipation();
            C<ToggleSwitch>("IdleExpiryToggle").IsChecked = false;
            C<ComboBox>("ManualAvailabilityCombo").SelectedIndex = Array.IndexOf(ManualOptions, _participation.ManualMinutes);
        }
        C<ToggleSwitch>("IdleExpiryToggle").IsEnabled = IdleSupported;
        UpdateAvailabilityControls();
        UpdateIdleSupportText();
        ParticipationTick();
    }

    private void UpdateIdleSupportText()
    {
        SetText("IdleSupportText", OperatingSystem.IsWindows() ? "Idle detection: Windows" :
            _linuxIdleProbePending ? "Checking desktop idle detection support…" :
            !IdleSupported ? "Idle detection unavailable — use manual expiry. X11 requires xprintidle; GNOME requires gdbus; other Wayland desktops require input-idle protocol v2." :
            "Idle detection: " + LinuxIdleDetector.Name(_linuxIdleBackend) +
            (_linuxIdleBackend == LinuxIdleDetector.Backend.WaylandInput ? " (move the mouse or press a key after enabling to establish availability)." : ""));
    }

    private void StopLinuxIdle()
    {
        var cancellation = _linuxIdleCancellation;
        _linuxIdleCancellation = null;
        _linuxIdleThresholds = null;
        _linuxIdlePresence = null;
        _linuxIdleSampleTick = 0;
        cancellation?.Cancel(); // The worker owns and disposes the token source.
    }

    private void EnsureLinuxIdle(int first, int second)
    {
        if (_linuxIdleCancellation != null && _linuxIdleThresholds == (first, second)) return;
        StopLinuxIdle();
        var cancellation = new CancellationTokenSource();
        _linuxIdleCancellation = cancellation;
        _linuxIdleThresholds = (first, second);
        _ = RunLinuxIdleAsync(cancellation, first, second);
    }

    private async Task RunLinuxIdleAsync(CancellationTokenSource cancellation, int first, int second)
    {
        try
        {
            await LinuxIdleDetector.MonitorAsync(_linuxIdleBackend, first, second, status =>
            {
                if (!ReferenceEquals(_linuxIdleCancellation, cancellation)) return;
                _linuxIdlePresence = status;
                _linuxIdleSampleTick = Environment.TickCount64;
            }, cancellation.Token);
        }
        catch { }
        finally
        {
            if (ReferenceEquals(_linuxIdleCancellation, cancellation))
            {
                _linuxIdleCancellation = null;
                _linuxIdleThresholds = null;
                _linuxIdlePresence = null;
                _linuxIdleSampleTick = 0;
            }
            cancellation.Dispose();
        }
    }

    private void UpdateAvailabilityControls()
    {
        bool idle = IdleSupported && C<ToggleSwitch>("IdleExpiryToggle").IsChecked == true;
        C<ComboBox>("IdleThresholdCombo").IsEnabled = idle;
        C<ComboBox>("AvailabilityCombo").IsEnabled = idle;
        C<ComboBox>("ManualAvailabilityCombo").IsEnabled = !idle;
    }

    private bool SaveParticipation()
    {
        bool saved = _participation.Save();
        _presenceStorageWarning = !saved;
        return saved;
    }

    private void SaveStartupPreferences()
    {
        if (_loadingParticipation) return;
        _participation.StartupPrompt = C<ToggleSwitch>("StartupPromptToggle").IsChecked == true;
        _participation.StartupMode = C<ComboBox>("StartupModeCombo").SelectedIndex switch { 0 => "enabled", 2 => "manual", _ => "opportunities" };
        SetText("WindowsSettingsMessage", SaveParticipation() ? "Startup participation settings saved." : "Unable to save startup settings. Changes apply only to this session.");
    }

    private void SaveAvailabilityPreferences()
    {
        var p = _participation;
        if (_linuxIdleProbePending) { SetText("PreferenceMessage", "Wait for desktop idle support detection before saving."); return; }
        bool idle = IdleSupported && C<ToggleSwitch>("IdleExpiryToggle").IsChecked == true;
        int first = FirstOptions[Math.Clamp(C<ComboBox>("IdleThresholdCombo").SelectedIndex, 0, FirstOptions.Length - 1)];
        int second = SecondOptions[Math.Clamp(C<ComboBox>("AvailabilityCombo").SelectedIndex, 0, SecondOptions.Length - 1)];
        int manual = ManualOptions[Math.Clamp(C<ComboBox>("ManualAvailabilityCombo").SelectedIndex, 0, ManualOptions.Length - 1)];
        if (idle && second != 0 && second <= first)
        { SetText("PreferenceMessage", "Unavailable threshold must be greater than the Notifications Only threshold."); return; }
        if (p.UseIdle != idle || p.ManualMinutes != manual) _manualStarted = null;
        if (p.UseIdle != idle || p.FirstMinutes != first || p.SecondMinutes != second) StopLinuxIdle();
        p.UseIdle = idle; p.FirstMinutes = first; p.SecondMinutes = second; p.ManualMinutes = manual;
        SetText("PreferenceMessage", SaveParticipation() ? "Availability settings saved." : "Could not save settings. Changes apply only to this session.");
        ParticipationTick();
    }

    private async Task BeginParticipationAsync(CancellationToken ct)
    {
        var p = _participation;
        _manualStarted = null;
        bool expired = CheckDisableExpiry();
        _participationReady = true;
        _participationPromptPending = false;
        if (p.Mode is not ("manual" or "1h" or "6h"))
        {
            if (p.StartupPrompt)
            {
                _participationPromptPending = true;
                p.Mode = "opportunities";
                RenderParticipation("Hidden");
                var choice = await AskStartupParticipationAsync(ct);
                ct.ThrowIfCancellationRequested();
                _participationPromptPending = false;
                if (choice is { } selection)
                {
                    if (selection.Remember)
                    {
                        p.StartupPrompt = false;
                        // A timed disable remains a one-off restriction; future launches use Standby.
                        p.StartupMode = selection.Mode is "1h" or "6h" ? "opportunities" : selection.Mode;
                        _loadingParticipation = true;
                        C<ToggleSwitch>("StartupPromptToggle").IsChecked = false;
                        C<ComboBox>("StartupModeCombo").SelectedIndex = p.StartupMode switch { "enabled" => 0, "manual" => 2, _ => 1 };
                        _loadingParticipation = false;
                    }
                    ApplyParticipationMode(selection.Mode);
                }
                else ApplyParticipationMode("manual");
            }
            else ApplyParticipationMode(expired ? "opportunities" : p.StartupMode);
        }
        C<ComboBox>("NetworkModeCombo").IsEnabled = true;
        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _presenceTimer.Tick += PresenceTimerTick;
        _presenceTimer.Start();
        ParticipationTick();
    }

    private sealed record StartupChoice(string Mode, bool Remember);
    private async Task<StartupChoice?> AskStartupParticipationAsync(CancellationToken ct)
    {
        // Match the ACTEVE application palette and existing card button theme.
        var background = new SolidColorBrush(Color.Parse("#141919"));
        var surface = new SolidColorBrush(Color.Parse("#222B2A"));
        var edge = new SolidColorBrush(Color.Parse("#394847"));
        var accent = new SolidColorBrush(Color.Parse("#18C568"));
        var muted = new SolidColorBrush(Color.Parse("#A5A5A5"));
        var selectedSurface = new SolidColorBrush(Color.Parse("#203B2D"));
        var dialog = new Window { Title = "ACTEVE — Network participation", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = background };
        var panel = new StackPanel { Spacing = 12 };
        var brand = new StackPanel { Orientation = Orientation.Horizontal };
        brand.Children.Add(new TextBlock { Text = "ACT", FontSize = 28, FontWeight = FontWeight.Bold, Foreground = Brushes.White });
        brand.Children.Add(new TextBlock { Text = "EVE", FontSize = 28, FontWeight = FontWeight.Bold, Foreground = accent });
        panel.Children.Add(brand);
        panel.Children.Add(new TextBlock { Text = "NETWORK PARTICIPATION", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = accent });
        panel.Children.Add(new TextBlock { Text = "Choose how you want to participate. Your availability remains hidden until you confirm.", Foreground = muted, TextWrapping = TextWrapping.Wrap });
        var remember = new CheckBox { Content = "Don't show this again", IsChecked = false, Foreground = Brushes.White };
        string? selectedMode = null;
        var confirm = new Button { Content = "Confirm", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(12), IsEnabled = false };
        confirm.Classes.Add("card");
        confirm.Classes.Add("selected");
        var options = new StackPanel { Spacing = 6 };
        var cards = new List<(string Mode, Border Card, TextBlock Title, TextBlock Description)>();
        void ApplySelection(string mode)
        {
            selectedMode = mode;
            confirm.IsEnabled = true;
            foreach (var item in cards)
            {
                bool selected = item.Mode == mode;
                item.Card.Background = selected ? selectedSurface : surface;
                item.Card.BorderBrush = selected ? accent : edge;
                item.Title.Foreground = Brushes.White;
                item.Description.Foreground = selected ? Brushes.White : muted;
            }
        }
        foreach (var (label, description, mode) in new[]
        {
            ("Enabled", "Make yourself available. Automatic availability rules apply while enabled.", "enabled"),
            ("Notifications Only", "Receive invitations and opportunities without appearing available. Remains active until manually changed.", "opportunities"),
            ("Disable for 1 hour", "Hide your availability and stop notifications for one hour.", "1h"),
            ("Disable for 6 hours", "Hide your availability and stop notifications for six hours.", "6h"),
            ("Disable until turned back on", "Hide your availability and stop notifications until you manually re-enable participation.", "manual")
        })
        {
            var title = new TextBlock
            {
                Text = label,
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap
            };
            var descriptionText = new TextBlock
            {
                Text = description,
                FontSize = 12,
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            var content = new StackPanel { Spacing = 0, Margin = new Thickness(14, 12) };
            content.Children.Add(title);
            content.Children.Add(descriptionText);
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = content
            };
            var card = new Border
            {
                Background = surface,
                BorderBrush = edge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Child = button
            };
            button.Click += (_, _) => ApplySelection(mode);
            cards.Add((mode, card, title, descriptionText));
            options.Children.Add(card);
        }
        panel.Children.Add(options);
        panel.Children.Add(new Border { Height = 1, Background = edge, Margin = new Thickness(0, 2) });
        panel.Children.Add(remember);
        panel.Children.Add(new TextBlock { Text = "Change this anytime in Settings → Desktop. A temporary disable is not repeated at startup.", FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap });
        confirm.Click += (_, _) =>
        {
            if (selectedMode is { } mode && !ct.IsCancellationRequested)
                dialog.Close(new StartupChoice(mode, remember.IsChecked == true));
        };
        panel.Children.Add(confirm);
        dialog.Content = new Border { Margin = new Thickness(16), Padding = new Thickness(20), Background = background, BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = panel };
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); }));
        return await dialog.ShowDialog<StartupChoice?>(this);
    }

    private void ParticipationSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingParticipation || !_participationReady || _participationPromptPending || _closing || _busy) return;
        int i = C<ComboBox>("NetworkModeCombo").SelectedIndex;
        if (i >= 0 && i < Modes.Length) { ApplyParticipationMode(Modes[i]); ParticipationTick(); }
    }

    private void ApplyParticipationMode(string mode)
    {
        if (mode != "enabled")
        {
            StopLinuxIdle();
            if (_focus != null) { SetFocus(null); if (C<Control>("PilotListPanel").IsVisible) ShowOverview(); }
        }
        _participation.Mode = mode;
        _participation.DisabledUntil = mode switch { "1h" => DateTimeOffset.UtcNow.AddHours(1), "6h" => DateTimeOffset.UtcNow.AddHours(6), _ => null };
        _manualStarted = null;
        SaveParticipation();
    }

    private bool CheckDisableExpiry()
    {
        if (_participation.Mode is not ("1h" or "6h") || _participation.DisabledUntil is not { } until || DateTimeOffset.UtcNow < until) return false;
        ApplyParticipationMode("opportunities");
        return true;
    }

    private string EvaluatePresence()
    {
        if (!_participationReady || _participationPromptPending || _session == null || _closing) { StopLinuxIdle(); return "Hidden"; }
        CheckDisableExpiry();
        var p = _participation;
        if (p.Mode != "enabled") { StopLinuxIdle(); _manualStarted = null; return p.Mode == "opportunities" ? "Standby" : "Hidden"; }
        if (!p.UseIdle)
        {
            StopLinuxIdle();
            _manualStarted ??= DateTimeOffset.UtcNow;
            if (p.ManualMinutes > 0 && DateTimeOffset.UtcNow - _manualStarted.Value >= TimeSpan.FromMinutes(p.ManualMinutes))
            { ApplyParticipationMode("opportunities"); return "Standby"; }
            return "Available";
        }
        _manualStarted = null;
        if (OperatingSystem.IsLinux())
        {
            if (_linuxIdleProbePending || !IdleSupported) return "Hidden";
            EnsureLinuxIdle(p.FirstMinutes, p.SecondMinutes);
            // A failed or stale detector must never advertise availability.
            return _linuxIdlePresence != null && Environment.TickCount64 - _linuxIdleSampleTick <= 4500 ? _linuxIdlePresence : "Hidden";
        }
        var idle = WindowsIdleDetector.Read();
        if (idle == null) return "Hidden";
        return p.SecondMinutes > 0 && idle.Value >= TimeSpan.FromMinutes(p.SecondMinutes) ? "Hidden" : idle.Value >= TimeSpan.FromMinutes(p.FirstMinutes) ? "Standby" : "Available";
    }

    private void RenderParticipation(string status)
    {
        _loadingParticipation = true;
        C<ComboBox>("NetworkModeCombo").SelectedIndex = Math.Max(0, Array.IndexOf(Modes, _participation.Mode));
        _loadingParticipation = false;
        C<Border>("ParticipationBorder").BorderBrush = _participation.Mode == "enabled" ? Green : Muted;
        SetText("CharacterStatusText", _hub?.State != HubConnectionState.Connected ? "Disconnected" : _participationPromptPending ? "Awaiting participation choice" : status switch { "Standby" => "Notifications Only", "Hidden" => "Unavailable", _ => "Available" });
        C<TextBlock>("CharacterStatusText").Foreground = status == "Available" && _hub?.State == HubConnectionState.Connected ? Green : status == "Standby" && _hub?.State == HubConnectionState.Connected ? new SolidColorBrush(Color.Parse("#609CE0")) : Muted;
        ToolTip.SetTip(C<Border>("ParticipationBorder"), _presenceStorageWarning ? "Participation settings could not be saved. Verify your startup settings before restarting." : _participation.DisabledUntil is { } until ? "Disabled until " + until.ToLocalTime().ToString("g") : OperatingSystem.IsLinux() && _participation.Mode == "enabled" && _participation.UseIdle && _linuxIdlePresence == null ? "Waiting for reliable local idle detection. Availability is hidden. Move your mouse or switch to manual expiry in Settings." : null);
    }

    private void PresenceTimerTick(object? sender, EventArgs e) => ParticipationTick();
    private void ParticipationTick()
    {
        if (!_participationReady || _closing) return;
        string status = EvaluatePresence();
        RenderParticipation(status);
        if (status != "Available" || _interests.Count == 0)
        {
            if (_liveMembers != null) ClearMemberIdentities();
            ClearInvitationParticipantIdentities();
        }
        C<Button>("ViewOpportunityMembersButton").IsEnabled = status == "Available" && _focus != null && _liveMembers != null;
        var audience = status == "Available" && _focus != null && _interests.Count > 0
            ? _audience.OrderBy(a => a, StringComparer.Ordinal).ToArray() : Array.Empty<string>();
        string key = string.Join("|", audience);
        if (_busy || !_maintenanceTask.IsCompleted || !_presenceTask.IsCompleted || _hub is not { State: HubConnectionState.Connected } hub) return;
        if (ReferenceEquals(hub, _publishedHub) && status == _publishedPresence && key == _publishedAudience) return;
        _presenceTask = PublishPresenceAsync(hub, status, audience, key);
    }

    private async Task PublishPresenceAsync(HubConnection hub, string status, string[] audience, string key)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await hub.InvokeAsync("ChangeVisibility", status, audience, timeout.Token);
            if (ReferenceEquals(hub, _hub)) { _publishedHub = hub; _publishedPresence = status; _publishedAudience = key; _nextInvitationRefresh = DateTimeOffset.MinValue; }
        }
        catch
        {
            if (ReferenceEquals(hub, _hub) && !_busy && !_closing)
            {
                // Do not leave an uncertain availability publication on a live hub.
                await DisposeSessionHubAsync();
                ShowSessionStatus("Disconnected", "Presence update failed — automatic recovery pending");
            }
        }
    }

    private async Task StopParticipationAsync()
    {
        _participationReady = false; _participationPromptPending = false;
        StopLinuxIdle();
        if (_presenceTimer != null) { _presenceTimer.Stop(); _presenceTimer.Tick -= PresenceTimerTick; _presenceTimer = null; }
        await _presenceTask;
        _manualStarted = null; _publishedHub = null; _publishedPresence = null; _publishedAudience = null;
        C<ComboBox>("NetworkModeCombo").IsEnabled = false;
    }
}
