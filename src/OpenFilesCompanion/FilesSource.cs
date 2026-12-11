using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Companion;
using Microsoft.Win32;

namespace OpenFilesCompanion;

public sealed record FileResult(string Key, string Name, string WebUrl, string Creator,
    string Modified, string Created, string Extension, string Location, string Icon = "", int Priority = 2);
public sealed record FilePage(IReadOnlyList<FileResult> Files, int Next, bool More, long ElapsedMs, string Notice = "");
public sealed record FileGroupPage(int Priority, IReadOnlyList<FileResult> Files, int Next, bool More,
    long ElapsedMs, string Notice = "");
public sealed record FileGroupsPage(IReadOnlyList<FileGroupPage> Groups, long ElapsedMs, string Notice = "");

public sealed class FilesSource : IDisposable
{
    private readonly ITokenProvider tokens;
    private readonly HttpClient http;
    private readonly bool ownsHttp;

    public FilesSource(ITokenProvider tokens, HttpClient? http = null)
    {
        this.tokens = tokens;
        ownsHttp = http is null;
        this.http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }
    private readonly Dictionary<string, FileResult> known = [];
    private CancellationTokenSource? pending;
    private int generation;
    private Ranking? ranking;
    private Cursor? cursor;
    private GroupCursor? groupCursor;

    private sealed record Ranking(string Mine, string? Circle, string Notice, DateTimeOffset Loaded);
    private sealed record Cursor(string Key, Ranking Ranking, int Group = 0, int Offset = 0, int Next = 0);
    private sealed record GroupCursor(string Key, Ranking Ranking, int[] Next, bool[] More);
    private sealed record GroupQuery(IReadOnlyList<FileResult> Files, int Next, bool More);
    private sealed class RankingUnavailableException(string message) : Exception(message);
    private sealed class TokenUnavailableException(string message, Exception inner) : Exception(message, inner);

    public void Cancel() => pending?.Cancel();

    public void Reset()
    {
        Cancel();
        generation++;
        known.Clear();
        cursor = null;
        groupCursor = null;
        ranking = null;
    }

    public async Task<FilePage> SearchAsync(string query, string[] extensions, int from, string scope = "filename")
    {
        var (predicate, searchKey) = BuildSearch(query, extensions, scope, from);
        if (from > 0 && (cursor?.Key != searchKey || cursor.Next != from))
            throw new InvalidOperationException("Start this search again before loading another page.");
        Cancel();
        using var cancellation = new CancellationTokenSource();
        pending = cancellation;
        var ct = cancellation.Token;
        var account = generation;
        var previous = cursor;
        if (from == 0) { known.Clear(); cursor = null; groupCursor = null; }
        var timer = Stopwatch.StartNew();
        try
        {
            var order = from > 0 ? previous!.Ranking : ranking;
            if (order is null || (from == 0 && DateTimeOffset.UtcNow - order.Loaded > TimeSpan.FromMinutes(10)))
            {
                order = await LoadRankingAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (account != generation) throw new OperationCanceledException("The account changed.");
                ranking = order;
            }
            var position = from == 0 ? new Cursor(searchKey, order) : previous!;
            var rows = new List<FileResult>();
            var consumed = 0;
            // Exhaust each disjoint server-side group before fetching the next one.
            // Reordering individual pages would leave older personal files below unrelated files.
            while (position.Group < 3 && rows.Count < 25)
            {
                if (position.Group == 1 && order.Circle is null)
                {
                    position = position with { Group = 2, Offset = 0 };
                    continue;
                }
                var page = await QueryGroupAsync(predicate, order, position.Group, position.Offset, 25 - rows.Count, ct);
                rows.AddRange(page.Files);
                consumed += page.Next - position.Offset;
                if (page.More && page.Next > position.Offset)
                {
                    position = position with { Offset = page.Next };
                    break;
                }
                position = position with { Group = position.Group + 1, Offset = 0 };
            }
            ct.ThrowIfCancellationRequested();
            if (account != generation) throw new OperationCanceledException("The account changed.");
            foreach (var row in rows) known[row.Key] = row;
            cursor = position with { Next = from + consumed };
            return new FilePage(rows, cursor.Next, cursor.Group < 3, timer.ElapsedMilliseconds, order.Notice);
        }
        finally
        {
            if (ReferenceEquals(pending, cancellation)) pending = null;
        }
    }

