using System.Net;
using System.Text.Json.Nodes;
using OpenPeopleCompanion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class OrgLoadingTests
{
    [Fact]
    public async Task InitialViewStreamsManagersBeforeReportsAndStopsAtThreeLevels()
    {
        var handler = new OrgHandler();
        using var client = new HttpClient(handler);
        var source = new PeopleSource(new TokenProvider(), client);
        var thirdManager = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<OrgProgress>();
        var loading = source.OrgAsync("p", progress: part =>
        {
            updates.Add(part);
            if (part.Stage == "managers" && part.People?.Count == 3) thirdManager.TrySetResult();
        });

        await thirdManager.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(loading.IsCompleted);
        Assert.Contains(updates, u => u.Stage == "person");
        Assert.Contains(updates, u => u.Stage == "managers" && u.People?.Count == 1);
        Assert.Contains(updates, u => u.Stage == "peers");

        handler.ReleaseReports();
        var view = await loading;
        Assert.Equal(["m3", "m2", "m1"], view.Managers.Select(p => p.Id));
        Assert.True(view.HasMoreManagers);
        Assert.Contains(updates, u => u.Stage == "reports");

        var full = await source.OrgAsync("p", PeopleSource.MaxManagerLevels);
        Assert.Equal(["m4", "m3", "m2", "m1"], full.Managers.Select(p => p.Id));
        Assert.False(full.HasMoreManagers);
        Assert.Contains("m3", handler.ManagerRequests);
    }

    [Fact]
    public async Task ExactlyThreeManagersDoesNotOfferMore()
    {
        var handler = new OrgHandler { Top = "m3" };
        handler.ReleaseReports();
        using var client = new HttpClient(handler);
        var view = await new PeopleSource(new TokenProvider(), client).OrgAsync("p");
        Assert.Equal(["m3", "m2", "m1"], view.Managers.Select(p => p.Id));
        Assert.False(view.HasMoreManagers);
    }

    [Fact]
    public async Task OrgExcludesDisabledReportsAndPeersButKeepsUnknownAccountsAcrossPages()
    {
        var handler = new DisabledAccountsHandler();
        using var client = new HttpClient(handler);
        var updates = new List<OrgProgress>();

        var view = await new PeopleSource(new TokenProvider(), client).OrgAsync("p", progress: updates.Add);

        Assert.Equal(["boss"], view.Managers.Select(p => p.Id));
        Assert.Equal(["active", "missing", "unknown"], view.Reports.Select(p => p.Id));
        Assert.Equal(["peer"], view.Peers.Select(p => p.Id));
        Assert.Equal(["active", "missing", "unknown"], updates.Single(u => u.Stage == "reports").People!.Select(p => p.Id));
        Assert.Equal(["peer"], updates.Single(u => u.Stage == "peers").People!.Select(p => p.Id));
        Assert.Equal(3, handler.ReportRequests.Count);
        Assert.All(handler.ReportRequests.Where(uri => !uri.Query.Contains("page=2")),
            uri => Assert.Contains("accountEnabled", uri.Query));
    }

    [Fact]
    public async Task OrgViewHidesDisabledUsersButKeepsUnknownUsers()
    {
        var handler = new EnabledUsersHandler();
        using var client = new HttpClient(handler);
        var updates = new System.Collections.Concurrent.ConcurrentBag<OrgProgress>();
        var view = await new PeopleSource(new TokenProvider(), client).OrgAsync("p", progress: updates.Add);

        Assert.Equal(["m2"], view.Managers.Select(p => p.Id));
        Assert.Equal(["active-report", "unknown-report"], view.Reports.Select(p => p.Id));
        Assert.Equal(["active-peer", "unknown-peer"], view.Peers.Select(p => p.Id));
        Assert.All(updates.Where(u => u.Stage == "managers"),
            update => Assert.DoesNotContain(update.People ?? [], p => p.Id == "m1"));
        Assert.All(handler.Requests, request => Assert.Contains("accountEnabled", request));
    }

    [Fact]
    public async Task ReportCountsUseGraphCountAndFailQuietly()
    {
        var requests = new List<HttpRequestMessage>();
        using var client = new HttpClient(new CountHandler(requests));
        var source = new PeopleSource(new TokenProvider(), client);

        Assert.Equal(7, await source.ReportCountAsync("boss"));
        Assert.Equal(7, await source.ReportCountAsync("boss"));
        Assert.Null(await source.ReportCountAsync("missing"));
        Assert.Equal(2, requests.Count);
        Assert.EndsWith("/users/boss/directReports/microsoft.graph.user/$count", requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("eventual", requests[0].Headers.GetValues("ConsistencyLevel").Single());
    }

    sealed class CountHandler(List<HttpRequestMessage> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            requests.Add(request);
            return Task.FromResult(request.RequestUri!.AbsolutePath.Contains("/boss/")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("7") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    sealed class DisabledAccountsHandler : HttpMessageHandler
    {
        public List<Uri> ReportRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            string json;
            if (path.EndsWith("/p/manager"))
                json = """{"id":"boss","displayName":"Boss"}""";
            else if (path.EndsWith("/boss/manager"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            else if (path.EndsWith("/directReports"))
            {
                ReportRequests.Add(uri);
                json = path.Contains("/p/")
                    ? uri.Query.Contains("page=2")
                        ? """{"value":[{"id":"unknown","displayName":"Unknown","accountEnabled":null},{"id":"missing","displayName":"Missing"}]}"""
                        : """{"value":[{"id":"active","displayName":"Active","accountEnabled":true},{"id":"disabled","displayName":"Disabled","accountEnabled":false}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/users/p/directReports?page=2"}"""
                    : """{"value":[{"id":"p","displayName":"Person"},{"id":"peer","displayName":"Peer","accountEnabled":true},{"id":"former","displayName":"Former","accountEnabled":false}]}""";
            }
            else json = """{"id":"p","displayName":"Person"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    sealed class EnabledUsersHandler : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri.Query);
            var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (path[^1] == "manager")
            {
                var manager = path[^2] switch { "p" => "m1", "m1" => "m2", _ => null };
                var enabled = manager == "m1" ? "false" : "true";
                return Task.FromResult(manager == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json($$"""{"id":"{{manager}}","displayName":"{{manager}}","accountEnabled":{{enabled}}}"""));
            }
            if (path[^1] == "directReports")
            {
                var users = path[^2] == "p"
                    ? """{"value":[{"id":"active-report","displayName":"Active report","accountEnabled":true},{"id":"disabled-report","displayName":"Disabled report","accountEnabled":false},{"id":"unknown-report","displayName":"Unknown report"}]}"""
                    : """{"value":[{"id":"p","displayName":"Person","accountEnabled":true},{"id":"active-peer","displayName":"Active peer","accountEnabled":true},{"id":"disabled-peer","displayName":"Disabled peer","accountEnabled":false},{"id":"unknown-peer","displayName":"Unknown peer"}]}""";
                return Task.FromResult(Json(users));
            }
            return Task.FromResult(Json("""{"id":"p","displayName":"Person","accountEnabled":true}"""));
        }

        static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content),
        };
    }

    sealed class OrgHandler : HttpMessageHandler
    {
        readonly TaskCompletionSource reports = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> ManagerRequests { get; } = [];
        public string Top { get; init; } = "m4";
        public void ReleaseReports() => reports.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string json;
            if (path[^1] == "manager")
            {
                var id = path[^2];
                ManagerRequests.Add(id);
                var next = id == Top ? null : id == "p" ? "m1" : id switch { "m1" => "m2", "m2" => "m3", "m3" => "m4", _ => null };
                if (next == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                json = JsonNode.Parse($$"""{"id":"{{next}}","displayName":"{{next}}","accountEnabled":true}""")!.ToJsonString();
            }
            else if (path[^1] == "directReports")
            {
                if (path[^2] == "p") await reports.Task.WaitAsync(ct);
                json = path[^2] == "m1"
                    ? """{"value":[{"id":"p","displayName":"Person","accountEnabled":true},{"id":"peer","displayName":"Peer","accountEnabled":true}]}"""
                    : """{"value":[]}""";
            }
            else json = """{"id":"p","displayName":"Person","accountEnabled":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    sealed class TokenProvider : Companion.ITokenProvider
    {
        public string Host => "https://outlook.office.com";
        public Task<string> GetTokenAsync(string resource = Companion.TokenResource.Outlook) => Task.FromResult("Bearer token");
        public void Invalidate(string resource = Companion.TokenResource.Outlook) { }
    }
}
