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
//
// Which of those headers are ours is decided by M365Origins, not by "something sent a bearer token":
// the WebView pins its own navigation and a token is only read while a known Outlook page is up.
public sealed class OwaTokenProvider : ITokenProvider, IDisposable
{
    static readonly TimeSpan SignInPromptDelay = TimeSpan.FromSeconds(20);
    // If OWA signed in but never called a service we're waiting for, stop waiting for it.
    static readonly TimeSpan UnavailableDelay = TimeSpan.FromSeconds(45);
    static readonly TimeSpan InitialSuspendDelay = TimeSpan.FromSeconds(2);
    // Records which origins we refused a token from (never the token itself), so a missing cloud host can
    // be reported by the person who hit it. Same switch that opens DevTools.
    readonly DiagnosticLog log;

    readonly CoreWebView2Environment env;
    readonly string owaUrl;
    readonly Form form;
    readonly WebView2 view;
    readonly System.Windows.Forms.Timer idleSuspendTimer;
    readonly WebViewSuspension suspension;
    readonly OwaUnloadSuspension unload;
    readonly Dictionary<string, Captured> tokens = [];
    readonly SignInWaits pending = new();
    internal event Action<string>? SignInBlocked;
    // Who the last token was issued to, or null once that account has been cleared. For the account menu only: never log it.
    internal event Action<string?>? AccountNamed;
    // The tenant of the first token we read this session. See SameTenant.
    string? pinnedTenant;
    // Counts page loads, so a token can be recognised as belonging to a page that is no longer there.
    long tokenEpoch;
    // Counts tokens we have stored, newest last. A wait records the count when it begins and is answered
    // only by something above that number, which is what keeps a token that was already in the cache
    // from being mistaken for the answer to it.
    long captureSeq;
    bool capturedSinceNavigate, signInVisible;

    // One token, and the two numbers that say when it arrived: `Epoch` is the page load that produced it,
    // `Seq` is its place in the order of everything we have captured this session.
    internal readonly record struct Captured(string Token, DateTimeOffset Expires, long Epoch, long Seq);
    System.Windows.Forms.Timer? promptTimer, giveUpTimer;

    // Where the open account keeps its own data. Anything derived from its mailbox belongs here, not in AppInfo.DataFolder.
    public string AccountFolder { get; }

