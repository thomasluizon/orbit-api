using Google.Apis.Calendar.v3.Data;
using Orbit.Application.Calendar.Services;

namespace Orbit.Infrastructure.Services.Calendar;

internal interface IGoogleCalendarApi
{
    /// <summary>Lists every <see cref="CalendarListEntry"/> on the user's calendar list, following page tokens.</summary>
    Task<IReadOnlyList<CalendarListEntry>> ListCalendarsAsync(string accessToken, CancellationToken ct);

    /// <summary>
    /// Lists events for a single calendar with the fixed forward window (SingleEvents, TimeMin=now,
    /// TimeMax=now+60d, OrderBy=StartTime), following page tokens. <paramref name="updatedMin"/> narrows
    /// the result to events changed after that UTC instant when provided.
    /// </summary>
    Task<IReadOnlyList<Event>> ListEventsAsync(
        string accessToken, string calendarId, DateTime? updatedMin, CancellationToken ct, CalendarReadWindow? window = null);

    /// <summary>
    /// Lists the events of a single calendar over the same window with SingleEvents=false and no order,
    /// following page tokens. The result holds each recurring master with its recurrence and start zone.
    /// </summary>
    Task<IReadOnlyList<Event>> ListRecurringMastersAsync(
        string accessToken, string calendarId, CancellationToken ct, CalendarReadWindow? window = null);
}
