namespace ClipSync;

/// <summary>Small log in %APPDATA%\ClipSync\log.txt (Linux: ~/.config/ClipSync/log.txt), useful when something does not connect.</summary>
public static class Log
{
    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipSync", "log.txt");
    static readonly object Lock = new();

    public static void Write(string msg)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
                if (File.Exists(File_) && new FileInfo(File_).Length > 512 * 1024) File.Delete(File_);
                File.AppendAllText(File_, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
