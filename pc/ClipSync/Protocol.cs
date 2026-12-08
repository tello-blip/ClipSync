using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ClipSync;

/// <summary>
/// Wire format (same on TCP and Bluetooth):
///   frame: [uint32 BE length][body]
///   encrypted body: [nonce 12][ciphertext][tag 16]  (AES-256-GCM)
///   plaintext: [type 1][id int64 BE][payload]
///
/// Connection start, initiator (I) and responder (R):
///   I → R: mode byte ('C' session, 'P' Bluetooth pairing)
///   'C':  I → R: frame nI (16 random bytes)      R → I: frame nR (16 random bytes)
///         session key = HMAC-SHA256(shared key, "clipsync-session-v2" | nI | nR)
///         I → R: sealed HELLO "CLIPSYNC2I"        R → I: sealed HELLO "CLIPSYNC2R"
///         every following frame is sealed with the session key.
///   Fresh nonces on both sides make every session key unique, so recorded traffic cannot be replayed.
/// </summary>
public static class Protocol
{
    public const int TcpPort = 8765;
    public static readonly Guid ServiceUuid = Guid.Parse("6f1c2b9e-4d3a-4f8e-9a51-c3d2e7b8a041");
    public const int MaxFrame = 32 * 1024 * 1024;
    /// <summary>Limit for frames read before the peer has proven it knows the key.</summary>
    public const int MaxHandshakeFrame = 1024;
    public const int NonceLength = 16;

    public const byte ModeConnect = (byte)'C';
    public const byte ModePair = (byte)'P';

    public const byte TypeText = 1;
    public const byte TypePng = 2;
    public const byte TypeHello = 16;
    public const byte TypeInfo = 17;
    public const byte TypePing = 18;

    public static readonly byte[] HelloMagic = Encoding.ASCII.GetBytes("CLIPSYNC2");

    public static byte[] HelloPayload(bool initiator) => [.. HelloMagic, (byte)(initiator ? 'I' : 'R')];

    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceLength);

    public static byte[] SessionKey(byte[] key, byte[] nI, byte[] nR) =>
        HMACSHA256.HashData(key, (byte[])[.. Encoding.ASCII.GetBytes("clipsync-session-v2"), .. nI, .. nR]);

    public static async Task WriteFrameAsync(Stream s, byte[] body, CancellationToken ct = default)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        await s.WriteAsync(header, ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<byte[]> ReadFrameAsync(Stream s, CancellationToken ct = default, int maxLength = MaxFrame)
    {
        var header = new byte[4];
        await s.ReadExactlyAsync(header, ct);
        var len = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (len > maxLength) throw new IOException("frame too large");
        var body = new byte[len];
        await s.ReadExactlyAsync(body, ct);
        return body;
    }

    public static byte[] Seal(byte[] key, byte type, long id, ReadOnlySpan<byte> payload)
    {
        var plain = new byte[9 + payload.Length];
        plain[0] = type;
        BinaryPrimitives.WriteInt64BigEndian(plain.AsSpan(1), id);
        payload.CopyTo(plain.AsSpan(9));

        var body = new byte[12 + plain.Length + 16];
        var nonce = body.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plain, body.AsSpan(12, plain.Length), body.AsSpan(12 + plain.Length, 16));
        return body;
    }

    /// <summary>Throws CryptographicException if the key is wrong or data was tampered with.</summary>
    public static (byte type, long id, byte[] payload) Open(byte[] key, byte[] body)
    {
        if (body.Length < 12 + 16 + 9) throw new CryptographicException("frame too short");
        var plainLen = body.Length - 12 - 16;
        var plain = new byte[plainLen];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(body.AsSpan(0, 12), body.AsSpan(12, plainLen), body.AsSpan(12 + plainLen, 16), plain);
        return (plain[0], BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(1)), plain[9..]);
    }
}
