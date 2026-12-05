using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using EAN.Client.Avalonia.Authentication;
using Microsoft.AspNetCore.SignalR.Client;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    // Like the WinUI client, one UI-thread timer owns recovery. No competing
    // SignalR automatic reconnect policy. Saved credentials are optional and platform protected.
    private string? _refreshToken;
    private DispatcherTimer? _sessionTimer;
    private CancellationTokenSource? _maintenanceCancellation;
    private Task _maintenanceTask = Task.CompletedTask;
    private DateTimeOffset _nextConnectionAttemptUtc;
    private bool _allowWindowClose;

    private sealed class NetworkUpdateRequiredException : Exception { }
    private sealed class MemberAlreadyConnectedException : Exception { }
    private sealed class InteractiveSignInRequiredException : Exception { }

    private async Task<Session> RequestSessionAsync(string accessToken, CancellationToken ct, string? previousToken = null)
    {
        using var http = NewHttp();
        http.DefaultRequestHeaders.Add("X-ACTEVE-Presence", "reciprocal-v2");
        if (!string.IsNullOrWhiteSpace(previousToken))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", previousToken);
        using var response = await http.PostAsJsonAsync(_serverAddress + "/auth/eve", new { AccessToken = accessToken }, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) throw new MemberAlreadyConnectedException();
        if ((int)response.StatusCode == 426) throw new NetworkUpdateRequiredException();
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("Character authentication or network membership was rejected.");
        response.EnsureSuccessStatusCode();
        var session = await response.Content.ReadFromJsonAsync<Session>(cancellationToken: CancellationToken.None)
            ?? throw new InvalidOperationException("No ACTEVE session returned.");
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(session.SessionToken) ||
            session.CharacterId <= 0 || session.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            await RevokeSessionAsync(session);
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Invalid ACTEVE session.");
        }
        return session;
    }

    private async Task OpenSessionHubAsync(CancellationToken ct)
    {
        var session = _session ?? throw new InvalidOperationException("No ACTEVE session.");
        await DisposeSessionHubAsync();
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var hub = new HubConnectionBuilder().WithUrl(_serverAddress + "/activity", options =>
        {
            options.AccessTokenProvider = () => Task.FromResult<string?>(session.SessionToken);
            options.Headers.Add("X-ACTEVE-Presence", "reciprocal-v2");
        }).Build();
        _hub = hub;
        PrepareInterests(session);
        SubscribeMemberSnapshots(hub);
        SubscribeInvitations(hub);
        hub.Closed += _ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_hub, hub) && !_closing && hub.State == HubConnectionState.Disconnected)
                { ResetMemberSnapshots(); ResetInvitations(); ShowSessionStatus("Disconnected", "Disconnected — automatic recovery pending"); }
            });
            return Task.CompletedTask;
        };
        try
        {
            await hub.StartAsync(deadline.Token);
            await hub.InvokeAsync("ChangeStatus", "Hidden", deadline.Token);
            var name = await hub.InvokeAsync<string>("GetNetworkName", deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (hub.State != HubConnectionState.Connected) throw new InvalidOperationException("Connection closed during setup.");
            SetText("PublicCharacterNameText", session.CharacterName);
            SetText("MainCharacterNameText", session.CharacterName);
            SetText("PublicCorporationNameText", session.CorporationName ?? "Corporation unavailable");
            SetText("AllianceNameText", name);
            RefreshIdentityImages(session);
            SetCharacterControlsEnabled(true);
            if (_interestKnown) { _interestDirty = true; await PublishLiveInterestsAsync(); }
            else
            {
                var saved = await hub.InvokeAsync<string[]>("GetMyInterests", deadline.Token);
                if (!_interestKnown && ReferenceEquals(hub, _hub))
                {
                    _interests.Clear(); _interests.UnionWith(saved.Where(Activities.Contains));
                    _interestKnown = true; PaintInterests();
                    SetText("InterestSyncMessage", "Current server interests loaded.");
                }
            }
            SetText("SettingsNetworkServerText", _serverAddress);
            SetText("NetworkAddressMaskedText", "••••••••••••••••••••");
            _ = RefreshInvitationsAsync();
            ShowSessionStatus("Connected", _storageWarning ? "Connected — secure storage unavailable; session-only sign-in" : "Connected — automatic recovery enabled");
        }
        catch
        {
            await DisposeSessionHubAsync();
            throw;
        }
    }

    private void ShowSessionStatus(string status, string detail)
    {
        SetText("ServerConnectionText", status);
        SetText("SettingsNetworkStatusText", detail);
        RenderParticipation(EvaluatePresence());
    }

    private void StartSessionMaintenance()
    {
        // A previous terminal recovery may have stopped its timer.
        if (_sessionTimer != null)
        {
            _sessionTimer.Stop();
            _sessionTimer.Tick -= SessionTimer_Tick;
        }
        _maintenanceCancellation?.Dispose();
        _maintenanceCancellation = new CancellationTokenSource();
        _nextConnectionAttemptUtc = DateTimeOffset.MinValue;
        _sessionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sessionTimer.Tick += SessionTimer_Tick;
        _sessionTimer.Start();
    }

    private void SessionTimer_Tick(object? sender, EventArgs e)
    {
        try { NotificationTick(); } catch { CloseNotice(); }
        var cancellation = _maintenanceCancellation;
        if (_busy || _closing || _characterEdit || !_maintenanceTask.IsCompleted || !_presenceTask.IsCompleted || _session == null ||
            cancellation == null || cancellation.IsCancellationRequested ||
            DateTimeOffset.UtcNow < _nextConnectionAttemptUtc) return;
        if (DateTimeOffset.UtcNow >= _nextInvitationRefresh) _ = RefreshInvitationsAsync();
        if (_interestDirty && _hub?.State == HubConnectionState.Connected) _ = PublishLiveInterestsAsync();
        if (_hub?.State == HubConnectionState.Connected &&
            _session.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(5)) return;
        _maintenanceTask = MaintainSessionAsync(cancellation.Token);
    }

    private async Task MaintainSessionAsync(CancellationToken ct)
    {
        try
        {
            var previous = _session ?? throw new InteractiveSignInRequiredException();
            if (!TryValidateServerAddress(_serverAddress, out var address) ||
                !_acknowledged.Contains(PrivacyVersion + ":" + address))
                throw new InteractiveSignInRequiredException();
            bool connected = _hub?.State == HubConnectionState.Connected;
            bool renewalDue = previous.ExpiresUtc <= DateTimeOffset.UtcNow.AddMinutes(5);
            if (!connected && !renewalDue)
            {
                ShowSessionStatus("Reconnecting", "Reconnecting to network…");
                try { await OpenSessionHubAsync(ct); return; }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A restarted server may have lost this in-memory ACTEVE session.
                    // Fall through to the existing EVE refresh flow.
                }
            }
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(_refreshToken))
            {
                if (previous.ExpiresUtc > DateTimeOffset.UtcNow && _hub?.State == HubConnectionState.Connected)
                {
                    ShowSessionStatus("Connected", "Session expires soon — EVE sign-in required afterwards");
                    return;
                }
                throw new InteractiveSignInRequiredException();
            }
            ShowSessionStatus(connected ? "Connected" : "Reconnecting", "Renewing ACTEVE session…");
            var tokens = await EveSsoDesktop.RefreshAsync(EveSsoClientId, _refreshToken, ct);
            if (!string.IsNullOrWhiteSpace(tokens.RefreshToken))
            {
                _refreshToken = tokens.RefreshToken;
                await PersistRefreshAsync();
            }
            var renewed = await RequestSessionAsync(tokens.AccessToken, ct, previous.SessionToken);
            if (renewed.CharacterId != previous.CharacterId || renewed.NetworkId != previous.NetworkId ||
                !string.Equals(renewed.NetworkType, previous.NetworkType, StringComparison.OrdinalIgnoreCase))
            {
                await RevokeSessionAsync(renewed);
                throw new InteractiveSignInRequiredException();
            }
            // Own the new token before any further awaits so logout can always revoke it.
            _session = renewed;
            await DisposeSessionHubAsync();
            await RevokeSessionAsync(previous);
            ct.ThrowIfCancellationRequested();
            await OpenSessionHubAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is EveSsoDesktop.RefreshRejectedException or InteractiveSignInRequiredException or NetworkUpdateRequiredException)
        {
            if (ct.IsCancellationRequested) return;
            // Stop this timer without awaiting our own maintenance task.
            _sessionTimer?.Stop();
            bool forgotten = true;
            if (ex is EveSsoDesktop.RefreshRejectedException or InteractiveSignInRequiredException)
                forgotten = await ForgetSavedSignInAsync(_serverAddress);
            await ClearSessionAsync();
            if (ct.IsCancellationRequested || _closing) return;
            ResetSessionPresentation();
            ShowConnectScreen();
            SetText("ConnectionMessage", ex is NetworkUpdateRequiredException
                ? "This network requires an updated ACTEVE Client."
                : forgotten ? "Your session requires a new EVE sign-in. Please sign in again."
                : "New EVE sign-in required. Saved credential removal or settings update failed; check your system credential store.");
        }
        catch (MemberAlreadyConnectedException)
        {
            if (ct.IsCancellationRequested) return;
            ShowSessionStatus("Disconnected", "Character already connected — waiting to reconnect");
        }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) return;
            // Preserve refresh credentials on transient network or EVE service failures.
            bool connected = _hub?.State == HubConnectionState.Connected;
            ShowSessionStatus(connected ? "Connected" : "Disconnected", connected
                ? "Session renewal failed — retrying automatically"
                : "Network unavailable — retrying automatically");
        }
        finally { _nextConnectionAttemptUtc = DateTimeOffset.UtcNow.AddSeconds(30); }
    }

    private async Task StopSessionMaintenanceAsync()
    {
        if (_sessionTimer != null)
        {
            _sessionTimer.Stop();
            _sessionTimer.Tick -= SessionTimer_Tick;
            _sessionTimer = null;
        }
        var cancellation = _maintenanceCancellation;
        _maintenanceCancellation = null;
        cancellation?.Cancel();
        try { await _maintenanceTask; }
        finally { cancellation?.Dispose(); }
    }

    private async Task DisposeSessionHubAsync()
    {
        var hub = _hub;
        _hub = null;
        ResetMemberSnapshots();
        ResetInvitations();
        if (hub != null) { try { await hub.DisposeAsync(); } catch { } }
    }

    private async Task RevokeSessionAsync(Session session)
    {
        if (string.IsNullOrWhiteSpace(session.SessionToken)) return;
        try
        {
            using var http = NewHttp();
            http.Timeout = TimeSpan.FromSeconds(5);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.SessionToken);
            using var result = await http.PostAsync(_serverAddress + "/auth/logout", null);
        }
        catch { } // Best effort; server expires sessions even if it is unreachable.
    }

    private async Task ClearSessionAsync()
    {
        CloseNotice();
        await StopParticipationAsync();
        var session = _session;
        ClearIdentityImages();
        _session = null;
        _interestOwner = null; _interestKnown = false; _interestDirty = false; _interests.Clear(); PaintInterests(); SetFocus(null);
        _refreshToken = null;
        await DisposeSessionHubAsync();
        if (session != null) await RevokeSessionAsync(session);
    }

    private async void SessionWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowWindowClose) return;
        if (TryCloseToTray(e)) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _signInCancellation?.Cancel();
        _maintenanceCancellation?.Cancel();
        await Task.Yield(); // Finish the original Closing event before calling Close again.
        try
        {
            // Let an in-flight sign-in or logout finish before disposing its resources.
            while (_busy || _characterEdit) await Task.Delay(50);
            await DisconnectAsync();
        }
        finally { _allowWindowClose = true; Close(); }
    }
}
