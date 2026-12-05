

using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Data.Sqlite;


var builder = WebApplication.CreateBuilder(args);
var serverConfiguration = await ServerConfiguration.LoadAsync(builder, args);
var maintenance = MaintenanceSettings.Load(builder.Configuration, serverConfiguration.DatabasePath);
// Production must not persist arbitrary framework/request/exception messages.
if (!builder.Environment.IsDevelopment()) builder.Logging.ClearProviders();
builder.Services.AddSingleton(maintenance);
builder.Services.AddSingleton<ILoggerProvider>(new PrivateFileLoggerProvider(maintenance, !builder.Environment.IsDevelopment()));

builder.Services.AddSingleton<MemberInvocationLimiter>();
builder.Services.AddSingleton<SecurityHubFilter>();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = false;
    options.AddFilter<SecurityHubFilter>();
});
// Trust forwarded protocol/IP only from explicitly configured immediate proxies.
var trustedProxies = builder.Configuration.GetSection("Security:TrustedProxies").Get<string[]>() ?? [];
if (trustedProxies.Length > 0)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var proxy in trustedProxies) options.KnownProxies.Add(IPAddress.Parse(proxy));
    });
}
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        bool auth = context.Request.Path.StartsWithSegments("/auth");
        bool activity = context.Request.Path.StartsWithSegments("/activity");
        if (!auth && !activity) return RateLimitPartition.GetNoLimiter("other");
        var address = context.Connection.RemoteIpAddress;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        return RateLimitPartition.GetFixedWindowLimiter((auth ? "auth:" : "activity:") + (address?.ToString() ?? "unknown"), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = auth ? 30 : 120,
            Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        });
    });
});
// One authentication service owns the in-memory ACTEVE session store.
// AddHttpClient<EveAuthentication>() would create separate transient stores
// for the SSO sign-in endpoint and the SignalR authentication middleware.
builder.Services.AddHttpClient();
builder.Services.AddSingleton<EveAuthentication>(services =>
    new EveAuthentication(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("EveAuthentication"),
        services.GetRequiredService<IConfiguration>()));
// In-memory one-hour sessions; restart requires reauthentication.

var databasePath = serverConfiguration.DatabasePath;

DatabaseIdentityMigration.Apply(databasePath);

// Register the verified identity registry before dependent stores.
builder.Services.AddSingleton(new LinkedCharacterStore(databasePath));
builder.Services.AddSingleton(
    new PreferenceStore(databasePath));

builder.Services.AddSingleton(
    new InterestStore(databasePath));

builder.Services.AddSingleton(
    new CharacterActivityStore(databasePath));

builder.Services.AddSingleton(new InvitationStore(databasePath, serverConfiguration.OrganizationId));
builder.Services.AddHostedService<InvitationExpiryService>();
builder.Services.AddHostedService<ServerMaintenanceService>();
// Local Linux administration only; never expose a public HTTP administration route.
builder.Services.AddSingleton(serverConfiguration);
builder.Services.AddHostedService<LocalMemberAdministration>();

var app = builder.Build();
app.Logger.LogInformation("ACTEVE {NetworkType} network: {NetworkName} ({NetworkId}); database: {DatabasePath}",
    serverConfiguration.NetworkType, serverConfiguration.NetworkName, serverConfiguration.OrganizationId, databasePath);
if (trustedProxies.Length > 0) app.UseForwardedHeaders();
// Fail closed: do not redirect requests carrying credentials over plaintext.
app.Use(async (context, next) =>
{
    var ip = context.Connection.RemoteIpAddress;
    if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
    bool localDevelopment = app.Environment.IsDevelopment() && ip != null && IPAddress.IsLoopback(ip)
        && trustedProxies.Length == 0;
    if (!context.Request.IsHttps && !localDevelopment)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.UseExceptionHandler(error => error.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new { error = "Server request failed." });
}));
app.UseRateLimiter();

