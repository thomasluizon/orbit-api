using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// Offers the parent habit after an approved chat log or skip resolved its last counted sub-habit, and tells
/// whether an issued parent offer still holds.
/// </summary>
public sealed class ParentResolutionOfferService(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<User> userRepository,
    IUserDateService userDateService,
    IHabitScheduleLogReader logReader,
    IConversationOfferStore offerStore,
    ILogger<ParentResolutionOfferService> logger)
{
    /// <summary>
    /// Returns <paramref name="response"/> with at most one parent offer. The write is already committed, so a
    /// failure here returns the response as it is.
    /// </summary>
    public async Task<AgentExecuteOperationResponse> AttachAsync(Guid userId, PendingAgentOperationExecution execution,
        AgentExecuteOperationResponse response, AgentClientContext? clientContext, CancellationToken ct)
    {
        if (execution.Surface != AgentExecutionSurface.Chat || response.Operation.Status != AgentOperationStatus.Succeeded
            || !ProactiveProposal.Enabled(clientContext) || ParentResolutionOfferTargets.Targets(execution).Length == 0)
            return response;
        try
        {
            var action = await IssueAsync(userId, execution, clientContext!, ct);
            return action is null ? response : response with { NextAction = action };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Optional parent offer failed after {OperationId}", execution.OperationId);
            return response;
        }
    }

    public async Task<bool> IsCurrentAsync(Guid userId, AiOfferFact selected, CancellationToken ct)
    {
        if (selected is not { SourceKind: ParentResolutionOffer.SourceKind, Action: { EntityId: { } parentId, Date: { } date } })
            return false;
        var habits = await LoadHabitsAsync(userId, includeTags: false, ct);
        var snapshot = await ParentResolutionOfferTargets.BuildSnapshotAsync(Families(habits, [parentId]), date,
            await userDateService.GetUserTodayAsync(userId, ct), await userDateService.GetUserWeekStartDayAsync(userId, ct),
            logReader, selected.SkippedHabitIds?.ToHashSet(), ct);
        return ParentResolutionOffer.Decide(snapshot, parentId) is { } parent
            && ParentResolutionOffer.Revision(parent, date) == selected.Revision;
    }

    private async Task<AiNextAction?> IssueAsync(Guid userId, PendingAgentOperationExecution execution,
        AgentClientContext client, CancellationToken ct)
    {
        var habits = await LoadHabitsAsync(userId, ParentResolutionOfferTargets.NeedsTags(execution), ct);
        var today = await userDateService.GetUserTodayAsync(userId, ct);
        var targets = ParentResolutionOfferTargets.Read(execution, habits, today);
        var subHabits = habits.Where(habit => habit.ParentHabitId.HasValue).Select(habit => habit.Id).ToHashSet();
        var candidates = targets.Where(target => subHabits.Contains(target.HabitId)).ToArray();
        if (candidates.Length == 0) return null;

        var conversation = client.ConversationId!.Value;
        var dismissed = await offerStore.DismissedAsync(userId, conversation, ct);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, ct);
        var families = Families(habits, candidates.Select(candidate => candidate.HabitId));
        var skippedByDate = targets.Where(target => target.IsSkip).ToLookup(target => target.Date, target => target.HabitId);
        var snapshots = new Dictionary<DateOnly, IReadOnlyList<ParentResolutionHabit>>();
        foreach (var (habitId, date, _) in candidates)
        {
            var skipped = skippedByDate[date].ToHashSet();
            if (!snapshots.TryGetValue(date, out var snapshot))
                snapshots[date] = snapshot = await ParentResolutionOfferTargets.BuildSnapshotAsync(
                    families, date, today, weekStartDay, logReader, skipped, ct);
            if (ParentResolutionOffer.Nearest(snapshot, habitId) is not { } parent
                || dismissed.Contains(ParentResolutionOffer.Key(parent.ParentId, date)))
                continue;
            var language = ChatLocale.Resolve(client, (await userRepository.GetByIdAsync(userId, ct))?.Language);
            var fact = ParentResolutionOffer.Offer(parent, date, today, language) with { SkippedHabitIds = [.. skipped] };
            await offerStore.IssueAsync(userId, conversation, fact, ct);
            return fact.Action;
        }
        return null;
    }

    private Task<IReadOnlyList<Habit>> LoadHabitsAsync(Guid userId, bool includeTags, CancellationToken ct) =>
        habitRepository.FindAsync(habit => habit.UserId == userId,
            includeTags ? query => query.Include(habit => habit.Tags) : null, ct);

    private static List<Habit> Families(IReadOnlyList<Habit> habits, IEnumerable<Guid> memberIds)
    {
        var byId = habits.ToDictionary(habit => habit.Id);
        var subHabits = habits.Where(habit => habit.ParentHabitId.HasValue).ToLookup(habit => habit.ParentHabitId!.Value);
        var pending = new Queue<Habit>(memberIds.Select(id => Root(byId, id)).OfType<Habit>());
        var families = new Dictionary<Guid, Habit>();
        while (pending.TryDequeue(out var habit))
        {
            if (!families.TryAdd(habit.Id, habit)) continue;
            foreach (var subHabit in subHabits[habit.Id]) pending.Enqueue(subHabit);
        }
        return [.. families.Values];
    }

    private static Habit? Root(Dictionary<Guid, Habit> byId, Guid habitId)
    {
        var current = byId.GetValueOrDefault(habitId);
        var visited = new HashSet<Guid>();
        while (current?.ParentHabitId is { } parentId && visited.Add(current.Id) && byId.TryGetValue(parentId, out var parent))
            current = parent;
        return current;
    }
}
