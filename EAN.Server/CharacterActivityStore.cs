using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;

// Owner IDs are verified immutable EVE main character IDs.
public sealed record ActivityCount(
    string Activity,
    int OnlineMembers,
    int OnlineCharacters,
    int AvailableMembers,
    int AvailableCharacters);

public sealed record MainCharacterSettings(bool PvP, bool Mining, bool PvE, bool IsVisible);

// A member appears once per selected activity interest (even with zero characters).
// CharacterCount lists only enabled, capable characters (registered main and linked characters).
public sealed record InterestedPilot(string Name, string Activity, string Status, int CharacterCount, string[] CharacterNames, long MainCharacterId, long[] CharacterIds, Dictionary<long, string[]> CapabilitiesByCharacter);

public sealed class CharacterActivityStore
{
    private static readonly string[] Activities = { "PvP", "Mining", "PvE" };
    private readonly string _connectionString;
    private readonly object _sync = new();

    public CharacterActivityStore(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, ForeignKeys = true
        }.ToString();

        lock (_sync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS CharacterCapabilities (
                    MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
                    CharacterKey TEXT NOT NULL,
                    DisplayName TEXT NOT NULL,
                    MainCapability TEXT NOT NULL CHECK (MainCapability IN ('PvP','Mining','PvE')),
                    IsVisible INTEGER NOT NULL DEFAULT 1 CHECK(IsVisible IN (0,1)),
                    PRIMARY KEY (MainCharacterId, CharacterKey),
                    FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
                );
                """;
            command.ExecuteNonQuery();

            // Extensible many-to-many capabilities. Existing MainCapability values
            // are migrated only when a character has no capability rows yet.
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS CharacterCapabilityTags (
                    MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
                    CharacterKey TEXT NOT NULL,
                    Capability TEXT NOT NULL CHECK(Capability IN ('PvP','Mining','PvE')),
                    PRIMARY KEY (MainCharacterId, CharacterKey, Capability),
                    FOREIGN KEY (MainCharacterId, CharacterKey) REFERENCES CharacterCapabilities(MainCharacterId, CharacterKey) ON DELETE CASCADE
                );
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS CharacterCapabilityMigration (
                    MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
                    CharacterKey TEXT NOT NULL,
                    PRIMARY KEY (MainCharacterId, CharacterKey),
                    FOREIGN KEY (MainCharacterId, CharacterKey) REFERENCES CharacterCapabilities(MainCharacterId, CharacterKey) ON DELETE CASCADE
                );
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                INSERT OR IGNORE INTO CharacterCapabilityTags (MainCharacterId, CharacterKey, Capability)
                SELECT c.MainCharacterId, c.CharacterKey, c.MainCapability
                FROM CharacterCapabilities c
                WHERE NOT EXISTS (
                    SELECT 1 FROM CharacterCapabilityMigration m
                    WHERE m.MainCharacterId=c.MainCharacterId AND m.CharacterKey=c.CharacterKey
                );
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                INSERT OR IGNORE INTO CharacterCapabilityMigration (MainCharacterId, CharacterKey)
                SELECT MainCharacterId, CharacterKey FROM CharacterCapabilities;
                """;
            command.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // The main-character slot stays stable within its numeric owner ID.
    public void EnsureMainCharacter(long ownerId, string displayName)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO CharacterCapabilities
                    (MainCharacterId, CharacterKey, DisplayName, MainCapability, IsVisible)
                VALUES ($owner, 'development-primary', $display, 'PvP', 1)
                ON CONFLICT(MainCharacterId, CharacterKey) DO UPDATE SET DisplayName=excluded.DisplayName;
                """;
            command.Parameters.AddWithValue("$owner", ownerId);
            command.Parameters.AddWithValue("$display", displayName);
            command.ExecuteNonQuery();
            // The main character defaults to PvP on first creation.
            // A migration marker also allows intentionally selecting no capabilities.
            command.CommandText = """
                INSERT OR IGNORE INTO CharacterCapabilityTags
                  (MainCharacterId, CharacterKey, Capability)
                SELECT $owner, 'development-primary', 'PvP'
                WHERE NOT EXISTS (
                    SELECT 1 FROM CharacterCapabilityMigration
                    WHERE MainCharacterId=$owner AND CharacterKey='development-primary'
                );
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                INSERT OR IGNORE INTO CharacterCapabilityMigration
                  (MainCharacterId, CharacterKey)
                VALUES ($owner, 'development-primary');
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    // Called only after authenticated main profile validation in the hub.
    public MainCharacterSettings GetMainCharacterSettings(long ownerId)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.IsVisible, t.Capability
                FROM CharacterCapabilities c
                LEFT JOIN CharacterCapabilityTags t
                    ON t.MainCharacterId=c.MainCharacterId AND t.CharacterKey=c.CharacterKey
                WHERE c.MainCharacterId=$owner AND c.CharacterKey='development-primary';
                """;
            command.Parameters.AddWithValue("$owner", ownerId);
            using var reader = command.ExecuteReader();
            bool found = false, visible = false, pvp = false, mining = false, pve = false;
            while (reader.Read())
            {
                found = true;
                visible = reader.GetInt64(0) != 0;
                if (reader.IsDBNull(1)) continue;
                switch (reader.GetString(1))
                {
                    case "PvP": pvp = true; break;
                    case "Mining": mining = true; break;
                    case "PvE": pve = true; break;
                }
            }
            if (!found)
                throw new InvalidOperationException("Main character capability record is missing.");
            return new MainCharacterSettings(pvp, mining, pve, visible);
        }
    }

    public void UpdateMainCharacterSettings(
        long ownerId, bool pvp, bool mining, bool pve, bool isVisible)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE CharacterCapabilities SET IsVisible=$visible
                WHERE MainCharacterId=$owner AND CharacterKey='development-primary';
                """;
            command.Parameters.AddWithValue("$owner", ownerId);
            command.Parameters.AddWithValue("$visible", isVisible ? 1 : 0);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Main character capability record is missing.");

            command.CommandText = """
                DELETE FROM CharacterCapabilityTags
                WHERE MainCharacterId=$owner AND CharacterKey='development-primary'
                  AND Capability IN ('PvP','Mining','PvE');
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                INSERT INTO CharacterCapabilityTags (MainCharacterId, CharacterKey, Capability)
                VALUES ($owner, 'development-primary', $capability);
                """;
            var tag = command.Parameters.Add("$capability", SqliteType.Text);
            foreach (var capability in new[] { pvp ? "PvP" : null, mining ? "Mining" : null, pve ? "PvE" : null })
            {
                if (capability == null) continue;
                tag.Value = capability;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    // Member inclusion is based on interest and participation; character
    // eligibility only determines the character count and names. Only aggregate
    // is shared; never expose an owner's hidden character records.
    public InterestedPilot[] GetInterestedPilots(IEnumerable<Player> connectedPlayers)
    {
        var visibleMembers = connectedPlayers
            .Where(p => p.Status == "Available")
            .GroupBy(p => p.MainCharacterId)
            .Select(group => new
            {
                MainCharacterId = group.Key,
                Name = group.First().Name,
                Status = "Available"
            })
            .ToArray();

        var result = new List<InterestedPilot>();
        lock (_sync)
        {
            using var connection = Open();
            // Interests determine which activity lists a member belongs to,
            // even when they have no enabled character with that capability.
            using var interestsCommand = connection.CreateCommand();
            interestsCommand.CommandText =
                "SELECT PvP, Mining, PvE FROM MemberInterests WHERE MainCharacterId=$name;";
            var interestName = interestsCommand.Parameters.Add("$name", SqliteType.Integer);

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT t.Capability, c.CharacterKey, c.DisplayName
                FROM CharacterCapabilities c
                JOIN CharacterCapabilityTags t
                  ON t.MainCharacterId=c.MainCharacterId AND t.CharacterKey=c.CharacterKey
                WHERE c.MainCharacterId = $name AND c.IsVisible = 1
                ORDER BY t.Capability, c.DisplayName;
                """;
            var nameParameter = command.Parameters.Add("$name", SqliteType.Integer);

            foreach (var member in visibleMembers)
            {
                interestName.Value = member.MainCharacterId;
                // No interests are assumed before a member declares them.
                bool pvp = false, mining = false, pve = false;
                using (var reader = interestsCommand.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        pvp = reader.GetInt64(0) != 0;
                        mining = reader.GetInt64(1) != 0;
                        pve = reader.GetInt64(2) != 0;
                    }
                }
                var memberInterests = new[]
                {
                    (Activity: "PvP", Selected: pvp),
                    (Activity: "Mining", Selected: mining),
                    (Activity: "PvE", Selected: pve)
                };
                nameParameter.Value = member.MainCharacterId;
                // Distinct keys avoid counting the same linked character twice.
                var byActivity = new Dictionary<string, Dictionary<string, string>>(
                    StringComparer.OrdinalIgnoreCase);
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var activity = reader.GetString(0);
                        if (!byActivity.TryGetValue(activity, out var characters))
                            byActivity[activity] = characters = new Dictionary<string, string>(
                                StringComparer.OrdinalIgnoreCase);
                        characters[reader.GetString(1)] = reader.GetString(2);
                    }
                }
                // Full capabilities of enabled characters, independent of interests.
                // Only verified main and eligible linked IDs are exposed by the hub.
                var capabilities = byActivity.SelectMany(activity => activity.Value.Keys.Select(key => new
                    {
                        Id = key == "development-primary" ? member.MainCharacterId :
                            key.StartsWith("eve:", StringComparison.Ordinal) && long.TryParse(key.AsSpan(4), out long id) ? id : 0,
                        Activity = activity.Key
                    }))
                    .Where(entry => entry.Id > 0)
                    .GroupBy(entry => entry.Id)
                    .ToDictionary(group => group.Key, group => group.Select(entry => entry.Activity).Distinct().ToArray());
                foreach (var interest in memberInterests)
                {
                    if (!interest.Selected) continue;
                    var characterNames = byActivity.TryGetValue(interest.Activity, out var eligible)
                        ? eligible.Values.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray()
                        : Array.Empty<string>();
                    var characterIds = eligible?.Keys.Select(key => key == "development-primary" ? member.MainCharacterId :
                        key.StartsWith("eve:", StringComparison.Ordinal) && long.TryParse(key.AsSpan(4), out long id) ? id : 0)
                        .Where(id => id > 0).ToArray() ?? Array.Empty<long>();
                    result.Add(new InterestedPilot(member.Name, interest.Activity, member.Status,
                        characterNames.Length, characterNames, member.MainCharacterId, characterIds, capabilities));
                }
            }
        }

        return result.OrderBy(p => p.Activity, StringComparer.Ordinal)
                     .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                     .ToArray();
    }

    // Return server-calculated counts. Each member is counted only once
    // per activity and status; each enabled registered character counts once.
    // For now character status mirrors its member's reported status.
    public ActivityCount[] CalculateCounts(IEnumerable<Player> connectedPlayers)
    {
        var visibleMembers = connectedPlayers
            .Where(p => p.Status == "Available")
            .GroupBy(p => p.MainCharacterId)
            .Select(group => new
            {
                MainCharacterId = group.Key,
                Name = group.First().Name,
                Status = "Available"
            })
            .ToArray();

        var counts = Activities.ToDictionary(
            activity => activity,
            activity => new MutableCount(),
            StringComparer.Ordinal);

        lock (_sync)
        {
            using var connection = Open();
            using var interestsCommand = connection.CreateCommand();
            interestsCommand.CommandText =
                "SELECT PvP, Mining, PvE FROM MemberInterests WHERE MainCharacterId=$name;";
            var interestName = interestsCommand.Parameters.Add("$name", SqliteType.Integer);

            using var charactersCommand = connection.CreateCommand();
            charactersCommand.CommandText = """
                SELECT t.Capability FROM CharacterCapabilities c
                JOIN CharacterCapabilityTags t
                  ON t.MainCharacterId=c.MainCharacterId AND t.CharacterKey=c.CharacterKey
                WHERE c.MainCharacterId=$name AND c.IsVisible=1
                  AND t.Capability IN ('PvP','Mining','PvE');
                """;
            var characterName = charactersCommand.Parameters.Add("$name", SqliteType.Integer);

            foreach (var member in visibleMembers)
            {
                // The current client's default interest is PvP.
                // A member can select zero, one, or several interests.
                interestName.Value = member.MainCharacterId;
                bool pvp = false, mining = false, pve = false;
                using (var reader = interestsCommand.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        pvp = reader.GetInt64(0) != 0;
                        mining = reader.GetInt64(1) != 0;
                        pve = reader.GetInt64(2) != 0;
                    }
                }

                var permitted = new HashSet<string>(StringComparer.Ordinal);
                if (pvp) permitted.Add("PvP");
                if (mining) permitted.Add("Mining");
                if (pve) permitted.Add("PvE");

                characterName.Value = member.MainCharacterId;
                using (var reader = charactersCommand.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var capability = reader.GetString(0);
                        if (!permitted.Contains(capability)) continue;

                        counts[capability].AvailableCharacters++;
                    }
                }

                // A member counts once for every selected interest, irrespective
                // of whether any matching capable character was found above.
                foreach (var activity in permitted)
                {
                    counts[activity].AvailableMembers++;
                }
            }
        }

        return Activities.Select(activity =>
        {
            var count = counts[activity];
            return new ActivityCount(
                activity,
                0, // Reserved legacy wire field.
                0, // Reserved legacy wire field.
                count.AvailableMembers,
                count.AvailableCharacters);
        }).ToArray();
    }

    private sealed class MutableCount
    {
        public int AvailableMembers;
        public int AvailableCharacters;
    }
}