    public OwaTokenProvider(CoreWebView2Environment env, AppInfo app, string accountFolder)
    {
        this.env = env;
        AccountFolder = accountFolder;
        owaUrl = app.OwaUrl;
        log = DiagnosticLog.For(app);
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
        // Every pattern here is anchored to a host M365Origins allows, so a request from anywhere else is
        // never offered to OnRequest at all. See M365Origins.CaptureFilters for why the list lives there.
        foreach (var filter in M365Origins.CaptureFilters())
            cw.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        cw.WebResourceRequested += OnRequest;
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        // Pinning the page to origins we chose is the precondition for trusting "the origin of the
        // page we loaded" as the API source in OnRequest. NavigationStarting only fires for the top
        // document - frames get FrameNavigationStarting, which is deliberately left alone, because
        // silent sign-in uses hidden iframes and cancelling them would break tenants, not attackers.
        // This is registered before the NavigationCompleted handler below on purpose: a navigation we
        // refuse must never reach CoreWebView2.Source, which is what PageOrigin reads.
        cw.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var to) || M365Origins.MayNavigate(to)) return;
            e.Cancel = true;
            log.Line($"Blocked the sign-in window from navigating to {to.GetLeftPart(UriPartial.Authority)}.");
            if (!pending.Block()) return;
            Unload();
            SignInBlocked?.Invoke(SignInWaits.Unsupported);
        };
        cw.NavigationCompleted += async (_, _) =>
        {
            if (form.IsDisposed || view.IsDisposed) return;
            await unload.OnNavigationCompletedAsync(view.CoreWebView2?.Source, pending.Count > 0);
        };
        suspension.MarkReady();
        if (pending.Count == 0) suspension.MarkHidden();
    }

    public string Host { get; private set; } = "https://outlook.office.com";

    // What the sign-in WebView has loaded right now. NavigationStarting guarantees this is one of our
    // own origins, which is the only reason it can act as a trust anchor. While the view sits on
    // about:blank - between loads, after Unload - the configured Outlook URL stands in.
    Uri PageOrigin => Uri.TryCreate(view.CoreWebView2?.Source, UriKind.Absolute, out var src) && src.Scheme == "https"
        ? src : new Uri(owaUrl);

    public void Invalidate(string resource = TokenResource.Outlook) => tokens.Remove(resource);

    public Task<string> GetTokenAsync(string resource = TokenResource.Outlook)
    {
        if (tokens.TryGetValue(resource, out var t) && Usable(t, tokenEpoch, DateTimeOffset.UtcNow))
            return Task.FromResult(t.Token);
        return pending.Request(resource, captureSeq, Load);
    }

    // Is this cached token something we may hand out? Both halves have caused a stuck popup: a token is
    // stale five minutes before its own expiry, and a token from a superseded load belongs to a page
    // that is no longer there - its account may not even be signed in any more.
    internal static bool Usable(Captured captured, long epoch, DateTimeOffset now) =>
        captured.Epoch == epoch && now < captured.Expires - TimeSpan.FromMinutes(5);

    // Did this capture answer the wait, or was it already there when the wait began? A wait started
    // because the cache had nothing usable must not be settled by that same nothing.
    internal static bool Answers(long capturedSeq, long sinceSeq) => capturedSeq > sinceSeq;

    // The audience rule, stated once so it can be read once: a token proven to belong to a different one of
    // our services is refused; a token whose audience we cannot recognise is not. The second half is what
    // keeps sign-in working - see M365Origins.AudienceFor - and it is also a reversal. Refusing anything the
    // allowlist does not name was written down as the safe choice before anybody had seen how many real
    // tokens carry an identifier that appears nowhere in Microsoft's documentation; on this design that
    // choice does not reject attackers, it rejects the tenant.
    internal static bool Refuses(M365Origins.AudienceMatch match) => match == M365Origins.AudienceMatch.Contradicts;

    void Load()
    {
        tokenEpoch++;
        capturedSinceNavigate = false;
        log.Line($"Load {tokenEpoch}: navigating to {owaUrl}.");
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
        pending.AllowRetry();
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

    // Whatever is passed here is the sentence the user reads, word for word: FriendlyError lets only a
    // UserFacingException through unchanged. Write it for someone who has not seen this codebase.
    void FailPending(string message)
    {
        log.Line($"Stopped waiting for a token: {message}. {Why()}");
        promptTimer?.Stop();
        giveUpTimer?.Stop();
        pending.Fail(message);
    }

    internal sealed class SignInWaits
    {
        internal const string Unsupported = "This account requires an unsupported login method. Use Outlook on the web or choose Switch account under System tray and app options.";
        readonly Dictionary<string, (TaskCompletionSource<string> Wait, long SinceSeq)> waits = [];
        bool blocked;
        public int Count => waits.Count;
        public IEnumerable<string> Keys => waits.Keys;

        public bool Block()
        {
            if (blocked) return false;
            blocked = true;
            Fail(Unsupported);
            return true;
        }

        public void AllowRetry() => blocked = false;

        public Task<string> Request(string resource, long sinceSeq, Action load)
        {
            if (blocked) return Task.FromException<string>(new UserFacingException(Unsupported));
            if (waits.TryGetValue(resource, out var waiting)) return waiting.Wait.Task;
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            waits[resource] = (tcs, sinceSeq);
            if (Count == 1) load();
            return tcs.Task;
        }

        public void Fail(string message)
        {
            foreach (var w in waits.Values) w.Wait.TrySetException(new UserFacingException(message));
            waits.Clear();
        }

        public TaskCompletionSource<string>? Take(string resource, long seq)
        {
            if (!waits.TryGetValue(resource, out var w) || !Answers(seq, w.SinceSeq)) return null;
            waits.Remove(resource);
            return w.Wait;
        }
    }

    // Says what was waited for and what actually arrived, which the sentence above cannot: "that service
    // isn't available for this account" is what the user reads, but the app cannot tell "this tenant does not
    // have it" from "Outlook on the web never sent a request I could read a token from". Those are different
    // problems for different people to fix, and the second one is a bug of ours, so the log has to keep them
    // apart.
    internal static string WhyGaveUp(IEnumerable<string> waitingFor, IReadOnlyDictionary<string, Captured> captured, long epoch)
    {
        var produced = captured.Where(kv => kv.Value.Epoch == epoch)
            .Select(kv => $"{kv.Key} #{kv.Value.Seq}").OrderBy(s => s, StringComparer.Ordinal).ToList();
        var missing = waitingFor.Where(r => !captured.TryGetValue(r, out var c) || c.Epoch != epoch)
            .OrderBy(s => s, StringComparer.Ordinal).ToList();
        var producedText = produced.Count > 0 ? string.Join(", ", produced) : "no token at all";
        var missingText = missing.Count > 0 ? $"nothing yet for {string.Join(", ", missing)}" : "everything asked for had arrived";
        return $"This load produced {producedText}; {missingText}.";
    }

    string Why() => WhyGaveUp(pending.Keys.ToList(), tokens, tokenEpoch);

    // What the probe writes for one request: host, first path segment, and whether an Authorization header
    // was on it. Nothing else. The query string goes because that is where an id, an address or a token
    // would be, and so do deeper segments - /v1.0/users/ says what we need to know and
    // /v1.0/users/someone@contoso.com would put a colleague of whoever is signed in into a file that may
    // end up attached to a bug report.
    internal static string ProbeLine(string url, bool authorized)
    {
        var with = authorized ? "with" : "without";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return $"Probe: a request we could not parse ({with} an Authorization header).";
        var first = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return $"Probe: {uri.GetLeftPart(UriPartial.Authority)}{(first is null ? "/" : "/" + first + "/…")} ({with} an Authorization header).";
    }

    public async Task SwitchAccountAsync()
    {
        unload.CancelAndResume();
        view.CoreWebView2.CookieManager.DeleteAllCookies();
        await view.CoreWebView2.Profile.ClearBrowsingDataAsync();
        tokens.Clear();
        pinnedTenant = null; // whoever signs in next is the tenant for this session
        AccountNamed?.Invoke(null);
        ShowForSignIn();
    }

    void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var headers = e.Request.Headers;
        var authorized = headers.Contains("Authorization");
        // Before the early return below, which is the whole point: without a header the request used to
        // vanish from the record, so "no Graph traffic" and "Graph traffic we could not read a token from"
        // were the same observation.
        if (log.ProbeEnabled) log.Line(ProbeLine(e.Request.Uri, authorized));
        if (!authorized) return;
        var auth = headers.GetHeader("Authorization");
        if (string.IsNullOrWhiteSpace(auth)) return;
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) auth = "Bearer " + auth;

        var uri = new Uri(e.Request.Uri);
        var page = PageOrigin;
        var resource = M365Origins.Classify(uri, page);
        if (resource == null)
        {
            // A bearer token addressed to an origin other than the page we loaded is not ours: keep it
            // out of the cache and leave Host alone.
            log.Line($"Ignored an Authorization header sent to {uri.GetLeftPart(UriPartial.Authority)}; we have {page.GetLeftPart(UriPartial.Authority)} loaded.");
            return;
        }
        var claims = JwtClaims.TryRead(auth);
        var tenant = claims?.TenantId;
        if (!SameTenant(pinnedTenant, tenant))
        {
            log.Line($"Ignored a {resource} token issued for tenant {tenant}; this session signed in as {pinnedTenant}.");
            return;
        }
        pinnedTenant ??= tenant;
        // One audience verdict is a reason to refuse, and it is now the measured one: an audience naming a
        // different one of our services means this token was minted for that service and would be replayed
        // here. Unknown stays accepted - see M365Origins.AudienceFor for why the identifiers Entra mints
        // cannot be enumerated from here, and why guessing wrong there means an app that no longer signs in.
        var audience = claims?.Audience;
        var match = claims is { } c ? M365Origins.AudienceFor(resource, c.Audiences) : M365Origins.AudienceMatch.Unknown;
        if (Refuses(match))
        {
            log.Line($"Refused a {resource} token: its audience {audience ?? "(no audience)"} belongs to another service.");
            return;
        }
        // Writing the audience down is how the remaining real service identifiers get collected, because no
        // amount of reading Microsoft's documentation produces them.
        var verdict = claims is null ? "claims unreadable" : $"{audience ?? "(no audience)"}: {match}";
        var captured = new Captured(auth, claims?.ExpiresUtc ?? DateTimeOffset.UtcNow.AddMinutes(45), tokenEpoch, ++captureSeq);
        tokens[resource] = captured;
        // The positive record matters as much as the refusals: without it, a clean run and a run that never
        // reached the page look identical. RequestedSourceKind is written down because it answers a question no
        // test here can - does a token ever arrive from anywhere but the document we loaded? - and there is no
        // other way to find out.
        log.Line($"Captured #{captured.Seq} a {resource} token from {uri.Authority} while on {page.Authority} (requested by {e.RequestedSourceKind}, load {captured.Epoch}, {verdict}).");
        if (M365Origins.ApiBaseFor(uri, page) is { } api) Host = api;
        capturedSinceNavigate = true;
        if (claims?.AccountName is { } name) AccountNamed?.Invoke(name);
        if (pending.Take(resource, captured.Seq) is { } waiting)
        {
            if (pending.Count == 0) Unload();
            waiting.TrySetResult(auth);
        }
    }

    // One sign-in, one tenant. The first token we can read fixes it, and a token minted for a different
    // tenant is refused rather than tried: a second account added inside the same WebView would
    // otherwise end up reading or writing the first tenant's mailbox with its own, narrower token.
    // A token whose claims we cannot read is not evidence of anything, so it neither pins the session
    // nor is refused by it - that is the whole reason this is a separate question from checking the
    // audience, which we cannot do without knowing every audience Microsoft mints for each service.
    internal static bool SameTenant(string? pinned, string? candidate) =>
        pinned == null || candidate == null || string.Equals(pinned, candidate, StringComparison.OrdinalIgnoreCase);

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
