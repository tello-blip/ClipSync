using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace ClipSync;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "ClipSync-single-instance", out bool first);
        if (!first) return;

        // Last line of defense: log unexpected errors and keep running instead of crashing.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Fatal error: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Background error: " + e.Exception.InnerException?.Message); e.SetObserved(); };

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
    }
}

/// <summary>Small log in %APPDATA%\ClipSync\log.txt, useful when something does not connect.</summary>
static class Log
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

sealed class TrayContext : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly Hub _hub;
    readonly NotifyIcon _tray;
    readonly ClipboardWatcher _watcher;
    BluetoothServer? _bt; // kept in a field so the listener is not garbage collected
    readonly Control _ui = new(); // used to marshal calls onto the UI thread
    readonly ToolStripMenuItem _status = new("Nessun dispositivo connesso") { Enabled = false };
    readonly ToolStripMenuItem _btStatus = new("Bluetooth: avvio…") { Enabled = false };
    readonly Icon _iconIdle = MakeIcon(Color.Gray), _iconOn = MakeIcon(Color.SeaGreen), _iconPause = MakeIcon(Color.DarkOrange);

    public TrayContext()
    {
        _ui.CreateControl();
        _hub = new Hub(KeyStore.LoadOrCreate()) { ConfirmPairing = ConfirmPairingAsync };
        _hub.ClientsChanged += () => { Log.Write("Clients: " + string.Join(", ", _hub.Describe())); _ui.BeginInvoke(UpdateStatus); };

        var pause = new ToolStripMenuItem("Pausa") { CheckOnClick = true };
        pause.CheckedChanged += (_, _) => { _hub.Paused = pause.Checked; UpdateStatus(); };
        var autostart = new ToolStripMenuItem("Avvia con Windows") { Checked = IsAutostart() };
        autostart.Click += (_, _) => { SetAutostart(!autostart.Checked); autostart.Checked = IsAutostart(); };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(_btStatus);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(pause);
        menu.Items.Add("Codice di associazione manuale…", null, (_, _) => ShowCode());
        menu.Items.Add("Nuova chiave (dissocia tutti i telefoni)…", null, (_, _) => NewKey());
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Esci", null, (_, _) => ExitThread());

        _tray = new NotifyIcon { Icon = _iconIdle, Text = "ClipSync", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowCode();

        _watcher = new ClipboardWatcher((type, data) => _hub.Publish(type, data));

        _ = Task.Run(() => WifiConnector.RunAsync(_hub)); // outgoing only: no port is opened on this PC
        _ = StartBluetoothAsync();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        UpdateStatus();
    }

    /// <summary>Starts the Bluetooth server, retrying every minute (adapter off, driver not ready after boot…).</summary>
    async Task StartBluetoothAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var bt = new BluetoothServer();
                await bt.StartAsync(_hub);
                _bt = bt;
                _btStatus.Text = "Bluetooth: pronto";
                Log.Write("Bluetooth server started");
                return;
            }
            catch (Exception e)
            {
                _btStatus.Text = "Bluetooth: non disponibile, riprovo…";
                Log.Write("Bluetooth failed: " + e.Message);
                if (attempt == 0)
                    _tray.ShowBalloonTip(5000, "ClipSync", "Bluetooth non disponibile, uso solo il Wi-Fi. Riprovo ogni minuto.", ToolTipIcon.Info);
            }
            await Task.Delay(TimeSpan.FromMinutes(1));
        }
    }

    void UpdateStatus()
    {
        var clients = _hub.Describe();
        _status.Text = clients.Length == 0 ? "Nessun dispositivo connesso" : "Connesso: " + string.Join(", ", clients);
        _tray.Icon = _hub.Paused ? _iconPause : clients.Length > 0 ? _iconOn : _iconIdle;
        var text = "ClipSync - " + (_hub.Paused ? "in pausa" : clients.Length == 0 ? "in attesa" : $"{clients.Length} connesso");
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    Task<bool> ConfirmPairingAsync(string phoneName)
    {
        var tcs = new TaskCompletionSource<bool>();
        _ui.BeginInvoke(() =>
        {
            var r = MessageBox.Show($"Associare il telefono \"{phoneName}\" a ClipSync?\n\nRiceverà tutto quello che copi su questo PC.",
                "ClipSync - associazione Bluetooth", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2, MessageBoxOptions.DefaultDesktopOnly);
            tcs.SetResult(r == DialogResult.Yes);
        });
        return tcs.Task;
    }

    void ShowCode()
    {
        var form = new Form
        {
            Text = "ClipSync - associazione manuale", StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16), TopMost = true,
        };
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        layout.Controls.Add(new Label { AutoSize = true, Text = "Consigliato: associa dal telefono via Bluetooth.\nIn alternativa inserisci questo codice nell'app Android:\nil PC troverà poi il telefono da solo sulla rete Wi-Fi." });
        layout.Controls.Add(new Label { AutoSize = true, Text = "Codice segreto:", Margin = new Padding(0, 12, 0, 0) });
        layout.Controls.Add(new TextBox { ReadOnly = true, Width = 520, Font = new Font(FontFamily.GenericMonospace, 11), Text = KeyStore.ToCode(KeyStore.LoadOrCreate()) });
        layout.Controls.Add(new Label { AutoSize = true, ForeColor = Color.DarkRed, Margin = new Padding(0, 12, 0, 0), Text = "Non condividere il codice: chi lo ha può leggere i tuoi appunti." });
        form.Controls.Add(layout);
        form.Show();
    }

    void NewKey()
    {
        if (MessageBox.Show("Generare una nuova chiave? Tutti i telefoni andranno associati di nuovo.", "ClipSync",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        _hub.SetKey(KeyStore.Regenerate());
    }

    static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("ClipSync") is string;
    }

    static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("ClipSync", $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue("ClipSync", false);
    }

    static Icon MakeIcon(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, 7, 4, 18, 25);
            g.FillRectangle(Brushes.White, 10, 10, 12, 2);
            g.FillRectangle(Brushes.White, 10, 15, 12, 2);
            g.FillRectangle(Brushes.White, 10, 20, 8, 2);
            g.FillRectangle(Brushes.DimGray, 11, 1, 10, 5);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>After sleep/hibernate, reconnect to the phone right away instead of waiting.</summary>
    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) { Log.Write("Resume from sleep"); WifiConnector.Poke(); }
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _tray.Visible = false;
        _tray.Dispose();
        _watcher.Dispose();
        base.ExitThreadCore();
    }
}
