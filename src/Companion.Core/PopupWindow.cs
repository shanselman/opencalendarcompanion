using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace Companion;

// The borderless popup, like the original companion apps. It lives on the taskbar:
// "hidden" means minimized, so its taskbar button (pinnable) is always there. Clicking the
// button restores it right above the button; clicking it again or clicking away minimizes it.
public sealed partial class PopupWindow : Window
{
    const int WM_SIZE = 0x0005, SIZE_RESTORED = 0, SIZE_MINIMIZED = 1;
    const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020, SC_RESTORE = 0xF120;
    const int WM_MOVING = 0x0216, WM_DPICHANGED = 0x02E0;
    const int WM_POWERBROADCAST = 0x0218, PBT_APMRESUMEAUTOMATIC = 0x0012;
    const int WM_HOTKEY = 0x0312;
    const int WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;
    const int WM_NCHITTEST = 0x0084, HTCLIENT = 1;
    const int GWL_STYLE = -16;
    const int WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000, WS_SYSMENU = 0x00080000;
    const int SW_RESTORE = 9;
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    const int DWMWA_CLOAK = 13, DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWCP_DONOTROUND = 1, DWMWCP_ROUND = 2;

    const int PopupWidth = 420, PopupHeight = 720;
    static readonly TimeSpan IdleSuspendDelay = TimeSpan.FromSeconds(3);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly Grid root = new();
    readonly GripBorder resizeGrip = new() { Visibility = Visibility.Collapsed };
    readonly AppInfo app;
    readonly DispatcherQueue dispatcher;
    readonly UISettings uiSettings = new();
    readonly WindowSubclass subclass;
    readonly ShortcutRegistration shortcuts;
    readonly PopupScreenPreference screenPreference = new();
    readonly DispatcherQueueTimer idleSuspendTimer;
    readonly WebViewSuspension suspension;

    CoreWebView2Controller? controller;
    CoreWebView2? webView;
    DateTime lastHidden;
    bool restoring;
    bool wasMinimized;
    bool themeDirty;
    bool micaActive;
    bool closed;

    internal nint Hwnd { get; }
    int DeviceDpi => Win32.GetWindowDpi(Hwnd);
    Rectangle WindowBounds => Win32.GetWindowBounds(Hwnd);

    // Handles the app's own web messages (anything the shared host doesn't): (type, message).
    public Func<string, JsonElement, Task>? AppMessage;
    public Action? SettingsRequested;
    public Action? AccountChanging;

    public PopupWindow(AppInfo app)
    {
        this.app = app;
        dispatcher = DispatcherQueue.GetForCurrentThread();

        Title = app.Name;
        ExtendsContentIntoTitleBar = true;
        root.Children.Add(resizeGrip);
        Content = root;

        Hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.SetIcon(AppIcon.GetIconId());
        AppWindow.IsShownInSwitchers = true;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
            // Keep WS_THICKFRAME via IsResizable=true so Windows 11 preserves the 1px DWM border and shadow
            // when SetBorderAndTitleBar(true, false) is active (microsoft-ui-xaml#7629); WM_NCHITTEST blocks edge drags.
            presenter.IsResizable = true;
        }
        // Explicitly ensure WS_MINIMIZEBOX | WS_SYSMENU for taskbar toggle and clear WS_MAXIMIZEBOX (#75).
        ApplyBorderlessPopupStyle(Hwnd);

        subclass = new WindowSubclass(Hwnd, 1, OnWndProc);
        shortcuts = new ShortcutRegistration(
            (id, shortcut) => RegisterHotKey(Hwnd, id, shortcut.Modifiers | 0x4000, (uint)shortcut.Key),
            id => UnregisterHotKey(Hwnd, id));

        idleSuspendTimer = dispatcher.CreateTimer();
        idleSuspendTimer.Interval = IdleSuspendDelay;
        idleSuspendTimer.IsRepeating = false;
        suspension = new WebViewSuspension(
            visible =>
            {
                if (closed || controller == null) return;
                controller.IsVisible = visible;
                if (visible && themeDirty) ApplyThemeToWebView();
            },
            () => !closed && webView is { IsSuspended: true },
            async () => !closed && webView is { } cw && await cw.TrySuspendAsync(),
            () => { if (!closed && webView is { IsSuspended: true } cw) cw.Resume(); },
            json => { if (!closed) webView?.PostWebMessageAsJson(json); },
            () => { if (!closed) { idleSuspendTimer.Stop(); idleSuspendTimer.Start(); } },
            () => idleSuspendTimer.Stop());
        idleSuspendTimer.Tick += async (_, _) =>
        {
            idleSuspendTimer.Stop();
            await suspension.SuspendNowAsync();
        };

