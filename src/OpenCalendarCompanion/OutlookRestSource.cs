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
    string? CalendarId = null, string Sensitivity = "Normal", string? OutlookLink = null)
{
    // Subjects are localized. Match the product name with the same word boundaries as the original JS filter.
    public bool IsInsightsBlock { get; } = IsOrganizer && JoinUrl == null && Preview is { } text &&
        Regex.IsMatch(text[..Math.Min(text.Length, 120)], @"\bViva Insights\b", RegexOptions.ECMAScript);
}

public sealed record CalendarInfo(string Id, string Name, string? Color, string? HexColor, bool IsDefault, string? Owner);

public sealed record CalendarData(
    IReadOnlyList<CalendarEvent> Events, IReadOnlyDictionary<string, string> Categories,
    IReadOnlyList<CalendarInfo>? Calendars = null, IReadOnlyList<string>? FailedCalendars = null)
{
    internal bool IsPartial { get; init; }
}

public interface ICalendarSource
{
    Task<CalendarData> GetAsync(DateTime start, DateTime end, CancellationToken ct = default) =>
        GetAsync(start, end, [], ct);
    Task<CalendarData> GetAsync(DateTime start, DateTime end, IReadOnlyCollection<string> extraCalendarIds, CancellationToken ct = default);
}

// Reads the signed-in user's calendar from the Outlook REST API (the same API Outlook on the web uses).
sealed partial class OutlookRestSource(ITokenProvider tokens, HttpClient? client = null, DiagnosticLog? diagnostics = null) : ICalendarSource
{
    const string Select = "Id,Subject,Start,End,Categories,IsOnlineMeeting,OnlineMeeting,OnlineMeetingUrl,ShowAs,ResponseStatus,Location,Organizer,IsAllDay,IsCancelled,Type,WebLink,IsOrganizer,BodyPreview,SeriesMasterId,Sensitivity";

    // Broader searches and busy calendars can require paging. This ceiling stops runaway nextLink chains.
    const int MaxEvents = 2000;
    // Calendars are asked for 100 at a time and no mailbox has thousands of them, so this is the same kind
    // of ceiling for the calendars loop, which carries the same bearer token.
    const int MaxCalendars = 1000;

    readonly HttpClient http = client ?? CompanionHttp.Shared;
    readonly DiagnosticLog log = diagnostics ?? DiagnosticLog.None;

    public Task<CalendarData> GetAsync(DateTime start, DateTime end, CancellationToken ct = default) =>
        GetAsync(start, end, [], ct);

    // The default calendar is always loaded; extra calendars (for example a Gmail calendar shared with or
    // subscribed in this mailbox) are loaded only when selected, and a failing one doesn't hide the rest.
    public Task<CalendarData> GetAsync(DateTime start, DateTime end, IReadOnlyCollection<string> extraCalendarIds, CancellationToken ct = default) =>
        GetViewAsync(start, end, extraCalendarIds, null, ct);

