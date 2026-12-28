using System.Net;
using System.Net.Sockets;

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
