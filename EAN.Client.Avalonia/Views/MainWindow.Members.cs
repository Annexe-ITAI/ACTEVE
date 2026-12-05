using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using System.Text.Json;
using EAN.Client.Avalonia.Authentication;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private sealed record NetworkCounts(int Available, int[] Masks, int OwnMask);
    private sealed record MemberVisibility(string[] Audience, InterestedMember[] Members);
    private sealed record InterestedMember(string Name, string Activity, string Status, long MainCharacterId);
    private NetworkCounts? _networkCounts;
    private InterestedMember[]? _liveMembers;
    private bool _characterEdit;
    private bool _interestKnown, _interestDirty;
    private bool _publishingInterests;
    private (string Network, long Id)? _interestOwner;
    private CancellationTokenSource? _memberImages;
    private string? _memberRenderKey;
    private readonly List<Bitmap> _memberBitmaps = [];
    private static string InterestPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACTEVE", "Avalonia", "interests.json");
    private string InterestKey => _serverAddress + "|" + _session?.CharacterId;
    private static Dictionary<string,string[]> ReadInterests()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string,string[]>>(File.ReadAllText(InterestPath)) ?? new(); }
        catch { return new(); }
    }
    private void PrepareInterests(Session session)
    {
        var owner = (_serverAddress, session.CharacterId);
        if (_interestOwner == owner) return;
        _interestOwner = owner;
        _interests.Clear();
        _interestKnown = ReadInterests().TryGetValue(InterestKey, out var stored);
        if (_interestKnown && stored != null) _interests.UnionWith(stored.Where(Activities.Contains));
        _interestDirty = _interestKnown;
        PaintInterests();
        SetFocus(null);
    }
    private void PaintInterests()
    {
        foreach (var activity in Activities)
        {
            bool selected = _interests.Contains(activity);
            var indicator = C<TextBlock>("Interest" + activity + "Indicator");
            indicator.Text = selected ? "●" : "○";
            indicator.Foreground = selected ? Green : Muted;
            C<Button>("Interest" + activity + "Check").Classes.Set("selected", selected);
        }
        UpdateActivityCardAvailability();
    }
    private async Task SaveInterestsAsync()
    {
        if (_session == null) return;
        _interestKnown = true;
        _interestDirty = true;
        try
        {
            var all = ReadInterests(); all[InterestKey] = _interests.ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(InterestPath)!);
            File.WriteAllText(InterestPath + ".tmp", JsonSerializer.Serialize(all));
            File.Move(InterestPath + ".tmp", InterestPath, true);
        }
        catch { SetText("InterestSyncMessage", "Interests could not be saved locally."); }
        await PublishLiveInterestsAsync();
    }
    private async Task PublishLiveInterestsAsync()
    {
        if (!_interestDirty || !_interestKnown || _publishingInterests || _hub is not { State: HubConnectionState.Connected } hub) return;
        _publishingInterests = true;
        try
        {
            while (_interestDirty && ReferenceEquals(hub, _hub))
            {
                _interestDirty = false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await hub.InvokeAsync("ChangeInterests", _interests.Contains("PvP"), _interests.Contains("Mining"), _interests.Contains("PvE"), timeout.Token);
                if (ReferenceEquals(hub, _hub)) { _publishedAudience = null; SetText("InterestSyncMessage", "Interests synchronised."); }
            }
        }
        catch { if (ReferenceEquals(hub, _hub)) { _interestDirty = true; SetText("InterestSyncMessage", "Interest sync pending — will retry."); } }
        finally { _publishingInterests = false; }
    }
    private bool CanSeeMemberIdentities() => _focus != null && _interests.Count > 0 &&
        _hub?.State == HubConnectionState.Connected && EvaluatePresence() == "Available";
    private void ClearMemberIdentities()
    {
        _liveMembers = null; _memberRenderKey = null;
        C<Button>("ViewOpportunityMembersButton").IsEnabled = false;
        C<StackPanel>("PilotRows").Children.Clear(); CancelPortraits(ref _memberImages, _memberBitmaps);
        if (C<Control>("PilotListPanel").IsVisible) RenderMemberRows();
    }
    private void SubscribeMemberSnapshots(HubConnection hub)
    {
        hub.On<NetworkCounts>("NetworkCountsUpdated", counts => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_hub, hub) || _closing || hub.State != HubConnectionState.Connected) return;
            _networkCounts = counts.Masks is { Length: 8 } ? counts : null;
            RefreshLiveCounts();
            if (C<Control>("PilotListPanel").IsVisible) RefreshAudience();
        }));
        hub.On<MemberVisibility>("MemberVisibilityUpdated", snapshot => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_hub, hub) || _closing || hub.State != HubConnectionState.Connected) return;
            if (!CanSeeMemberIdentities() || !_audience.SetEquals(snapshot.Audience ?? [])) { ClearMemberIdentities(); return; }
            _liveMembers = (snapshot.Members ?? []).Where(m => m.MainCharacterId > 0 && m.Status == "Available" && Activities.Contains(m.Activity)).ToArray();
            C<Button>("ViewOpportunityMembersButton").IsEnabled = true;
            if (C<Control>("PilotListPanel").IsVisible) RefreshAudience();
        }));
    }
    private IEnumerable<InterestedMember> VisibleInterestedMembers() => _liveMembers ?? [];
    private int CountActivity(string activity) => _networkCounts == null ? 0 : Enumerable.Range(1, 7)
        .Where(mask => (mask & (1 << Array.IndexOf(Activities, activity))) != 0).Sum(mask => _networkCounts.Masks[mask]);
    private void RefreshLiveCounts()
    {
        bool ready = _networkCounts != null && _hub?.State == HubConnectionState.Connected;
        SetText("VisiblePilotCount", ready ? _networkCounts!.Available.ToString() : "—");
        foreach (var a in Activities) SetText(a + "OpportunityTotal", ready ? CountActivity(a).ToString() : "—");
        SetText("SharedOpportunityCount", ready ? new[] {3,5,6,7}.Sum(mask => _networkCounts!.Masks[mask]).ToString() : "—");
        SetText("SharedOpportunityPresence", ready ? "Available members (included above)" : "Waiting for network");
    }
    private static void CancelPortraits(ref CancellationTokenSource? cancellation, List<Bitmap> bitmaps)
    {
        var old = cancellation; cancellation = null; old?.Cancel(); old?.Dispose();
        foreach (var bitmap in bitmaps) bitmap.Dispose(); bitmaps.Clear();
    }
    private async Task LoadRowPortraitAsync(Image image, long id, CancellationToken ct, List<Bitmap> bitmaps)
    {
        Bitmap? bitmap = null;
        try
        {
            if (id <= 0) return;
            bitmap = await DownloadIdentityImageAsync($"https://images.evetech.net/characters/{id}/portrait?size=64", ct);
            if (ct.IsCancellationRequested || _closing) return;
            image.Source = bitmap; bitmaps.Add(bitmap); bitmap = null;
        }
        catch { }
        finally { bitmap?.Dispose(); }
    }
    private void RenderMemberRows()
    {
        var rows = C<StackPanel>("PilotRows");
        bool ready = _liveMembers != null && CanSeeMemberIdentities();
        var members = VisibleInterestedMembers().GroupBy(m => m.MainCharacterId)
            .Where(g => g.Any(m => _audience.Contains(m.Activity)))
            .Select(g => new { Id = g.Key, Name = g.First().Name, Interests = Activities.Where(a => g.Any(m => m.Activity == a)).ToArray() })
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Id).ToArray();
        var renderKey = ready ? JsonSerializer.Serialize(new { Audience = _audience.OrderBy(a => a).ToArray(), Members = members }) : "waiting";
        if (_memberRenderKey == renderKey) return;
        _memberRenderKey = renderKey;
        rows.Children.Clear(); CancelPortraits(ref _memberImages, _memberBitmaps);
        var countText = C<TextBlock>("ListCountText");
        countText.Text = null;
        var inlines = countText.Inlines!;
        inlines.Clear();
        inlines.Add(new global::Avalonia.Controls.Documents.Run { Text = ready ? members.Length.ToString() : "—", Foreground = Green, FontSize = 18, FontWeight = FontWeight.SemiBold });
        inlines.Add(new global::Avalonia.Controls.Documents.Run { Text = $" unique member{(ready && members.Length == 1 ? "" : "s")}" });
        if (!ready || members.Length == 0)
        {
            rows.Children.Add(new TextBlock { Text = ready ? "No available members match the selected interests." : "Waiting for live network data…", Foreground = Muted, TextWrapping = TextWrapping.Wrap }); return;
        }
        _memberImages = new CancellationTokenSource(); var ct = _memberImages.Token;
        foreach (var member in members)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var portrait = new Image { Width = 48, Height = 48, Stretch = Stretch.UniformToFill };
            row.Children.Add(portrait); _ = LoadRowPortraitAsync(portrait, member.Id, ct, _memberBitmaps);
            row.Children.Add(new TextBlock { Text = member.Name + (member.Id == _session?.CharacterId ? " (you)" : ""), FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            foreach (var activity in member.Interests)
            {
                var icon = CreateActivityIcon(activity, 16);
                if (icon is null) continue;
                if (!_audience.Contains(activity) && icon is Viewbox { Child: Canvas canvas })
                    foreach (var child in canvas.Children)
                        if (child is global::Avalonia.Controls.Shapes.Path path)
                            path.Stroke = new SolidColorBrush(Color.Parse("#527C65"));
                icon.VerticalAlignment = VerticalAlignment.Center;
                ToolTip.SetTip(icon, "Member interest: " + activity);
                row.Children.Add(icon);
            }
            rows.Children.Add(new Border { Background = new SolidColorBrush(Color.Parse("#222B2A")), CornerRadius = new CornerRadius(7), Padding = new Thickness(12), Child = row });
        }
    }
    private void ResetMemberSnapshots()
    {
        _networkCounts = null; _liveMembers = null; _memberRenderKey = null;
        C<Button>("ViewOpportunityMembersButton").IsEnabled = false;
        C<StackPanel>("PilotRows").Children.Clear(); CancelPortraits(ref _memberImages, _memberBitmaps);
        SetCharacterControlsEnabled(false); RefreshLiveCounts();
        if (C<Control>("PilotListPanel").IsVisible) RenderMemberRows();
    }
    private void SetCharacterControlsEnabled(bool enabled) => C<Button>("LogOutButton").IsEnabled = enabled;

    private async Task<bool> ConfirmCharacterActionAsync(string title, string message, string action, bool destructive)
    {
        var edge = new SolidColorBrush(Color.Parse("#394847"));
        var red = new SolidColorBrush(Color.Parse("#E35D5D"));
        var dialog = new Window { Title = "ACTEVE — Confirm", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#141919")) };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = destructive ? red : Brushes.White, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = message, Foreground = new SolidColorBrush(Color.Parse("#A5A5A5")), TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var no = new Button { Content = "Cancel", Padding = new Thickness(12, 8) }; no.Classes.Add("card");
        var yes = new Button { Content = action, Padding = new Thickness(12, 8) }; yes.Classes.Add("card");
        if (destructive) { yes.Foreground = red; yes.BorderBrush = red; yes.BorderThickness = new Thickness(1); }
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false); buttons.Children.Add(no); buttons.Children.Add(yes); panel.Children.Add(buttons);
        dialog.Content = new Border { Margin = new Thickness(16), Padding = new Thickness(16), BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = panel };
        dialog.Opened += (_, _) => no.Focus();
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task RemoveMainProfileAsync()
    {
        if (_busy || _closing || _characterEdit || _invitationAction || _session is not { } session || _hub is not { State: HubConnectionState.Connected }) return;
        var address = _serverAddress;
        if (!await ConfirmCharacterActionAsync("Remove " + session.CharacterName + "'s ACTEVE profile?", "This removes your main member profile and releases all linked characters on this network. You will be signed out. This does not delete any EVE Online characters. Server backups may retain previous records.", "Remove profile", true)) return;
        if (_busy || _closing || _characterEdit || _invitationAction || !_maintenanceTask.IsCompleted || !_presenceTask.IsCompleted || _publishingInterests || !ReferenceEquals(_session, session) || address != _serverAddress || _hub is not { State: HubConnectionState.Connected } hub)
        { SetText("ProfileMessage", "Network or session changed. Please try again."); return; }
        _busy = true; _characterEdit = true; SetCharacterControlsEnabled(false);
        bool removed = false, forgotten = false;
        try
        {
            // Stop renewal before deleting the profile so a refresh cannot recreate it.
            await StopSessionMaintenanceAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await hub.InvokeAsync("RemoveMainCharacter", timeout.Token);
            removed = true;
            try
            {
                var all = ReadInterests();
                if (all.Remove(InterestKey)) { File.WriteAllText(InterestPath + ".tmp", JsonSerializer.Serialize(all)); File.Move(InterestPath + ".tmp", InterestPath, true); }
            }
            catch { /* The server profile is already removed. Local preferences are non-secret. */ }
        }
        catch { /* An interrupted response does not prove deletion failed. Do not automatically sign in again. */ }
        finally
        {
            try
            {
                forgotten = await ForgetSavedSignInAsync(address);
                await DisconnectAsync();
                ShowConnectScreen();
                SetText("ConnectionMessage", (removed ? "ACTEVE profile removed. You are signed out." : "Profile removal was not confirmed. You are signed out. Check with the network administrator before signing in again.") + (forgotten ? "" : " Saved credential removal or settings update failed. Check your system credential store."));
            }
            finally { _characterEdit = false; _busy = false; }
        }
    }

}
