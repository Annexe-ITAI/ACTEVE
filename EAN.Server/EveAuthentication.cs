using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Development authentication boundary: no client-supplied player names are trusted.
public sealed record EveMember(long CharacterId, string Name, long CorporationId, long AllianceId);
public sealed record EveSession(EveMember Member, DateTimeOffset ExpiresUtc, long AuthenticatedCharacterId, bool Bound = false)
{
    // Process-local reservation, accessed under IdentityGate. Not a presence history.
    public DateTimeOffset ReconnectUntilUtc { get; set; } = DateTimeOffset.UtcNow.AddSeconds(90);
}
public sealed class MemberAlreadyConnectedException : Exception { }
public sealed record EveSignInRequest(string AccessToken);
public sealed record EveSignInResponse(string SessionToken, string CharacterName, long CharacterId, DateTimeOffset ExpiresUtc,
    long CorporationId = 0, long AllianceId = 0, string? CorporationName = null, string? AllianceName = null, string? NetworkType = null, long NetworkId = 0, string? NetworkName = null);

public sealed class EveAuthentication
{
    private readonly HttpClient _http;
    private readonly IConfiguration _settings;
    private readonly ConcurrentDictionary<string, EveSession> _sessions = new(StringComparer.Ordinal);
    private const string Issuer = "https://login.eveonline.com";

    public EveAuthentication(HttpClient http, IConfiguration settings)
    {
        _http = http;
        _settings = settings;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ACTEVE/0.3 (eve-activity-network)");
    }

    public async Task<EveSignInResponse> SignInAsync(string eveToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(eveToken) || eveToken.Length > 16000)
            throw new UnauthorizedAccessException("Missing or invalid EVE access token.");
        string clientId = _settings["EveSso:ClientId"] ?? throw new InvalidOperationException("Server EveSso:ClientId is not configured.");
        long characterId = await VerifyCcpJwtAsync(eveToken, clientId, ct);
        var member = await VerifyMembershipAsync(characterId, ct);

