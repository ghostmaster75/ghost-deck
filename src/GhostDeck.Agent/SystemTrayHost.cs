using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GhostDeck.Agent;

public sealed class SystemTrayHost : IAsyncDisposable
{
    private readonly string _settingsUrl;
    private readonly Action _onExitRequested;
    private readonly string _iconPath;

    private Thread? _uiThread;
    private uint _uiThreadId;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private NOTIFYICONDATA _nid;
    private bool _added;
    private WndProcDelegate? _wndProcKeepAlive;

    private const uint WM_APP_TRAY = 0x8001;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_QUIT = 0x0012;

    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RETURNCMD = 0x0100;

    private const ushort CMD_SETTINGS = 1001;
    private const ushort CMD_EXIT = 1002;

    public SystemTrayHost(string baseDir, string settingsUrl, Action onExitRequested)
    {
        _settingsUrl = settingsUrl;
        _onExitRequested = onExitRequested;
        _iconPath = ResolveIconPath(baseDir);
    }

    private static string ResolveIconPath(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "ghost-deck.ico"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "assets", "ghost-deck.ico"))
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows()) return;

        _uiThread = new Thread(TrayThreadLoop)
        {
            Name = "GhostDeckTrayThread",
            IsBackground = true
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
    }

    private void TrayThreadLoop()
    {
        try
        {
            _uiThreadId = GetCurrentThreadId();
            _wndProcKeepAlive = WndProc;

            var className = "GhostDeckTrayWindowClass";
            var wndClass = new WNDCLASS
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
                hInstance = GetModuleHandleW(null),
                lpszClassName = className
            };

            ushort atom = RegisterClassW(ref wndClass);
            Console.WriteLine($"[tray] RegisterClassW atom={atom} err={Marshal.GetLastWin32Error()}");

            _hwnd = CreateWindowExW(
                0,
                className,
                "ghost-deck",
                0,
                0, 0, 0, 0,
                IntPtr.Zero,
                IntPtr.Zero,
                wndClass.hInstance,
                IntPtr.Zero);
            Console.WriteLine($"[tray] CreateWindowExW hwnd={_hwnd} err={Marshal.GetLastWin32Error()}");

            if (_hwnd == IntPtr.Zero) return;

            if (!string.IsNullOrWhiteSpace(_iconPath) && File.Exists(_iconPath))
            {
                _hIcon = LoadImageW(IntPtr.Zero, _iconPath, 1, 32, 32, 0x00000010);
                Console.WriteLine($"[tray] LoadImageW '{_iconPath}' hIcon={_hIcon} err={Marshal.GetLastWin32Error()}");
            }
            if (_hIcon == IntPtr.Zero)
            {
                // icon embedded in the exe by <ApplicationIcon> (resource id 32512): needs no file
                _hIcon = LoadImageW(GetModuleHandleW(null), "#32512", 1, 32, 32, 0);
                Console.WriteLine($"[tray] embedded icon hIcon={_hIcon} (file '{_iconPath}')");
            }
            if (_hIcon == IntPtr.Zero)
            {
                _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512));
                Console.WriteLine($"[tray] fallback LoadIconW hIcon={_hIcon}");
            }

            _nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_APP_TRAY,
                hIcon = _hIcon,
                szTip = "ghost-deck"
            };

            _added = Shell_NotifyIconW(NIM_ADD, ref _nid);
            Console.WriteLine($"[tray] Shell_NotifyIconW NIM_ADD added={_added} cbSize={_nid.cbSize} err={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[tray] EXCEPTION: {ex}");
        }

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (_added)
        {
            Shell_NotifyIconW(NIM_DELETE, ref _nid);
            _added = false;
        }
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_TRAY)
        {
            var eventId = (int)((long)lParam & 0xFFFF);
            if (eventId == WM_RBUTTONUP)
            {
                ShowContextMenu(hWnd);
                return IntPtr.Zero;
            }
            if (eventId == WM_LBUTTONDBLCLK)
            {
                OpenSettingsPage();
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_COMMAND)
        {
            var cmdId = (ushort)((ulong)wParam & 0xFFFF);
            if (cmdId == CMD_SETTINGS)
            {
                OpenSettingsPage();
                return IntPtr.Zero;
            }
            if (cmdId == CMD_EXIT)
            {
                _onExitRequested();
                PostMessageW(hWnd, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(IntPtr hWnd)
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, CMD_SETTINGS, "Settings");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CMD_EXIT, "Exit");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hWnd);

            uint chosen = TrackPopupMenuEx(
                hMenu,
                TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_RETURNCMD,
                pt.X,
                pt.Y,
                hWnd,
                IntPtr.Zero);

            if (chosen == CMD_SETTINGS)
            {
                OpenSettingsPage();
            }
            else if (chosen == CMD_EXIT)
            {
                _onExitRequested();
                PostMessageW(hWnd, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private void OpenSettingsPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_settingsUrl) { UseShellExecute = true });
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (OperatingSystem.IsWindows() && _uiThreadId != 0)
        {
            PostThreadMessageW(_uiThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            await Task.Run(() => _uiThread?.Join(1500)).ConfigureAwait(false);
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);
}
