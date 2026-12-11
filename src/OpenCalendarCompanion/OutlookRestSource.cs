using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion;

namespace OpenCalendarCompanion;

public sealed record CalendarEvent(
    string Id, string Subject, string Start, string End, bool IsAllDay, bool IsCancelled,
    string ShowAs, string Response, string? Location, string? Organizer, string? OrganizerEmail,
    bool IsOrganizer, bool IsRecurring, string? Category, string? JoinUrl, string? WebLink, string? Preview,
    string? CalendarId = null, string Sensitivity = "Normal");

public sealed record CalendarInfo(string Id, string Name, string? Color, string? HexColor, bool IsDefault, string? Owner);

public sealed record CalendarData(
    IReadOnlyList<CalendarEvent> Events, IReadOnlyDictionary<string, string> Categories,
    IReadOnlyList<CalendarInfo>? Calendars = null, IReadOnlyList<string>? FailedCalendars = null);

public interface ICalendarSource
{
    Task<CalendarData> GetAsync(DateTime start, DateTime end, CancellationToken ct = default) =>
        GetAsync(start, end, [], ct);
    Task<CalendarData> GetAsync(DateTime start, DateTime end, IReadOnlyCollection<string> extraCalendarIds, CancellationToken ct = default);
}

// Reads the signed-in user's calendar from the Outlook REST API (the same API Outlook on the web uses).
sealed partial class OutlookRestSource(ITokenProvider tokens, HttpClient? client = null) : ICalendarSource
{
    const string Select = "Subject,Start,End,Categories,IsOnlineMeeting,OnlineMeeting,OnlineMeetingUrl,ShowAs,ResponseStatus,Location,Organizer,IsAllDay,IsCancelled,Type,WebLink,IsOrganizer,BodyPreview,SeriesMasterId,Sensitivity";
    static readonly HttpClient SharedHttp = new();
    readonly HttpClient http = client ?? SharedHttp;

    public Task<CalendarData> GetAsync(DateTime start, DateTime end, CancellationToken ct = default) =>
        GetAsync(start, end, [], ct);

    // The default calendar is always loaded; extra calendars (for example a Gmail calendar shared with or
    // subscribed in this mailbox) are loaded only when selected, and a failing one doesn't hide the rest.
    public async Task<CalendarData> GetAsync(DateTime start, DateTime end, IReadOnlyCollection<string> extraCalendarIds, CancellationToken ct = default)
    {
        var categories = await GetCategoriesAsync(ct);
        var calendars = await GetCalendarsAsync(ct);
        var range = $"startDateTime={start:yyyy-MM-ddTHH:mm:ss}&endDateTime={end:yyyy-MM-ddTHH:mm:ss}&$top=250&$orderby=Start/DateTime&$select={Select}";
        var events = await GetEventsAsync($"{tokens.Host}/api/v2.0/me/calendarview?{range}", null, ct);
        var failed = new List<string>();
        foreach (var calendar in calendars.Where(c => !c.IsDefault && extraCalendarIds.Contains(c.Id)))
        {
            try
            {
                events.AddRange(await GetEventsAsync(
                    $"{tokens.Host}/api/v2.0/me/calendars/{Uri.EscapeDataString(calendar.Id)}/calendarview?{range}", calendar.Id, ct));
            }
            catch (HttpRequestException) { failed.Add(calendar.Name); }
        }
        return new CalendarData(events, categories, calendars, failed);
    }

    async Task<List<CalendarEvent>> GetEventsAsync(string? url, string? calendarId, CancellationToken ct)
    {
        var events = new List<CalendarEvent>();
        while (url != null)
        {
            var json = await GetJsonAsync(url, ct);
            foreach (var e in json["value"]!.AsArray())
            {
                var ev = Map(e!);
                // Subscribed calendars (e.g. Google) can deliver HTML-escaped subjects like "A &amp; B".
                events.Add(calendarId == null ? ev : ev with { CalendarId = calendarId, Subject = System.Net.WebUtility.HtmlDecode(ev.Subject) });
            }
            url = (string?)json["@odata.nextLink"];
        }
        return events;
    }