app.MapPost("/auth/eve", async Task<IResult> (EveSignInRequest request, EveAuthentication auth,
    HttpContext context) =>
{
    if (context.Request.Headers["X-ACTEVE-Presence"].ToString() != "reciprocal-v2")
        return Results.Json(new { error = "Update ACTEVE Client to the reciprocal-visibility release." }, statusCode: 426);
    string? provisionalToken = null;
    try
    {
        var result = await auth.SignInAsync(request.AccessToken, context.RequestAborted);
        // Always identify the character by CCP SSO first. A linked alt authenticates
        // into its existing member profile; an unlinked eligible character creates a new one.
        provisionalToken = result.SessionToken;
        var verifiedCharacter = auth.FindSession(result.SessionToken, requireBound: false)!.Member;
        var linked = context.RequestServices.GetRequiredService<LinkedCharacterStore>();
        EveMember resolved;
        lock (LinkedCharacterStore.IdentityGate)
            resolved = linked.ResolveSignInMember(verifiedCharacter);
        var member = resolved.CharacterId == verifiedCharacter.CharacterId ? verifiedCharacter :
            await auth.VerifyMembershipAsync(resolved.CharacterId, context.RequestAborted);
        var (corporationName, allianceName) =
            await auth.GetAffiliationNamesAsync(member, context.RequestAborted);
        var authorization = context.Request.Headers.Authorization.ToString();
        var previousToken = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization[7..].Trim() : null;
        context.RequestAborted.ThrowIfCancellationRequested();
        lock (LinkedCharacterStore.IdentityGate)
        {
            if (linked.ResolveSignInMember(verifiedCharacter).CharacterId != member.CharacterId)
                throw new UnauthorizedAccessException("Character linking changed during sign-in. Try again.");
            linked.EnsureMain(member);
            auth.BindSessionToMember(result.SessionToken, member, previousToken);
        }
        provisionalToken = null;
        return Results.Ok(result with
        {
            CharacterName = member.Name,
            CharacterId = member.CharacterId,
            CorporationId = member.CorporationId,
            AllianceId = member.AllianceId,
            CorporationName = corporationName,
            AllianceName = allianceName,
            NetworkType = serverConfiguration.NetworkType,
            NetworkId = serverConfiguration.OrganizationId,
            NetworkName = serverConfiguration.NetworkName
        });
    }
    catch (MemberAlreadyConnectedException) { return Results.Conflict(new { error = "Character already connected." }); }
    catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
    catch (System.Text.Json.JsonException) { return Results.Unauthorized(); }
    catch (System.Security.Cryptography.CryptographicException) { return Results.Unauthorized(); }
    catch (FormatException) { return Results.Unauthorized(); }
    catch (KeyNotFoundException) { return Results.Unauthorized(); }
    catch (HttpRequestException) { return Results.Problem("Unable to contact EVE services.", statusCode: 503); }
    finally { if (provisionalToken != null) auth.RevokeSession(provisionalToken); }
});

// Link additional characters only from an authenticated ACTEVE main-character session.
app.MapPost("/auth/link", async Task<IResult> (EveSignInRequest request,
    EveAuthentication auth, LinkedCharacterStore linked, HttpContext context) =>
{
    var header = context.Request.Headers.Authorization.ToString();
    var session = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? auth.FindSession(header[7..].Trim()) : null;
    if (session is null) return Results.Unauthorized();
    try
    {
        var additional = await auth.VerifyAdditionalAsync(request.AccessToken, context.RequestAborted);
        lock (LinkedCharacterStore.IdentityGate)
        {
            if (!auth.IsSessionCurrent(session)) return Results.Unauthorized();
            linked.Add(session.Member, additional);
        }
        return Results.Ok(new { additional.CharacterId, additional.Name });
    }
    catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
    catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
    { return Results.Conflict(new { error = "This character is already linked to a member." }); }
    catch (InvalidOperationException) { return Results.Conflict(new { error = "Unable to link this character." }); }
    catch (System.Text.Json.JsonException) { return Results.Unauthorized(); }
    catch (System.Security.Cryptography.CryptographicException) { return Results.Unauthorized(); }
    catch (HttpRequestException) { return Results.Problem("EVE services unavailable.", statusCode: 503); }
});

// Revoke only the bearer session supplied by this client.
app.MapPost("/auth/logout", IResult (EveAuthentication auth, HttpContext context) =>
{
    var header = context.Request.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.Unauthorized();
    var token = header[7..].Trim();
    if (token.Length != 64) return Results.Unauthorized();
    lock (LinkedCharacterStore.IdentityGate)
        auth.RevokeSession(token);
    return Results.NoContent();
});

// Protect negotiate and websocket requests with ACTEVE's own opaque session token.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/activity"))
    {
        string? bearer = context.Request.Headers.Authorization.ToString();
        if (bearer == null || !bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        { context.Response.StatusCode = 401; return; }
        var auth = context.RequestServices.GetRequiredService<EveAuthentication>();
        var session = auth.FindSession(bearer[7..].Trim());
        if (session == null) { context.Response.StatusCode = 401; return; }
        if (context.Request.Headers["X-ACTEVE-Presence"].ToString() != "reciprocal-v2")
        { context.Response.StatusCode = 426; return; }
        context.Items["ActeveSession"] = session;
    }
    await next();
});

