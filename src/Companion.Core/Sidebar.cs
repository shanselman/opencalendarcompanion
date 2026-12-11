using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Companion;

// Sidebar mode: the popup docks to the left or right edge of the screen as a Windows appbar.
// "Always visible" reserves screen space like the taskbar; auto-hide shows it when the mouse
// rests on the screen edge. Drag the inner edge to change the width.
public sealed partial class PopupForm
{
    const int ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9, ABM_SETAUTOHIDEBAREX = 0x0C;
    static readonly int AppBarMessage = RegisterWindowMessage("CompanionAppBar");

    readonly System.Windows.Forms.Timer hover = new() { Interval = 100 };
    string dock = "";
    bool autoHide, registered, collapsed, resizing, positioning;
    int dockWidth = 420;
    DateTime? pendingSince;
    Rectangle dockBounds;

    public string DockSide => dock;
    public bool DockAutoHide => autoHide;
    bool Docked => dock != "";
    RegistryKey Settings => Registry.CurrentUser.CreateSubKey($@"Software\{app.Id}");

    void LoadDock()
    {
        hover.Tick += (_, _) => OnHover();
        using var key = Settings;
        if (key.GetValue("DockWidth") is int width) dockWidth = width;
        autoHide = key.GetValue("DockAutoHide") is 1;
        if (key.GetValue("Dock") is string side and ("left" or "right")) SetDock(side, autoHide);
    }

    void SaveDock()
    {
        using var key = Settings;
        key.SetValue("Dock", dock);
        key.SetValue("DockAutoHide", autoHide ? 1 : 0);
        key.SetValue("DockWidth", dockWidth);
    }

    public void SetDock(string side, bool autoHide)
    {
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
            Post(new { type = "dock", side, autoHide });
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
        Padding = side == "left" ? new Padding(0, 0, grip, 0) : new Padding(grip, 0, 0, 0);
        Cursor = Cursors.SizeWE;
        var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1;
        BackColor = light ? Color.FromArgb(0xD1, 0xD1, 0xD1) : Color.FromArgb(0x3F, 0x3F, 0x3F);
        Reposition();
        SetCollapsed(false);
        if (this.autoHide) hover.Start();
        SaveDock();
        Post(new { type = "dock", side, autoHide = this.autoHide });
    }

    void Reposition()
    {
        var screen = Screen.FromHandle(Handle);
        var w = (int)(dockWidth * DeviceDpi / 96.0);
        var d = Bar();
        d.rc = new RECT { L = screen.Bounds.Left, T = screen.WorkingArea.Top, R = screen.Bounds.Right, B = screen.WorkingArea.Bottom };
        if (!autoHide) SHAppBarMessage(ABM_QUERYPOS, ref d);
        if (dock == "left") d.rc.R = d.rc.L + w; else d.rc.L = d.rc.R - w;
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
            ? edge.Contains(c) && c.Y >= Top && c.Y < Bottom && (dock == "left" ? c.X == edge.Left : c.X == edge.Right - 1)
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
        if (m.Msg == AppBarMessage)
        {
            if (m.WParam == 1 && !resizing && !positioning) Reposition();
            else if (m.WParam == 2) TopMost = m.LParam == 0;
            return true;
        }
        if (m.Msg == 0x0006) AppBar(ABM_ACTIVATE);
        if (m.Msg == 0x0047 && !resizing && !positioning) AppBar(ABM_WINDOWPOSCHANGED);
        if (m.Msg == 0x0201) { resizing = true; Capture = true; return true; }
        if (resizing && m.Msg == 0x0200)
        {
            var scale = DeviceDpi / 96.0;
            var w = Math.Clamp(dock == "left" ? Cursor.Position.X - Left : Right - Cursor.Position.X, (int)(320 * scale), (int)(800 * scale));
            Bounds = dock == "left" ? new Rectangle(Left, Top, w, Height) : new Rectangle(Right - w, Top, w, Height);
        }
        if (resizing && m.Msg == 0x0202) Capture = false;
        if (resizing && m.Msg == 0x0215)
        {
            resizing = false;
            dockWidth = (int)(Width * 96.0 / DeviceDpi);
            SaveDock();
            Reposition();
        }
        return false;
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
        cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Handle, uCallbackMessage = AppBarMessage, uEdge = dock == "left" ? 0 : 2,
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
