using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinRT.Interop;

namespace Companion;

public static class TokenResource
{
    public const string Outlook = "outlook";
    public const string Graph = "graph";
    public const string Presence = "presence";
}

public interface ITokenProvider
{
    string Host { get; }
    Task<string> GetTokenAsync(string resource = TokenResource.Outlook);
    void Invalidate(string resource = TokenResource.Outlook);
}

// Gets access tokens by letting Outlook on the web sign in (via Windows SSO) inside a WebView2 we
// host, then reading the Authorization headers OWA itself sends to Outlook, Microsoft Graph and
// Teams presence. Tokens are only ever held in memory and are never written to disk or logged.
public sealed class OwaTokenProvider : ITokenProvider, IDisposable
{
    static readonly TimeSpan SignInPromptDelay = TimeSpan.FromSeconds(20);
    // If OWA signed in but never called a service we're waiting for, stop waiting for it.
    static readonly TimeSpan UnavailableDelay = TimeSpan.FromSeconds(45);
    static readonly TimeSpan InitialSuspendDelay = TimeSpan.FromSeconds(2);
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;

    readonly CoreWebView2Environment env;
    readonly string owaUrl;
    readonly Window window;
    readonly nint hwnd;
    readonly WindowSubclass subclass;
    readonly DispatcherQueue dispatcher;
    readonly DispatcherQueueTimer idleSuspendTimer;
    readonly WebViewSuspension suspension;
    readonly OwaUnloadSuspension unload;
    readonly Dictionary<string, (string Token, DateTimeOffset Expires)> tokens = [];
    readonly Dictionary<string, TaskCompletionSource<string>> pending = [];
    CoreWebView2Controller? controller;
    CoreWebView2? webView;
    bool capturedSinceNavigate, signInVisible, disposed;
    DispatcherQueueTimer? promptTimer, giveUpTimer;

    public OwaTokenProvider(CoreWebView2Environment env, AppInfo app)
    {
        this.env = env;
        owaUrl = app.OwaUrl;
        dispatcher = DispatcherQueue.GetForCurrentThread();
        window = new Window
        {
            Title = $"Sign in to Microsoft 365 - {app.Name}",
        };
        hwnd = WindowNative.GetWindowHandle(window);
        window.AppWindow.SetIcon(AppIcon.GetIconId());
        window.AppWindow.IsShownInSwitchers = false;
        // WS_EX_TOOLWINDOW: keep out of Alt+Tab even during brief offscreen init.
        Win32.SetWindowLongPtr(hwnd, GWL_EXSTYLE, Win32.GetWindowLongPtr(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        window.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 900, 760));
        subclass = new WindowSubclass(hwnd, 2, OnWndProc);

        idleSuspendTimer = dispatcher.CreateTimer();
        idleSuspendTimer.Interval = InitialSuspendDelay;
        idleSuspendTimer.IsRepeating = false;
        suspension = new WebViewSuspension(
            visible => { if (!disposed && controller != null) controller.IsVisible = visible; },
            () => !disposed && webView is { IsSuspended: true },
            async () => !disposed && webView is { } cw && await cw.TrySuspendAsync(),
            () => { if (!disposed && webView is { IsSuspended: true } cw) cw.Resume(); },
            _ => { },
            () => { if (!disposed) { idleSuspendTimer.Stop(); idleSuspendTimer.Start(); } },
            () => idleSuspendTimer.Stop());
        idleSuspendTimer.Tick += async (_, _) =>
        {
            idleSuspendTimer.Stop();
            await suspension.SuspendNowAsync();
        };
        unload = new OwaUnloadSuspension(
            suspension,
            action => { if (!disposed) dispatcher.TryEnqueue(() => { if (!disposed) action(); }); },
            () => { if (!disposed) webView?.Navigate("about:blank"); });
        window.AppWindow.Closing += (_, e) =>
        {
            if (disposed) return;
            e.Cancel = true;
            // The user gave up on signing in: fail the waits so the UI can offer "Try again".
            FailPending("Sign-in was cancelled.");
            Unload();
        };
    }

