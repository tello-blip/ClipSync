using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace ClipSync;

static class Program
{
    static async Task<int> Main()
    {
        // .NET ignores the configuration folder if it does not exist yet.
        Directory.CreateDirectory(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } dir
            ? dir : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"));

        FileStream instance;
        try
        {
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
            instance = new FileStream(Path.Combine(runtime, "clipsync.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            Console.Error.WriteLine("ClipSync è già in esecuzione.");
            return 1;
        }

        using (instance)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Fatal error: " + e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Background error: " + e.Exception.InnerException?.Message); e.SetObserved(); };
            KeyStore.Protector = new FilePermissionProtector();

            using var quit = new CancellationTokenSource();
            void OnSignal(PosixSignalContext c) { c.Cancel = true; quit.Cancel(); }
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
            await new App(quit).RunAsync();
            return 0;
        }
    }
}

/// <summary>Connects the shared core (Hub, Wi-Fi) to the Linux clipboard, Bluetooth and system tray.</summary>
sealed class App
{
    const uint Gray = 0xFF808080, SeaGreen = 0xFF2E8B57, DarkOrange = 0xFFFF8C00;

    readonly CancellationTokenSource _quit;
    readonly Hub _hub;
    readonly ClipboardWatcher _clipboard;
    readonly BluetoothServer _bluetooth;
    readonly object _lock = new();
    Tray? _tray;

    public App(CancellationTokenSource quit)
    {
        _quit = quit;
        _hub = new Hub(KeyStore.LoadOrCreate())
        {
            ConfirmPairing = phone => Dialogs.ConfirmAsync(
                $"Associare il telefono \"{phone}\" a ClipSync?\n\nRiceverà tutto quello che copi su questo PC.", "Associa"),
        };
        _clipboard = new ClipboardWatcher(_hub.Publish);
        _bluetooth = new BluetoothServer(_hub);
        _hub.ClientsChanged += () => { Log.Write("Clients: " + string.Join(", ", _hub.Describe())); UpdateStatus(); };
        _clipboard.WorkingChanged += UpdateStatus;
        _bluetooth.ReadyChanged += UpdateStatus;
    }

    public async Task RunAsync()
    {
        var ct = _quit.Token;
        await Task.WhenAll(
            _clipboard.RunAsync(ct),
            // The session bus ends with the desktop session: when it goes, so do we.
            KeepConnectedAsync(DBusAddress.Session, "session", RunTrayAsync, _quit.Cancel, ct),
            KeepConnectedAsync(DBusAddress.System, "system", RunSystemAsync, null, ct),
            // Outgoing only: no port is opened on this PC. It never ends by itself.
            Task.WhenAny(WifiConnector.RunAsync(_hub), Task.Delay(Timeout.Infinite, ct)));
    }

    /// <summary>Runs body on a D-Bus connection. If the connection is lost, calls onLost or else tries again.</summary>
    static async Task KeepConnectedAsync(string? address, string name, Func<DBusConnection, CancellationToken, Task> body,
        Action? onLost, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var bus = new DBusConnection(address ?? throw new InvalidOperationException("no address"));
                await bus.ConnectAsync();
                using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var running = body(bus, lost.Token);
                if (await Task.WhenAny(running, bus.DisconnectedAsync()) != running)
                {
                    lost.Cancel();
                    onLost?.Invoke();
                }
                await running;
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Log.Write($"D-Bus ({name}): {e.Message}"); }
            catch { }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { }
        }
    }

    async Task RunTrayAsync(DBusConnection session, CancellationToken ct)
    {
        var tray = new Tray(session);
        lock (_lock) _tray = tray;
        UpdateStatus();
        try { await tray.RunAsync(ct); }
        finally { lock (_lock) _tray = null; }
    }

    async Task RunSystemAsync(DBusConnection system, CancellationToken ct)
    {
        // After sleep, reconnect to the phone right away instead of waiting.
        using var sleep = await system.WatchSignalAsync("org.freedesktop.login1", "/org/freedesktop/login1",
            "org.freedesktop.login1.Manager", "PrepareForSleep",
            static (m, _) => m.GetBodyReader().ReadBool(),
            (Notification<bool> n) => { if (n.HasValue && !n.Value) { Log.Write("Resume from sleep"); WifiConnector.Poke(); } },
            ObserverFlags.None);
        await _bluetooth.RunAsync(system, ct);
    }

    void UpdateStatus()
    {
        lock (_lock)
        {
            if (_tray == null) return;
            var clients = _hub.Describe();
            var entries = new List<MenuEntry>
            {
                new(clients.Length == 0 ? "Nessun dispositivo connesso" : "Connesso: " + string.Join(", ", clients)),
                new(_bluetooth.Ready ? "Bluetooth: pronto" : "Bluetooth: non disponibile"),
            };
            if (!_clipboard.Working) entries.Add(new("Appunti non leggibili: installa wl-clipboard"));
            entries.AddRange([
                new(null),
                new("Pausa", () => { _hub.Paused = !_hub.Paused; UpdateStatus(); }, _hub.Paused),
                new("Codice di associazione manuale…", ShowCode),
                new("Nuova chiave (dissocia tutti i telefoni)…", NewKey),
                new("Avvia all'accesso", () => { Autostart.Set(!Autostart.Enabled); UpdateStatus(); }, Autostart.Enabled),
                new(null),
                new("Esci", _quit.Cancel),
            ]);
            _tray.Update(
                _hub.Paused ? DarkOrange : clients.Length > 0 ? SeaGreen : Gray,
                _hub.Paused ? "In pausa" : clients.Length == 0 ? "In attesa" : $"{clients.Length} connesso",
                [.. entries]);
        }
    }

    static void ShowCode() => _ = Dialogs.ShowSecretAsync($"""
        Consigliato: associa dal telefono via Bluetooth.
        In alternativa inserisci questo codice nell'app Android: il PC troverà poi il telefono da solo sulla rete Wi-Fi.

        {KeyStore.ToCode(KeyStore.LoadOrCreate())}

        Non condividere il codice: chi lo ha può leggere i tuoi appunti.
        """);

    async void NewKey()
    {
        if (await Dialogs.ConfirmAsync("Generare una nuova chiave? Tutti i telefoni andranno associati di nuovo.", "Genera"))
            _hub.SetKey(KeyStore.Regenerate());
    }
}
