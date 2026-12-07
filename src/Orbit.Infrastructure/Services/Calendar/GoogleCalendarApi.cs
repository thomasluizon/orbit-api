using Google.Apis.Auth.OAuth2;
using Orbit.Application.Calendar.Services;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;

namespace Orbit.Infrastructure.Services.Calendar;

/// <summary>
/// Production <see cref="IGoogleCalendarApi"/> backed by the Google Calendar v3 SDK. Owns
/// SDK construction (so Application never sees vendor types) and drains every list endpoint's
/// pagination via its page-token loop. Kept deliberately logic-free: filtering, dedup, and
/// mapping live in <see cref="GoogleCalendarEventFetcher"/> so they stay unit-testable.
/// </summary>
internal sealed class GoogleCalendarApi(TimeSpan httpTimeout) : IGoogleCalendarApi, IDisposable
{
    private const int EventsPageSize = 2500;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<CalendarService>> _services = new(StringComparer.Ordinal);

    public void Dispose()
    {
        foreach (var service in _services.Values)
            if (service.IsValueCreated) service.Value.Dispose();
        _services.Clear();
    }

    private readonly HttpMessageHandler? _handler;

    internal GoogleCalendarApi(TimeSpan httpTimeout, HttpMessageHandler handler) : this(httpTimeout) => _handler = handler;

    private sealed class HandlerFactory(HttpMessageHandler handler) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(Google.Apis.Http.CreateHttpClientArgs args) =>
            new BorrowedHandler(handler);
    }

    private sealed class BorrowedHandler(HttpMessageHandler handler) : DelegatingHandler(handler)
    {
        protected override void Dispose(bool disposing) { }
    }

    public async Task<IReadOnlyList<CalendarListEntry>> ListCalendarsAsync(string accessToken, CancellationToken ct)
    {
        var service = _services.GetOrAdd(accessToken, token => new Lazy<CalendarService>(() => CreateCalendarService(token))).Value;

        var entries = new List<CalendarListEntry>();
        string? pageToken = null;
        do
        {
            var request = service.CalendarList.List();
            request.PageToken = pageToken;
            var response = await request.ExecuteAsync(ct);
            if (response.Items is { Count: > 0 })
                entries.AddRange(response.Items);
            pageToken = response.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        return entries;
    }

    public Task<IReadOnlyList<Event>> ListEventsAsync(
        string accessToken, string calendarId, DateTime? updatedMin, CancellationToken ct, CalendarReadWindow? window = null)
        => ListEventPagesAsync(accessToken, service => BuildEventsRequest(service, calendarId, updatedMin, window, singleEvents: true), ct);

    public Task<IReadOnlyList<Event>> ListRecurringMastersAsync(
        string accessToken, string calendarId, CancellationToken ct, CalendarReadWindow? window = null)
        => ListEventPagesAsync(accessToken, service => BuildEventsRequest(service, calendarId, null, window, singleEvents: false), ct);

    private async Task<IReadOnlyList<Event>> ListEventPagesAsync(
        string accessToken, Func<CalendarService, EventsResource.ListRequest> build, CancellationToken ct)
    {
        var service = _services.GetOrAdd(accessToken, token => new Lazy<CalendarService>(() => CreateCalendarService(token))).Value;

        var events = new List<Event>();
        string? pageToken = null;
        do
        {
            var request = build(service);
            request.PageToken = pageToken;
            var response = await request.ExecuteAsync(ct);
            if (response.Items is { Count: > 0 })
                events.AddRange(response.Items);
            pageToken = response.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        return events;
    }

    /// <summary>
    /// One events.list request over the read window. Instances use singleEvents=true and start order.
    /// Masters use singleEvents=false with no order, because Google allows start order only with single events.
    /// </summary>
    private static EventsResource.ListRequest BuildEventsRequest(
        CalendarService service, string calendarId, DateTime? updatedMin, CalendarReadWindow? window, bool singleEvents)
    {
        var request = service.Events.List(calendarId);
        request.SingleEvents = singleEvents;
        var fromAtUtc = window?.FromAtUtc ?? TimeProvider.System.GetUtcNow().UtcDateTime;
        request.TimeMinDateTimeOffset = new DateTimeOffset(DateTime.SpecifyKind(fromAtUtc, DateTimeKind.Utc));
        request.TimeMaxDateTimeOffset = new DateTimeOffset(DateTime.SpecifyKind(window?.ToAtUtc ?? fromAtUtc.AddDays(60), DateTimeKind.Utc));
        request.MaxResults = EventsPageSize;
        if (singleEvents)
            request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;

        if (updatedMin.HasValue)
        {
            request.UpdatedMinDateTimeOffset = new DateTimeOffset(
                DateTime.SpecifyKind(updatedMin.Value, DateTimeKind.Utc));
        }

        return request;
    }

    private CalendarService CreateCalendarService(string accessToken)
    {
        var credential = GoogleCredential.FromAccessToken(accessToken);
        var service = new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            HttpClientFactory = _handler is null ? null : new HandlerFactory(_handler),
            ApplicationName = "Orbit"
        });
        service.HttpClient.Timeout = httpTimeout;
        return service;
    }
}
