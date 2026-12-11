using System.Runtime.InteropServices;

namespace Companion;

internal sealed record TrayMenuItem(string Text, Action? Click = null, bool Checked = false, bool Radio = false,
    bool Separator = false, IReadOnlyList<TrayMenuItem>? SubMenu = null);

// Native Win32 notification-area icon and dark-mode-aware popup menu.
// Avoids WinUI 3 MenuFlyout's requirement for an active XamlRoot / invisible helper window.
internal sealed class TrayIcon : IDisposable
{
    const uint WM_NULL = 0x0000;
    const uint WM_USER = 0x0400;
    const uint WM_TRAY = WM_USER + 1;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_RBUTTONUP = 0x0205;
    const uint WM_CONTEXTMENU = 0x007B;

    const uint NIM_ADD = 0x00000000;
    const uint NIM_DELETE = 0x00000002;
    const uint NIF_MESSAGE = 0x00000001;
    const uint NIF_ICON = 0x00000002;
    const uint NIF_TIP = 0x00000004;

    const uint MIIM_STATE = 0x00000001;
    const uint MIIM_ID = 0x00000002;
    const uint MIIM_SUBMENU = 0x00000004;
    const uint MIIM_FTYPE = 0x00000100;
    const uint MIIM_STRING = 0x00000040;
    const uint MFT_STRING = 0x00000000;
    const uint MFT_SEPARATOR = 0x00000800;
    const uint MFT_RADIOCHECK = 0x00000200;
    const uint MFS_CHECKED = 0x00000008;
    const uint TPM_RIGHTBUTTON = 0x0002;
    const uint TPM_RETURNCMD = 0x0100;
    const uint TPM_NONOTIFY = 0x0080;

    static readonly uint TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    readonly string className;
    readonly string tooltip;
    readonly nint iconHandle;
    readonly Action onLeftClick;
    readonly Func<IReadOnlyList<TrayMenuItem>> buildMenu;
    readonly WndProcDelegate wndProc;
    readonly nint hwnd;
    readonly nint instance;
    bool added;
    bool disposed;

    public TrayIcon(string tooltip, nint iconHandle, Action onLeftClick, Func<IReadOnlyList<TrayMenuItem>> buildMenu)
    {
        this.tooltip = tooltip;
        this.iconHandle = iconHandle;
        this.onLeftClick = onLeftClick;
        this.buildMenu = buildMenu;
        className = $"OpenCompanionTray_{Guid.NewGuid():N}";
        instance = GetModuleHandleW(null);
        wndProc = WindowProc;

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = wndProc,
            hInstance = instance,
            lpszClassName = className,
        };
        RegisterClassExW(ref wc);
        hwnd = CreateWindowExW(0, className, tooltip, 0, 0, 0, 0, 0, 0, 0, instance, 0);
        AddIcon();
    }

    void AddIcon()
    {
        if (hwnd == 0) return;
        var data = CreateNotifyData();
        added = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    NOTIFYICONDATAW CreateNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY,
        hIcon = iconHandle,
        szTip = tooltip.Length > 127 ? tooltip[..127] : tooltip,
    };

    nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == TaskbarCreatedMessage && TaskbarCreatedMessage != 0)
        {
            AddIcon();
            return 0;
        }
        if (msg == WM_TRAY)
        {
            var mouseMsg = (uint)((long)lParam & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP)
            {
                onLeftClick();
                return 0;
            }
            if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                return 0;
            }
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void ShowContextMenu()
    {
        Win32.EnableDarkModeMenus();
        var items = buildMenu();
        var actions = new Dictionary<uint, Action>();
        uint nextId = 1;
        var root = BuildMenu(items, actions, ref nextId);
        if (root == 0) return;
        try
        {
            var pt = Win32.CursorPosition();
            Win32.SetForegroundWindow(hwnd);
            var selected = TrackPopupMenuEx(root, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, hwnd, 0);
            PostMessageW(hwnd, WM_NULL, 0, 0);
            if (selected != 0 && actions.TryGetValue(selected, out var action)) action();
        }
        finally
        {
            DestroyMenu(root);
        }
    }

    static nint BuildMenu(IReadOnlyList<TrayMenuItem> items, Dictionary<uint, Action> actions, ref uint nextId)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return 0;
        uint position = 0;
        foreach (var item in items)
        {
            var info = new MENUITEMINFOW { cbSize = (uint)Marshal.SizeOf<MENUITEMINFOW>() };
            if (item.Separator)
            {
                info.fMask = MIIM_FTYPE;
                info.fType = MFT_SEPARATOR;
                InsertMenuItemW(menu, position++, true, ref info);
                continue;
            }
            if (item.SubMenu != null)
            {
                info.fMask = MIIM_STRING | MIIM_SUBMENU;
                info.dwTypeData = item.Text;
                info.hSubMenu = BuildMenu(item.SubMenu, actions, ref nextId);
                InsertMenuItemW(menu, position++, true, ref info);
                continue;
            }
            var id = nextId++;
            if (item.Click != null) actions[id] = item.Click;
            info.fMask = MIIM_ID | MIIM_FTYPE | MIIM_STRING | MIIM_STATE;
            info.wID = id;
            info.fType = MFT_STRING | (item.Radio ? MFT_RADIOCHECK : 0);
            info.fState = item.Checked ? MFS_CHECKED : 0;
            info.dwTypeData = item.Text;
            InsertMenuItemW(menu, position++, true, ref info);
        }
        return menu;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (added && hwnd != 0)
        {
            var data = CreateNotifyData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            added = false;
        }
        if (hwnd != 0) DestroyWindow(hwnd);
        UnregisterClassW(className, instance);
    }

    delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool UnregisterClassW(string lpClassName, nint hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MENUITEMINFOW
    {
        public uint cbSize, fMask, fType, fState, wID;
        public nint hSubMenu, hbmpChecked, hbmpUnchecked;
        public nuint dwItemData;
        public string? dwTypeData;
        public uint cch;
        public nint hbmpItem;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool InsertMenuItemW(nint hmenu, uint item, bool fByPosition, ref MENUITEMINFOW lpmi);
    [DllImport("user32.dll")] static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint hMenu);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
}
