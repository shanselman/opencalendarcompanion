using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Companion;

namespace OpenPeopleCompanion;

public sealed record Person(
    string? Id, string Name, string? Email, string? Upn, string? Title, string? Department,
    string? Office, string? Company, IReadOnlyList<Phone> Phones, bool? AccountEnabled = null);

// Type is "Business" or "Mobile" from Graph, or Outlook's own phone type; null when unknown.
public sealed record Phone(string Number, string? Type);

// Someone's place in the org: their managers (top of the org first), peers and direct reports.
public sealed record OrgView(Person Person, IReadOnlyList<Person> Managers, IReadOnlyList<Person> Peers, IReadOnlyList<Person> Reports, bool HasMoreManagers = false);
public sealed record Meeting(string Subject, string Start, string End, IReadOnlyList<Person> People);
public sealed record OrgProgress(string Stage, Person? Person = null, IReadOnlyList<Person>? People = null);

// Reads people the same way Outlook on the web's People page does: Outlook's people search
// (for top people and search), Microsoft Graph (for the org chart) and Outlook's photo service.
sealed class PeopleSource(ITokenProvider tokens, HttpClient? client = null)
{
    const string UserFields = "id,displayName,mail,userPrincipalName,jobTitle,department,officeLocation,companyName,businessPhones,mobilePhone,accountEnabled";
    internal const int InitialManagerLevels = 3;
    internal const int MaxManagerLevels = 15;
    // The directory walk stops here. It used to be a bare `list.Count < 500` in the loop condition, which
    // capped how many people were collected but said nothing about where the next page came from; the
    // ceiling now travels with PagedRequests, which also refuses an off-origin nextLink.
    const int MaxDirectoryPeople = 500;
    readonly HttpClient http = client ?? CompanionHttp.Shared;
    readonly ConcurrentDictionary<string, Task<string?>> photos = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Task<Person?>> managers = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Task<int?>> reportCounts = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim photoGate = new(4);
    readonly SemaphoreSlim countGate = new(4);

    Task<IReadOnlyList<string>>? myAddresses;

    public void Reset() { photos.Clear(); managers.Clear(); reportCounts.Clear(); myAddresses = null; }

