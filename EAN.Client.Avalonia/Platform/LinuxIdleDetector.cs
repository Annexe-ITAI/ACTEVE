using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace EAN.Client.Avalonia.Platform;

// Only the selected desktop's idle API is used. No process enumeration, input hooks,
// foreground inspection, idle history or network publication of idle measurements.
internal static class LinuxIdleDetector
{
    internal enum Backend { None, X11, Mutter, WaylandInput }
    internal static string Name(Backend backend) => backend switch
    {
        Backend.X11 => "X11 (xprintidle)", Backend.Mutter => "GNOME IdleMonitor",
        Backend.WaylandInput => "Wayland input-idle notifications", _ => "Unavailable"
    };
    private static bool IsWayland => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_SOCKET")) ||
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    internal static async Task<Backend> ProbeAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return Backend.None;
        // Capability discovery only: no idle duration is queried before opt-in.
        if (IsWayland)
        {
            var introspection = await RunAsync("gdbus", ["introspect", "--session", "--dest", "org.gnome.Mutter.IdleMonitor", "--object-path", "/org/gnome/Mutter/IdleMonitor/Core"], ct);
            if (introspection?.Contains("GetIdletime", StringComparison.Ordinal) == true) return Backend.Mutter;
            try { using var wire = await WaylandWire.OpenAsync(ct); return Backend.WaylandInput; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return Backend.None; }
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "x11", StringComparison.OrdinalIgnoreCase) &&
            FindExecutable("xprintidle") != null) return Backend.X11;
        // An ambiguous session must not accidentally query XWayland's partial idle counter.
        return Backend.None;
    }

    internal static async Task MonitorAsync(Backend backend, int first, int second, Action<string?> publish, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (backend == Backend.WaylandInput)
                {
                    using var wire = await WaylandWire.OpenAsync(ct);
                    await wire.MonitorAsync(first, second, publish, ct);
                }
                else if (backend is Backend.X11 or Backend.Mutter)
                {
                    var result = backend == Backend.X11 ? await RunAsync("xprintidle", [], ct) :
                        await RunAsync("gdbus", ["call", "--session", "--dest", "org.gnome.Mutter.IdleMonitor", "--object-path", "/org/gnome/Mutter/IdleMonitor/Core", "--method", "org.gnome.Mutter.IdleMonitor.GetIdletime"], ct);
                    string? value = backend == Backend.X11 ? result?.Trim() : result == null ? null :
                        Regex.Match(result.Trim(), @"^\(uint64 ([0-9]+),\)$").Groups[1].Value;
                    publish(ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ?
                        second > 0 && ms >= (ulong)second * 60000 ? "Hidden" : ms >= (ulong)first * 60000 ? "Standby" : "Available" : null);
                }
                else return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { publish(null); }
            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static string? FindExecutable(string name)
    {
        // Resolve only conventional system binary directories; never search the working directory.
        foreach (var dir in new[] { "/usr/bin", "/bin", "/usr/local/bin" })
        {
            string path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }
    private static async Task<string?> RunAsync(string name, string[] args, CancellationToken ct)
    {
        var executable = FindExecutable(name);
        if (executable == null) return null;
        using var process = new Process { StartInfo = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            if (!process.Start()) return null;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            return process.ExitCode == 0 ? await output : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
        finally { try { if (!process.HasExited) process.Kill(); } catch { } }
    }

    // Minimal Wayland wire client for registry, sync, seat and ext-idle-notify v2 only.
    // No surface, keyboard, pointer or input-device objects are created. v1 is intentionally
    // rejected because idle inhibitors can prevent it from reflecting actual input inactivity.
    private sealed class WaylandWire : IDisposable
    {
        private readonly NetworkStream _stream;
        private uint _next = 2;
        private uint _freeCallback;
        private uint _registry, _seatGlobal, _notifierGlobal, _seat, _notifier, _first, _second, _zero;
        private int _seatCount;
        private bool _firstIdle, _secondIdle, _seenInput;
        private WaylandWire(Socket socket) => _stream = new NetworkStream(socket, ownsSocket: true);
        public void Dispose() => _stream.Dispose();
        private uint Id() => _next++;
        private static uint U(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        private static byte[] Words(params uint[] values)
        {
            var bytes = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), values[i]);
            return bytes;
        }
        private static byte[] StringArg(string value)
        {
            var text = Encoding.UTF8.GetBytes(value);
            var bytes = new byte[4 + ((text.Length + 1 + 3) & ~3)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)text.Length + 1);
            text.CopyTo(bytes, 4); return bytes;
        }
        private async Task SendAsync(uint id, uint opcode, byte[] payload, CancellationToken ct)
        {
            byte[] header = Words(id, ((uint)(8 + payload.Length) << 16) | opcode);
            await _stream.WriteAsync(header.Concat(payload).ToArray(), ct);
        }
        internal static async Task<WaylandWire> OpenAsync(CancellationToken ct)
        {
            if (!BitConverter.IsLittleEndian || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_SOCKET"))) throw new NotSupportedException();
            string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "wayland-0";
            string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!Path.IsPathRooted(display) && string.IsNullOrWhiteSpace(runtime)) throw new NotSupportedException();
            string path = Path.IsPathRooted(display) ? display : Path.Combine(runtime!, display);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            WaylandWire? wire = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
                wire = new WaylandWire(socket);
                wire._registry = wire.Id();
                await wire.SendAsync(1, 1, Words(wire._registry), timeout.Token); // wl_display.get_registry
                await wire.SyncAsync(timeout.Token);
                if (wire._seatCount != 1 || wire._notifierGlobal == 0) throw new NotSupportedException();
                return wire;
            }
            catch { if (wire != null) wire.Dispose(); else socket.Dispose(); throw; }
        }
        private async Task SyncAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            uint callback = _freeCallback != 0 ? _freeCallback : Id();
            _freeCallback = 0;
            bool done = false;
            await SendAsync(1, 0, Words(callback), timeout.Token);
            while (true)
            {
                byte[] header = new byte[8];
                await _stream.ReadExactlyAsync(header, timeout.Token);
                uint obj = U(header), word = U(header.AsSpan(4));
                int size = (int)(word >> 16), opcode = (int)(word & 0xffff);
                if (size < 8 || size % 4 != 0) throw new IOException("Invalid Wayland message");
                byte[] payload = new byte[size - 8];
                await _stream.ReadExactlyAsync(payload, timeout.Token);
                if (obj == callback && opcode == 0) { done = true; continue; }
                if (obj == 1 && opcode == 1 && payload.Length == 4 && U(payload) == callback && done) { _freeCallback = callback; return; }
                if (obj == 1 && opcode == 0) throw new IOException("Wayland protocol error");
                Handle(obj, opcode, payload);
            }
        }
        private void Handle(uint obj, int opcode, byte[] data)
        {
            if (obj == _registry && opcode == 0)
            {
                if (data.Length < 12) throw new IOException();
                uint name = U(data), length = U(data.AsSpan(4));
                if (length == 0 || length > (uint)(data.Length - 12)) throw new IOException();
                int padded = ((int)length + 3) & ~3;
                if (8 + padded + 4 > data.Length) throw new IOException();
                string iface = Encoding.UTF8.GetString(data, 8, (int)length - 1);
                uint version = U(data.AsSpan(8 + padded));
                if (iface == "wl_seat") { _seatCount++; _seatGlobal = name; if (_seat != 0) throw new IOException("Seat changed"); }
                if (iface == "ext_idle_notifier_v1" && version >= 2) _notifierGlobal = name;
            }
            else if (obj == _registry && opcode == 1 && data.Length >= 4 && (U(data) == _seatGlobal || U(data) == _notifierGlobal)) throw new IOException("Idle service changed");
            else if (obj == _first && _first != 0 && opcode is 0 or 1) _firstIdle = opcode == 0;
            else if (obj == _second && _second != 0 && opcode is 0 or 1) _secondIdle = opcode == 0;
            else if (obj == _zero && _zero != 0 && opcode == 1) _seenInput = true;
        }
        private async Task<uint> BindAsync(uint global, string iface, uint version, CancellationToken ct)
        {
            uint id = Id();
            await SendAsync(_registry, 0, Words(global).Concat(StringArg(iface)).Concat(Words(version, id)).ToArray(), ct);
            return id;
        }
        private async Task<uint> WatchAsync(int minutes, CancellationToken ct)
        {
            uint id = Id();
            // ext_idle_notifier_v1.get_input_idle_notification (opcode 2, since v2)
            await SendAsync(_notifier, 2, Words(id, (uint)minutes * 60000, _seat), ct);
            return id;
        }
        internal async Task MonitorAsync(int first, int second, Action<string?> publish, CancellationToken ct)
        {
            using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                setup.CancelAfter(TimeSpan.FromSeconds(3));
                _seat = await BindAsync(_seatGlobal, "wl_seat", 1, setup.Token);
                _notifier = await BindAsync(_notifierGlobal, "ext_idle_notifier_v1", 2, setup.Token);
                _zero = await WatchAsync(0, setup.Token);
                _first = await WatchAsync(first, setup.Token);
                if (second > 0) _second = await WatchAsync(second, setup.Token);
            }
            // Do not assume active at registration: wait for an actual input-resumed event.
            while (!ct.IsCancellationRequested)
            {
                await SyncAsync(ct);
                publish(!_seenInput ? null : _secondIdle ? "Hidden" : _firstIdle ? "Standby" : "Available");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }
}
