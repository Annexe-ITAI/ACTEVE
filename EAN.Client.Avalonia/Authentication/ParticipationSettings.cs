using System.Text.Json;
namespace EAN.Client.Avalonia.Authentication;

// Preferences and explicit disable deadline only; no activity history or credentials.
internal sealed class ParticipationSettings
{
    public bool UseIdle { get; set; }
    public int FirstMinutes { get; set; } = 15;
    public int SecondMinutes { get; set; } = 60;
    public int ManualMinutes { get; set; } = 60;
    public string Mode { get; set; } = "opportunities";
    public DateTimeOffset? DisabledUntil { get; set; }
    public bool StartupPrompt { get; set; } = true;
    public string StartupMode { get; set; } = "opportunities";
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACTEVE", "Avalonia");
    private static string FilePath => Path.Combine(Folder, "participation.json");
    public static ParticipationSettings Load()
    {
        try { return JsonSerializer.Deserialize<ParticipationSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }
    public bool Save()
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Folder);
            temp = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, FilePath, true);
            return true;
        }
        catch { return false; }
        finally { if (temp != null) try { File.Delete(temp); } catch { } }
    }
}
