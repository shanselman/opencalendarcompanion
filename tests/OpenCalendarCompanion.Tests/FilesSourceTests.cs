using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Companion;
using OpenFilesCompanion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class FilesSourceTests
{
    [Fact]
    public async Task DefaultSearchRestrictsEveryTermToTheFileName()
    {
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.StartsWith("isDocument=true AND (FileName:change* AND FileName:safety*) AND (",
                body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString());
            return Page();
        }));
        using var source = new FilesSource(new Tokens(), client);
        await source.SearchAsync("change safety", [], 0);
    }

    [Fact]
    public async Task EveryPageRequestsGlobalModifiedThenCreatedSortAndReturnsBothDates()
    {
        var bodies = new List<JsonElement>();
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal("https://graph.microsoft.com/v1.0/search/query", request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            bodies.Add(body.RootElement.Clone());
            return Page(more: bodies.Count == 1);
        }));
        using var source = new FilesSource(new Tokens(), client);
        var first = await source.SearchAsync("budget", ["XLSX", ".xlsx"], 0);
        var second = await source.SearchAsync("budget", ["xlsx"], first.Next);

        Assert.Equal("2026-12-05T12:00:00Z", first.Files[0].Modified);
        Assert.Equal("2026-11-01T12:00:00Z", first.Files[0].Created);
        Assert.Equal(2, second.Next);
        foreach (var body in bodies)
        {
            var search = body.GetProperty("requests")[0];
            Assert.StartsWith("isDocument=true AND (FileName:budget*) AND (filetype:xlsx) AND (", search.GetProperty("query").GetProperty("queryString").GetString());
            var sort = search.GetProperty("sortProperties").EnumerateArray().ToArray();
            Assert.Equal(["LastModifiedTime", "Created"], sort.Select(p => p.GetProperty("name").GetString()));
            Assert.All(sort, p => Assert.True(p.GetProperty("isDescending").GetBoolean()));
            Assert.Contains("createdDateTime", search.GetProperty("fields").EnumerateArray().Select(p => p.GetString()));
        }
        Assert.Equal([0, 1], bodies.Select(b => b.GetProperty("requests")[0].GetProperty("from").GetInt32()));
    }

    [Fact]
    public async Task WiderSearchIsExplicitAndPaginationCannotChangeScope()
    {
        var queries = new List<string>();
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            queries.Add(body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString()!);
            return Page(more: true);
        }));
        using var source = new FilesSource(new Tokens(), client);
        await source.SearchAsync("change safety", [], 0, "all");
        Assert.StartsWith("isDocument=true AND (change safety) AND (", queries[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("change safety", [], 1));
        await source.SearchAsync("*", [], 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("*", [], 1, "all"));
        await Assert.ThrowsAsync<ArgumentException>(() => source.SearchAsync("change", [], 0, "unknown"));
        Assert.Equal(2, queries.Count);
    }

    [Theory]
    [InlineData("Budget (FY26) - Final.xlsx", "FileName:Budget* AND FileName:FY26* AND FileName:Final* AND FileName:xlsx*")]
    [InlineData("change\" OR contents:secret", "FileName:change* AND FileName:OR* AND FileName:contents* AND FileName:secret*")]
    [InlineData("change CHANGE safety", "FileName:change* AND FileName:safety*")]
    [InlineData("café budget", "FileName:café* AND FileName:budget*")]
    public async Task FileNameWordsCannotEscapeIntoAnUnrestrictedQuery(string query, string expected)
    {
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.StartsWith($"isDocument=true AND ({expected}) AND (",
                body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString());
            return Page();
        }));
        using var source = new FilesSource(new Tokens(), client);
        await source.SearchAsync(query, [], 0);
    }

    [Fact]
    public async Task PunctuationOnlyDoesNotSilentlySearchAllFiles()
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Graph must not be called.")));
        using var source = new FilesSource(new Tokens(), client);
        await Assert.ThrowsAsync<ArgumentException>(() => source.SearchAsync("\"()", [], 0));
    }

    [Theory]
    [InlineData("https://tenant.sharepoint.com/Docs/Plan.pptx", "https://tenant.sharepoint.com/Docs/Plan.pptx?web=1")]
    [InlineData("https://tenant.sharepoint.com/Docs/A%20B.docx?x=a%26b#page=2", "https://tenant.sharepoint.com/Docs/A%20B.docx?x=a%26b&web=1#page=2")]
    [InlineData("https://tenant.sharepoint.com/Docs/A.pdf?web=0&WEB=0&download=1&x=2#page=3", "https://tenant.sharepoint.com/Docs/A.pdf?x=2&web=1#page=3")]
    public void BrowserViewOverridesDownloadAndClientPreferenceWithoutLosingOtherUrlParts(string input, string expected)
    {
        Assert.Equal(expected, FilesSource.BrowserUrl(input));
    }

    [Fact]
    public async Task RemovedShareAndPreviousAccountActionsNeverLaunchAnything()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Page())));
        using var source = new FilesSource(new Tokens(), client);
        var page = await source.SearchAsync("*", [], 0);
        var key = page.Files[0].Key;

        Assert.Throws<InvalidOperationException>(() => source.Act(key, "share"));
        source.Reset();
        Assert.Throws<InvalidOperationException>(() => source.Act(key, "web"));
        Assert.Throws<InvalidOperationException>(() => source.Act(key, "copy"));
    }

    [Fact]
    public async Task NewSearchCancelsOldSearchAndResetCancelsCurrentSearch()
    {
        var entered = new TaskCompletionSource();
        using var client = new HttpClient(new Handler(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Page();
        }));
        using var source = new FilesSource(new Tokens(), client);
        var first = source.SearchAsync("old", [], 0);
        await entered.Task;
        var second = source.SearchAsync("new", [], 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        source.Reset();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task PaginationCannotReuseAnotherQueryAndInvalidExtensionsNeverReachGraph()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(Page()); }));
        using var source = new FilesSource(new Tokens(), client);
        await source.SearchAsync("first", [], 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("different", [], 25));
        await Assert.ThrowsAsync<ArgumentException>(() => source.SearchAsync("*", ["pdf) OR *"], 0));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ExpiredGraphTokenIsInvalidatedAndRetriedOnce()
    {
        var requests = 0;
        var tokens = new Tokens();
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(
            ++requests == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Page())));
        using var source = new FilesSource(tokens, client);
        var page = await source.SearchAsync("*", [], 0);
        Assert.Single(page.Files);
        Assert.Equal(2, requests);
        Assert.Equal(1, tokens.Invalidations);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "HTTP 400")]
    [InlineData(HttpStatusCode.Forbidden, "does not permit")]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting requests")]
    public async Task SearchFailuresAreExplicitAndNeverBecomeSuccessfulEmptyPages(HttpStatusCode status, string message)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status))));
        using var source = new FilesSource(new Tokens(), client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("*", [], 0));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task RejectedAccountTokenReportsMicrosoftReasonWithoutClaimsOrToken()
    {
        var tokens = new Tokens();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("/v1.0/me", request.RequestUri!.AbsolutePath);
            var response = Unauthorized("InvalidAuthenticationToken", "The access token is invalid or has expired.");
            return Task.FromResult(response);
        }, raw: true));
        using var source = new FilesSource(tokens, client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchAsync("*", [], 0));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal("Microsoft rejected the sign-in token. GET /v1.0/me returned HTTP 401 " +
            "(InvalidAuthenticationToken: The access token is invalid or has expired.). " +
            "Use Switch account to sign in again.", error.Message);
        Assert.Equal(1, tokens.Invalidations);
    }

    // https://github.com/shanselman/opencalendarcompanion/issues/30: a Conditional Access challenge
    // asking for interaction should point at the non-destructive Sign in button, not Switch account.
    [Theory]
    [InlineData(true, false)]  // challenge announced only in the error body
    [InlineData(false, true)]  // challenge announced only in the WWW-Authenticate header
    public async Task InteractionRequiredChallengePointsToSignInInsteadOfSwitchAccount(bool inBody, bool inHeader)
    {
        var tokens = new Tokens();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("/v1.0/me", request.RequestUri!.AbsolutePath);
            var message = inBody
                ? "Continuous access evaluation resulted in challenge with result: InteractionRequired and code: LocationConditionEvaluationSatisfied."
                : "Continuous access evaluation resulted in challenge.";
            var response = Unauthorized("InvalidAuthenticationToken", message);
            if (inHeader)
                response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Bearer authorization_uri=\"https://login.microsoftonline.com/common/oauth2/authorize\", error=\"insufficient_claims\", claims=\"eyJzZWNyZXQiOnRydWV9\"");
            return Task.FromResult(response);
        }, raw: true));
        using var source = new FilesSource(tokens, client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchAsync("*", [], 0));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("Use Sign in to verify", error.Message);
        Assert.DoesNotContain("Use Switch account to sign in again", error.Message);
        Assert.DoesNotContain("insufficient_claims\", claims", error.Message);
        Assert.Equal(1, tokens.Invalidations);
    }

    [Fact]
    public async Task InteractionRequiredChallengeStillHidesClaimsAndTokenText()
    {
        using var client = new HttpClient(new Handler((_, _) =>
        {
            var response = Unauthorized("InvalidAuthenticationToken",
                "Continuous access evaluation resulted in challenge with result: InteractionRequired. Token eyJhbGciOi.eyJzdWIiOi.c2lnbmF0dXJl is expired.");
            response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                "Bearer error=\"insufficient_claims\", claims=\"eyJzZWNyZXQiOnRydWV9\"");
            return Task.FromResult(response);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => source.SearchAsync("*", [], 0));
        Assert.Contains("InteractionRequired", error.Message);
        Assert.DoesNotContain("eyJ", error.Message);
    }

    [Fact]
    public async Task RejectedSearchTokenReportsMicrosoftReasonAndRedactsTokenText()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(
            Unauthorized("InvalidAuthenticationToken", "Token eyJhbGciOi.eyJzdWIiOi.c2lnbmF0dXJl\r\nis expired."))));
        using var source = new FilesSource(new Tokens(), client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("*", [], 0));
        Assert.Equal("File search returned HTTP 401 (InvalidAuthenticationToken: Token [token] is expired.). " +
            "Try another query or sign in again.", error.Message);
    }

    [Fact]
    public async Task PersonalFilesAcrossPagesPrecedeCircleAndOtherFilesWithoutOverlap()
    {
        const string manager = "00000000-0000-0000-0000-000000000002";
        const string peer = "00000000-0000-0000-0000-000000000003";
        const string report = "00000000-0000-0000-0000-000000000004";
        const string collaborator = "00000000-0000-0000-0000-000000000005";
        var searches = new List<JsonElement>();
        var lookups = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1.0/me/manager") return Json(new { id = manager });
            if (path == "/v1.0/me/directReports") return Json(new { value = new[] { new { id = report } } });
            if (path == $"/v1.0/users/{manager}/directReports") return Json(new { value = new[] { new { id = peer }, new { id = MeId } } });
            if (path.EndsWith("/suggestions"))
            {
                using var suggestion = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal("", suggestion.RootElement.GetProperty("EntityRequests")[0].GetProperty("Query").GetProperty("QueryString").GetString());
                return Json(new { Groups = new[] { new { Suggestions = new[] {
                    new { PeopleSubtype = "OrganizationUser", Id = collaborator + "@tenant" },
                    new { PeopleSubtype = "OrganizationUser", Id = peer + "@tenant" },
                    new { PeopleSubtype = "OrganizationUser", Id = MeId + "@tenant" },
                    new { PeopleSubtype = "PersonalDistributionList", Id = "00000000-0000-0000-0000-000000000006" }
                } } } });
            }
            if (Context(request) is { } context) { lookups++; return context; }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var search = body.RootElement.GetProperty("requests")[0].Clone();
            searches.Add(search);
            var query = search.GetProperty("query").GetProperty("queryString").GetString()!;
            Assert.StartsWith("isDocument=true AND (FileName:change* AND FileName:safety*) AND (filetype:docx)", query);
            Assert.Contains("AuthorOWSUSER:(\"i:0#.f|membership|me@example.test\")", query);
            Assert.Contains("EditorOWSUSER:(\"i:0#.f|membership|me@example.test\")", query);
            Assert.Contains($"ModifierAADIDs:\"{MeId}\"", query);
            if (searches.Count <= 2)
            {
                Assert.DoesNotContain("NOT", query);
                return Rows("mine", searches.Count == 1 ? 0 : 25, searches.Count == 1 ? 25 : 2,
                    searches.Count == 1, "2026-01-01T12:00:00Z");
            }
            Assert.Contains("NOT (AuthorOWSUSER:", query);
            foreach (var person in new[] { manager, peer, report, collaborator }) Assert.Contains(person, query);
            Assert.DoesNotContain("00000000-0000-0000-0000-000000000006", query);
            Assert.Equal(searches.Count == 4, query.Contains("AND NOT (ModifierAADIDs:"));
            return Rows(searches.Count == 3 ? "circle" : "other", 0, searches.Count == 3 ? 3 : 2,
                false, "2026-12-06T12:00:00Z");
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var first = await source.SearchAsync("change safety", ["docx"], 0);
        Assert.Equal(25, first.Files.Count);
        Assert.All(first.Files, file => Assert.Equal(0, file.Priority));
        Assert.True(first.More);
        Assert.Single(searches);
        var second = await source.SearchAsync("change safety", ["docx"], first.Next);
        Assert.Equal([0, 0, 1, 1, 1, 2, 2], second.Files.Select(f => f.Priority));
        Assert.False(second.More);
        Assert.Equal(32, second.Next);
        Assert.Equal([0, 25, 0, 0], searches.Select(s => s.GetProperty("from").GetInt32()));
        Assert.Equal([25, 25, 23, 20], searches.Select(s => s.GetProperty("size").GetInt32()));
        Assert.All(searches, s => Assert.Equal(["LastModifiedTime", "Created"],
            s.GetProperty("sortProperties").EnumerateArray().Select(p => p.GetProperty("name").GetString())));
        Assert.Equal(1, lookups);
    }

    [Fact]
    public async Task GroupedSearchLoadsFivePerGroupAndPagesEachGroupIndependently()
    {
        const string manager = "00000000-0000-0000-0000-000000000002";
        const string peer = "00000000-0000-0000-0000-000000000003";
        var reportsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var managerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allSearchesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searches = new ConcurrentQueue<(int Priority, int From, int Size)>();
        var searchCount = 0;
        var searchTimeouts = 0;
        var directoryLookupsOverlapped = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1.0/me/manager")
            {
                await reportsStarted.Task.WaitAsync(ct);
                managerStarted.TrySetResult();
                return Json(new { id = manager });
            }
            if (path == "/v1.0/me/directReports")
            {
                reportsStarted.TrySetResult();
                if (await Task.WhenAny(managerStarted.Task, Task.Delay(500, ct)) == managerStarted.Task)
                    Interlocked.Exchange(ref directoryLookupsOverlapped, 1);
                return Json(new { value = Array.Empty<object>() });
            }
            if (path == $"/v1.0/users/{manager}/directReports") return Json(new { value = new[] { new { id = peer } } });
            if (path.EndsWith("/suggestions")) return Json(new { Groups = Array.Empty<object>() });
            if (Context(request) is { } context) return context;

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var search = body.RootElement.GetProperty("requests")[0];
            var query = search.GetProperty("query").GetProperty("queryString").GetString()!;
            var priority = query.Contains("AND NOT (ModifierAADIDs:") ? 2 : query.Contains("NOT (") ? 1 : 0;
            var from = search.GetProperty("from").GetInt32();
            var size = search.GetProperty("size").GetInt32();
            searches.Enqueue((priority, from, size));
            if (Interlocked.Increment(ref searchCount) == 3) allSearchesStarted.TrySetResult();
            if (await Task.WhenAny(allSearchesStarted.Task, Task.Delay(500, ct)) != allSearchesStarted.Task)
                Interlocked.Increment(ref searchTimeouts);
            var group = priority switch { 0 => "mine", 1 => "team", _ => "other" };
            var count = from == 5 ? 2 : size;
            return Rows(group, from, count, from == 0);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);

        var first = await source.SearchGroupsAsync("*", []);
        Assert.Equal([0, 1, 2], first.Groups.Select(group => group.Priority));
        Assert.Equal([5, 5, 5], first.Groups.Select(group => group.Files.Count));
        Assert.Equal([5, 5, 5], first.Groups.Select(group => group.Next));
        Assert.All(first.Groups, group => Assert.True(group.More));
        Assert.Equal(1, directoryLookupsOverlapped);
        Assert.Equal(0, searchTimeouts);
        Assert.Equal([0, 1, 2], searches.OrderBy(search => search.Priority).Select(search => search.Priority));
        Assert.All(searches, search => Assert.Equal(5, search.Size));

        var other = await source.SearchGroupAsync("*", [], 2, first.Groups[2].Next);
        Assert.Equal(2, other.Files.Count);
        Assert.Equal(7, other.Next);
        Assert.False(other.More);
        var personal = await source.SearchGroupAsync("*", [], 0, first.Groups[0].Next);
        Assert.Equal(2, personal.Files.Count);
        Assert.Equal(7, personal.Next);
        Assert.Equal([(2, 5, 5), (0, 5, 5)], searches.Skip(3));
    }

    [Fact]
    public async Task UnavailableRelationshipSourcesShowANoticeWithoutLosingPersonalOrOtherResults()
    {
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (Context(request) is { } context)
            {
                if (request.RequestUri!.AbsolutePath == "/v1.0/me") return context;
                context.Dispose();
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString()!;
            Assert.DoesNotContain("AND NOT (ModifierAADIDs:", query);
            return Rows(query.Contains("NOT") ? "other" : "mine", 0, 1);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var page = await source.SearchAsync("*", [], 0);
        Assert.Equal([0, 2], page.Files.Select(f => f.Priority));
        Assert.Contains("Team priority is unavailable (HTTP 403)", page.Notice);
        Assert.Contains("Frequent collaborator priority is unavailable (HTTP 403)", page.Notice);
    }

    [Fact]
    public async Task MissingAccountIdentityCannotSilentlyBecomeUnpersonalizedSearch()
    {
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("/v1.0/me", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(new { displayName = "Example name" }));
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("*", [], 0));
        Assert.Contains("account ID", error.Message);
    }

    [Fact]
    public async Task MissingOutlookTokenReportsUnavailableCollaboratorsAndKeepsGraphSearchWorking()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Page())));
        using var source = new FilesSource(new Tokens(TokenResource.Outlook), client);
        var page = await source.SearchAsync("*", [], 0);
        Assert.Single(page.Files);
        Assert.Contains("Frequent collaborator priority is unavailable. Sign-in was cancelled.", page.Notice);
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(51, true)]
    public async Task CircleLimitBoundsTheActualQueryAndReportsTruncation(int people, bool truncated)
    {
        var checkedCircle = false;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1.0/me/directReports")
                return Json(new { value = Enumerable.Range(100, people).Select(i => new { id = $"00000000-0000-0000-0000-{i:000000000000}" }).ToArray() });
            if (Context(request) is { } context) return context;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString()!;
            var circle = System.Text.RegularExpressions.Regex.Match(query, @"ModifierAADIDs:\(([^)]+)\)");
            if (circle.Success)
            {
                Assert.Equal(50, circle.Groups[1].Value.Split(" OR ").Length);
                checkedCircle = true;
            }
            return Rows("empty", 0, 0);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var page = await source.SearchAsync("*", [], 0);
        Assert.True(checkedCircle);
        Assert.Equal(truncated, page.Notice.Contains("first 50 people"));
    }

    [Fact]
    public async Task RankingCacheIsReusedButResetCannotReuseThePreviousAccount()
    {
        var identities = 0;
        var queries = new List<string>();
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1.0/me")
                return Json(new { id = ++identities == 1 ? MeId : "00000000-0000-0000-0000-000000000007",
                    userPrincipalName = identities == 1 ? "me@example.test" : "next@example.test" });
            if (Context(request) is { } context) return context;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            queries.Add(body.RootElement.GetProperty("requests")[0].GetProperty("query").GetProperty("queryString").GetString()!);
            return Page(more: true);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        await source.SearchAsync("first", [], 0);
        await source.SearchAsync("second", [], 0);
        Assert.Equal(1, identities);
        source.Reset();
        await source.SearchAsync("third", [], 0);
        Assert.Equal(2, identities);
        Assert.Contains("next@example.test", queries[^1]);
        Assert.DoesNotContain("me@example.test", queries[^1]);
    }

    [Fact]
    public async Task FailedGroupTransitionDoesNotAdvanceTheCursorOrRegisterPartialResults()
    {
        var fail = true;
        var offsets = new List<int>();
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (Context(request) is { } context) return context;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var search = body.RootElement.GetProperty("requests")[0];
            var query = search.GetProperty("query").GetProperty("queryString").GetString()!;
            if (query.Contains("NOT"))
            {
                if (fail) { fail = false; return new HttpResponseMessage(HttpStatusCode.TooManyRequests); }
                return Rows("other", 0, 1);
            }
            var offset = search.GetProperty("from").GetInt32();
            offsets.Add(offset);
            return Rows("mine", offset, 1, offset == 0);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var first = await source.SearchAsync("*", [], 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync("*", [], first.Next));
        Assert.Contains("expired", Assert.Throws<InvalidOperationException>(() =>
            source.Act("https://tenant.sharepoint.com/mine1.docx", "unsupported")).Message);
        var retried = await source.SearchAsync("*", [], first.Next);
        Assert.Equal([0, 1, 1], offsets);
        Assert.Equal([0, 2], retried.Files.Select(f => f.Priority));
        Assert.Equal(3, retried.Next);
    }

    [Fact]
    public async Task AccountResetCancelsRelationshipLookupsBeforeTheyCanCacheOldIdentities()
    {
        var entered = new TaskCompletionSource();
        var firstAccount = true;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1.0/me/directReports" && firstAccount)
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (Context(request) is { } context) return context;
            return Page(more: true);
        }, raw: true));
        using var source = new FilesSource(new Tokens(), client);
        var old = source.SearchAsync("*", [], 0);
        await entered.Task;
        source.Reset();
        firstAccount = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        Assert.Single((await source.SearchAsync("*", [], 0)).Files);
    }

    const string MeId = "00000000-0000-0000-0000-000000000001";
    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    static HttpResponseMessage? Context(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/v1.0/me" => Json(new { id = MeId, userPrincipalName = "me@example.test" }),
        "/v1.0/me/manager" => new(HttpStatusCode.NotFound),
        "/v1.0/me/directReports" => Json(new { value = Array.Empty<object>() }),
        "/search/api/v1/suggestions" => Json(new { Groups = Array.Empty<object>() }),
        _ => null
    };
    static HttpResponseMessage Rows(string group, int from, int count, bool more = false, string modified = "2026-12-05T12:00:00Z") =>
        Json(new { value = new[] { new { hitsContainers = new[] { new {
            moreResultsAvailable = more, hits = Enumerable.Range(from, count).Select(i => new { resource = new {
                name = $"{group}{i}.docx", webUrl = $"https://tenant.sharepoint.com/{group}{i}.docx",
                lastModifiedDateTime = modified, createdDateTime = "2026-01-01T12:00:00Z"
            } }).ToArray()
        } } } } });

    static HttpResponseMessage Page(bool more = false) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$$"""
            {"value":[{"hitsContainers":[{"moreResultsAvailable":{{{more.ToString().ToLowerInvariant()}}},"hits":[{"resource":{
            "name":"Budget.xlsx","webUrl":"https://tenant.sharepoint.com/Docs/Budget.xlsx",
            "createdBy":{"user":{"displayName":"Example author"}},
            "lastModifiedDateTime":"2026-12-05T12:00:00Z","createdDateTime":"2026-11-01T12:00:00Z"
            }}]}]}]}
            """)
    };

    static HttpResponseMessage Unauthorized(string code, string message) => new(HttpStatusCode.Unauthorized)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { error = new { code, message } }))
    };

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, bool raw = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!raw)
            {
                if (Context(request) is { } context) return context;
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("AND (NOT (")) return Rows("other", 0, 0);
            }
            return await send(request, ct);
        }
    }
    sealed class Tokens(string? unavailableResource = null) : ITokenProvider
    {
        public int Invalidations { get; private set; }
        public string Host => "https://outlook.office.com";
        public Task<string> GetTokenAsync(string resource = TokenResource.Outlook) => resource == unavailableResource
            ? Task.FromException<string>(new InvalidOperationException("Sign-in was cancelled.")) : Task.FromResult("Bearer test-token");
        public void Invalidate(string resource = TokenResource.Outlook) => Invalidations++;
    }
}
