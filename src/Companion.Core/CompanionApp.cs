using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Companion;

public static class CompanionApp
{
    // configure wires the app's own web messages onto the popup before it loads.
    public static void Run(AppInfo app, Action<PopupForm, OwaTokenProvider> configure)
    {
        using var mutex = new Mutex(true, $@"Local\{app.Id}", out var first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{app.Id}.Show");
        if (!first) { showSignal.Set(); return; }
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName(app.Id));
        // Set before creating windows so taskbar pins group by stable AppUserModelID across folder updates.
        _ = SetCurrentProcessExplicitAppUserModelID(app.AppUserModelId);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        // Capture after PerMonitorV2 so launchPoint is in physical screen coordinates.
        var launchPoint = Cursor.Position;
        var background = Environment.GetCommandLineArgs().Contains("--background");
        Application.Run(new TrayContext(app, configure, showSignal, exitSignal, background ? null : launchPoint));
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
    readonly NotifyIcon tray;
    OwaTokenProvider? tokens;
    PopupForm? popup;

    public TrayContext(AppInfo app, Action<PopupForm, OwaTokenProvider> configure, EventWaitHandle showSignal, EventWaitHandle exitSignal, Point? showAt)
    {
        this.app = app;
        this.configure = configure;
        if (IsStartupEnabled()) SetStartup(true); // keep the Run entry pointing at this exe with --background
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled(), CheckOnClick = true };
        startup.CheckedChanged += (_, _) => SetStartup(startup.Checked);
        var menu = new ContextMenuStrip();
        var open = menu.Items.Add(app.OpenLabel, null, (_, _) => popup?.ShowPopupFromTray());
        menu.Opening += (_, _) => open.Text = $"{app.OpenLabel}\t{popup?.ShortcutLabel ?? "Starting..."}";
        menu.Items.Add("Keyboard shortcut...", null, (_, _) => popup?.ConfigureShortcut());
        menu.Items.Add("Refresh", null, (_, _) => popup?.RequestRefresh());
        menu.Items.Add(DockMenu());
        menu.Items.Add(ThemeMenu());
        var settings = menu.Items.Add("Settings...", null, (_, _) => popup?.RequestSettings());
        settings.Visible = false;
        menu.Opening += (_, _) => settings.Visible = popup?.SettingsRequested != null;
        menu.Items.Add("Sign in...", null, (_, _) => { tokens?.ShowForSignIn(); popup?.RequestRefresh(); });
        menu.Items.Add(startup);
        menu.Items.Add("Switch account...", null, async (_, _) =>
        {
            try
            {
                popup?.AccountChanging?.Invoke();
                if (tokens != null) await tokens.SwitchAccountAsync();
                popup?.RequestRefresh();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, app.Name); }
        });
        menu.Items.Add("Check for updates...", null, async (_, _) => await Updater.CheckAsync(app, interactive: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        tray = new NotifyIcon { Icon = AppIcon.Get(), Text = app.Name, ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) popup?.Toggle(); };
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
            await tokens.InitAsync();
            popup = new PopupForm(app);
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
        tray.Dispose();
        popup?.Dispose();
        tokens?.Dispose();
        base.ExitThreadCore();
    }
}
