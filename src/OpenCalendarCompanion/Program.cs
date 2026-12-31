using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Companion;
using Microsoft.Win32;

namespace OpenCalendarCompanion;

static class Program
{
    [STAThread]
    static void Main()
    {
        var app = new AppInfo("OpenCalendarCompanion", "Open Calendar Companion", "Open calendar",
            "https://outlook.office.com/calendar/view/day", Keys.C, Assembly.GetExecutingAssembly(), SeasonalThemes: true) { CanDockTop = true };
        CompanionApp.Run(app, (popup, tokens) =>
        {
            var log = DiagnosticLog.For(app);
            var source = new OutlookRestSource(tokens, diagnostics: log);
            var cache = new CalendarCache(tokens.AccountFolder, log);
            int? latestView = null, latestSearch = null;
            popup.AccountChanging = () =>
            {
                latestView = latestSearch = null;
                cache.Clear();
                popup.Post(new { type = "accountReset" });
            };
            popup.SettingsRequested = () => popup.Post(new { type = "settings" });
            popup.AppMessage = async (type, m) =>
            {
                switch (type)
                {
                    case "load":
                        var id = m.GetProperty("id").GetInt32();
                        var purpose = PopupForm.Str(m, "purpose");
                        if (purpose == "search") latestSearch = id;
                        else
                        {
                            latestView = id;
                            latestSearch = null;
                        }
                        try
                        {
                            var extra = m.TryGetProperty("calendars", out var ids) && ids.ValueKind == JsonValueKind.Array
                                ? ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToHashSet()
                                : [];
                            var start = DateTime.Parse(PopupForm.Str(m, "start"));
                            var end = DateTime.Parse(PopupForm.Str(m, "end"));
                            var data = await source.GetViewAsync(start, end, extra, calendars =>
                            {
                                if (purpose == "startup" && latestView == id && cache.Read(calendars, extra) is { } saved)
                                    popup.Post(new { type = "snapshot", id, saved.Start, saved.End, saved.Events, saved.Categories, saved.SavedAt, calendars });
                            });
                            popup.Post(new { type = "data", id, data.Events, data.Categories, data.Calendars, data.FailedCalendars, data.IsPartial });
                            if (latestView == id && purpose is "startup" or "view") cache.Save(start, end, extra, data);
                        }
                        catch (Exception ex)
                        {
                            // The page prints this string verbatim, and "load" answers here rather than through
                            // PopupForm.ReplyAsync, so this sink has to do the same job: the person gets the
                            // sentence written for them, the full exception goes where a developer looks.
                            Debug.WriteLine(ex);
                            var accessDenied = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden };
                            if (accessDenied && (latestView == id || latestSearch == id))
                            {
                                latestView = latestSearch = null;
                                cache.Clear();
                            }
                            popup.Post(new { type = "error", id, message = FriendlyError.Message(ex), userFacing = ex is UserFacingException, accessDenied });
                        }
                        break;
                    case "openEvent": OpenEvent(app, m); break;
                    case "newEvent": NewEvent(PopupForm.Str(m, "opener")); break;
                    case "openCalendar": OpenCalendar(PopupForm.Str(m, "opener")); break;
                    case "getOutlookAvailable": popup.Post(new { type = "outlookAvailable", available = OutlookAvailable() }); break;
                    case "getTeamsAvailable": popup.Post(new { type = "teamsAvailable", available = TeamsAvailable() }); break;
                }
            };
        });
    }

    const string CalendarUrl = "https://outlook.office.com/calendar/";
    const string NewEventUrl = CalendarUrl + "deeplink/compose";

    static void OpenCalendar(string opener)
    {
        switch (opener)
        {
            case "outlook":
                OpenOutlook(CalendarUrl + "applink/view/day", CalendarUrl);
                return;
            case "classic":
                try { OutlookClassic.OpenCalendar(); return; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException)
                {
                    Trace.TraceWarning($"Couldn't open Outlook Classic ({ex.HResult:X8}). Opening the web calendar instead.");
                }
                break;
            case "teams" when TeamsAvailable():
                PopupForm.OpenUrl("msteams://teams.microsoft.com/l/calendar/v2");
                return;
        }
        PopupForm.OpenUrl(CalendarUrl);
    }

    static void OpenEvent(AppInfo app, JsonElement m)
    {
        var opener = PopupForm.Str(m, "opener");
        var id = PopupForm.Str(m, "id");
        var webLink = PopupForm.Str(m, "webLink");
        if (opener == "outlook" || string.IsNullOrWhiteSpace(webLink))
            webLink = OutlookRestSource.NewOutlookLink(webLink, id);
        switch (opener)
        {
            case "outlook" when webLink != null:
                OpenOutlook(webLink);
                return;
            case "classic":
                try
                {
                    OutlookClassic.Open(PopupForm.Str(m, "subject"), PopupForm.Str(m, "start"),
                        PopupForm.Str(m, "end"), m.GetProperty("isAllDay").GetBoolean());
                    return;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or FormatException)
                {
                    if (string.IsNullOrEmpty(webLink)) { MessageBox.Show(ex.Message, app.Name, MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                }
                break;
            case "teams" when OutlookRestSource.TeamsLink(id) is { } teams && TeamsAvailable():
                PopupForm.OpenUrl(teams);
                return;
        }
        if (!string.IsNullOrEmpty(webLink)) PopupForm.OpenUrl(webLink);
        else Trace.TraceWarning("Cannot open the event without a usable appointment link or ID.");
    }

    static void NewEvent(string opener)
    {
        if (opener == "classic")
        {
            try { OutlookClassic.NewEvent(); return; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }
        else if (opener == "teams" && TeamsAvailable())
        {
            PopupForm.OpenUrl("msteams://teams.microsoft.com/l/meeting/new");
            return;
        }
        PopupForm.OpenUrl(NewEventUrl);
    }

    // Use the package's stable execution alias, not a versioned WindowsApps directory or an exe on PATH.
    static readonly string OutlookExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Microsoft\WindowsApps\Microsoft.OutlookForWindows_8wekyb3d8bbwe\olk.exe");

    static bool OutlookAvailable() => Path.IsPathFullyQualified(OutlookExe) && File.Exists(OutlookExe);

    static void OpenOutlook(string appLink, string? webLink = null)
    {
        if (OutlookAvailable())
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(OutlookExe) { UseShellExecute = false, ArgumentList = { appLink } });
                return;
            }
            catch (Win32Exception ex)
            {
                Trace.TraceWarning($"Couldn't start new Outlook (Win32 error {ex.NativeErrorCode}). Opening the web link instead.");
            }
        }
        PopupForm.OpenUrl(webLink ?? appLink);
    }

    static bool TeamsAvailable()
    {
        using var key = Registry.ClassesRoot.OpenSubKey("msteams");
        return key != null;
    }
}