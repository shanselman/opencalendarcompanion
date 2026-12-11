using System.Net;
using System.Text.Json.Nodes;
using OpenPeopleCompanion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class PeopleParserTests
{
    [Fact]
    public void ParsesSuggestionsWithStringEmailsAndTenantIds()
    {
        var json = JsonNode.Parse("""
            {"Groups":[{"Suggestions":[
              {"Id":"obj-1@tenant-1","DisplayName":"Ada Lovelace","EmailAddresses":["ada@example.com"],
               "JobTitle":"Engineer","Department":"R&D","OfficeLocation":"B1","CompanyName":"Contoso"},
              {"Id":"x","DisplayName":"Object Email","EmailAddresses":[{"Address":"obj@example.com"}]},
              {"EmailAddresses":[]},
              "not an object"
            ]}]}
            """)!;

        var people = PeopleSource.ParseSuggestions(json);

        Assert.Equal(2, people.Count);
        Assert.Equal("obj-1", people[0].Id);
        Assert.Equal("ada@example.com", people[0].Email);
        Assert.Equal("Engineer", people[0].Title);
        Assert.Equal("obj@example.com", people[1].Email);
    }

    [Fact]
    public void SearchHighlightsNeverReachNamesPhotosOrDeepLinkAddresses()
    {
        var json = JsonNode.Parse("""
            {"Groups":[{"Suggestions":[
              {"Id":"obj-1@tenant","DisplayName":"\uE000Ada\uE001 Lovelace",
               "EmailAddresses":["\uE000ada\uE001@example.com"],
               "UserPrincipalName":"\uE000ada\uE001@example.com"}
            ]}]}
            """)!;

        var person = Assert.Single(PeopleSource.ParseSuggestions(json));

        Assert.Equal("Ada Lovelace", person.Name);
        Assert.Equal("ada@example.com", person.Email);
        Assert.Equal("ada@example.com", person.Upn);
    }

    [Fact]
    public void RecentSkipsMeAndLargeMeetingsAndRanksByFrequency()
    {
        static string Attendee(string email) => "{\"EmailAddress\":{\"Name\":\"" + email + "\",\"Address\":\"" + email + "\"}}";
        var big = string.Join(",", Enumerable.Range(0, 30).Select(i => Attendee($"crowd{i}@example.com")));
        var json = JsonNode.Parse($$"""
            {"value":[
              {"Attendees":[{{Attendee("bob@example.com")}},{{Attendee("ME@example.com")}}],"Organizer":{{Attendee("amy@example.com")}}},
              {"Attendees":[{{Attendee("bob@example.com")}}],"Organizer":{{Attendee("me@example.com")}}},
              {"Attendees":[{{big}}],"Organizer":{{Attendee("amy@example.com")}}}
            ]}
            """)!;

        var people = PeopleSource.ParseRecent(json, "me@example.com");

        Assert.Equal(["bob@example.com", "amy@example.com"], people.Select(p => p.Email));
    }

    [Fact]
    public void CurrentMeetingPicksLatestStartedLiveMeetingAndSkipsIneligible()
    {
        static string A(string email) => "{\"EmailAddress\":{\"Name\":\"" + email + "\",\"Address\":\"" + email + "\"}}";
        static string T(string t) => "{\"DateTime\":\"" + t + "\",\"TimeZone\":\"UTC\"}";
        const string room = "{\"EmailAddress\":{\"Name\":\"Room\"}}";
        var json = JsonNode.Parse($$"""
            {"value":[
              {"Subject":"Earlier","Start":{{T("2026-01-01T09:00:00")}},"End":{{T("2026-01-01T11:00:00")}},"Attendees":[{{A("x@example.com")}}]},
              {"Subject":"Now","Start":{{T("2026-01-01T09:30:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("amy@example.com")}},"Attendees":[{{A("me@example.com")}},{{A("BOB@example.com")}},{{A("bob@example.com")}},{{A("amy@example.com")}},{{room}}]},
              {"Subject":"Declined","ResponseStatus":{"Response":"Declined"},"Start":{{T("2026-01-01T09:50:00")}},"End":{{T("2026-01-01T10:30:00")}},"Attendees":[{{A("x@example.com")}}]},
              {"Subject":"Cancelled","IsCancelled":true,"Start":{{T("2026-01-01T09:50:00")}},"End":{{T("2026-01-01T10:30:00")}},"Attendees":[{{A("x@example.com")}}]},
              {"Subject":"AllDay","IsAllDay":true,"Start":{{T("2026-01-01T00:00:00")}},"End":{{T("2026-01-02T00:00:00")}},"Attendees":[{{A("x@example.com")}}]},
              {"Subject":"Later","Start":{{T("2026-01-01T10:05:00")}},"End":{{T("2026-01-01T11:00:00")}},"Attendees":[{{A("x@example.com")}}]},
              {"Subject":"Solo","Start":{{T("2026-01-01T09:55:00")}},"End":{{T("2026-01-01T10:30:00")}},"Attendees":[{{A("ME@example.com")}}]}
            ]}
            """)!;

        var meeting = PeopleSource.ParseCurrentMeeting(json, "me@example.com", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(meeting);
        Assert.Equal("Now", meeting.Subject);
        Assert.Equal(["amy@example.com", "BOB@example.com"], meeting.People.Select(p => p.Email));
    }

    [Fact]
    public void CurrentMeetingIsNullWhenNothingIsHappening()
    {
        var json = JsonNode.Parse("""
            {"value":[{"Subject":"Done","Start":{"DateTime":"2026-01-01T08:00:00","TimeZone":"UTC"},"End":{"DateTime":"2026-01-01T10:00:00","TimeZone":"UTC"},
              "Attendees":[{"EmailAddress":{"Address":"x@example.com"}}]}]}
            """)!;

        Assert.Null(PeopleSource.ParseCurrentMeeting(json, "me@example.com", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void CurrentMeetingSkipsSelfOnlyEventsIncludingFocusTimeAndAliasMismatches()
    {
        static string A(string email, string? type = null) => type == null
            ? "{\"EmailAddress\":{\"Name\":\"" + email + "\",\"Address\":\"" + email + "\"}}"
            : "{\"Type\":\"" + type + "\",\"EmailAddress\":{\"Name\":\"" + email + "\",\"Address\":\"" + email + "\"}}";
        static string T(string t) => "{\"DateTime\":\"" + t + "\",\"TimeZone\":\"UTC\"}";
        var now = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

        var focusOnly = JsonNode.Parse($$"""
            {"value":[
              {"Subject":"Focus time","IsOrganizer":true,"ResponseStatus":{"Response":"Organizer"},
               "Start":{{T("2026-01-01T09:30:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("alias@example.com")}},"Attendees":[]},
              {"Subject":"Self in attendees","IsOrganizer":true,"ResponseStatus":{"Response":"Organizer"},
               "Start":{{T("2026-01-01T09:40:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("alias@example.com")}},"Attendees":[{{A("alias@example.com")}}]},
              {"Subject":"Self UPN only","IsOrganizer":true,
               "Start":{{T("2026-01-01T09:45:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("me@example.com")}},"Attendees":[{{A("me.upn@example.com")}}]},
              {"Subject":"Room only","IsOrganizer":true,
               "Start":{{T("2026-01-01T09:50:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("me@example.com")}},"Attendees":[{{A("confroom@example.com", "Resource")}}]}
            ]}
            """)!;

        // Even with no Graph email at all, empty-attendee and organizer-only events are skipped.
        Assert.Null(PeopleSource.ParseCurrentMeeting(focusOnly, ["me@example.com", "me.upn@example.com"], now));
        Assert.Null(PeopleSource.ParseCurrentMeeting(
            JsonNode.Parse($$"""
                {"value":[{"Subject":"Focus time","IsOrganizer":true,"Start":{{T("2026-01-01T09:30:00")}},"End":{{T("2026-01-01T10:30:00")}},
                  "Organizer":{{A("alias@example.com")}},"Attendees":[]}]}
                """)!, "", now));
    }

    [Fact]
    public void CurrentMeetingKeepsOneOnOnesOrganizedBySelfOrOther()
    {
        static string A(string email) => "{\"EmailAddress\":{\"Name\":\"" + email + "\",\"Address\":\"" + email + "\"}}";
        static string T(string t) => "{\"DateTime\":\"" + t + "\",\"TimeZone\":\"UTC\"}";
        var now = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

        var organizedByMe = JsonNode.Parse($$"""
            {"value":[
              {"Subject":"1:1 with Bob","IsOrganizer":true,"ResponseStatus":{"Response":"Organizer"},
               "Start":{{T("2026-01-01T09:30:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("alias@example.com")}},"Attendees":[{{A("alias@example.com")}},{{A("bob@example.com")}}]},
              {"Subject":"Focus time","IsOrganizer":true,"ResponseStatus":{"Response":"Organizer"},
               "Start":{{T("2026-01-01T09:45:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("alias@example.com")}},"Attendees":[]}
            ]}
            """)!;
        var mine = PeopleSource.ParseCurrentMeeting(organizedByMe, "me@example.com", now);
        Assert.NotNull(mine);
        Assert.Equal("1:1 with Bob", mine.Subject);
        Assert.Equal(["bob@example.com"], mine.People.Select(p => p.Email));

        var organizedByOther = JsonNode.Parse($$"""
            {"value":[
              {"Subject":"1:1 with Amy","IsOrganizer":false,"ResponseStatus":{"Response":"Accepted"},
               "Start":{{T("2026-01-01T09:30:00")}},"End":{{T("2026-01-01T10:30:00")}},
               "Organizer":{{A("amy@example.com")}},"Attendees":[{{A("me.upn@example.com")}}]}
            ]}
            """)!;
        var other = PeopleSource.ParseCurrentMeeting(organizedByOther, ["me@example.com", "me.upn@example.com"], now);
        Assert.NotNull(other);
        Assert.Equal("1:1 with Amy", other.Subject);
        Assert.Equal(["amy@example.com"], other.People.Select(p => p.Email));
    }

    [Fact]
    public async Task CurrentMeetingAsyncSelectsIsOrganizerUsesUpnAndRetriesFailedMeLookup()
    {
        var handler = new CurrentMeetingHandler();
        using var client = new HttpClient(handler);
        var source = new PeopleSource(new StubTokenProvider(), client);

        // First call: Graph /me fails transiently; Focus time with empty attendees is still filtered out.
        Assert.Null(await source.CurrentMeetingAsync());
        Assert.Contains("IsOrganizer", handler.CalendarUrl!);
        Assert.Equal(1, handler.MeCalls);

        // Second call: Graph /me succeeds with distinct mail + UPN; self-only attendee matching UPN is excluded.
        handler.MeSucceeds = true;
        handler.CalendarBody = $$$"""
            {"value":[{"Subject":"Solo UPN","IsOrganizer":false,
              "Start":{"DateTime":"{{{DateTime.UtcNow.AddMinutes(-10):yyyy-MM-ddTHH:mm:ss}}}","TimeZone":"UTC"},
              "End":{"DateTime":"{{{DateTime.UtcNow.AddMinutes(20):yyyy-MM-ddTHH:mm:ss}}}","TimeZone":"UTC"},
              "Organizer":{"EmailAddress":{"Name":"Me","Address":"me@example.com"}},
              "Attendees":[{"EmailAddress":{"Name":"Me","Address":"me.upn@example.com"}}]}]}
            """;
        Assert.Null(await source.CurrentMeetingAsync());
        Assert.Equal(2, handler.MeCalls);

        // Third call: cached /me addresses are reused without calling Graph /me again.
        Assert.Null(await source.CurrentMeetingAsync());
        Assert.Equal(2, handler.MeCalls);
    }

    sealed class CurrentMeetingHandler : HttpMessageHandler
    {
        public string? CalendarUrl { get; private set; }
        public int MeCalls { get; private set; }
        public bool MeSucceeds { get; set; }
        public string CalendarBody { get; set; } = $$$"""
            {"value":[{"Subject":"Focus time","IsOrganizer":true,"ResponseStatus":{"Response":"Organizer"},
              "Start":{"DateTime":"{{{DateTime.UtcNow.AddMinutes(-10):yyyy-MM-ddTHH:mm:ss}}}","TimeZone":"UTC"},
              "End":{"DateTime":"{{{DateTime.UtcNow.AddMinutes(20):yyyy-MM-ddTHH:mm:ss}}}","TimeZone":"UTC"},
              "Organizer":{"EmailAddress":{"Name":"Me","Address":"me.upn@example.com"}},
              "Attendees":[]}]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "graph.microsoft.com")
            {
                MeCalls++;
                return Task.FromResult(MeSucceeds
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"id":"1","displayName":"Me","mail":"me@example.com","userPrincipalName":"me.upn@example.com"}"""),
                    }
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            CalendarUrl = request.RequestUri.OriginalString;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CalendarBody) });
        }
    }

    [Fact]
    public void MapUserFallsBackToUpnAndLabelsPhones()
    {
        var u = JsonNode.Parse("""
            {"id":"1","displayName":"Grace","mail":null,"userPrincipalName":"grace@example.com",
             "businessPhones":["+1 555","+1 556"],"mobilePhone":"+1 555"}
            """)!;

        var p = PeopleSource.MapUser(u);

        Assert.Equal("grace@example.com", p.Email);
        Assert.Equal([new Phone("+1 555", "Business"), new Phone("+1 556", "Business")], p.Phones);
        Assert.Equal(new Phone("+1 557", "Mobile"), Assert.Single(PeopleSource.MapUser(JsonNode.Parse("""{"mobilePhone":"+1 557"}""")!).Phones));
    }

    [Fact]
    public void SuggestionsKeepPhoneTypes()
    {
        var json = JsonNode.Parse("""
            {"Groups":[{"Suggestions":[{"DisplayName":"Ada","Phones":[
              {"Number":"+1 555","Type":"Business"},{"Number":"+1 556","Type":"Mobile"},{"Number":"+1 555","Type":"Home"},"+1 557"]}]}]}
            """)!;

        var person = Assert.Single(PeopleSource.ParseSuggestions(json));

        Assert.Equal([new Phone("+1 555", "Business"), new Phone("+1 556", "Mobile"), new Phone("+1 557", null)], person.Phones);
    }

    [Fact]
    public async Task SearchSendsOutlookPeopleFieldsAndFilters()
    {
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var source = new PeopleSource(new StubTokenProvider(), client);

        await source.SearchAsync("Ada", 25);

        var request = JsonNode.Parse(handler.Body!)!;
        var entity = request["EntityRequests"]![0]!;
        Assert.Equal("Ada", entity["Query"]?["QueryString"]?.GetValue<string>());
        Assert.Contains("DisplayName", entity["Fields"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal("Person", entity["Filter"]?["And"]?[0]?["Or"]?[0]?["Term"]?["PeopleType"]?.GetValue<string>());
        Assert.Equal("owa.react.people", request["Scenario"]?["Name"]?.GetValue<string>());
    }

    [Fact]
    public async Task SearchAddsPeopleWhoseDepartmentMatchesAfterOutlookResults()
    {
        var graphUrls = new List<string>();
        using var client = new HttpClient(new DepartmentHandler(graphUrls));
        var source = new PeopleSource(new StubTokenProvider(), client);

        var people = await source.SearchAsync("Dev's", 25);

        Assert.Equal(["Ada", "Ben", "Cy"], people.Select(p => p.Name));
        Assert.Equal("Developer Tools", people[1].Department);
        var url = Assert.Single(graphUrls);
        Assert.Contains("$filter=startsWith(department,'Dev''s')", Uri.UnescapeDataString(url));
        Assert.Contains("$top=25", url);

        graphUrls.Clear();
        await source.SearchAsync("D", 25);
        Assert.Empty(graphUrls);
    }

    [Fact]
    public async Task SearchKeepsOutlookResultsWhenDepartmentLookupFails()
    {
        using var client = new HttpClient(new DepartmentHandler([], graphStatus: HttpStatusCode.Forbidden));
        var people = await new PeopleSource(new StubTokenProvider(), client).SearchAsync("Dev", 25);
        Assert.Equal(["Ada"], people.Select(p => p.Name));
    }

    sealed class DepartmentHandler(List<string> graphUrls, HttpStatusCode graphStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "graph.microsoft.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    """{"Groups":[{"Suggestions":[{"DisplayName":"Ada","ExternalDirectoryObjectId":"a","EmailAddresses":["ada@example.com"]}]}]}""") });
            lock (graphUrls) graphUrls.Add(request.RequestUri.OriginalString);
            return Task.FromResult(new HttpResponseMessage(graphStatus) { Content = new StringContent(
                """{"value":[{"id":"c","displayName":"Cy","department":"Developer Tools"},{"id":"a","displayName":"Ada"},{"id":"b","displayName":"Ben","department":"Developer Tools"}]}""") });
        }
    }

    [Fact]
    public async Task PhotoUsesOutlookSmtpRouteAndReturnsImageDataUrl()
    {
        var handler = new CapturingHandler(imageResponse: true);
        using var client = new HttpClient(handler);
        var source = new PeopleSource(new StubTokenProvider(), client);

        var photo = await source.PhotoAsync("ada@example.com");

        Assert.Contains("SMTP:ada@example.com/", handler.Uri!.OriginalString);
        Assert.DoesNotContain("ada%40example.com", handler.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("data:image/png;base64,", photo);
    }

    [Fact]
    public void MailtoLinkKeepsAddressSeparatorUnescaped()
    {
        Assert.Equal("mailto:ada@example.com?subject=Hello%20there", Companion.PopupWindow.MailtoUrl("ada@example.com", "Hello there"));
    }

    sealed class CapturingHandler : HttpMessageHandler
    {
        readonly bool imageResponse;
        public CapturingHandler(bool imageResponse = false) => this.imageResponse = imageResponse;
        public string? Body { get; private set; }
        public Uri? Uri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content == null && !imageResponse) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") };
            Uri = request.RequestUri;
            if (imageResponse)
            {
                var image = new ByteArrayContent([1, 2, 3]);
                image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = image };
            }
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"Groups":[]}"""),
            };
        }
    }

    sealed class StubTokenProvider : Companion.ITokenProvider
    {
        public string Host => "https://outlook.cloud.microsoft";
        public Task<string> GetTokenAsync(string resource = Companion.TokenResource.Outlook) => Task.FromResult("Bearer test-token");
        public void Invalidate(string resource = Companion.TokenResource.Outlook) { }
    }
}
