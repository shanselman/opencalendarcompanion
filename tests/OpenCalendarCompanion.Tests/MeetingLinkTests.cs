using System.Net;
using System.Text;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class MeetingLinkTests
{
    [Theory]
    [InlineData("https://zoom.us/j/123")]
    [InlineData("https://company.zoom.us/j/123")]
    [InlineData("https://webex.com/meet/room")]
    [InlineData("https://company.webex.com/meet/room")]
    [InlineData("https://gotomeeting.com/join/123")]
    [InlineData("https://app.gotomeeting.com/join/123")]
    [InlineData("https://chime.aws/123")]
    public void RecognizesSupportedMeetingHosts(string url)
    {
        Assert.Equal(url, OutlookRestSource.FindJoinUrl($"Join: {url}."));
    }

    [Theory]
    [InlineData("https://attackerzoom.us/j/123")]
    [InlineData("https://attackerwebex.com/meet/room")]
    [InlineData("https://attackergotomeeting.com/join/123")]
    [InlineData("https://attackerchime.aws/123")]
    [InlineData("https://zoom.us.attacker.com/j/123")]
    public void RejectsLookalikeHosts(string url)
    {
        Assert.Null(OutlookRestSource.FindJoinUrl(url));
    }

    [Fact]
    public void RewritesLegacyOwaEventLinkToCalendarItemUrl()
    {
        Assert.Equal("https://outlook.office.com/calendar/applink/item/AAMk%2Bab%2Fc%3D",
            OutlookRestSource.CalendarItemUrl("https://outlook.office.com/owa/?itemid=AAMk%2Bab%2Fc%3D&exvsurl=1&path=/calendar/item"));
        Assert.Equal("https://example.com/x", OutlookRestSource.CalendarItemUrl("https://example.com/x"));
    }

    [Theory]
    [InlineData("A/B+C=", "msteams://teams.microsoft.com/l/meeting/details?eventId=A-B_C=")]
    [InlineData(null, null)]
    public void TeamsLinkUsesTheEventIdWithTeamsAlphabet(string? id, string? expected)
    {
        Assert.Equal(expected, OutlookRestSource.TeamsLink(id));
    }

    [Theory]
    [InlineData("https://riverside.fm/studio/hanselminutes", "https://riverside.fm/studio/hanselminutes")]
    [InlineData("Podcast studio: https://zencastr.com/abc123.", "https://zencastr.com/abc123")]
    [InlineData("http://localhost:8080/room", "http://localhost:8080/room")]
    [InlineData("Conference Room B", null)]
    [InlineData("room@contoso.com", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("file:///C:/temp/recording", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RecognizesHttpAndHttpsLocationUrlsOnly(string? location, string? expected)
    {
        Assert.Equal(expected, OutlookRestSource.FindLocationUrl(location));
    }

    [Fact]
    public async Task EventWithUrlLocationGetsJoinUrlAndPlainTextLocationDoesNot()
    {
        using var client = new HttpClient(new LocationEventsHandler());
        var source = new OutlookRestSource(new FakeTokenProvider(), client);

        var data = await source.GetAsync(DateTime.Today, DateTime.Today.AddDays(1));

        Assert.Equal("https://podcast.studio/rooms/tuesday", data.Events[0].JoinUrl);
        Assert.Null(data.Events[1].JoinUrl);
    }

    sealed class FakeTokenProvider : ITokenProvider
    {
        public string Host => "https://outlook.example";
        public Task<string> GetTokenAsync(string resource = TokenResource.Outlook) => Task.FromResult("Bearer token");
        public void Invalidate(string resource = TokenResource.Outlook) { }
    }

    sealed class LocationEventsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath.EndsWith("/calendarview", StringComparison.Ordinal)
                ? """
                  {"value":[
                    {"Id":"a","Subject":"Podcast","Location":{"DisplayName":"https://podcast.studio/rooms/tuesday"},
                     "Start":{"DateTime":"2026-12-08T09:00:00"},"End":{"DateTime":"2026-12-08T10:00:00"}},
                    {"Id":"b","Subject":"Sync","Location":{"DisplayName":"Conference room 4"},
                     "Start":{"DateTime":"2026-12-08T11:00:00"},"End":{"DateTime":"2026-12-08T12:00:00"}}]}
                  """
                : """{"value":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
