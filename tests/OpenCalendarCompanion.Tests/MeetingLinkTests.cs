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
}
