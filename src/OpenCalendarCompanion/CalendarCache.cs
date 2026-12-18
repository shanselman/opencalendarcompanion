using System.Security.Cryptography;
using System.Text.Json;
using Companion;

namespace OpenCalendarCompanion;

sealed class CalendarCache(string folder, DiagnosticLog log)
{
    readonly string path = Path.Combine(folder, "calendar-v1.dat");

    // Only display fields. Locations can themselves be meeting links.
    internal sealed record SavedEvent(string Subject, string Start, string End, bool IsAllDay, bool IsCancelled,
        string ShowAs, string Response, bool IsOrganizer, bool IsRecurring, string? Category, string? CalendarId,
        string Sensitivity, bool HasJoin, bool IsInsightsBlock);

    internal sealed record Snapshot(string DefaultId, string[] ExtraIds, string TimeZone, DateTime Start, DateTime End,
        DateTimeOffset SavedAt, SavedEvent[] Events, IReadOnlyDictionary<string, string> Categories);

    static string? DefaultId(IReadOnlyList<CalendarInfo> calendars)
    {
        var defaults = calendars.Where(c => c.IsDefault).ToArray();
        return defaults.Length == 1 && !string.IsNullOrWhiteSpace(defaults[0].Id) ? defaults[0].Id : null;
    }

    public Snapshot? Read(IReadOnlyList<CalendarInfo> calendars, HashSet<string> extra)
    {
        if (DefaultId(calendars) is not { } id || !File.Exists(path) ||
            !extra.IsSubsetOf(calendars.Where(c => !c.IsDefault).Select(c => c.Id))) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<Snapshot>(bytes);
            if (saved is { Events: not null, ExtraIds: not null, Categories: not null } &&
                saved.DefaultId == id && extra.SetEquals(saved.ExtraIds) && saved.TimeZone == TimeZoneInfo.Local.Id &&
                saved.Start <= DateTime.Today && DateTime.Today < saved.End)
                return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            log.Line($"Couldn't read the calendar snapshot: {ex.GetType().Name}.");
        }
        Clear();
        return null;
    }

    public void Save(DateTime start, DateTime end, HashSet<string> extra, CalendarData data)
    {
        if (start > DateTime.Today || end <= DateTime.Today || data.IsPartial || data.FailedCalendars?.Count > 0 ||
            data.Calendars == null || DefaultId(data.Calendars) is not { } id) return;

        var selected = data.Calendars.Where(c => !c.IsDefault && extra.Contains(c.Id)).Select(c => c.Id).ToArray();
        var events = data.Events.Select(e => new SavedEvent(e.Subject, e.Start, e.End, e.IsAllDay, e.IsCancelled,
            e.ShowAs, e.Response, e.IsOrganizer, e.IsRecurring, e.Category, e.CalendarId, e.Sensitivity, e.JoinUrl != null,
            e.IsInsightsBlock)).ToArray();
        var snapshot = new Snapshot(id, selected, TimeZoneInfo.Local.Id, start, end, DateTimeOffset.UtcNow, events, data.Categories);
        try
        {
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(snapshot), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            log.Line($"Couldn't save the calendar snapshot: {ex.GetType().Name}.");
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Line($"Couldn't delete the calendar snapshot: {ex.GetType().Name}.");
        }
    }
}
