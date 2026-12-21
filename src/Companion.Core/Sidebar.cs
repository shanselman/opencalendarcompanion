using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Companion;

// Sidebar mode: the popup docks to the left or right edge (or, if the app supports it, the top) of the
// screen as a Windows appbar. "Always visible" reserves screen space like the taskbar; auto-hide shows it
// when the mouse rests on the screen edge. Drag the inner edge to change the width (height when at the top).
public sealed partial class PopupForm
{
    const int ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9, ABM_SETAUTOHIDEBAREX = 0x0C;
    static readonly int AppBarMessage = RegisterWindowMessage("CompanionAppBar");

    readonly System.Windows.Forms.Timer hover = new() { Interval = 100 };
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

    void LoadDock()
    {
        hover.Tick += (_, _) => OnHover();
        using var key = Settings;
        if (key.GetValue("DockWidth") is int width) dockWidth = width;
        if (key.GetValue("DockHeight") is int height) dockHeight = height;
        autoHide = key.GetValue("DockAutoHide") is 1;
        compact = key.GetValue("DockCompact") is 1;
        if (key.GetValue("Dock") is string side && (side is "left" or "right" || (side == "top" && app.CanDockTop))) SetDock(side, autoHide);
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
            Cursor = compact ? Cursors.Default : Cursors.SizeNS;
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
        try { Bounds = on ? dockBounds with { Height = (int)(Math.Max(dockHeight, PeekMinHeight) * DeviceDpi / 96.0) } : dockBounds; }
        finally { positioning = false; }
    }

    public void SetDock(string side, bool autoHide)
    {
        if (side is not ("left" or "right" or "top") || (side == "top" && !app.CanDockTop)) side = "";
        Unregister();
        hover.Stop();
        (dock, this.autoHide) = (side, autoHide);
        var corner = Docked ? 1 : 2; // DWMWCP_DONOTROUND : DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
        TopMost = Docked || !keepOpen;
        if (!Docked)
        {
            Padding = Padding.Empty;
            Cursor = Cursors.Default;
            BackColor = Color.FromArgb(0x1F, 0x1F, 0x1F);
            SetCollapsed(false);
            SaveDock();
            Post(new { type = "dock", side, autoHide, compact });
            ShowPopup();
            return;
        }

        Cloak(true);
        restoring = true;
        if (!Visible) Show();
        WindowState = FormWindowState.Normal;
        restoring = false;
        Location = Screen.FromPoint(Cursor.Position).WorkingArea.Location;
        AppBar(ABM_NEW);
        registered = true;
        // The cursor slides past an edge shared with another monitor, so auto-hide could never be revealed there.
        if (autoHide && (EdgeSharedWithAnotherScreen() || AppBar(ABM_SETAUTOHIDEBAREX, 1) == 0)) this.autoHide = false;
        var grip = (int)(4 * DeviceDpi / 96.0);
        Padding = side switch { "left" => new Padding(0, 0, grip, 0), "top" => new Padding(0, 0, 0, grip), _ => new Padding(grip, 0, 0, 0) };
        Cursor = CompactTop ? Cursors.Default : AtTop ? Cursors.SizeNS : Cursors.SizeWE;
        var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1;
        BackColor = light ? Color.FromArgb(0xD1, 0xD1, 0xD1) : Color.FromArgb(0x3F, 0x3F, 0x3F);
        Reposition();
        SetCollapsed(false);
        if (this.autoHide) hover.Start();
        SaveDock();
        Post(new { type = "dock", side, autoHide = this.autoHide, compact });
    }

    void Reposition()
    {
        var screen = Screen.FromHandle(Handle);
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
        try { Bounds = dockBounds; }
        finally { positioning = false; }
    }

    void OnHover()
    {
        var c = Cursor.Position;
        var edge = Screen.FromHandle(Handle).Bounds;
        var toggle = collapsed
            ? edge.Contains(c) && (AtTop
                ? c.X >= Left && c.X < Right && c.Y == edge.Top
                : c.Y >= Top && c.Y < Bottom && (dock == "left" ? c.X == edge.Left : c.X == edge.Right - 1))
            : !Bounds.Contains(c) && ActiveForm != this;
        if (!toggle) pendingSince = null;
        else if ((pendingSince ??= DateTime.UtcNow) < DateTime.UtcNow.AddMilliseconds(-SystemInformation.MouseHoverTime))
        {
            var wasSleeping = collapsed && suspension.IsSleeping;
            SetCollapsed(!collapsed);
            if (wasSleeping) Post(new { type = "shown" });
            pendingSince = null;
        }
    }

