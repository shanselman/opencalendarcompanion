using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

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

    readonly CoreWebView2Environment env;
    readonly string owaUrl;
    readonly Form form;
    readonly WebView2 view;
    readonly System.Windows.Forms.Timer idleSuspendTimer;
    readonly WebViewSuspension suspension;
    readonly OwaUnloadSuspension unload;
    readonly Dictionary<string, (string Token, DateTimeOffset Expires)> tokens = [];
    readonly Dictionary<string, TaskCompletionSource<string>> pending = [];
    bool capturedSinceNavigate, signInVisible;
    System.Windows.Forms.Timer? promptTimer, giveUpTimer;

    public OwaTokenProvider(CoreWebView2Environment env, AppInfo app)
    {
        this.env = env;
        owaUrl = app.OwaUrl;
        form = new HiddenForm
        {
            Text = $"Sign in to Microsoft 365 - {app.Name}",
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-20000, -20000),
            Size = new Size(900, 760),
            Opacity = 0,
            Icon = AppIcon.Get(),
        };
        view = new WebView2 { Dock = DockStyle.Fill };
        form.Controls.Add(view);
        idleSuspendTimer = new System.Windows.Forms.Timer { Interval = (int)InitialSuspendDelay.TotalMilliseconds };
        suspension = new WebViewSuspension(
            visible => { if (!view.IsDisposed) view.Visible = visible; },
            () => !view.IsDisposed && view.CoreWebView2 is { IsSuspended: true },
            async () => !view.IsDisposed && view.CoreWebView2 is { } cw && await cw.TrySuspendAsync(),
            () => { if (!view.IsDisposed && view.CoreWebView2 is { IsSuspended: true } cw) cw.Resume(); },
            _ => { },
            () => { if (!form.IsDisposed) { idleSuspendTimer.Stop(); idleSuspendTimer.Start(); } },
            () => idleSuspendTimer.Stop());
        idleSuspendTimer.Tick += async (_, _) =>
        {
            idleSuspendTimer.Stop();
            await suspension.SuspendNowAsync();
        };
        unload = new OwaUnloadSuspension(
            suspension,
            action => { if (!form.IsDisposed && form.IsHandleCreated) form.BeginInvoke(action); },
            () => { if (!view.IsDisposed) view.CoreWebView2?.Navigate("about:blank"); });
        form.FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            // The user gave up on signing in: fail the waits so the UI can offer "Try again".
            FailPending("Sign-in was cancelled.");
            Unload();
        };
    }

    public async Task InitAsync()
    {
        form.Show();
        await view.EnsureCoreWebView2Async(env);
        // Hide once WebView2 has its native host handle so no WS_VISIBLE window lingers offscreen.
        if (!signInVisible)
        {
            form.Opacity = 1;
            HideForm();
        }
        var cw = view.CoreWebView2;
        foreach (var filter in new[] { "*/owa/service.svc*", "*/api/v2.0/*", "*/search/api/*", "https://graph.microsoft.com/*", "https://presence.teams.microsoft.com/*" })
            cw.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        cw.WebResourceRequested += OnRequest;
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        cw.NavigationCompleted += async (_, _) =>
        {
            if (form.IsDisposed || view.IsDisposed) return;
            await unload.OnNavigationCompletedAsync(view.CoreWebView2?.Source, pending.Count > 0);
        };
        suspension.MarkReady();
        if (pending.Count == 0) suspension.MarkHidden();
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
        view.CoreWebView2.Navigate(owaUrl);
        promptTimer?.Dispose();
        promptTimer = new System.Windows.Forms.Timer { Interval = (int)SignInPromptDelay.TotalMilliseconds };
        promptTimer.Tick += (_, _) => { promptTimer!.Stop(); if (pending.Count > 0 && !capturedSinceNavigate) ShowForSignIn(); };
        promptTimer.Start();
        giveUpTimer?.Dispose();
        giveUpTimer = new System.Windows.Forms.Timer { Interval = (int)UnavailableDelay.TotalMilliseconds };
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
        var wa = Screen.PrimaryScreen!.WorkingArea;
        form.Opacity = 1;
        form.Location = new Point(wa.Left + (wa.Width - form.Width) / 2, wa.Top + (wa.Height - form.Height) / 2);
        form.FormBorderStyle = FormBorderStyle.Sizable;
        form.Show();
        form.Activate();
        if (pending.Count == 0) GetTokenAsync();
    }

    void HideForm()
    {
        signInVisible = false;
        form.Hide();
    }

    // Free OWA's memory and suspend the hidden renderer once about:blank loads; we'll wake it again near token expiry.
    void Unload()
    {
        promptTimer?.Stop();
        giveUpTimer?.Stop();
        HideForm();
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
        view.CoreWebView2.CookieManager.DeleteAllCookies();
        await view.CoreWebView2.Profile.ClearBrowsingDataAsync();
        tokens.Clear();
        ShowForSignIn();
    }

    void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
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

    public void Dispose() { suspension.Dispose(); idleSuspendTimer.Dispose(); promptTimer?.Dispose(); giveUpTimer?.Dispose(); form.Dispose(); }

    internal sealed class HiddenForm : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // WS_EX_TOOLWINDOW: keep out of Alt+Tab
        }
    }
}