    public async Task<FileGroupsPage> SearchGroupsAsync(string query, string[] extensions, string scope = "filename")
    {
        var (predicate, searchKey) = BuildSearch(query, extensions, scope, 0);
        Cancel();
        using var cancellation = new CancellationTokenSource();
        pending = cancellation;
        var ct = cancellation.Token;
        var account = generation;
        known.Clear();
        cursor = null;
        groupCursor = null;
        var timer = Stopwatch.StartNew();
        try
        {
            var order = ranking;
            if (order is null || DateTimeOffset.UtcNow - order.Loaded > TimeSpan.FromMinutes(10))
            {
                order = await LoadRankingAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (account != generation) throw new OperationCanceledException("The account changed.");
                ranking = order;
            }

            var groupQueries = Enumerable.Range(0, 3)
                .Select(priority => priority == 1 && order.Circle is null
                    ? Task.FromResult(new GroupQuery([], 0, false))
                    : QueryGroupAsync(predicate, order, priority, 0, 5, ct))
                .ToArray();
            var results = await Task.WhenAll(groupQueries);
            var pages = new List<FileGroupPage>(3);
            var next = new int[3];
            var more = new bool[3];
            for (var priority = 0; priority < 3; priority++)
            {
                var page = results[priority];
                pages.Add(new FileGroupPage(priority, page.Files, page.Next, page.More, 0, order.Notice));
                next[priority] = page.Next;
                more[priority] = page.More;
            }
            ct.ThrowIfCancellationRequested();
            if (account != generation) throw new OperationCanceledException("The account changed.");
            foreach (var file in pages.SelectMany(page => page.Files))
                if (!known.ContainsKey(file.Key)) known[file.Key] = file;
            groupCursor = new GroupCursor(searchKey, order, next, more);
            var elapsed = timer.ElapsedMilliseconds;
            pages = pages.Select(page => page with { ElapsedMs = elapsed }).ToList();
            return new FileGroupsPage(pages, elapsed, order.Notice);
        }
        finally
        {
            if (ReferenceEquals(pending, cancellation)) pending = null;
        }
    }

    public async Task<FileGroupPage> SearchGroupAsync(
        string query, string[] extensions, int priority, int from, string scope = "filename")
    {
        if (priority is < 0 or > 2) throw new ArgumentException("Choose a valid result group.");
        var (predicate, searchKey) = BuildSearch(query, extensions, scope, from);
        var previous = groupCursor;
        if (previous?.Key != searchKey || previous.Next[priority] != from || !previous.More[priority])
            throw new InvalidOperationException("Start this search again before loading more files.");
        Cancel();
        using var cancellation = new CancellationTokenSource();
        pending = cancellation;
        var ct = cancellation.Token;
        var account = generation;
        var timer = Stopwatch.StartNew();
        try
        {
            var page = await QueryGroupAsync(predicate, previous.Ranking, priority, from, 5, ct);
            ct.ThrowIfCancellationRequested();
            if (account != generation || !ReferenceEquals(groupCursor, previous))
                throw new OperationCanceledException("The account or search changed.");
            var next = (int[])previous.Next.Clone();
            var more = (bool[])previous.More.Clone();
            next[priority] = page.Next;
            more[priority] = page.More;
            groupCursor = previous with { Next = next, More = more };
            foreach (var file in page.Files)
                if (!known.ContainsKey(file.Key)) known[file.Key] = file;
            return new FileGroupPage(priority, page.Files, page.Next, page.More,
                timer.ElapsedMilliseconds, previous.Ranking.Notice);
        }
        finally
        {
            if (ReferenceEquals(pending, cancellation)) pending = null;
        }
    }

