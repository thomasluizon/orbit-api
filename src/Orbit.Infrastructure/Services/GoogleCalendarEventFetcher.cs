using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Configuration;
using Google.Apis.Calendar.v3.Data;
using Microsoft.Extensions.Logging;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Common;
using Orbit.Infrastructure.Services.Calendar;

namespace Orbit.Infrastructure.Services;

internal sealed partial class GoogleCalendarEventFetcher(
    IGoogleCalendarApi api,
    ILogger<GoogleCalendarEventFetcher> logger, IConfiguration? configuration = null,
    TimeProvider? clock = null) : ICalendarEventFetcher, IDisposable
{
    private const int MaxRateLimitRetries = 6;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(32);
    private readonly SemaphoreSlim _requests = new(Math.Clamp(configuration?.GetValue("CalendarSync:FetchParallelism", 4) ?? 4, 1, 8));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public void Dispose() => _requests.Dispose();

    /// <summary>
    /// Runs one Google call under the shared cap. A per-user rate limit (403 rateLimitExceeded or
    /// userRateLimitExceeded, or any 429) is retried with truncated exponential backoff and jitter, as
    /// Google's error guide says. When the token ends during a wait, the last Google error is thrown.
    /// </summary>
    private async Task<T> RequestAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            Google.GoogleApiException limited;
            await _requests.WaitAsync(ct);
            try { return await operation(); }
            catch (Google.GoogleApiException ex) when (attempt < MaxRateLimitRetries && IsRateLimited(ex)) { limited = ex; }
            finally { _requests.Release(); }

            var wait = TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1001));
            try { await Task.Delay(wait < MaxBackoff ? wait : MaxBackoff, _clock, ct); }
            catch (OperationCanceledException) { ExceptionDispatchInfo.Throw(limited); }
        }
    }

    private static bool IsRateLimited(Google.GoogleApiException ex)
        => ex.HttpStatusCode == System.Net.HttpStatusCode.TooManyRequests
            || (ex.HttpStatusCode == System.Net.HttpStatusCode.Forbidden
                && ex.Error?.Errors?.Any(error => error.Reason is "rateLimitExceeded" or "userRateLimitExceeded") == true);

    public async Task<List<CalendarEventItem>> FetchAsync(
        string accessToken,
        IReadOnlyCollection<string>? selectedCalendarIds,
        DateTime? updatedMin,
        CancellationToken ct, CalendarReadWindow? window = null)
    {
        using var timer = new CancellationTokenSource(
            TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue("CalendarSync:FetchDeadlineSeconds", 90) ?? 90, 1, 300)), _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        ct = deadline.Token;
        try { return await FetchTargets(accessToken, selectedCalendarIds, updatedMin, ct, window); }
        catch (OperationCanceledException ex) when (timer.IsCancellationRequested)
        {
            throw new CalendarProviderException(CalendarFetchErrorKind.Transient, null,
                "The calendar read passed its deadline.", ex);
        }
    }

    private async Task<List<CalendarEventItem>> FetchTargets(string accessToken,
        IReadOnlyCollection<string>? selectedCalendarIds, DateTime? updatedMin, CancellationToken ct, CalendarReadWindow? window)
    {
        var calendars = await ListCalendarEntries(accessToken, ct);
        var targets = SelectTargetCalendars(calendars, selectedCalendarIds);

        var batches = new List<CalendarEventItem>[targets.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, targets.Count), new ParallelOptions
        { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (index, token) =>
        {
            batches[index] = await FetchCalendarEvents(accessToken, targets[index], updatedMin, token, window);
        });
        return batches.SelectMany(batch => batch).ToList();
    }

    public async Task<List<CalendarListItem>> ListCalendarsAsync(string accessToken, CancellationToken ct)
    {
        var calendars = await ListCalendarEntries(accessToken, ct);
        return calendars
            .Where(c => c.Deleted != true && c.Hidden != true)
            .Select(c => new CalendarListItem(
                c.Id,
                ResolveCalendarName(c),
                c.AccessRole ?? string.Empty,
                c.Primary == true,
                c.BackgroundColor,
                IsDefaultOwned(c)))
            .ToList();
    }

    private async Task<IReadOnlyList<CalendarListEntry>> ListCalendarEntries(string accessToken, CancellationToken ct)
    {
        try
        {
            return await RequestAsync(() => api.ListCalendarsAsync(accessToken, ct), ct);
        }
        catch (Google.GoogleApiException ex)
        {
            throw ToProviderException(ex);
        }
    }

    private static List<CalendarListEntry> SelectTargetCalendars(
        IReadOnlyList<CalendarListEntry> calendars, IReadOnlyCollection<string>? selectedCalendarIds)
    {
        var accessible = calendars.Where(c => c.Deleted != true && c.Hidden != true);

        if (selectedCalendarIds is null)
            return accessible.Where(IsDefaultOwned).ToList();

        var selected = new HashSet<string>(selectedCalendarIds, StringComparer.Ordinal);
        return accessible.Where(c => selected.Contains(c.Id)).ToList();
    }

    private async Task<List<CalendarEventItem>> FetchCalendarEvents(
        string accessToken, CalendarListEntry calendar, DateTime? updatedMin, CancellationToken ct, CalendarReadWindow? window)
    {
        var calendarName = ResolveCalendarName(calendar);
        IReadOnlyList<Event> events;
        try
        {
            events = await RequestAsync(() => api.ListEventsAsync(accessToken, calendar.Id, updatedMin, ct, window), ct);
        }
        catch (Google.GoogleApiException ex) when (ClassifyGoogleError(ex) != CalendarFetchErrorKind.Transient || IsRateLimited(ex))
        {
            throw ToProviderException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (window is not null)
                throw new CalendarProviderException(CalendarFetchErrorKind.Transient, null,
                    "The exact calendar window could not be read completely.", ex);
            LogCalendarFetchSkipped(logger, ex, calendar.Id);
            return [];
        }

        var recurringIds = events.Where(IsListed).Select(ev => ev.RecurringEventId).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var masters = recurringIds.Count == 0
            ? new Dictionary<string, MasterRecurrence>(StringComparer.Ordinal)
            : await ReadRecurringMasters(accessToken, calendar.Id, recurringIds, ct, window);
        return MapCalendarEvents(calendar.Id, calendarName, events, masters);
    }

    private static bool IsListed(Event ev)
        => !string.IsNullOrWhiteSpace(ev.Summary)
            && !string.Equals(ev.Status, "cancelled", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the recurring masters of one calendar with one list call (singleEvents=false) over the same
    /// window, never one call per series. A listed instance whose master is not in that list fails the
    /// read as transient, so a series never drops out in silence.
    /// </summary>
    private async Task<Dictionary<string, MasterRecurrence>> ReadRecurringMasters(
        string accessToken, string calendarId, HashSet<string> recurringIds, CancellationToken ct, CalendarReadWindow? window)
    {
        IReadOnlyList<Event> listed;
        try
        {
            listed = await RequestAsync(() => api.ListRecurringMastersAsync(accessToken, calendarId, ct, window), ct);
        }
        catch (Google.GoogleApiException ex)
        {
            throw ToProviderException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CalendarProviderException(CalendarFetchErrorKind.Transient, null,
                "The recurring masters could not be read.", ex);
        }

        var masters = new Dictionary<string, MasterRecurrence>(StringComparer.Ordinal);
        foreach (var master in listed)
            if (master.Id is not null && master.Recurrence is { Count: > 0 })
                masters.TryAdd(master.Id, ReadRecurrence(master));

        var missing = recurringIds.Count(id => !masters.ContainsKey(id));
        if (missing > 0)
        {
            LogMastersMissing(logger, calendarId, missing);
            const string message = "A recurring master is missing from the master list.";
            throw new CalendarProviderException(CalendarFetchErrorKind.Transient, null, message,
                new InvalidOperationException(message));
        }

        return masters;
    }

    private static List<CalendarEventItem> MapCalendarEvents(
        string calendarId, string calendarName, IReadOnlyList<Event> events, Dictionary<string, MasterRecurrence> masters)
    {
        var items = new List<CalendarEventItem>();
        var seenRecurringMasters = new HashSet<string>(StringComparer.Ordinal);
        var expandedOccurrences = events
            .Where(ev => ev.RecurringEventId is not null && IsListed(ev))
            .GroupBy(ev => ev.RecurringEventId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<DateTime>)group
                    .Select(ev => ev.OriginalStartTime?.DateTimeDateTimeOffset?.UtcDateTime
                        ?? ev.Start?.DateTimeDateTimeOffset?.UtcDateTime)
                    .Where(start => start.HasValue)
                    .Select(start => start!.Value)
                    .ToList(),
                StringComparer.Ordinal);

        foreach (var ev in events)
        {
            if (!IsListed(ev)) continue;
            if (ev.RecurringEventId is { } masterId && !seenRecurringMasters.Add(masterId)) continue;

            var recurrence = ev.Recurrence is not null ? ReadRecurrence(ev)
                : ev.RecurringEventId is { } id ? masters[id]
                : default;
            var item = MapEvent(ev, calendarId, calendarName, recurrence);
            if (ev.RecurringEventId is { } recurringId
                && expandedOccurrences.TryGetValue(recurringId, out var occurrences))
                item = item with { ExpandedOccurrencesUtc = occurrences };
            else if (item.IsRecurring && item.RecurrenceStartUtc is { } recurrenceStart)
                item = item with { ExpandedOccurrencesUtc = [recurrenceStart] };
            items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// The recurrence facts that live on the master event rather than on an expanded instance: the
    /// rule itself, and the IANA zone the master expands that rule in.
    /// </summary>
    private readonly record struct MasterRecurrence(string? Rule, string? TimeZone);

    private static CalendarEventItem MapEvent(
        Event ev, string calendarId, string calendarName, MasterRecurrence recurrence)
    {
        var startTime = ev.Start?.DateTimeDateTimeOffset?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var isRecurring = ev.RecurringEventId is not null
            || (ev.Recurrence is not null && ev.Recurrence.Count > 0);

        return new CalendarEventItem(
            ev.RecurringEventId ?? ev.Id,
            ev.Summary.Trim(),
            ev.Description,
            ev.Start?.Date ?? ev.Start?.DateTimeDateTimeOffset?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            startTime,
            ev.End?.DateTimeDateTimeOffset?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            isRecurring,
            recurrence.Rule,
            BuildReminders(ev, startTime),
            ResolveStartUtc(ev.Start),
            calendarId,
            calendarName,
            ev.End?.DateTimeDateTimeOffset?.UtcDateTime,
            isRecurring && startTime is not null && !string.IsNullOrWhiteSpace(recurrence.TimeZone)
                ? recurrence.TimeZone
                : null)
        {
            SourceTimeZone = recurrence.TimeZone,
            RecurrenceStartUtc = !isRecurring
                ? null
                : ev.RecurringEventId is not null
                    ? ev.OriginalStartTime?.DateTimeDateTimeOffset?.UtcDateTime
                    : ev.Start?.DateTimeDateTimeOffset?.UtcDateTime
        };
    }

    private static MasterRecurrence ReadRecurrence(Event master)
        => new(
            master.Recurrence?.FirstOrDefault(r => r.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)),
            master.Start?.TimeZone);

    internal static List<int> BuildReminders(Event ev, string? startTime)
    {
        var reminders = ev.Reminders?.Overrides?
            .Where(r => r.Minutes.HasValue)
            .Select(r => r.Minutes!.Value)
            .Distinct()
            .ToList() ?? [];

        if (startTime is null)
            return reminders;

        if (reminders.Count == 0)
            reminders.Add(AppConstants.DefaultReminderMinutes);

        if (!reminders.Contains(0))
            reminders.Add(0);

        return reminders;
    }

    private static bool IsDefaultOwned(CalendarListEntry entry) =>
        string.Equals(entry.AccessRole, "owner", StringComparison.OrdinalIgnoreCase)
        && entry.Deleted != true
        && entry.Hidden != true;

    private static string ResolveCalendarName(CalendarListEntry entry) =>
        entry.SummaryOverride ?? entry.Summary ?? string.Empty;

    /// <summary>
    /// The start instant, or midnight UTC of an all-day event's floating start date, which the stored
    /// suggestion row orders and filters on. The matching end carries no such fallback on purpose:
    /// Google's all-day end date is EXCLUSIVE, so reading it the same way would report a one-day
    /// holiday as ending on the following day.
    /// </summary>
    private static DateTime? ResolveStartUtc(EventDateTime? value)
    {
        if (value is null)
            return null;

        if (value.DateTimeDateTimeOffset is { } dto)
            return dto.UtcDateTime;

        if (!string.IsNullOrWhiteSpace(value.Date)
            && DateOnly.TryParse(value.Date, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
        {
            return date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        }

        return null;
    }

    private static CalendarProviderException ToProviderException(Google.GoogleApiException ex)
    {
        var kind = ClassifyGoogleError(ex);
        var rawCode = kind == CalendarFetchErrorKind.MissingScope
            ? "insufficientPermissions"
            : NormalizeGoogleApiErrorCode(ex);
        return new CalendarProviderException(kind, rawCode, $"Google Calendar API error: {rawCode}", ex);
    }

    private static CalendarFetchErrorKind ClassifyGoogleError(Google.GoogleApiException ex)
    {
        var errorText = NormalizeGoogleApiErrorCode(ex);
        if (ex.Error?.Errors?.Any(error => string.Equals(
                error.Reason, "insufficientPermissions", StringComparison.OrdinalIgnoreCase)) == true
            || errorText.Contains("insufficient authentication scopes", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("insufficient permissions", StringComparison.OrdinalIgnoreCase))
            return CalendarFetchErrorKind.MissingScope;

        if (ex.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized
            || errorText.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("invalid authentication credentials", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
            return CalendarFetchErrorKind.ReconnectRequired;

        return CalendarFetchErrorKind.Transient;
    }

    private static string NormalizeGoogleApiErrorCode(Google.GoogleApiException ex)
    {
        var message = ex.Error?.Message;
        if (!string.IsNullOrWhiteSpace(message))
            return message;
        return ex.Message;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Missing {Count} recurring masters for calendar {CalendarId}")]
    private static partial void LogMastersMissing(ILogger logger, string calendarId, int count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Skipped Google Calendar {CalendarId} after a fetch error")]
    private static partial void LogCalendarFetchSkipped(ILogger logger, Exception ex, string calendarId);
}
