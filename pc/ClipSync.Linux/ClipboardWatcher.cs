using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ClipSync;

/// <summary>
/// Follows the Wayland clipboard through wl-paste (package wl-clipboard), which uses the data-control protocol
/// offered by KWin: unlike ordinary windows, it can see the clipboard without having the focus.
/// </summary>
public sealed class ClipboardWatcher(Action<byte, byte[]> onContent)
{
    const int MaxBytes = 20 * 1024 * 1024;

    // Prints one line per clipboard change. If ClipSync is gone (nobody reads the line), it stops wl-paste too.
    const string WatchCommand = """trap "" PIPE; echo "$CLIPBOARD_STATE" 2>/dev/null || kill $PPID""";

    /// <summary>Set by KeePassXC, KWallet, Klipper… on content that must not be stored or shared.</summary>
    const string SecretHint = "x-kde-passwordManagerHint";

    byte[]? _lastHash;

    /// <summary>False while the clipboard cannot be read (for example wl-clipboard is not installed).</summary>
    public bool Working { get; private set; }
    public event Action? WorkingChanged;

    public async Task RunAsync(CancellationToken ct)
    {
        string? lastProblem = null; // logged once, not at every attempt
        while (!ct.IsCancellationRequested)
        {
            string problem;
            try { await WatchAsync(ct); problem = "wl-paste stopped"; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Win32Exception e) { problem = "cannot run wl-paste (package wl-clipboard): " + e.Message; }
            catch (Exception e) { problem = e.Message; }
            if (Working || problem != lastProblem) Log.Write("Clipboard: " + problem);
            lastProblem = problem;
            SetWorking(false);
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { return; }
        }
    }

    void SetWorking(bool on)
    {
        if (Working == on) return;
        Working = on;
        WorkingChanged?.Invoke();
    }

    async Task WatchAsync(CancellationToken ct)
    {
        using var p = Start("--watch", "sh", "-c", WatchCommand);
        try
        {
            // wl-paste reports the current content as soon as it starts: remember it, but do not send it.
            bool first = true;
            while (await p.StandardOutput.ReadLineAsync(ct) is { } state)
            {
                SetWorking(true);
                if (state == "data")
                {
                    try { await OnChangeAsync(publish: !first, ct); }
                    catch (Exception e) when (!ct.IsCancellationRequested) { Log.Write("Clipboard read failed: " + e.Message); }
                }
                first = false;
            }
        }
        finally
        {
            try { p.Kill(); } catch { }
        }
    }

    async Task OnChangeAsync(bool publish, CancellationToken ct)
    {
        if (await ReadAsync(ct) is not { } c || c.data.Length == 0 || c.data.Length > MaxBytes) return;
        var hash = SHA256.HashData(c.data);
        if (_lastHash != null && hash.AsSpan().SequenceEqual(_lastHash)) return;
        _lastHash = hash;
        if (publish) onContent(c.type, c.data);
    }

    static async Task<(byte type, byte[] data)?> ReadAsync(CancellationToken ct)
    {
        var types = await TypesAsync(ct);
        if (types.Contains(SecretHint)) return null;

        (byte, byte[])? content = null;
        var text = new[] { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain" }.FirstOrDefault(types.Contains);
        if (text != null)
        {
            // Text wins over images: spreadsheets offer cells as both.
            // Copied files also offer their path as text: that is not something the user wants on the phone.
            if (types.Contains("text/uri-list") && await PasteAsync("text/uri-list", ct) is { } uris
                && Encoding.UTF8.GetString(uris).StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
            if (await PasteAsync(text, ct) is { } data) content = (Protocol.TypeText, data);
        }
        else if (types.Contains("image/png") && await PasteAsync("image/png", ct) is { } png)
            content = (Protocol.TypePng, png);

        // The clipboard may have changed while we were reading: never send something that is now marked secret.
        if (content != null && (await TypesAsync(ct)).Contains(SecretHint)) return null;
        return content;
    }

    static async Task<string[]> TypesAsync(CancellationToken ct) =>
        await RunAsync(ct, "--list-types") is { } o
            ? Encoding.UTF8.GetString(o).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

    static Task<byte[]?> PasteAsync(string type, CancellationToken ct) => RunAsync(ct, "--no-newline", "--type", type);

    /// <summary>Output of wl-paste, or null if it fails, takes too long or returns more than MaxBytes.</summary>
    static async Task<byte[]?> RunAsync(CancellationToken ct, params string[] args)
    {
        using var p = Start(args);
        // The data comes from the program that owns the clipboard, which may be frozen.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var ms = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = await p.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                ms.Write(buffer, 0, n);
                if (ms.Length > MaxBytes) return null;
            }
            await p.WaitForExitAsync(timeout.Token);
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally
        {
            try { if (!p.HasExited) p.Kill(); } catch { }
        }
    }

    static Process Start(params string[] args)
    {
        var info = new ProcessStartInfo("wl-paste") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        return Process.Start(info)!;
    }
}
