using System.Net;
using System.Text;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class CategoryTests
{
    [Fact]
    public async Task ReportsTheMailboxBeforeFetchingEvents()
    {
        var handler = new FakeOutlookHandler();
        using var client = new HttpClient(handler);
        var source = new OutlookRestSource(new FakeTokenProvider(), client);
        string? mailbox = null;
        await source.GetViewAsync(DateTime.Today, DateTime.Today.AddDays(7), [], calendars =>
        {
            Assert.DoesNotContain(handler.Paths, p => p.EndsWith("/calendarview"));
            mailbox = calendars.Single(c => c.IsDefault).Id;
        });
        Assert.Equal("default", mailbox);
    }

    [Fact]
    public async Task ReloadsCategoriesAfterAccountChanges()
    {
        var tokens = new FakeTokenProvider();
        using var client = new HttpClient(new FakeOutlookHandler());
        var source = new OutlookRestSource(tokens, client);

        var first = await source.GetAsync(DateTime.Today, DateTime.Today.AddDays(1));
        tokens.Account = "second";
        var second = await source.GetAsync(DateTime.Today, DateTime.Today.AddDays(1));

        Assert.Equal("Preset0", first.Categories["Work"]);
        Assert.Equal("Preset1", second.Categories["Work"]);
    }

    [Fact]
    public async Task LoadsOnlySelectedExtraCalendarsAndReportsFailures()
    {
        var handler = new FakeOutlookHandler();
        using var client = new HttpClient(handler);
        var source = new OutlookRestSource(new FakeTokenProvider(), client);

        var data = await source.GetAsync(DateTime.Today, DateTime.Today.AddDays(1), ["gmail/1", "broken", "missing"]);

        Assert.Equal(["Default event", "Gmail & event"], data.Events.Select(e => e.Subject));
        Assert.Equal("Private", data.Events[0].Sensitivity);
        Assert.Equal("Normal", data.Events[1].Sensitivity);
        Assert.Null(data.Events[0].CalendarId);
        Assert.Equal("gmail/1", data.Events[1].CalendarId);
        Assert.Equal(["Broken"], data.FailedCalendars);
        Assert.Equal(4, data.Calendars!.Count);
        Assert.True(data.Calendars[0].IsDefault);
        Assert.Equal("LightTeal", data.Calendars[1].Color);
        Assert.DoesNotContain(handler.Paths, p => p.Contains("/calendars/holidays/", StringComparison.Ordinal));
        Assert.Contains("/api/v2.0/me/calendars/gmail%2F1/calendarview", handler.Paths);
    }

    [Theory]
    [InlineData("/me/calendarview", true)]
    [InlineData("/me/calendarview", false)]
    [InlineData("/calendars/gmail%2F1/calendarview", true)]
    [InlineData("/me/calendars", true)]
    public async Task KeepsResultsAndWarnsOnlyWhenMorePagesRemainAtTheLimit(string endpoint, bool more)
    {
        var list = endpoint == "/me/calendars";
        var count = list ? 1000 : 2000;
        var items = Enumerable.Range(0, count).Select(i => new { Id = $"item-{i}" });
        var body = new Dictionary<string, object> { ["value"] = items };
        if (more) body["@odata.nextLink"] = "/unexpected-page";
        var handler = new FakeOutlookHandler { OverridePath = endpoint, OverrideBody = System.Text.Json.JsonSerializer.Serialize(body) };
        using var client = new HttpClient(handler);
        var source = new OutlookRestSource(new FakeTokenProvider(), client);

        var data = await source.GetAsync(DateTime.Today, DateTime.Today.AddDays(42), ["gmail/1"]);

        Assert.Equal(more, data.IsPartial);
        Assert.Equal(count, list ? data.Calendars!.Count : data.Events.Count(e => e.Id.StartsWith("item-")));
        Assert.DoesNotContain("/unexpected-page", handler.Paths);
    }

    sealed class FakeTokenProvider : ITokenProvider
    {
        public string Account { get; set; } = "first";
        public string Host => "https://outlook.example";
        public Task<string> GetTokenAsync(string resource = TokenResource.Outlook) => Task.FromResult("Bearer " + Account);
        public void Invalidate(string resource = TokenResource.Outlook) { }
    }

    sealed class FakeOutlookHandler : HttpMessageHandler
    {
        const string Calendars = """
            {"value":[
              {"Id":"default","Name":"Calendar","Color":"Auto","IsDefaultCalendar":true},
              {"Id":"gmail/1","Name":"Personal (Gmail)","Color":"LightTeal","IsDefaultCalendar":false},
              {"Id":"broken","Name":"Broken","IsDefaultCalendar":false},
              {"Id":"holidays","Name":"Holidays","IsDefaultCalendar":false}]}
            """;

        public List<string> Paths { get; } = [];
        public string? OverridePath { get; init; }
        public string? OverrideBody { get; init; }

        static string Event(string subject, string? sensitivity = null) =>
            "{\"value\":[{\"Id\":\"" + subject + "\",\"Subject\":\"" + subject +
            (sensitivity == null ? "" : "\",\"Sensitivity\":\"" + sensitivity) +
            "\",\"Start\":{\"DateTime\":\"2026-12-08T09:00:00.0000000\"},\"End\":{\"DateTime\":\"2026-12-08T10:00:00.0000000\"}}]}";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var account = request.Headers.Authorization?.Parameter;
            var color = account switch
            {
                "first" => "Preset0",
                "second" => "Preset1",
                _ => throw new InvalidOperationException("Unexpected account.")
            };
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(request.RequestUri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).Insert(0, "/"));
            if (path.Contains("/calendars/broken/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var json = OverridePath != null && path.EndsWith(OverridePath, StringComparison.Ordinal)
                ? OverrideBody!
                : path.EndsWith("/MasterCategories", StringComparison.Ordinal)
                ? $"{{\"value\":[{{\"DisplayName\":\"Work\",\"Color\":\"{color}\"}}]}}"
                : path.EndsWith("/me/calendars", StringComparison.Ordinal)
                    ? Calendars
                : path.EndsWith("/me/calendarview", StringComparison.Ordinal)
                    ? Event("Default event", "Private")
                : path.EndsWith("/calendarview", StringComparison.Ordinal)
                    ? Event("Gmail &amp; event")
                    : throw new InvalidOperationException("Unexpected Outlook endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
