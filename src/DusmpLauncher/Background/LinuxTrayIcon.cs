using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DusmpLauncher.Background;

/// <summary>
/// StatusNotifierItem through libayatana-appindicator (or the older libappindicator),
/// which is what GNOME's AppIndicator extension and KDE's tray both read.
/// </summary>
internal sealed unsafe class LinuxTrayIcon : ITrayIcon
{
    private const string Gtk = "libgtk-3.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Indicator = "dusmp-appindicator";

    private static readonly string[] IndicatorLibraries = { "libayatana-appindicator3.so.1", "libappindicator3.so.1" };
    private static LinuxTrayIcon? _active;

    private readonly string _iconDirectory;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly List<TrayItem> _items = new();
    private readonly Dictionary<string, IntPtr> _widgets = new(StringComparer.Ordinal);
    private IntPtr _indicator;

    public bool Visible { get; }

    public LinuxTrayIcon(string iconDirectory)
    {
        _iconDirectory = iconDirectory;
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), Resolve);
        if (gtk_init_check(IntPtr.Zero, IntPtr.Zero) == 0) throw new InvalidOperationException("no graphical session");
        _indicator = app_indicator_new("dusmp-launcher", "dusmp-normal", 0);
        if (_indicator == IntPtr.Zero) throw new InvalidOperationException("appindicator refused the icon");
        app_indicator_set_icon_theme_path(_indicator, iconDirectory);
        app_indicator_set_title(_indicator, "DUSMP Launcher");
        app_indicator_set_status(_indicator, 1);
        _active = this;
        Visible = HasStatusNotifierHost();
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Indicator) return IntPtr.Zero;
        foreach (var library in IndicatorLibraries)
            if (NativeLibrary.TryLoad(library, out var handle)) return handle;
        throw new DllNotFoundException("no appindicator library is installed");
    }

    // The library accepts an icon even when nothing is there to display it.
    private static bool HasStatusNotifierHost()
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("gdbus") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher" }) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return output.Contains("true", StringComparison.Ordinal);
        }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    public void SetMenu(IReadOnlyList<TrayItem> items) => Post(() =>
    {
        var menu = gtk_menu_new();
        _items.Clear();
        _widgets.Clear();
        foreach (var item in items)
        {
            if (item.SeparatorBefore) gtk_menu_shell_append(menu, gtk_separator_menu_item_new());
            var widget = gtk_menu_item_new_with_label(item.Label);
            _items.Add(item);
            _widgets[item.Id] = widget;
            if (item.Activate is null) gtk_widget_set_sensitive(widget, 0);
            else g_signal_connect_data(widget, "activate", &OnActivate, _items.Count - 1, IntPtr.Zero, 0);
            gtk_menu_shell_append(menu, widget);
        }
        gtk_widget_show_all(menu);
        app_indicator_set_menu(_indicator, menu);
    });

    public void SetLabel(string id, string label) => Post(() =>
    {
        if (_widgets.TryGetValue(id, out var widget)) gtk_menu_item_set_label(widget, label);
    });

    public void SetState(TrayState state, string tooltip) => Post(() =>
        app_indicator_set_icon_full(_indicator, IconName(state), tooltip));

    public void Notify(string title, string body, bool isError) =>
        DesktopNotifier.Show(title, body, Path.Combine(_iconDirectory, (isError ? "dusmp-error" : "dusmp-normal") + ".png"));

    public void Run() => gtk_main();

    public void Quit() => Post(gtk_main_quit);

    public void Dispose() => _active = null;

    private static string IconName(TrayState state) => state switch
    {
        TrayState.Updating => "dusmp-updating",
        TrayState.Error => "dusmp-error",
        _ => "dusmp-normal",
    };

    private void Post(Action action)
    {
        _queue.Enqueue(action);
        g_idle_add(&OnIdle, IntPtr.Zero);
    }

    [UnmanagedCallersOnly]
    private static int OnIdle(IntPtr data)
    {
        if (_active is { } tray && tray._queue.TryDequeue(out var action)) action();
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnActivate(IntPtr widget, IntPtr index)
    {
        if (_active is { } tray && (int)index < tray._items.Count && tray._items[(int)index].Activate is { } activate)
            Task.Run(activate);
    }

    [DllImport(Gtk)] private static extern int gtk_init_check(IntPtr argc, IntPtr argv);
    [DllImport(Gtk)] private static extern void gtk_main();
    [DllImport(Gtk)] private static extern void gtk_main_quit();
    [DllImport(Gtk)] private static extern IntPtr gtk_menu_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_separator_menu_item_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_menu_item_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk)] private static extern void gtk_menu_item_set_label(IntPtr item, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk)] private static extern void gtk_menu_shell_append(IntPtr menu, IntPtr item);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, int sensitive);
    [DllImport(GLib)] private static extern uint g_idle_add(delegate* unmanaged<IntPtr, int> function, IntPtr data);
    [DllImport(GObject)] private static extern ulong g_signal_connect_data(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal,
        delegate* unmanaged<IntPtr, IntPtr, void> handler, IntPtr data, IntPtr destroy, int flags);
    [DllImport(Indicator)] private static extern IntPtr app_indicator_new([MarshalAs(UnmanagedType.LPUTF8Str)] string id, [MarshalAs(UnmanagedType.LPUTF8Str)] string icon, int category);
    [DllImport(Indicator)] private static extern void app_indicator_set_status(IntPtr indicator, int status);
    [DllImport(Indicator)] private static extern void app_indicator_set_menu(IntPtr indicator, IntPtr menu);
    [DllImport(Indicator)] private static extern void app_indicator_set_title(IntPtr indicator, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Indicator)] private static extern void app_indicator_set_icon_theme_path(IntPtr indicator, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Indicator)] private static extern void app_indicator_set_icon_full(IntPtr indicator, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string description);
}
