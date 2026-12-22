using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DusmpLauncher.Installation;

/// <summary>
/// Linux only. Minecraft puts its own small icon on its window and the dock keeps
/// showing it when it cannot tie the window to a desktop entry (the window class
/// carries the game version, e.g. "Minecraft* 1.21.1"). Setting _NET_WM_ICON on
/// the game's own window makes the dock show ours whether it matches an entry or not.
/// </summary>
public static class LinuxGameWindowIcon
{
    private const string X11 = "libX11.so.6";
    private const nuint XaCardinal = 6, XaWindow = 33;
    private static readonly object Gate = new();

    private delegate int XErrorHandler(IntPtr display, IntPtr error);
    private static readonly XErrorHandler Ignore = (_, _) => 0;

    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(X11)] private static extern nuint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string name, int onlyIfExists);
    [DllImport(X11)] private static extern int XGetWindowProperty(IntPtr display, nuint window, nuint property, nint offset, nint length, int delete,
        nuint requestType, out nuint actualType, out int actualFormat, out nuint items, out nuint bytesAfter, out IntPtr data);
    [DllImport(X11)] private static extern int XChangeProperty(IntPtr display, nuint window, nuint property, nuint type, int format, int mode, nuint[] data, int count);
    [DllImport(X11)] private static extern int XFree(IntPtr data);
    [DllImport(X11)] private static extern int XSync(IntPtr display, int discard);
    [DllImport(X11)] private static extern IntPtr XSetErrorHandler(XErrorHandler? handler);

    /// <summary>Keeps the icon on every window of the game process while it starts up.</summary>
    public static void Start(Process process, string argbFile)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return;
        var pid = process.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                var icon = ReadIcon(argbFile);
                if (icon is null) return;
                // The game opens an early loading window first and the real one later,
                // so keep going for a couple of minutes rather than stopping at the first.
                for (var i = 0; i < 80; i++)
                {
                    try { if (process.HasExited) return; } catch (InvalidOperationException) { return; }
                    Apply(pid, icon);
                    await Task.Delay(i < 20 ? 1000 : 3000).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Could not set the game window icon: {ex.Message}");
            }
        });
    }

    internal static nuint[]? ReadIcon(string argbFile)
    {
        if (!File.Exists(argbFile)) return null;
        var bytes = File.ReadAllBytes(argbFile);
        if (bytes.Length < 8 || bytes.Length % 4 != 0) return null;
        var values = new nuint[bytes.Length / 4];
        for (var i = 0; i < values.Length; i++) values[i] = BitConverter.ToUInt32(bytes, i * 4);
        return values;
    }

    internal static void Apply(int pid, nuint[] icon)
    {
        lock (Gate)
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            // A window can vanish between listing and touching it; Xlib's default
            // handler would end the whole launcher over that, so ignore errors briefly.
            var previous = XSetErrorHandler(Ignore);
            try
            {
                var root = XDefaultRootWindow(display);
                var list = XInternAtom(display, "_NET_CLIENT_LIST", 1);
                var pidAtom = XInternAtom(display, "_NET_WM_PID", 1);
                var iconAtom = XInternAtom(display, "_NET_WM_ICON", 0);
                if (list == 0 || pidAtom == 0) return;

                if (XGetWindowProperty(display, root, list, 0, 4096, 0, XaWindow, out _, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero)
                    return;
                var windows = new nuint[format == 32 ? (int)count : 0];
                for (var i = 0; i < windows.Length; i++) windows[i] = (nuint)Marshal.ReadInt64(data, i * 8);
                XFree(data);

                foreach (var window in windows)
                {
                    if (XGetWindowProperty(display, window, pidAtom, 0, 1, 0, XaCardinal, out _, out var f, out var n, out _, out var p) != 0 || p == IntPtr.Zero)
                        continue;
                    var owner = f == 32 && n >= 1 ? (long)(nuint)Marshal.ReadInt64(p) : -1;
                    XFree(p);
                    if (owner == pid) XChangeProperty(display, window, iconAtom, XaCardinal, 32, 0, icon, icon.Length);
                }
                XSync(display, 0);
            }
            finally
            {
                XSetErrorHandler(previous == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<XErrorHandler>(previous));
                XCloseDisplay(display);
            }
        }
    }
}
