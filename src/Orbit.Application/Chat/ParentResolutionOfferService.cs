using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public sealed record ParentResolutionOfferCurrentQuery(Guid UserId, AiOfferFact Offer) : IRequest<bool>;

public sealed class ParentResolutionOfferCurrentQueryHandler(ParentResolutionOfferService offers)
    : IRequestHandler<ParentResolutionOfferCurrentQuery, bool>
{
    public Task<bool> Handle(ParentResolutionOfferCurrentQuery request, CancellationToken ct) =>
        offers.IsCurrentAsync(request.UserId, request.Offer, ct);
}

/// <summary>
/// Offers the parent in the Orbit AI chat after an approved log or skip resolves its last counted sub-habit.
/// A failure here never fails the approval, because the write is already committed.
/// </summary>
public sealed class ParentResolutionOfferService(IGenericRepository<Habit> habits, IGenericRepository<User> users,
    IUserDateService dates, IConversationOfferStore offers, ILogger<ParentResolutionOfferService>? logger = null)
{
    private static readonly string[] Operations = ["log_habit", "bulk_log_habits", "skip_habit", "bulk_skip_habits"];

    public async Task<AiNextAction?> OfferAsync(Guid userId, string operationId, JsonElement arguments,
        AgentExecutionSurface surface, AgentOperationStatus status, AgentClientContext? client, CancellationToken ct)
    {
        if (surface != AgentExecutionSurface.Chat || status != AgentOperationStatus.Succeeded
            || !Operations.Contains(operationId) || !ProactiveProposal.Enabled(client))
            return null;
        try
        {
            var items = await TouchedAsync(userId, operationId, arguments, ct);
            if (items.Count == 0) return null;
            var conversation = client!.ConversationId!.Value;
            var facts = await FactsAsync(userId, items.Select(item => item.Date).Distinct().ToArray(), ct);
            var dismissed = await offers.DismissedAsync(userId, conversation, ct);
            foreach (var (habitId, date) in items)
            {
                if (ParentResolutionOffer.Nearest(facts.Habits[date], habitId) is not { } ready
                    || dismissed.Contains(ParentResolutionOffer.Key(ready.ParentId, date)))
                    continue;
                var language = (await users.FindAsync(user => user.Id == userId, ct)).SingleOrDefault()?.Language;
                var offer = ParentResolutionOffer.Offer(ready, date, facts.Today, language);
                await offers.IssueAsync(userId, conversation, offer, ct);
                return offer.Action;
            }
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "Optional parent resolution offer failed");
            return null;
        }
    }

    public async Task<bool> IsCurrentAsync(Guid userId, AiOfferFact offer, CancellationToken ct)
    {
        if (offer.Action.EntityId is not { } parentId || offer.Action.Date is not { } date) return false;
        var facts = await FactsAsync(userId, [date], ct);
        return ParentResolutionOffer.Decide(facts.Habits[date], parentId) is { } ready
            && ParentResolutionOffer.Revision(ready, date) == offer.Revision;
    }

    private async Task<IReadOnlyList<(Guid HabitId, DateOnly Date)>> TouchedAsync(Guid userId, string operationId,
        JsonElement args, CancellationToken ct)
    {
        if (operationId is "log_habit" or "skip_habit")
            return HabitToolHelpers.TryParseHabitId(args, out var id)
                ? [(id, JsonArgumentParser.ParseDateOnly(args, "date") ?? await dates.GetUserTodayAsync(userId, ct))] : [];
        var expanded = await BulkHabitLogArguments.ExpandAsync(args, habits, dates, userId, ct);
        return expanded.IsSuccess && expanded.Value is { } revised
            ? BulkHabitToolArguments.ParseRevisedDatedItems(revised).Items ?? [] : [];
    }

    private async Task<(DateOnly Today, Dictionary<DateOnly, IReadOnlyList<ParentResolutionHabit>> Habits)> FactsAsync(
        Guid userId, DateOnly[] days, CancellationToken ct)
    {
        var today = await dates.GetUserTodayAsync(userId, ct);
        var weekStart = await dates.GetUserWeekStartDayAsync(userId, ct);
        var all = await habits.FindAsync(habit => habit.UserId == userId && !habit.IsDeleted,
            query => query.Include(habit => habit.Logs.Where(log => days.Contains(log.Date) && !log.IsDeleted)), ct);
        return (today, days.ToDictionary(day => day, day => (IReadOnlyList<ParentResolutionHabit>)all
            .Select(habit => Fact(habit, day, today, weekStart)).ToArray()));
    }

    /// <summary>
    /// A flexible skip is a log of value 0. A skip of any other habit writes no log and moves the due date past the
    /// date, so a scheduled occurrence with no log and a later due date counts as skipped.
    /// </summary>
    private static ParentResolutionHabit Fact(Habit habit, DateOnly day, DateOnly today, int weekStart)
    {
        var logs = habit.Logs.Where(log => log.Date == day && !log.IsDeleted).ToArray();
        var scheduled = HabitScheduleService.WasScheduledOnDate(habit, day, weekStart);
        var logged = logs.Any(log => log.Value > 0);
        var skipped = logs.Any(log => log.Value == 0)
            || !logged && scheduled && habit.Schedule is not (HabitSchedule.Flexible or HabitSchedule.OneTime or HabitSchedule.General)
                && habit.NextDueDate > day;
        return new ParentResolutionHabit(habit.Id, habit.ParentHabitId, habit.Title, habit.IsBadHabit,
            habit.Schedule == HabitSchedule.General,
            scheduled || HabitScheduleService.IsOverdueOnDate(habit, today, weekStart), habit.IsCompleted, logged, skipped);
    }
}
