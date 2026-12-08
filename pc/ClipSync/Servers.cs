using System.Net;
using System.Net.Sockets;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace ClipSync;

/// <summary>
/// Wi-Fi: the PC connects OUT to the phone (the phone listens on Protocol.TcpPort).
/// Nothing listens on the PC, so the Windows firewall needs no open port.
/// Phone addresses come from the phone itself (sent over Bluetooth or Wi-Fi) and, as a fallback,
/// from a quick scan of the local subnet.
/// </summary>
public static class WifiConnector
{
    static readonly SemaphoreSlim Wake = new(0);
    static DateTime _lastScan = DateTime.MinValue;

    /// <summary>Try right away (e.g. a phone just told us its address).</summary>
    public static void Poke() { if (Wake.CurrentCount == 0) Wake.Release(); }

    public static async Task RunAsync(Hub hub)
    {
        while (true)
        {
            try
            {
                var known = PhoneStore.Load();
                foreach (var ep in known)
                    if (!hub.HasWifiClientFor(ep.Address.ToString()))
                        await TryConnectAsync(hub, ep, 1500);

                // Scan the LAN only when needed: often while no phone address is known, rarely otherwise.
                var scanEvery = known.Count == 0 ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10);
                if (!hub.HasClient("Wi-Fi") && DateTime.UtcNow - _lastScan > scanEvery)
                {
                    _lastScan = DateTime.UtcNow;
                    await ScanAsync(hub);
                }
            }
            catch (Exception e) { Log.Write("Wi-Fi connector: " + e.Message); }
            await Wake.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    static async Task<bool> TryConnectAsync(Hub hub, IPEndPoint ep, int timeoutMs)
    {
        var tcp = new TcpClient();
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(ep, cts.Token);
        }
        catch
        {
            tcp.Dispose();
            return false;
        }
        tcp.NoDelay = true;
        var ok = await hub.StartOutgoingAsync(tcp.GetStream(), "Wi-Fi", ep.Address.ToString());
        if (!ok) tcp.Dispose();
        else PhoneStore.Remember(ep);
        return ok;
    }

    static async Task ScanAsync(Hub hub)
    {
        using var gate = new SemaphoreSlim(64);
        var tasks = KeyStore.SubnetHosts().Select(async ip =>
        {
            await gate.WaitAsync();
            try { await TryConnectAsync(hub, new IPEndPoint(ip, Protocol.TcpPort), 500); }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
    }
}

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
