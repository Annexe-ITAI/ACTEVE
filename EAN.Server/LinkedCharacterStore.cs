using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;

// All owner data uses the verified main character ID; names are display metadata.
public sealed record LinkedCharacterInfo(long CharacterId, string Name, bool IsMain,
    bool PvP, bool Mining, bool PvE, bool IsVisible);

public sealed class LinkedCharacterStore
{
    private readonly string _database;
    private readonly object _sync = new();
    public LinkedCharacterStore(string databasePath)
    {
        _database = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS VerifiedEveCharacters (
                CharacterId INTEGER PRIMARY KEY,
                MainCharacterId INTEGER NOT NULL,
                MainName TEXT NOT NULL COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                IsMain INTEGER NOT NULL CHECK(IsMain IN (0,1)),
                LinkedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_VerifiedEveCharacters_Main
                ON VerifiedEveCharacters(MainCharacterId);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_database);
        connection.Open();
        return connection;
    }

    // A character already linked as an alt signs into the same member profile.
    // A previously unseen alliance character may create its own main profile.
    public EveMember ResolveSignInMember(EveMember verifiedCharacter)
    {
        lock (_sync)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT MainCharacterId, MainName FROM VerifiedEveCharacters
                WHERE CharacterId=$characterId;
                """;
            cmd.Parameters.AddWithValue("$characterId", verifiedCharacter.CharacterId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return verifiedCharacter;
            long ownerId = reader.GetInt64(0);
            string ownerName = reader.GetString(1);
            // The EVE character used for sign-in was verified as a member of the configured alliance.
            // Identity is keyed to the existing main-character record.
            return new EveMember(ownerId, ownerName,
                verifiedCharacter.CorporationId, verifiedCharacter.AllianceId);
        }
    }

    public void EnsureMain(EveMember member)
    {
        lock (_sync)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO VerifiedEveCharacters
                    (CharacterId,MainCharacterId,MainName,DisplayName,IsMain,LinkedUtc)
                VALUES ($id,$id,$name,$name,1,$date);
                """;
            cmd.Parameters.AddWithValue("$id", member.CharacterId);
            cmd.Parameters.AddWithValue("$name", member.Name);
            cmd.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT COUNT(*) FROM VerifiedEveCharacters WHERE CharacterId=$id AND MainCharacterId=$id AND IsMain=1";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
                throw new UnauthorizedAccessException("This character is linked under another main character.");
            cmd.CommandText = "UPDATE VerifiedEveCharacters SET MainName=$name, DisplayName=CASE WHEN IsMain=1 THEN $name ELSE DisplayName END WHERE MainCharacterId=$id";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "UPDATE CharacterCapabilities SET DisplayName=$name WHERE MainCharacterId=$id AND CharacterKey='development-primary'";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public void Add(EveMember owner, EveMember additional)
    {
        if (additional.CharacterId == owner.CharacterId)
            throw new InvalidOperationException("The main character is already linked.");
        lock (_sync)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO VerifiedEveCharacters
                    (CharacterId,MainCharacterId,MainName,DisplayName,IsMain,LinkedUtc)
                VALUES ($id,$main,$owner,$name,0,$date);
                """;
            cmd.Parameters.AddWithValue("$id", additional.CharacterId);
            cmd.Parameters.AddWithValue("$main", owner.CharacterId);
            cmd.Parameters.AddWithValue("$owner", owner.Name);
            cmd.Parameters.AddWithValue("$name", additional.Name);
            cmd.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("O"));
            // UNIQUE CharacterId prevents a character being linked by two different members.
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO CharacterCapabilities
                    (MainCharacterId,CharacterKey,DisplayName,MainCapability,IsVisible)
                VALUES ($main,$key,$name,'PvP',0);
                """;
            cmd.Parameters.AddWithValue("$key", "eve:" + additional.CharacterId);
            cmd.ExecuteNonQuery();
            // Prevent the old capability migration from automatically assigning PvP.
            cmd.CommandText = """
                INSERT OR IGNORE INTO CharacterCapabilityMigration
                    (MainCharacterId,CharacterKey) VALUES ($main,$key);
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public LinkedCharacterInfo[] List(EveMember owner)
    {
        lock (_sync)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT v.CharacterId,v.DisplayName,v.IsMain,
                       COALESCE(c.IsVisible,1), t.Capability
                FROM VerifiedEveCharacters v
                LEFT JOIN CharacterCapabilities c ON
                   c.MainCharacterId=v.MainCharacterId AND
                   c.CharacterKey=CASE WHEN v.IsMain=1 THEN 'development-primary'
                                       ELSE 'eve:' || v.CharacterId END
                LEFT JOIN CharacterCapabilityTags t ON
                   t.MainCharacterId=c.MainCharacterId AND t.CharacterKey=c.CharacterKey
                WHERE v.MainCharacterId=$id
                ORDER BY v.IsMain DESC,v.DisplayName;
                """;
            cmd.Parameters.AddWithValue("$id", owner.CharacterId);
            var rows = new Dictionary<long, (string Name, bool Main, bool Enabled, bool PvP, bool Mining, bool PvE)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                rows.TryGetValue(id, out var r);
                r.Name = reader.GetString(1);
                r.Main = reader.GetInt64(2) == 1;
                r.Enabled = reader.GetInt64(3) != 0;
                if (!reader.IsDBNull(4))
                {
                    switch (reader.GetString(4))
                    {
                        case "PvP": r.PvP = true; break;
                        case "Mining": r.Mining = true; break;
                        case "PvE": r.PvE = true; break;
                    }
                }
                rows[id] = r;
            }
            var result = new List<LinkedCharacterInfo>();
            foreach (var (id,r) in rows)
                result.Add(new LinkedCharacterInfo(id,r.Name,r.Main,r.PvP,r.Mining,r.PvE,r.Enabled));
            return result.ToArray();
        }
    }

    // Called for the public Interested Members display only. The caller supplies
    // character IDs which the capability store has already established are
    // enabled and eligible for this activity. Resolve their verified numeric IDs.
    public (long MainId, EligibleCharacterPortrait[] Eligible) ResolvePublicPortraits(
        long mainId, IEnumerable<long> eligibleIds)
    {
        var permitted = new HashSet<long>(eligibleIds);
        lock (_sync)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT CharacterId, DisplayName, IsMain
                FROM VerifiedEveCharacters WHERE MainCharacterId=$owner;
                """;
            cmd.Parameters.AddWithValue("$owner", mainId);
            long verifiedMainId = 0;
            var eligible = new List<EligibleCharacterPortrait>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long id = reader.GetInt64(0);
                string name = reader.GetString(1);
                bool isMain = reader.GetInt64(2) == 1;
                if (isMain) verifiedMainId = id;
                if (permitted.Contains(id))
                    eligible.Add(new EligibleCharacterPortrait(id, name, isMain));
            }
            return (verifiedMainId, eligible.ToArray());
        }
    }

    public void Update(EveMember owner, long characterId, bool pvp, bool mining, bool pve, bool enabled)
    {
        lock (_sync)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT COUNT(*) FROM VerifiedEveCharacters WHERE
                   CharacterId=$id AND MainCharacterId=$ownerId AND IsMain=0;
                """;
            cmd.Parameters.AddWithValue("$id", characterId);
            cmd.Parameters.AddWithValue("$ownerId", owner.CharacterId);
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
                throw new UnauthorizedAccessException("Character is not linked to this member.");
            cmd.Parameters.AddWithValue("$name", owner.CharacterId);
            cmd.Parameters.AddWithValue("$key", "eve:" + characterId);
            cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            cmd.CommandText = """
                UPDATE CharacterCapabilities SET IsVisible=$enabled
                WHERE MainCharacterId=$name AND CharacterKey=$key;
                """;
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Character capability record is missing.");
            cmd.CommandText = """
                DELETE FROM CharacterCapabilityTags WHERE MainCharacterId=$name AND CharacterKey=$key;
                """;
            cmd.ExecuteNonQuery();
            cmd.Parameters.Add("$tag", SqliteType.Text);
            cmd.CommandText = """
                INSERT INTO CharacterCapabilityTags (MainCharacterId,CharacterKey,Capability)
                VALUES ($name,$key,$tag);
                """;
            foreach (var tag in new[] { pvp ? "PvP" : null, mining ? "Mining" : null, pve ? "PvE" : null })
            {
                if (tag is null) continue;
                cmd.Parameters["$tag"].Value = tag;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // Serialize identity registration, linking, connection admission and removal.
    public static readonly object IdentityGate = new();

    // Administrative snapshot: only verified main profiles and a stale-selection guard.
    internal RegisteredProfile[] ListRegisteredProfiles()
    {
        lock (_sync)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT m.CharacterId, m.DisplayName, m.LinkedUtc
                FROM VerifiedEveCharacters m
                WHERE m.IsMain=1 AND m.CharacterId=m.MainCharacterId
                ORDER BY m.DisplayName COLLATE NOCASE,m.CharacterId;
                """;
            using var reader = cmd.ExecuteReader();
            var result = new List<RegisteredProfile>();
            while (reader.Read())
                result.Add(new RegisteredProfile(reader.GetInt64(0), reader.GetString(1),
                    ProfileGeneration(reader.GetInt64(0), reader.GetString(2))));
            return result.ToArray();
        }
    }

    internal sealed record RegisteredProfile(long CharacterId, string Name, string Generation);

    private static string ProfileGeneration(long id, string stamp) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{id}:{stamp}")));

    // IdentityGate is held by the administrator while comparing the profile generation
    // and performing the existing transactional removal.
    internal bool RemoveRegisteredProfile(long id, string generation)
    {
        lock (_sync)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT DisplayName, LinkedUtc FROM VerifiedEveCharacters WHERE CharacterId=$id AND MainCharacterId=$id AND IsMain=1";
            cmd.Parameters.AddWithValue("$id", id);
            string name;
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read() || ProfileGeneration(id, reader.GetString(1)) != generation) return false;
                name = reader.GetString(0);
            }
            RemoveProfile(new EveMember(id, name, 0, 0));
            return true;
        }
    }

    public void RemoveProfile(EveMember owner)
    {
        lock (_sync)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", owner.CharacterId);
            cmd.Parameters.AddWithValue("$name", owner.CharacterId);
            cmd.CommandText = "SELECT COUNT(*) FROM VerifiedEveCharacters WHERE CharacterId=$id AND MainCharacterId=$id AND IsMain=1";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
                throw new UnauthorizedAccessException("Main character registration not found.");

            // Invitation payloads are JSON; close owned invitations and remove this
            // member's responses from other invitations in the same transaction.
            cmd.CommandText = "SELECT Payload FROM NetworkInvitations";
            var invitations = new List<NetworkInvitation>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) invitations.Add(System.Text.Json.JsonSerializer.Deserialize<NetworkInvitation>(reader.GetString(0))
                    ?? throw new InvalidOperationException("Invalid invitation record."));
            cmd.Parameters.AddWithValue("$invitation", "");
            cmd.Parameters.AddWithValue("$payload", "");
            foreach (var row in invitations)
            {
                cmd.Parameters["$invitation"].Value = row.Id;
                if (row.SenderId == owner.CharacterId)
                    cmd.CommandText = "DELETE FROM NetworkInvitations WHERE Id=$invitation";
                else
                {
                    if (!row.Recipients.Any(r => r.MemberId == owner.CharacterId || r.InvitedBy == owner.CharacterId)) continue;
                    var recipients = row.Recipients.Where(r => r.MemberId != owner.CharacterId)
                        .Select(r => r.InvitedBy == owner.CharacterId ? r with { InvitedBy = 0 } : r).ToArray();
                    cmd.Parameters["$payload"].Value = System.Text.Json.JsonSerializer.Serialize(row with { Recipients = recipients });
                    cmd.CommandText = "UPDATE NetworkInvitations SET Payload=$payload WHERE Id=$invitation";
                }
                cmd.ExecuteNonQuery();
            }
            foreach (var table in new[] { "CharacterCapabilityTags", "CharacterCapabilityMigration", "CharacterCapabilities" })
            {
                cmd.CommandText = $"DELETE FROM {table} WHERE MainCharacterId=$name";
                cmd.ExecuteNonQuery();
            }
            foreach (var table in new[] { "MemberInterests", "PilotPreferences" })
            {
                cmd.CommandText = $"DELETE FROM {table} WHERE MainCharacterId=$name";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "DELETE FROM VerifiedEveCharacters WHERE MainCharacterId=$id";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public void Unlink(EveMember owner, long characterId)
    {
        lock (_sync)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", characterId);
            cmd.Parameters.AddWithValue("$ownerId", owner.CharacterId);
            cmd.Parameters.AddWithValue("$key", "eve:" + characterId);
            cmd.CommandText = """
                DELETE FROM VerifiedEveCharacters WHERE CharacterId=$id
                AND MainCharacterId=$ownerId AND IsMain=0;
                """;
            if (cmd.ExecuteNonQuery() != 1) throw new UnauthorizedAccessException("Character is not an additional character of this member.");
            foreach (var table in new[] { "CharacterCapabilityTags", "CharacterCapabilityMigration", "CharacterCapabilities" })
            {
                cmd.CommandText = $"DELETE FROM {table} WHERE MainCharacterId=$ownerId AND CharacterKey=$key;";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
