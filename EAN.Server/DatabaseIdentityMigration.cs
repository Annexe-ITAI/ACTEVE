using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

// Executed before any stores are constructed and before the server listens.
internal static class DatabaseIdentityMigration
{
    private static readonly (string Table, string OldKey, string Sql)[] Steps =
    {
        ("PilotPreferences", "Name", """
            ALTER TABLE PilotPreferences RENAME TO PilotPreferences_S3Legacy;
            CREATE TABLE PilotPreferences
            (
            MainCharacterId INTEGER PRIMARY KEY CHECK(MainCharacterId > 0),
            PrimaryActivity TEXT NOT NULL,
            SecondaryActivity TEXT,
            ThirdActivity TEXT,
            FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
            );
            INSERT INTO PilotPreferences (MainCharacterId, PrimaryActivity, SecondaryActivity, ThirdActivity)
            SELECT v.CharacterId, old.PrimaryActivity, old.SecondaryActivity, old.ThirdActivity FROM PilotPreferences_S3Legacy old
            JOIN VerifiedEveCharacters v ON v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.Name COLLATE NOCASE;
            DROP TABLE PilotPreferences_S3Legacy;
            """),
        ("MemberInterests", "Name", """
            ALTER TABLE MemberInterests RENAME TO MemberInterests_S3Legacy;
            CREATE TABLE MemberInterests (
            MainCharacterId INTEGER PRIMARY KEY CHECK(MainCharacterId > 0),
            PvP INTEGER NOT NULL CHECK(PvP IN (0,1)),
            Mining INTEGER NOT NULL CHECK(Mining IN (0,1)),
            PvE INTEGER NOT NULL CHECK(PvE IN (0,1)),
            FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
            );
            INSERT INTO MemberInterests (MainCharacterId, PvP, Mining, PvE)
            SELECT v.CharacterId, old.PvP, old.Mining, old.PvE FROM MemberInterests_S3Legacy old
            JOIN VerifiedEveCharacters v ON v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.Name COLLATE NOCASE;
            DROP TABLE MemberInterests_S3Legacy;
            """),
        ("CharacterCapabilities", "OwnerName", """
            ALTER TABLE CharacterCapabilities RENAME TO CharacterCapabilities_S3Legacy;
            CREATE TABLE CharacterCapabilities (
            MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
            CharacterKey TEXT NOT NULL,
            DisplayName TEXT NOT NULL,
            MainCapability TEXT NOT NULL CHECK (MainCapability IN ('PvP','Mining','PvE')),
            IsVisible INTEGER NOT NULL DEFAULT 1 CHECK(IsVisible IN (0,1)),
            PRIMARY KEY (MainCharacterId, CharacterKey),
            FOREIGN KEY (MainCharacterId) REFERENCES VerifiedEveCharacters(CharacterId) ON DELETE CASCADE
            );
            INSERT INTO CharacterCapabilities (MainCharacterId, CharacterKey, DisplayName, MainCapability, IsVisible)
            SELECT v.CharacterId, old.CharacterKey, old.DisplayName, old.MainCapability, old.IsVisible FROM CharacterCapabilities_S3Legacy old
            JOIN VerifiedEveCharacters v ON v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.OwnerName COLLATE NOCASE;
            DROP TABLE CharacterCapabilities_S3Legacy;
            """),
        ("CharacterCapabilityTags", "OwnerName", """
            ALTER TABLE CharacterCapabilityTags RENAME TO CharacterCapabilityTags_S3Legacy;
            CREATE TABLE CharacterCapabilityTags (
            MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
            CharacterKey TEXT NOT NULL,
            Capability TEXT NOT NULL CHECK(Capability IN ('PvP','Mining','PvE')),
            PRIMARY KEY (MainCharacterId, CharacterKey, Capability),
            FOREIGN KEY (MainCharacterId, CharacterKey) REFERENCES CharacterCapabilities(MainCharacterId, CharacterKey) ON DELETE CASCADE
            );
            INSERT INTO CharacterCapabilityTags (MainCharacterId, CharacterKey, Capability)
            SELECT v.CharacterId, old.CharacterKey, old.Capability FROM CharacterCapabilityTags_S3Legacy old
            JOIN VerifiedEveCharacters v ON v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.OwnerName COLLATE NOCASE;
            DROP TABLE CharacterCapabilityTags_S3Legacy;
            """),
        ("CharacterCapabilityMigration", "OwnerName", """
            ALTER TABLE CharacterCapabilityMigration RENAME TO CharacterCapabilityMigration_S3Legacy;
            CREATE TABLE CharacterCapabilityMigration (
            MainCharacterId INTEGER NOT NULL CHECK(MainCharacterId > 0),
            CharacterKey TEXT NOT NULL,
            PRIMARY KEY (MainCharacterId, CharacterKey),
            FOREIGN KEY (MainCharacterId, CharacterKey) REFERENCES CharacterCapabilities(MainCharacterId, CharacterKey) ON DELETE CASCADE
            );
            INSERT INTO CharacterCapabilityMigration (MainCharacterId, CharacterKey)
            SELECT v.CharacterId, old.CharacterKey FROM CharacterCapabilityMigration_S3Legacy old
            JOIN VerifiedEveCharacters v ON v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.OwnerName COLLATE NOCASE;
            DROP TABLE CharacterCapabilityMigration_S3Legacy;
            """)
    };

