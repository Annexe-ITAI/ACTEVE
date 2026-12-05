using System.Text.Json;
using Microsoft.Data.Sqlite;

internal sealed record ServerConfiguration(string NetworkType, long OrganizationId, string NetworkName, string ClientId, string DatabasePath)
{
    public static async Task<ServerConfiguration> LoadAsync(WebApplicationBuilder builder, string[] args)
    {
        // Optional administrator-owned config outside the published application directory.
        // Environment variables and command-line settings retain highest precedence.
        var external = Environment.GetEnvironmentVariable("ACTEVE_CONFIG_FILE");
        if (!string.IsNullOrWhiteSpace(external))
        {
            if (!Path.IsPathFullyQualified(external))
                throw new InvalidOperationException("ACTEVE_CONFIG_FILE must be an absolute path.");
            builder.Configuration.AddJsonFile(external, optional: false, reloadOnChange: false);
            builder.Configuration.AddEnvironmentVariables();
            builder.Configuration.AddCommandLine(args);
        }
        var config = builder.Configuration;
        var networkType = config["Network:Type"]?.Trim().ToLowerInvariant();
        if (networkType is not ("alliance" or "corporation"))
            throw new InvalidOperationException("Configure Network:Type as alliance or corporation before starting ACTEVE.");
        if (!long.TryParse(config["Network:OrganizationId"], out var organizationId) || organizationId <= 0)
            throw new InvalidOperationException("Configure a positive Network:OrganizationId before starting ACTEVE.");
        var clientId = config["EveSso:ClientId"]?.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("Configure EveSso:ClientId before starting ACTEVE.");

        var directory = config["Storage:DataDirectory"];
        if (string.IsNullOrWhiteSpace(directory))
        {
            if (!builder.Environment.IsDevelopment())
                throw new InvalidOperationException("Configure an absolute Storage:DataDirectory for production.");
            // Preserve the existing Visual Studio database; no silent migration.
            directory = builder.Environment.ContentRootPath;
        }
        else if (!Path.IsPathFullyQualified(directory))
        {
            if (!builder.Environment.IsDevelopment())
                throw new InvalidOperationException("Production Storage:DataDirectory must be an absolute path.");
            directory = Path.Combine(builder.Environment.ContentRootPath, directory);
        }
        directory = Path.GetFullPath(directory);
        if (!builder.Environment.IsDevelopment())
        {
            var relative = Path.GetRelativePath(builder.Environment.ContentRootPath, directory);
            if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new InvalidOperationException("Production data must be outside the application content root.");
        }

        // Prefer the authoritative ESI name, not a name supplied by a member.
        string? name = null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ACTEVE/0.1.0 (eve-activity-network)");
        http.DefaultRequestHeaders.Add("X-Compatibility-Date", "2025-12-16");
        try
        {
            var resource = networkType == "alliance" ? "alliances" : "corporations";
            using var response = await http.GetAsync($"https://esi.evetech.net/{resource}/{organizationId}");
            if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest)
                throw new InvalidOperationException("ESI rejected the configured organization ID.");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (json.RootElement.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String)
                name = value.GetString()?.Trim();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // The fallback is display metadata only; authentication still verifies membership via ESI.
            Console.Error.WriteLine("Network name lookup unavailable; using configured fallback if present.");
        }
        if (string.IsNullOrWhiteSpace(name)) name = config["Network:Name"]?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Unable to resolve organization name through ESI. Retry or configure Network:Name as a fallback.");

        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "ean.db");
        BindDatabase(databasePath, networkType, organizationId, builder.Environment.IsDevelopment() || config.GetValue<bool>("Storage:AdoptLegacyDatabase"));
        // Pin identity settings for this process: a config edit requires a restart.
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Network:Type"] = networkType,
            ["Network:OrganizationId"] = organizationId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Network:Name"] = name,
            ["EveSso:ClientId"] = clientId,
            ["Storage:DataDirectory"] = directory
        });
        return new ServerConfiguration(networkType, organizationId, name, clientId, databasePath);
    }

    private static void BindDatabase(string path, string networkType, long organizationId, bool allowLegacy)
    {
        var existed = File.Exists(path);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        // The server must be stopped during upgrades. Preserve the original identity schema
        // before any migration, including committed WAL contents, in a private backup.
        if (existed && networkType == "alliance")
        {
            using var inspect = db.CreateCommand();
            inspect.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ActeveNetworkIdentity'";
            if (Convert.ToInt64(inspect.ExecuteScalar()) != 0)
            {
                inspect.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ActeveNetworkIdentity') WHERE name='NetworkType'";
                if (Convert.ToInt64(inspect.ExecuteScalar()) == 0)
                {
                    inspect.CommandText = "SELECT AllianceId FROM ActeveNetworkIdentity WHERE Singleton=1";
                    var legacy = inspect.ExecuteScalar();
                    if (legacy is not null && Convert.ToInt64(legacy) == organizationId)
                        BackupBeforeIdentityMigration(db, path);
                }
            }
        }
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ActeveNetworkIdentity'";
        var bound = Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        if (!bound && existed && (!allowLegacy || networkType != "alliance"))
            throw new InvalidOperationException("Existing unbound database cannot be adopted for this network. Use a new data directory or verify legacy alliance origin before explicit adoption.");
        if (bound)
        {
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ActeveNetworkIdentity') WHERE name='NetworkType'";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0)
            {
                // S5.2.2 databases were exclusively alliance networks. Verify before migrating.
                cmd.CommandText = "SELECT AllianceId FROM ActeveNetworkIdentity WHERE Singleton=1";
                var legacy = cmd.ExecuteScalar();
                if (legacy is null || networkType != "alliance" || Convert.ToInt64(legacy) != organizationId)
                    throw new InvalidOperationException("Database belongs to a different alliance network. Use a separate data directory.");
                cmd.CommandText = "ALTER TABLE ActeveNetworkIdentity ADD COLUMN NetworkType TEXT NOT NULL DEFAULT 'alliance' CHECK(NetworkType IN ('alliance','corporation'))";
                cmd.ExecuteNonQuery();
            }
        }
        else
        {
            // Retain the legacy ID column name for compatibility; its meaning is organization ID.
            cmd.CommandText = "CREATE TABLE ActeveNetworkIdentity (Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), AllianceId INTEGER NOT NULL CHECK(AllianceId>0), NetworkType TEXT NOT NULL CHECK(NetworkType IN ('alliance','corporation')))";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO ActeveNetworkIdentity (Singleton, AllianceId, NetworkType) VALUES (1,$id,$type)";
            cmd.Parameters.AddWithValue("$id", organizationId);
            cmd.Parameters.AddWithValue("$type", networkType);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = "SELECT COUNT(*) FROM ActeveNetworkIdentity WHERE Singleton=1 AND AllianceId=$id AND NetworkType=$type";
        cmd.Parameters.AddWithValue("$id", organizationId);
        cmd.Parameters.AddWithValue("$type", networkType);
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 1)
            throw new InvalidOperationException("Database belongs to a different network. Use a separate data directory.");
        tx.Commit();
    }

    private static void BackupBeforeIdentityMigration(SqliteConnection source, string path)
    {
        var folder = Path.Combine(Path.GetDirectoryName(path)!, "private-backups");
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, $"ean-before-network-types-{Guid.NewGuid():N}.db");
        var temp = final + ".partial";
        try
        {
            using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
            {
                backup.Open();
                source.BackupDatabase(backup);
                using var check = backup.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.Ordinal))
                    throw new InvalidOperationException("Pre-migration database backup failed integrity check.");
            }
            File.Move(temp, final);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