// The old development web UI is not exposed by the network server.

app.MapHub<ActivityHub>("/activity");

app.Run();

// Player information sent to connected clients.
public record Player(
    string Name,
    string Status,
    string Primary,
    string? Secondary,
    string? Third,
    long MainCharacterId
);

// Preferences stored in the database.
public record SavedPreferences(
    string Primary,
    string? Secondary,
    string? Third
);

// SQLite database management.
public class PreferenceStore
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();

    public PreferenceStore(string databasePath)
    {
        var connectionBuilder =
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, ForeignKeys = true
            };

        _connectionString = connectionBuilder.ToString();

        // Create the database table if it doesn't exist.
        using var connection =
            new SqliteConnection(_connectionString);

        connection.Open();

        using var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS PilotPreferences
            (
                MainCharacterId INTEGER PRIMARY KEY CHECK(MainCharacterId > 0),
                PrimaryActivity TEXT NOT NULL,
                SecondaryActivity TEXT,
                ThirdActivity TEXT,
                FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
            );
            """;

        command.ExecuteNonQuery();

        Console.WriteLine("EAN database ready.");
    }

    // Load a player's previously saved preferences.
    public SavedPreferences Get(long memberId)
    {
        lock (_dbLock)
        {
            using var connection =
                new SqliteConnection(_connectionString);

            connection.Open();

            using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT PrimaryActivity,
                       SecondaryActivity,
                       ThirdActivity
                FROM PilotPreferences
                WHERE MainCharacterId = $name;
                """;

            command.Parameters.AddWithValue("$name", memberId);

            using var reader = command.ExecuteReader();

            if (reader.Read())
            {
                return new SavedPreferences(
                    reader.GetString(0),
                    reader.IsDBNull(1)
                        ? null : reader.GetString(1),
                    reader.IsDBNull(2)
                        ? null : reader.GetString(2)
                );
            }

            // Defaults for players without saved settings.
            return new SavedPreferences("PvP", null, null);
        }
    }

    // Save a player's preferences.
    public void Save(
        long memberId,
        string primary,
        string? secondary,
        string? third)
    {
        lock (_dbLock)
        {
            using var connection =
                new SqliteConnection(_connectionString);

            connection.Open();

            using var command = connection.CreateCommand();

            command.CommandText = """
                INSERT INTO PilotPreferences
                    (MainCharacterId, PrimaryActivity,
                     SecondaryActivity, ThirdActivity)
                VALUES
                    ($name, $primary, $secondary, $third)
                ON CONFLICT(MainCharacterId) DO UPDATE SET
                    PrimaryActivity =
                        excluded.PrimaryActivity,
                    SecondaryActivity =
                        excluded.SecondaryActivity,
                    ThirdActivity =
                        excluded.ThirdActivity;
                """;

            command.Parameters.AddWithValue(
                "$name", memberId);

            command.Parameters.AddWithValue(
                "$primary", primary);

            command.Parameters.AddWithValue(
                "$secondary",
                (object?)secondary ?? DBNull.Value);

            command.Parameters.AddWithValue(
                "$third",
                (object?)third ?? DBNull.Value);

            command.ExecuteNonQuery();
        }
    }
}

// Real-time player connections.
public partial class ActivityHub : Hub
{
    private static readonly ConcurrentDictionary<string, Player>
        Players = new();

    private static readonly ConcurrentDictionary<string, (EveSession Session, HubCallerContext Context)> Connections = new();

    internal static bool HasLiveConnection(EveSession session) =>
        Connections.Values.Any(p => ReferenceEquals(p.Session, session) && !p.Context.ConnectionAborted.IsCancellationRequested);

    internal static void AbortSession(EveSession session)
    {
        foreach (var pair in Connections.ToArray())
            if (ReferenceEquals(pair.Value.Session, session))
            {
                Players.TryRemove(pair.Key, out _);
                MemberAudiences.TryRemove(pair.Key, out _);
                InvitationMembers.TryRemove(pair.Key, out _);
                pair.Value.Context.Abort();
            }
    }

    internal static string[] ValidConnectionIds(EveAuthentication auth) =>
        Connections.Where(p => auth.IsSessionCurrent(p.Value.Session))
            .Select(p => p.Key).ToArray();

