using System.Runtime.InteropServices;

namespace DusmpLauncher.Background;

/// <summary>Shell_NotifyIcon on a hidden window. The menu is built each time it opens.</summary>
internal sealed class WindowsTrayIcon : ITrayIcon
{
    private const int WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_NULL = 0, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_APP = 0x8000;
    private const int TrayMessage = WM_APP + 1;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    private const int NIIF_INFO = 1, NIIF_ERROR = 3;
    private const uint MF_STRING = 0, MF_GRAYED = 1, MF_SEPARATOR = 0x800;
    private const uint TPM_RETURNCMD = 0x100, TPM_NONOTIFY = 0x80, TPM_RIGHTBUTTON = 2;
    private const uint IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10;

    private readonly object _gate = new();
    private readonly string _iconDirectory;
    private readonly WndProc _proc;
    private readonly uint _taskbarCreated;
    private List<TrayItem> _items = new();
    private TrayState _state = TrayState.Normal;
    private string _tooltip = "DUSMP Launcher";
    private IntPtr _window;

    public bool Visible => true;

    public WindowsTrayIcon(string iconDirectory)
    {
        _iconDirectory = iconDirectory;
        _proc = Handle;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        var instance = GetModuleHandleW(null);
        var windowClass = new WindowClass
        {
            cbSize = Marshal.SizeOf<WindowClass>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = instance,
            lpszClassName = "DusmpLauncherTray",
        };
        if (RegisterClassExW(ref windowClass) == 0) throw new InvalidOperationException("the tray window class was refused");
        _window = CreateWindowExW(0, windowClass.lpszClassName, "DUSMP Launcher", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_window == IntPtr.Zero) throw new InvalidOperationException("the tray window was refused");
        Apply(NIM_ADD, NIF_MESSAGE | NIF_ICON | NIF_TIP);
    }

    public void SetMenu(IReadOnlyList<TrayItem> items) { lock (_gate) _items = items.ToList(); }

    public void SetLabel(string id, string label)
    {
        lock (_gate) _items = _items.Select(x => x.Id == id ? x with { Label = label } : x).ToList();
    }

    public void SetState(TrayState state, string tooltip)
    {
        _state = state;
        _tooltip = tooltip;
        Apply(NIM_MODIFY, NIF_ICON | NIF_TIP);
    }

    public void Notify(string title, string body, bool isError)
    {
        var data = Data(NIF_INFO);
        data.szInfoTitle = Limit(title, 63);
        data.szInfo = Limit(body, 255);
        data.dwInfoFlags = isError ? NIIF_ERROR : NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void Run()
    {
        while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
    }

    public void Quit() => PostMessageW(_window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    public void Dispose() { }

    private IntPtr Handle(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Explorer restarted, and its new tray knows nothing about this icon.
        if (message == _taskbarCreated) { Apply(NIM_ADD, NIF_MESSAGE | NIF_ICON | NIF_TIP); return IntPtr.Zero; }
        switch (message)
        {
            case TrayMessage when (int)lParam is WM_LBUTTONUP or WM_RBUTTONUP:
                ShowMenu();
                return IntPtr.Zero;
            case WM_CLOSE:
                DestroyWindow(window);
                return IntPtr.Zero;
            case WM_DESTROY:
                var data = Data(0);
                Shell_NotifyIconW(NIM_DELETE, ref data);
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        List<TrayItem> items;
        lock (_gate) items = _items;
        var menu = CreatePopupMenu();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].SeparatorBefore) AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, items[i].Activate is null ? MF_STRING | MF_GRAYED : MF_STRING, (UIntPtr)(i + 1), items[i].Label);
        }
        GetCursorPos(out var point);
        // Without being foreground, the menu would not close on an outside click.
        SetForegroundWindow(_window);
        var chosen = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, point.X, point.Y, 0, _window, IntPtr.Zero);
        PostMessageW(_window, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        if (chosen > 0 && chosen <= items.Count && items[chosen - 1].Activate is { } activate) Task.Run(activate);
    }

    private void Apply(int command, int flags)
    {
        var data = Data(flags);
        if (!Shell_NotifyIconW(command, ref data)) Console.Error.WriteLine($"tray icon update refused ({command})");
    }

    private NotifyIconData Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = TrayMessage,
        hIcon = LoadImageW(IntPtr.Zero, Path.Combine(_iconDirectory, IconFile()), IMAGE_ICON, 16, 16, LR_LOADFROMFILE),
        szTip = Limit(_tooltip, 127),
    };

    private string IconFile() => _state switch
    {
        TrayState.Updating => "dusmp-updating.ico",
        TrayState.Error => "dusmp-error.ico",
        _ => "dusmp-normal.ico",
    };

    private static string Limit(string text, int length) => text.Length <= length ? text : text[..length];

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize; public IntPtr hWnd; public int uID; public int uFlags; public int uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public Point pt; }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WindowClass windowClass);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetMessageW(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessageW(ref Message message);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32")] private static extern void PostQuitMessage(int code);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);
}