    private static (string Predicate, string Key) BuildSearch(string query, string[] extensions, string scope, int from)
    {
        if (from < 0 || from > 10000) throw new ArgumentException("Search supports the first 10,000 positions. Narrow the search to find more files.");
        if (query.Length > 1000) throw new ArgumentException("Keep the search under 1,000 characters.");
        if (scope is not ("filename" or "all")) throw new ArgumentException("Choose file names only or file names and contents.");
        extensions = extensions.Select(e => e.Trim().TrimStart('.').ToLowerInvariant()).Distinct().ToArray();
        if (extensions.Length > 20 || extensions.Any(e => !Regex.IsMatch(e, "^[a-z0-9]{1,12}$")))
            throw new ArgumentException("Use up to 20 file extensions, containing letters or numbers.");
        var text = string.IsNullOrWhiteSpace(query) ? "*" : query.Trim();
        if (scope == "filename" && text != "*")
        {
            // Treat filename input as words, never as unrestricted KQL operators or properties.
            var words = Regex.Matches(text, @"[\p{L}\p{M}\p{N}]+").Select(m => m.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (words.Length == 0) throw new ArgumentException("Enter letters or numbers to search file names.");
            text = string.Join(" AND ", words.Select(word => $"FileName:{word}*"));
        }
        var predicate = $"isDocument=true AND ({text})";
        if (extensions.Length > 0)
            predicate += " AND (" + string.Join(" OR ", extensions.Select(e => $"filetype:{e}")) + ")";
        return (predicate, $"{scope}:{predicate}");
    }

    private async Task<GroupQuery> QueryGroupAsync(
        string predicate, Ranking order, int group, int offset, int size, CancellationToken ct)
    {
        var filter = group switch
        {
            0 => order.Mine,
            1 when order.Circle is not null => $"NOT ({order.Mine}) AND ({order.Circle})",
            1 => null,
            _ => $"NOT ({order.Mine})" + (order.Circle is null ? "" : $" AND NOT ({order.Circle})")
        };
        if (filter is null) return new GroupQuery([], offset, false);
        using var response = await SendAsync(TokenResource.Graph, HttpMethod.Post,
            "https://graph.microsoft.com/v1.0/search/query", new
            {
                requests = new[]
                {
                    new
                    {
                        entityTypes = new[] { "driveItem" }, query = new { queryString = $"{predicate} AND ({filter})" },
                        from = offset, size,
                        fields = new[] { "id", "name", "webUrl", "createdBy", "lastModifiedDateTime", "createdDateTime", "parentReference" },
                        sortProperties = new[]
                        {
                            new { name = "LastModifiedTime", isDescending = true },
                            new { name = "Created", isDescending = true }
                        }
                    }
                }
            }, ct);
        if ((int)response.StatusCode == 429)
            throw new InvalidOperationException("Microsoft is limiting requests. Wait before trying again.");
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException(
                $"This account or tenant does not permit file search{await ReasonAsync(response, ct)}.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"File search returned HTTP {(int)response.StatusCode}{await ReasonAsync(response, ct)}. Try another query or sign in again.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var container = document.RootElement.GetProperty("value")[0].GetProperty("hitsContainers")[0];
        var files = new List<FileResult>();
        if (container.TryGetProperty("hits", out var hits))
        {
            foreach (var hit in hits.EnumerateArray())
            {
                var resource = hit.GetProperty("resource");
                var name = Read(resource, "name");
                var rawUrl = Read(resource, "webUrl");
                if (name.Length == 0 || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var url) ||
                    url.Scheme != "https" || url.UserInfo.Length != 0)
                    throw new InvalidOperationException("Search returned a file without a usable name or HTTPS location.");
                var creator = resource.TryGetProperty("createdBy", out var by) && by.TryGetProperty("user", out var user)
                    ? Read(user, "displayName") : "";
                files.Add(new FileResult(url.AbsoluteUri, name, url.AbsoluteUri,
                    creator.Length == 0 ? "Creator unavailable" : creator,
                    Read(resource, "lastModifiedDateTime"), Read(resource, "createdDateTime"),
                    Path.GetExtension(name).TrimStart('.').ToLowerInvariant(), url.Host, Priority: group));
            }
        }
        var more = container.TryGetProperty("moreResultsAvailable", out var available) && available.GetBoolean();
        return new GroupQuery(files, offset + files.Count, more);
    }

    private async Task<Ranking> LoadRankingAsync(CancellationToken ct)
    {
        using var me = await ReadJsonAsync(TokenResource.Graph, "https://graph.microsoft.com/v1.0/me?$select=id,userPrincipalName,mail", ct);
        if (!Guid.TryParse(Read(me.RootElement, "id"), out var id))
            throw new InvalidOperationException("Microsoft did not return your account ID. Sign in again.");
        var addresses = new[] { Read(me.RootElement, "userPrincipalName"), Read(me.RootElement, "mail") }
            .Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (addresses.Length == 0) throw new InvalidOperationException("Microsoft did not return your sign-in address. Sign in again.");
        var claims = string.Join(" OR ", addresses.Select(a => Quote($"i:0#.f|membership|{a.ToLowerInvariant()}")));
        var mine = $"AuthorOWSUSER:({claims}) OR EditorOWSUSER:({claims}) OR ModifierAADIDs:{Quote(id.ToString())}";

        var sources = await Task.WhenAll(
            OptionalPeopleAsync("Team", TeamAsync, ct),
            OptionalPeopleAsync("Frequent collaborator", CollaboratorsAsync, ct));
        var people = sources.SelectMany(s => s.Ids).Where(p => p != id).Distinct().ToArray();
        var notices = sources.Select(s => s.Notice).Where(s => s.Length > 0).ToList();
        if (people.Length > 50) notices.Add("Team and collaborator priority uses the first 50 people.");
        var circle = people.Length == 0 ? null :
            $"ModifierAADIDs:({string.Join(" OR ", people.Take(50).Select(p => Quote(p.ToString())))})";
        return new Ranking(mine, circle, string.Join(" ", notices), DateTimeOffset.UtcNow);
    }

    private async Task<IReadOnlyList<Guid>> TeamAsync(CancellationToken ct)
    {
        var ids = new List<Guid>();
        var reportsTask = ReadJsonAsync(TokenResource.Graph,
            "https://graph.microsoft.com/v1.0/me/directReports?$select=id&$top=100", ct);
        var managerTask = ManagerIdAsync(ct);
        await Task.WhenAll(reportsTask, managerTask);
        using var reports = await reportsTask;
        AddUsers(reports.RootElement, ids);
        var managerId = await managerTask;
        if (managerId is null) return ids;
        ids.Add(managerId.Value);
        using var peers = await ReadJsonAsync(TokenResource.Graph,
            $"https://graph.microsoft.com/v1.0/users/{managerId.Value}/directReports?$select=id&$top=100", ct);
        AddUsers(peers.RootElement, ids);
        return ids;
    }

    private async Task<Guid?> ManagerIdAsync(CancellationToken ct)
    {
        try
        {
            using var manager = await ReadJsonAsync(TokenResource.Graph,
                "https://graph.microsoft.com/v1.0/me/manager?$select=id", ct);
            if (!Guid.TryParse(Read(manager.RootElement, "id"), out var managerId))
                throw new RankingUnavailableException("Microsoft did not return your manager's directory ID.");
            return managerId;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static void AddUsers(JsonElement response, List<Guid> ids)
    {
        foreach (var user in response.GetProperty("value").EnumerateArray())
            if (Read(user, "@odata.type") is "" or "#microsoft.graph.user" && Guid.TryParse(Read(user, "id"), out var id))
                ids.Add(id);
        if (Read(response, "@odata.nextLink").Length > 0)
            throw new RankingUnavailableException("The team directory exceeds the supported 100-person page.");
    }

    private async Task<IReadOnlyList<Guid>> CollaboratorsAsync(CancellationToken ct)
    {
        // Use the same ranked people source as People Companion, not chat or meeting contents.
        using var response = await SendAsync(TokenResource.Outlook, HttpMethod.Post,
            $"{tokens.Host}/search/api/v1/suggestions", PeopleSuggestions.CreateRequest("", 25, organizationUsersOnly: true), ct);
        await EnsureSuccessAsync(response, HttpMethod.Post, "/search/api/v1/suggestions", ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var ids = new List<Guid>();
        foreach (var group in json.RootElement.GetProperty("Groups").EnumerateArray())
            foreach (var person in group.GetProperty("Suggestions").EnumerateArray())
            {
                if (Read(person, "PeopleSubtype") != "OrganizationUser") continue;
                var key = Read(person, "ExternalDirectoryObjectId");
                if (key.Length == 0) key = Read(person, "Id").Split('@')[0];
                if (Guid.TryParse(key, out var id)) ids.Add(id);
            }
        return ids;
    }

    private static async Task<(IReadOnlyList<Guid> Ids, string Notice)> OptionalPeopleAsync(
        string name, Func<CancellationToken, Task<IReadOnlyList<Guid>>> load, CancellationToken ct)
    {
        try { return (await load(ct), ""); }
        catch (RankingUnavailableException ex) { return ([], $"{name} priority is unavailable. {ex.Message}"); }
        catch (TokenUnavailableException ex) { return ([], $"{name} priority is unavailable. {ex.Message}"); }
        catch (HttpRequestException ex)
        {
            var reason = ex.StatusCode is { } status ? $"HTTP {(int)status}" : "connection failed";
            return ([], $"{name} priority is unavailable ({reason}). Other search groups still work.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or TimeoutException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ([], $"{name} priority is unavailable. Other search groups still work.");
        }
    }

    private async Task<JsonDocument> ReadJsonAsync(string resource, string url, CancellationToken ct)
    {
        using var response = await SendAsync(resource, HttpMethod.Get, url, null, ct);
        await EnsureSuccessAsync(response, HttpMethod.Get, new Uri(url).AbsolutePath, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    // Keep Microsoft's error code and reason so a rejected sign-in can be diagnosed from the message alone.
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        var request = $"{method.Method} {path} returned HTTP {(int)response.StatusCode}{Reason(response, body)}";
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            throw new HttpRequestException($"{request}.", null, response.StatusCode);
        // A Conditional Access challenge asking for interaction (often after a network or location
        // change) is satisfied by signing in again in the visible window, which keeps the session.
        // Switching accounts only clears that session, so it is the wrong advice here.
        var guidance = RequiresInteraction(response, body)
            ? "Your security policy asked to verify this sign-in again, often after a network or location change. Use Sign in to verify. Switch account is only needed for a different account."
            : "Use Switch account to sign in again.";
        throw new HttpRequestException($"Microsoft rejected the sign-in token. {request}. {guidance}", null, response.StatusCode);
    }

    // The CAE claims challenge Microsoft sends when a policy needs the user to verify again.
    private static bool RequiresInteraction(HttpResponseMessage response, string body)
    {
        if (body.Contains("InteractionRequired", StringComparison.OrdinalIgnoreCase)) return true;
        if (response.Headers.TryGetValues("WWW-Authenticate", out var challenges))
            foreach (var challenge in challenges)
                if (Regex.IsMatch(challenge, @"\berror=""(insufficient_claims|interaction_required)""", RegexOptions.IgnoreCase))
                    return true;
        return false;
    }

    private static async Task<string> ReasonAsync(HttpResponseMessage response, CancellationToken ct)
        => Reason(response, await response.Content.ReadAsStringAsync(ct));

    private static string Reason(HttpResponseMessage response, string body)
    {
        var parts = new List<string>();
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                parts.Add(string.Join(": ", new[] { Read(error, "code"), Read(error, "message") }.Where(s => s.Length > 0)));
        }
        catch (JsonException) { }
        // Only the challenge's error fields are kept. Claims and token text are never shown.
        if (response.Headers.TryGetValues("WWW-Authenticate", out var challenges))
            foreach (var challenge in challenges)
                parts.AddRange(Regex.Matches(challenge, @"\b(error|error_description)=""([^""]*)""", RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[2].Value));
        var reason = Regex.Replace(Regex.Replace(string.Join("; ", parts.Where(s => s.Length > 0)), @"\s+", " "),
            @"eyJ[\w-]*\.[\w-]*\.[\w-]*", "[token]").Trim();
        if (reason.Length > 300) reason = reason[..299] + "…";
        return reason.Length == 0 ? "" : $" ({reason})";
    }

    private async Task<HttpResponseMessage> SendAsync(string resource, HttpMethod method, string url, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string authorization;
            try { authorization = await tokens.GetTokenAsync(resource).WaitAsync(TimeSpan.FromSeconds(90), ct); }
            catch (InvalidOperationException ex) { throw new TokenUnavailableException(ex.Message, ex); }
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
            if (body is not null) request.Content = JsonContent.Create(body);
            var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                tokens.Invalidate(resource);
                continue;
            }
            return response;
        }
    }

    private static string Quote(string value) => $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    public string Act(string key, string action)
    {
        if (!known.TryGetValue(key, out var file))
            throw new InvalidOperationException("This result has expired. Search again before opening or copying it.");
        if (action == "copy")
        {
            Clipboard.SetText(file.WebUrl);
            return "Online location copied. No sharing permissions changed.";
        }
        if (action is not ("desktop" or "web"))
            throw new InvalidOperationException("This file action is not available.");
        if (action == "desktop")
        {
            var scheme = file.Extension switch
            {
                "doc" or "docx" or "docm" => "ms-word",
                "xls" or "xlsx" or "xlsm" or "xlsb" => "ms-excel",
                "ppt" or "pptx" or "pptm" => "ms-powerpoint",
                _ => null
            };
            using var registered = scheme is null ? null : Registry.ClassesRoot.OpenSubKey(scheme);
            if (registered is not null)
            {
                try
                {
                    Launch($"{scheme}:ofv|u|{file.WebUrl.Replace("|", "%7C")}");
                    return "Sent to the desktop app.";
                }
                catch (Win32Exception)
                {
                    Launch(BrowserUrl(file.WebUrl));
                    return "Desktop launch failed. Opened the web viewer instead.";
                }
            }
            Launch(BrowserUrl(file.WebUrl));
            return "No supported desktop handler found. Opened the web viewer instead.";
        }
        Launch(BrowserUrl(file.WebUrl));
        return "Opened in the web browser.";
    }

    internal static string BrowserUrl(string webUrl)
    {
        var url = new UriBuilder(webUrl);
        // Direct SharePoint file paths can dispatch to Office. Ask for the browser view explicitly.
        var parts = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part =>
            {
                var key = Uri.UnescapeDataString(part.Split('=')[0]);
                return !key.Equals("web", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("download", StringComparison.OrdinalIgnoreCase);
            });
        url.Query = string.Join("&", parts.Append("web=1"));
        return url.Uri.AbsoluteUri;
    }

    private static string Read(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static void Launch(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public void Dispose()
    {
        Reset();
        if (ownsHttp) http.Dispose();
    }
}
