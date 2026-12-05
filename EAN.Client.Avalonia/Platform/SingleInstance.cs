using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace EAN.Client.Avalonia.Platform;

// Stable per desktop account, independent of installation path or EVE character.
// The pipe transports only an activation signal, never identity or credentials.
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _ownsMutex;
    private Task? _listener;

    internal SingleInstance()
    {
        string user;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.User?.Value ?? throw new InvalidOperationException("Desktop user identity unavailable.");
        }
        else
        {
            user = Environment.UserName + ":" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..32];
        _pipeName = "ACTEVE.Avalonia." + suffix;
        _mutex = new Mutex(false, (OperatingSystem.IsWindows() ? @"Global\" : "") + _pipeName);
    }

    // Must be acquired and released on the desktop entry thread.
    internal bool TryAcquire()
    {
        if (_ownsMutex) return true;
        try { _ownsMutex = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { _ownsMutex = true; }
        return _ownsMutex;
    }

    internal bool TryActivateExisting()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            pipe.Connect(5000); // Allow the first launch time to initialise Avalonia.
            pipe.WriteByte(1);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    internal void StartListening(Action activate)
    {
        if (!_ownsMutex || _listener != null) return;
        _listener = Task.Run(() => ListenAsync(activate, _shutdown.Token));
    }

    private async Task ListenAsync(Action activate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(ct);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                byte[] signal = new byte[1];
                if (await pipe.ReadAsync(signal.AsMemory(), deadline.Token) == 1 && signal[0] == 1)
                    activate();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                try { await Task.Delay(200, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        try { _listener?.GetAwaiter().GetResult(); }
        finally
        {
            _shutdown.Dispose();
            if (_ownsMutex) _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
