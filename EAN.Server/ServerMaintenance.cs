using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

internal sealed record MaintenanceSettings(string DatabasePath, string BackupDirectory, string LogDirectory,
    bool BackupsEnabled, int BackupIntervalMinutes, int BackupRetentionDays,
    bool FileLoggingEnabled, int LogRetentionDays, long LogMaxBytes)
{
    public static MaintenanceSettings Load(IConfiguration config, string databasePath)
    {
        int Range(string key, int fallback, int min, int max)
        {
            int value = config.GetValue(key, fallback);
            if (value < min || value > max) throw new InvalidOperationException($"{key} must be between {min} and {max}.");
            return value;
        }
        string root = Path.GetDirectoryName(databasePath)!;
        return new(databasePath, Path.Combine(root, "backups"), Path.Combine(root, "logs"),
            config.GetValue("Maintenance:Backups:Enabled", true),
            Range("Maintenance:Backups:IntervalMinutes", 1440, 1, 43200),
            Range("Maintenance:Backups:RetentionDays", 7, 1, 3650),
            config.GetValue("Maintenance:FileLogging:Enabled", true),
            Range("Maintenance:FileLogging:RetentionDays", 7, 1, 3650),
            Range("Maintenance:FileLogging:MaxFileSizeMB", 10, 1, 100) * 1024L * 1024L);
    }
}

