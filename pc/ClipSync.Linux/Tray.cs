using Tmds.DBus.Protocol;

namespace ClipSync;

/// <summary>A menu entry. A null label is a separator, a null action a disabled line, Checked non-null a checkbox.</summary>
public sealed record MenuEntry(string? Label, Action? Click = null, bool? Checked = null);

/// <summary>
/// Tray icon in Plasma's system tray (StatusNotifierItem), with its menu (com.canonical.dbusmenu) drawn by Plasma.
/// </summary>
public sealed class Tray(DBusConnection session)
{
    const string Watcher = "org.kde.StatusNotifierWatcher";
    const string ItemPath = "/StatusNotifierItem", ItemInterface = "org.kde.StatusNotifierItem";
    const string MenuPath = "/MenuBar", MenuInterface = "com.canonical.dbusmenu";

    readonly object _lock = new();
    MenuEntry[] _entries = [];
    uint _color, _revision = 1;
    string _tooltip = "";

    /// <summary>Shows the icon, and again every time Plasma's tray restarts.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        session.AddMethodHandlers([new ItemHandler(this), new MenuHandler(this)]);
        using var watcher = await session.WatchNameOwnerAsync(Watcher);
        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(30);
            var changed = CancellationToken.None;
            try
            {
                var owner = await watcher.WaitForOwnerAsync(ct);
                changed = watcher.GetOwnerChangedCancellationToken(owner);
                await RegisterAsync();
                wait = Timeout.InfiniteTimeSpan;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Write("Tray icon: " + e.Message); }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, changed);
            try { await Task.Delay(wait, either.Token); } catch (OperationCanceledException) { }
        }
    }

    Task RegisterAsync()
    {
        using var w = session.GetMessageWriter();
        w.WriteMethodCallHeader(Watcher, "/StatusNotifierWatcher", Watcher, "RegisterStatusNotifierItem", "s");
        w.WriteString(session.UniqueName!);
        return session.CallMethodAsync(w.CreateMessage());
    }

    public void Update(uint color, string tooltip, MenuEntry[] entries)
    {
        lock (_lock)
        {
            _color = color; _tooltip = tooltip; _entries = entries;
            _revision++;
            Signal(ItemPath, ItemInterface, "NewIcon");
            Signal(ItemPath, ItemInterface, "NewToolTip");
            using var w = session.GetMessageWriter();
            w.WriteSignalHeader(null, MenuPath, MenuInterface, "LayoutUpdated", "ui");
            w.WriteUInt32(_revision);
            w.WriteInt32(0);
            session.TrySendMessage(w.CreateMessage());
        }
    }

    void Signal(string path, string iface, string member)
    {
        using var w = session.GetMessageWriter();
        w.WriteSignalHeader(null, path, iface, member);
        session.TrySendMessage(w.CreateMessage());
    }

    // ---------------------------------------------------------------- icon

    Dictionary<string, VariantValue> ItemProperties()
    {
        lock (_lock)
        {
            var none = new Array<Struct<int, int, Array<byte>>>();
            var icon = new Array<Struct<int, int, Array<byte>>> { Icon(_color, 1), Icon(_color, 2) };
            return new()
            {
                ["Category"] = "ApplicationStatus",
                ["Id"] = "ClipSync",
                ["Title"] = "ClipSync",
                ["Status"] = "Active",
                ["WindowId"] = 0,
                ["IconName"] = "",
                ["IconThemePath"] = "",
                ["IconPixmap"] = icon.AsVariantValue(),
                ["OverlayIconName"] = "",
                ["OverlayIconPixmap"] = none.AsVariantValue(),
                ["AttentionIconName"] = "",
                ["AttentionIconPixmap"] = none.AsVariantValue(),
                ["AttentionMovieName"] = "",
                ["ToolTip"] = Struct.Create("", none, "ClipSync", _tooltip).AsVariantValue(),
                ["ItemIsMenu"] = true, // a left click opens the menu too
                ["Menu"] = new ObjectPath(MenuPath),
            };
        }
    }

    /// <summary>The same clipboard drawing as on Windows, 32x32 times scale, as ARGB in network byte order.</summary>
    static Struct<int, int, Array<byte>> Icon(uint argb, int scale)
    {
        const uint white = 0xFFFFFFFF, dimGray = 0xFF696969;
        int size = 32 * scale;
        var pixels = new byte[size * size * 4];
        void Fill(uint c, int x, int y, int width, int height)
        {
            for (int j = y * scale; j < (y + height) * scale; j++)
                for (int i = x * scale; i < (x + width) * scale; i++)
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pixels.AsSpan((j * size + i) * 4), c);
        }
        Fill(argb, 7, 4, 18, 25);
        Fill(white, 10, 10, 12, 2);
        Fill(white, 10, 15, 12, 2);
        Fill(white, 10, 20, 8, 2);
        Fill(dimGray, 11, 1, 10, 5);
        return Struct.Create(size, size, new Array<byte>(pixels));
    }

    sealed class ItemHandler(Tray tray) : IPathMethodHandler
    {
        public string Path => ItemPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsPropertiesInterfaceRequest) ReplyProperties(context, tray.ItemProperties());
            else if (context.Request.InterfaceAsString == ItemInterface) // Activate, Scroll…: the menu is all we have
            {
                using var w = context.CreateReplyWriter("");
                context.Reply(w.CreateMessage());
            }
            return default;
        }
    }

    // ---------------------------------------------------------------- menu (entry ids are positions, from 1)

    static Dictionary<string, VariantValue> EntryProperties(MenuEntry e)
    {
        if (e.Label == null) return new() { ["type"] = "separator" };
        var p = new Dictionary<string, VariantValue>
        {
            ["label"] = e.Label.Replace("_", "__"), // a single underscore marks the shortcut letter
            ["enabled"] = e.Click != null,
        };
        if (e.Checked is { } on)
        {
            p["toggle-type"] = "checkmark";
            p["toggle-state"] = on ? 1 : 0;
        }
        return p;
    }

    void Click(int id, string eventId)
    {
        if (eventId != "clicked") return;
        Action? action;
        lock (_lock) action = id >= 1 && id <= _entries.Length ? _entries[id - 1].Click : null;
        if (action != null)
            Task.Run(() => { try { action(); } catch (Exception e) { Log.Write("Menu error: " + e); } });
    }

    sealed class MenuHandler(Tray tray) : IPathMethodHandler
    {
        public string Path => MenuPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsPropertiesInterfaceRequest)
            {
                ReplyProperties(context, new()
                {
                    ["Version"] = 3u, ["TextDirection"] = "ltr", ["Status"] = "normal",
                    ["IconThemePath"] = new Array<string>().AsVariantValue(),
                });
                return default;
            }
            if (context.Request.InterfaceAsString != MenuInterface) return default;
            var reader = context.Request.GetBodyReader();
            MenuEntry[] entries;
            uint revision;
            lock (tray._lock) { entries = tray._entries; revision = tray._revision; }

            switch (context.Request.MemberAsString)
            {
                case "GetLayout":
                {
                    int parent = reader.ReadInt32(), depth = reader.ReadInt32();
                    var isEntry = parent >= 1 && parent <= entries.Length;
                    using var w = context.CreateReplyWriter("u(ia{sv}av)");
                    w.WriteUInt32(revision);
                    w.WriteStructureStart();
                    w.WriteInt32(parent);
                    w.WriteDictionary(isEntry ? EntryProperties(entries[parent - 1]) : new() { ["children-display"] = "submenu" });
                    w.WriteArray(isEntry || depth == 0 ? [] : entries.Select((e, i) => Struct.Create(
                        i + 1, new Dict<string, VariantValue>(EntryProperties(e)), new Array<VariantValue>()).AsVariantValue()).ToArray());
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "GetGroupProperties":
                {
                    var ids = reader.ReadArrayOfInt32();
                    if (ids.Length == 0) ids = [.. Enumerable.Range(1, entries.Length)];
                    using var w = context.CreateReplyWriter("a(ia{sv})");
                    var array = w.WriteArrayStart(DBusType.Struct);
                    foreach (var id in ids.Where(id => id >= 1 && id <= entries.Length))
                    {
                        w.WriteStructureStart();
                        w.WriteInt32(id);
                        w.WriteDictionary(EntryProperties(entries[id - 1]));
                    }
                    w.WriteArrayEnd(array);
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "GetProperty":
                {
                    int id = reader.ReadInt32();
                    var name = reader.ReadString();
                    if (id < 1 || id > entries.Length || !EntryProperties(entries[id - 1]).TryGetValue(name, out var value))
                    {
                        context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "No such property");
                        break;
                    }
                    using var w = context.CreateReplyWriter("v");
                    w.WriteVariant(value);
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "Event":
                {
                    tray.Click(reader.ReadInt32(), reader.ReadString());
                    using var w = context.CreateReplyWriter("");
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "EventGroup":
                {
                    var end = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(end))
                    {
                        reader.AlignStruct();
                        tray.Click(reader.ReadInt32(), reader.ReadString());
                        reader.ReadVariantValue();
                        reader.ReadUInt32();
                    }
                    using var w = context.CreateReplyWriter("ai");
                    w.WriteArray(Array.Empty<int>());
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "AboutToShow":
                {
                    using var w = context.CreateReplyWriter("b");
                    w.WriteBool(false);
                    context.Reply(w.CreateMessage());
                    break;
                }
                case "AboutToShowGroup":
                {
                    using var w = context.CreateReplyWriter("aiai");
                    w.WriteArray(Array.Empty<int>());
                    w.WriteArray(Array.Empty<int>());
                    context.Reply(w.CreateMessage());
                    break;
                }
            }
            return default;
        }
    }

    static void ReplyProperties(MethodContext context, Dictionary<string, VariantValue> properties)
    {
        var reader = context.Request.GetBodyReader();
        reader.ReadString(); // interface
        switch (context.Request.MemberAsString)
        {
            case "GetAll":
            {
                using var w = context.CreateReplyWriter("a{sv}");
                w.WriteDictionary(properties);
                context.Reply(w.CreateMessage());
                break;
            }
            case "Get" when properties.TryGetValue(reader.ReadString(), out var value):
            {
                using var w = context.CreateReplyWriter("v");
                w.WriteVariant(value);
                context.Reply(w.CreateMessage());
                break;
            }
            default:
                context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "No such property");
                break;
        }
    }
}
