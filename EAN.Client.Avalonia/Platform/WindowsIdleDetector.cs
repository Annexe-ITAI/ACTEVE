using System.Runtime.InteropServices;

namespace EAN.Client.Avalonia.Platform;

internal static class WindowsIdleDetector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
    public static TimeSpan? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : null;
        }
        catch { return null; }
    }
}
