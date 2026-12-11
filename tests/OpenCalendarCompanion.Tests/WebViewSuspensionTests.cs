using System.Runtime.InteropServices;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class WebViewSuspensionTests
{
    [Fact]
    public async Task SuspendsHiddenReadyWebViewAfterSettingVisibleFalseAndResumesOnShow()
    {
        var events = new List<string>();
        var visible = true;
        var suspended = false;
        var timerScheduled = false;

        using var suspension = new WebViewSuspension(
            v => { visible = v; events.Add($"visible:{v}"); },
            () => suspended,
            () =>
            {
                Assert.False(visible);
                events.Add("trySuspend");
                suspended = true;
                return Task.FromResult(true);
            },
            () => { suspended = false; events.Add("resume"); },
            json => events.Add($"post:{json}"),
            () => { timerScheduled = true; events.Add("timer:start"); },
            () => { timerScheduled = false; events.Add("timer:stop"); });

        suspension.MarkHidden();
        Assert.False(timerScheduled);

        suspension.MarkReady();
        Assert.True(timerScheduled);

        Assert.True(await suspension.SuspendNowAsync());
        Assert.True(suspension.IsSleeping);
        Assert.False(visible);

        // Messages while sleeping are deferred and deduplicated without waking the renderer.
        suspension.PostOrQueue("""{"type":"resumed"}""");
        suspension.PostOrQueue("""{"type":"theme","theme":"dark"}""");
        suspension.PostOrQueue("""{"type":"resumed"}""");
        Assert.DoesNotContain(events, e => e.StartsWith("post:"));

        Assert.True(suspension.Resume());
        Assert.False(suspension.IsSleeping);
        Assert.True(visible);
        Assert.Equal(
            [
                "timer:start",
                "timer:stop",
                "visible:False",
                "trySuspend",
                "timer:stop",
                "visible:True",
                "resume",
                """post:{"type":"theme","theme":"dark"}""",
                """post:{"type":"resumed"}""",
            ],
            events);
    }

    [Fact]
    public async Task DefersSuspensionWhileWorkIsInFlightAndSchedulesOnceIdle()
    {
        var timerStarts = 0;
        var timerStops = 0;
        var suspendCalls = 0;

        using var suspension = new WebViewSuspension(
            _ => { },
            () => false,
            () => { suspendCalls++; return Task.FromResult(true); },
            () => { },
            _ => { },
            () => timerStarts++,
            () => timerStops++);

        suspension.MarkReady();
        suspension.BeginWork();
        suspension.MarkHidden();
        Assert.Equal(0, timerStarts);
        Assert.False(await suspension.SuspendNowAsync());
        Assert.Equal(0, suspendCalls);

        suspension.EndWork();
        Assert.Equal(1, timerStarts);
        Assert.True(await suspension.SuspendNowAsync());
        Assert.Equal(1, suspendCalls);
        Assert.True(timerStops >= 2);
    }

    [Fact]
    public async Task ResumeDuringInFlightSuspendRestoresVisibilityAndFlushesMessages()
    {
        var visible = true;
        var nativeSuspended = false;
        var posted = new List<string>();
        var suspendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var suspension = new WebViewSuspension(
            v => visible = v,
            () => nativeSuspended,
            async () =>
            {
                var ok = await suspendGate.Task;
                nativeSuspended = ok;
                return ok;
            },
            () => nativeSuspended = false,
            posted.Add,
            () => { },
            () => { });

        suspension.MarkReady();
        suspension.MarkHidden();
        var suspendTask = suspension.SuspendNowAsync();
        Assert.True(suspension.IsSleeping);
        Assert.False(visible);

        suspension.PostOrQueue("""{"type":"resumed"}""");
        Assert.Empty(posted);

        Assert.True(suspension.Resume());
        Assert.True(visible);
        Assert.Equal(["""{"type":"resumed"}"""], posted);

        // Even if TrySuspendAsync completes with true after Resume was called, the WebView is woken back up.
        suspendGate.SetResult(true);
        Assert.False(await suspendTask);
        Assert.False(suspension.IsSleeping);
        Assert.False(nativeSuspended);
        Assert.True(visible);
    }

    [Fact]
    public async Task FailedOrThrowingSuspendDoesNotDropQueuedMessages()
    {
        var posted = new List<string>();
        var attempt = 0;
        var suspendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var suspension = new WebViewSuspension(
            _ => { },
            () => false,
            () => ++attempt == 1 ? suspendGate.Task : Task.FromException<bool>(new COMException("Invalid state")),
            () => { },
            posted.Add,
            () => { },
            () => { });

        suspension.MarkReady();
        suspension.MarkHidden();
        var first = suspension.SuspendNowAsync();
        suspension.PostOrQueue("""{"type":"refresh"}""");
        suspendGate.SetResult(false);

        Assert.False(await first);
        Assert.False(suspension.IsSleeping);
        Assert.Equal(["""{"type":"refresh"}"""], posted);

        Assert.False(await suspension.SuspendNowAsync());
        Assert.False(suspension.IsSleeping);
    }

    [Fact]
    public async Task OwaUnloadSuspendsOnlyAfterAboutBlankNavigationCompletesAndCancelsOnReload()
    {
        var actions = new List<string>();
        var deferred = new Queue<Action>();
        var suspended = false;

        using var suspension = new WebViewSuspension(
            v => actions.Add($"visible:{v}"),
            () => suspended,
            () => { suspended = true; actions.Add("trySuspend"); return Task.FromResult(true); },
            () => { suspended = false; actions.Add("resume"); },
            _ => { },
            () => { },
            () => { });
        suspension.MarkReady();

        var unload = new OwaUnloadSuspension(suspension, deferred.Enqueue, () => actions.Add("navigate:about:blank"));

        // Starting an unload then reloading before BeginInvoke fires cancels the stale about:blank navigation.
        unload.BeginUnload();
        unload.CancelAndResume();
        deferred.Dequeue()();
        Assert.DoesNotContain("navigate:about:blank", actions);

        // A real unload navigates to about:blank, ignores non-blank completions, then suspends on about:blank.
        unload.BeginUnload();
        deferred.Dequeue()();
        Assert.False(await unload.OnNavigationCompletedAsync("https://outlook.office.com/calendar/", hasPendingTokens: false));
        Assert.False(await unload.OnNavigationCompletedAsync("about:blank", hasPendingTokens: true));
        Assert.True(await unload.OnNavigationCompletedAsync("about:blank", hasPendingTokens: false));
        Assert.True(suspension.IsSleeping);
        Assert.Equal(["visible:True", "navigate:about:blank", "visible:False", "trySuspend"], actions);
    }

    [Fact]
    public void HiddenToolWindowBecomesInvisibleWhileKeepingItsNativeHandle()
    {
        const uint wsPopup = 0x80000000, wsExToolWindow = 0x00000080;
        var hwnd = CreateWindowExW(wsExToolWindow, "STATIC", "HiddenOwaHost", wsPopup, -20000, -20000, 100, 100, 0, 0, 0, 0);
        try
        {
            ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE */);
            Assert.True(IsWindow(hwnd));
            Assert.True(IsWindowVisible(hwnd));

            ShowWindow(hwnd, 0 /* SW_HIDE */);
            Assert.True(IsWindow(hwnd));
            Assert.False(IsWindowVisible(hwnd));
        }
        finally { DestroyWindow(hwnd); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hWnd);
}
