using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using System.Text.Json;

public sealed record CreateInvitationRequest(string[] Activities, string Comms, int DurationHours, string? Message, int StartDelayMinutes = 0, string? PrimaryActivity = null);
public sealed record InvitationRecipient(long MemberId, string Name, string Response, long InvitedBy);
public sealed record NetworkInvitation(string Id, long AllianceId, long SenderId, string SenderName,
    string[] IntendedActivities, string[] InvitedInterests, string Comms, string Message,
    long CreatedUtc, long ExpiresUtc, InvitationRecipient[] Recipients, long StartsUtc = 0);
public sealed record InvitationView(string Id, long SenderId, string SenderName,
    string[] IntendedActivities, string[] InvitedInterests, string Comms, string Message,
    long CreatedUtc, long ExpiresUtc, InvitationRecipient[] Recipients, string? MyResponse, long StartsUtc = 0, int AcceptedCount = 0);
public sealed record InvitationSnapshot(InvitationView[] Feed, InvitationView[] Received,
    InvitationView[] Sent, int PendingCount, int FeedCount);

public sealed class InvitationStore
{
    private readonly string _connectionString;
    // One organization per bound database; legacy AllianceId storage columns carry the configured organization ID.
    private readonly long _networkId;
    private readonly object _gate = new();
    public InvitationStore(string path, long networkId)
    {
        _networkId = networkId;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS NetworkInvitations (
                Id TEXT PRIMARY KEY, AllianceId INTEGER NOT NULL,
                ExpiresUtc INTEGER NOT NULL, Payload TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS InvitationCreationLimits (
                AllianceId INTEGER NOT NULL, SenderId INTEGER NOT NULL, LastCreatedUtc INTEGER NOT NULL,
                PRIMARY KEY (AllianceId, SenderId)
            );
            CREATE INDEX IF NOT EXISTS IX_NetworkInvitations_AllianceExpiry
                ON NetworkInvitations(AllianceId, ExpiresUtc);
            """;
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(_connectionString); db.Open(); return db; }
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static HubException Error(string message) => new(message);
    private static string[] ValidateActivities(string[]? values)
    {
        if (values is null || values.Length > 3 || values.Any(v => v is not ("PvP" or "Mining" or "PvE")))
            throw Error("Invalid activity interests.");
        return values.Distinct().ToArray();
    }
    private static void Prune(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM NetworkInvitations WHERE ExpiresUtc <= $now; DELETE FROM InvitationCreationLimits WHERE LastCreatedUtc <= $now - 86400;";
        cmd.Parameters.AddWithValue("$now", Now); cmd.ExecuteNonQuery();
    }
    private static NetworkInvitation Read(SqliteConnection db, SqliteTransaction tx, long alliance, string id)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT Payload FROM NetworkInvitations WHERE Id=$id AND AllianceId=$a AND ExpiresUtc>$now";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$a", alliance); cmd.Parameters.AddWithValue("$now", Now);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<NetworkInvitation>(json)! : throw Error("Invitation is no longer open.");
    }
    private static void Write(SqliteConnection db, SqliteTransaction tx, NetworkInvitation row)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO NetworkInvitations(Id,AllianceId,ExpiresUtc,Payload) VALUES($id,$a,$expiry,$payload)
            ON CONFLICT(Id) DO UPDATE SET Payload=excluded.Payload
            """;
        cmd.Parameters.AddWithValue("$id", row.Id); cmd.Parameters.AddWithValue("$a", row.AllianceId);
        cmd.Parameters.AddWithValue("$expiry", row.ExpiresUtc); cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(row));
        cmd.ExecuteNonQuery();
    }
    // Recipient identities must be verified, visible, same-network main members by the hub.
    public string Create(EveMember sender, CreateInvitationRequest request, InvitationRecipient[] recipients)
    {
        var activities = ValidateActivities(request.Activities);
        if (activities.Length == 0) throw Error("Select at least one activity.");
        if (request.PrimaryActivity is not null && !activities.Contains(request.PrimaryActivity)) throw Error("Primary activity must be included in the audience.");
        string[] intended = request.PrimaryActivity is null ? activities : new[] { request.PrimaryActivity };
        if (request.Comms is not ("Discord" or "TeamSpeak")) throw Error("Select voice communications.");
        if (request.DurationHours is not (1 or 2 or 4 or 6 or 12)) throw Error("Invalid duration.");
        if (request.StartDelayMinutes is not (0 or 5 or 10 or 15 or 30 or 60) || request.StartDelayMinutes >= request.DurationHours * 60)
            throw Error("Invalid start time. The invitation must expire after its intended start.");
        var message = request.Message?.Trim() ?? "";
        if (message.Length > 500) throw Error("Message is limited to 500 characters.");
        var now = Now;
        var row = new NetworkInvitation(Guid.NewGuid().ToString("N"), _networkId, sender.CharacterId, sender.Name,
            intended, activities, request.Comms,
            message, now, now + request.DurationHours * 3600L, recipients, now + request.StartDelayMinutes * 60L);
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$a", _networkId);
            cmd.Parameters.AddWithValue("$sender", sender.CharacterId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.CommandText = "SELECT LastCreatedUtc FROM InvitationCreationLimits WHERE AllianceId=$a AND SenderId=$sender";
            if (cmd.ExecuteScalar() is long previous && now - previous < 30)
                throw Error("Please wait 30 seconds between creating invitations.");
            cmd.CommandText = "SELECT COUNT(*) FROM NetworkInvitations WHERE AllianceId=$a AND ExpiresUtc>$now AND json_extract(Payload,'$.SenderId')=$sender";
            if (Convert.ToInt64(cmd.ExecuteScalar()) >= 3)
                throw Error("You can have up to three open or active invitations. Close one first.");
            Write(db, tx, row);
            cmd.CommandText = """
                INSERT INTO InvitationCreationLimits (AllianceId, SenderId, LastCreatedUtc) VALUES ($a,$sender,$now)
                ON CONFLICT(AllianceId,SenderId) DO UPDATE SET LastCreatedUtc=excluded.LastCreatedUtc;
                """;
            cmd.ExecuteNonQuery(); tx.Commit();
        }
        return row.Id;
    }
    public void Respond(EveMember member, string id, string response, bool allowSpontaneousJoin)
    {
        if (response is not ("Accepted" or "Declined")) throw Error("Invalid response.");
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction(); var row = Read(db, tx, _networkId, id);
            if (row.SenderId == member.CharacterId) throw Error("You created this invitation.");
            var existing = row.Recipients.FirstOrDefault(r => r.MemberId == member.CharacterId);
            if (existing is null && (response != "Accepted" || !allowSpontaneousJoin)) throw Error("Enable participation to join a public invitation.");
            var updated = new InvitationRecipient(member.CharacterId, member.Name, response, existing?.InvitedBy ?? 0);
            Write(db, tx, row with { Recipients = row.Recipients.Where(r => r.MemberId != member.CharacterId).Append(updated).ToArray() }); tx.Commit();
        }
    }
    public void Close(EveMember member, string id)
    {
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction(); var row = Read(db, tx, _networkId, id);
            if (row.SenderId != member.CharacterId) throw Error("Only the original sender can close this invitation.");
            using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "DELETE FROM NetworkInvitations WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery(); tx.Commit();
        }
    }
    public long[] Expire()
    {
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT DISTINCT AllianceId FROM NetworkInvitations WHERE ExpiresUtc <= $now";
            cmd.Parameters.AddWithValue("$now", Now);
            var alliances = new List<long>();
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) alliances.Add(reader.GetInt64(0));
            Prune(db, tx); tx.Commit(); return alliances.ToArray();
        }
    }
    public InvitationSnapshot Snapshot(EveMember member, string[] currentInterests, HashSet<long> ownIds, string viewerStatus)
    {
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT Payload FROM NetworkInvitations WHERE AllianceId=$a AND ExpiresUtc>$now";
            cmd.Parameters.AddWithValue("$a", _networkId); cmd.Parameters.AddWithValue("$now", Now);
            var rows = new List<NetworkInvitation>(); using (var reader = cmd.ExecuteReader())
                while (reader.Read()) rows.Add(JsonSerializer.Deserialize<NetworkInvitation>(reader.GetString(0))!);
            // Enrol newly eligible members once, in the same transaction as the snapshot.
            // Never overwrite a recorded response or extend an invitation's lifetime.
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (row.ExpiresUtc <= Now || ownIds.Contains(row.SenderId) ||
                    !row.InvitedInterests.Intersect(currentInterests).Any() ||
                    row.Recipients.Any(r => r.MemberId == member.CharacterId)) continue;
                row = row with { Recipients = row.Recipients.Append(
                    new InvitationRecipient(member.CharacterId, member.Name, "Pending", row.SenderId)).ToArray() };
                Write(db, tx, row);
                rows[index] = row;
            }
            tx.Commit();
            var ordered = rows.Where(r => r.ExpiresUtc > Now).OrderByDescending(r => r.CreatedUtc).ToArray();
            InvitationView View(NetworkInvitation r)
            {
                bool own = r.SenderId == member.CharacterId;
                var response = r.Recipients.FirstOrDefault(x => x.MemberId == member.CharacterId);
                bool available = viewerStatus == "Available" && currentInterests.Length > 0;
                // Organiser knowingly publishes an invitation. Standby recipients may identify
                // their own invitation organiser; unrelated hidden viewers receive anonymous summaries.
                bool seeSender = own || available || (viewerStatus == "Standby" && response != null);
                return new(r.Id, seeSender ? r.SenderId : 0, seeSender ? r.SenderName : "Activity organiser",
                    r.IntendedActivities, r.InvitedInterests, r.Comms, seeSender ? r.Message : "", r.CreatedUtc, r.ExpiresUtc,
                    // Keep recipient identities server-side; MyResponse and AcceptedCount are sufficient.
                    Array.Empty<InvitationRecipient>(), response?.Response, r.StartsUtc,
                    r.Recipients.Where(x => x.Response == "Accepted" && x.MemberId != r.SenderId).Select(x => x.MemberId).Distinct().Count());
            }
            var feed = ordered.Select(r => View(r)).ToArray();
            var received = ordered.Where(r => r.Recipients.Any(x => x.MemberId == member.CharacterId && x.InvitedBy != 0)).Select(r => View(r)).ToArray();
            var sent = ordered.Where(r => r.SenderId == member.CharacterId || r.Recipients.Any(x => x.InvitedBy == member.CharacterId)).Select(r => View(r)).ToArray();
            return new(feed, received, sent, received.Count(r => r.MyResponse == "Pending"), feed.Length);
        }
    }
}

