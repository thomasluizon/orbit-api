using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// Reads the <c>(habitId, date, isSkip)</c> items of an executed chat log or skip operation and builds the
/// per-date <see cref="ParentResolutionHabit"/> snapshot that <see cref="ParentResolutionOffer"/> evaluates.
/// </summary>
public static class ParentResolutionOfferTargets
{
    public static (string OperationId, JsonElement Arguments)[] Targets(PendingAgentOperationExecution execution) =>
        (execution.OperationId == AccountChangeSet.OperationName
            ? (AccountChangeSet.Read(execution.Arguments) ?? []).Select(member => (member.OperationId, member.Arguments))
            : [(execution.OperationId, execution.Arguments)])
        .Where(target => target.Item1 is "log_habit" or "bulk_log_habits" or "skip_habit" or "bulk_skip_habits")
        .ToArray();

    public static bool NeedsTags(PendingAgentOperationExecution execution) =>
        Targets(execution).Any(target => target.Arguments.ValueKind == JsonValueKind.Object
            && target.Arguments.TryGetProperty("filter", out var filter) && filter.ValueKind == JsonValueKind.Object
            && filter.TryGetProperty("tag", out var tag) && tag.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(tag.GetString()));

    public static (Guid HabitId, DateOnly Date, bool IsSkip)[] Read(
        PendingAgentOperationExecution execution, IReadOnlyList<Habit> habits, DateOnly today) =>
        Targets(execution)
            .SelectMany(target => ResolveItems(target.OperationId, target.Arguments, habits, today)
                .Select(item => (item.HabitId, item.Date, IsSkip: target.OperationId is "skip_habit" or "bulk_skip_habits")))
            .ToArray();

    public static async Task<IReadOnlyList<ParentResolutionHabit>> BuildSnapshotAsync(
        IReadOnlyList<Habit> habits, DateOnly date, DateOnly today, int weekStartDay,
        IHabitScheduleLogReader reader, IReadOnlySet<Guid>? skippedCandidates = null, CancellationToken ct = default)
    {
        if (habits.Count == 0) return [];
        var logFrom = date.AddDays(-AppConstants.MaxReadRangeDays);
        var logFacts = new HabitScheduleLogFacts(await reader.ReadDaysAsync(habits.Select(h => h.Id).ToArray(), logFrom, date, ct));
        var active = habits.Where(h => !h.IsCompleted).ToArray();
        var resolved = active.Where(h => h.NextDueDate >= logFrom && h.NextDueDate <= date && logFacts.ResolvedDates(h.Id).Contains(h.NextDueDate))
            .Select(h => h.Id).ToHashSet();
        var older = active.Where(h => h.Schedule == HabitSchedule.Recurring && !h.IsBadHabit && h.NextDueDate < logFrom)
            .Select(h => h.Id).ToArray();
        if (older.Length > 0) resolved.UnionWith(await reader.ReadResolvedDueDateIdsAsync(older, ct));
        return habits.Select(h => ToHabit(h, date, today, weekStartDay, logFacts, resolved, skippedCandidates?.Contains(h.Id) == true)).ToArray();
    }

    private static (Guid HabitId, DateOnly Date)[] ResolveItems(
        string op, JsonElement args, IReadOnlyList<Habit> habits, DateOnly today)
    {
        if (args.ValueKind != JsonValueKind.Object) return [];
        if (op is "log_habit" or "skip_habit") return ResolveSingle(args, today);
        if (args.TryGetProperty("revised_items", out _))
            return BulkHabitToolArguments.ParseRevisedDatedItems(args).Items?.ToArray() ?? [];
        var dates = ResolveDates(op, args, today);
        return dates.Length == 0 ? [] : ResolveBulkIds(args, habits).SelectMany(id => dates.Select(d => (id, d))).ToArray();
    }

    private static (Guid HabitId, DateOnly Date)[] ResolveSingle(JsonElement args, DateOnly today) =>
        args.TryGetProperty("habit_id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            && Guid.TryParse(idElement.GetString(), out var id) && id != Guid.Empty
            && TrySingleDate(args, today, out var date)
            ? [(id, date)]
            : [];

    private static DateOnly[] ResolveDates(string op, JsonElement args, DateOnly today)
    {
        if (op != "bulk_log_habits" || !args.TryGetProperty("dates", out var arr) || arr.ValueKind == JsonValueKind.Null)
            return TrySingleDate(args, today, out var single) ? [single] : [];
        if (args.TryGetProperty("date", out var singleDate) && singleDate.ValueKind != JsonValueKind.Null) return [];
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0) return [];
        var dates = new SortedSet<DateOnly>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(item.GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return [];
            dates.Add(parsed);
        }
        return dates.ToArray();
    }

