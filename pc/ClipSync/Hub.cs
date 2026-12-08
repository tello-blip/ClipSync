using System.Security.Cryptography;

namespace ClipSync;

/// <summary>
/// Keeps track of connected phones and pushes clipboard content to all of them.
/// Bluetooth: the phone connects to the PC (incoming). Wi-Fi: the PC connects to the phone (outgoing only,
/// so no port has to be opened in the Windows firewall).
/// </summary>
public sealed class Hub
{
    sealed class Client(Stream stream, string transport, string remote)
    {
        public readonly Stream Stream = stream;
        public readonly string Transport = transport;
        public readonly string Remote = remote;
        readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task SendAsync(byte[] body)
        {
            await _writeLock.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                using var reg = timeout.Token.Register(Close);
                await Protocol.WriteFrameAsync(Stream, body, timeout.Token);
            }
            catch { Close(); }
            finally { _writeLock.Release(); }
        }

        public void Close() { try { Stream.Dispose(); } catch { } }
    }

    readonly object _lock = new();
    readonly List<Client> _clients = [];
    byte[] _key;
    (byte type, long id, byte[] payload)? _latest;
    readonly System.Threading.Timer _pingTimer;

    /// <summary>Raised (on a background thread) when the set of connected clients changes.</summary>
    public event Action? ClientsChanged;

    /// <summary>Asks the user to confirm a Bluetooth pairing request; receives the phone name.</summary>
    public Func<string, Task<bool>> ConfirmPairing { get; set; } = _ => Task.FromResult(false);

    public bool Paused { get; set; }

    public Hub(byte[] key)
    {
        _key = key;
        _pingTimer = new System.Threading.Timer(_ => Broadcast(Protocol.TypePing, 0, []), null, 30_000, 30_000);
    }

    public string[] Describe()
    {
        lock (_lock) return _clients.Select(c => $"{c.Transport} ({c.Remote})").ToArray();
    }

    public bool HasClient(string transport, string remote)
    {
        lock (_lock) return _clients.Any(c => c.Transport == transport && c.Remote == remote);
    }

    public bool HasClient(string transport)
    {
        lock (_lock) return _clients.Any(c => c.Transport == transport);
    }

    byte[] Key { get { lock (_lock) return _key; } }

    public void SetKey(byte[] key)
    {
        Client[] old;
        lock (_lock) { _key = key; old = [.. _clients]; }
        foreach (var c in old) c.Close();
    }

    public void Publish(byte type, byte[] payload)
    {
        if (Paused) return;
        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock) _latest = (type, id, payload);
        Broadcast(type, id, payload);
    }

    void Broadcast(byte type, long id, byte[] payload)
    {
        Client[] targets;
        byte[] key;
        lock (_lock) { targets = [.. _clients]; key = _key; }
        foreach (var c in targets)
            _ = c.SendAsync(Protocol.Seal(key, type, id, payload)); // fresh nonce per client
    }

    static async Task<T> WithTimeout<T>(Stream stream, TimeSpan timeout, Func<CancellationToken, Task<T>> op)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var reg = cts.Token.Register(() => { try { stream.Dispose(); } catch { } });
        return await op(cts.Token);
    }

    static bool IsHello(byte[] key, byte[] body)
    {
        var (type, _, payload) = Protocol.Open(key, body);
        return type == Protocol.TypeHello && payload.AsSpan().SequenceEqual(Protocol.HelloMagic);
    }

    /// <summary>A phone connected to us (Bluetooth): pairing request or encrypted session.</summary>
    public async Task HandleIncomingAsync(Stream stream, string transport, string remote, bool allowPairing)
    {
        try
        {
            var mode = await WithTimeout(stream, TimeSpan.FromSeconds(15), async ct =>
            {
                var m = new byte[1];
                await stream.ReadExactlyAsync(m, ct);
                return m[0];
            });
            var first = await WithTimeout(stream, TimeSpan.FromSeconds(15), ct => Protocol.ReadFrameAsync(stream, ct));

            if (mode == Protocol.ModePair)
            {
                if (allowPairing) await HandlePairingAsync(stream, first);
                return;
            }
            var key = Key;
            if (mode != Protocol.ModeConnect || !IsHello(key, first)) return;
            await Protocol.WriteFrameAsync(stream, Protocol.Seal(key, Protocol.TypeHello, 0, Protocol.HelloMagic));
            await RunSessionAsync(stream, transport, remote, key);
        }
        catch (Exception e)
        {
            Log.Write($"{transport} {remote}: {e.GetType().Name}");
        }
        finally
        {
            try { stream.Dispose(); } catch { }
        }
    }

    /// <summary>We connected to a phone (Wi-Fi). Returns false if it is not a ClipSync phone with our key.</summary>
    public async Task<bool> StartOutgoingAsync(Stream stream, string transport, string remote)
    {
        var key = Key;
        try
        {
            await WithTimeout(stream, TimeSpan.FromSeconds(5), async ct =>
            {
                await stream.WriteAsync(new[] { Protocol.ModeConnect }, ct);
                await Protocol.WriteFrameAsync(stream, Protocol.Seal(key, Protocol.TypeHello, 0, Protocol.HelloMagic), ct);
                return 0;
            });
            var reply = await WithTimeout(stream, TimeSpan.FromSeconds(5), ct => Protocol.ReadFrameAsync(stream, ct));
            if (!IsHello(key, reply)) throw new CryptographicException("not a hello");
        }
        catch
        {
            try { stream.Dispose(); } catch { }
            return false;
        }
        _ = Task.Run(async () =>
        {
            try { await RunSessionAsync(stream, transport, remote, key); }
            catch (Exception e) { Log.Write($"{transport} {remote}: {e.GetType().Name}"); }
            finally { try { stream.Dispose(); } catch { } }
        });
        return true;
    }

    /// <summary>After the handshake: push clipboard to the phone, read its pings and address info.</summary>
    async Task RunSessionAsync(Stream stream, string transport, string remote, byte[] key)
    {
        var client = new Client(stream, transport, remote);
        (byte type, long id, byte[] payload)? latest;
        lock (_lock) { _clients.Add(client); latest = _latest; }
        ClientsChanged?.Invoke();
        try
        {
            if (latest is { } l) await client.SendAsync(Protocol.Seal(key, l.type, l.id, l.payload));
            while (true)
            {
                // The phone pings every 30 s; silence means the connection is dead.
                var body = await WithTimeout(stream, TimeSpan.FromSeconds(100), ct => Protocol.ReadFrameAsync(stream, ct));
                var (type, _, payload) = Protocol.Open(Key, body);
                if (type == Protocol.TypeInfo) PhoneStore.Update(System.Text.Encoding.UTF8.GetString(payload));
            }
        }
        finally
        {
            lock (_lock) _clients.Remove(client);
            client.Close();
            ClientsChanged?.Invoke();
        }
    }

    async Task HandlePairingAsync(Stream stream, byte[] nameBytes)
    {
        var name = System.Text.Encoding.UTF8.GetString(nameBytes.AsSpan(0, Math.Min(nameBytes.Length, 100)));
        if (!await ConfirmPairing(name)) return;
        // Sent over the Bluetooth link, which is encrypted and authenticated by the OS pairing.
        await Protocol.WriteFrameAsync(stream, Key);
        // Give the phone time to read before we close.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await stream.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, cts.Token); } catch { }
    }
}
