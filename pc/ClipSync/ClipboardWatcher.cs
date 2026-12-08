using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ClipSync;

/// <summary>Hidden window that receives WM_CLIPBOARDUPDATE and reads text or images (on the UI/STA thread).</summary>
public sealed class ClipboardWatcher : NativeWindow, IDisposable
{
    const int WM_CLIPBOARDUPDATE = 0x031D;
    const int MaxBytes = 20 * 1024 * 1024;

    [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    readonly Action<byte, byte[]> _onContent;
    byte[]? _lastHash;

    public ClipboardWatcher(Action<byte, byte[]> onContent)
    {
        _onContent = onContent;
        CreateHandle(new CreateParams());
        AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) OnUpdate();
        base.WndProc(ref m);
    }

    void OnUpdate()
    {
        (byte type, byte[] data)? content = null;
        for (int attempt = 0; attempt < 5 && content == null; attempt++)
        {
            try { content = Read(); break; }
            catch (ExternalException) { Thread.Sleep(50); } // clipboard busy
            catch (Exception e)
            {
                // Odd formats from some apps must never take the app down.
                Log.Write("Clipboard read failed: " + e.Message);
                return;
            }
        }
        if (content is not { } c || c.data.Length == 0 || c.data.Length > MaxBytes) return;

        var hash = SHA256.HashData(c.data);
        if (_lastHash != null && hash.AsSpan().SequenceEqual(_lastHash)) return;
        _lastHash = hash;
        _onContent(c.type, c.data);
    }

    static (byte, byte[])? Read()
    {
        var data = Clipboard.GetDataObject();
        if (data == null) return null;

        // Respect password managers and "don't sync" hints
        if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return null;
        if (data.GetData("CanUploadToCloudClipboard") is MemoryStream up && up.Length >= 4 && BitConverter.ToInt32(up.ToArray(), 0) == 0) return null;

        if (data.GetData("PNG") is MemoryStream png && png.Length > 0)
            return (Protocol.TypePng, png.ToArray());

        if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
        {
            using (img)
            using (var ms = new MemoryStream())
            {
                img.Save(ms, ImageFormat.Png);
                return (Protocol.TypePng, ms.ToArray());
            }
        }

        if (Clipboard.ContainsText())
            return (Protocol.TypeText, Encoding.UTF8.GetBytes(Clipboard.GetText()));

        return null;
    }

    public void Dispose()
    {
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}
