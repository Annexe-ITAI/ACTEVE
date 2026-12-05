using Microsoft.Data.Sqlite;
using System;

// Stores member-level activity interests on this alliance's own EAN server.
// Keyed by the verified main character ID.
public sealed class InterestStore
{
    private readonly string _connectionString;
    private readonly object _sync = new();

    public InterestStore(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, ForeignKeys = true
        }.ToString();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS MemberInterests (
                MainCharacterId INTEGER PRIMARY KEY CHECK(MainCharacterId > 0),
                PvP INTEGER NOT NULL CHECK(PvP IN (0,1)),
                Mining INTEGER NOT NULL CHECK(Mining IN (0,1)),
                PvE INTEGER NOT NULL CHECK(PvE IN (0,1)),
                FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
            );
            """;
        command.ExecuteNonQuery();
    }

    public string[] Get(long memberId)
    {
        lock (_sync)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT PvP, Mining, PvE FROM MemberInterests WHERE MainCharacterId=$id";
            command.Parameters.AddWithValue("$id", memberId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return []; // No implicit declaration of personal interests.
            return new[] { "PvP", "Mining", "PvE" }.Where((_, i) => reader.GetInt64(i) != 0).ToArray();
        }
    }

    public void Save(long memberId, bool pvp, bool mining, bool pve)
    {
        lock (_sync)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO MemberInterests (MainCharacterId, PvP, Mining, PvE)
                VALUES ($name, $pvp, $mining, $pve)
                ON CONFLICT(MainCharacterId) DO UPDATE SET
                    PvP = excluded.PvP,
                    Mining = excluded.Mining,
                    PvE = excluded.PvE;
                """;
            command.Parameters.AddWithValue("$name", memberId);
            command.Parameters.AddWithValue("$pvp", pvp ? 1 : 0);
            command.Parameters.AddWithValue("$mining", mining ? 1 : 0);
            command.Parameters.AddWithValue("$pve", pve ? 1 : 0);
            command.ExecuteNonQuery();
        }
    }
}