    private static bool TrySingleDate(JsonElement args, DateOnly today, out DateOnly date)
    {
        if (!args.TryGetProperty("date", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            date = today;
            return true;
        }
        if (value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        date = default;
        return false;
    }

    private static Guid[] ResolveBulkIds(JsonElement args, IReadOnlyList<Habit> habits)
    {
        if (!args.TryGetProperty("filter", out var filterElement) || filterElement.ValueKind == JsonValueKind.Null)
            return ParseOwnedHabitIds(args, habits.Select(h => h.Id).ToHashSet());
        var (filter, error) = BulkHabitToolArguments.ParseActionFilter(args);
        return error is not null || filter is null ? []
            : BulkHabitSelection.Select(habits, filter with { IncludeCompleted = filter.IsCompleted ?? true }).Select(h => h.Id).ToArray();
    }

    private static Guid[] ParseOwnedHabitIds(JsonElement args, HashSet<Guid> owned)
    {
        if (!args.TryGetProperty("habit_ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            return [];
        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var item in ids.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id))
                return [];
            if (owned.Contains(id) && seen.Add(id))
                result.Add(id);
        }
        return result.ToArray();
    }

    private static ParentResolutionHabit ToHabit(Habit h, DateOnly date, DateOnly today, int weekStartDay,
        HabitScheduleLogFacts facts, HashSet<Guid> resolved, bool skippedInOp)
    {
        var logged = facts.HasCompleted(h.Id, date, date);
        var skipped = !logged && IsSkipped(h, date, today, weekStartDay, facts, skippedInOp);
        var due = !h.IsCompleted && h.Schedule switch
        {
            HabitSchedule.General => false,
            HabitSchedule.Flexible => HabitScheduleService.IsHabitDueOnDate(h, date, weekStartDay) && facts.IsFlexibleDue(h, date, weekStartDay),
            HabitSchedule.OneTime => h.NextDueDate == date || HabitScheduleService.IsOverdueOnDate(h, date, weekStartDay),
            _ => HabitScheduleService.WasScheduledOnDate(h, date, weekStartDay)
                || HabitScheduleService.IsOverdueOnDate(h, date, weekStartDay, resolved.Contains(h.Id), facts.ResolvedDates(h.Id))
        };
        return new(h.Id, h.ParentHabitId, h.Title, h.IsBadHabit, h.Schedule == HabitSchedule.General, due, h.IsCompleted, logged, skipped);
    }

    private static bool IsSkipped(Habit h, DateOnly date, DateOnly today, int weekStartDay, HabitScheduleLogFacts facts, bool skippedInOp)
    {
        if (h.Schedule == HabitSchedule.General) return false;
        if (facts.HasSkipped(h.Id, date)) return true;
        if (h.Schedule == HabitSchedule.OneTime)
            return !h.IsCompleted && (date == today || skippedInOp)
                && h.NextDueDate == today.AddDays(1) && (h.ScheduledStartDate ?? h.StartDate) <= today;
        return h.Schedule == HabitSchedule.Recurring && IsRecurringSkipped(h, date, today, weekStartDay, facts, skippedInOp);
    }

    private static bool IsRecurringSkipped(Habit h, DateOnly date, DateOnly today, int weekStartDay,
        HabitScheduleLogFacts facts, bool skippedInOp) =>
        (!h.IsCompleted || h.EndDate >= date) && h.NextDueDate > date && (skippedInOp || date >= today)
        && (HabitScheduleService.WasScheduledOnDate(h, date, weekStartDay)
            || date == today && !h.IsBadHabit && HasUnresolvedPast(h, today, weekStartDay, facts.ResolvedDates(h.Id)));

    private static bool HasUnresolvedPast(Habit h, DateOnly today, int weekStartDay, IReadOnlySet<DateOnly> resolved)
    {
        var start = h.ScheduledStartDate ?? h.StartDate;
        var windowStart = today.AddDays(-AppConstants.MaxReadRangeDays);
        for (var d = start > windowStart ? start : windowStart; d < today; d = d.AddDays(1))
            if (HabitScheduleService.WasScheduledOnDate(h, d, weekStartDay) && !resolved.Contains(d)) return true;
        return false;
    }
}
