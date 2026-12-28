using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace ClipSync;

/// <summary>RFCOMM server advertised over SDP with Protocol.ServiceUuid. The phone connects to it.</summary>
public sealed class BluetoothServer
{
    RfcommServiceProvider? _provider;
    StreamSocketListener? _listener; // kept as a field so it is not garbage collected

    public async Task StartAsync(Hub hub)
    {
        _provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Protocol.ServiceUuid));
        _listener = new StreamSocketListener();
        _listener.ConnectionReceived += (sender, args) => { _ = Task.Run(() => OnConnection(hub, args.Socket)); };
        await _listener.BindServiceNameAsync(_provider.ServiceId.AsString(),
            SocketProtectionLevel.BluetoothEncryptionWithAuthentication);

        // SDP service name attribute (0x0100), shown by some tools
        var w = new DataWriter { UnicodeEncoding = UnicodeEncoding.Utf8 };
        const string name = "ClipSync";
        w.WriteByte(0x25); // TEXT, 8-bit length
        w.WriteByte((byte)name.Length);
        w.WriteString(name);
        _provider.SdpRawAttributes.Add(0x100, w.DetachBuffer());
        _provider.StartAdvertising(_listener, true);
    }

    static async Task OnConnection(Hub hub, StreamSocket socket)
    {
        string remote = socket.Information.RemoteHostName.DisplayName;
        try
        {
            using var dev = await BluetoothDevice.FromHostNameAsync(socket.Information.RemoteHostName);
            if (!string.IsNullOrEmpty(dev?.Name)) remote = dev.Name;
        }
        catch { }

        using (socket)
        {
            var stream = new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0));
            await hub.HandleIncomingAsync(stream, "Bluetooth", remote, allowPairing: true);
        }
    }
}

/// <summary>Joins a read stream and a write stream into one Stream.</summary>
sealed class DuplexStream(Stream input, Stream output) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => input.ReadAsync(buffer, offset, count, ct);
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => output.WriteAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) { input.Dispose(); output.Dispose(); }
        base.Dispose(disposing);
    }
}