    private static readonly ConcurrentDictionary<string, string[]> MemberAudiences = new();

    private static readonly string[] Activities =
        ["PvP", "Mining", "PvE"];




    private readonly PreferenceStore _preferences;
    private readonly InterestStore _interests;
    private readonly CharacterActivityStore _characters;
    private readonly IConfiguration _configuration;
    private readonly LinkedCharacterStore _linked;
    private readonly EveAuthentication _auth;

    public ActivityHub(
        PreferenceStore store,
        InterestStore interests,
        CharacterActivityStore characters,
        LinkedCharacterStore linked,
        IConfiguration configuration, InvitationStore invitations, EveAuthentication auth)
    {
        _invitations = invitations;
        _auth = auth;
        _preferences = store;
        _interests = interests;
        _characters = characters;
        _linked = linked;
        _configuration = configuration;
    }




    public string GetNetworkName()
    {
        AuthenticatedMain();
        return _configuration["Network:Name"]
            ?? "Unnamed network";
    }

    public override async Task OnConnectedAsync()
    {
        // Name comes from the verified server session, never a query argument.
        var session = Context.GetHttpContext()?.Items["ActeveSession"] as EveSession;
        if (session == null || session.ExpiresUtc <= DateTimeOffset.UtcNow)
            throw new HubException("Sign in with EVE Online first.");
        string name = session.Member.Name;
        // Expired sessions must not remain connected to the private network broadcast.
        var hubContext = Context;
        _ = Task.Run(async () =>
        {
            try
            {
                var remaining = session.ExpiresUtc - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, hubContext.ConnectionAborted);
                if (!hubContext.ConnectionAborted.IsCancellationRequested)
                {
                    hubContext.Abort();
                }
            }
            catch (OperationCanceledException) { }
        });