    public async Task InitAsync()
    {
        Cloak(true);
        window.AppWindow.Show(false);
        var winRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)hwnd);
        controller = await env.CreateCoreWebView2ControllerAsync(winRef);
        controller.IsVisible = true;
        webView = controller.CoreWebView2;
        UpdateBounds();
        // Hide once WebView2 has its native host handle so no WS_VISIBLE window lingers offscreen.
        if (!signInVisible)
        {
            HideWindow();
            Cloak(false);
        }
        foreach (var filter in new[] { "*/owa/service.svc*", "*/api/v2.0/*", "*/search/api/*", "https://graph.microsoft.com/*", "https://presence.teams.microsoft.com/*" })
            webView.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        webView.WebResourceRequested += OnRequest;
        webView.NewWindowRequested += (_, e) => e.Handled = true;
        webView.NavigationCompleted += async (_, _) =>
        {
            if (disposed) return;
            await unload.OnNavigationCompletedAsync(webView?.Source, pending.Count > 0);
        };
        suspension.MarkReady();
        if (pending.Count == 0) suspension.MarkHidden();
    }

    nint OnWndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg is 0x0005 /* WM_SIZE */ or 0x0003 /* WM_MOVE */)
        {
            UpdateBounds();
            controller?.NotifyParentWindowPositionChanged();
        }
        return 0;
    }

    void UpdateBounds()
    {
        if (disposed || controller == null || !GetClientRect(hwnd, out var cr)) return;
        controller.Bounds = new Windows.Foundation.Rect(0, 0, Math.Max(0, cr.R - cr.L), Math.Max(0, cr.B - cr.T));
    }

    public string Host { get; private set; } = "https://outlook.office.com";

    public void Invalidate(string resource = TokenResource.Outlook) => tokens.Remove(resource);

    public Task<string> GetTokenAsync(string resource = TokenResource.Outlook)
    {
        if (tokens.TryGetValue(resource, out var t) && DateTimeOffset.UtcNow < t.Expires - TimeSpan.FromMinutes(5))
            return Task.FromResult(t.Token);
        if (pending.TryGetValue(resource, out var waiting)) return waiting.Task;
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[resource] = tcs;
        if (pending.Count == 1) Load();
        return tcs.Task;
    }

    void Load()
    {
        capturedSinceNavigate = false;
        unload.CancelAndResume();
        webView?.Navigate(owaUrl);
        promptTimer?.Stop();
        promptTimer = dispatcher.CreateTimer();
        promptTimer.Interval = SignInPromptDelay;
        promptTimer.IsRepeating = false;
        promptTimer.Tick += (_, _) => { promptTimer!.Stop(); if (pending.Count > 0 && !capturedSinceNavigate) ShowForSignIn(); };
        promptTimer.Start();
        giveUpTimer?.Stop();
        giveUpTimer = dispatcher.CreateTimer();
        giveUpTimer.Interval = UnavailableDelay;
        giveUpTimer.IsRepeating = false;
        giveUpTimer.Tick += (_, _) =>
        {
            giveUpTimer!.Stop();
            if (capturedSinceNavigate) { FailPending("That service isn't available for this account."); Unload(); }
        };
        giveUpTimer.Start();
    }

    public void ShowForSignIn()
    {
        signInVisible = true;
        unload.CancelAndResume();
        var wa = DisplayMonitor.Primary().WorkingArea;
        Cloak(false);
        window.AppWindow.MoveAndResize(new RectInt32(wa.Left + (wa.Width - 900) / 2, wa.Top + (wa.Height - 760) / 2, 900, 760));
        window.AppWindow.Show(true);
        UpdateBounds();
        window.Activate();
        controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        if (pending.Count == 0) GetTokenAsync();
    }

    void HideWindow()
    {
        signInVisible = false;
        window.AppWindow.Hide();
    }

    void Cloak(bool on)
    {
        var v = on ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 13, ref v, sizeof(int));
    }

    // Free OWA's memory and suspend the hidden renderer once about:blank loads; we'll wake it again near token expiry.
    void Unload()
    {
        promptTimer?.Stop();
        giveUpTimer?.Stop();
        HideWindow();
        unload.BeginUnload();
    }

    void FailPending(string message)
    {
        var waits = pending.Values.ToList();
        pending.Clear();
        promptTimer?.Stop();
        giveUpTimer?.Stop();
        foreach (var w in waits) w.TrySetException(new InvalidOperationException(message));
    }

    public async Task SwitchAccountAsync()
    {
        unload.CancelAndResume();
        if (webView != null)
        {
            webView.CookieManager.DeleteAllCookies();
            await webView.Profile.ClearBrowsingDataAsync();
        }
        tokens.Clear();
        ShowForSignIn();
    }

    void OnRequest(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var headers = e.Request.Headers;
        if (!headers.Contains("Authorization")) return;
        var auth = headers.GetHeader("Authorization");
        if (string.IsNullOrWhiteSpace(auth)) return;
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) auth = "Bearer " + auth;

        var uri = new Uri(e.Request.Uri);
        var resource = ResourceFor(uri);
        tokens[resource] = (auth, ReadExpiry(auth) ?? DateTimeOffset.UtcNow.AddMinutes(45));
        if (resource == TokenResource.Outlook) Host = uri.GetLeftPart(UriPartial.Authority);
        capturedSinceNavigate = true;
        if (pending.Remove(resource, out var waiting))
        {
            if (pending.Count == 0) Unload();
            waiting.TrySetResult(auth);
        }
    }

    internal static string ResourceFor(Uri uri) => uri.Host.ToLowerInvariant() switch
    {
        "graph.microsoft.com" => TokenResource.Graph,
        "presence.teams.microsoft.com" => TokenResource.Presence,
        _ => TokenResource.Outlook,
    };

    static DateTimeOffset? ReadExpiry(string bearer)
    {
        try
        {
            var parts = bearer["Bearer ".Length..].Split('.');
            if (parts.Length < 2) return null;
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            return doc.RootElement.TryGetProperty("exp", out var exp) ? DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()) : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        suspension.Dispose();
        idleSuspendTimer.Stop();
        promptTimer?.Stop();
        giveUpTimer?.Stop();
        subclass.Dispose();
        controller?.Close();
        controller = null;
        webView = null;
        try { window.Close(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hWnd, out RECT lpRect);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
}
