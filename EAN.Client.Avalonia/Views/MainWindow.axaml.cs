using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;

namespace EAN.Client.Avalonia.Views;

// Overview and other presentation state; session lifecycle is in partial classes.
public partial class MainWindow : Window
{
    private static readonly string[] Activities = ["PvP", "Mining", "PvE"];
    private static readonly string[] Sections = ["Availability", "Characters", "Notifications", "Windows", "Network", "About"];
    private readonly HashSet<string> _interests = new();
    private string? _focus;
    private readonly HashSet<string> _audience = new(StringComparer.Ordinal);
    private string _settingsSection = "Availability";
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#18C568"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#AAAAAA"));

    public MainWindow()
    {
        InitializeComponent();
        Closing += SessionWindow_Closing;
        InitializeActivityTabs();
        SetFocus(null);
        ShowConnectScreen();
        ShowSettingsSection("Availability");
        SetText("SettingsNetworkStatusText", "Disconnected");
        SetText("NetworkAddressMaskedText", "No server configured");
        InitializeParticipation();
        InitializeNotifications();
        InitializeDesktop();
        InitializeSavedSignIn();
    }

    private T C<T>(string name) where T : Control => this.FindControl<T>(name)
        ?? throw new InvalidOperationException($"Missing preview control: {name}");
    private void Visible(string name, bool visible) => C<Control>(name).IsVisible = visible;
    private void SetText(string name, string text) => C<TextBlock>(name).Text = text;
    private static string? TagOf(object? sender) => (sender as Control)?.Tag as string;