        // No refresh token or CCP token is stored. ACTEVE sessions exist only in this server process.
        string sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expires = DateTimeOffset.UtcNow.AddMinutes(60);
        _sessions[sessionToken] = new EveSession(member, expires, characterId);
        foreach (var pair in _sessions)
            if (pair.Value.ExpiresUtc <= DateTimeOffset.UtcNow) _sessions.TryRemove(pair.Key, out _);
        return new EveSignInResponse(sessionToken, member.Name, characterId, expires);
    }

    // Public ESI identity fields. Only the IDs verified by CCP SSO and ESI are used.
    // Name lookups are best-effort: temporary ESI errors must not bypass membership
    // checks or prevent an otherwise valid login.
    public async Task<(string? CorporationName, string? AllianceName)> GetAffiliationNamesAsync(
        EveMember member, CancellationToken ct)
    {
        async Task<string?> NameAsync(string path)
        {
            try
            {
                using var response = await _http.GetAsync(path, ct);
                if (!response.IsSuccessStatusCode) return null;
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return json.RootElement.TryGetProperty("name", out var name) ? name.GetString() : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return null;
            }
        }

        var corporation = member.CorporationId > 0
            ? await NameAsync($"https://esi.evetech.net/latest/corporations/{member.CorporationId}/?datasource=tranquility")
            : null;
        var alliance = member.AllianceId > 0
            ? await NameAsync($"https://esi.evetech.net/latest/alliances/{member.AllianceId}/?datasource=tranquility")
            : null;
        return (corporation, alliance);
    }

    // Called only after the server resolves the authenticated character against
    // its own verified linking registry. Never take this identity from the client.
    public void BindSessionToMember(string token, EveMember member, string? previousToken = null)
    {
        lock (LinkedCharacterStore.IdentityGate)
        {
        if (!_sessions.TryGetValue(token, out var existing) ||
            existing.ExpiresUtc <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("ACTEVE session expired.");
        var now = DateTimeOffset.UtcNow;
        var others = _sessions.ToArray().Where(p => p.Value.Bound && p.Value.Member.CharacterId == member.CharacterId).ToArray();
        foreach (var pair in others)
        {
            var old = pair.Value;
            bool renewal = string.Equals(pair.Key, previousToken, StringComparison.Ordinal) &&
                old.AuthenticatedCharacterId == existing.AuthenticatedCharacterId;
            if (old.ExpiresUtc > now && (ActivityHub.HasLiveConnection(old) || old.ReconnectUntilUtc > now) && !renewal)
                throw new MemberAlreadyConnectedException();
        }
        if (!_sessions.TryUpdate(token, existing with { Member = member, Bound = true, ReconnectUntilUtc = now.AddSeconds(90) }, existing))
            throw new UnauthorizedAccessException("ACTEVE session revoked.");
        foreach (var pair in others) RevokeSession(pair.Key);
        }

    }

    // Reuse the same cryptographic and ESI membership checks for each additional
    // character. An additional character never creates its own main session.
    public async Task<EveMember> VerifyAdditionalAsync(string eveToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(eveToken) || eveToken.Length > 16000)
            throw new UnauthorizedAccessException("Missing EVE access token.");
        string clientId = _settings["EveSso:ClientId"]
            ?? throw new InvalidOperationException("EveSso:ClientId is not configured.");
        long characterId = await VerifyCcpJwtAsync(eveToken, clientId, ct);
        return await VerifyMembershipAsync(characterId, ct);
    }

    public async Task<EveMember> VerifyMembershipAsync(long characterId, CancellationToken ct)
    {
        var type = _settings["Network:Type"];
        if (type is not ("corporation" or "alliance") || !long.TryParse(_settings["Network:OrganizationId"], out long organizationId) || organizationId <= 0)
            throw new InvalidOperationException("Network identity is not configured.");
        using var response = await _http.GetAsync(
            $"https://esi.evetech.net/latest/characters/{characterId}/?datasource=tranquility", ct);
        if (!response.IsSuccessStatusCode)
            throw new UnauthorizedAccessException("Unable to verify character membership.");
        using var info = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var data = info.RootElement;
        long corpId = data.GetProperty("corporation_id").GetInt64();
        long actualAlliance = data.TryGetProperty("alliance_id", out var a) ? a.GetInt64() : 0;
        string name = data.GetProperty("name").GetString() ?? "";
        if ((type == "corporation" ? corpId : actualAlliance) != organizationId || string.IsNullOrWhiteSpace(name) || name.Length > 100)
            throw new UnauthorizedAccessException("Character must belong to the configured network organization.");
        return new EveMember(characterId, name, corpId, actualAlliance);
    }

    public void RevokeSession(string token)
    {
        if (_sessions.TryRemove(token, out var session)) ActivityHub.AbortSession(session);
    }

    public void RevokeMemberSessions(long memberId)
    {
        foreach (var pair in _sessions.ToArray())
            if (pair.Value.Member.CharacterId == memberId)
                RevokeSession(pair.Key);
    }

    public void RevokeCharacterSessions(long memberId, long characterId)
    {
        foreach (var pair in _sessions.ToArray())
            if (pair.Value.Member.CharacterId == memberId && pair.Value.AuthenticatedCharacterId == characterId)
                RevokeSession(pair.Key);
    }

    public bool IsSessionCurrent(EveSession session) =>
        session.Bound && session.ExpiresUtc > DateTimeOffset.UtcNow &&
        _sessions.Values.Any(value => ReferenceEquals(value, session));

    public EveSession? FindSession(string? bearer, bool requireBound = true)
    {
        if (string.IsNullOrWhiteSpace(bearer) || bearer.Length != 64) return null;
        if (!_sessions.TryGetValue(bearer, out var session)) return null;
        if (session.ExpiresUtc > DateTimeOffset.UtcNow) return !requireBound || session.Bound ? session : null;
        _sessions.TryRemove(bearer, out _);
        return null;
    }

    private async Task<long> VerifyCcpJwtAsync(string token, string clientId, CancellationToken ct)
    {
        string[] parts = token.Split('.');
        if (parts.Length != 3) throw new UnauthorizedAccessException("Invalid EVE token format.");
        using var header = JsonDocument.Parse(Decode(parts[0]));
        if (header.RootElement.GetProperty("alg").GetString() != "RS256")
            throw new UnauthorizedAccessException("Unsupported EVE token algorithm.");
        string kid = header.RootElement.GetProperty("kid").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(kid)) throw new UnauthorizedAccessException("Missing EVE signing key.");

        using var keysResponse = await _http.GetAsync("https://login.eveonline.com/oauth/jwks", ct);
        keysResponse.EnsureSuccessStatusCode();
        using var jwks = JsonDocument.Parse(await keysResponse.Content.ReadAsStringAsync(ct));
        bool signatureValid = false;
        foreach (var key in jwks.RootElement.GetProperty("keys").EnumerateArray())
        {
            if (key.GetProperty("kid").GetString() != kid) continue;
            if (key.TryGetProperty("kty", out var kind) && kind.GetString() != "RSA") continue;
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = Decode(key.GetProperty("n").GetString()!),
                Exponent = Decode(key.GetProperty("e").GetString()!)
            });
            signatureValid = rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            break;
        }
        if (!signatureValid) throw new UnauthorizedAccessException("EVE token signature validation failed.");

        using var jwt = JsonDocument.Parse(Decode(parts[1]));
        var payload = jwt.RootElement;
        string? issuer = payload.GetProperty("iss").GetString();
        if (issuer is not (Issuer or "login.eveonline.com"))
            throw new UnauthorizedAccessException("Invalid EVE issuer.");
        var aud = payload.GetProperty("aud");
        bool appAudience = aud.ValueKind == JsonValueKind.Array
            ? aud.EnumerateArray().Any(v => v.GetString() == clientId)
            : aud.GetString() == clientId;
        bool eveAudience = aud.ValueKind == JsonValueKind.Array
            ? aud.EnumerateArray().Any(v => v.GetString() == "EVE Online")
            : aud.GetString() == "EVE Online";
        if (!appAudience || !eveAudience)
            throw new UnauthorizedAccessException("Token audience does not match EVE and this application.");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (payload.GetProperty("exp").GetInt64() <= now ||
            (payload.TryGetProperty("nbf", out var nbf) && nbf.GetInt64() > now + 30))
            throw new UnauthorizedAccessException("EVE token expired or not yet valid.");
        string? sub = payload.GetProperty("sub").GetString();
        if (sub is null || !sub.StartsWith("CHARACTER:EVE:", StringComparison.Ordinal) ||
            !long.TryParse(sub["CHARACTER:EVE:".Length..], out long charId) || charId <= 0)
            throw new UnauthorizedAccessException("Invalid EVE character subject.");
        return charId;
    }

    private static byte[] Decode(string data)
    {
        string padded = data.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }
}
