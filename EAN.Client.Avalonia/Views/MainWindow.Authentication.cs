using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using EAN.Client.Avalonia.Authentication;
using Microsoft.AspNetCore.SignalR.Client;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private const string EveSsoClientId = "9cf28df4ec754810be9218b35dd755a3";
    private const string PrivacyVersion = "15-anonymous-participants";
    private readonly HashSet<string> _acknowledged = new(StringComparer.Ordinal);
    private CancellationTokenSource? _signInCancellation;
    private HubConnection? _hub;
    private Session? _session;
    private string _serverAddress = "";
    private bool _busy;
    private bool _closing;
    private sealed record Session(string SessionToken, string CharacterName, long CharacterId,
        DateTimeOffset ExpiresUtc, long CorporationId = 0, long AllianceId = 0,
        string? CorporationName = null, string? AllianceName = null, string? NetworkType = null,
        long NetworkId = 0, string? NetworkName = null);

    private void ShowConnectScreen()
    {
        ShowOverview();
        Visible("OverviewPanel", false);
        Visible("ConnectPanel", true);
        if (_hiddenToTray && !_closing) RestoreDesktopWindow();
    }

    private static bool TryValidateServerAddress(string? input, out string address)
    {
        address = "";
        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var uri)) return false;
        bool local = uri.Host is "127.0.0.1" or "[::1]" || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (uri.Scheme != Uri.UriSchemeHttps && !(local && uri.Scheme == Uri.UriSchemeHttp)) return false;
        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        if (uri.AbsolutePath.TrimEnd('/') is not ("" or "/activity")) return false;
        address = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    private static HttpClient NewHttp() => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(40) };

    private async void Connect_Click(object? sender, RoutedEventArgs e) => await SignInAsync(false);

    private async Task SignInAsync(bool automatic)
    {
        if (_closing || _busy || _session != null) return;
        if (!TryValidateServerAddress(C<TextBox>("NetworkAddressBox").Text, out var address))
        { SetText("ConnectionMessage", "Enter a valid HTTPS server address. HTTP is allowed only for local testing."); return; }
        _busy = true;
        C<Button>("ConnectButton").IsEnabled = false;
        C<TextBox>("NetworkAddressBox").IsEnabled = false;
        using var cancellation = new CancellationTokenSource();
        _signInCancellation = cancellation;
        try
        {
            var key = PrivacyVersion + ":" + address;
            if (!_acknowledged.Contains(key))
            {
                if (automatic) return;
                if (!await ShowNetworkPrivacyAsync(address)) { SetText("ConnectionMessage", "Sign-in cancelled. No authentication request was sent."); return; }
                _acknowledged.Add(key);
            }
            _serverAddress = address;
            _storageWarning = false;
            _rememberCurrent = C<CheckBox>("RememberSignInCheck").IsChecked == true;
            C<CheckBox>("RememberSignInCheck").IsEnabled = false;
            Visible("CancelSignInButton", true);
            EveSsoDesktop.SsoTokens tokens;
            if (automatic)
            {
                SetText("ConnectionMessage", "Restoring saved EVE sign-in…");
                string? saved;
                try { saved = await SecureRefreshStore.LoadAsync(address, EveSsoClientId); }
                catch { SetText("ConnectionMessage", "Secure storage unavailable. Sign in manually."); return; }
                if (string.IsNullOrWhiteSpace(saved)) { await ForgetSavedSignInAsync(address); SetText("ConnectionMessage", "No saved credential. Sign in with EVE Online."); return; }
                cancellation.Token.ThrowIfCancellationRequested();
                _refreshToken = saved;
                tokens = await EveSsoDesktop.RefreshAsync(EveSsoClientId, saved, cancellation.Token);
                _refreshToken = tokens.RefreshToken ?? saved;
                await PersistRefreshAsync(); // Persist rotation even if the network is temporarily down.
            }
            else
            {
                // Do not automatically reuse an old credential after a new interactive attempt.
                bool requested = _rememberCurrent;
                bool hadSaved = _savedNetwork.RememberSignIn;
                string oldAddress = _savedNetwork.ServerAddress;
                if (hadSaved && TryValidateServerAddress(oldAddress, out var old))
                {
                    if (!await ForgetSavedSignInAsync(old)) _storageWarning = true;
                }
                _rememberCurrent = requested;
                C<CheckBox>("RememberSignInCheck").IsChecked = requested;
                if (!SaveNetworkPreferences(address, false)) _storageWarning = true;
                SetText("ConnectionMessage", "Opening EVE Online sign-in...");
                tokens = await EveSsoDesktop.SignInWithTokensAsync(EveSsoClientId, cancellation.Token);
                _refreshToken = tokens.RefreshToken;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            SetText("ConnectionMessage", "Connecting to your network...");
            _session = await RequestSessionAsync(tokens.AccessToken, cancellation.Token);
            await OpenSessionHubAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!automatic) await PersistRefreshAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            StartSessionMaintenance();
            ShowOverview();
            await BeginParticipationAsync(cancellation.Token);
            if (_storageWarning) ShowSessionStatus("Connected", "Connected — secure storage unavailable or incomplete; check saved sign-in settings.");
        }
        catch (Exception ex)
        {
            bool forgotten = ex is not EveSsoDesktop.RefreshRejectedException || await ForgetSavedSignInAsync(address);
            await DisconnectAsync();
            SetText("ConnectionMessage", !forgotten ? "Saved credential rejected; removal or settings update failed. Check your system credential store." : cancellation.IsCancellationRequested ? "Sign-in cancelled." : ex switch { TimeoutException => "Sign-in timed out.", NetworkUpdateRequiredException => "This network requires an updated ACTEVE Client.", MemberAlreadyConnectedException => "Character already connected. Disconnect the other Client before signing in, or wait for its session to release.", UnauthorizedAccessException => "Sign-in or network membership rejected.", _ => "Sign-in failed (" + ex.GetType().Name + "). Check the server address and connection." });
        }
        finally
        {
            _signInCancellation = null;
            Visible("CancelSignInButton", false);
            C<Button>("ConnectButton").IsEnabled = true;
            C<TextBox>("NetworkAddressBox").IsEnabled = true;
            C<CheckBox>("RememberSignInCheck").IsEnabled = true;
            _busy = false;
            ParticipationTick();
        }
    }

    private void CancelSignIn_Click(object? sender, RoutedEventArgs e) => _signInCancellation?.Cancel();
    private async Task DisconnectAsync()
    {
        await StopSessionMaintenanceAsync();
        await ClearSessionAsync();
        ResetSessionPresentation();
    }
    private void ResetSessionPresentation()
    {
        SetText("ServerConnectionText", "Disconnected");
        SetText("SettingsNetworkStatusText", "Disconnected");
        SetText("CharacterStatusText", "Not connected");
        SetText("PublicCharacterNameText", "Not signed in");
        SetText("MainCharacterNameText", "Not signed in");
        SetText("PublicCorporationNameText", "Not connected");
        SetText("AllianceNameText", "Not connected");
        Visible("SettingsNetworkServerText", false);
        Visible("NetworkAddressMaskedText", true);
    }
    private async void ChangeNetwork_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _busy || _characterEdit) return;
        _busy = true;
        try
        {
            await DisconnectAsync();
            bool forgotten = await ForgetSavedSignInAsync(_serverAddress);
            ShowConnectScreen();
            SetText("ConnectionMessage", forgotten ? "Sign in to your network." : "Signed out, but saved credential removal or settings update failed. Check your system credential store before leaving this device.");
        }
        finally { _busy = false; }
    }
    private void LocalSignOut_Click(object? sender, RoutedEventArgs e) => ChangeNetwork_Click(sender, e);
    private void NetworkAddressReveal_Click(object? sender, RoutedEventArgs e)
    {
        bool reveal = !C<TextBlock>("SettingsNetworkServerText").IsVisible;
        Visible("SettingsNetworkServerText", reveal);
        Visible("NetworkAddressMaskedText", !reveal);
    }
    private async void PrivacyNotice_Click(object? sender, RoutedEventArgs e) => await ShowNetworkPrivacyAsync(null);
    private async Task<bool> ShowNetworkPrivacyAsync(string? address)
    {
        var dialog = new Window { Title = "ACTEVE privacy notice", Width = 620, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        void Section(string title, string content) { body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = Green }); body.Children.Add(new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap }); }
        if (address != null) Section("Your selected network", address + "\nOnly continue if you trust this server operator.");
        Section("Your network", "ACTEVE networks are independently hosted. Your server operator can access stored character identities, linked characters, interests, invitations and current connections, even when your presence is hidden.");
        Section("EVE sign-in and activity", "Your password is handled by EVE Online. Your access token is sent to the selected server to verify membership. A refresh credential is sent only to EVE Online for automatic renewal. If you choose Remember sign-in, it is saved in your operating system secure credential store for automatic sign-in on launch; otherwise it is held in memory. No plaintext credential fallback is used. ACTEVE does not request additional ESI scopes, detect EVE clients, inspect applications or monitor foreground windows. Optional idle detection uses local operating system inactivity counters or input-idle threshold events, never input content. Supported Linux desktops use X11, GNOME IdleMonitor or Wayland input-idle notifications; unsupported desktops use manual availability expiry.");
        Section("Public identity images", "ACTEVE downloads your character portrait, corporation logo, alliance logo, and public available member portraits directly from the public EVE Online image service (images.evetech.net). These requests contain public identity IDs and expose your IP address to the image service, but do not include EVE or ACTEVE tokens. Images are held in memory for the current sign-in.");
        Section("What others see", "ACTEVE connects with Hidden presence until participation is determined. Enabled can publish Available; Notifications Only sends Standby (hidden from public availability); Disabled sends Hidden. Only the effective status is sent, never raw idle durations. Participation preferences, personal interest selections and explicit disable deadlines are saved locally. Anonymous activity totals remain visible when unavailable. Available members with saved interests and an activity selection can receive matching member identities. Invitation feeds show participant counts and your own response, not lists of participant identities. Organiser identity and message are visible to the organiser, Available viewers with personal interests, and relevant Standby recipients; other viewers receive anonymous summaries. Invitations may remain visible until closed or expired. Aggregate totals can still reveal changes in small networks.");
        Section("Your data and choices", "The server stores profiles, linked characters, preferences and invitation records. Hosting services may log IP addresses. Logging out revokes the session where possible without deleting your profile. Operational logs and automatic backups default to seven days on new networks; the newest successful backup and other backups, migration archives or host logs may be kept longer. The server address, remember-sign-in preference and acknowledgement are saved locally, per server address and notice version. Logging out attempts to remove the saved refresh credential.");
        Section("Notifications", "Notification preferences and expiring invitation notification receipts are stored locally on this device. Receipts contain the network address, member ID, invitation ID, notice type and expiry time to prevent duplicate alerts. Expired receipts are cleaned up on startup and periodically while signed in. Notification sounds are played locally; no notification telemetry is sent.");
        Section("Contact", "For data access or removal requests, contact your network administrator. For application issues, contact Annexe in-game. Only connect to trusted networks. Notice version: " + PrivacyVersion);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = address == null ? "Close" : "Cancel" }; cancel.Click += (_, _) => dialog.Close(false); buttons.Children.Add(cancel);
        if (address != null) { var agree = new Button { Content = "I agree and continue" }; agree.Click += (_, _) => dialog.Close(true); buttons.Children.Add(agree); }
        body.Children.Add(buttons); dialog.Content = new ScrollViewer { Content = body };
        return await dialog.ShowDialog<bool>(this);
    }
}
