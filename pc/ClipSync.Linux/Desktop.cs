using System.Diagnostics;
using System.Security.Cryptography;

namespace ClipSync;

/// <summary>
/// Keeps the key as it is, in a file only this user can read (KeyStore creates it with mode 600), like SSH keys.
/// Unlike DPAPI, the content is not encrypted: disk encryption is what protects it if the disk is stolen.
/// </summary>
sealed class FilePermissionProtector : IKeyProtector
{
    public byte[] Protect(byte[] key) => key;
    public byte[] Unprotect(byte[] stored) => stored.Length == 32 ? stored : throw new CryptographicException("bad key file");
}

/// <summary>Dialogs in the Plasma style, through kdialog.</summary>
static class Dialogs
{
    const string Title = "ClipSync";

    public static Task<bool> ConfirmAsync(string text, string yes) =>
        RunAsync(null, "--title", Title, "--yes-label", yes, "--no-label", "Annulla", "--warningyesno", Plain(text));

    /// <summary>Shows selectable text. It goes through stdin: arguments are visible to every user of the PC.</summary>
    public static Task ShowSecretAsync(string text) =>
        RunAsync(text, "--title", Title, "--textbox", "-", "640", "320");

    /// <summary>kdialog renders HTML: a phone could otherwise put markup in its own name.</summary>
    static string Plain(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", "<br>");

    static async Task<bool> RunAsync(string? input, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("kdialog") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            if (input != null) await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
            await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (Exception e)
        {
            Log.Write("Cannot run kdialog: " + e.Message);
            return false;
        }
    }
}

/// <summary>Start at login: a .desktop file in ~/.config/autostart.</summary>
static class Autostart
{
    static readonly string File_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "clipsync.desktop");

    public static bool Enabled => File.Exists(File_);

    public static void Set(bool on)
    {
        if (!on) { File.Delete(File_); return; }
        // Escaping rules for Exec, from the Desktop Entry specification (backslashes are unescaped twice).
        var exe = Environment.ProcessPath!.Replace("\\", @"\\\\").Replace("\"", "\\\\\"").Replace("$", @"\\$").Replace("`", @"\\`").Replace("%", "%%");
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        File.WriteAllText(File_, $"""
            [Desktop Entry]
            Type=Application
            Name=ClipSync
            Comment=Appunti dal PC al telefono
            Exec="{exe}"
            Icon=klipper
            Terminal=false

            """);
    }
}
