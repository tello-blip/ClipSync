using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace ClipSync;

/// <summary>
/// RFCOMM server registered with BlueZ under Protocol.ServiceUuid. BlueZ publishes the SDP record, accepts
/// the phone and hands us the connected socket.
/// </summary>
public sealed class BluetoothServer(Hub hub) : IPathMethodHandler
{
    const string Bluez = "org.bluez";

    readonly ConcurrentDictionary<string, SocketStream> _open = new();

    public string Path => "/clipsync/bluetooth";
    public bool HandlesChildPaths => false;

    public bool Ready { get; private set; }
    public event Action? ReadyChanged;

    /// <summary>Registers with BlueZ, and again every time the Bluetooth service restarts.</summary>
    public async Task RunAsync(DBusConnection system, CancellationToken ct)
    {
        system.AddMethodHandler(this);
        using var bluez = await system.WatchNameOwnerAsync(Bluez);
        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(1);
            var changed = CancellationToken.None;
            try
            {
                var owner = await bluez.WaitForOwnerAsync(ct);
                changed = bluez.GetOwnerChangedCancellationToken(owner);
                await RegisterAsync(system);
                Log.Write("Bluetooth server started");
                SetReady(true);
                wait = Timeout.InfiniteTimeSpan;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Write("Bluetooth failed: " + e.Message); }

            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, changed);
            try { await Task.Delay(wait, either.Token); } catch (OperationCanceledException) { }
            SetReady(false);
        }
    }

    void SetReady(bool on)
    {
        if (Ready == on) return;
        Ready = on;
        ReadyChanged?.Invoke();
    }

    Task RegisterAsync(DBusConnection system)
    {
        using var w = system.GetMessageWriter();
        w.WriteMethodCallHeader(Bluez, "/org/bluez", "org.bluez.ProfileManager1", "RegisterProfile", "osa{sv}");
        w.WriteObjectPath(Path);
        w.WriteString(Protocol.ServiceUuid.ToString());
        w.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["Name"] = "ClipSync",
            ["Role"] = "server",
            ["Channel"] = (ushort)0, // any free channel: the phone finds it through SDP
            ["RequireAuthentication"] = true, // encrypted link, paired devices only
            // No extra prompt from the desktop: sessions need the key, and pairing has its own confirmation.
            ["RequireAuthorization"] = false,
        });
        return system.CallMethodAsync(w.CreateMessage());
    }

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var request = context.Request;
        if (request.InterfaceAsString != "org.bluez.Profile1") return default;
        switch (request.MemberAsString)
        {
            case "NewConnection":
            {
                var reader = request.GetBodyReader();
                var device = reader.ReadObjectPathAsString();
                var stream = new SocketStream(reader.ReadHandle<SafeFileHandle>()!);
                var connection = context.Connection;
                _ = Task.Run(() => OnConnectionAsync(connection, device, stream));
                break;
            }
            case "RequestDisconnection":
                if (_open.TryGetValue(request.GetBodyReader().ReadObjectPathAsString(), out var open)) open.Dispose();
                break;
            case "Release": break;
            default: return default;
        }
        using var reply = context.CreateReplyWriter("");
        context.Reply(reply.CreateMessage());
        return default;
    }

    async Task OnConnectionAsync(DBusConnection system, string device, SocketStream stream)
    {
        var name = device[(device.LastIndexOf('/') + 1)..];
        bool paired = false;
        try
        {
            var info = await DeviceInfoAsync(system, device);
            if (info.TryGetValue("Alias", out var alias)) name = alias.GetString();
            paired = info.TryGetValue("Paired", out var p) && p.GetBool();
        }
        catch (Exception e) { Log.Write("Bluetooth device info: " + e.Message); }

        _open[device] = stream;
        try { await hub.HandleIncomingAsync(stream, "Bluetooth", name, allowPairing: paired); }
        finally { _open.TryRemove(new(device, stream)); }
    }

    static Task<Dictionary<string, VariantValue>> DeviceInfoAsync(DBusConnection system, string device)
    {
        using var w = system.GetMessageWriter();
        w.WriteMethodCallHeader(Bluez, device, "org.freedesktop.DBus.Properties", "GetAll", "s");
        w.WriteString("org.bluez.Device1");
        return system.CallMethodAsync(w.CreateMessage(),
            static (m, _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue());
    }
}

/// <summary>
/// Stream over a connected socket of any kind: .NET's Socket class does not support Bluetooth addresses.
/// Disposing it also wakes up reads and writes in progress, which Hub relies on for its timeouts.
/// </summary>
public sealed unsafe partial class SocketStream : Stream
{
    const int F_GETFL = 3, F_SETFL = 4, O_NONBLOCK = 0x800, SHUT_RDWR = 2, MSG_NOSIGNAL = 0x4000, EINTR = 4;

    [LibraryImport("libc", SetLastError = true)] private static partial int fcntl(SafeFileHandle fd, int cmd, int arg);
    [LibraryImport("libc", SetLastError = true)] private static partial nint recv(SafeFileHandle fd, byte* buffer, nint count, int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial nint send(SafeFileHandle fd, byte* buffer, nint count, int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial int shutdown(SafeFileHandle fd, int how);

    readonly SafeFileHandle _fd;
    int _disposed;

    public SocketStream(SafeFileHandle fd)
    {
        _fd = fd;
        // BlueZ passes a non-blocking socket; here every read and write waits on its own thread.
        var flags = fcntl(fd, F_GETFL, 0);
        if (flags < 0 || fcntl(fd, F_SETFL, flags & ~O_NONBLOCK) < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    static IOException Error() => new(Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        fixed (byte* b = buffer)
            while (true)
            {
                var n = recv(_fd, b, buffer.Length, 0);
                if (n >= 0) return (int)n;
                if (Marshal.GetLastPInvokeError() != EINTR) throw Error();
            }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
            fixed (byte* b = buffer)
            {
                var n = send(_fd, b, buffer.Length, MSG_NOSIGNAL);
                if (n >= 0) buffer = buffer[(int)n..];
                else if (Marshal.GetLastPInvokeError() != EINTR) throw Error();
            }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        new(Task.Factory.StartNew(() => Read(buffer.Span), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        new(Task.Factory.StartNew(() => Write(buffer.Span), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            shutdown(_fd, SHUT_RDWR); // close() alone would leave a pending recv() waiting forever
            _fd.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
