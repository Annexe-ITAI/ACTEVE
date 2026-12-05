using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private sealed record InvitationRecipient(long MemberId, string Name, string Response, long InvitedBy);
    private sealed record InvitationView(string Id, long SenderId, string SenderName, string[] IntendedActivities, string[] InvitedInterests, string Comms, string Message, long CreatedUtc, long ExpiresUtc, InvitationRecipient[] Recipients, string? MyResponse, long StartsUtc = 0, int AcceptedCount = 0);
    private sealed record InvitationSnapshot(InvitationView[] Feed, InvitationView[] Received, InvitationView[] Sent, int PendingCount, int FeedCount);
    private InvitationSnapshot? _invitationSnapshot;
    private HubConnection? _invitationLoadingHub;
    private DateTimeOffset _nextInvitationRefresh;
    private string _invitationPage = "Network Feed", _invitationFilter = "All";
    private bool _invitationAction;
    private string? _invitationRenderKey;
    private string? _invitationFeedback;
    private bool CanSendInvitation() => !_closing && !_busy && !_invitationAction && _hub?.State == HubConnectionState.Connected && EvaluatePresence() == "Available";
    private bool CanRespondInvitation() => !_closing && !_busy && !_invitationAction && _hub?.State == HubConnectionState.Connected && EvaluatePresence() is ("Available" or "Standby");
    private static string InvitationError(Exception ex) => ex is InvalidOperationException or HubException ? ex.Message : "Invitation request failed or timed out. Refresh before retrying; the server may have processed it.";
    private void SubscribeInvitations(HubConnection hub)
    {
        hub.On("InvitationsChanged", () => Dispatcher.UIThread.Post(() => {
            if (ReferenceEquals(hub, _hub)) { _nextInvitationRefresh = DateTimeOffset.MinValue; _ = RefreshInvitationsAsync(); }
        }));
    }
    private void ResetInvitations()
    {
        CloseNotice();
        _invitationSnapshot = null; _invitationLoadingHub = null; _nextInvitationRefresh = DateTimeOffset.MinValue; _invitationFeedback = null; _invitationRenderKey = null;
        RenderInvitations();
    }
    private InvitationSnapshot RedactInvitationParticipants(InvitationSnapshot snapshot)
    {
        bool standby = EvaluatePresence() == "Standby";
        InvitationView Redact(InvitationView i)
        {
            bool seeSender = i.SenderId == _session?.CharacterId || (standby && i.MyResponse != null);
            return i with { SenderId = seeSender ? i.SenderId : 0, SenderName = seeSender ? i.SenderName : "Activity organiser",
                Message = seeSender ? i.Message : "", Recipients = i.Recipients.Where(r => r.MemberId == _session?.CharacterId).ToArray() };
        }
        return snapshot with { Feed = snapshot.Feed.Select(Redact).ToArray(), Received = snapshot.Received.Select(Redact).ToArray(), Sent = snapshot.Sent.Select(Redact).ToArray() };
    }
    private void ClearInvitationParticipantIdentities()
    {
        if (_invitationSnapshot is not { } snapshot) return;
        _invitationSnapshot = RedactInvitationParticipants(snapshot);
        RenderInvitations();
    }
    private async Task RefreshInvitationsAsync()
    {
        if (_closing || _hub is not { State: HubConnectionState.Connected } hub || ReferenceEquals(_invitationLoadingHub, hub)) return;
        _invitationLoadingHub = hub;
        _nextInvitationRefresh = DateTimeOffset.UtcNow.AddSeconds(15);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var snapshot = await hub.InvokeAsync<InvitationSnapshot>("GetInvitations", timeout.Token);
            if (!ReferenceEquals(hub, _hub) || _closing) return;
            _invitationSnapshot = EvaluatePresence() == "Available" && _interests.Count > 0 ? snapshot : RedactInvitationParticipants(snapshot);
        }
        catch { if (ReferenceEquals(hub, _hub)) _invitationSnapshot = null; }
        finally
        {
            if (ReferenceEquals(_invitationLoadingHub, hub)) _invitationLoadingHub = null;
            if (ReferenceEquals(hub, _hub) && !_closing) RenderInvitations();
        }
    }
    private async Task SendInvitationAsync(string primary, string[] audience, string comms, int hours, string? message, int delay)
    {
        if (!CanSendInvitation() || _hub is not { } hub) throw new InvalidOperationException("Enable availability before sending invitations.");
        _invitationAction = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (audience.Length > 1)
            {
                bool supported;
                try { supported = await hub.InvokeAsync<bool>("SupportsPrimaryActivityInvitations", timeout.Token); }
                catch { supported = false; }
                if (!supported) throw new InvalidOperationException("This server does not support primary and additional activities. Update the server or select only the primary activity.");
            }
            if (!ReferenceEquals(hub, _hub) || EvaluatePresence() != "Available") throw new InvalidOperationException("Availability or connection changed.");
            await hub.InvokeAsync<string>("CreateInvitation", new { Activities = audience, PrimaryActivity = primary, Comms = comms, DurationHours = hours, Message = message, StartDelayMinutes = delay }, timeout.Token);
            if (!ReferenceEquals(hub, _hub)) throw new InvalidOperationException("Connection changed. Check My Invitations before retrying.");
        }
        finally { _invitationAction = false; _nextInvitationRefresh = DateTimeOffset.MinValue; _ = RefreshInvitationsAsync(); }
    }
    private async Task ApplyInvitationActionAsync(InvitationView invitation, string action)
    {
        if (_invitationAction || _closing || _busy || _hub is not { State: HubConnectionState.Connected } hub) return;
        if (action != "Close" && !CanRespondInvitation()) return;
        if (action == "Close" && invitation.SenderId != _session?.CharacterId) return;
        _invitationAction = true; _invitationFeedback = null;
        RenderInvitations();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (action == "Close") await hub.InvokeAsync("CloseInvitation", invitation.Id, timeout.Token);
            else await hub.InvokeAsync("RespondToInvitation", invitation.Id, action, timeout.Token);
        }
        catch (Exception ex) { if (ReferenceEquals(hub, _hub)) _invitationFeedback = InvitationError(ex); }
        finally { _invitationAction = false; _nextInvitationRefresh = DateTimeOffset.MinValue; if (ReferenceEquals(hub, _hub)) { await RefreshInvitationsAsync(); RenderInvitations(); } }
    }
    private void RenderInvitations()
    {
        var snapshot = _invitationSnapshot;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var feed = (snapshot?.Feed ?? []).Where(x => x.ExpiresUtc > now).ToArray();
        var received = (snapshot?.Received ?? []).Where(x => x.ExpiresUtc > now).ToArray();
        var sent = (snapshot?.Sent ?? []).Where(x => x.ExpiresUtc > now).ToArray();
        int pending = received.Count(x => x.MyResponse == "Pending");
        SetText("FeedCountText", snapshot == null ? "—" : feed.Length.ToString());
        SetText("PersonalCountText", snapshot == null ? "—" : pending.ToString());
        Visible("PendingInvitationsDot", pending > 0);
        foreach (var activity in Activities)
        {
            int count = feed.Count(x => x.IntendedActivities.Contains(activity));
            C<Button>(activity + "InvitationFeedButton").Content = (snapshot == null ? "—" : count.ToString()) + (count == 1 ? " active invitation  ›" : " active invitations  ›");
        }
        if (!C<Control>("InvitationBrowserPanel").IsVisible) return;
        var list = _invitationPage == "My Invitations" ? (_invitationFilter == "Sent" ? sent : received) : feed.Where(x => _invitationFilter == "All" || x.IntendedActivities.Contains(_invitationFilter)).ToArray();
        bool respond = CanRespondInvitation();
        bool available = EvaluatePresence() == "Available";
        string key = System.Text.Json.JsonSerializer.Serialize(new { list, _invitationPage, _invitationFilter, respond, available, _invitationAction, _invitationFeedback, ready = snapshot != null });
        if (_invitationRenderKey == key) return;
        _invitationRenderKey = key;
        var rows = C<StackPanel>("InvitationBrowserRows"); rows.Children.Clear();
        SetText("InvitationBrowserMessage", _invitationFeedback ?? (snapshot == null ? "Waiting for invitation data…" : list.Length == 0 ? "No active invitations." : $"{list.Length} active invitation(s)"));
        foreach (var invitation in list)
        {
            bool own = invitation.SenderId == _session?.CharacterId;
            var body = new StackPanel { Spacing = 8 };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            var senderName = new TextBlock { Text = invitation.SenderName + (own ? " (you)" : ""), FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(senderName);
            body.Children.Add(header);
            var extra = invitation.InvitedInterests.Except(invitation.IntendedActivities).ToArray();
            var activities = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var a in invitation.IntendedActivities) activities.Children.Add(ActivityLabel(a, a, 20));
            body.Children.Add(activities);
            if (extra.Length > 0) body.Children.Add(new TextBlock { Text = "Additional opportunities: " + string.Join(", ", extra), Foreground = Muted, TextWrapping = TextWrapping.Wrap });
            string start = invitation.StartsUtc > 0 ? DateTimeOffset.FromUnixTimeSeconds(invitation.StartsUtc).ToLocalTime().ToString("g") : "Now";
            body.Children.Add(new TextBlock { Text = $"{invitation.Comms} · Starts: {start} · Expires: {DateTimeOffset.FromUnixTimeSeconds(invitation.ExpiresUtc).ToLocalTime():g}", Foreground = Muted, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(invitation.Message)) body.Children.Add(new TextBlock { Text = invitation.Message, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = $"Participants: {invitation.AcceptedCount + 1}", TextWrapping = TextWrapping.Wrap });
            if (!own && invitation.MyResponse != null) body.Children.Add(new TextBlock { Text = "Your response: " + invitation.MyResponse, Foreground = Green });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(actions, 1);
            header.Children.Add(actions);
            void Action(string label, string action, bool enabled)
            {
                var button = new Button { Content = label, IsEnabled = enabled }; button.Classes.Add("card");
                button.MinWidth = 96;
                button.MinHeight = 36;
                button.Padding = new Thickness(14, 8);
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                if (action == "Accepted") button.Classes.Add("selected");
                if (action is "Close" or "Declined")
                {
                    button.Background = new SolidColorBrush(Color.Parse("#352526"));
                    button.BorderBrush = new SolidColorBrush(Color.Parse("#A65353"));
                    button.Foreground = new SolidColorBrush(Color.Parse("#F0A0A0"));
                    if (action == "Close") button.MinWidth = 140;
                    ToolTip.SetTip(button, action == "Close" ? "Close this invitation for all members" :
                        label == "Leave" ? "Leave this activity" : "Decline this invitation");
                }
                button.Click += async (_, _) => await ApplyInvitationActionAsync(invitation, action);
                actions.Children.Add(button);
            }
            if (own) Action("Close invitation", "Close", !_invitationAction && !_busy && _hub?.State == HubConnectionState.Connected);
            else
            {
                if (invitation.MyResponse != "Accepted") Action(invitation.MyResponse == "Pending" ? "Accept" : "Join", "Accepted", respond && (available || invitation.MyResponse != null));
                if (invitation.MyResponse is "Pending" or "Accepted") Action(invitation.MyResponse == "Accepted" ? "Leave" : "Decline", "Declined", respond);
            }
            rows.Children.Add(new Border { Background = new SolidColorBrush(Color.Parse("#222B2A")), Padding = new Thickness(14), CornerRadius = new CornerRadius(7), Child = body });
        }
    }
}
