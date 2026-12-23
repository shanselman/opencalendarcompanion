using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Companion;

public static class CompanionApp
{
    // configure wires the app's own web messages onto the popup before it loads.
    public static void Run(AppInfo app, Action<PopupForm, OwaTokenProvider> configure)
    {
        // These objects used to get the descriptor the runtime hands out by default, which is open to the
        // whole logon session; LocalSignal asks for the current-user one instead. Disposed by hand rather
        // than with `using` because creating them can fail in a way this method wants to answer with a
        // sentence.
        Mutex? mutex = null;
        EventWaitHandle? showSignal = null, exitSignal = null;
        try
        {
            mutex = LocalSignal.SingleInstanceLock($@"Local\{app.Id}", out var first);
            showSignal = LocalSignal.Event($@"Local\{app.Id}.Show");
            if (!first) { showSignal.Set(); return; }
            exitSignal = LocalSignal.Event(ExitSignalName(app.Id));

            // Set before creating windows so taskbar pins group by stable AppUserModelID across folder
            // updates - and after the early return above, so a second instance leaves before it owns one.
            _ = SetCurrentProcessExplicitAppUserModelID(app.AppUserModelId);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            // Capture after PerMonitorV2 so launchPoint is in physical screen coordinates.
            var launchPoint = Cursor.Position;
            var background = Environment.GetCommandLineArgs().Contains("--background");
            // The composition root: the one place that picks the Windows implementation.
            var regional = new RegionalSettingsProvider(new Win32RegionalSettingsSource());
            Application.Run(new TrayContext(app, configure, regional, showSignal, exitSignal, background ? null : launchPoint));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // Two shapes of "somebody else owns these names". Measured rather than guessed: an object
            // created by a build that predates this restriction is not merely less privileged, CurrentUserOnly
            // refuses to open it at all, which is why LocalSignal falls back before it comes to this.
            MessageBox.Show($"{app.Name} is already running in this session and this instance can't reach it.\n\n" +
                "Choose Exit in the running app's System tray and app options menu, or sign out and back in.", app.Name);
        }
        finally
        {
            exitSignal?.Dispose();
            showSignal?.Dispose();
            mutex?.Dispose();
        }
    }

    // Lets the updater close a sibling app so its exe isn't locked while files are replaced.
    internal static string ExitSignalName(string id) => $@"Local\{id}.Exit";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}