// Only files with ACTEVE-generated names are eligible for automatic deletion.
internal static class MaintenanceFiles
{
    internal static readonly Regex BackupName = new(@"^ean-auto-\d{8}T\d{9}Z-[a-f0-9]{32}\.db$", RegexOptions.CultureInvariant);
    internal static readonly Regex LogName = new(@"^acteve-\d{8}-\d{4,}\.log$", RegexOptions.CultureInvariant);
    internal static IEnumerable<FileInfo> Owned(string directory, Regex pattern) =>
        Directory.EnumerateFiles(directory).Select(p => new FileInfo(p))
            .Where(f => pattern.IsMatch(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0);
}

internal sealed class ServerMaintenanceService(MaintenanceSettings settings, ILogger<ServerMaintenanceService> logger) : BackgroundService
{
    private DateTimeOffset nextAttempt = DateTimeOffset.MinValue;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run after host startup and store initialization. Never block host startup on backup I/O.
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                if (stoppingToken.IsCancellationRequested) break;
                if (settings.BackupsEnabled && DateTimeOffset.UtcNow >= nextAttempt)
                {
                    try { RunBackupIfDue(); }
                    catch (Exception ex)
                    {
                        nextAttempt = DateTimeOffset.UtcNow.AddMinutes(5);
                        logger.LogWarning(ex, "Scheduled database backup or retention failed; retry in five minutes.");
                    }
                }
                if (Directory.Exists(settings.LogDirectory))
                {
                    try { CleanLogs(); }
                    catch (Exception ex) { logger.LogWarning(ex, "File log retention failed."); }
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void RunBackupIfDue()
    {
        Directory.CreateDirectory(settings.BackupDirectory);
        var now = DateTimeOffset.UtcNow;
        var snapshots = MaintenanceFiles.Owned(settings.BackupDirectory, MaintenanceFiles.BackupName)
            .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        var latest = snapshots.FirstOrDefault();
        if (latest is null || now.UtcDateTime - latest.LastWriteTimeUtc >= TimeSpan.FromMinutes(settings.BackupIntervalMinutes))
        {
            CreateSnapshot();
            snapshots = MaintenanceFiles.Owned(settings.BackupDirectory, MaintenanceFiles.BackupName)
                .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
            latest = snapshots.FirstOrDefault();
        }
        // Always retain the newest successful snapshot, even if it is older than retention.
        foreach (var file in snapshots.Skip(1))
            if (file.LastWriteTimeUtc < now.UtcDateTime.AddDays(-settings.BackupRetentionDays)) file.Delete();
        nextAttempt = now.AddMinutes(1);
    }

    private void CreateSnapshot()
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        string final = Path.Combine(settings.BackupDirectory, $"ean-auto-{stamp}-{Guid.NewGuid():N}.db");
        string temp = final + ".partial";
        try
        {
            using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = settings.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 30 }.ToString()))
            using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = temp, Pooling = false, DefaultTimeout = 30 }.ToString()))
            {
                source.Open(); destination.Open();
                source.BackupDatabase(destination);
                using var check = destination.CreateCommand();
                check.CommandText = "PRAGMA journal_mode=DELETE";
                if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Snapshot journal mode could not be finalized.");
                check.CommandText = "PRAGMA integrity_check";
                using var rows = check.ExecuteReader();
                if (!rows.Read() || !string.Equals(rows.GetString(0), "ok", StringComparison.Ordinal) || rows.Read())
                    throw new InvalidOperationException("Snapshot integrity check failed.");
            }
            File.Move(temp, final);
            logger.LogInformation("Scheduled database backup completed and passed integrity check.");
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                try { File.Delete(temp + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void CleanLogs()
    {
        if (!Directory.Exists(settings.LogDirectory)) return;
        var cutoff = DateTime.UtcNow.Date.AddDays(1 - settings.LogRetentionDays);
        foreach (var file in MaintenanceFiles.Owned(settings.LogDirectory, MaintenanceFiles.LogName))
            if (DateTime.TryParseExact(file.Name.Substring(7, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && date < cutoff) file.Delete();
    }
}

// Minimal persistent operational log: never format arbitrary framework messages, scopes,
// headers, request bodies, exception messages or stack traces. Production console mirrors only approved events.
internal sealed class PrivateFileLoggerProvider(MaintenanceSettings settings, bool mirrorToConsole) : ILoggerProvider
{
    private readonly object gate = new();
    private DateTime nextWarning = DateTime.MinValue;
    private bool disposed;
    private static readonly UTF8Encoding Utf8 = new(false);
    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
    public void Dispose() { lock (gate) disposed = true; }
    private void Write(string category, LogLevel level, EventId id, string? message, Exception? exception)
    {
        lock (gate)
        {
            if (disposed) return;
            try
            {
                if (message is null) return;
                if (mirrorToConsole) Console.WriteLine($"ACTEVE [{level}] {message}");
                if (!settings.FileLoggingEnabled) return;
                Directory.CreateDirectory(settings.LogDirectory);
                var now = DateTime.UtcNow;
                string date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                string line = $"{now:O} [{level}] {category} event={id.Id}"
                    + (message is null ? "" : " " + message)
                    + (exception is null ? "" : " exception=" + exception.GetType().Name) + Environment.NewLine;
                byte[] bytes = Utf8.GetBytes(line);
                for (int part = 1; ; part++)
                {
                    string path = Path.Combine(settings.LogDirectory, $"acteve-{date}-{part:D4}.log");
                    var file = new FileInfo(path);
                    if (file.Exists && ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length + bytes.Length > settings.LogMaxBytes)) continue;
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    stream.Write(bytes);
                    break;
                }
            }
            catch (Exception)
            {
                if (DateTime.UtcNow >= nextWarning)
                {
                    nextWarning = DateTime.UtcNow.AddMinutes(5);
                    try { Console.Error.WriteLine("ACTEVE file logging unavailable; check storage permissions and free space."); } catch { }
                }
            }
        }
    }
    private sealed class Sink(PrivateFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information && level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            // Only approved constant messages are persisted; values and arbitrary text are not.
            string? template = (state as IEnumerable<KeyValuePair<string, object?>>)?.FirstOrDefault(x => x.Key == "{OriginalFormat}").Value as string;
            string? safe = template switch
            {
                "ACTEVE {NetworkType} network: {NetworkName} ({NetworkId}); database: {DatabasePath}" => "ACTEVE network configured.",
                "Application started. Press Ctrl+C to shut down." => "ACTEVE service started.",
                "Application is shutting down..." => "ACTEVE service stopping.",
                "Administrator removed a registered member profile." => template,
                "Local member administration unavailable ({Type})." => "Local member administration unavailable.",
                "Local member administration request failed ({Type})." => "Local member administration request failed.",
                "Member administration operation failed ({Type})." => "Member administration operation failed.",
                "Member removed; broadcast warning ({Type})." => "Member removed; refresh broadcast failed.",
                "Scheduled database backup completed and passed integrity check." => template,
                "Scheduled database backup or retention failed; retry in five minutes." => template,
                "File log retention failed." => template,
                "Invitation expiry sweep failed." => template,
                _ => null
            };
            if (safe is not null) owner.Write(category, level, eventId, safe, exception);
        }
    }
}
