using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Companion;

// The borderless popup, like the original companion apps. When open it has a pinnable taskbar
// button; clicking away or toggling it hides the window (SW_HIDE) so it stays completely out
// of Alt+Tab while pinned taskbar clicks, the tray icon, and the global hotkey reopen it.
public sealed partial class PopupForm : Form
{
    const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020, SC_RESTORE = 0xF120;
    const int WM_MOVING = 0x0216, WM_DPICHANGED = 0x02E0;
    const int PopupWidth = 420, PopupHeight = 720;
    static readonly TimeSpan IdleSuspendDelay = TimeSpan.FromSeconds(3);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x1F, 0x1F, 0x1F) };
    readonly AppInfo app;
    readonly DiagnosticLog log;
    readonly ShortcutRegistration shortcuts;
    readonly PopupScreenPreference screenPreference = new();
    readonly IRegionalSettingsProvider regional;
    readonly System.Windows.Forms.Timer idleSuspendTimer;
    readonly WebViewSuspension suspension;
    DateTime lastHidden;
    bool restoring;
    bool themeDirty;

    // Handles the app's own web messages (anything the shared host doesn't): (type, message).
    public Func<string, JsonElement, Task>? AppMessage;
    public Action? SettingsRequested;
    public Action? AccountChanging;
    internal Action? RetrySwitchAccount;
    internal ContextMenuStrip? AppOptions;

    public PopupForm(AppInfo app, IRegionalSettingsProvider regional)
    {
        this.app = app;
        this.regional = regional;
        regional.Changed += PostRegionalSettings;
        log = DiagnosticLog.For(app);
        shortcuts = new ShortcutRegistration(
            (id, shortcut) => RegisterHotKey(Handle, id, shortcut.Modifiers | 0x4000, (uint)shortcut.Key),
            id => UnregisterHotKey(Handle, id));
        idleSuspendTimer = new System.Windows.Forms.Timer { Interval = (int)IdleSuspendDelay.TotalMilliseconds };
        suspension = new WebViewSuspension(
            visible =>
            {
                if (view.IsDisposed) return;
                view.Visible = visible;
                if (visible && themeDirty) ApplyThemeToWebView();
            },
            () => !view.IsDisposed && view.CoreWebView2 is { IsSuspended: true },
            async () => !view.IsDisposed && view.CoreWebView2 is { } cw && await cw.TrySuspendAsync(),
            () => { if (!view.IsDisposed && view.CoreWebView2 is { IsSuspended: true } cw) cw.Resume(); },
            json => { if (!view.IsDisposed) view.CoreWebView2?.PostWebMessageAsJson(json); },
            () => { if (!IsDisposed) { idleSuspendTimer.Stop(); idleSuspendTimer.Start(); } },
            () => idleSuspendTimer.Stop());
        idleSuspendTimer.Tick += async (_, _) =>
        {
            idleSuspendTimer.Stop();
            await suspension.SuspendNowAsync();
        };
        Text = app.Name;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        ShowInTaskbar = true;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(0x1F, 0x1F, 0x1F);
        Icon = AppIcon.Get();
        Controls.Add(view);
        if (Environment.GetEnvironmentVariable("OCC_PIN") == "1") keepOpen = true;
        Deactivate += (_, _) => { if (!keepOpen) HidePopup(); };
    }

    // Theme: "system" follows Windows; "light" or "dark" forces the page's prefers-color-scheme.
    // Apps with SeasonalThemes also accept "christmas" (a dark look) and "pride" (rainbow accents that follow Windows).
    string theme = "system";
    public string Theme => theme;

    public void SetTheme(string value)
    {
        theme = value is "light" or "dark" || app.SeasonalThemes && value is "christmas" or "pride" ? value : "system";
        Settings.SetValue("Theme", theme);
        if (suspension.IsSleeping) themeDirty = true;
        else ApplyThemeToWebView();
        Post(new { type = "theme", theme });
    }

    void ApplyThemeToWebView()
    {
        if (view.CoreWebView2 is not { } cw) return;
        themeDirty = false;
        cw.Profile.PreferredColorScheme = theme switch
        {
            "light" => CoreWebView2PreferredColorScheme.Light,
            "dark" or "christmas" => CoreWebView2PreferredColorScheme.Dark,
            _ => CoreWebView2PreferredColorScheme.Auto,
        };
    }

    // Keep open: a normal window that stays put when you click away and can be dragged by its header.
    bool keepOpen;
    Rectangle? keptBounds;
    Point dragStartScreen;
    Point dragOffset;
    int dragStartDpi;
    bool draggingPopup, crossedScreen;
    Rectangle? applyingDragBounds;

    void SetKeepOpen(bool on)
    {
        keepOpen = on;
        if (!Docked && Visible && WindowState != FormWindowState.Minimized) TopMost = !on;
        if (!on) keptBounds = null;
    }

    // Dragging an undocked popup to a new spot turns on Keep open, so it stays where you put it.
    void BeginDrag()
    {
        if (!IsOpen || (Docked && !keepOpen)) return;
        var start = Bounds;
        var cursor = Cursor.Position;
        dragStartScreen = Screen.FromHandle(Handle).Bounds.Location;
        dragOffset = new Point(cursor.X - start.X, cursor.Y - start.Y);
        dragStartDpi = DeviceDpi;
        crossedScreen = false;
        draggingPopup = !Docked;
        ReleaseCapture();
        try
        {
            SendMessage(Handle, 0x00A1, 2, 0); // WM_NCLBUTTONDOWN on HTCAPTION: Windows moves the window until release
        }
        finally { draggingPopup = false; }
        if (!keepOpen && !Docked && Bounds != start)
        {
            SetKeepOpen(true);
            Post(new { type = "keepOpenChanged", on = true });
        }
        if (keepOpen)
        {
            keptBounds = Bounds;
            if (!Docked && Bounds != start) screenPreference.Remember(Screen.FromHandle(Handle).Bounds.Location);
        }
    }

    bool MoveAcrossScreens(ref Message m)
    {
        var cursor = Cursor.Position;
        var screen = Screen.FromPoint(cursor);
        crossedScreen |= screen.Bounds.Location != dragStartScreen;
        if (!crossedScreen) return false;
        var workArea = screen.WorkingArea;
        var monitor = MonitorFromPoint(cursor, 2); // MONITOR_DEFAULTTONEAREST
        var result = GetDpiForMonitor(monitor, 0, out var dpi, out _); // MDT_EFFECTIVE_DPI
        if (result != 0)
        {
            Trace.TraceWarning($"Couldn't get the destination monitor DPI (HRESULT 0x{result:X8}).");
            return false;
        }

        var target = PopupDragPlacement.AtCursor(cursor, dragOffset, dragStartDpi, (int)dpi,
            new Size(PopupWidth, PopupHeight), workArea);
        // The native move loop may only move the window, so apply any size change explicitly.
        if (Size != target.Size || Screen.FromHandle(Handle).Bounds != screen.Bounds)
        {
            applyingDragBounds = target;
            try { Bounds = target; }
            finally { applyingDragBounds = null; }
        }
        WriteRectangle(m.LParam, target);
        m.Result = 1;
        return true;
    }

    static void WriteRectangle(nint address, Rectangle bounds) =>
        Marshal.StructureToPtr(new RECT { L = bounds.Left, T = bounds.Top, R = bounds.Right, B = bounds.Bottom }, address, false);

    // WS_MINIMIZEBOX | WS_SYSMENU let the taskbar button minimize and restore a borderless window;
    // explicitly clear WS_MAXIMIZEBOX (0x00010000, shared with Control's WS_TABSTOP) so Win+Up/Snap cannot maximize it.
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.Style = (cp.Style | 0x00020000 | 0x00080000) & ~0x00010000; return cp; }
    }

    public bool IsOpen => Visible && WindowState != FormWindowState.Minimized && !collapsed && (!Docked || ActiveForm == this);

    public async Task InitAsync(CoreWebView2Environment env)
    {
        Opacity = 0;
        Location = new Point(-20000, -20000);
        Size = new Size(PopupWidth, PopupHeight);
        Show();
        await view.EnsureCoreWebView2Async(env);
        var cw = view.CoreWebView2;
        cw.AddWebResourceRequestedFilter($"https://{app.VirtualHost}/*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) => e.Response = ServeEmbedded(env, app, e.Request.Uri);
        cw.Settings.AreDefaultContextMenusEnabled = false;
        cw.Settings.IsStatusBarEnabled = false;
        cw.Settings.AreDevToolsEnabled = Debugger.IsAttached || log.Enabled;
        cw.Settings.IsZoomControlEnabled = false;
        cw.WebMessageReceived += OnMessage;
        // The bridge can shell-open URLs, write the clipboard, start an update and ask Microsoft for the
        // user's data. Accepting commands only from the document we serve is what keeps that from being a
        // general remote-control interface, and these two pins are what give it meaning: one navigation
        // away would put somebody else's document in a position to issue those commands.
        cw.NavigationStarting += (_, e) => e.Cancel = !IsOwnDocument(e.Uri, app.VirtualHost);
        cw.FrameNavigationStarting += (_, e) => e.Cancel = true; // the UI has no frames; a frame is just a second document that can post
        // Nothing may reach the shell except through an explicit "open" or "join" message, so a window
        // the UI never asked for is swallowed rather than launched. The UI opens no windows: no
        // window.open, no target=_blank, no anchors. The token WebView already does exactly this.
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        cw.NavigationCompleted += (_, _) =>
        {
            Post(new { type = "dock", side = dock, autoHide, compact });
            Post(new { type = "theme", theme = Theme });
            suspension.MarkReady();
        };
        SetTheme(Settings.GetValue("Theme") as string ?? "system");
        cw.Navigate($"https://{app.VirtualHost}/index.html");
        HidePopupWindow();
        Opacity = 1;
        suspension.MarkHidden();

        var corner = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
        LoadShortcut();
        LoadDock();
    }

    static CoreWebView2WebResourceResponse ServeEmbedded(CoreWebView2Environment env, AppInfo app, string url)
    {
        var path = new Uri(url).AbsolutePath.TrimStart('/');
        var stream = app.Resources.GetManifestResourceStream("wwwroot/" + path);
        if (stream == null) return env.CreateWebResourceResponse(null, 404, "Not Found", "");
        var type = Path.GetExtension(path) switch
        {
            ".html" => "text/html", ".css" => "text/css", ".js" => "text/javascript",
            ".svg" => "image/svg+xml", ".png" => "image/png", _ => "application/octet-stream",
        };
        return env.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {type}; charset=utf-8");
    }

    public void Toggle()
    {
        if (IsOpen) { HidePopup(); return; }
        // Clicking the tray icon deactivates (minimizes) us first; don't immediately re-show.
        if ((DateTime.UtcNow - lastHidden).TotalMilliseconds < 300) return;
        ShowPopupFromTray();
    }

    public void ShowPopupFromTray()
    {
        var cursor = Cursor.Position;
        ShowPopup(TaskbarPlacement.TrayAnchor(cursor, TaskbarPlacement.BoundsFor(Screen.FromPoint(cursor).Bounds)));
    }

    Point? lastAnchor;
    // Our pinned taskbar button, looked up once off the UI thread, for opens that don't start from a taskbar click.
    Task<Point?>? taskbarButton;

    public void FindTaskbarButton(Point preferred) => taskbarButton = TaskbarPlacement.FindButtonAsync(preferred, app.AppUserModelId);

    // First open after a cold start. Launched from the pinned button, the cursor is still on it; otherwise
    // (Start menu, shortcut) open above the button if the lookup finds it in time.
    public async Task ShowInitialPopupAsync(Point launchPoint)
    {
        var anchor = launchPoint;
        if (TaskbarPlacement.BoundsFor(Screen.FromPoint(launchPoint).Bounds)?.Contains(launchPoint) != true && taskbarButton != null)
        {
            try { anchor = await taskbarButton.WaitAsync(TimeSpan.FromMilliseconds(250)) ?? launchPoint; }
            catch (TimeoutException) { }
        }
        if (!IsOpen) ShowPopup(anchor);
    }

    public void ShowPopupFromLauncher()
    {
        if (IsOpen) { HidePopup(); return; }
        // Clicking a pinned taskbar button while open deactivates (hides) us on mouse-down; if Explorer
        // also launches a second instance on mouse-up, don't immediately re-show.
        if ((DateTime.UtcNow - lastHidden).TotalMilliseconds < 300) return;
        var cursor = Cursor.Position;
        var onTaskbar = TaskbarPlacement.BoundsFor(Screen.FromPoint(cursor).Bounds)?.Contains(cursor) == true;
        ShowPopup(screenPreference.LauncherAnchor(cursor, onTaskbar));
    }

    // anchor: where the user clicked (taskbar button, tray icon, or the pinned icon that launched us).
    // If it's on the taskbar, the popup opens right next to it; otherwise it goes in the corner.
    public void ShowPopup(Point? anchor = null)
    {
        if (Docked)
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            SetCollapsed(false);
            Activate();
            view.Focus();
            Post(new { type = "shown" });
            return;
        }
        var keptScreen = keepOpen && keptBounds is { } kept
            && Screen.FromRectangle(kept) is { } savedScreen && savedScreen.WorkingArea.IntersectsWith(kept)
            ? savedScreen : null;
        var screen = keptScreen ?? Screen.FromPoint(screenPreference.Select(anchor, Cursor.Position));
        screenPreference.Remember(screen.Bounds.Location);
        var wa = screen.WorkingArea;
        var taskbar = TaskbarPlacement.BoundsFor(screen.Bounds);

        // Cloak while restoring so the window doesn't flash at its old spot or play the restore animation.
        Cloak(true);
        restoring = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        suspension.Resume();
        // Land on the target monitor first so DeviceDpi is that monitor's when sizing (as the sidebar does).
        Location = wa.Location;

        var scale = DeviceDpi / 96.0;
        var margin = (int)(12 * scale);
        if (anchor is { } a && taskbar?.Contains(a) == true) lastAnchor = a;
        // No taskbar click to go by (Start menu, hotkey, first open after --background): use the button lookup.
        else if (anchor != null || lastAnchor == null)
            lastAnchor = taskbarButton is { IsCompletedSuccessfully: true, Result: { } button } ? button : null;
        var bounds = keptScreen != null && keptBounds is { } saved ? saved
            : TaskbarPlacement.PopupBounds(screen.Bounds, wa, taskbar, lastAnchor,
                new Size((int)(PopupWidth * scale), (int)(PopupHeight * scale)), margin);

        Bounds = bounds;
        if (Bounds != bounds) Bounds = bounds; // a kept spot on a monitor with another DPI gets rescaled once by WM_DPICHANGED
        TopMost = !keepOpen;
        restoring = false;
        Cloak(false);
        Activate();
        view.Focus();
        Post(new { type = "shown" });
    }

    public void HidePopup()
    {
        if (Docked) { if (autoHide) SetCollapsed(true); return; }
        if (!IsOpen) return;
        HidePopupWindow();
        lastHidden = DateTime.UtcNow;
        suspension.MarkHidden();
    }

    void HidePopupWindow() => PopupWindowHiding.Hide(Handle, GetForegroundWindow() == Handle, Hide);

    void Cloak(bool on)
    {
        var v = on ? 1 : 0;
        DwmSetWindowAttribute(Handle, 13, ref v, sizeof(int)); // DWMWA_CLOAK
    }

    FormWindowState lastState;

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Restored by something other than WM_SYSCOMMAND (e.g. Alt+Tab): put it in the right place.
        if (!restoring && !Docked && lastState == FormWindowState.Minimized && WindowState == FormWindowState.Normal)
            BeginInvoke(ShowPopupFromLauncher);
        else if (!Docked && WindowState == FormWindowState.Minimized)
            suspension.MarkHidden();
        lastState = WindowState;
    }

    void PostRegionalSettings(RegionalSettings settings) => Post(new
    {
        type = "regional",
        localeName = settings.LocaleName,
        firstDayOfWeek = (int)settings.FirstDayOfWeek,
        uses24HourClock = settings.Uses24HourClock,
    });

    public void RequestRefresh(bool accountSwitched = false) => Post(new { type = "refresh", accountSwitched });

    public void RequestSettings()
    {
        ShowPopup();
        SettingsRequested?.Invoke();
    }

    public void Post(object message)
    {
        if (view.CoreWebView2 != null) suspension.PostOrQueue(JsonSerializer.Serialize(message, Json));
    }

    public static string Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // The popup serves exactly one origin, and only documents from that origin may drive the app.
    // Compared by authority rather than by prefix, so neither "app.x.evil.test" nor the credential trick
    // "app.x@evil.test" qualifies.
    internal static bool IsOwnDocument(string? url, string virtualHost) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
        && uri.Authority.Equals(virtualHost, StringComparison.OrdinalIgnoreCase);

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // Before anything is read out of the message: this switch now covers dock, theme, keepOpen, drag
        // and checkUpdates on top of join, open, copy and mail, and none of them mean anything outside the
        // UI we serve.
        if (!IsOwnDocument(e.Source, app.VirtualHost))
        {
            // Loud in the debugger and under OCC_DEVTOOLS, silent otherwise: if a WebView2 version ever
            // reports Source differently than we expect, the app would look dead rather than odd.
            log.Line($"Ignored a web message from {e.Source}.");
            return;
        }
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        var type = Str(m, "type");
        switch (type)
        {
            case "join": Join(Str(m, "url")); break;
            case "open": OpenUrl(Str(m, "url")); break;
            case "copy":
                try { if (Str(m, "text").Length > 0) Clipboard.SetText(Str(m, "text")); }
                catch (ExternalException) { } // clipboard held by another app
                break;
            case "mail": OpenUrl(MailtoUrl(Str(m, "to"), Str(m, "subject"))); break;
            case "hide": HidePopup(); break;
            case "retrySwitchAccount": RetrySwitchAccount?.Invoke(); break;
            case "appOptions":
                AppOptions?.Show(this, new Point(ClientSize.Width - LogicalToDeviceUnits(12), LogicalToDeviceUnits(40)),
                    ToolStripDropDownDirection.BelowLeft);
                break;
            case "dock": SetDock(Str(m, "side"), m.TryGetProperty("autoHide", out var a) && a.GetBoolean()); break;
            case "dockCompact": SetDockCompact(m.TryGetProperty("on", out var c) && c.ValueKind == JsonValueKind.True); break;
            case "peek": PeekDock(m.TryGetProperty("on", out var p) && p.ValueKind == JsonValueKind.True); break;
            case "getRegionalSettings": PostRegionalSettings(regional.Current); break;
            case "theme": SetTheme(Str(m, "theme")); break;
            case "keepOpen": SetKeepOpen(m.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True); break;
            case "drag": BeginDrag(); break;
            // The page can start an interactive update check, and "interactive" is also the one condition that
            // lets OCC_ALLOW_UNSIGNED_UPDATES apply at all (Updater.ValidateArchive). So this is the single
            // place where a message from the UI can reach a signature decision, which is worth saying out
            // loud: the variable still has to be in this user's environment first, which takes a shell on the
            // machine, and the only document allowed to send this message is the one this app serves - see
            // IsOwnDocument at the top of this method.
            case "checkUpdates":
                if (!IsDisposed && IsHandleCreated) BeginInvoke(() => _ = Updater.CheckAsync(app, interactive: true));
                break;
            default:
                if (AppMessage != null)
                {
                    suspension.BeginWork();
                    try { await AppMessage(type, m.Clone()); }
                    finally { suspension.EndWork(); }
                }
                break;
        }
    }

    // Replies to a {type, id} request with {type:"data", id, ...result} or {type:"error", id, message}.
    public async Task ReplyAsync(JsonElement m, Func<Task<object>> work)
    {
        var id = m.TryGetProperty("id", out var v) ? v.GetInt32() : 0;
        try { Post(new { type = "data", id, data = await work() }); }
        catch (Exception ex)
        {
            // The page shows this string, so it gets a sentence a person can act on rather than our
            // exception text; the detail is kept where a developer can still see it.
            Debug.WriteLine(ex);
            Post(new { type = "error", id, message = FriendlyError.Message(ex) });
        }
    }

    public static void Join(string url)
    {
        // Prefer the Teams desktop client when it's installed; otherwise the browser handles it.
        if (url.StartsWith("https://teams.microsoft.com/", StringComparison.OrdinalIgnoreCase) && Registry.ClassesRoot.OpenSubKey("msteams") != null)
            url = "msteams:" + url["https:".Length..];
        OpenUrl(url);
    }

    internal static string MailtoUrl(string to, string subject) =>
        "mailto:" + Uri.EscapeDataString(to).Replace("%40", "@", StringComparison.OrdinalIgnoreCase) +
        "?subject=" + Uri.EscapeDataString(subject);

    public static void OpenUrl(string url)
    {
        if (!IsOpenableUrl(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // Only schemes that mean "hand this to the app the user already chose". UseShellExecute hands
    // whatever it is given to the shell, and the shell also understands file: and bare paths, so the
    // scheme check is the only thing between a URL-shaped string and an executable.
    internal static bool IsOpenableUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "mailto" or "msteams";

    protected override void WndProc(ref Message m)
    {
        if (DockWndProc(ref m)) return;
        if (RegionalSettingsProvider.IsRegionalChange(m.Msg, m.LParam)) regional.Refresh();
        if (m.Msg == WM_MOVING && draggingPopup && MoveAcrossScreens(ref m)) return;
        // Let WinForms and WebView2 scale normally, but keep the bounds chosen for the current grab point.
        if (m.Msg == WM_DPICHANGED && applyingDragBounds is { } dragBounds) WriteRectangle(m.LParam, dragBounds);
        if (m.Msg == 0x0312 && shortcuts.Id != 0 && m.WParam == shortcuts.Id) { if (IsOpen) HidePopup(); else ShowPopup(); return; } // WM_HOTKEY
        if (m.Msg == 0x0218 && m.WParam == 0x0012) Post(new { type = "resumed" }); // PBT_APMRESUMEAUTOMATIC
        if (m.Msg == WM_SYSCOMMAND)
        {
            var cmd = (int)m.WParam & 0xFFF0;
            if (cmd == SC_MINIMIZE) { HidePopup(); return; }
            if (cmd == SC_RESTORE && WindowState == FormWindowState.Minimized)
            {
                // Clicking our taskbar button while open first deactivates (minimizes) us,
                // then the taskbar asks to restore. Treat that pair as "close".
                if ((DateTime.UtcNow - lastHidden).TotalMilliseconds >= 300) ShowPopup(Cursor.Position);
                return;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        suspension.Dispose();
        shortcuts.Dispose();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            regional.Changed -= PostRegionalSettings;
            suspension.Dispose();
            idleSuspendTimer.Dispose();
            hover.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}

internal static class PopupDragPlacement
{
    internal static Rectangle AtCursor(Point cursor, Point offset, int sourceDpi, int targetDpi, Size logicalSize, Rectangle workArea)
    {
        var width = Math.Min(Scale(logicalSize.Width, 96), workArea.Width);
        var height = Math.Min(Scale(logicalSize.Height, 96), workArea.Height);
        var x = Math.Clamp(cursor.X - Scale(offset.X, sourceDpi), workArea.Left, workArea.Right - width);
        var y = Math.Clamp(cursor.Y - Scale(offset.Y, sourceDpi), workArea.Top, workArea.Bottom - height);
        return new Rectangle(x, y, width, height);

        int Scale(int value, int fromDpi) => (int)Math.Round(value * (double)targetDpi / fromDpi);
    }
}

internal sealed class PopupScreenPreference
{
    Point? lastScreenPoint;

    internal Point? LauncherAnchor(Point cursor, bool onTaskbar = false) =>
        onTaskbar || lastScreenPoint is null ? cursor : null;
    internal Point Select(Point? anchor, Point cursor) => anchor ?? lastScreenPoint ?? cursor;
    internal void Remember(Point screenPoint) => lastScreenPoint = screenPoint;
}

internal static class PopupWindowHiding
{
    internal const uint SwpNoActivateZOrder = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
    internal static readonly nint HwndNoTopMost = -2;

    // Hiding the window (SW_HIDE via Form.Hide) removes it completely from Alt+Tab, unlike minimizing.
    // Drop WS_EX_TOPMOST first when dismissing from the foreground so Windows returns focus cleanly.
    internal static void Hide(nint handle, bool isForeground, Action hideForm) =>
        Hide(handle, isForeground, SetWindowPos, hideForm);

    internal static void Hide(
        nint handle,
        bool isForeground,
        Func<nint, nint, int, int, int, int, uint, bool> setWindowPos,
        Action hideForm)
    {
        if (isForeground) setWindowPos(handle, HwndNoTopMost, 0, 0, 0, 0, SwpNoActivateZOrder);
        hideForm();
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
}
