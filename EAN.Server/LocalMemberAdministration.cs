using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

// SSH administrators reach this socket through the host, not through the public web server.
// The socket is in the installation's private data directory and only a root peer is accepted.
internal sealed class LocalMemberAdministration(ServerConfiguration configuration,
    LinkedCharacterStore linked, EveAuthentication auth, CharacterActivityStore characters,
    IHubContext<ActivityHub> hub, ILogger<LocalMemberAdministration> logger) : BackgroundService
{
    private const int SolSocket = 1, SoPeerCred = 17;
    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials { public int Pid; public uint Uid; public uint Gid; }
    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int fd, int level, int option, out PeerCredentials value, ref uint length);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Request(string Action, string NetworkType, long OrganizationId, long CharacterId = 0, string? Generation = null);
    private static bool IsRoot(Socket socket)
    {
        uint size = (uint)Marshal.SizeOf<PeerCredentials>();
        return getsockopt(socket.SafeHandle.DangerousGetHandle().ToInt32(), SolSocket, SoPeerCred,
            out var credential, ref size) == 0 && size == (uint)Marshal.SizeOf<PeerCredentials>() && credential.Uid == 0;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux()) return;
        string path = Path.Combine(Path.GetDirectoryName(configuration.DatabasePath)!, "member-admin.sock");
        var endpoint = new UnixDomainSocketEndPoint(path);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        bool bound = false;
        try
        {
            // Refuse to take over a live socket. A previous abrupt stop can leave a stale socket.
            // The private data directory is owned by the service; never follow a symlink here.
            var entry = new FileInfo(path);
            if (entry.LinkTarget is not null) throw new IOException("Unexpected administration socket link.");
            if (File.Exists(path))
            {
                using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try { await probe.ConnectAsync(endpoint, stoppingToken); throw new IOException("Administration socket already active."); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { File.Delete(path); }
            }
            listener.Bind(endpoint); bound = true;
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(8);
            while (!stoppingToken.IsCancellationRequested)
            {
                using var peer = await listener.AcceptAsync(stoppingToken);
                if (!IsRoot(peer)) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try { await HandleAsync(peer, timeout.Token); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning("Local member administration request failed ({Type}).", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError("Local member administration unavailable ({Type}).", ex.GetType().Name); }
        finally { if (bound) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }

    private async Task HandleAsync(Socket peer, CancellationToken ct)
    {
        using var stream = new NetworkStream(peer, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        object response;
        try
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null || line.Length > 4096) return;
            var request = JsonSerializer.Deserialize<Request>(line, Json);
            if (request is null || request.NetworkType != configuration.NetworkType || request.OrganizationId != configuration.OrganizationId)
                response = new { ok = false, error = "Network identity changed. Refresh the selected installation." };
            else if (request.Action == "list") response = Snapshot();
            else if (request.Action == "remove" && request.CharacterId > 0 && !string.IsNullOrEmpty(request.Generation))
            {
                bool removed;
                lock (LinkedCharacterStore.IdentityGate)
                {
                    removed = linked.RemoveRegisteredProfile(request.CharacterId, request.Generation);
                    if (removed) auth.RevokeMemberSessions(request.CharacterId);
                }
                if (!removed) response = new { ok = false, error = "Profile no longer matches the selected record. Refresh and try again." };
                else
                {
                    logger.LogInformation("Administrator removed a registered member profile.");
                    // Deletion is committed; a failed broadcast must not report deletion failure.
                    try
                    {
                        await ActivityHub.BroadcastMemberSnapshotAsync(hub.Clients, auth, characters, linked, ct);
                        await hub.Clients.Clients(ActivityHub.ValidConnectionIds(auth)).SendAsync("InvitationsChanged", cancellationToken: ct);
                    }
                    catch (Exception ex) { logger.LogWarning("Member removed; broadcast warning ({Type}).", ex.GetType().Name); }
                    response = new { ok = true, removed = true, message = "Profile removed and existing sessions revoked. Eligible clients may register again." };
                }
            }
            else response = new { ok = false, error = "Unsupported administration operation." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Member administration operation failed ({Type}).", ex.GetType().Name);
            response = new { ok = false, error = "Operation failed or was not confirmed. Refresh before retrying." };
        }
        await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json).AsMemory(), ct);
    }

    private object Snapshot()
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            var members = linked.ListRegisteredProfiles().Select(p => new
            {
                p.CharacterId, p.Name, p.Generation
            }).ToArray();
            return new { ok = true, members };
        }
    }
}
