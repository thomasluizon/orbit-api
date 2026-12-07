using System.Net;
using FluentAssertions;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Json;
using Orbit.Infrastructure.Services.Calendar;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class GoogleCalendarApiTests
{
    [Fact]
    public async Task ListCalendars_TwoPages_ReturnsAllInOrder()
    {
        var handler = new PagesHandler(
            new CalendarList { Items = [new CalendarListEntry { Id = "first" }], NextPageToken = "next" },
            new CalendarList { Items = [new CalendarListEntry { Id = "second" }] });
        var result = await new GoogleCalendarApi(TimeSpan.FromSeconds(10), handler).ListCalendarsAsync("token", default);
        result.Select(x => x.Id).Should().Equal("first", "second");
        handler.Urls[1].Query.Should().Contain("pageToken=next");
    }

    [Fact]
    public async Task ListEvents_TwoPages_ReturnsAllInOrder()
    {
        var handler = new PagesHandler(
            new Google.Apis.Calendar.v3.Data.Events { Items = [new Event { Id = "first" }], NextPageToken = "next" },
            new Google.Apis.Calendar.v3.Data.Events { Items = [new Event { Id = "second" }] });
        var result = await new GoogleCalendarApi(TimeSpan.FromSeconds(10), handler).ListEventsAsync("token", "calendar", null, default);
        result.Select(x => x.Id).Should().Equal("first", "second");
        handler.Urls[1].Query.Should().Contain("pageToken=next");
    }

    [Fact]
    public async Task ListEvents_ReadsSingleEventsInStartOrder()
    {
        var handler = new PagesHandler(new Google.Apis.Calendar.v3.Data.Events { Items = [] });
        await new GoogleCalendarApi(TimeSpan.FromSeconds(10), handler).ListEventsAsync("token", "calendar", null, default);
        handler.Urls.Single().Query.Should().Contain("singleEvents=true").And.Contain("orderBy=startTime");
    }

    [Fact]
    public async Task ListRecurringMasters_TwoPages_ReadsMastersWithNoOrderOverTheWindow()
    {
        var handler = new PagesHandler(
            new Google.Apis.Calendar.v3.Data.Events { Items = [new Event { Id = "first" }], NextPageToken = "next" },
            new Google.Apis.Calendar.v3.Data.Events { Items = [new Event { Id = "second" }] });
        var window = new Orbit.Application.Calendar.Services.CalendarReadWindow(
            new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc));
        var result = await new GoogleCalendarApi(TimeSpan.FromSeconds(10), handler)
            .ListRecurringMastersAsync("token", "calendar", default, window);
        result.Select(x => x.Id).Should().Equal("first", "second");
        var query = Uri.UnescapeDataString(handler.Urls[0].Query);
        query.Should().Contain("singleEvents=false").And.Contain("timeMin=2026-05-01").And.Contain("timeMax=2026-05-02")
            .And.NotContain("orderBy").And.NotContain("updatedMin");
        handler.Urls[1].Query.Should().Contain("pageToken=next");
    }

    private sealed class PagesHandler(params object[] pages) : HttpMessageHandler
    {
        public List<Uri> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var page = pages[Urls.Count];
            Urls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(NewtonsoftJsonSerializer.Instance.Serialize(page))
            });
        }
    }
}
