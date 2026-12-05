using Avalonia;
using EAN.Client.Avalonia.Platform;

namespace EAN.Client.Avalonia;

internal static class Program
{
    internal static SingleInstance? Instance { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
#if DEBUG
        // Explicit local development escape hatch. Release builds cannot bypass the guard.
        if (args.Contains("--allow-multiple-instances", StringComparer.Ordinal))
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }
#endif
        using var instance = new SingleInstance();
        if (!instance.TryAcquire())
        {
            // Automatic desktop login must not disturb an already-running client.
            if (args.Contains("--desktop-startup", StringComparer.OrdinalIgnoreCase)) return;
            if (instance.TryActivateExisting() || !instance.TryAcquire()) return;
        }
        Instance = instance;
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { Instance = null; }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