    public static void Apply(string databasePath)
    {
        if (!File.Exists(databasePath)) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Pooling = false, ForeignKeys = false }.ToString());
        db.Open();
        var legacy = Steps.Where(s => Columns(db, s.Table).Contains(s.OldKey)).ToArray();
        if (legacy.Length == 0) return;
        // An online SQLite backup captures committed WAL content as well as the main file.
        string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "private-backups");
        Directory.CreateDirectory(folder);
        string backupPath = Path.Combine(folder, "ean-before-s3-" + Guid.NewGuid().ToString("N") + ".db");
        using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = backupPath, Pooling = false }.ToString()))
        {
            backup.Open();
            db.BackupDatabase(backup);
            using var check = backup.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.Ordinal))
                throw new InvalidOperationException("S3 database backup integrity check failed.");
        }
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM (SELECT MainName FROM VerifiedEveCharacters WHERE IsMain=1 AND CharacterId=MainCharacterId GROUP BY MainName COLLATE NOCASE HAVING COUNT(*)>1)";
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 0)
            throw new InvalidOperationException("S3 cannot safely map duplicate verified main names. Migration rolled back.");
        foreach (var step in legacy)
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM {step.Table} old WHERE NOT EXISTS (SELECT 1 FROM VerifiedEveCharacters v WHERE v.IsMain=1 AND v.CharacterId=v.MainCharacterId AND v.MainName=old.{step.OldKey} COLLATE NOCASE)";
            long unmatched = Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText = step.Sql;
            cmd.ExecuteNonQuery();
            if (unmatched > 0)
                Console.WriteLine($"S3: {unmatched} unmatched legacy rows in {step.Table} retained only in the private pre-migration backup.");
        }
        cmd.CommandText = "PRAGMA foreign_key_check";
        using (var violations = cmd.ExecuteReader())
            if (violations.Read()) throw new InvalidOperationException("S3 database foreign key validation failed. Migration rolled back.");
        cmd.CommandText = "PRAGMA integrity_check";
        if (!string.Equals(Convert.ToString(cmd.ExecuteScalar()), "ok", StringComparison.Ordinal))
            throw new InvalidOperationException("S3 migrated database integrity check failed.");
        tx.Commit();
        Console.WriteLine("S3 database identity migration completed. Protect the private pre-migration backup.");
    }

    private static HashSet<string> Columns(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }
}
