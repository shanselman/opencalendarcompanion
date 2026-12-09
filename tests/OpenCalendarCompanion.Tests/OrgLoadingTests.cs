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
                json = JsonNode.Parse($$"""{"id":"{{next}}","displayName":"{{next}}"}""")!.ToJsonString();
            }
            else if (path[^1] == "directReports")
            {
                if (path[^2] == "p") await reports.Task.WaitAsync(ct);
                json = path[^2] == "m1"
                    ? """{"value":[{"id":"p","displayName":"Person"},{"id":"peer","displayName":"Peer"}]}"""
                    : """{"value":[]}""";
            }
            else json = """{"id":"p","displayName":"Person"}""";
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