    bool EdgeSharedWithAnotherScreen()
    {
        var b = Screen.FromHandle(Handle).Bounds;
        if (AtTop) return Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(new Rectangle(b.Left, b.Top - 1, b.Width, 1)));
        var x = dock == "left" ? b.Left - 1 : b.Right;
        return Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(new Rectangle(x, b.Top, 1, b.Height)));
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

    bool DockWndProc(ref Message m)
    {
        if (!registered) return false;
        if (m.Msg == 0x0046)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
            if (!autoHide && !resizing && !positioning && !dockBounds.IsEmpty)
            {
                if ((wp.flags & SWP_NOMOVE) == 0) { wp.x = dockBounds.X; wp.y = dockBounds.Y; }
                if ((wp.flags & SWP_NOSIZE) == 0) { wp.cx = dockBounds.Width; wp.cy = dockBounds.Height; }
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
        }
        // The appbar message is a registered name, so anything running as this user can send it and ask us to
        // move ourselves or take TopMost. That is left alone on purpose: it buys nothing here to authenticate
        // it, since a process that can post this message can already move the window with SetWindowPos and
        // read the token out of memory. What the popup will not do on an outside request is open a URL or
        // start an update, which is why the bridge has an origin check and this does not.
        if (m.Msg == AppBarMessage)
        {
            if (m.WParam == 1 && !resizing && !positioning) Reposition();
            else if (m.WParam == 2) TopMost = m.LParam == 0;
            return true;
        }
        if (m.Msg == 0x0006) AppBar(ABM_ACTIVATE);
        if (m.Msg == 0x0047 && !resizing && !positioning) AppBar(ABM_WINDOWPOSCHANGED);
        if (m.Msg == 0x0201) { if (CompactTop) return true; resizing = true; Capture = true; return true; }
        if (resizing && m.Msg == 0x0200)
        {
            Bounds = ResizeDockBounds(dock, Bounds, Cursor.Position, DeviceDpi);
        }
        if (resizing && m.Msg == 0x0202) Capture = false;
        if (resizing && m.Msg == 0x0215)
        {
            resizing = false;
            if (AtTop) dockHeight = (int)(Height * 96.0 / DeviceDpi);
            else dockWidth = (int)(Width * 96.0 / DeviceDpi);
            SaveDock();
            Reposition();
        }
        return false;
    }

    internal static Rectangle ResizeDockBounds(string side, Rectangle bounds, Point cursor, int dpi)
    {
        var scale = dpi / 96.0;
        if (side == "top")
            return bounds with { Height = Math.Clamp(cursor.Y - bounds.Top, (int)(120 * scale), (int)(600 * scale)) };

        var width = Math.Clamp(side == "left" ? cursor.X - bounds.Left : bounds.Right - cursor.X,
            (int)(320 * scale), (int)(800 * scale));
        return bounds with { X = side == "left" ? bounds.Left : bounds.Right - width, Width = width };
    }

    nint AppBar(int message, nint lParam = 0)
    {
        var d = Bar();
        var b = Screen.FromHandle(Handle).Bounds;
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
        cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Handle, uCallbackMessage = AppBarMessage, uEdge = dock switch { "left" => 0, "top" => 1, _ => 2 },
    };

    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002;
    struct WINDOWPOS
    {
        public nint hwnd, after;
        public int x, y, cx, cy;
        public uint flags;
        public WINDOWPOS() { hwnd = after = 0; x = y = cx = cy = 0; flags = 0; }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Unregister();
        base.OnHandleDestroyed(e);
    }

    struct RECT { public int L, T, R, B; }
    struct APPBARDATA { public int cbSize; public nint hWnd; public int uCallbackMessage, uEdge; public RECT rc; public nint lParam; }
    [DllImport("shell32.dll")] static extern nint SHAppBarMessage(int message, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
}
