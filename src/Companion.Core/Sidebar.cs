using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.Graphics;

namespace Companion;

// Sidebar mode: the popup docks to the left or right edge (or, if the app supports it, the top) of the
// screen as a Windows appbar. "Always visible" reserves screen space like the taskbar; auto-hide shows it
// when the mouse rests on the screen edge. Drag the inner edge to change the width (height when at the top).
public sealed partial class PopupWindow
{
    const int ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9, ABM_SETAUTOHIDEBAREX = 0x0C;
    const uint WM_ACTIVATE = 0x0006, WM_WINDOWPOSCHANGING = 0x0046, WM_WINDOWPOSCHANGED = 0x0047;
    static readonly uint AppBarMessage = RegisterWindowMessageW("CompanionAppBar");

    DispatcherQueueTimer? hoverTimer;
    string dock = "";
    bool autoHide, registered, collapsed, resizing, positioning, compact;
    int dockWidth = 420, dockHeight = 220;
    // The compact top bar is one row; it can "peek" open to the full height over other windows without reserving it.
    const int CompactHeight = 48, PeekMinHeight = 440;
    DateTime? pendingSince;
    Rectangle dockBounds;

    public string DockSide => dock;
    public bool DockAutoHide => autoHide;
    public bool DockCompact => compact;
    bool Docked => dock != "";
    bool AtTop => dock == "top";
    bool CompactTop => AtTop && compact;
    RegistryKey Settings => Registry.CurrentUser.CreateSubKey($@"Software\{app.Id}");

    void InitSidebarGrip()
    {
        resizeGrip.PointerPressed += (_, e) =>
        {
            if (!registered || CompactTop) return;
            resizing = true;
            resizeGrip.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        resizeGrip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            var cursor = Win32.CursorPosition();
            var b = WindowBounds;
            var scale = DeviceDpi / 96.0;
            if (AtTop)
            {
                SetWindowBounds(new Rectangle(b.Left, b.Top, b.Width,
                    Math.Clamp(cursor.Y - b.Top, (int)(120 * scale), (int)(600 * scale))));
            }
            else
            {
                var w = Math.Clamp(dock == "left" ? cursor.X - b.Left : b.Right - cursor.X,
                    (int)(320 * scale), (int)(800 * scale));
                SetWindowBounds(dock == "left"
                    ? new Rectangle(b.Left, b.Top, w, b.Height)
                    : new Rectangle(b.Right - w, b.Top, w, b.Height));
            }
            e.Handled = true;
        };
        resizeGrip.PointerReleased += (_, e) =>
        {
            if (!resizing) return;
            resizeGrip.ReleasePointerCapture(e.Pointer);
            FinishResize();
            e.Handled = true;
        };
        resizeGrip.PointerCaptureLost += (_, _) =>
        {
            if (resizing) FinishResize();
        };
    }

    void FinishResize()
    {
        resizing = false;
        var b = WindowBounds;
        if (AtTop) dockHeight = (int)(b.Height * 96.0 / DeviceDpi);
        else dockWidth = (int)(b.Width * 96.0 / DeviceDpi);
        SaveDock();
        Reposition();
    }

