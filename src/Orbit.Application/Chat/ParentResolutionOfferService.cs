using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orbit.Application.Chat.Tools;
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

public sealed class ParentResolutionOfferService(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<User> userRepository,
    IHabitScheduleLogReader scheduleLogReader,
    IUserDateService userDateService,
    IConversationOfferStore offerStore,
    ILogger<ParentResolutionOfferService>? logger = null)
{
    public async Task<AgentExecuteOperationResponse> AttachAsync(Guid userId, PendingAgentOperationExecution execution,
        AgentClientContext? clientContext, AgentExecuteOperationResponse response, CancellationToken ct)
    {
        if (execution.Surface != AgentExecutionSurface.Chat || response.Operation.Status != AgentOperationStatus.Succeeded
            || Targets(execution) is not { Length: > 0 } targets
            || !ProactiveProposal.Enabled(clientContext))
            return response;
        try
        {
            var action = await IssueFirstReadyAsync(userId, targets, clientContext!, ct);
            return action is null ? response : response with { NextAction = action };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "Optional parent resolution offer failed");
            return response;
        }
    }

    internal static async Task<bool> IsCurrentAsync(Guid userId, AiOfferFact selected, IGenericRepository<Habit> habitRepository,
        IHabitScheduleLogReader scheduleLogReader, IUserDateService userDateService, CancellationToken ct)
    {
        if (selected.Action.EntityId is not { } parentId || selected.Action.Date is not { } date) return false;
        var today = await userDateService.GetUserTodayAsync(userId, ct);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, ct);
        var habits = await habitRepository.FindAsync(habit => habit.UserId == userId && !habit.IsDeleted, ct);
        var snapshot = await BuildSnapshotAsync(habits, date, today, weekStartDay, scheduleLogReader, null, ct);
        return ParentResolutionOffer.Decide(snapshot, parentId) is { } ready
            && ParentResolutionOffer.Revision(ready, date) == selected.Revision;
    }

    private static (string Op, JsonElement Args)[] Targets(PendingAgentOperationExecution e) =>
        (e.OperationId == AccountChangeSet.OperationName ? (AccountChangeSet.Read(e.Arguments) ?? []).Select(m => (m.OperationId, m.Arguments))
            : [(e.OperationId, e.Arguments)]).Where(t => t.Item1 is "log_habit" or "bulk_log_habits" or "skip_habit" or "bulk_skip_habits").ToArray();

    private async Task<AiNextAction?> IssueFirstReadyAsync(Guid userId, (string Op, JsonElement Args)[] targets,
        AgentClientContext clientContext, CancellationToken ct)
    {
        var conversationId = clientContext.ConversationId!.Value;
        if (clientContext.DismissedOfferKeys is { Count: > 0 } keys)
            await offerStore.DismissAsync(userId, conversationId, keys, ct);
        var today = await userDateService.GetUserTodayAsync(userId, ct);
        var habits = await LoadUserHabitsAsync(userId, targets.Select(t => t.Args), ct);
        var items = targets.SelectMany(t => ResolveItems(t.Op, t.Args, habits, today)
            .Select(i => (i.HabitId, i.Date, Skip: t.Op.Contains("skip", StringComparison.Ordinal)))).ToArray();
        if (items.Length == 0) return null;
        var dismissed = await offerStore.DismissedAsync(userId, conversationId, ct);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, ct);
        var snapshots = new Dictionary<DateOnly, IReadOnlyList<ParentResolutionHabit>>();
        foreach (var (habitId, date, _) in items)
        {
            if (!snapshots.TryGetValue(date, out var snapshot))
            {
                var skipped = items.Where(i => i.Skip && i.Date == date).Select(i => i.HabitId).ToHashSet();
                snapshots[date] = snapshot = await BuildSnapshotAsync(habits, date, today, weekStartDay, scheduleLogReader, skipped, ct);
            }
            if (snapshot.SingleOrDefault(h => h.Id == habitId) is not { } item || !(item.Logged || item.Skipped)) continue;
            if (ParentResolutionOffer.Nearest(snapshot, habitId) is not { } ready
                || dismissed.Contains(ParentResolutionOffer.Key(ready.ParentId, date))) continue;
            if (await userDateService.GetUserTodayAsync(userId, ct) != today) return null;
            var user = string.IsNullOrWhiteSpace(clientContext.Locale) ? await userRepository.GetByIdAsync(userId, ct) : null;
            var fact = ParentResolutionOffer.Offer(ready, date, today, ChatLocale.Resolve(clientContext, user?.Language));
            await offerStore.IssueAsync(userId, conversationId, fact, ct);
            return fact.Action;
        }
        return null;
    }

    private Task<IReadOnlyList<Habit>> LoadUserHabitsAsync(Guid userId, IEnumerable<JsonElement> targets, CancellationToken ct) =>
        targets.Any(args => args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.Object
            && f.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String)
            ? habitRepository.FindAsync(h => h.UserId == userId && !h.IsDeleted, q => q.Include(h => h.Tags), ct)
            : habitRepository.FindAsync(h => h.UserId == userId && !h.IsDeleted, ct);

    private static IReadOnlyList<(Guid HabitId, DateOnly Date)> ResolveItems(string op, JsonElement args,
        IReadOnlyList<Habit> habits, DateOnly today)
    {
        if (args.ValueKind != JsonValueKind.Object) return [];
        if (op is "log_habit" or "skip_habit")
            return HabitToolHelpers.TryParseHabitId(args, out var id) ? [(id, JsonArgumentParser.ParseDateOnly(args, "date") ?? today)] : [];
        if (args.TryGetProperty("revised_items", out _))
            return BulkHabitToolArguments.ParseRevisedDatedItems(args).Items ?? [];
        var dates = ResolveDates(op, args, today);
        return dates.Length == 0 ? [] : ResolveBulkIds(args, habits).SelectMany(id => dates.Select(d => (id, d))).ToArray();
    }

    private static DateOnly[] ResolveDates(string op, JsonElement args, DateOnly today)
    {
        if (op != "bulk_log_habits" || !args.TryGetProperty("dates", out var arr) || arr.ValueKind == JsonValueKind.Null)
            return [JsonArgumentParser.ParseDateOnly(args, "date") ?? today];
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0) return [];
        var dates = new SortedSet<DateOnly>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(item.GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return [];
            dates.Add(d);
        }
        return dates.ToArray();
    }

    private static Guid[] ResolveBulkIds(JsonElement args, IReadOnlyList<Habit> habits)
    {
        var owned = habits.Select(h => h.Id).ToHashSet();
        if (!args.TryGetProperty("filter", out var f) || f.ValueKind == JsonValueKind.Null)
            return args.TryGetProperty("habit_ids", out var ids) && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out var id) ? id : Guid.Empty)
                    .Where(owned.Contains).Distinct().ToArray()
                : [];
        var (filter, error) = BulkHabitToolArguments.ParseActionFilter(args);
        return error is not null || filter is null ? []
            : BulkHabitSelection.Select(habits, filter with { IncludeCompleted = filter.IsCompleted ?? true }).Select(h => h.Id).ToArray();
    }

    internal static async Task<IReadOnlyList<ParentResolutionHabit>> BuildSnapshotAsync(IReadOnlyList<Habit> habits, DateOnly date,
        DateOnly today, int weekStartDay, IHabitScheduleLogReader reader, IReadOnlySet<Guid>? skippedCandidates, CancellationToken ct)
    {
        if (habits.Count == 0) return [];
        var logFrom = date.AddDays(-AppConstants.MaxReadRangeDays);
        var logFacts = new HabitScheduleLogFacts(await reader.ReadDaysAsync(habits.Select(h => h.Id).ToArray(), logFrom, date, ct));
        var active = habits.Where(h => !h.IsCompleted).ToArray();
        var resolved = active.Where(h => h.NextDueDate >= logFrom && h.NextDueDate <= date && logFacts.ResolvedDates(h.Id).Contains(h.NextDueDate))
            .Select(h => h.Id).ToHashSet();
        var older = active.Where(h => h.Schedule == HabitSchedule.Recurring && !h.IsBadHabit && h.NextDueDate < logFrom).Select(h => h.Id).ToArray();
        if (older.Length > 0) resolved.UnionWith(await reader.ReadResolvedDueDateIdsAsync(older, ct));
        return habits.Select(h => ToHabit(h, date, today, weekStartDay, logFacts, resolved, skippedCandidates?.Contains(h.Id) == true)).ToArray();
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
            return !h.IsCompleted && (date == today || skippedInOp) && h.NextDueDate == today.AddDays(1) && (h.ScheduledStartDate ?? h.StartDate) <= today;
        return h.Schedule == HabitSchedule.Recurring && (!h.IsCompleted || h.EndDate >= date) && h.NextDueDate > date && (skippedInOp || date >= today)
            && (HabitScheduleService.WasScheduledOnDate(h, date, weekStartDay)
                || date == today && !h.IsBadHabit && HasUnresolvedPast(h, today, weekStartDay, facts.ResolvedDates(h.Id)));
    }

    private static bool HasUnresolvedPast(Habit h, DateOnly today, int weekStartDay, IReadOnlySet<DateOnly> resolved)
    {
        for (var d = MaxDate(h.ScheduledStartDate ?? h.StartDate, today.AddDays(-AppConstants.MaxReadRangeDays)); d < today; d = d.AddDays(1))
            if (HabitScheduleService.WasScheduledOnDate(h, d, weekStartDay) && !resolved.Contains(d)) return true;
        return false;
    }

    private static DateOnly MaxDate(DateOnly a, DateOnly b) => a > b ? a : b;
}