        lock (LinkedCharacterStore.IdentityGate)
        {
            if (!_auth.IsSessionCurrent(session)) throw new HubException("Sign in again.");
            if (HasLiveConnection(session)) throw new HubException("Character already connected.");
            // Restore saved preferences from SQLite.
            var saved = _preferences.Get(session.Member.CharacterId);


            // Initialise capabilities for the authenticated main profile.
            _characters.EnsureMainCharacter(session.Member.CharacterId, name);


            Players[Context.ConnectionId] = new Player(
                name,
                "Hidden",
                saved.Primary,
                saved.Secondary,
                saved.Third,
                session.Member.CharacterId
            );


            InvitationMembers[Context.ConnectionId] = session.Member;
            Connections[Context.ConnectionId] = (session, Context);
        }
        if (!_auth.IsSessionCurrent(session)) { Context.Abort(); return; }
        await UpdateEveryone();
        await base.OnConnectedAsync();
    }


    private EveMember AuthenticatedMain()
    {
        var session = Context.GetHttpContext()?.Items["ActeveSession"] as EveSession;
        if (session is null || !_auth.IsSessionCurrent(session) ||
            !Players.ContainsKey(Context.ConnectionId))
            throw new HubException("Not authenticated.");
        return session.Member;
    }

    public LinkedCharacterInfo[] GetLinkedCharacters() => _linked.List(AuthenticatedMain());

    public async Task UpdateLinkedCharacter(long characterId, bool pvp, bool mining,
        bool pve, bool enabled)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            var owner = AuthenticatedMain();
            try { _linked.Update(owner, characterId, pvp, mining, pve, enabled); }
            catch (UnauthorizedAccessException) { throw new HubException("Character is not linked to you."); }
        }
        await UpdateEveryone();
    }

    public async Task UnlinkCharacter(long characterId)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            var owner = AuthenticatedMain();
            // Do not unlink the credential that is currently authenticating this client.
            var session = Context.GetHttpContext()?.Items["ActeveSession"] as EveSession;
            if (session?.AuthenticatedCharacterId == characterId)
                throw new HubException("Sign in with the main character before unlinking this character.");
            try { _linked.Unlink(owner, characterId); }
            catch (UnauthorizedAccessException) { throw new HubException("Cannot unlink this character."); }
            _auth.RevokeCharacterSessions(owner.CharacterId, characterId);
        }
        await UpdateEveryone();
    }

    public async Task RemoveMainCharacter()
    {
        EveMember owner;
        lock (LinkedCharacterStore.IdentityGate)
        {
            owner = AuthenticatedMain();
            // Avoid mutating a profile while another client is using it.
            if (InvitationMembers.Any(pair => pair.Key != Context.ConnectionId &&
                pair.Value.CharacterId == owner.CharacterId))
                throw new HubException("Close all other ACTEVE clients signed into this profile first.");
            _linked.RemoveProfile(owner);
            Connections.TryRemove(Context.ConnectionId, out _);
            _auth.RevokeMemberSessions(owner.CharacterId);
            Players.TryRemove(Context.ConnectionId, out _);
            MemberAudiences.TryRemove(Context.ConnectionId, out _);
            InvitationMembers.TryRemove(Context.ConnectionId, out _);
        }
        // The transaction has committed. Broadcast failure must not report removal failure.
        try
        {
            await UpdateEveryone();
            await InvitationsChanged(owner);
        }
        catch (Exception ex) { Console.WriteLine("Profile removed; broadcast warning: " + ex.GetType().Name); }
    }

    public Task RefreshLinkedCounts()
    {
        AuthenticatedMain();
        return UpdateEveryone();
    }

    public MainCharacterSettings GetMainCharacterSettings()
    {
        AuthenticatedMain();
        if (!Players.TryGetValue(
            Context.ConnectionId, out var player))
        {
            throw new HubException("Character is not connected.");
        }

        return _characters.GetMainCharacterSettings(AuthenticatedMain().CharacterId);
    }

    public async Task ChangeMainCharacterSettings(
        bool pvp, bool mining, bool pve, bool visible)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            AuthenticatedMain();
            if (!Players.TryGetValue(Context.ConnectionId, out var player))
                throw new HubException("Character is not connected.");

            _characters.UpdateMainCharacterSettings(AuthenticatedMain().CharacterId, pvp, mining, pve, visible);
        }
        await UpdateEveryone();
    }

    public async Task ChangeInterests(
        bool pvp,
        bool mining,
        bool pve)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            AuthenticatedMain();
            if (Players.TryGetValue(
                Context.ConnectionId, out var player))
            {
                _interests.Save(
                    player.MainCharacterId,
                    pvp,
                    mining,
                    pve);

                if (!pvp && !mining && !pve) MemberAudiences.TryRemove(Context.ConnectionId, out _);
                // Update counts after an interest change.

            }
        }
        await UpdateEveryone();
    }

    public ActivityCount[] GetMyActivityCounts()
    {
        AuthenticatedMain();
        // Use the character attached to this connection.
        if (!Players.TryGetValue(
            Context.ConnectionId, out var player))
        {
            return Array.Empty<ActivityCount>();
        }

        // Exclude Hidden characters.
        var mine = Players.Values
            .Where(p =>
                p.Status == "Available" &&
                p.MainCharacterId == player.MainCharacterId)
            .ToArray();

        return _characters.CalculateCounts(mine);
    }

    public string[] GetMyInterests() => _interests.Get(AuthenticatedMain().CharacterId);

    // Legacy status calls cannot grant identity access.
    public Task ChangeStatus(string status) => ChangeVisibility(status, []);

    public async Task ChangeVisibility(string status, string[]? audience)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            var member = AuthenticatedMain();
            if (status is not ("Available" or "Hidden" or "Standby")) status = "Hidden";
            if (audience is null || audience.Length > Activities.Length || audience.Any(a => !Activities.Contains(a)))
                audience = [];
            if (status != "Available" || _interests.Get(member.CharacterId).Length == 0) audience = [];
            if (Players.TryGetValue(Context.ConnectionId, out var player))
            {
                Players[Context.ConnectionId] = player with { Status = status };
                MemberAudiences[Context.ConnectionId] = audience.Distinct().OrderBy(a => a, StringComparer.Ordinal).ToArray();
            }
        }
        await UpdateEveryone();
    }

    public async Task ChangePreferences(
        string primary,
        string? secondary,
        string? third)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            AuthenticatedMain();
            if (!Activities.Contains(primary))
                return;

            secondary = string.IsNullOrWhiteSpace(secondary)
                ? null : secondary;

            third = string.IsNullOrWhiteSpace(third)
                ? null : third;

            if (secondary != null &&
                !Activities.Contains(secondary))
                return;

            if (third != null &&
                !Activities.Contains(third))
                return;

            // Require Secondary before Third.
            if (secondary == null && third != null)
                return;

            var selected = new[] { primary, secondary, third }
                .Where(x => x != null)
                .ToArray();

            if (selected.Distinct().Count() != selected.Length)
                return;

            if (Players.TryGetValue(
                Context.ConnectionId, out var player))
            {
                // Save to the database first.
                _preferences.Save(
                    player.MainCharacterId,
                    primary,
                    secondary,
                    third);

                // Update the connected player.
                Players[Context.ConnectionId] =
                    player with
                    {
                        Primary = primary,
                        Secondary = secondary,
                        Third = third
                    };


            }
        }
        await UpdateEveryone();
    }

    public override async Task OnDisconnectedAsync(
        Exception? exception)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
            if (Connections.TryRemove(Context.ConnectionId, out var removed) &&
                _auth.IsSessionCurrent(removed.Session) && !HasLiveConnection(removed.Session))
                removed.Session.ReconnectUntilUtc = DateTimeOffset.UtcNow.AddSeconds(90);
            Players.TryRemove(Context.ConnectionId, out _);
            MemberAudiences.TryRemove(Context.ConnectionId, out _);
            InvitationMembers.TryRemove(Context.ConnectionId, out _);
        }
        await UpdateEveryone();
        await base.OnDisconnectedAsync(exception);
    }


    private Task UpdateEveryone() => BroadcastMemberSnapshotAsync(Clients, _auth, _characters, _linked);

    private static readonly SemaphoreSlim SnapshotBroadcastGate = new(1, 1);

    internal static async Task BroadcastMemberSnapshotAsync(IHubClients<IClientProxy> clients, EveAuthentication auth,
        CharacterActivityStore characters, LinkedCharacterStore linked, CancellationToken cancellationToken = default)
    {
        await SnapshotBroadcastGate.WaitAsync(cancellationToken);
        try
        {
            // Build and enqueue under the same identity lock as presence/interest changes.
            // Never await network IO while holding the lock.
            Task[] deliveries;
            lock (LinkedCharacterStore.IdentityGate)
            {
                var validIds = ValidConnectionIds(auth).ToHashSet();
                var visible = Players.Where(p => validIds.Contains(p.Key) && p.Value.Status == "Available")
                    .Select(p => p.Value).GroupBy(p => p.MainCharacterId).Select(g => g.First()).ToArray();
                var interested = characters.GetInterestedPilots(visible);
                var masks = interested.GroupBy(p => p.MainCharacterId).ToDictionary(g => g.Key,
                    g => g.Select(p => p.Activity).Distinct().Aggregate(0, (mask, a) => mask | (1 << Array.IndexOf(Activities, a))));
                var counts = new int[8];
                foreach (var mask in masks.Values) if (mask > 0 && mask < counts.Length) counts[mask]++;
                var pending = new List<Task>();
                foreach (var id in validIds)
                {
                    if (!Players.TryGetValue(id, out var viewer) || !Connections.TryGetValue(id, out var connection) ||
                        !auth.IsSessionCurrent(connection.Session) || connection.Context.ConnectionAborted.IsCancellationRequested) continue;
                    var mine = masks.GetValueOrDefault(viewer.MainCharacterId);
                    string[] audience = MemberAudiences.TryGetValue(id, out var selected) ? selected : [];
                    bool allowed = viewer.Status == "Available" && mine != 0 && audience.Length > 0;
                    HashSet<long> matching = allowed ? interested.Where(p => audience.Contains(p.Activity)).Select(p => p.MainCharacterId).ToHashSet() : [];
                    var members = interested.Where(p => matching.Contains(p.MainCharacterId))
                        .Select(p => new { p.Name, p.Activity, p.Status, p.MainCharacterId }).ToArray();
                    pending.Add(clients.Client(id).SendAsync("NetworkCountsUpdated", new { Available = visible.Length, Masks = counts, OwnMask = mine }, cancellationToken));
                    pending.Add(clients.Client(id).SendAsync("MemberVisibilityUpdated", new { Audience = audience, Members = members }, cancellationToken));
                }
                deliveries = pending.ToArray();
            }
            await Task.WhenAll(deliveries);
        }
        finally { SnapshotBroadcastGate.Release(); }
    }

}

// Public, verified portrait identifiers for character rows already eligible in the
// selected activity. The registry lookup does not disclose disabled/unlinked alts.
public sealed record EligibleCharacterPortrait(long CharacterId, string Name, bool IsMain,
    string[]? Capabilities = null);
public sealed record InterestedMemberWithPortraits(string Name, string Activity, string Status,
    int CharacterCount, string[] CharacterNames, long MainCharacterId,
    EligibleCharacterPortrait[] EligibleCharacters, Dictionary<long, string[]>? CapabilitiesByCharacter = null,
    string[]? MainCapabilities = null);