    void UpdateGripLayout()
    {
        if (!Docked || CompactTop)
        {
            resizeGrip.Visibility = Visibility.Collapsed;
            resizeGrip.SetCursor(null);
            UpdateWebViewBounds();
            return;
        }
        const double grip = 4;
        resizeGrip.Visibility = Visibility.Visible;
        if (AtTop)
        {
            resizeGrip.HorizontalAlignment = HorizontalAlignment.Stretch;
            resizeGrip.VerticalAlignment = VerticalAlignment.Bottom;
            resizeGrip.Width = double.NaN;
            resizeGrip.Height = grip;
            resizeGrip.SetCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth));
        }
        else if (dock == "left")
        {
            resizeGrip.HorizontalAlignment = HorizontalAlignment.Right;
            resizeGrip.VerticalAlignment = VerticalAlignment.Stretch;
            resizeGrip.Width = grip;
            resizeGrip.Height = double.NaN;
            resizeGrip.SetCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
        }
        else
        {
            resizeGrip.HorizontalAlignment = HorizontalAlignment.Left;
            resizeGrip.VerticalAlignment = VerticalAlignment.Stretch;
            resizeGrip.Width = grip;
            resizeGrip.Height = double.NaN;
            resizeGrip.SetCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
        }
        UpdateWebViewBounds();
    }

    void UpdateGripColor(bool darkChrome) =>
        resizeGrip.Background = new SolidColorBrush(darkChrome
            ? ColorHelper.FromArgb(0xFF, 0x3F, 0x3F, 0x3F)
            : ColorHelper.FromArgb(0xFF, 0xD1, 0xD1, 0xD1));

    void LoadDock()
    {
        hoverTimer = dispatcher.CreateTimer();
        hoverTimer.Interval = TimeSpan.FromMilliseconds(100);
        hoverTimer.IsRepeating = true;
        hoverTimer.Tick += (_, _) => OnHover();

        using var key = Settings;
        if (key.GetValue("DockWidth") is int width) dockWidth = width;
        if (key.GetValue("DockHeight") is int height) dockHeight = height;
        autoHide = key.GetValue("DockAutoHide") is 1;
        compact = key.GetValue("DockCompact") is 1;
        if (key.GetValue("Dock") is string side && (side is "left" or "right" || (side == "top" && app.CanDockTop)))
            SetDock(side, autoHide);
    }

    void SaveDock()
    {
        using var key = Settings;
        key.SetValue("Dock", dock);
        key.SetValue("DockAutoHide", autoHide ? 1 : 0);
        key.SetValue("DockWidth", dockWidth);
        key.SetValue("DockHeight", dockHeight);
        key.SetValue("DockCompact", compact ? 1 : 0);
    }

    public void SetDockCompact(bool on)
    {
        compact = on;
        SaveDock();
        if (registered && AtTop)
        {
            UpdateGripLayout();
            Reposition();
        }
        Post(new { type = "dock", side = dock, autoHide, compact });
    }

    // Temporarily shows the compact top bar at its full height, over other windows, for menus and pickers.
    public void PeekDock(bool on)
    {
        if (!registered || !CompactTop || dockBounds.IsEmpty) return;
        positioning = true;
        // Peek tall enough for the menu and month picker even if the full bar was sized short.
        try
        {
            SetWindowBounds(on
                ? dockBounds with { Height = (int)(Math.Max(dockHeight, PeekMinHeight) * DeviceDpi / 96.0) }
                : dockBounds);
        }
        finally { positioning = false; }
    }

    public void SetDock(string side, bool autoHide)
    {
        if (side is not ("left" or "right" or "top") || (side == "top" && !app.CanDockTop)) side = "";
        Unregister();
        hoverTimer?.Stop();
        (dock, this.autoHide) = (side, autoHide);
        var corner = Docked ? DWMWCP_DONOTROUND : DWMWCP_ROUND;
        DwmSetWindowAttribute(Hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        SetTopMost(Docked || !keepOpen);
        UpdateGripLayout();
        ApplyBackdrop();
        if (!Docked)
        {
            SetCollapsed(false);
            SaveDock();
            Post(new { type = "dock", side, autoHide, compact });
            ShowPopup();
            return;
        }

        Cloak(true);
        restoring = true;
        if (!Win32.IsWindowVisible(Hwnd)) AppWindow.Show(false);
        if (Win32.IsIconic(Hwnd)) Win32.ShowWindow(Hwnd, SW_RESTORE);
        restoring = false;
        var wa = DisplayMonitor.FromPoint(Win32.CursorPosition()).WorkingArea;
        AppWindow.Move(new PointInt32(wa.Left, wa.Top));
        AppBar(ABM_NEW);
        registered = true;
        // The cursor slides past an edge shared with another monitor, so auto-hide could never be revealed there.
        if (autoHide && (EdgeSharedWithAnotherScreen() || AppBar(ABM_SETAUTOHIDEBAREX, 1) == 0)) this.autoHide = false;
        UpdateGripLayout();
        Reposition();
        SetCollapsed(false);
        if (this.autoHide) hoverTimer?.Start();
        SaveDock();
        Post(new { type = "dock", side, autoHide = this.autoHide, compact });
    }

    void Reposition()
    {
        var screen = DisplayMonitor.FromHandle(Hwnd);
        var w = (int)(dockWidth * DeviceDpi / 96.0);
        var height = (int)((CompactTop ? CompactHeight : dockHeight) * DeviceDpi / 96.0);
        var d = Bar();
        d.rc = AtTop
            ? new RECT { L = screen.Bounds.Left, T = screen.Bounds.Top, R = screen.Bounds.Right, B = screen.Bounds.Bottom }
            : new RECT { L = screen.Bounds.Left, T = screen.WorkingArea.Top, R = screen.Bounds.Right, B = screen.WorkingArea.Bottom };
        if (!autoHide) SHAppBarMessage(ABM_QUERYPOS, ref d);
        if (AtTop) d.rc.B = d.rc.T + height;
        else if (dock == "left") d.rc.R = d.rc.L + w; else d.rc.L = d.rc.R - w;
        if (!autoHide) SHAppBarMessage(ABM_SETPOS, ref d);
        dockBounds = Rectangle.FromLTRB(d.rc.L, d.rc.T, d.rc.R, d.rc.B);
        positioning = true;
        try { SetWindowBounds(dockBounds); }
        finally { positioning = false; }
    }

    void OnHover()
    {
        var c = Win32.CursorPosition();
        var edge = DisplayMonitor.FromHandle(Hwnd).Bounds;
        var b = WindowBounds;
        var toggle = collapsed
            ? edge.Contains(c) && (AtTop
                ? c.X >= b.Left && c.X < b.Right && c.Y == edge.Top
                : c.Y >= b.Top && c.Y < b.Bottom && (dock == "left" ? c.X == edge.Left : c.X == edge.Right - 1))
            : !b.Contains(c) && Win32.GetForegroundWindow() != Hwnd;
        if (!toggle) pendingSince = null;
        else if ((pendingSince ??= DateTime.UtcNow) < DateTime.UtcNow.AddMilliseconds(-Win32.MouseHoverTimeMs()))
        {
            var wasSleeping = collapsed && suspension.IsSleeping;
            SetCollapsed(!collapsed);
            if (wasSleeping) Post(new { type = "shown" });
            pendingSince = null;
        }
    }

    bool EdgeSharedWithAnotherScreen()
    {
        var b = DisplayMonitor.FromHandle(Hwnd).Bounds;
        var all = DisplayMonitor.All();
        if (AtTop) return all.Any(s => s.Bounds.IntersectsWith(new Rectangle(b.Left, b.Top - 1, b.Width, 1)));
        var x = dock == "left" ? b.Left - 1 : b.Right;
        return all.Any(s => s.Bounds.IntersectsWith(new Rectangle(x, b.Top, 1, b.Height)));
    }

    void SetCollapsed(bool on)
    {
        collapsed = on;
        if (on)
        {
            Cloak(true);
            suspension.MarkHidden();
        }
        else
        {
            suspension.Resume();
            Cloak(false);
        }
    }

    bool DockWndProc(uint msg, nint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (!registered) return false;
        if (msg == WM_WINDOWPOSCHANGING)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if (!autoHide && !resizing && !positioning && !dockBounds.IsEmpty)
            {
                if ((wp.flags & SWP_NOMOVE) == 0) { wp.x = dockBounds.X; wp.y = dockBounds.Y; }
                if ((wp.flags & SWP_NOSIZE) == 0) { wp.cx = dockBounds.Width; wp.cy = dockBounds.Height; }
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }
        if (msg == AppBarMessage)
        {
            if (wParam == 1 && !resizing && !positioning) Reposition();
            else if (wParam == 2) SetTopMost(lParam == 0);
            return true;
        }
        if (msg == WM_ACTIVATE) AppBar(ABM_ACTIVATE);
        if (msg == WM_WINDOWPOSCHANGED && !resizing && !positioning) AppBar(ABM_WINDOWPOSCHANGED);
        return false;
    }

    nint AppBar(int message, nint lParam = 0)
    {
        var d = Bar();
        var b = DisplayMonitor.FromHandle(Hwnd).Bounds;
        d.rc = new RECT { L = b.Left, T = b.Top, R = b.Right, B = b.Bottom };
        d.lParam = lParam;
        return SHAppBarMessage(message, ref d);
    }

    void Unregister()
    {
        if (!registered) return;
        if (autoHide) AppBar(ABM_SETAUTOHIDEBAREX, 0);
        AppBar(ABM_REMOVE);
        registered = false;
    }

    APPBARDATA Bar() => new()
    {
        cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Hwnd, uCallbackMessage = (int)AppBarMessage, uEdge = dock switch { "left" => 0, "top" => 1, _ => 2 },
    };

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS
    {
        public nint hwnd, after;
        public int x, y, cx, cy;
        public uint flags;
        public WINDOWPOS() { hwnd = after = 0; x = y = cx = cy = 0; flags = 0; }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public int cbSize; public nint hWnd; public int uCallbackMessage, uEdge; public RECT rc; public nint lParam; }
    [DllImport("shell32.dll")] static extern nint SHAppBarMessage(int message, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string name);
}