sealed class TrayContext : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly AppInfo app;
    readonly Action<PopupForm, OwaTokenProvider> configure;
    readonly IRegionalSettingsProvider regional;
    readonly NotifyIcon tray;
    OwaTokenProvider? tokens;
    PopupForm? popup;

    public TrayContext(AppInfo app, Action<PopupForm, OwaTokenProvider> configure, IRegionalSettingsProvider regional, EventWaitHandle showSignal, EventWaitHandle exitSignal, Point? showAt)
    {
        this.app = app;
        this.configure = configure;
        this.regional = regional;
        if (IsStartupEnabled()) SetStartup(true); // keep the Run entry pointing at this exe with --background
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled(), CheckOnClick = true };
        startup.CheckedChanged += (_, _) => SetStartup(startup.Checked);
        var menu = new ContextMenuStrip();
        tray = new NotifyIcon { Icon = AppIcon.Get(), Text = app.Name, ContextMenuStrip = menu };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) popup?.Toggle(); };
        var open = menu.Items.Add(app.OpenLabel, null, (_, _) => popup?.ShowPopupFromTray());
        menu.Opening += (_, _) =>
        {
            open.Visible = menu.SourceControl == null;
            open.Text = $"{app.OpenLabel}\t{popup?.ShortcutLabel ?? "Starting..."}";
        };
        menu.Items.Add(CreateTrayToggle(tray, app.Id));
        menu.Items.Add("Keyboard shortcut...", null, (_, _) => popup?.ConfigureShortcut());
        menu.Items.Add("Refresh", null, (_, _) => popup?.RequestRefresh());
        menu.Items.Add(DockMenu());
        menu.Items.Add(ThemeMenu());
        var settings = menu.Items.Add("Settings...", null, (_, _) => popup?.RequestSettings());
        settings.Visible = false;
        menu.Opening += (_, _) => settings.Visible = popup?.SettingsRequested != null;
        menu.Items.Add("Sign in...", null, (_, _) => { tokens?.ShowForSignIn(); popup?.RequestRefresh(); });
        menu.Items.Add(startup);
        var switchAccount = menu.Items.Add("Switch account...");
        switchAccount.Click += async (_, _) =>
        {
            switchAccount.Enabled = false;
            try
            {
                if (popup != null) popup.RetrySwitchAccount = null;
                popup?.AccountChanging?.Invoke();
                if (tokens != null) await tokens.SwitchAccountAsync();
                popup?.RequestRefresh(accountSwitched: true);
            }
            catch (Exception ex)
            {
                if (popup != null)
                {
                    popup.RetrySwitchAccount = switchAccount.PerformClick;
                    popup.Post(new { type = "accountSwitchFailed" });
                }
                MessageBox.Show(ex.Message, app.Name);
            }
            finally { switchAccount.Enabled = true; }
        };
        menu.Items.Add("Check for updates...", null, async (_, _) => await Updater.CheckAsync(app, interactive: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        var sync = SynchronizationContext.Current!;
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => sync.Post(_ => popup?.ShowPopupFromLauncher(), null), null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(exitSignal, (_, _) => sync.Post(_ => ExitThread(), null), null, -1, true);
        _ = StartAsync(showAt);
        _ = Updater.CheckAsync(app, interactive: false);
    }

    async Task StartAsync(Point? showAt)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, app.DataFolder,
                new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true });
            tokens = new OwaTokenProvider(env, app);
            tokens.SignInBlocked += message =>
            {
                if (tray.Visible) tray.ShowBalloonTip(10000, app.Name, message, ToolTipIcon.Warning);
            };
            await tokens.InitAsync();
            popup = new PopupForm(app, regional) { AppOptions = tray.ContextMenuStrip };
            configure(popup, tokens);
            popup.FormClosed += (_, _) => ExitThread(); // "Close window" from the taskbar quits the app
            popup.FindTaskbarButton(showAt ?? Cursor.Position);
            await popup.InitAsync(env);
            if (showAt != null) await popup.ShowInitialPopupAsync(showAt.Value);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show($"{app.Name} needs the Microsoft Edge WebView2 Runtime.\n\nhttps://go.microsoft.com/fwlink/p/?LinkId=2124703", app.Name);
            ExitThread();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{app.Name} couldn't start.\n\n" + ex.Message, app.Name);
            ExitThread();
        }
    }

    internal static ToolStripMenuItem CreateTrayToggle(NotifyIcon icon, string appId)
    {
        var path = $@"HKEY_CURRENT_USER\Software\{appId}";
        const string setting = "ShowTrayIcon";
        try { icon.Visible = Registry.GetValue(path, setting, null) is 1; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't read the system tray setting: {0}", ex.Message);
        }
        var item = new ToolStripMenuItem("Show system tray icon") { Checked = icon.Visible };
        item.Click += (_, _) =>
        {
            var show = !icon.Visible;
            try
            {
                Registry.SetValue(path, setting, show ? 1 : 0);
                item.Checked = icon.Visible = show;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                MessageBox.Show($"Couldn't save the system tray setting.\n\n{ex.Message}", icon.Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        return item;
    }

    ToolStripMenuItem DockMenu()
    {
        var dock = new ToolStripMenuItem("Dock as sidebar");
        void Add(string text, Func<PopupForm, bool> isChecked, Action<PopupForm> click)
        {
            var item = new ToolStripMenuItem(text, null, (_, _) => { if (popup != null) click(popup); });
            dock.DropDownItems.Add(item);
            dock.DropDownOpening += (_, _) => item.Checked = popup != null && isChecked(popup);
        }
        Add("Left", p => p.DockSide == "left", p => p.SetDock("left", p.DockAutoHide));
        Add("Right", p => p.DockSide == "right", p => p.SetDock("right", p.DockAutoHide));
        if (app.CanDockTop) Add("Top", p => p.DockSide == "top", p => p.SetDock("top", p.DockAutoHide));
        if (app.CanDockTop) Add("Compact top bar", p => p.DockCompact, p => p.SetDockCompact(!p.DockCompact));
        Add("Auto-hide", p => p.DockAutoHide, p => p.SetDock(p.DockSide == "" ? "right" : p.DockSide, !p.DockAutoHide));
        Add("Undock", _ => false, p => p.SetDock("", p.DockAutoHide));
        return dock;
    }

    ToolStripMenuItem ThemeMenu()
    {
        var menu = new ToolStripMenuItem("Theme");
        var themes = new[] { ("System", "system"), ("Light", "light"), ("Dark", "dark") };
        if (app.SeasonalThemes) themes = [.. themes, ("Christmas", "christmas"), ("Pride", "pride")];
        foreach (var (text, value) in themes)
        {
            var item = new ToolStripMenuItem(text, null, (_, _) => { if (popup != null) popup.SetTheme(value); });
            menu.DropDownItems.Add(item);
            menu.DropDownOpening += (_, _) => item.Checked = popup?.Theme == value;
        }
        return menu;
    }

    bool IsStartupEnabled() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(app.Id) != null;

    void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(app.Id, $"\"{Environment.ProcessPath}\" --background");
        else key.DeleteValue(app.Id, false);
    }

    protected override void ExitThreadCore()
    {
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        popup?.Dispose();
        tokens?.Dispose();
        base.ExitThreadCore();
    }
}