public sealed class InvitationExpiryService(InvitationStore store, IHubContext<ActivityHub> hub, EveAuthentication auth, ILogger<InvitationExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (store.Expire().Length > 0)
                    await hub.Clients.Clients(ActivityHub.ValidConnectionIds(auth)).SendAsync("InvitationsChanged", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Invitation expiry sweep failed."); }
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) return; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}

public partial class ActivityHub
{
    private readonly InvitationStore _invitations;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, EveMember> InvitationMembers = new();
    private InvitationRecipient[] ResolveActivityRecipients(EveMember sender, string[]? activities)
    {
        if (activities is null || activities.Length == 0 || activities.Length > 3 || activities.Any(a => !Activities.Contains(a)))
            throw new HubException("Select valid activities.");
        var ownIds = _linked.List(sender).Select(c => c.CharacterId).Append(sender.CharacterId).ToHashSet();
        var validIds = ValidConnectionIds(_auth).ToHashSet();
        var candidates = InvitationMembers.ToArray()
            .Where(x => validIds.Contains(x.Key) && !ownIds.Contains(x.Value.CharacterId))
            .Select(x => (Member: x.Value, Player: Players.TryGetValue(x.Key, out var p) ? p : null))
            .Where(x => x.Player is not null && x.Player.Status is ("Available" or "Standby"))
            .ToArray();
        // Use the same session-interest source as the Overview, not capabilities or focused groups.
        var matchingIds = _characters.GetInterestedPilots(candidates.Select(x => x.Player! with { Status = "Available" }))
            .Where(p => activities.Contains(p.Activity)).Select(p => p.MainCharacterId).ToHashSet();
        return candidates.Where(x => matchingIds.Contains(x.Member.CharacterId))
            .GroupBy(x => x.Member.CharacterId).Select(g => g.First().Member)
            .Select(m => new InvitationRecipient(m.CharacterId, m.Name, "Pending", sender.CharacterId)).ToArray();
    }
    private EveMember InvitationActor(bool allowStandby = false)
    {
        var member = AuthenticatedMain();
        if (!Players.TryGetValue(Context.ConnectionId,out var p) || (p.Status != "Available" && !(allowStandby && p.Status == "Standby"))) throw new HubException("Enable participation before sending or responding.");
        return member;
    }
    public bool SupportsPrimaryActivityInvitations() { _ = AuthenticatedMain(); return true; }
    public InvitationSnapshot GetInvitations()
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            var member = AuthenticatedMain();
            var interests = Players.TryGetValue(Context.ConnectionId, out var player) &&
                player.Status is ("Available" or "Standby")
                ? _characters.GetInterestedPilots(new[] { player with { Status = "Available" } }).Select(p => p.Activity).Distinct().ToArray()
                : Array.Empty<string>();
            var ownIds = _linked.List(member).Select(c => c.CharacterId).Append(member.CharacterId).ToHashSet();
            return _invitations.Snapshot(member, interests, ownIds, player?.Status ?? "Hidden");
        }
    }
    private Task InvitationsChanged(EveMember member) => Clients.Clients(ValidConnectionIds(_auth)).SendAsync("InvitationsChanged");
    public async Task<string> CreateInvitation(CreateInvitationRequest request)
    {
        EveMember sender;
        string id;
        lock (LinkedCharacterStore.IdentityGate)
        {
            sender = InvitationActor();
            id = _invitations.Create(sender, request, ResolveActivityRecipients(sender, request.Activities));
        }
        await InvitationsChanged(sender); return id;
    }
    public async Task RespondToInvitation(string id,string response)
    {
        EveMember member;
        lock (LinkedCharacterStore.IdentityGate)
        {
            member = InvitationActor(allowStandby: true);
            _invitations.Respond(member, id, response, Players.TryGetValue(Context.ConnectionId, out var player) && player.Status == "Available");
        }
        await InvitationsChanged(member);
    }
    public async Task CloseInvitation(string id)
    {
        EveMember member;
        lock (LinkedCharacterStore.IdentityGate)
        {
            member = AuthenticatedMain();
            _invitations.Close(member, id);
        }
        await InvitationsChanged(member);
    }
}
