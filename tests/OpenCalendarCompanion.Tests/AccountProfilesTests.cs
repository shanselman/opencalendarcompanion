using System.Text;
using System.Windows.Forms;
using Companion;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public sealed class AccountProfilesTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    readonly AccountProfiles accounts;

    public AccountProfilesTests() => accounts = new AccountProfiles(root);
    public void Dispose() => Directory.Delete(root, true);

    void ExistingSignIn() => Directory.CreateDirectory(Path.Combine(root, "EBWebView"));

    [Fact]
    public void UpgradingKeepsUsingTheExistingFolder()
    {
        ExistingSignIn();

        Assert.Equal(AccountProfiles.Original, accounts.Active);
        Assert.Equal([1], accounts.Ids);
        Assert.Equal(root, accounts.Folder(accounts.Active));
    }

    [Fact]
    public void ARestartOpensTheSelectedAccount()
    {
        ExistingSignIn();
        var second = accounts.Add();
        Assert.Equal(1, accounts.Active); // adding alone doesn't switch
        accounts.Activate(second);

        var restarted = new AccountProfiles(root);

        Assert.Equal(second, restarted.Active);
        Assert.NotEqual(root, restarted.Folder(second));
        restarted.Activate(1);
        Assert.Equal(root, new AccountProfiles(root).Folder(accounts.Active));
    }

    [Theory]
    [InlineData("")]
    [InlineData("7")]           // removed or never existed
    [InlineData("-1")]
    [InlineData("02")]
    [InlineData(@"..\..\other")]
    public void AnUnusableSelectionFallsBackToARememberedAccount(string saved)
    {
        ExistingSignIn();
        accounts.Add();
        File.WriteAllText(Path.Combine(root, "active-account"), saved);

        Assert.Equal(1, accounts.Active);
    }

    [Fact]
    public void UnrelatedFoldersAreNotAccounts()
    {
        ExistingSignIn();
        foreach (var name in new[] { "1", "0", "03", "backup" }) Directory.CreateDirectory(Path.Combine(root, "accounts", name));

        Assert.Equal([1], accounts.Ids);
    }

    [Fact]
    public void EachAccountHasItsOwnCalendarSnapshot()
    {
        ExistingSignIn();
        var second = accounts.Add();
        // The same calendar ID on both sides, so only the folder can be what keeps them apart.
        CalendarInfo[] calendars = [new("primary", "Calendar", null, null, true, null)];
        var data = new CalendarData([], new Dictionary<string, string> { ["First account"] = "Preset1" }, calendars);
        CalendarCache Cache(int id) => new(accounts.Folder(id), DiagnosticLog.None);
        Cache(1).Save(DateTime.Today, DateTime.Today.AddDays(1), [], data);

        Assert.Null(Cache(second).Read(calendars, []));
        Cache(second).Clear();
        Assert.NotNull(Cache(1).Read(calendars, []));
    }

    [Fact]
    public void RemovingAnAddedAccountLeavesTheOthers()
    {
        ExistingSignIn();
        int second = accounts.Add(), third = accounts.Add();
        File.WriteAllText(Path.Combine(accounts.Folder(second), "calendar-v1.dat"), "second");
        File.WriteAllText(Path.Combine(accounts.Folder(third), "calendar-v1.dat"), "third");

        accounts.Remove(second);

        Assert.Equal([1, third], accounts.Ids);
        Assert.False(Directory.Exists(accounts.Folder(second)));
        Assert.Equal("third", File.ReadAllText(Path.Combine(accounts.Folder(third), "calendar-v1.dat")));
    }

    [Fact]
    public void RemovingTheOriginalAccountDeletesOnlyItsOwnData()
    {
        ExistingSignIn();
        var second = accounts.Add();
        accounts.Activate(second);
        accounts.SetName(1, "first@example.com");
        accounts.SetName(second, "second@example.com");
        CalendarInfo[] calendars = [new("primary", "Calendar", null, null, true, null)];
        new CalendarCache(root, DiagnosticLog.None).Save(DateTime.Today, DateTime.Today.AddDays(1), [],
            new CalendarData([], new Dictionary<string, string>(), calendars));
        File.WriteAllText(Path.Combine(root, "diagnostics.on"), "");

        accounts.Remove(1);

        Assert.Equal([second], accounts.Ids);
        Assert.Equal(second, accounts.Active);
        Assert.Equal("second@example.com", accounts.Label(second));
        Assert.Equal(["accounts", "active-account", "diagnostics.on"],
            Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void AnAccountThatCannotBeFullyRemovedStaysListedForAnotherTry()
    {
        ExistingSignIn();
        var second = accounts.Add();
        using (File.Create(Path.Combine(accounts.Folder(second), "in-use")))
            Assert.ThrowsAny<IOException>(() => accounts.Remove(second));
        Assert.Contains(second, accounts.Ids);

        accounts.Remove(second);

        Assert.DoesNotContain(second, accounts.Ids);
    }

    [Fact]
    public void NamesLabelTheMenuWithoutAppearingInPathsOrPlainText()
    {
        ExistingSignIn();
        var second = accounts.Add();
        Assert.Equal("Account 2", accounts.Label(second));

        accounts.SetName(second, "avery@example.com");

        Assert.Equal("avery@example.com", accounts.Label(second));
        Assert.Equal("Account 1", accounts.Label(1));
        foreach (var path in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("avery", path);
            if (File.Exists(path)) Assert.DoesNotContain("avery", Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        }
        accounts.SetName(second, null);
        Assert.Equal("Account 2", accounts.Label(second));
    }

    // Real WebView2 profiles, offline: nothing is shown, navigated to or signed in.
    [Fact]
    public void SignInStateSurvivesUpgradeAndSwitchingAndIsNeverShared() => RunWithMessageLoop(async () =>
    {
        // What the app did before it remembered accounts.
        var before = await CoreWebView2Environment.CreateAsync(null, root,
            new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true });
        await Cookies(before, add: "first");

        Assert.Equal(["first"], await Cookies(await accounts.OpenAsync(accounts.Active)));

        var second = accounts.Add();
        Assert.Empty(await Cookies(await accounts.OpenAsync(second)));
        await Cookies(await accounts.OpenAsync(second), add: "second");

        Assert.Equal(["first"], await Cookies(await accounts.OpenAsync(1)));
        Assert.Equal(["second"], await Cookies(await accounts.OpenAsync(second)));

        await RetryAsync(() => accounts.Remove(second));
        Assert.Equal(["first"], await Cookies(await accounts.OpenAsync(1)));
        await RetryAsync(() => accounts.Remove(1));
    });

    static async Task<string[]> Cookies(CoreWebView2Environment env, string? add = null)
    {
        var exited = new TaskCompletionSource();
        env.BrowserProcessExited += (_, _) => exited.TrySetResult();
        var controller = await env.CreateCoreWebView2ControllerAsync(-3); // HWND_MESSAGE: never visible
        string[] names;
        try
        {
            var manager = controller.CoreWebView2.CookieManager;
            if (add != null)
            {
                var cookie = manager.CreateCookie(add, "session", "example.com", "/");
                cookie.Expires = DateTime.Now.AddDays(1);
                manager.AddOrUpdateCookie(cookie);
            }
            names = (await manager.GetCookiesAsync("https://example.com/")).Select(c => c.Name).Order().ToArray();
        }
        finally { controller.Close(); }
        // Like a restart: the next open starts a new browser process and reads what reached the disk.
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return names;
    }

    static async Task RetryAsync(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20) { await Task.Delay(250); }
        }
    }

    static void RunWithMessageLoop(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            async void Start()
            {
                try { await test(); }
                catch (Exception ex) { failure = ex; }
                finally { Application.ExitThread(); }
            }
            SynchronizationContext.Current!.Post(_ => Start(), null);
            Application.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Exception("The WebView2 check failed.", failure);
    }
}
