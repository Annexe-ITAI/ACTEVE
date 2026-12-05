using System;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;
using Renci.SshNet.Common;
using Windows.Storage.Pickers;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private SshClient? _ssh;
    private PrivateKeyFile? _key;
    private string? _keyPath;
    private bool _connecting;
    private bool _closing;
    private CancellationTokenSource? _connectionCancellation;
    private DispatcherTimer? _connectionMonitor;

    private void AuthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyPanel is null || PasswordInput is null) return;
        bool key = AuthBox.SelectedIndex == 0;
        KeyPanel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        PasswordInput.Visibility = key ? Visibility.Collapsed : Visibility.Visible;
        PasswordInput.Password = "";
        PassphraseBox.Password = "";
    }

    private async void PickKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null || _connecting || _closing) return;
            _keyPath = file.Path;
            KeyLabel.Text = file.Name;
        }
        catch { ConnectionError.Text = "Could not open the key picker."; }
    }

    private async Task ConnectHostAsync()
    {
        if (_connecting || _ssh is not null) return;
        string host = HostBox.Text.Trim(), user = UserBox.Text.Trim();
        string fingerprint = FingerprintBox.Text.Trim();
        if (fingerprint.StartsWith("SHA256:", StringComparison.Ordinal)) fingerprint = fingerprint[7..];
        fingerprint = fingerprint.TrimEnd('=');
        try { if (Convert.FromBase64String(fingerprint + "=").Length != 32) throw new FormatException(); }
        catch { ConnectionError.Text = "Enter a trusted SHA256 host fingerprint from the server console."; return; }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || string.IsNullOrWhiteSpace(user) || !int.TryParse(PortBox.Text, out int port) || port < 1 || port > 65535)
        { ConnectionError.Text = "Enter a valid hostname or IP, username and SSH port."; return; }
        bool useKey = AuthBox.SelectedIndex == 0;
        if (useKey && string.IsNullOrEmpty(_keyPath)) { ConnectionError.Text = "Select your private key first."; return; }
        if (!useKey && string.IsNullOrEmpty(PasswordInput.Password)) { ConnectionError.Text = "Enter your SSH password."; return; }
        string secret = useKey ? PassphraseBox.Password : PasswordInput.Password;
        string? path = _keyPath;
        PasswordInput.Password = ""; PassphraseBox.Password = "";
        _connecting = true;
        SetConnectionInputs(false);
        ConnectionError.Text = "";
        FooterStatus.Text = HostStatus.Text = "Connecting…";
        RenderStep();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _connectionCancellation = cts;
        SshClient? candidate = null;
        PrivateKeyFile? candidateKey = null;
        bool verified = false, mismatch = false;
        try
        {
            AuthenticationMethod auth;
            if (useKey)
            {
                candidateKey = string.IsNullOrEmpty(secret) ? new PrivateKeyFile(path!) : new PrivateKeyFile(path!, secret);
                auth = new PrivateKeyAuthenticationMethod(user, candidateKey);
            }
            else auth = new PasswordAuthenticationMethod(user, secret);
            var info = new ConnectionInfo(host, port, user, auth) { Timeout = TimeSpan.FromSeconds(15) };
            candidate = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(20) };
            candidate.HostKeyReceived += (_, e) =>
            {
                e.CanTrust = string.Equals(e.FingerPrintSHA256.TrimEnd('='), fingerprint, StringComparison.Ordinal);
                verified = e.CanTrust;
                if (!e.CanTrust) mismatch = true;
            };
            await candidate.ConnectAsync(cts.Token);
            if (!verified || !candidate.IsConnected || _closing || cts.IsCancellationRequested) throw new InvalidOperationException();
            _trustedFingerprint = fingerprint;
            _ssh = candidate; candidate = null;
            _key = candidateKey; candidateKey = null;
            HostDetail.Text = host;
            FooterStatus.Text = HostStatus.Text = "SSH connected";
            ConnectionNotice.Title = "Verified SSH connection";
            ConnectionNotice.Message = "Host identity verified. Secure connection established.";
            _step = 1;
            _connectionMonitor ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _connectionMonitor.Tick -= MonitorConnection;
            _connectionMonitor.Tick += MonitorConnection;
            _connectionMonitor.Start();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                ConnectionError.Text = mismatch ? "Host fingerprint mismatch. Connection rejected before authentication." : ex switch
                {
                    SshAuthenticationException => "Authentication failed. Check username and credentials.",
                    OperationCanceledException => "Connection timed out or was cancelled.",
                    SshOperationTimeoutException => "SSH connection timed out.",
                    IOException => "Could not read the private key or establish the connection.",
                    _ => "SSH connection failed. Check host, port, key format, passphrase and server access."
                };
                HostStatus.Text = FooterStatus.Text = "Disconnected";
            }
        }
        finally
        {
            candidate?.Dispose(); candidateKey?.Dispose();
            _connectionCancellation = null; cts.Dispose();
            _connecting = false;
            if (!_closing) { SetConnectionInputs(true); RenderStep(); }
        }
    }

    private void SetConnectionInputs(bool enabled)
    {
        foreach (var control in new Control[] { HostBox, UserBox, PortBox, AuthBox, PasswordInput, PassphraseBox, FingerprintBox, KeyPickButton }) control.IsEnabled = enabled;
    }

    private void MonitorConnection(object? sender, object e)
    {
        if (!_transferring && !_inspecting && _ssh is not null && !_ssh.IsConnected)
        {
            CloseConnection(); _step = 0; ShowPage("setup");
            ConnectionError.Text = "SSH connection lost. Connect again to continue.";
        }
    }

    private void CloseConnection()
    {
        ClearAdministratorAuthorization();
        _connectionCancellation?.Cancel();
        _existingNative = _existingDocker = _httpsDockerLocal = false;
        ResetInstallation();
        _httpsLocal = _httpsPublicReady = _httpsDedicated = _httpsDedicatedRunning = false;
        HttpsDomainBox.Text = ""; HttpsIpBox.Text = "";
        _inspectionReady = false;
        _installationUncertain = _installationFinished = _canPrepareUbuntu = false;
        _stageVerified = false;
        _stagedPath = null; _packagePath = null; _trustedFingerprint = null;
        if (PackageLabel is not null) { PackageLabel.Text = "No package selected"; TransferStatus.Text = ""; TransferProgress.Value = 0; }
        InvalidateOrganization();
        _connectionMonitor?.Stop();
        try { _ssh?.Dispose(); } catch { }
        _ssh = null; _key?.Dispose(); _key = null;
        PasswordInput.Password = ""; PassphraseBox.Password = "";
        HostStatus.Text = FooterStatus.Text = "Disconnected";
        HostDetail.Text = "No host connected";
        ConnectionNotice.Title = "Secure host connection";
        ConnectionNotice.Message = "Verify the host fingerprint using a trusted server console before connecting.";
    }
}
