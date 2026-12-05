using System.Text.Json;

namespace EAN.Client.Avalonia.Authentication;

// Non-secret preferences only. Never add tokens to this file.
internal sealed class SavedNetworkSettings
{
    public string ServerAddress { get; set; } = "";
    public bool RememberSignIn { get; set; }
    public string[] Acknowledgements { get; set; } = [];
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACTEVE", "Avalonia");
    private static string FilePath => Path.Combine(Folder, "network.json");
    public static SavedNetworkSettings Load()
    {
        try { return JsonSerializer.Deserialize<SavedNetworkSettings>(File.ReadAllText(FilePath)) ?? new(); }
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
