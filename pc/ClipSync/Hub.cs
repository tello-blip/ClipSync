using System.Security.Cryptography;
using System.Text;

namespace ClipSync;

/// <summary>
/// Keeps track of connected phones and pushes clipboard content to all of them.
/// Bluetooth: the phone connects to the PC (incoming). Wi-Fi: the PC connects to the phone (outgoing only,
/// so no port has to be opened in the Windows firewall).
/// </summary>
public sealed class Hub
{
    sealed class Client(Stream stream, string transport, string remote, byte[] sessionKey)
    {
        public readonly Stream Stream = stream;
        public readonly string Transport = transport;
        public readonly string Remote = remote;
        public readonly byte[] SessionKey = sessionKey;
        /// <summary>Wi-Fi addresses the phone reported, so we do not open a second connection to it.</summary>
        public volatile string[] PhoneIps = [];
        readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task SendAsync(byte type, long id, byte[] payload)
        {
            await _writeLock.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                using var reg = timeout.Token.Register(Close);
                await Protocol.WriteFrameAsync(Stream, Protocol.Seal(SessionKey, type, id, payload), timeout.Token);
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
    long _lastId;
    int _pairingInProgress;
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

    /// <summary>True if a Wi-Fi session already reaches the phone that owns this address.</summary>
    public bool HasWifiClientFor(string ip)
    {
        lock (_lock) return _clients.Any(c => c.Transport == "Wi-Fi" && (c.Remote == ip || c.PhoneIps.Contains(ip)));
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
        long id;
        lock (_lock)
        {
            // Strictly increasing, even if two copies happen in the same millisecond.
            id = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastId + 1);
            _lastId = id;
            _latest = (type, id, payload);
        }
        Broadcast(type, id, payload);
    }

    void Broadcast(byte type, long id, byte[] payload)
    {
        Client[] targets;
        lock (_lock) targets = [.. _clients];
        foreach (var c in targets) _ = c.SendAsync(type, id, payload);
    }

    static async Task<T> WithTimeout<T>(Stream stream, TimeSpan timeout, Func<CancellationToken, Task<T>> op)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var reg = cts.Token.Register(() => { try { stream.Dispose(); } catch { } });
        return await op(cts.Token);
    }

    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    static Task<byte[]> ReadSmallFrame(Stream stream) =>
        WithTimeout(stream, HandshakeTimeout, ct => Protocol.ReadFrameAsync(stream, ct, Protocol.MaxHandshakeFrame));

    static void CheckHello(byte[] sessionKey, byte[] body, bool fromInitiator)
    {
        var (type, _, payload) = Protocol.Open(sessionKey, body);
        if (type != Protocol.TypeHello || !payload.AsSpan().SequenceEqual(Protocol.HelloPayload(fromInitiator)))
            throw new CryptographicException("bad hello");
    }

    /// <summary>A phone connected to us (Bluetooth): pairing request or encrypted session.</summary>
    public async Task HandleIncomingAsync(Stream stream, string transport, string remote, bool allowPairing)
    {
        try
        {
            var mode = await WithTimeout(stream, HandshakeTimeout, async ct =>
            {
                var m = new byte[1];
                await stream.ReadExactlyAsync(m, ct);
                return m[0];
            });

            if (mode == Protocol.ModePair)
            {
                var name = await ReadSmallFrame(stream);
                if (allowPairing) await HandlePairingAsync(stream, name);
                return;
            }
            if (mode != Protocol.ModeConnect) return;

            var nI = await ReadSmallFrame(stream);
            if (nI.Length != Protocol.NonceLength) return;
            var nR = Protocol.NewNonce();
            await Protocol.WriteFrameAsync(stream, nR);
            var sk = Protocol.SessionKey(Key, nI, nR);
            CheckHello(sk, await ReadSmallFrame(stream), fromInitiator: true);
            await Protocol.WriteFrameAsync(stream, Protocol.Seal(sk, Protocol.TypeHello, 0, Protocol.HelloPayload(false)));
            await RunSessionAsync(stream, transport, remote, sk);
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
        byte[] sk;
        try
        {
            var nI = Protocol.NewNonce();
            await WithTimeout(stream, HandshakeTimeout, async ct =>
            {
                await stream.WriteAsync(new[] { Protocol.ModeConnect }, ct);
                await Protocol.WriteFrameAsync(stream, nI, ct);
                return 0;
            });
            var nR = await ReadSmallFrame(stream);
            if (nR.Length != Protocol.NonceLength) throw new CryptographicException("bad nonce");
            sk = Protocol.SessionKey(Key, nI, nR);
            await WithTimeout(stream, HandshakeTimeout, async ct =>
            {
                await Protocol.WriteFrameAsync(stream, Protocol.Seal(sk, Protocol.TypeHello, 0, Protocol.HelloPayload(true)), ct);
                return 0;
            });
            CheckHello(sk, await ReadSmallFrame(stream), fromInitiator: false);
        }
        catch
        {
            try { stream.Dispose(); } catch { }
            return false;
        }
        _ = Task.Run(async () =>
        {
            try { await RunSessionAsync(stream, transport, remote, sk); }
            catch (Exception e) { Log.Write($"{transport} {remote}: {e.GetType().Name}"); }
            finally { try { stream.Dispose(); } catch { } }
        });
        return true;
    }

    /// <summary>After the handshake: push clipboard to the phone, read its pings and address info.</summary>
    async Task RunSessionAsync(Stream stream, string transport, string remote, byte[] sessionKey)
    {
        var client = new Client(stream, transport, remote, sessionKey);
        (byte type, long id, byte[] payload)? latest;
        lock (_lock) { _clients.Add(client); latest = _latest; }
        ClientsChanged?.Invoke();
        try
        {
            if (latest is { } l) await client.SendAsync(l.type, l.id, l.payload);
            while (true)
            {
                // The phone pings every 30 s; silence means the connection is dead.
                var body = await WithTimeout(stream, TimeSpan.FromSeconds(100), ct => Protocol.ReadFrameAsync(stream, ct, 64 * 1024));
                var (type, _, payload) = Protocol.Open(sessionKey, body);
                if (type == Protocol.TypeInfo)
                {
                    var info = Encoding.UTF8.GetString(payload);
                    client.PhoneIps = PhoneStore.ParseIps(info);
                    PhoneStore.Update(info);
                }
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
        // One confirmation dialog at a time: a paired device cannot flood the screen with requests.
        if (Interlocked.CompareExchange(ref _pairingInProgress, 1, 0) != 0) return;
        try
        {
            var name = Encoding.UTF8.GetString(nameBytes).Trim();
            if (name.Length > 60) name = name[..60];
            if (!await ConfirmPairing(name)) return;
            // Sent over the Bluetooth link, which is encrypted and authenticated by the OS pairing.
            await Protocol.WriteFrameAsync(stream, Key);
            // Give the phone time to read before we close.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await stream.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, cts.Token); } catch { }
        }
        finally
        {
            Interlocked.Exchange(ref _pairingInProgress, 0);
        }
    }
}
