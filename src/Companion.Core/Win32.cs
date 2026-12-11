using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Companion;

internal readonly record struct DisplayInfo(Rectangle Bounds, Rectangle WorkingArea);

internal static class DisplayMonitor
{
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const uint MONITOR_DEFAULTTOPRIMARY = 1;

    public static DisplayInfo Primary() => InfoFor(MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY));

    public static DisplayInfo FromPoint(Point point) =>
        InfoFor(MonitorFromPoint(new POINT { X = point.X, Y = point.Y }, MONITOR_DEFAULTTONEAREST));

    public static DisplayInfo FromHandle(nint hwnd) =>
        InfoFor(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));

    public static DisplayInfo FromRectangle(Rectangle rect)
    {
        var r = new RECT { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
        return InfoFor(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST));
    }

    public static IReadOnlyList<DisplayInfo> All()
    {
        var list = new List<DisplayInfo>();
        EnumDisplayMonitors(0, 0, (hMonitor, _, _, _) =>
        {
            list.Add(InfoFor(hMonitor));
            return true;
        }, 0);
        return list;
    }

    static DisplayInfo InfoFor(nint hMonitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMonitor != 0 && GetMonitorInfoW(hMonitor, ref info))
        {
            return new DisplayInfo(
                Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
                Rectangle.FromLTRB(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom));
        }
        var fallback = new Rectangle(0, 0, 1920, 1080);
        return new DisplayInfo(fallback, fallback);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);
    [DllImport("user32.dll")] static extern nint MonitorFromRect(ref RECT lprc, uint dwFlags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);
}

public static class CompanionClipboard
{
    const uint CF_UNICODETEXT = 13;
    const uint GMEM_MOVEABLE = 0x0002;

    public static void SetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0)) break;
            if (attempt == 4) throw new ExternalException("Clipboard is currently held by another application.");
            Thread.Sleep(20);
        }
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * sizeof(char);
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes);
            if (hGlobal == 0) throw new OutOfMemoryException();
            var ptr = GlobalLock(hGlobal);
            if (ptr == 0)
            {
                GlobalFree(hGlobal);
                throw new ExternalException("Unable to lock clipboard memory.");
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * sizeof(char), 0);
            }
            finally { GlobalUnlock(hGlobal); }
            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == 0)
            {
                GlobalFree(hGlobal);
                throw new ExternalException("Unable to write to the clipboard.");
            }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalFree(nint hMem);
}

public static class NativeDialog
{
    const uint MB_OK = 0x00000000;
    const uint MB_YESNO = 0x00000004;
    const uint MB_ICONERROR = 0x00000010;
    const uint MB_ICONWARNING = 0x00000030;
    const uint MB_ICONINFORMATION = 0x00000040;
    const uint MB_SETFOREGROUND = 0x00010000;
    const uint MB_TOPMOST = 0x00040000;
    const int IDYES = 6;
    const uint WS_POPUP = 0x80000000;
    const uint WS_EX_TOOLWINDOW = 0x00000080;
    const uint WS_EX_TOPMOST = 0x00000008;

    // An ownerless MessageBox can open on another monitor or behind a TopMost popup with no taskbar
    // button. When no owner is supplied, own it with an invisible TopMost window on the cursor monitor.
    public static bool Show(string text, string caption, bool yesNo = false, bool error = false, bool warning = false, bool info = false, nint owner = 0)
    {
        var flags = (yesNo ? MB_YESNO : MB_OK) | MB_SETFOREGROUND | (owner == 0 ? MB_TOPMOST : 0);
        if (error) flags |= MB_ICONERROR;
        else if (warning) flags |= MB_ICONWARNING;
        else if (info) flags |= MB_ICONINFORMATION;

        nint tempOwner = 0;
        if (owner == 0)
        {
            var area = DisplayMonitor.FromPoint(Win32.CursorPosition()).WorkingArea;
            tempOwner = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, "STATIC", "", WS_POPUP,
                area.Left + area.Width / 2, area.Top + area.Height / 2, 1, 1, 0, 0, 0, 0);
            owner = tempOwner;
        }
        try
        {
            return MessageBoxW(owner, text, caption, flags) == IDYES;
        }
        finally
        {
            if (tempOwner != 0) DestroyWindow(tempOwner);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    static extern bool DestroyWindow(nint hWnd);
}

internal sealed class WindowSubclass : IDisposable
{
    public delegate nint Handler(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled);

    readonly nint hwnd;
    readonly nuint id;
    readonly SubclassProc proc;
    readonly Handler handler;
    bool disposed;

    public WindowSubclass(nint hwnd, nuint id, Handler handler)
    {
        this.hwnd = hwnd;
        this.id = id;
        this.handler = handler;
        proc = Callback;
        SetWindowSubclass(hwnd, proc, id, 0);
    }

    nint Callback(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        var handled = false;
        var result = handler(hWnd, uMsg, wParam, lParam, ref handled);
        return handled ? result : DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RemoveWindowSubclass(hwnd, proc, id);
    }

    delegate nint SubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
}

internal static class Win32
{
    const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const uint SPI_GETMOUSEHOVERTIME = 0x0066;
    const int PreferredAppModeAllowDark = 1;
    static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    public static Point CursorPosition() => GetCursorPos(out var pt) ? new Point(pt.X, pt.Y) : Point.Empty;

    public static int GetWindowDpi(nint hwnd)
    {
        var dpi = hwnd != 0 ? (int)GetDpiForWindow(hwnd) : 0;
        return dpi > 0 ? dpi : 96;
    }

    public static int MouseHoverTimeMs() => SystemParametersInfoW(SPI_GETMOUSEHOVERTIME, 0, out var ms, 0) && ms > 0 ? (int)ms : 400;

    public static bool IsSystemLightTheme() => Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 0) is 1;

    public static bool IsTransparencyEnabled()
    {
        if (Registry.GetValue(PersonalizeKey, "EnableTransparency", 1) is int reg && reg == 0) return false;
        try { return new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled; }
        catch { return true; }
    }

    public static void EnablePerMonitorV2Dpi()
    {
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
        catch { }
    }

    public static void EnableDarkModeMenus()
    {
        try
        {
            SetPreferredAppMode(PreferredAppModeAllowDark);
            FlushMenuThemes();
        }
        catch { }
    }

    public static Rectangle GetWindowBounds(nint hwnd) =>
        GetWindowRect(hwnd, out var r) ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out uint pvParam, uint fWinIni);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int appMode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();
}
