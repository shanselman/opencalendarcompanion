using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Companion;

public static class CompanionApp
{
    // configure wires the app's own web messages onto the popup before it loads.
    public static void Run(AppInfo app, Action<PopupWindow, OwaTokenProvider> configure)
    {
        using var mutex = new Mutex(true, $@"Local\{app.Id}", out var first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{app.Id}.Show");
        if (!first) { showSignal.Set(); return; }
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName(app.Id));
        // Set before creating windows so taskbar pins group by stable AppUserModelID across folder updates.
        _ = SetCurrentProcessExplicitAppUserModelID(app.AppUserModelId);
        Win32.EnablePerMonitorV2Dpi();
        Win32.EnableDarkModeMenus();
        // Capture after PerMonitorV2 so launchPoint is in physical screen coordinates.
        var launchPoint = Win32.CursorPosition();
        var background = Environment.GetCommandLineArgs().Contains("--background");

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
            _ = new CompanionXamlApp(app, configure, showSignal, exitSignal, background ? null : launchPoint);
        });
    }

    // Lets the updater close a sibling app so its exe isn't locked while files are replaced.
    internal static string ExitSignalName(string id) => $@"Local\{id}.Exit";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}

sealed class CompanionXamlApp : Application, IXamlMetadataProvider
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly XamlControlsXamlMetaDataProvider metadataProvider = new();
    readonly AppInfo app;
    readonly Action<PopupWindow, OwaTokenProvider> configure;
    readonly EventWaitHandle showSignal;
    readonly EventWaitHandle exitSignal;
    readonly Point? showAt;

    DispatcherQueue? dispatcher;
    TrayIcon? tray;
    RegisteredWaitHandle? showWait, exitWait;
    OwaTokenProvider? tokens;
    PopupWindow? popup;
    bool exiting;

    public CompanionXamlApp(AppInfo app, Action<PopupWindow, OwaTokenProvider> configure,
        EventWaitHandle showSignal, EventWaitHandle exitSignal, Point? showAt)
    {
        this.app = app;
        this.configure = configure;
        this.showSignal = showSignal;
        this.exitSignal = exitSignal;
        this.showAt = showAt;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        dispatcher = DispatcherQueue.GetForCurrentThread();
        if (IsStartupEnabled()) SetStartup(true); // keep the Run entry pointing at this exe with --background

        tray = new TrayIcon(app.Name, AppIcon.GetHandle(small: true), () => popup?.Toggle(), BuildTrayMenu);
        showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => dispatcher.TryEnqueue(() => popup?.ShowPopupFromLauncher()), null, -1, false);
        exitWait = ThreadPool.RegisterWaitForSingleObject(exitSignal, (_, _) => dispatcher.TryEnqueue(ExitApp), null, -1, true);

        _ = StartAsync(showAt);
        _ = Updater.CheckAsync(app, interactive: false);
    }

    IReadOnlyList<TrayMenuItem> BuildTrayMenu()
    {
        var items = new List<TrayMenuItem>
        {
            new($"{app.OpenLabel}\t{popup?.ShortcutLabel ?? "Starting..."}", () => popup?.ShowPopupFromTray()),
            new("Keyboard shortcut...", () => popup?.ConfigureShortcut()),
            new("Refresh", () => popup?.RequestRefresh()),
            new("Dock as sidebar", SubMenu: BuildDockMenu()),
            new("Theme", SubMenu: BuildThemeMenu()),
        };
        if (popup?.SettingsRequested != null)
            items.Add(new("Settings...", () => popup?.RequestSettings()));
        items.Add(new("Sign in...", () => { tokens?.ShowForSignIn(); popup?.RequestRefresh(); }));
        items.Add(new("Start with Windows", () => SetStartup(!IsStartupEnabled()), Checked: IsStartupEnabled()));
        items.Add(new("Switch account...", () => _ = SwitchAccountAsync()));
        items.Add(new("Check for updates...", () => _ = Updater.CheckAsync(app, interactive: true)));
        items.Add(new("", Separator: true));
        items.Add(new("Exit", ExitApp));
        return items;
    }

    IReadOnlyList<TrayMenuItem> BuildDockMenu()
    {
        var items = new List<TrayMenuItem>
        {
            new("Left", () => popup?.SetDock("left", popup.DockAutoHide), Checked: popup?.DockSide == "left", Radio: true),
            new("Right", () => popup?.SetDock("right", popup.DockAutoHide), Checked: popup?.DockSide == "right", Radio: true),
        };
        if (app.CanDockTop)
        {
            items.Add(new("Top", () => popup?.SetDock("top", popup.DockAutoHide), Checked: popup?.DockSide == "top", Radio: true));
            items.Add(new("Compact top bar", () => popup?.SetDockCompact(!popup.DockCompact), Checked: popup?.DockCompact == true));
        }
        items.Add(new("Auto-hide", () => popup?.SetDock(popup.DockSide == "" ? "right" : popup.DockSide, !popup.DockAutoHide), Checked: popup?.DockAutoHide == true));
        items.Add(new("Undock", () => popup?.SetDock("", popup.DockAutoHide)));
        return items;
    }

    IReadOnlyList<TrayMenuItem> BuildThemeMenu()
    {
        var themes = new List<(string Text, string Value)>
        {
            ("System", "system"),
            ("Light", "light"),
            ("Dark", "dark"),
        };
        if (app.SeasonalThemes)
        {
            themes.Add(("Christmas", "christmas"));
            themes.Add(("Pride", "pride"));
        }
        return themes.Select(t => new TrayMenuItem(t.Text, () => popup?.SetTheme(t.Value), Checked: popup?.Theme == t.Value, Radio: true)).ToList();
    }

    async Task SwitchAccountAsync()
    {
        try
        {
            popup?.AccountChanging?.Invoke();
            if (tokens != null) await tokens.SwitchAccountAsync();
            popup?.RequestRefresh();
        }
        catch (Exception ex) { NativeDialog.Show(ex.Message, app.Name); }
    }

    async Task StartAsync(Point? launchAt)
    {
        try
        {
            var opts = new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true };
            var env = await CoreWebView2Environment.CreateWithOptionsAsync("", app.DataFolder, opts);
            tokens = new OwaTokenProvider(env, app);
            await tokens.InitAsync();
            popup = new PopupWindow(app);
            configure(popup, tokens);
            popup.Closed += (_, _) => ExitApp(); // "Close window" from the taskbar quits the app
            popup.FindTaskbarButton(launchAt ?? Win32.CursorPosition());
            await popup.InitAsync(env);
            if (launchAt != null) await popup.ShowInitialPopupAsync(launchAt.Value);
        }
        catch (Exception ex) when (ex is FileNotFoundException || (ex is COMException com && com.HResult == unchecked((int)0x80070002)))
        {
            NativeDialog.Show($"{app.Name} needs the Microsoft Edge WebView2 Runtime.\n\nhttps://go.microsoft.com/fwlink/p/?LinkId=2124703", app.Name, error: true);
            ExitApp();
        }
        catch (Exception ex)
        {
            NativeDialog.Show($"{app.Name} couldn't start.\n\n" + ex.Message, app.Name, error: true);
            ExitApp();
        }
    }

    bool IsStartupEnabled() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(app.Id) != null;

    void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(app.Id, $"\"{Environment.ProcessPath}\" --background");
        else key.DeleteValue(app.Id, false);
    }

    void ExitApp()
    {
        if (exiting) return;
        exiting = true;
        showWait?.Unregister(null);
        exitWait?.Unregister(null);
        tray?.Dispose();
        tray = null;
        try { popup?.Close(); } catch { }
        tokens?.Dispose();
        Exit();
    }

    public IXamlType GetXamlType(Type type) => metadataProvider.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => metadataProvider.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => metadataProvider.GetXmlnsDefinitions();
}
