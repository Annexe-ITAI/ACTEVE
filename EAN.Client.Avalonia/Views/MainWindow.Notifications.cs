using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using System.Text.Json;
using EAN.Client.Avalonia.Platform;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private sealed class NoticePreferences
    {
        public bool[] Enabled { get; set; } = [true, true, true];
        public int[] Threshold { get; set; } = [5, 3, 3];
        public int Cooldown { get; set; } = 15;
        public bool IncludeOther { get; set; } = true;
        public bool Sound { get; set; } = true;
        public int Volume { get; set; } = 50;
    }
    private sealed record Notice(string Key, InvitationView Invitation, string Kind);
    private static readonly int[] NoticeCooldowns = [1, 5, 10, 15, 30];
    private static string NoticeFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACTEVE", "Avalonia");
    private static string NoticeSettingsPath => Path.Combine(NoticeFolder, "notifications.json");
    private static string NoticeReceiptsPath => Path.Combine(NoticeFolder, "notification-receipts.json");
    private NoticePreferences _noticePreferences = new();
    private Dictionary<string,long> _noticeReceipts = new();
    private (string Network, long Id)? _noticeOwner;
    private readonly bool[] _noticeLatched = new bool[3];
    private readonly DateTimeOffset[] _noticeLast = new DateTimeOffset[3];
    private Window? _noticeWindow;
    private string[] _visibleNoticeKeys = [];
    private int[] _visibleOpportunityIndices = [];
    private bool _noticeSoundBusy;
    private bool _noticeSettingsLoading;
    private readonly DispatcherTimer _noticeVolumePreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private DateTimeOffset _noticeNextCleanup;

    private static T? ReadNoticeFile<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path)); }
        catch { return null; }
    }
    private static bool WriteNoticeFile<T>(string path, T value)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(NoticeFolder);
            temp = Path.Combine(NoticeFolder, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(value));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, path, true);
            return true;
        }
        catch { return false; }
        finally { if (temp != null) try { File.Delete(temp); } catch { } }
    }
    private void InitializeNotifications()
    {
        _noticeSettingsLoading = true;
        _noticePreferences = ReadNoticeFile<NoticePreferences>(NoticeSettingsPath) ?? new();
        var p = _noticePreferences;
        if (p.Enabled == null || p.Enabled.Length != 3) p.Enabled = [true,true,true];
        if (p.Threshold == null || p.Threshold.Length != 3) p.Threshold = [5,3,3];
        if (!NoticeCooldowns.Contains(p.Cooldown)) p.Cooldown = 15;
        p.Volume = Math.Clamp(p.Volume, 0, 100);
        _noticeReceipts = ReadNoticeFile<Dictionary<string,long>>(NoticeReceiptsPath) ?? new();
        PruneNoticeReceipts();
        for (int i=0; i<Activities.Length; i++)
        {
            string a = Activities[i];
            p.Threshold[i] = Math.Clamp(p.Threshold[i], 1, 10000);
            var check = C<CheckBox>("Notify"+a+"Check");
            var number = C<NumericUpDown>("Notify"+a+"Threshold");
            check.IsChecked = p.Enabled[i]; number.Value = p.Threshold[i]; number.IsEnabled = p.Enabled[i];
            check.IsCheckedChanged += (_, _) => { number.IsEnabled = check.IsChecked == true; SaveNotificationPreferences(); };
            number.ValueChanged += (_, _) => SaveNotificationPreferences();
        }
        C<CheckBox>("OpportunityIncludeOtherCheck").IsChecked = p.IncludeOther;
        C<ComboBox>("OpportunityCooldownCombo").SelectedIndex = Array.IndexOf(NoticeCooldowns,p.Cooldown);
        C<CheckBox>("NotificationSoundCheck").IsChecked = p.Sound;
        C<Slider>("NotificationVolumeSlider").Value = p.Volume;
        C<CheckBox>("OpportunityIncludeOtherCheck").IsCheckedChanged += (_, _) => SaveNotificationPreferences();
        C<ComboBox>("OpportunityCooldownCombo").SelectionChanged += (_, _) => SaveNotificationPreferences();
        var volumeSlider = C<Slider>("NotificationVolumeSlider");
        volumeSlider.IsEnabled = p.Sound;
        C<CheckBox>("NotificationSoundCheck").IsCheckedChanged += (_, _) =>
        {
            SaveNotificationPreferences();
            volumeSlider.IsEnabled = _noticePreferences.Sound;
            if (!_noticePreferences.Sound) _noticeVolumePreviewTimer.Stop();
        };
        _noticeVolumePreviewTimer.Tick += async (_, _) =>
        {
            if (_closing || !_noticePreferences.Sound || _noticePreferences.Volume == 0 ||
                !C<Control>("SettingsPanel").IsVisible || !C<Control>("SettingsNotificationsPanel").IsVisible)
            {
                _noticeVolumePreviewTimer.Stop();
                return;
            }
            // Wait for existing audio to finish rather than interrupting a real alert.
            if (_noticeSoundBusy) return;
            _noticeVolumePreviewTimer.Stop();
            await PlayNoticeSoundAsync();
        };
        volumeSlider.ValueChanged += (_, _) =>
        {
            if (_noticeSettingsLoading) return;
            SaveNotificationPreferences();
            _noticeVolumePreviewTimer.Stop();
            if (!_closing && _noticePreferences.Sound && _noticePreferences.Volume > 0 &&
                C<Control>("SettingsPanel").IsVisible && C<Control>("SettingsNotificationsPanel").IsVisible)
                _noticeVolumePreviewTimer.Start();
        };
        _noticeSettingsLoading = false;
    }
    private void SaveNotificationPreferences()
    {
        if (_noticeSettingsLoading) return;
        var p = _noticePreferences;
        bool opportunityChanged = false;
        for (int i=0; i<Activities.Length; i++)
        {
            string a = Activities[i];
            bool enabled = C<CheckBox>("Notify"+a+"Check").IsChecked == true;
            int threshold = (int)Math.Clamp(C<NumericUpDown>("Notify"+a+"Threshold").Value ?? p.Threshold[i], 1m, 10000m);
            if (enabled != p.Enabled[i] || threshold != p.Threshold[i]) { _noticeLatched[i] = false; opportunityChanged = true; }
            p.Enabled[i] = enabled; p.Threshold[i] = threshold;
        }
        int index = C<ComboBox>("OpportunityCooldownCombo").SelectedIndex;
        if (index >= 0 && index < NoticeCooldowns.Length) p.Cooldown = NoticeCooldowns[index];
        bool include = C<CheckBox>("OpportunityIncludeOtherCheck").IsChecked == true;
        opportunityChanged |= include != p.IncludeOther;
        p.IncludeOther = include;
        p.Sound = C<CheckBox>("NotificationSoundCheck").IsChecked == true;
        p.Volume = (int)Math.Clamp(Math.Round(C<Slider>("NotificationVolumeSlider").Value),0,100);
        if (opportunityChanged && _visibleOpportunityIndices.Length > 0) CloseNotice();
        SetText("NotificationSettingsMessage", WriteNoticeFile(NoticeSettingsPath,p) ? "Notification settings saved." : "Could not save settings; changes apply to this session only.");
    }
    private async Task PlayNoticeSoundAsync()
    {
        if (_noticeSoundBusy || _closing || !_noticePreferences.Sound) return;
        if (_noticePreferences.Volume == 0) return;
        _noticeSoundBusy = true;
        try
        {
            bool ok = await NotificationAudio.PlayAsync(_noticePreferences.Volume);
            if (!_closing && !ok) SetText("NotificationSettingsMessage", "Sound unavailable. On Linux, install paplay (PulseAudio tools) or aplay (ALSA utilities). Check your audio output.");
        }
        catch { if (!_closing) SetText("NotificationSettingsMessage","Notification sound could not be played."); }
        finally { _noticeSoundBusy = false; }
    }
    private void PruneNoticeReceipts()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool changed = false;
        foreach(var key in _noticeReceipts.Where(x=>x.Value<=now).Select(x=>x.Key).ToArray()) changed |= _noticeReceipts.Remove(key);
        if (changed) WriteNoticeFile(NoticeReceiptsPath,_noticeReceipts);
        _noticeNextCleanup = DateTimeOffset.UtcNow.AddMinutes(1);
    }
    private string NoticeKey(InvitationView i, string kind) => JsonSerializer.Serialize(new { Network = _serverAddress, Member = _session?.CharacterId, Invitation = i.Id, Kind = kind });
    private List<Notice> CurrentInvitationNotices(long now)
    {
        var list = new List<Notice>();
        if (_invitationSnapshot is not { } s) return list;
        void Add(InvitationView i,string kind) => list.Add(new(NoticeKey(i,kind),i,kind));
        foreach(var i in s.Received.Where(i=>i.ExpiresUtc>now && i.MyResponse=="Pending")) Add(i,"received");
        foreach(var i in s.Sent.Where(i=>i.ExpiresUtc>now && i.SenderId==_session?.CharacterId && i.AcceptedCount > 0)) Add(i,"active");
        foreach(var i in s.Received.Concat(s.Sent).GroupBy(i=>i.Id).Select(g=>g.First()))
            if (i.ExpiresUtc>now && i.StartsUtc>i.CreatedUtc && now>=i.StartsUtc && now<i.StartsUtc+300 &&
                (i.SenderId==_session?.CharacterId ? i.AcceptedCount > 0 : i.MyResponse=="Accepted")) Add(i,"start");
        return list.OrderByDescending(n=>n.Kind=="start").ToList();
    }
    private void CloseNotice()
    {
        var popup = _noticeWindow; _noticeWindow = null; _visibleNoticeKeys = []; _visibleOpportunityIndices = [];
        popup?.Close();
    }
    private void NotificationTick()
    {
        if (_noticeSettingsLoading) return;
        if (DateTimeOffset.UtcNow>=_noticeNextCleanup) PruneNoticeReceipts();
        (string Network, long Id)? owner = _session == null ? null : (_serverAddress,_session.CharacterId);
        if (_noticeOwner != owner)
        {
            CloseNotice(); _noticeOwner = owner; Array.Clear(_noticeLatched); Array.Clear(_noticeLast);
        }
        bool ready = owner!=null && _hub?.State==HubConnectionState.Connected && _networkCounts!=null;
        bool allowed = !_closing && !_busy && !_characterEdit && !_invitationAction && _participationReady && !_participationPromptPending && owner!=null && _hub?.State==HubConnectionState.Connected && EvaluatePresence() is ("Available" or "Standby");
        if (!allowed)
        {
            CloseNotice();

            return;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var notices = CurrentInvitationNotices(now);
        if (_visibleNoticeKeys.Length>0 && _visibleNoticeKeys.Any(k=>!notices.Any(n=>n.Key==k))) CloseNotice();
        var next = notices.FirstOrDefault(n=>!_noticeReceipts.ContainsKey(n.Key));
        if (next!=null && _visibleOpportunityIndices.Length>0)
        {
            foreach(int i in _visibleOpportunityIndices) _noticeLatched[i]=false;
            CloseNotice();
        }
        if (next!=null && _noticeWindow==null)
        {
            var pending=notices.Where(n=>n.Kind=="received" && !_noticeReceipts.ContainsKey(n.Key)).ToArray();
            ShowInvitationNotification(next.Kind=="received" && pending.Length>1 ? pending : [next]);
        }
        if (!ready)
        {
            if (_visibleOpportunityIndices.Length>0) CloseNotice();

            return;
        }
        // Anonymous histogram of interest combinations; remove our own contribution.
        var histogram = _networkCounts!.Masks.ToArray();
        int ownMask = _networkCounts.OwnMask;
        if (ownMask > 0 && ownMask < histogram.Length) histogram[ownMask] = Math.Max(0, histogram[ownMask] - 1);
        var counts = Activities.Select((a, i) => Enumerable.Range(1, 7).Where(mask => (mask & (1 << i)) != 0).Sum(mask => histogram[mask])).ToArray();
        var triggered = new List<int>();
        for(int i=0;i<Activities.Length;i++)
        {
            int count=counts[i]; bool enabled=_noticePreferences.Enabled[i]; int threshold=_noticePreferences.Threshold[i];

            if(!enabled || count<threshold) _noticeLatched[i]=false;
            else if(!_noticeLatched[i] && DateTimeOffset.UtcNow-_noticeLast[i]>=TimeSpan.FromMinutes(_noticePreferences.Cooldown)) triggered.Add(i);
        }
        if(_visibleOpportunityIndices.Any(i=>!_noticePreferences.Enabled[i] || counts[i]<_noticePreferences.Threshold[i])) CloseNotice();
        if(triggered.Count>0 && _noticeWindow==null && next==null && _invitationSnapshot!=null)
        {
            ShowOpportunityNotification(triggered.ToArray(),counts,histogram);
            foreach(int i in triggered) { _noticeLatched[i]=true; _noticeLast[i]=DateTimeOffset.UtcNow; }
        }
    }
    private void OpenNotice(string heading, Action<StackPanel,Window> build)
    {
        var edge = new SolidColorBrush(Color.Parse("#394847"));
        var background = new SolidColorBrush(Color.Parse("#141919"));
        var popup = new Window { Title="ACTEVE — "+heading, Width=440, SizeToContent=SizeToContent.Height, MaxHeight=620, CanResize=false, Topmost=true, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual, Background=background };
        var panel = new StackPanel { Spacing=10 };
        var brand = new StackPanel { Orientation=Orientation.Horizontal };
        brand.Children.Add(new TextBlock { Text="ACT", FontSize=24, FontWeight=FontWeight.Bold, Foreground=Brushes.White });
        brand.Children.Add(new TextBlock { Text="EVE", FontSize=24, FontWeight=FontWeight.Bold, Foreground=Green });
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        header.Children.Add(brand);
        if (!string.IsNullOrWhiteSpace(_session?.CharacterName))
        {
            var recipient = new TextBlock { Text=_session.CharacterName, FontSize=13,
                FontWeight=FontWeight.SemiBold, Foreground=Muted, TextWrapping=TextWrapping.Wrap,
                TextAlignment=TextAlignment.Right, HorizontalAlignment=HorizontalAlignment.Right,
                VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(12,0,0,0) };
            Grid.SetColumn(recipient, 1);
            header.Children.Add(recipient);
        }
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock { Text=heading, FontSize=20, FontWeight=FontWeight.SemiBold, Foreground=Green, TextWrapping=TextWrapping.Wrap });
        build(panel,popup);
        popup.Content=new ScrollViewer { Content=new Border { Margin=new Thickness(12), Padding=new Thickness(16), CornerRadius=new CornerRadius(7), BorderBrush=edge, BorderThickness=new Thickness(1), Child=panel }, HorizontalScrollBarVisibility=global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        popup.Closed += (_,_)=> { if(ReferenceEquals(_noticeWindow,popup)) { _noticeWindow=null; _visibleNoticeKeys=[]; _visibleOpportunityIndices=[]; } };
        _noticeWindow=popup;
        // Anchor notifications to the working area of the screen containing ACTEVE.
        // Screen coordinates are physical pixels; window sizes are logical units.
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        void PositionNotice()
        {
            if (screen == null) return;
            var area = screen.WorkingArea;
            double scale = screen.Scaling;
            var size = popup.FrameSize ?? popup.ClientSize;
            int width = (int)Math.Ceiling((size.Width > 0 ? size.Width : popup.Width) * scale);
            int height = (int)Math.Ceiling((size.Height > 0 ? size.Height : popup.MaxHeight) * scale);
            int margin = (int)Math.Ceiling(12 * scale);
            popup.Position = new PixelPoint(Math.Max(area.X, area.Right - width - margin),
                Math.Max(area.Y, area.Bottom - height - margin));
        }
        void QueueNoticePosition() => global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_noticeWindow, popup) && popup.IsVisible) PositionNotice();
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
        popup.Opened += (_, _) => QueueNoticePosition();
        popup.SizeChanged += (_, _) => QueueNoticePosition();
        try { PositionNotice(); popup.Show(); QueueNoticePosition(); }
        catch { CloseNotice(); throw; }
        _ = PlayNoticeSoundAsync();
    }
    private static TextBlock NoticeText(string text, bool muted=false) => new() { Text=text, TextWrapping=TextWrapping.Wrap, Foreground=muted?Muted:Brushes.White };
    private static Button NoticeButton(string label, bool primary, Action click)
    {
        var b=new Button { Content=label, Padding=new Thickness(12,8), HorizontalContentAlignment=HorizontalAlignment.Center };
        b.Classes.Add("card"); if(primary) b.Classes.Add("selected"); b.Click+=(_,_)=>click(); return b;
    }
    private void ShowInvitationNotification(Notice[] notices)
    {
        var first=notices[0]; var i=first.Invitation;
        string heading=notices.Length>1?"New invitations":first.Kind switch { "active"=>"Your invitation is active", "start"=>"Activity starting now", _=>"New invitation" };
        OpenNotice(heading,(panel,popup)=>
        {
            if(notices.Length>1) panel.Children.Add(NoticeText($"{notices.Length} pending invitations. Open My Invitations to review them."));
            else
            {
                panel.Children.Add(NoticeText(first.Kind=="received"?i.SenderName+" is looking for members to participate.":first.Kind=="active"?"A member accepted your invitation.":"The intended starting time has arrived."));
                foreach(string a in i.IntendedActivities) panel.Children.Add(ActivityLabel(a,a,22));
                var additional=i.InvitedInterests.Except(i.IntendedActivities).ToArray();
                if(additional.Length>0) panel.Children.Add(NoticeText("Additional opportunities: "+string.Join(", ",additional),true));
                panel.Children.Add(NoticeText(i.Comms+" · "+(i.StartsUtc>i.CreatedUtc?"Starts: "+DateTimeOffset.FromUnixTimeSeconds(i.StartsUtc).ToLocalTime().ToString("g"):"Starting now")+" · Expires: "+DateTimeOffset.FromUnixTimeSeconds(i.ExpiresUtc).ToLocalTime().ToString("g"),true));
                if(!string.IsNullOrWhiteSpace(i.Message)) panel.Children.Add(NoticeText(i.Message));
            }
            var actions=new StackPanel { Spacing=6 };
            void View() { CloseNotice(); ShowFeed("My Invitations",i.SenderId==_session?.CharacterId?"Sent":"Received"); RestoreDesktopWindow(); }
            if (notices.Length==1 && first.Kind=="received")
            {
                async Task Respond(string response)
                {
                    if (!CanRespondInvitation() || !_visibleNoticeKeys.Contains(first.Key)) return;
                    if (!CurrentInvitationNotices(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Any(n=>n.Key==first.Key)) { CloseNotice(); return; }
                    View();
                    await ApplyInvitationActionAsync(i,response);
                }
                actions.Children.Add(NoticeButton("Accept",true,async ()=>await Respond("Accepted")));
                actions.Children.Add(NoticeButton("Decline",false,async ()=>await Respond("Declined")));
            }
            actions.Children.Add(NoticeButton("View invitations",notices.Length>1 || first.Kind!="received",View));
            actions.Children.Add(NoticeButton("Dismiss",false,CloseNotice));
            panel.Children.Add(actions);
        });
        _visibleNoticeKeys=notices.Select(n=>n.Key).ToArray();
        foreach(var n in notices) _noticeReceipts[n.Key]=n.Invitation.ExpiresUtc;
        if(!WriteNoticeFile(NoticeReceiptsPath,_noticeReceipts)) SetText("NotificationSettingsMessage","Notification receipts could not be saved; alerts may repeat after restarting.");
    }
    private void ShowOpportunityNotification(int[] indices,int[] counts,int[] histogram)
    {
        var selected=indices.Select(i=>Activities[i]).ToHashSet(StringComparer.Ordinal);
        int selectedMask = indices.Aggregate(0, (mask, i) => mask | (1 << i));
        OpenNotice("Activity opportunities",(panel,popup)=>
        {
            panel.Children.Add(NoticeText("Your activity notification threshold has been reached."));
            foreach(int i in indices) panel.Children.Add(ActivityLabel(Activities[i],$"{Activities[i]}: {counts[i]} interested",22));
            int primary=Enumerable.Range(1,7).Where(mask=>(mask & selectedMask)!=0).Sum(mask=>histogram[mask]);
            if(indices.Length>1) panel.Children.Add(NoticeText($"{primary} unique interested members across these activities.",true));
            if(_noticePreferences.IncludeOther)
            {
                var remaining=Enumerable.Range(1,7).Where(mask=>(mask & selectedMask)==0).ToArray();
                panel.Children.Add(NoticeText("Additional opportunities",true));
                foreach(string a in Activities.Where(a=>!selected.Contains(a))) panel.Children.Add(ActivityLabel(a,$"{a}: +{histogram[1 << Array.IndexOf(Activities,a)]} available",18));
                if(Activities.Length-selected.Count>1) panel.Children.Add(NoticeText($"Shared Interests: +{remaining.Where(mask=>mask is 3 or 5 or 6 or 7).Sum(mask=>histogram[mask])} available"));
                panel.Children.Add(NoticeText($"{primary+remaining.Sum(mask=>histogram[mask])} unique interested members in total."));
            }
            panel.Children.Add(NoticeText("Counts exclude you and represent potential participants, not commitments.",true));
            var actions=new StackPanel { Spacing=6 };
            actions.Children.Add(NoticeButton("View Overview",true,()=>{ CloseNotice(); ShowOverview(); RestoreDesktopWindow(); }));
            actions.Children.Add(NoticeButton("Dismiss",false,CloseNotice));
            panel.Children.Add(actions);
        });
        _visibleOpportunityIndices=indices;
    }
}