        if (Environment.GetEnvironmentVariable("OCC_PIN") == "1") keepOpen = true;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated && !keepOpen) HidePopup(); };
        Closed += OnWindowClosed;

        uiSettings.AdvancedEffectsEnabledChanged += OnSystemVisualsChanged;
        uiSettings.ColorValuesChanged += OnSystemVisualsChanged;
        InitSidebarGrip();
    }

    // Theme: "system" follows Windows; "light" or "dark" forces the page's prefers-color-scheme.
    // Apps with SeasonalThemes also accept "christmas" (a dark look) and "pride" (rainbow accents that follow Windows).
    string theme = "system";
    public string Theme => theme;

    public void SetTheme(string value)
    {
        theme = value is "light" or "dark" || app.SeasonalThemes && value is "christmas" or "pride" ? value : "system";
        using (var key = Settings) key.SetValue("Theme", theme);
        ApplyBackdrop();
        if (suspension.IsSleeping) themeDirty = true;
        else ApplyThemeToWebView();
        Post(new { type = "theme", theme });
    }

    internal static void ApplyBorderlessPopupStyle(nint hwnd)
    {
        var style = Win32.GetWindowLongPtr(hwnd, GWL_STYLE);
        Win32.SetWindowLongPtr(hwnd, GWL_STYLE, (style | WS_MINIMIZEBOX | WS_SYSMENU) & ~WS_MAXIMIZEBOX);
    }

    internal static bool ShouldUseMica(bool docked, string theme, bool micaSupported, bool transparencyEnabled) =>
        !docked && theme != "christmas" && micaSupported && transparencyEnabled;

    void ApplyBackdrop()
    {
        if (closed) return;
        root.RequestedTheme = theme switch
        {
            "light" => ElementTheme.Light,
            "dark" or "christmas" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        var darkChrome = theme switch
        {
            "light" => false,
            "dark" or "christmas" => true,
            _ => !Win32.IsSystemLightTheme(),
        };
        var darkAttr = darkChrome ? 1 : 0;
        DwmSetWindowAttribute(Hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkAttr, sizeof(int));

        micaActive = ShouldUseMica(Docked, theme, MicaController.IsSupported(), Win32.IsTransparencyEnabled());
        if (micaActive)
        {
            var backdropTheme = darkChrome ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
            if (SystemBackdrop is CompanionMicaBackdrop existing) existing.BackdropTheme = backdropTheme;
            else SystemBackdrop = new CompanionMicaBackdrop { BackdropTheme = backdropTheme };
            root.Background = null;
            if (controller != null) controller.DefaultBackgroundColor = Colors.Transparent;
        }
        else
        {
            SystemBackdrop = null;
            var fallback = FallbackBackgroundColor(darkChrome);
            root.Background = new SolidColorBrush(fallback);
            if (controller != null) controller.DefaultBackgroundColor = fallback;
        }
        UpdateGripColor(darkChrome);
        Post(new { type = "backdrop", mica = micaActive });
    }

    Windows.UI.Color FallbackBackgroundColor(bool darkChrome) => theme == "christmas"
        ? ColorHelper.FromArgb(0xFF, 0x10, 0x26, 0x1A)
        : darkChrome ? ColorHelper.FromArgb(0xFF, 0x29, 0x29, 0x29) : ColorHelper.FromArgb(0xFF, 0xF5, 0xF5, 0xF5);

    void OnSystemVisualsChanged(UISettings sender, object args) =>
        dispatcher.TryEnqueue(() => { if (!closed) ApplyBackdrop(); });

    void ApplyThemeToWebView()
    {
        if (webView is not { } cw) return;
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
        if (!Docked && !Win32.IsIconic(Hwnd)) SetTopMost(!on);
        if (!on) keptBounds = null;
    }

    // Dragging an undocked popup to a new spot turns on Keep open, so it stays where you put it.
    void BeginDrag()
    {
        if (!IsOpen || (Docked && !keepOpen)) return;
        var start = WindowBounds;
        var cursor = Win32.CursorPosition();
        dragStartScreen = DisplayMonitor.FromHandle(Hwnd).Bounds.Location;
        dragOffset = new Point(cursor.X - start.X, cursor.Y - start.Y);
        dragStartDpi = DeviceDpi;
        crossedScreen = false;
        draggingPopup = !Docked;
        ReleaseCapture();
        try
        {
            SendMessage(Hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0); // Windows moves the window until release
        }
        finally { draggingPopup = false; }
        var after = WindowBounds;
        if (!keepOpen && !Docked && after != start)
        {
            SetKeepOpen(true);
            Post(new { type = "keepOpenChanged", on = true });
        }
        if (keepOpen)
        {
            keptBounds = after;
            if (!Docked && after != start) screenPreference.Remember(DisplayMonitor.FromHandle(Hwnd).Bounds.Location);
        }
    }

    bool MoveAcrossScreens(nint lParam)
    {
        var cursor = Win32.CursorPosition();
        var screen = DisplayMonitor.FromPoint(cursor);
        crossedScreen |= screen.Bounds.Location != dragStartScreen;
        if (!crossedScreen) return false;
        var workArea = screen.WorkingArea;
        var monitor = MonitorFromPoint(new POINT { X = cursor.X, Y = cursor.Y }, 2); // MONITOR_DEFAULTTONEAREST
        var result = GetDpiForMonitor(monitor, 0, out var dpi, out _); // MDT_EFFECTIVE_DPI
        if (result != 0)
        {
            Trace.TraceWarning($"Couldn't get the destination monitor DPI (HRESULT 0x{result:X8}).");
            return false;
        }

        var target = PopupDragPlacement.AtCursor(cursor, dragOffset, dragStartDpi, (int)dpi,
            new Size(PopupWidth, PopupHeight), workArea);
        // The native move loop may only move the window, so apply any size change explicitly.
        if (WindowBounds.Size != target.Size || DisplayMonitor.FromHandle(Hwnd).Bounds != screen.Bounds)
        {
            applyingDragBounds = target;
            try { SetWindowBounds(target); }
            finally { applyingDragBounds = null; }
        }
        WriteRectangle(lParam, target);
        return true;
    }

    static void WriteRectangle(nint address, Rectangle bounds) =>
        Marshal.StructureToPtr(new RECT { L = bounds.Left, T = bounds.Top, R = bounds.Right, B = bounds.Bottom }, address, false);

    public bool IsOpen => Win32.IsWindowVisible(Hwnd) && !Win32.IsIconic(Hwnd) && !collapsed && (!Docked || Win32.GetForegroundWindow() == Hwnd);

    public async Task InitAsync(CoreWebView2Environment env)
    {
        Cloak(true);
        AppWindow.MoveAndResize(new RectInt32(-20000, -20000, PopupWidth, PopupHeight));
        AppWindow.Show(false);
        var winRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)Hwnd);
        var controllerOptions = env.CreateCoreWebView2ControllerOptions();
        controllerOptions.DefaultBackgroundColor = Colors.Transparent;
        controller = await env.CreateCoreWebView2ControllerAsync(winRef, controllerOptions);
        controller.IsVisible = true;
        webView = controller.CoreWebView2;
        UpdateWebViewBounds();

        webView.AddWebResourceRequestedFilter($"https://{app.VirtualHost}/*", CoreWebView2WebResourceContext.All);
        webView.WebResourceRequested += (_, e) => e.Response = ServeEmbedded(env, app, e.Request.Uri);
        webView.Settings.AreDefaultContextMenusEnabled = false;
        webView.Settings.IsStatusBarEnabled = false;
        webView.Settings.AreDevToolsEnabled = Debugger.IsAttached || Environment.GetEnvironmentVariable("OCC_DEVTOOLS") == "1";
        webView.Settings.IsZoomControlEnabled = false;
        webView.WebMessageReceived += OnMessage;
        webView.NewWindowRequested += (_, e) => { e.Handled = true; OpenUrl(e.Uri); };
        webView.NavigationCompleted += (_, _) =>
        {
            Post(new { type = "dock", side = dock, autoHide, compact });
            Post(new { type = "theme", theme = Theme });
            Post(new { type = "backdrop", mica = micaActive });
            suspension.MarkReady();
        };
        using (var key = Settings) SetTheme(key.GetValue("Theme") as string ?? "system");
        webView.Navigate($"https://{app.VirtualHost}/index.html");
        MinimizePopup();
        Cloak(false);

        var corner = DWMWCP_ROUND;
        DwmSetWindowAttribute(Hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        LoadShortcut();
        LoadDock();
    }

    void UpdateWebViewBounds()
    {
        if (closed || controller == null) return;
        if (!GetClientRect(Hwnd, out var cr)) return;
        var w = Math.Max(0, cr.R - cr.L);
        var h = Math.Max(0, cr.B - cr.T);
        var gripPx = Docked && !CompactTop ? (int)Math.Round(4 * DeviceDpi / 96.0) : 0;
        var left = Docked && dock == "right" ? gripPx : 0;
        var width = Math.Max(0, w - (Docked && dock is "left" or "right" ? gripPx : 0));
        var height = Math.Max(0, h - (Docked && AtTop && !CompactTop ? gripPx : 0));
        controller.Bounds = new Windows.Foundation.Rect(left, 0, width, height);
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
        return env.CreateWebResourceResponse(stream.AsRandomAccessStream(), 200, "OK", $"Content-Type: {type}; charset=utf-8");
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
        var cursor = Win32.CursorPosition();
        ShowPopup(TaskbarPlacement.TrayAnchor(cursor, TaskbarPlacement.BoundsFor(DisplayMonitor.FromPoint(cursor).Bounds)));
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
        if (TaskbarPlacement.BoundsFor(DisplayMonitor.FromPoint(launchPoint).Bounds)?.Contains(launchPoint) != true && taskbarButton != null)
        {
            try { anchor = await taskbarButton.WaitAsync(TimeSpan.FromMilliseconds(250)) ?? launchPoint; }
            catch (TimeoutException) { }
        }
        if (!IsOpen) ShowPopup(anchor);
    }

    public void ShowPopupFromLauncher()
    {
        var cursor = Win32.CursorPosition();
        var onTaskbar = TaskbarPlacement.BoundsFor(DisplayMonitor.FromPoint(cursor).Bounds)?.Contains(cursor) == true;
        ShowPopup(screenPreference.LauncherAnchor(cursor, onTaskbar));
    }

    // anchor: where the user clicked (taskbar button, tray icon, or the pinned icon that launched us).
    // If it's on the taskbar, the popup opens right next to it; otherwise it goes in the corner.
    public void ShowPopup(Point? anchor = null)
    {
        if (Docked)
        {
            if (!Win32.IsWindowVisible(Hwnd)) AppWindow.Show(false);
            if (Win32.IsIconic(Hwnd)) Win32.ShowWindow(Hwnd, SW_RESTORE);
            SetCollapsed(false);
            Activate();
            Win32.SetForegroundWindow(Hwnd);
            controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            Post(new { type = "shown" });
            return;
        }
        DisplayInfo? keptScreen = null;
        if (keepOpen && keptBounds is { } kept)
        {
            var savedScreen = DisplayMonitor.FromRectangle(kept);
            if (savedScreen.WorkingArea.IntersectsWith(kept)) keptScreen = savedScreen;
        }
        var screen = keptScreen ?? DisplayMonitor.FromPoint(screenPreference.Select(anchor, Win32.CursorPosition()));
        screenPreference.Remember(screen.Bounds.Location);
        var wa = screen.WorkingArea;
        var taskbar = TaskbarPlacement.BoundsFor(screen.Bounds);

        // Cloak while restoring so the window doesn't flash at its old spot or play the restore animation.
        Cloak(true);
        restoring = true;
        if (!Win32.IsWindowVisible(Hwnd)) AppWindow.Show(false);
        if (Win32.IsIconic(Hwnd)) Win32.ShowWindow(Hwnd, SW_RESTORE);
        suspension.Resume();
        // Land on the target monitor first so DeviceDpi is that monitor's when sizing (as the sidebar does).
        AppWindow.Move(new PointInt32(wa.Left, wa.Top));

        var scale = DeviceDpi / 96.0;
        var margin = (int)(12 * scale);
        if (anchor is { } a && taskbar?.Contains(a) == true) lastAnchor = a;
        // No taskbar click to go by (Start menu, hotkey, first open after --background): use the button lookup.
        else if (anchor != null || lastAnchor == null)
            lastAnchor = taskbarButton is { IsCompletedSuccessfully: true, Result: { } button } ? button : null;
        var bounds = keptScreen != null && keptBounds is { } saved ? saved
            : TaskbarPlacement.PopupBounds(screen.Bounds, wa, taskbar, lastAnchor,
                new Size((int)(PopupWidth * scale), (int)(PopupHeight * scale)), margin);

        SetWindowBounds(bounds);
        if (WindowBounds != bounds) SetWindowBounds(bounds); // a kept spot on a monitor with another DPI gets rescaled once by WM_DPICHANGED
        UpdateWebViewBounds();
        SetTopMost(!keepOpen);
        restoring = false;
        Cloak(false);
        Activate();
        Win32.SetForegroundWindow(Hwnd);
        controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        Post(new { type = "shown" });
    }

    public void HidePopup()
    {
        if (Docked) { if (autoHide) SetCollapsed(true); return; }
        if (!IsOpen) return;
        MinimizePopup();
        lastHidden = DateTime.UtcNow;
        suspension.MarkHidden();
    }

    void MinimizePopup() => PopupWindowHiding.Minimize(Hwnd, Win32.GetForegroundWindow() == Hwnd);

    void SetTopMost(bool on) =>
        Win32.SetWindowPos(Hwnd, on ? -1 : -2, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    void SetWindowBounds(Rectangle bounds) =>
        Win32.SetWindowPos(Hwnd, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOZORDER | SWP_NOACTIVATE);

    void Cloak(bool on)
    {
        var v = on ? 1 : 0;
        DwmSetWindowAttribute(Hwnd, DWMWA_CLOAK, ref v, sizeof(int));
    }

    public void RequestRefresh() => Post(new { type = "refresh" });

    public void RequestSettings()
    {
        ShowPopup();
        SettingsRequested?.Invoke();
    }

    public void Post(object message)
    {
        if (webView != null) suspension.PostOrQueue(JsonSerializer.Serialize(message, Json));
    }

    public static string Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    async void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        var type = Str(m, "type");
        switch (type)
        {
            case "join": Join(Str(m, "url")); break;
            case "open": OpenUrl(Str(m, "url")); break;
            case "copy":
                try { if (Str(m, "text").Length > 0) CompanionClipboard.SetText(Str(m, "text")); }
                catch (ExternalException) { } // clipboard held by another app
                break;
            case "mail": OpenUrl(MailtoUrl(Str(m, "to"), Str(m, "subject"))); break;
            case "hide": HidePopup(); break;
            case "dock": SetDock(Str(m, "side"), m.TryGetProperty("autoHide", out var a) && a.GetBoolean()); break;
            case "dockCompact": SetDockCompact(m.TryGetProperty("on", out var c) && c.ValueKind == JsonValueKind.True); break;
            case "peek": PeekDock(m.TryGetProperty("on", out var p) && p.ValueKind == JsonValueKind.True); break;
            case "theme": SetTheme(Str(m, "theme")); break;
            case "keepOpen": SetKeepOpen(m.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True); break;
            case "drag": BeginDrag(); break;
            case "checkUpdates":
                if (!closed) dispatcher.TryEnqueue(() => _ = Updater.CheckAsync(app, interactive: true));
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
        catch (Exception ex) { Post(new { type = "error", id, message = ex.Message }); }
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "mailto" or "msteams")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    nint OnWndProc(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (DockWndProc(msg, wParam, lParam, out var dockResult))
        {
            handled = true;
            return dockResult;
        }
        if (msg == WM_NCHITTEST)
        {
            // Keep WS_THICKFRAME for Windows 11 border + shadow while keeping resizing managed by GripBorder when docked.
            handled = true;
            return HTCLIENT;
        }
        if (msg == WM_MOVING && draggingPopup && MoveAcrossScreens(lParam))
        {
            handled = true;
            return 1;
        }
        // Let WinUI and WebView2 scale normally, but keep the bounds chosen for the current grab point.
        if (msg == WM_DPICHANGED && applyingDragBounds is { } dragBounds)
            WriteRectangle(lParam, dragBounds);
        if (msg == WM_HOTKEY && shortcuts.Id != 0 && wParam == shortcuts.Id)
        {
            if (IsOpen) HidePopup(); else ShowPopup();
            handled = true;
            return 0;
        }
        if (msg == WM_POWERBROADCAST && wParam == PBT_APMRESUMEAUTOMATIC)
            Post(new { type = "resumed" });
        if (msg == WM_SYSCOMMAND)
        {
            var cmd = (int)wParam & 0xFFF0;
            if (cmd == SC_MINIMIZE) { HidePopup(); handled = true; return 0; }
            if (cmd == SC_RESTORE && Win32.IsIconic(Hwnd))
            {
                // Clicking our taskbar button while open first deactivates (minimizes) us,
                // then the taskbar asks to restore. Treat that pair as "close".
                if ((DateTime.UtcNow - lastHidden).TotalMilliseconds >= 300) ShowPopup(Win32.CursorPosition());
                handled = true;
                return 0;
            }
        }
        if (msg == WM_SIZE)
        {
            var state = (int)wParam;
            if (state != SIZE_MINIMIZED) UpdateWebViewBounds();
            // Restored by something other than WM_SYSCOMMAND (e.g. Alt+Tab): put it in the right place.
            if (!restoring && !Docked && wasMinimized && state == SIZE_RESTORED)
                dispatcher.TryEnqueue(ShowPopupFromLauncher);
            else if (!Docked && state == SIZE_MINIMIZED)
                suspension.MarkHidden();
            wasMinimized = state == SIZE_MINIMIZED;
        }
        if (msg is 0x0003 /* WM_MOVE */ or 0x0047 /* WM_WINDOWPOSCHANGED */)
        {
            controller?.NotifyParentWindowPositionChanged();
            if (!Win32.IsIconic(Hwnd)) UpdateWebViewBounds();
        }
        return 0;
    }

    void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (closed) return;
        closed = true;
        uiSettings.AdvancedEffectsEnabledChanged -= OnSystemVisualsChanged;
        uiSettings.ColorValuesChanged -= OnSystemVisualsChanged;
        shortcutWindow?.Close();
        Unregister();
        hoverTimer?.Stop();
        idleSuspendTimer.Stop();
        suspension.Dispose();
        shortcuts.Dispose();
        subclass.Dispose();
        controller?.Close();
        controller = null;
        webView = null;
    }

    sealed class GripBorder : Grid
    {
        public void SetCursor(InputCursor? cursor) => ProtectedCursor = cursor;
    }

    // Wraps MicaController (BaseAlt) with IsInputActive pinned true while visible so Mica keeps
    // its desktop wallpaper tint when focus moves into the WebView2 child HWND or in Keep open mode.
    sealed class CompanionMicaBackdrop : SystemBackdrop
    {
        MicaController? controller;
        SystemBackdropConfiguration? config;
        SystemBackdropTheme backdropTheme = SystemBackdropTheme.Default;

        public SystemBackdropTheme BackdropTheme
        {
            get => backdropTheme;
            set
            {
                backdropTheme = value;
                if (config != null) config.Theme = value;
            }
        }

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            config = new SystemBackdropConfiguration { IsInputActive = true, Theme = backdropTheme };
            controller = new MicaController { Kind = MicaKind.BaseAlt };
            controller.SetSystemBackdropConfiguration(config);
            controller.AddSystemBackdropTarget(connectedTarget);
        }

        protected override void OnDefaultSystemBackdropConfigurationChanged(
            ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
        {
            // Owned directly via BackdropTheme + IsInputActive=true; skipping base avoids
            // WinUI's default configuration table lookup throwing ArgumentException("target").
            if (config != null) config.Theme = backdropTheme;
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
            base.OnTargetDisconnected(disconnectedTarget);
            if (controller != null)
            {
                controller.RemoveSystemBackdropTarget(disconnectedTarget);
                controller.Dispose();
                controller = null;
            }
            config = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern nint SendMessage(nint hWnd, int msg, int wParam, int lParam);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(POINT point, uint flags);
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
    internal const int SwMinimize = 6, SwShowMinNoActive = 7;
    internal const uint SwpNoActivateZOrder = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
    internal static readonly nint HwndNoTopMost = -2, HwndBottom = 1;

    // Minimizing a TopMost window leaves it in the topmost Z-order band, ahead of normal windows in
    // Alt+Tab. Drop WS_EX_TOPMOST and move it to the bottom without disturbing whatever has focus.
    internal static void Minimize(nint handle, bool isForeground) =>
        Minimize(handle, isForeground, SetWindowPos, ShowWindow);

    internal static void Minimize(
        nint handle,
        bool isForeground,
        Func<nint, nint, int, int, int, int, uint, bool> setWindowPos,
        Func<nint, int, bool> showWindow)
    {
        if (isForeground)
        {
            setWindowPos(handle, HwndNoTopMost, 0, 0, 0, 0, SwpNoActivateZOrder);
            showWindow(handle, SwMinimize);
        }
        else
        {
            showWindow(handle, SwShowMinNoActive);
        }
        setWindowPos(handle, HwndBottom, 0, 0, 0, 0, SwpNoActivateZOrder);
    }

    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
}
