using System.Security.Cryptography;
using System.Text;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public sealed class CalendarCacheTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    readonly CalendarCache cache;
    readonly DateTime start = DateTime.Today;
    static readonly CalendarInfo Default = new("primary", "Calendar", null, null, true, null);
    static readonly CalendarInfo Shared = new("shared", "Work", null, null, false, null);
    static readonly CalendarData Data = new([
        new CalendarEvent("event", "Team meeting", "2026-12-04T09:00:00", "2026-12-04T10:00:00", false, false,
            "Busy", "Accepted", "https://example.com/location", "Organizer", "private@example.com", false, false,
            "Work", "https://example.com/join", "https://example.com/open", "private preview", Shared.Id)
    ], new Dictionary<string, string> { ["Work"] = "Preset1" }, [Default, Shared]);

    public CalendarCacheTests() => cache = new CalendarCache(folder.FullName, DiagnosticLog.None);
    public void Dispose() => folder.Delete(true);

    [Fact]
    public void RestartRestoresEncryptedDisplayDataWithoutActionsOrBody()
    {
        cache.Save(start, start.AddDays(7), [Shared.Id], Data);
        var bytes = File.ReadAllBytes(Assert.Single(folder.GetFiles()).FullName);
        Assert.DoesNotContain("Team meeting", Encoding.UTF8.GetString(bytes));
        var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        Assert.DoesNotContain("example.com", json);
        Assert.DoesNotContain("private preview", json);

        var restarted = new CalendarCache(folder.FullName, DiagnosticLog.None);
        var saved = restarted.Read([Default, Shared], [Shared.Id]);
        Assert.NotNull(saved);
        var meeting = Assert.Single(saved.Events);
        Assert.Equal("Team meeting", meeting.Subject);
        Assert.True(meeting.HasJoin);
        Assert.Equal("Preset1", saved.Categories["Work"]);
        restarted.Clear();
        Assert.Empty(folder.GetFiles());
    }

    [Fact]
    public void RequiresTheSameDefaultCalendarAndAccessibleSelection()
    {
        cache.Save(start, start.AddDays(7), [Shared.Id], Data);
        Assert.Null(cache.Read([Default], [Shared.Id]));
        Assert.Null(cache.Read([Shared], [Shared.Id]));
        Assert.Null(cache.Read([Default, Shared], []));
        cache.Save(start, start.AddDays(7), [Shared.Id], Data);
        Assert.Null(cache.Read([Default with { Id = "other" }, Shared], [Shared.Id]));
        Assert.Empty(folder.GetFiles());
    }

    [Fact]
    public void IncompleteAndUnrelatedLoadsDoNotReplaceTheLastCompleteView()
    {
        cache.Save(start, start.AddDays(7), [Shared.Id], Data);
        var empty = Data with { Events = [] };
        cache.Save(start, start.AddDays(7), [Shared.Id], empty with { IsPartial = true });
        cache.Save(start, start.AddDays(7), [Shared.Id], empty with { FailedCalendars = ["Work"] });
        cache.Save(start.AddDays(1), start.AddDays(8), [Shared.Id], empty);
        Assert.Single(cache.Read([Default, Shared], [Shared.Id])!.Events);
        cache.Save(start, start.AddDays(7), [Shared.Id], empty);
        Assert.Empty(cache.Read([Default, Shared], [Shared.Id])!.Events);
    }

    [Fact]
    public void UnreadableSnapshotIsDiscarded()
    {
        cache.Save(start, start.AddDays(7), [Shared.Id], Data);
        File.WriteAllText(Assert.Single(folder.GetFiles()).FullName, "corrupt");
        Assert.Null(cache.Read([Default, Shared], [Shared.Id]));
        Assert.Empty(folder.GetFiles());
    }

    [Theory]
    [InlineData("Microsoft Viva Insightsによる予定", true, null, true)]
    [InlineData("Microsoft Viva Insights hat Ihre Fokuszeit geplant.", true, null, true)]
    [InlineData("Microsoft Viva Insights", false, null, false)]
    [InlineData("Microsoft Viva Insights", true, "https://example.com/join", false)]
    [InlineData("Heads-down time for the roadmap.", true, null, false)]
    public void SavedAndLiveFocusTimeAgree(string preview, bool organizer, string? join, bool expected)
    {
        var focus = new CalendarEvent("focus", "Focus", "2026-12-04T09:00:00", "2026-12-04T10:00:00", false, false,
            "Busy", "Accepted", null, null, null, organizer, false, null, join, null, preview);
        Assert.Equal(expected, focus.IsInsightsBlock);
        cache.Save(start, start.AddDays(7), [], Data with { Events = [focus] });
        Assert.Equal(expected, Assert.Single(cache.Read([Default], [])!.Events).IsInsightsBlock);
    }

    [Fact]
    public void CompleteViewCanReplaceASelectionWithAnObsoleteId()
    {
        cache.Save(start, start.AddDays(7), [Shared.Id, "removed"], Data);
        var saved = cache.Read([Default, Shared], [Shared.Id]);
        Assert.NotNull(saved);
        Assert.Equal([Shared.Id], saved.ExtraIds);
    }
}
