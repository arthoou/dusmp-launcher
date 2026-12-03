using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DusmpLauncher.Background;

/// <summary>
/// The menu bar icon, through the Objective-C runtime: macOS has no plain C API for it, and
/// the process that owns it (the background agent) has no window toolkit to ask.
///
/// Every call into AppKit has to run on the main thread, which is the one that calls
/// <see cref="Run"/>, so changes from anywhere else are queued onto it.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacTrayIcon : ITrayIcon
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const long AccessoryPolicy = 1;          // NSApplicationActivationPolicyAccessory: no Dock icon
    private const double VariableLength = -1.0;      // NSVariableStatusItemLength
    private const double IconPoints = 18.0;

    private static MacTrayIcon? _active;
    private readonly IntPtr _app, _statusItem, _button, _target;
    private readonly IntPtr[] _images = new IntPtr[3];
    private readonly IntPtr _mainQueue;
    private readonly List<TrayItem> _items = new();
    private readonly Dictionary<string, IntPtr> _menuItems = new(StringComparer.Ordinal);

    public bool Visible { get; }

    public MacTrayIcon(string iconDirectory)
    {
        // AppKit is only mapped into a process that asks for it.
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        // The main queue is a symbol of libdispatch, which libSystem re-exports.
        _mainQueue = NativeLibrary.TryGetExport(NativeLibrary.Load(LibSystem), "_dispatch_main_q", out var queue) ? queue
            : NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/system/libdispatch.dylib"), "_dispatch_main_q");

        var pool = Send(Send(Class("NSAutoreleasePool"), Sel("alloc")), Sel("init"));
        if (pool == IntPtr.Zero) throw new InvalidOperationException("the Objective-C runtime did not answer");
        _app = Send(Class("NSApplication"), Sel("sharedApplication"));
        if (_app == IntPtr.Zero) throw new InvalidOperationException("no NSApplication");
        SendLong(_app, Sel("setActivationPolicy:"), AccessoryPolicy);

        _target = CreateTarget();
        var bar = Send(Class("NSStatusBar"), Sel("systemStatusBar"));
        _statusItem = bar == IntPtr.Zero ? IntPtr.Zero : Retain(SendDouble(bar, Sel("statusItemWithLength:"), VariableLength));
        if (_statusItem == IntPtr.Zero) throw new InvalidOperationException("the menu bar refused the icon");
        _button = Send(_statusItem, Sel("button"));
        if (_button == IntPtr.Zero) throw new InvalidOperationException("the menu bar icon has no button");

        for (var i = 0; i < _images.Length; i++)
        {
            var file = Path.Combine(iconDirectory, "dusmp-" + new[] { "normal", "updating", "error" }[i] + ".png");
            var image = Send(Send(Class("NSImage"), Sel("alloc")), Sel("initWithContentsOfFile:"), NSString(file));
            if (image != IntPtr.Zero) SendDoubles(image, Sel("setSize:"), IconPoints, IconPoints);
            _images[i] = image;
        }
        if (_images[0] != IntPtr.Zero) Send(_button, Sel("setImage:"), _images[0]);
        else Send(_button, Sel("setTitle:"), NSString("DUSMP"));
        Send(_button, Sel("setToolTip:"), NSString("DUSMP Launcher"));
        _active = this;
        Visible = true;
    }

    public void SetMenu(IReadOnlyList<TrayItem> items) => Post(() =>
    {
        var menu = Send(Send(Class("NSMenu"), Sel("alloc")), Sel("init"));
        // Status lines have no action, and must stay greyed out rather than being enabled for the player.
        SendByte(menu, Sel("setAutoenablesItems:"), 0);
        _items.Clear();
        _menuItems.Clear();
        foreach (var item in items)
        {
            if (item.SeparatorBefore) Send(menu, Sel("addItem:"), Send(Class("NSMenuItem"), Sel("separatorItem")));
            var entry = Send(Send(Class("NSMenuItem"), Sel("alloc")), Sel("initWithTitle:action:keyEquivalent:"),
                NSString(item.Label), item.Activate is null ? IntPtr.Zero : Sel("menuClicked:"), NSString(""));
            SendLong(entry, Sel("setTag:"), _items.Count);
            Send(entry, Sel("setTarget:"), _target);
            SendByte(entry, Sel("setEnabled:"), item.Activate is null ? (byte)0 : (byte)1);
            Send(menu, Sel("addItem:"), entry);
            _items.Add(item);
            _menuItems[item.Id] = entry;
        }
        Send(_statusItem, Sel("setMenu:"), menu);
    });

    public void SetLabel(string id, string label) => Post(() =>
    {
        if (_menuItems.TryGetValue(id, out var entry)) Send(entry, Sel("setTitle:"), NSString(label));
    });

    public void SetState(TrayState state, string tooltip) => Post(() =>
    {
        var image = _images[(int)state];
        if (image != IntPtr.Zero) Send(_button, Sel("setImage:"), image);
        Send(_button, Sel("setToolTip:"), NSString(tooltip));
    });

    public void Notify(string title, string body, bool isError) => DesktopNotifier.Show(title, body, null);

    public void Run() => Send(_app, Sel("run"));

    // terminate: ends the process from AppKit's own thread, which is the one thing a stopped run loop cannot refuse.
    public void Quit() => Post(() => Send(_app, Sel("terminate:"), IntPtr.Zero));

    public void Dispose() => _active = null;

    // ---- Objective-C plumbing

    [UnmanagedCallersOnly]
    private static void MenuClicked(IntPtr self, IntPtr selector, IntPtr sender)
    {
        try
        {
            if (_active is not { } tray) return;
            var index = (int)Send(sender, Sel("tag"));
            if (index >= 0 && index < tray._items.Count && tray._items[index].Activate is { } activate) Task.Run(activate);
        }
        catch (Exception ex) { Console.Error.WriteLine($"tray click failed: {ex.Message}"); }
    }

    [UnmanagedCallersOnly]
    private static void RunQueued(IntPtr context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var action = (Action)handle.Target!;
        handle.Free();
        try { action(); }
        catch (Exception ex) { Console.Error.WriteLine($"tray update failed: {ex.Message}"); }
    }

    private void Post(Action action) =>
        dispatch_async_f(_mainQueue, GCHandle.ToIntPtr(GCHandle.Alloc(action)), (IntPtr)(delegate* unmanaged<IntPtr, void>)&RunQueued);

    private static IntPtr CreateTarget()
    {
        var type = objc_allocateClassPair(Class("NSObject"), "DusmpTrayTarget", 0);
        if (type == IntPtr.Zero) throw new InvalidOperationException("could not create the menu target class");
        // v@:@ is a method with no result that takes the sender.
        if (class_addMethod(type, Sel("menuClicked:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&MenuClicked, "v@:@") == 0)
            throw new InvalidOperationException("could not add the menu action");
        objc_registerClassPair(type);
        return Retain(Send(Send(type, Sel("alloc")), Sel("init")));
    }

    private static IntPtr Class(string name)
    {
        var found = objc_getClass(name);
        return found != IntPtr.Zero ? found : throw new InvalidOperationException($"{name} is not available");
    }

    private static IntPtr Sel(string name) => sel_registerName(name);
    private static IntPtr Retain(IntPtr value) => value == IntPtr.Zero ? value : Send(value, Sel("retain"));

    private static IntPtr NSString(string value)
    {
        var bytes = Marshal.StringToCoTaskMemUTF8(value);
        try { return Send(Class("NSString"), Sel("stringWithUTF8String:"), bytes); }
        finally { Marshal.FreeCoTaskMem(bytes); }
    }

    [DllImport(ObjC)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] private static extern IntPtr objc_allocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nuint extraBytes);
    [DllImport(ObjC)] private static extern byte class_addMethod(IntPtr type, IntPtr selector, IntPtr implementation, [MarshalAs(UnmanagedType.LPUTF8Str)] string encoding);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(IntPtr type);
    [DllImport(LibSystem)] private static extern void dispatch_async_f(IntPtr queue, IntPtr context, IntPtr work);

    // objc_msgSend takes whatever the method takes, so each shape of call gets its own declaration.
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendDouble(IntPtr receiver, IntPtr selector, double a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendDoubles(IntPtr receiver, IntPtr selector, double a, double b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendLong(IntPtr receiver, IntPtr selector, long a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendByte(IntPtr receiver, IntPtr selector, byte a);
}
