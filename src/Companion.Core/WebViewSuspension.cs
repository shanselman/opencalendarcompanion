using System.Runtime.InteropServices;

namespace Companion;

// Suspends an idle, hidden WebView2 so Chromium can pause timers and reclaim renderer memory,
// and cleanly resumes it (flushing any deferred host messages) before it is used again.
internal sealed class WebViewSuspension : IDisposable
{
    readonly Action<bool> setVisible;
    readonly Func<bool> isSuspended;
    readonly Func<Task<bool>> trySuspendAsync;
    readonly Action resume;
    readonly Action<string> postMessage;
    readonly Action scheduleTimer;
    readonly Action stopTimer;

    readonly List<string> pendingMessages = [];
    int generation;
    int inFlightWork;
    bool ready;
    bool hidden;
    bool suspending;
    bool suspended;
    bool disposed;

    public WebViewSuspension(
        Action<bool> setVisible,
        Func<bool> isSuspended,
        Func<Task<bool>> trySuspendAsync,
        Action resume,
        Action<string> postMessage,
        Action scheduleTimer,
        Action stopTimer)
    {
        this.setVisible = setVisible;
        this.isSuspended = isSuspended;
        this.trySuspendAsync = trySuspendAsync;
        this.resume = resume;
        this.postMessage = postMessage;
        this.scheduleTimer = scheduleTimer;
        this.stopTimer = stopTimer;
    }

    public bool IsSleeping => suspended || suspending;

    public void MarkReady()
    {
        if (disposed) return;
        ready = true;
        ScheduleIfIdle();
    }

    public void MarkHidden()
    {
        if (disposed) return;
        hidden = true;
        ScheduleIfIdle();
    }

    public void BeginWork()
    {
        if (disposed) return;
        inFlightWork++;
        stopTimer();
    }

    public void EndWork()
    {
        if (inFlightWork > 0) inFlightWork--;
        if (disposed) return;
        ScheduleIfIdle();
    }

    public async Task<bool> SuspendNowAsync()
    {
        stopTimer();
        if (disposed || !ready || !hidden || inFlightWork > 0 || suspended || suspending) return false;
        suspending = true;
        var current = generation;
        // CoreWebView2.TrySuspendAsync requires CoreWebView2Controller.IsVisible to be false.
        setVisible(false);
        var ok = false;
        try
        {
            ok = await trySuspendAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            ok = false;
        }
        suspending = false;
        if (disposed) return false;
        if (current != generation || !hidden)
        {
            setVisible(true);
            if (isSuspended()) resume();
            suspended = false;
            FlushPending();
            return false;
        }
        suspended = ok;
        if (!ok) FlushPending();
        return ok;
    }

    public bool Resume()
    {
        hidden = false;
        stopTimer();
        generation++;
        var wasSleeping = suspended || suspending;
        suspended = false;
        if (disposed) return false;
        setVisible(true);
        if (wasSleeping || isSuspended()) resume();
        FlushPending();
        return wasSleeping;
    }

    public void PostOrQueue(string json)
    {
        if (disposed) return;
        if (suspended || suspending)
        {
            pendingMessages.Remove(json);
            pendingMessages.Add(json);
            return;
        }
        postMessage(json);
    }

    void ScheduleIfIdle()
    {
        if (ready && hidden && inFlightWork == 0 && !suspended && !suspending) scheduleTimer();
    }

    void FlushPending()
    {
        if (pendingMessages.Count == 0) return;
        var batch = pendingMessages.ToArray();
        pendingMessages.Clear();
        foreach (var json in batch) postMessage(json);
    }

    public void Dispose()
    {
        disposed = true;
        generation++;
        stopTimer();
        pendingMessages.Clear();
    }
}

// Coordinates OwaTokenProvider's two-step unload: navigate to about:blank first to drop OWA's DOM/JS
// heap, then suspend the hidden WebView2 once about:blank finishes loading.
internal sealed class OwaUnloadSuspension
{
    readonly WebViewSuspension suspension;
    readonly Action<Action> defer;
    readonly Action navigateBlank;
    int generation;
    bool awaitingBlank;

    public OwaUnloadSuspension(WebViewSuspension suspension, Action<Action> defer, Action navigateBlank)
    {
        this.suspension = suspension;
        this.defer = defer;
        this.navigateBlank = navigateBlank;
    }

    public void CancelAndResume()
    {
        generation++;
        awaitingBlank = false;
        suspension.Resume();
    }

    public void BeginUnload()
    {
        var current = ++generation;
        awaitingBlank = true;
        defer(() =>
        {
            if (awaitingBlank && current == generation) navigateBlank();
        });
    }

    public Task<bool> OnNavigationCompletedAsync(string? source, bool hasPendingTokens)
    {
        if (!awaitingBlank || hasPendingTokens || !string.Equals(source, "about:blank", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(false);
        awaitingBlank = false;
        suspension.MarkHidden();
        return suspension.SuspendNowAsync();
    }
}