    // An empty query returns the people you work with most, ranked by Outlook.
    // Outlook doesn't match departments, so people whose department starts with the query follow its results.
    public async Task<IReadOnlyList<Person>> SearchAsync(string query, int size, CancellationToken ct = default)
    {
        var department = query.Trim().Length >= 2 ? DepartmentAsync(query.Trim(), size, ct) : null;
        var body = PeopleSuggestions.CreateRequest(query, size);
        var json = await SendJsonAsync(TokenResource.Outlook, HttpMethod.Post, $"{tokens.Host}/search/api/v1/suggestions", body, ct);
        var people = ParseSuggestions(json);
        if (department == null) return people;
        var seen = people.Select(p => p.Id ?? p.Email).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. people, .. (await department).Where(p => (p.Id ?? p.Email) is not { } key || seen.Add(key))];
    }

    async Task<List<Person>> DepartmentAsync(string query, int size, CancellationToken ct)
    {
        try
        {
            // The query is free text from the search box going into an OData $filter. The single quotes are
            // doubled and the whole filter percent-encoded, so a department name cannot close the literal it
            // is inside or start a path. GraphFilterTests pins both halves.
            var filter = Uri.EscapeDataString($"startsWith(department,'{query.Replace("'", "''")}')");
            var json = await SendJsonAsync(TokenResource.Graph, HttpMethod.Get, $"https://graph.microsoft.com/v1.0/users?$filter={filter}&$select={UserFields}&$top={size}", null, ct);
            return Sort(Arr(Get(json, "value")).OfType<JsonNode>().Select(MapUser));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    internal static IReadOnlyList<Person> ParseSuggestions(JsonNode json)
    {
        var list = new List<Person>();
        foreach (var group in Arr(Get(json, "Groups")))
            foreach (var s in Arr(Get(group, "Suggestions")))
            {
                if (s == null) continue;
                var first = Arr(Get(s, "EmailAddresses")).FirstOrDefault();
                var email = Str(first) ?? Str(Get(first, "Address")) ?? Str(Get(s, "EmailAddress")) ?? Str(Get(s, "UserPrincipalName"));
                var name = Str(Get(s, "DisplayName")) ?? email;
                if (name == null) continue;
                var phones = Arr(Get(s, "Phones")).Select(p => Str(p) is { } n ? new Phone(n, null) : Str(Get(p, "Number")) is { } number ? new Phone(number, Str(Get(p, "Type"))) : null)
                    .OfType<Phone>().DistinctBy(p => p.Number).ToList();
                // Id is "objectId@tenantId".
                var id = Str(Get(s, "ExternalDirectoryObjectId")) ?? Str(Get(s, "Id"))?.Split('@')[0];
                list.Add(new Person(id, name, email, Str(Get(s, "UserPrincipalName")),
                    Str(Get(s, "JobTitle")), Str(Get(s, "Department")), Str(Get(s, "OfficeLocation")), Str(Get(s, "CompanyName")), phones));
            }
        return list;
    }

    // People from your recent meetings, most frequent first.
    public async Task<IReadOnlyList<Person>> RecentAsync(string myEmail, CancellationToken ct = default)
    {
        var end = DateTime.Now.Date.AddDays(1);
        var url = $"{tokens.Host}/api/v2.0/me/calendarview?startDateTime={end.AddDays(-21):yyyy-MM-ddTHH:mm:ss}&endDateTime={end:yyyy-MM-ddTHH:mm:ss}&$top=250&$select=Attendees,Organizer";
        var json = await SendJsonAsync(TokenResource.Outlook, HttpMethod.Get, url, null, ct);
        return ParseRecent(json, myEmail);
    }

    internal static IReadOnlyList<Person> ParseRecent(JsonNode json, string myEmail)
    {
        var counts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Arr(Get(json, "value")))
        {
            // Big meetings say little about who you work with.
            var attendees = Arr(Get(e, "Attendees"));
            if (attendees.Count > 25) continue;
            var people = attendees.Select(a => Get(a, "EmailAddress")).Append(Get(Get(e, "Organizer"), "EmailAddress"));
            foreach (var p in people)
            {
                var email = Str(Get(p, "Address"));
                if (email == null || !email.Contains('@') || email.Equals(myEmail, StringComparison.OrdinalIgnoreCase)) continue;
                var name = Str(Get(p, "Name")) ?? email;
                counts[email] = counts.TryGetValue(email, out var c) ? (c.Name, c.Count + 1) : (name, 1);
            }
        }
        return counts.OrderByDescending(kv => kv.Value.Count).Take(30)
            .Select(kv => new Person(null, kv.Value.Name, kv.Key, null, null, null, null, null, [])).ToList();
    }

    // The meeting you're in right now, with everyone else invited; null when there isn't one.
    public async Task<Meeting?> CurrentMeetingAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var url = $"{tokens.Host}/api/v2.0/me/calendarview?startDateTime={now:yyyy-MM-ddTHH:mm:ss}Z&endDateTime={now.AddMinutes(1):yyyy-MM-ddTHH:mm:ss}Z&$top=50" +
            "&$select=Subject,Start,End,IsAllDay,IsCancelled,IsOrganizer,ResponseStatus,Attendees,Organizer";
        var events = SendJsonAsync(TokenResource.Outlook, HttpMethod.Get, url, null, ct);
        var mine = MyAddressesAsync(ct);
        return ParseCurrentMeeting(await events, await mine, now);
    }

    async Task<IReadOnlyList<string>> MyAddressesAsync(CancellationToken ct)
    {
        var task = myAddresses ??= LoadMyAddressesAsync();
        var addresses = await task.WaitAsync(ct);
        if (addresses.Count == 0 && ReferenceEquals(myAddresses, task)) myAddresses = null;
        return addresses;
    }

    async Task<IReadOnlyList<string>> LoadMyAddressesAsync()
    {
        try
        {
            var user = await GetUserAsync("me", CancellationToken.None);
            return new[] { user?.Email, user?.Upn }
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    internal static Meeting? ParseCurrentMeeting(JsonNode json, string myEmail, DateTime nowUtc) =>
        ParseCurrentMeeting(json, string.IsNullOrWhiteSpace(myEmail) ? [] : [myEmail], nowUtc);

    internal static Meeting? ParseCurrentMeeting(JsonNode json, IEnumerable<string> myAddresses, DateTime nowUtc)
    {
        var self = myAddresses.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        Meeting? best = null;
        var bestStart = DateTime.MinValue;
        foreach (var e in Arr(Get(json, "value")))
        {
            if (Bool(Get(e, "IsAllDay")) || Bool(Get(e, "IsCancelled"))) continue;
            var response = Str(Get(Get(e, "ResponseStatus"), "Response"));
            if (string.Equals(response, "Declined", StringComparison.OrdinalIgnoreCase)) continue;
            if (Utc(Get(e, "Start")) is not { } start || Utc(Get(e, "End")) is not { } end || start > nowUtc || end <= nowUtc) continue;
            var attendees = Arr(Get(e, "Attendees"));
            if (attendees.Count == 0) continue;
            var isOrganizer = Bool(Get(e, "IsOrganizer")) || string.Equals(response, "Organizer", StringComparison.OrdinalIgnoreCase);
            var organizer = Get(Get(e, "Organizer"), "EmailAddress");
            var people = new List<Person>();
            var seen = new HashSet<string>(self, StringComparer.OrdinalIgnoreCase);
            if (isOrganizer && Str(Get(organizer, "Address")) is { } organizerEmail) seen.Add(organizerEmail);
            var candidates = attendees
                .Where(a => !string.Equals(Str(Get(a, "Type")), "Resource", StringComparison.OrdinalIgnoreCase))
                .Select(a => Get(a, "EmailAddress"));
            if (!isOrganizer) candidates = candidates.Prepend(organizer);
            foreach (var p in candidates)
            {
                var email = Str(Get(p, "Address"));
                if (email == null || !email.Contains('@') || !seen.Add(email)) continue;
                people.Add(new Person(null, Str(Get(p, "Name")) ?? email, email, null, null, null, null, null, []));
            }
            // When meetings overlap, the one that started most recently is the one you just joined.
            if (people.Count == 0 || start < bestStart) continue;
            best = new Meeting(Str(Get(e, "Subject")) ?? "Untitled meeting", start.ToString("o"), end.ToString("o"), people);
            bestStart = start;
        }
        return best;
    }

    static DateTime? Utc(JsonNode? time) =>
        Str(Get(time, "DateTime")) is { } s && (Str(Get(time, "TimeZone")) ?? "UTC") == "UTC" &&
        DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // key is a directory object id, a UPN or an email address; "me" for yourself.
    public async Task<OrgView> OrgAsync(string key, int maxManagerLevels = InitialManagerLevels,
        Action<OrgProgress>? progress = null, CancellationToken ct = default)
    {
        if (maxManagerLevels is < 1 or > MaxManagerLevels) throw new ArgumentOutOfRangeException(nameof(maxManagerLevels));
        // Both are sentences written for the person in front of the popup, so they are marked as such:
        // FriendlyError lets a UserFacingException through as it stands and replaces anything else with a
        // general fault, which would throw away the one thing we know about this failure.
        var person = await GetUserAsync(key, ct) ?? throw new UserFacingException("That person isn't in your organization's directory.");
        if (person.Id == null) throw new UserFacingException("This directory entry has no user ID.");
        progress?.Invoke(new OrgProgress("person", Person: person));
        async Task<List<Person>> LoadReportsAsync(string id, string stage)
        {
            var people = Sort(await ListAsync($"users/{id}/directReports?$select={UserFields}&$top=100", ct, excludeDisabled: true));
            progress?.Invoke(new OrgProgress(stage, People: stage == "peers"
                ? people.Where(p => p.Id != person.Id).ToList() : people));
            return people;
        }
        var reportsTask = LoadReportsAsync(person.Id, "reports");
        _ = reportsTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        Task<List<Person>>? peersTask = null;
        var chain = new List<Person>();
        for (var id = person.Id; chain.Count < maxManagerLevels;)
        {
            var manager = await ManagerAsync(id, ct);
            if (manager?.Id == null || manager.Id == person.Id || chain.Any(m => m.Id == manager.Id)) break;
            chain.Insert(0, manager);
            progress?.Invoke(new OrgProgress("managers", People: chain.Where(IsNotDisabled).ToList()));
            if (peersTask == null)
            {
                peersTask = LoadReportsAsync(manager.Id, "peers");
                _ = peersTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            id = manager.Id;
        }
        var peers = peersTask == null ? [] : (await peersTask).Where(p => p.Id != person.Id).ToList();
        // Only offer more when the chain really goes higher, not just because it hit the limit.
        var hasMore = chain.Count == maxManagerLevels && maxManagerLevels < MaxManagerLevels &&
            await ManagerAsync(chain[0].Id!, ct) is { Id: not null } top && top.Id != person.Id && chain.All(m => m.Id != top.Id);
        return new OrgView(person, chain.Where(IsNotDisabled).ToList(), peers, await reportsTask, hasMore);
    }

    static List<Person> Sort(IEnumerable<Person> people) => people.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    static bool IsNotDisabled(Person person) => person.AccountEnabled != false;

    async Task<Person?> GetUserAsync(string key, CancellationToken ct)
    {
        var path = key == "me" ? "me" : "users/" + Uri.EscapeDataString(key);
        try { return MapUser(await SendJsonAsync(TokenResource.Graph, HttpMethod.Get, $"https://graph.microsoft.com/v1.0/{path}?$select={UserFields}", null, ct)); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && key.Contains('@'))
        {
            // Email addresses and sign-in names (UPNs) usually match, but not always.
            var filter = Uri.EscapeDataString($"mail eq '{key.Replace("'", "''")}'");
            var found = await ListAsync($"users?$filter={filter}&$select={UserFields}", ct);
            return found.FirstOrDefault();
        }
    }

    Task<Person?> ManagerAsync(string id, CancellationToken ct) => managers.GetOrAdd(id, async _ =>
    {
        try { return MapUser(await SendJsonAsync(TokenResource.Graph, HttpMethod.Get, $"https://graph.microsoft.com/v1.0/users/{id}/manager?$select={UserFields}", null, ct)); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    });

    // How many people report directly to someone, or null when the directory won't say.
    public Task<int?> ReportCountAsync(string id) => reportCounts.GetOrAdd(id, async _ =>
    {
        await countGate.WaitAsync();
        try
        {
            var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(id)}/directReports/microsoft.graph.user/$count";
            using var res = await SendAsync(TokenResource.Graph, HttpMethod.Get, url, null, default, eventual: true);
            return res.IsSuccessStatusCode && int.TryParse(await res.Content.ReadAsStringAsync(), out var n) ? n : (int?)null;
        }
        catch (HttpRequestException) { return null; }
        finally { countGate.Release(); }
    });

    async Task<List<Person>> ListAsync(string path, CancellationToken ct, bool excludeDisabled = false)
    {
        var list = new List<Person>();
        var scanned = 0;
        string? url = "https://graph.microsoft.com/v1.0/" + path;
        while (url != null)
        {
            var json = await SendJsonAsync(TokenResource.Graph, HttpMethod.Get, url, null, ct);
            foreach (var u in Arr(Get(json, "value")))
                if (u != null && (Str(Get(u, "@odata.type")) ?? "#microsoft.graph.user") == "#microsoft.graph.user")
                {
                    scanned++;
                    if (!excludeDisabled || Get(u, "accountEnabled") is not JsonValue enabled ||
                        !enabled.TryGetValue<bool>(out var value) || value) list.Add(MapUser(u));
                }
            // Graph's own nextLink is text in a response body: followed blindly it posts this bearer token
            // to whatever absolute URL a response names. See PagedRequests.
            url = PagedRequests.Next(json, url, scanned, MaxDirectoryPeople);
        }
        return list;
    }

    internal static Person MapUser(JsonNode u)
    {
        var phones = Arr(Get(u, "businessPhones")).Select(p => Str(p) is { } n ? new Phone(n, "Business") : null)
            .Append(Str(Get(u, "mobilePhone")) is { } mobile ? new Phone(mobile, "Mobile") : null)
            .OfType<Phone>().DistinctBy(p => p.Number).ToList();
        var email = Str(Get(u, "mail")) ?? Str(Get(u, "userPrincipalName"));
        return new Person(Str(Get(u, "id")), Str(Get(u, "displayName")) ?? email ?? "(Unknown)", email, Str(Get(u, "userPrincipalName")),
            Str(Get(u, "jobTitle")), Str(Get(u, "department")), Str(Get(u, "officeLocation")), Str(Get(u, "companyName")), phones,
            Get(u, "accountEnabled") is JsonValue enabled && enabled.TryGetValue<bool>(out var accountEnabled) ? accountEnabled : null);
    }

    // A data: URL for the person's photo, or null when they don't have one.
    public Task<string?> PhotoAsync(string email) => photos.GetOrAdd(email, async _ =>
    {
        await photoGate.WaitAsync();
        try
        {
            var escapedEmail = Uri.EscapeDataString(email).Replace("%40", "@", StringComparison.OrdinalIgnoreCase);
            var url = $"{tokens.Host}/PeopleGraphVx/v1.0/people/SMTP:{escapedEmail}/fetchResizedPhoto(height=96,width=96,allowResizeUp=true)/$value";
            using var res = await SendAsync(TokenResource.Outlook, HttpMethod.Get, url, null, default);
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (!res.IsSuccessStatusCode || !type.StartsWith("image/")) return null;
            return $"data:{type};base64,{Convert.ToBase64String(await res.Content.ReadAsByteArrayAsync())}";
        }
        catch (HttpRequestException) { return null; }
        finally { photoGate.Release(); }
    });

    async Task<JsonNode> SendJsonAsync(string resource, HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        using var res = await SendAsync(resource, method, url, body, ct);
        res.EnsureSuccessStatusCode();
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
    }

    async Task<HttpResponseMessage> SendAsync(string resource, HttpMethod method, string url, JsonNode? body, CancellationToken ct, bool eventual = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetTokenAsync(resource);
            using var req = new HttpRequestMessage(method, url);
            var parts = token.Split(' ', 2);
            req.Headers.Authorization = new AuthenticationHeaderValue(parts[0], parts[1]);
            // Graph only counts directory objects with advanced queries.
            if (eventual) req.Headers.Add("ConsistencyLevel", "eventual");
            if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { res.Dispose(); tokens.Invalidate(resource); continue; }
            return res;
        }
    }

    // Response shapes vary by tenant and endpoint version, so never assume a node's type.
    static JsonNode? Get(JsonNode? n, string name) => n is JsonObject o ? o[name] : null;
    static JsonArray Arr(JsonNode? n) => n as JsonArray ?? [];
    static string? Str(JsonNode? n)
    {
        if (n is not JsonValue || n.GetValueKind() != JsonValueKind.String) return null;
        // Outlook wraps matching search text in private-use highlight delimiters.
        var value = ((string?)n)?.Replace("\uE000", "").Replace("\uE001", "");
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
