using System.Reflection;
using Companion;

namespace OpenPeopleCompanion;

static class Program
{
    [STAThread]
    static void Main()
    {
        var app = new AppInfo("OpenPeopleCompanion", "Open People Companion", "Open people",
            "https://outlook.office.com/people/", Keys.P, Assembly.GetExecutingAssembly());
        CompanionApp.Run(app, (popup, tokens) =>
        {
            var source = new PeopleSource(tokens);
            popup.SettingsRequested = () => popup.Post(new { type = "settings" });
            popup.AppMessage = (type, m) => type switch
            {
                "search" => popup.ReplyAsync(m, async () => await source.SearchAsync(PopupForm.Str(m, "q"), m.TryGetProperty("size", out var s) ? s.GetInt32() : 25)),
                "org" => popup.ReplyAsync(m, async () => await source.OrgAsync(
                    PopupForm.Str(m, "key"),
                    m.TryGetProperty("full", out var full) && full.GetBoolean() ? PeopleSource.MaxManagerLevels : PeopleSource.InitialManagerLevels,
                    progress => popup.Post(new { type = "orgProgress", id = m.GetProperty("id").GetInt32(), progress }))),
                "recent" => popup.ReplyAsync(m, async () => await source.RecentAsync(PopupForm.Str(m, "me"))),
                "meeting" => popup.ReplyAsync(m, async () => (object?)await source.CurrentMeetingAsync() ?? ""),
                "reportCount" => popup.ReplyAsync(m, async () => (object?)await source.ReportCountAsync(PopupForm.Str(m, "user")) ?? ""),
                "photo" => popup.ReplyAsync(m, async () => (object?)await source.PhotoAsync(PopupForm.Str(m, "email")) ?? ""),
                "reset" => Task.Run(source.Reset),
                _ => Task.CompletedTask,
            };
        });
    }
}
