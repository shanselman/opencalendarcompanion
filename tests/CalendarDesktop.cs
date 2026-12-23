#:property TargetFramework=net10.0-windows
#:property UseWindowsForms=true
#:property OutputType=WinExe
#:property SelfContained=true
#:property PublishAot=false
#:property NoWarn=MSB3277
#:project ../src/OpenCalendarCompanion/OpenCalendarCompanion.csproj

using Companion;
using OpenCalendarCompanion;
using Microsoft.Web.WebView2.Core;

// Interactive fixture only. Don't start CompanionApp: it initializes sign-in, updates and single-instance IPC.
static class CalendarDesktop
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not ["--disposable-desktop"])
        {
            MessageBox.Show("Run with --disposable-desktop only in a disposable offline Windows guest.");
            return 2;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var info = new AppInfo($"CalendarTest{Guid.NewGuid():N}", "Calendar (synthetic)", "Open calendar",
            "https://example.invalid/", Keys.C, typeof(CalendarEvent).Assembly) { CanDockTop = true };
        using var popup = new PopupForm(info, new RegionalSettingsProvider(new Win32RegionalSettingsSource())) { Opacity = 0 };
        popup.AppMessage = (type, message) =>
        {
            if (type == "load")
            {
                var start = DateTime.Today.AddHours(DateTime.Now.Hour);
                var meeting = new { id = "test", subject = "Synthetic meeting", start, end = start.AddMinutes(45), showAs = "Busy" };
                popup.Post(new { type = "data", id = message.GetProperty("id").GetInt32(), events = new[] { meeting },
                    categories = new { }, calendars = new[] { new { id = "test", name = "Test calendar", isDefault = true } } });
            }
            return Task.CompletedTask;
        };
        popup.Shown += async (_, _) =>
        {
            var browser = Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER");
            await popup.InitAsync(await CoreWebView2Environment.CreateAsync(browser, info.DataFolder));
            popup.ShowPopup();
        };
        Application.Run(popup);
        return 0;
    }
}
