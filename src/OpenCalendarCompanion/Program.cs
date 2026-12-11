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
            var source = new OutlookRestSource(tokens);
            popup.AppMessage = async (type, m) =>
            {
                switch (type)
                {
                    case "load":
                        var id = m.GetProperty("id").GetInt32();
                        try
                        {
                            var extra = m.TryGetProperty("calendars", out var ids) && ids.ValueKind == JsonValueKind.Array
                                ? ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToHashSet()
                                : [];
                            var data = await source.GetAsync(DateTime.Parse(PopupForm.Str(m, "start")), DateTime.Parse(PopupForm.Str(m, "end")), extra);
                            popup.Post(new { type = "data", id, data.Events, data.Categories, data.Calendars, data.FailedCalendars });
                        }
                        catch (Exception ex)
                        {
                            popup.Post(new { type = "error", id, message = ex.Message });
                        }
                        break;
                    case "openEvent": OpenEvent(app, m); break;
                    case "newEvent": NewEvent(PopupForm.Str(m, "opener")); break;
                    case "getTeamsAvailable": popup.Post(new { type = "teamsAvailable", available = TeamsAvailable() }); break;
                }
            };
        });
    }

    const string NewEventUrl = "https://outlook.office.com/calendar/deeplink/compose";

    static void OpenEvent(AppInfo app, JsonElement m)
    {
        var webLink = PopupForm.Str(m, "webLink");
        switch (PopupForm.Str(m, "opener"))
        {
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
            case "teams" when OutlookRestSource.TeamsLink(PopupForm.Str(m, "id")) is { } teams && TeamsAvailable():
                PopupForm.OpenUrl(teams);
                return;
        }
        if (!string.IsNullOrEmpty(webLink)) PopupForm.OpenUrl(webLink);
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

    static bool TeamsAvailable()
    {
        using var key = Registry.ClassesRoot.OpenSubKey("msteams");
        return key != null;
    }
}