    internal async Task<CalendarData> GetViewAsync(DateTime start, DateTime end, IReadOnlyCollection<string> extraCalendarIds,
        Action<IReadOnlyList<CalendarInfo>>? calendarsLoaded, CancellationToken ct = default)
    {
        var (calendars, calendarsTruncated) = await GetCalendarsAsync(ct);
        if (!calendarsTruncated) calendarsLoaded?.Invoke(calendars);
        var categories = await GetCategoriesAsync(ct);
        var range = $"startDateTime={start:yyyy-MM-ddTHH:mm:ss}&endDateTime={end:yyyy-MM-ddTHH:mm:ss}&$top=250&$orderby=Start/DateTime&$select={Select}";
        var (events, eventsTruncated) = await GetEventsAsync($"{tokens.Host}/api/v2.0/me/calendarview?{range}", null, ct);
        var failed = new List<string>();
        foreach (var calendar in calendars.Where(c => !c.IsDefault && extraCalendarIds.Contains(c.Id)))
        {
            try
            {
                var (extra, truncated) = await GetEventsAsync(
                    $"{tokens.Host}/api/v2.0/me/calendars/{Uri.EscapeDataString(calendar.Id)}/calendarview?{range}", calendar.Id, ct);
                events.AddRange(extra);
                eventsTruncated |= truncated;
            }
            catch (HttpRequestException) { failed.Add(calendar.Name); }
        }
        // A count, never a subject: this is the line that says the sign-in worked, which is otherwise only
        // visible on a screen somebody has to be sitting in front of.
        log.Line($"Read {events.Count} events from {new Uri(tokens.Host).Authority} across {calendars.Count} calendar(s), " +
            $"{(failed.Count > 0 ? string.Join(", ", failed) + " failed" : "no calendar failed")}, together with {categories.Count} categories.");
        return new CalendarData(events, categories, calendars, failed) { IsPartial = calendarsTruncated || eventsTruncated };
    }

