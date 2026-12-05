using Microsoft.Win32;
using System.Reflection;
using System.Text;

namespace EAN.Client.Avalonia.Platform;

internal static class DesktopStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "ACTEVE.Avalonia"; // Do not overwrite legacy WinUI startup.
    private static string LinuxEntry => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "acteve-avalonia.desktop");
    internal static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    private static string[] LaunchArgs()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
        if (!Path.IsPathFullyQualified(exe)) throw new InvalidOperationException("Executable path unavailable.");
        if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            return [exe, Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll ? dll : throw new InvalidOperationException("Application path unavailable."), "--desktop-startup"];
        return [exe, "--desktop-startup"];
    }
    private static string WindowsCommand() => string.Join(" ", LaunchArgs().Select(a => "\"" + a + "\""));
    // Desktop Entry Exec quoting, then general desktop-entry string escaping.
    private static string LinuxCommand() => string.Join(" ", LaunchArgs().Select(a => "\"" + a.Replace("%", "%%").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$") + "\"")).Replace("\\", "\\\\");
    internal static bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Entry) is string value && value == WindowsCommand();
        }
        if (OperatingSystem.IsLinux()) return File.Exists(LinuxEntry) && File.ReadAllLines(LinuxEntry).Contains("Exec=" + LinuxCommand()) && !File.ReadAllLines(LinuxEntry).Contains("Hidden=true");
        return false;
    }
    internal static void SetEnabled(bool enabled)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey) ?? throw new InvalidOperationException("Cannot access startup settings.");
            if (enabled) key.SetValue(Entry, WindowsCommand()); else key.DeleteValue(Entry, false);
            return;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (!enabled) { File.Delete(LinuxEntry); return; }
        var command = LinuxCommand();
        if (command.Contains('\n') || command.Contains('\r')) throw new InvalidOperationException("Unsupported executable path.");
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxEntry)!);
        var temp = LinuxEntry + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, "[Desktop Entry]\nType=Application\nName=ACTEVE\nExec=" + command + "\nTerminal=false\nX-GNOME-Autostart-enabled=true\n", new UTF8Encoding(false));
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, LinuxEntry, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
