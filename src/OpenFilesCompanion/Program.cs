using System.Reflection;
using Companion;
using Windows.System;

namespace OpenFilesCompanion;

static class Program
{
    [STAThread]
    static void Main()
    {
        var app = new AppInfo("OpenFilesCompanion", "Open Files Companion", "Open files",
            "https://outlook.office.com/people/", VirtualKey.F, Assembly.GetExecutingAssembly());
        CompanionApp.Run(app, (popup, tokens) =>
        {
            var source = new FilesSource(tokens);
            popup.Closed += (_, _) => source.Dispose();
            popup.SettingsRequested = () => popup.Post(new { type = "settings" });
            popup.AccountChanging = () =>
            {
                source.Reset();
                popup.Post(new { type = "accountReset" });
            };
            popup.AppMessage = (type, message) =>
            {
                if (type == "cancel") { source.Cancel(); return Task.CompletedTask; }
                if (type == "reset") { source.Reset(); return Task.CompletedTask; }
                return popup.ReplyAsync(message, async () =>
                {
                    switch (type)
                    {
                        case "hello": return new { demo = Environment.GetCommandLineArgs().Contains("--demo") };
                        case "search":
                            var extensions = message.GetProperty("extensions").EnumerateArray()
                                .Select(e => e.GetString() ?? "").ToArray();
                            var query = PopupWindow.Str(message, "query");
                            var searchScope = message.TryGetProperty("scope", out var scope)
                                ? scope.GetString() ?? "" : "filename";
                            if (message.TryGetProperty("priority", out var priority))
                            {
                                var group = await source.SearchGroupAsync(query, extensions, priority.GetInt32(),
                                    message.GetProperty("from").GetInt32(), searchScope);
                                return group with { Files = group.Files.Select(f => f with { Icon = FileIcons.Get(f.Extension) }).ToArray() };
                            }
                            var groups = await source.SearchGroupsAsync(query, extensions, searchScope);
                            return groups with
                            {
                                Groups = groups.Groups.Select(group => group with
                                {
                                    Files = group.Files.Select(f => f with { Icon = FileIcons.Get(f.Extension) }).ToArray()
                                }).ToArray()
                            };
                        case "fileAction":
                            return new { message = source.Act(PopupWindow.Str(message, "key"), PopupWindow.Str(message, "action")) };
                        case "signIn":
                            tokens.ShowForSignIn();
                            return new { message = "Complete sign-in, then search again." };
                        case "switchAccount":
                            popup.AccountChanging();
                            await tokens.SwitchAccountAsync();
                            return new { message = "Previous results cleared. Complete sign-in, then search again." };
                        default: throw new InvalidOperationException("Unknown file command.");
                    }
                });
            };
        });
    }
}