    async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct)
    {
        try
        {
            var calendars = new List<CalendarInfo>();
            string? url = $"{tokens.Host}/api/v2.0/me/calendars?$top=100";
            while (url != null)
            {
                var json = await GetJsonAsync(url, ct);
                foreach (var c in json["value"]!.AsArray()) if (MapCalendar(c!) is { } calendar) calendars.Add(calendar);
                url = (string?)json["@odata.nextLink"];
            }
            return calendars;
        }
        catch (HttpRequestException) { return []; }
    }

    internal static CalendarInfo? MapCalendar(JsonNode c)
    {
        string? S(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String ? (string?)n : null;
        var id = S(c["Id"]);
        if (string.IsNullOrEmpty(id)) return null;
        return new CalendarInfo(id, S(c["Name"]) ?? "Calendar", S(c["Color"]), S(c["HexColor"]),
            c["IsDefaultCalendar"]?.GetValueKind() == JsonValueKind.True, S(c["Owner"]?["Address"]));
    }

    async Task<IReadOnlyDictionary<string, string>> GetCategoriesAsync(CancellationToken ct)
    {
        try
        {
            var json = await GetJsonAsync($"{tokens.Host}/api/v2.0/me/MasterCategories", ct);
            return json["value"]!.AsArray().ToDictionary(c => (string)c!["DisplayName"]!, c => (string?)c!["Color"] ?? "None", StringComparer.OrdinalIgnoreCase);
        }
        catch (HttpRequestException) { return new Dictionary<string, string>(); }
    }

    async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetTokenAsync();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var parts = token.Split(' ', 2);
            req.Headers.Authorization = new AuthenticationHeaderValue(parts[0], parts[1]);
            req.Headers.Add("Prefer", $"outlook.timezone=\"{TimeZoneInfo.Local.Id}\"");
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { tokens.Invalidate(); continue; }
            res.EnsureSuccessStatusCode();
            return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        }
    }

    static CalendarEvent Map(JsonNode e)
    {
        string? S(params string[] path)
        {
            JsonNode? n = e;
            foreach (var p in path) { n = n?[p]; if (n == null) return null; }
            return n.GetValueKind() == JsonValueKind.String ? (string?)n : null;
        }
        var preview = S("BodyPreview");
        var location = S("Location", "DisplayName");
        var locationUri = S("Location", "LocationUri");
        var join = S("OnlineMeeting", "JoinUrl") ?? S("OnlineMeetingUrl")
            ?? FindJoinUrl(location) ?? FindLocationUrl(location) ?? FindLocationUrl(locationUri)
            ?? FindJoinUrl(preview);
        var cats = e["Categories"]?.AsArray();
        return new CalendarEvent(
            Id: S("Id") ?? Guid.NewGuid().ToString(),
            Subject: S("Subject") ?? "(No title)",
            Start: Trim(S("Start", "DateTime")),
            End: Trim(S("End", "DateTime")),
            IsAllDay: e["IsAllDay"]?.GetValue<bool>() ?? false,
            IsCancelled: e["IsCancelled"]?.GetValue<bool>() ?? false,
            ShowAs: S("ShowAs") ?? "Busy",
            Response: S("ResponseStatus", "Response") ?? "None",
            Location: string.IsNullOrWhiteSpace(location) ? null : location,
            Organizer: S("Organizer", "EmailAddress", "Name"),
            OrganizerEmail: S("Organizer", "EmailAddress", "Address"),
            IsOrganizer: e["IsOrganizer"]?.GetValue<bool>() ?? false,
            IsRecurring: S("Type") is "Occurrence" or "Exception" || S("SeriesMasterId") != null,
            Category: cats is { Count: > 0 } ? (string?)cats[0] : null,
            JoinUrl: join,
            WebLink: CalendarItemUrl(S("WebLink")),
            Preview: preview,
            Sensitivity: S("Sensitivity") ?? "Normal");
    }

    // "2026-05-04T09:00:00.0000000" -> "2026-05-04T09:00:00" (local time, which JavaScript parses as local).
    static string Trim(string? dt) => dt is { Length: >= 19 } ? dt[..19] : dt ?? "";

    // "https://outlook.office.com/owa/?itemid=X&exvsurl=1&path=/calendar/item" 404s in today's Outlook on the web.
    // The /calendar/applink/item/ form opens the event directly in new Outlook for Windows (via "Apps for websites")
    // without spawning an extra app window, and still opens in the browser otherwise.
    internal static string? CalendarItemUrl(string? webLink)
    {
        if (!Uri.TryCreate(webLink, UriKind.Absolute, out var uri)) return webLink;
        var itemId = System.Web.HttpUtility.ParseQueryString(uri.Query)["itemid"];
        return string.IsNullOrEmpty(itemId) ? webLink
            : $"{uri.Scheme}://{uri.Host}/calendar/applink/item/{Uri.EscapeDataString(itemId)}";
    }

    // Teams opens an event from its Outlook id, written with URL-safe characters (from #7).
    internal static string? TeamsLink(string? id) => string.IsNullOrWhiteSpace(id) ? null :
        "msteams://teams.microsoft.com/l/meeting/details?eventId=" + id.Replace('/', '-').Replace('+', '_');

    internal static string? FindJoinUrl(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = JoinUrlRegex().Match(text);
        return m.Success ? m.Value.TrimEnd('.', ',', ')', '>') : null;
    }

    // A meeting's Location field can hold a direct URL (for example a podcast studio or custom room link).
    internal static string? FindLocationUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = LocationUrlRegex().Match(text);
        if (!m.Success) return null;
        var candidate = m.Value.TrimEnd('.', ',', ')', '>', ';', ':');
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host)
            ? candidate : null;
    }

    [GeneratedRegex(@"https://(?:teams\.microsoft\.com/l/meetup-join|teams\.live\.com/meet|(?:[\w-]+\.)*zoom\.us/(?:j|my|w)/|meet\.google\.com/|(?:[\w-]+\.)*webex\.com/(?:meet|join|[\w.-]+/j\.php)|(?:[\w-]+\.)*gotomeeting\.com/join|(?:[\w-]+\.)*chime\.aws/)[^\s""'<>]*", RegexOptions.IgnoreCase)]
    private static partial Regex JoinUrlRegex();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex LocationUrlRegex();
}
