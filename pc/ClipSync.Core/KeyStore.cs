using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ClipSync;

/// <summary>How the key is protected on disk: each operating system has its own way.</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] key);
    /// <summary>Throws CryptographicException if the stored data is not usable.</summary>
    byte[] Unprotect(byte[] stored);
}

/// <summary>The shared AES-256 key, stored in %APPDATA%\ClipSync\key (Linux: ~/.config/ClipSync/key).</summary>
public static class KeyStore
{
    /// <summary>Set once by the desktop app at startup, before the key is used.</summary>
    public static IKeyProtector? Protector { get; set; }
    static IKeyProtector Active => Protector ?? throw new InvalidOperationException("KeyStore.Protector not set");

    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipSync");
    static readonly string KeyFile = Path.Combine(Dir, "key");

    public static byte[] LoadOrCreate()
    {
        if (File.Exists(KeyFile))
        {
            try { return Active.Unprotect(File.ReadAllBytes(KeyFile)); }
            catch (CryptographicException) { /* corrupted: regenerate */ }
        }
        return Regenerate();
    }

    public static byte[] Regenerate()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Dir);
        WritePrivate(KeyFile, Active.Protect(key));
        return key;
    }

    /// <summary>On Linux the file is created readable by its owner only, so the key is never exposed, not even briefly.</summary>
    static void WritePrivate(string path, byte[] data)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(path); // the mode below only applies to new files
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var file = new FileStream(path, options);
        file.Write(data);
    }

    const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Key as base32, in groups of 4 characters, for manual pairing.</summary>
    public static string ToCode(byte[] key)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in key)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        var s = sb.ToString();
        return string.Join("-", Enumerable.Range(0, (s.Length + 3) / 4).Select(i => s.Substring(i * 4, Math.Min(4, s.Length - i * 4))));
    }

    /// <summary>Every host address of the local IPv4 subnets (only /22 to /30, to keep scans small), except our own.</summary>
    public static IEnumerable<IPAddress> SubnetHosts()
    {
        var seen = new HashSet<uint>();
        var own = new HashSet<uint>();
        var nets = new List<(uint net, int prefix)>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var a in n.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.Address.ToString().StartsWith("169.254.")) continue;
                var ip = ToUInt(a.Address);
                own.Add(ip);
                if (a.PrefixLength is >= 22 and <= 30)
                {
                    var mask = uint.MaxValue << (32 - a.PrefixLength);
                    nets.Add((ip & mask, a.PrefixLength));
                }
            }
        }
        foreach (var (net, prefix) in nets)
        {
            var size = 1u << (32 - prefix);
            for (uint i = 1; i < size - 1; i++)
            {
                var host = net + i;
                if (!own.Contains(host) && seen.Add(host)) yield return FromUInt(host);
            }
        }
    }

    static uint ToUInt(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}

/// <summary>Wi-Fi addresses of paired phones, as they reported them. Stored in %APPDATA%\ClipSync\phones.txt.</summary>
public static class PhoneStore
{
    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipSync", "phones.txt");
    static readonly object Lock = new();

    public static List<IPEndPoint> Load()
    {
        lock (Lock)
        {
            if (!File.Exists(File_)) return [];
            return File.ReadAllLines(File_).Select(l => IPEndPoint.TryParse(l.Trim(), out var ep) ? ep : null)
                .OfType<IPEndPoint>().ToList();
        }
    }

    /// <summary>IPv4 addresses from a phone's "port|ip1,ip2" info.</summary>
    public static string[] ParseIps(string info)
    {
        var parts = info.Split('|');
        if (parts.Length < 2) return [];
        return parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Where(ip => IPAddress.TryParse(ip, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
            .Take(8).ToArray();
    }

    /// <summary>Applies the "port|ip1,ip2" info a phone sends after connecting.</summary>
    public static void Update(string info)
    {
        var parts = info.Split('|');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var port) || port is < 1 or > 65535) return;
        var eps = ParseIps(info).Select(ip => new IPEndPoint(IPAddress.Parse(ip), port));
        foreach (var ep in eps.Reverse()) Remember(ep, poke: false);
        WifiConnector.Poke();
    }

    /// <summary>Puts the address first in the list (max 10 entries).</summary>
    public static void Remember(IPEndPoint ep, bool poke = false)
    {
        lock (Lock)
        {
            var list = Load();
            if (list.Count > 0 && list[0].Equals(ep)) return;
            list.RemoveAll(e => e.Equals(ep));
            list.Insert(0, ep);
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllLines(File_, list.Take(10).Select(e => e.ToString()));
        }
        if (poke) WifiConnector.Poke();
    }
}