    async Task<(List<CalendarEvent> Events, bool Truncated)> GetEventsAsync(string? url, string? calendarId, CancellationToken ct)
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
            // The next page is only followed when it is the same origin that served this one: a response
            // naming an absolute URL would otherwise send this bearer token to that URL, and these loops now
            // run against subscribed third-party calendars too. See PagedRequests.
            url = PagedRequests.Next(json, url, events.Count, MaxEvents, out var truncated);
            if (truncated) return (events, true);
        }
        return (events, false);
    }

    async Task<(IReadOnlyList<CalendarInfo> Calendars, bool Truncated)> GetCalendarsAsync(CancellationToken ct)
    {
        try
        {
            var calendars = new List<CalendarInfo>();
            string? url = $"{tokens.Host}/api/v2.0/me/calendars?$top=100";
            while (url != null)
            {
                var json = await GetJsonAsync(url, ct);
                foreach (var c in json["value"]!.AsArray()) if (MapCalendar(c!) is { } calendar) calendars.Add(calendar);
                url = PagedRequests.Next(json, url, calendars.Count, MaxCalendars, out var truncated);
                if (truncated) return (calendars, true);
            }
            return (calendars, false);
        }
        catch (HttpRequestException) { return ([], false); }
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
            if (!res.IsSuccessStatusCode)
                // Whether a token without the calendar permission is refused with a 401 - which is retried
                // once with a fresh token - or with a 400 - which is not, so the bad token is kept until it
                // goes stale - decides whether a wrong token costs one request or the whole session.
                // Measured here rather than guessed: a live trace will say which it is. The status and the
                // path are the point; request headers are never written.
                log.Line($"The calendar request for {new Uri(url).AbsolutePath} answered {(int)res.StatusCode} {res.StatusCode}.");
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
        var id = MailboxItemId(S("Id"));
        var webLink = CalendarItemUrl(S("WebLink"));
        var outlookLink = NewOutlookLink(webLink, id);
        var preview = S("BodyPreview");
        var location = S("Location", "DisplayName");
        var locationUri = S("Location", "LocationUri");
        // A structured API field used to be taken as it stood while a link scraped out of free text had to
        // pass the host allowlist below. Both are attacker-influenceable, because anyone can send a meeting
        // invitation, so the fields that claim to be a join link now answer to the same rule as the text.
        // The location fallbacks are deliberately after FindJoinUrl: a known meeting provider's link wins
        // over an arbitrary URL from the same field, and only a field with no provider link falls through.
        var join = SanitizeJoinUrl(S("OnlineMeeting", "JoinUrl") ?? S("OnlineMeetingUrl"))
            ?? FindJoinUrl(location) ?? FindLocationUrl(location) ?? FindLocationUrl(locationUri)
            ?? FindJoinUrl(preview);
        var cats = e["Categories"]?.AsArray();
        return new CalendarEvent(
            Id: id,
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
            WebLink: string.IsNullOrWhiteSpace(webLink) ? outlookLink : webLink,
            OutlookLink: outlookLink,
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
        // This rewrite carries WebLink's scheme and host into a URL the app later hands to the shell, and
        // WebLink is an invitation field. An applink built from a cleartext http:// link, or from one with
        // credentials in it ("https://outlook.office.com@evil.test/" - that host is the userinfo, not the
        // server), would reach the browser in that shape. Rewriting exists to fix a URL shape, so anything
        // else is passed through exactly as it arrived rather than made to look better than it is.
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0) return webLink;
        var itemId = System.Web.HttpUtility.ParseQueryString(uri.Query)["itemid"];
        return string.IsNullOrEmpty(itemId) ? webLink
            : $"{uri.Scheme}://{uri.Host}/calendar/applink/item/{Uri.EscapeDataString(itemId)}";
    }

    static string MailboxItemId(string? id) => string.IsNullOrWhiteSpace(id) || id is "." or ".." ? "" : id;

    // Prefer the mailbox item ID in the normalized WebLink. Only pass Outlook calendar items to olk.exe,
    // never an arbitrary invitation URL or its query string.
    internal static string? NewOutlookLink(string? webLink, string? id)
    {
        if (Uri.TryCreate(webLink, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && uri.Host is "outlook.office.com" or "outlook.office365.com" or "outlook.cloud.microsoft"
            && uri.Segments is ["/", "calendar/", "applink/", "item/", var item]
            && !item.EndsWith('/'))
            return uri.GetLeftPart(UriPartial.Path);

        id = MailboxItemId(id);
        return id.Length == 0 ? null : "https://outlook.office.com/calendar/applink/item/" + Uri.EscapeDataString(id);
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
    // Any host may legitimately appear there - that is the feature - so what this insists on instead is
    // https and no credentials: a link arriving in an invitation must not travel in clear, and a URL like
    // "https://outlook.office.com@evil.test/" reads to a browser as a request for evil.test with
    // "outlook.office.com" as its userinfo. Where the link goes beyond that is the user's call, made by
    // clicking Join, and it is only ever handed to the shell through PopupForm.IsOpenableUrl.
    internal static string? FindLocationUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = LocationUrlRegex().Match(text);
        if (!m.Success) return null;
        var candidate = m.Value.TrimEnd('.', ',', ')', '>', ';', ':');
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0
            && !string.IsNullOrEmpty(uri.Host)
            ? candidate : null;
    }

    // A whole value that is a meeting link, or nothing. Stricter than FindJoinUrl on purpose: there the
    // job is to find a link inside a sentence, here the value claims to be the link, so anything before
    // or after it means it is not what it says. That is also what stops
    // "https://teams.microsoft.com/l/meetup-join/x" counting when it is merely a parameter of someone
    // else's URL - the match has to start at the very beginning of the value.
    internal static string? SanitizeJoinUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var trimmed = candidate.Trim();
        var m = JoinUrlRegex().Match(trimmed);
        return m is { Success: true, Index: 0 } && m.Length == trimmed.Length ? trimmed : null;
    }

    [GeneratedRegex(@"https://(?:teams\.microsoft\.com/l/meetup-join|teams\.live\.com/meet|(?:[\w-]+\.)*zoom\.us/(?:j|my|w)/|meet\.google\.com/|(?:[\w-]+\.)*webex\.com/(?:meet|join|[\w.-]+/j\.php)|(?:[\w-]+\.)*gotomeeting\.com/join|(?:[\w-]+\.)*chime\.aws/)[^\s""'<>]*", RegexOptions.IgnoreCase)]
    private static partial Regex JoinUrlRegex();

    // https only, matching FindLocationUrl: the regex is the first filter and the method the second, and a
    // pattern that still offered http:// would only ever be rejected again a few lines later.
    [GeneratedRegex(@"https://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex LocationUrlRegex();
}