    private void ShowOverview()
    {
        Visible("OverviewPanel", true);
        Visible("OverviewContentPanel", true);
        Visible("ConnectPanel", false);
        Visible("PilotListPanel", false);
        Visible("InvitationBrowserPanel", false);
        Visible("SettingsPanel", false);
    }
    private void Back_Click(object? sender, RoutedEventArgs e) => ShowOverview();
    private void SettingsBack_Click(object? sender, RoutedEventArgs e) => ShowOverview();
    private void Settings_Click(object? sender, RoutedEventArgs e)
    {
        ShowOverview();
        Visible("OverviewPanel", false);
        Visible("SettingsPanel", true);
        ShowSettingsSection(_settingsSection);
    }
    private void ShowSettingsSection(string section)
    {
        if (!Sections.Contains(section)) return;
        _settingsSection = section;
        foreach (var s in Sections)
        {
            Visible("Settings" + s + "Panel", s == section);
            Visible("Settings" + s + "Indicator", s == section);
            C<Button>("Settings" + s + "Button").Classes.Set("selected", s == section);
        }
        Visible("SettingsSaveFooter", section == "Availability");
        SetText("PreferenceMessage", "Change availability settings and select Save Availability to apply.");
    }
    private void SettingsSection_Click(object? sender, RoutedEventArgs e) => ShowSettingsSection(TagOf(sender) ?? "Availability");
    private async void ActivityInterest_Click(object? sender, RoutedEventArgs e)
    {
        var activity = TagOf(sender);
        if (_session == null || activity is null || !Activities.Contains(activity)) return;
        if (!_interests.Add(activity)) _interests.Remove(activity);
        bool selected = _interests.Contains(activity);
        var indicator = C<TextBlock>("Interest" + activity + "Indicator");
        indicator.Text = selected ? "●" : "○";
        indicator.Foreground = selected ? Green : Muted;
        C<Button>("Interest" + activity + "Check").Classes.Set("selected", selected);
        if (_interests.Count == 0) { SetFocus(null); if (C<Control>("PilotListPanel").IsVisible) ShowOverview(); }
        else UpdateActivityCardAvailability();
        await SaveInterestsAsync();
    }
    private void SetFocus(string? activity)
    {
        _focus = _interests.Count > 0 ? activity : null;
        activity = _focus;
        UpdateActivityCardAvailability();
        foreach (var a in Activities)
            C<Button>(a + "OpportunityCard").Classes.Set("selected", a == activity);
        SetText("SharedOpportunityLabel", "Members with multiple interests");
        C<Button>("ViewOpportunityMembersButton").IsEnabled = false;
        _audience.Clear();
        if (activity is not null) _audience.Add(activity);
        ClearMemberIdentities();
    }
    private void UpdateActivityCardAvailability()
    {
        bool enabled = _interests.Count > 0;
        foreach (var activity in Activities)
        {
            var card = C<Button>(activity + "OpportunityCard");
            card.IsEnabled = enabled;
            ToolTip.SetTip(card, enabled ? "Select or clear " + activity + " activity focus" : "Select at least one interest in Step 1 first");
        }
    }
    private void OpportunityFocus_Click(object? sender, RoutedEventArgs e)
    {
        var activity = TagOf(sender);
        if (activity is null || !Activities.Contains(activity)) return;
        if (_interests.Count == 0) return;
        if (!_participationReady || _participationPromptPending || _hub?.State != Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected) return;
        var next = _focus == activity ? null : activity;
        if (next != null && _participation.Mode != "enabled") ApplyParticipationMode("enabled");
        SetFocus(next);
        ParticipationTick();
    }
    private void ViewOpportunityMembers_Click(object? sender, RoutedEventArgs e)
    {
        if (_focus is null || _liveMembers == null || !CanSeeMemberIdentities()) return;
        ShowOverview();
        Visible("OverviewContentPanel", false);
        Visible("PilotListPanel", true);
        _audience.Add(_focus);
        SetText("MemberFocusText", _focus);
        var focusIcon = C<ContentControl>("MemberFocusIcon");
        focusIcon.Content = CreateActivityIcon(_focus, 20);
        focusIcon.IsVisible = true;
        RefreshAudience();
    }
    private void RefreshAudience()
    {
        if (_focus is null) return;
        _audience.Add(_focus);
        foreach (var activity in Activities)
        {
            var button = C<Button>(activity + "Tab");
            bool primary = activity == _focus;
            bool included = _audience.Contains(activity);
            button.Classes.Set("selected", included);
            button.Content = ActivityLabel(activity, activity + " " + (_networkCounts == null ? "—" : CountActivity(activity).ToString()) + " " + (primary ? "· Primary" : included ? "✓" : "+"), 16);
            global::Avalonia.Automation.AutomationProperties.SetName(button, activity + (primary ? ", primary activity, always included" : included ? ", included, click to remove" : ", not included, click to add"));
            ToolTip.SetTip(button, primary ? "Primary activity — change in Overview" : included ? "Remove additional interest" : "Include additional interest");
        }
        SetText("SelectedActivityTitle", string.Join(" + ", OrderedAudience(_focus, _audience)));
        RenderMemberRows();
    }
    private static string[] OrderedAudience(string primary, IEnumerable<string> audience) =>
        new[] { primary }.Concat(Activities.Where(a => a != primary && audience.Contains(a))).ToArray();
    private void Activity_Click(object? sender, RoutedEventArgs e)
    {
        var activity = TagOf(sender);
        if (_focus is null || activity is null || activity == _focus || !Activities.Contains(activity)) return;
        if (!_audience.Add(activity)) _audience.Remove(activity);
        ClearMemberIdentities();
        RefreshAudience();
        ParticipationTick();
    }
    // Shared vector geometry from the original ACTEVE activity icons.
    private static Control? CreateActivityIcon(string activity, double size = 16)
    {
        string? data = activity switch
        {
            "PvP" => "M 3,3 L 7,4 L 19,16 M 3,3 L 4,7 L 16,19 M 14,21 L 21,14 M 17.5,17.5 L 21,21 M 21,3 L 17,4 L 13,8 M 21,3 L 20,7 L 16,11 M 8,13 L 4,17 M 10,15 L 7,18 M 3,14 L 10,21 M 6.5,17.5 L 3,21",
            "Mining" => "M 6,4 L 18,4 L 22,10 L 12,21 L 2,10 Z M 2,10 L 22,10 M 6,4 L 9,10 L 12,21 L 15,10 L 18,4",
            "PvE" => "M 12,4 A 8,8 0 1 1 12,20 A 8,8 0 1 1 12,4 M 12,1 L 12,8 M 12,16 L 12,23 M 1,12 L 8,12 M 16,12 L 23,12",
            _ => null
        };
        if (data is null) return null;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), Stroke = Green, StrokeThickness = 1.7
        });
        return new Viewbox
        {
            Width = size, Height = size, Child = canvas,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
    }

    private static Control ActivityLabel(string activity, string label, double size = 16)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center };
        var icon = CreateActivityIcon(activity, size);
        if (icon is not null) row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    // Available for real member and invitation rows when their data is migrated.
    private static Control ActivityIconStrip(IEnumerable<string> activities, double size = 16)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center };
        foreach (var activity in activities.Distinct())
        {
            var icon = CreateActivityIcon(activity, size);
            if (icon is not null) row.Children.Add(icon);
        }
        return row;
    }

    private void InitializeActivityTabs()
    {
        foreach (var activity in Activities)
            C<Button>(activity + "Tab").Content = ActivityLabel(activity, activity + " —", 16);

    }

    private void ShowFeed(string title, string selected)
    {
        ShowOverview();
        Visible("OverviewContentPanel", false);
        Visible("InvitationBrowserPanel", true);
        SetText("InvitationBrowserTitle", title);
        _invitationPage = title; _invitationFilter = selected;
        var tabs = C<StackPanel>("InvitationBrowserTabs");
        tabs.Children.Clear();
        var filters = title == "My Invitations" ? new[] { "Received", "Sent" } : new[] { "All", "PvP", "Mining", "PvE" };
        foreach (var filter in filters)
        {
            var button = new Button { Content = ActivityLabel(filter, filter, 18), Padding = new Thickness(12, 7) };
            global::Avalonia.Automation.AutomationProperties.SetName(button, filter);
            button.Classes.Add("feed");
            button.Classes.Set("selected", filter == selected);
            button.Click += (_, _) => ShowFeed(title, filter);
            tabs.Children.Add(button);
        }
        RenderInvitations();
        _ = RefreshInvitationsAsync();
    }
    private void OpenActivityFeed_Click(object? sender, RoutedEventArgs e) => ShowFeed("Network Feed", "All");
    private void OpenActivityInvitationFeed_Click(object? sender, RoutedEventArgs e) => ShowFeed("Network Feed", TagOf(sender) ?? "All");
    private void OpenPersonalInvitations_Click(object? sender, RoutedEventArgs e) => ShowFeed("My Invitations", "Received");
    private void SavePreferences_Click(object? sender, RoutedEventArgs e) => SaveAvailabilityPreferences();
    private async void Tutorial_Click(object? sender, RoutedEventArgs e) => await ShowPreviewDialog("ACTEVE tutorial — preview", "1. Select your interests.\n2. Choose an activity to focus.\n3. View members and optionally include additional interests before reviewing an invitation.\nUse the sidebar to browse the Network Feed, invitations and Settings. Use My Invitations to manage invitations you receive or create.");
    private async void MembersInvite_Click(object? sender, RoutedEventArgs e)
    {
        if (_focus is not string primary) return;
        var chosen = new HashSet<string>(_audience, StringComparer.Ordinal) { primary };
        var dialog = new Window { Title = "Create invitation", Width = 520, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#141919")) };
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(20) };
        void Label(string text) => stack.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = Muted });
        stack.Children.Add(new TextBlock { Text = "Create Invitation", FontSize = 22, FontWeight = FontWeight.SemiBold });
        Label("Primary activity (from Step 2)");
        stack.Children.Add(ActivityLabel(primary, primary, 22));
        Label("Additional opportunities");
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var audienceText = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Muted };
        void UpdatePreview()
        {
            var ordered = OrderedAudience(primary, chosen);
            var extra = ordered.Skip(1).ToArray();
            preview.Text = $"{_session?.CharacterName ?? "Preview character"} is looking for members to participate in {primary}" +
                (extra.Length == 0 ? "." : ", with opportunities for " + string.Join(" and ", extra) + " also included.");
            audienceText.Text = "Audience: " + string.Join(" or ", ordered) + " · recipient count determined by server";
        }
        foreach (var activity in Activities.Where(a => a != primary))
        {
            var button = new Button { Padding = new Thickness(12, 9), MinWidth = 140 };
            button.Classes.Add("card");
            void Paint()
            {
                bool included = chosen.Contains(activity);
                button.Classes.Set("selected", included);
                button.Content = ActivityLabel(activity, activity + (included ? " ✓" : " +"));
                global::Avalonia.Automation.AutomationProperties.SetName(button, activity + (included ? ", included" : ", not included"));
            }
            button.Click += (_, _) => { if (!chosen.Add(activity)) chosen.Remove(activity); Paint(); UpdatePreview(); };
            Paint(); choices.Children.Add(button);
        }
        stack.Children.Add(choices);
        stack.Children.Add(audienceText);
        ComboBox Choice(string label, string[] options, int index)
        {
            Label(label);
            var combo = new ComboBox { ItemsSource = options, SelectedIndex = index, HorizontalAlignment = HorizontalAlignment.Stretch };
            stack.Children.Add(combo); return combo;
        }
        var comms = Choice("Voice communications", new[] { "Discord", "TeamSpeak" }, 0);
        var start = Choice("Starting in (minutes)", new[] { "Now", "5", "10", "15", "30", "60" }, 0);
        var duration = Choice("Invitation duration (hours)", new[] { "1", "2", "4", "6", "12" }, 2);
        Label("Message (optional)");
        var message = new TextBox { PlaceholderText = "Anything you'd like to add...", MaxLength = 500, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };
        stack.Children.Add(message);
        Label("Recipient notification preview");
        stack.Children.Add(preview);
        UpdatePreview();
        var feedback = new TextBlock { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(feedback);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => dialog.Close();
        var send = new Button { Content = "Send invitation", IsEnabled = CanSendInvitation() };
        var originalHub = _hub;
        send.Click += async (_, _) =>
        {
            send.IsEnabled = false;
            try
            {
                if (!ReferenceEquals(originalHub, _hub)) throw new InvalidOperationException("Connection changed. Close and reopen this invitation.");
                var delay = new[] { 0, 5, 10, 15, 30, 60 }[start.SelectedIndex];
                var hours = new[] { 1, 2, 4, 6, 12 }[duration.SelectedIndex];
                if (delay >= hours * 60) throw new InvalidOperationException("Start time must be before expiry.");
                await SendInvitationAsync(primary, OrderedAudience(primary, chosen).ToArray(), comms.SelectedItem?.ToString() ?? "Discord", hours, message.Text, delay);
                dialog.Close();
                ShowFeed("My Invitations", "Sent");
            }
            catch (Exception ex) { feedback.Text = InvitationError(ex); send.IsEnabled = CanSendInvitation(); }
        };
        actions.Children.Add(close); actions.Children.Add(send); stack.Children.Add(actions);
        dialog.Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        dialog.MaxHeight = 700;
        await dialog.ShowDialog(this);
    }
    private async void LogOut_Click(object? sender, RoutedEventArgs e) => await RemoveMainProfileAsync();
    private async Task ShowPreviewDialog(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#141919")) };
        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(close);
        dialog.Content = stack;
        await dialog.ShowDialog(this);
    }
}
