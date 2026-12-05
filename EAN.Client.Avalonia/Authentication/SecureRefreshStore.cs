using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace EAN.Client.Avalonia.Authentication;

// Separate namespace from the WinUI vault; signing out here cannot remove its credentials.
internal static class SecureRefreshStore
{
    private static string Key(string server, string clientId) => "ACTEVE:Avalonia:EVE-SSO:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server + "|" + clientId)));
    public static Task<string?> LoadAsync(string server, string clientId) => Task.Run(async () =>
    {
        var key = Key(server, clientId);
        if (OperatingSystem.IsWindows()) return ReadWindows(key);
        if (OperatingSystem.IsLinux())
        {
            var result = await SecretToolAsync("lookup", key, null);
            if (result.Code == 0) return result.Output.TrimEnd('\r', '\n');
            if (result.Code == 1 && string.IsNullOrWhiteSpace(result.Error)) return null;
            throw new InvalidOperationException("Secure storage unavailable.");
        }
        throw new PlatformNotSupportedException();
    });
    public static Task SaveAsync(string server, string clientId, string token) => Task.Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Missing credential.");
        var key = Key(server, clientId);
        if (OperatingSystem.IsWindows()) { WriteWindows(key, token); return; }
        if (OperatingSystem.IsLinux())
        {
            var result = await SecretToolAsync("store", key, token);
            if (result.Code == 0) return;
        }
        throw new InvalidOperationException("Secure storage unavailable.");
    });
    public static Task DeleteAsync(string server, string clientId) => Task.Run(async () =>
    {
        var key = Key(server, clientId);
        if (OperatingSystem.IsWindows())
        {
            if (!CredDelete(key, 1, 0) && Marshal.GetLastWin32Error() != 1168) throw new InvalidOperationException("Credential deletion failed.");
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var result = await SecretToolAsync("clear", key, null);
            if (result.Code == 0 || (result.Code == 1 && string.IsNullOrWhiteSpace(result.Error))) return;
        }
        throw new InvalidOperationException("Credential deletion unavailable.");
    });
    private static async Task<(int Code, string Output, string Error)> SecretToolAsync(string action, string key, string? secret)
    {
        // secret-tool is a Secret Service client; secret is passed via stdin, never argv or environment.
        var info = new ProcessStartInfo("secret-tool") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        info.ArgumentList.Add(action);
        if (action == "store") info.ArgumentList.Add("--label=ACTEVE EVE sign-in");
        info.ArgumentList.Add("application"); info.ArgumentList.Add("ACTEVE.Avalonia");
        info.ArgumentList.Add("account"); info.ArgumentList.Add(key);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Secure storage unavailable.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            if (secret != null) await process.StandardInput.WriteAsync(secret.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        finally { if (!process.HasExited) try { process.Kill(true); } catch { } }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string? TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }
    [DllImport("advapi32.dll", EntryPoint="CredReadW", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint="CredWriteW", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint="CredDeleteW", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr credential);
    private static string? ReadWindows(string key)
    {
        if (!CredRead(key, 1, 0, out var ptr))
        {
            if (Marshal.GetLastWin32Error() == 1168) return null;
            throw new InvalidOperationException("Secure storage unavailable.");
        }
        try
        {
            var c = Marshal.PtrToStructure<Credential>(ptr);
            return c.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(c.CredentialBlob, checked((int)c.CredentialBlobSize / 2));
        }
        finally { CredFree(ptr); }
    }
    private static void WriteWindows(string key, string token)
    {
        var ptr = Marshal.StringToCoTaskMemUni(token);
        try
        {
            var c = new Credential { Type=1, TargetName=key, UserName="main", Persist=2, CredentialBlob=ptr, CredentialBlobSize=checked((uint)(token.Length * 2)) };
            if (!CredWrite(ref c, 0)) throw new InvalidOperationException("Secure storage unavailable.");
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(ptr); }
    }
}
