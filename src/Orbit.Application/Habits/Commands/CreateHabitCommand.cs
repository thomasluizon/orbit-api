using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record CreateHabitCommand(
    Guid UserId,
    string Title,
    string? Description,
    FrequencyUnit? FrequencyUnit,
    int? FrequencyQuantity,
    bool IsBadHabit = false,
    IReadOnlyList<string>? SubHabits = null,
    DateOnly? DueDate = null,
    bool IsGeneral = false,
    HabitCommandOptions? Options = null,
    IReadOnlyList<Guid>? TagIds = null,
    IReadOnlyList<Guid>? GoalIds = null,
    string? Emoji = null,
    int? IntervalWeeks = null,
    DateOnly? StartDate = null,
    IReadOnlyList<int>? MonthDays = null) : IRequest<Result<Guid>>, IIdempotentCommand;

/// <summary>
/// Groups repository dependencies for habit creation to reduce constructor parameter count (S107).
/// </summary>
public record CreateHabitRepositories(
    IGenericRepository<Habit> HabitRepository,
    IGenericRepository<Tag> TagRepository,
    IGenericRepository<Goal> GoalRepository);

public partial class CreateHabitCommandHandler(
    CreateHabitRepositories repos,
    IUserDateService userDateService,
    IPayGateService payGate,
    IGamificationService gamificationService,
    IGoalCompletionService goalCompletionService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    ILogger<CreateHabitCommandHandler> logger) : IRequestHandler<CreateHabitCommand, Result<Guid>>
{
    public Task<Result<Guid>> Handle(CreateHabitCommand request, CancellationToken cancellationToken) =>
        HabitCeilingLock.ExecuteAsync(
            unitOfWork,
            request.UserId,
            ct => HandleLockedAsync(request, ct),
            cancellationToken);

    private async Task<Result<Guid>> HandleLockedAsync(
        CreateHabitCommand request,
        CancellationToken cancellationToken)
    {
        var opts = request.Options ?? new HabitCommandOptions();

        var gateResult = await payGate.CanCreateHabits(request.UserId, 1, cancellationToken);
        if (gateResult.IsFailure)
            return gateResult.PropagateError<Guid>();

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);

        var siblings = await repos.HabitRepository.FindAsync(
            h => h.UserId == request.UserId && h.ParentHabitId == null && !h.IsDeleted,
            cancellationToken);
        var nextPosition = siblings.Count == 0
            ? 0
            : siblings.Max(h => h.Position ?? -1) + 1;

        var schedule = LegacyHabitSchedule.Resolve(request.IsGeneral, opts.IsFlexible, request.FrequencyUnit, request.FrequencyQuantity, request.IsBadHabit, opts.Days, request.IntervalWeeks);
        if (schedule.IsFailure)
            return schedule.PropagateError<Guid>();

        var (startDate, requestedDueDate) = OneTimeStartDate.Stored(schedule.Value, request.StartDate, request.DueDate);
        var dueDate = HabitScheduleService.InitialDueDate(today, requestedDueDate, startDate, opts.Days);
        var weekStartDay = startDate.HasValue
            ? await userDateService.GetUserWeekStartDayAsync(request.UserId, cancellationToken) : 1;

        var habitResult = Habit.Create(new HabitCreateParams(schedule.Value,
            request.UserId,
            request.Title,
            request.FrequencyUnit,
            request.FrequencyQuantity,
            dueDate,
            request.Description,
            Emoji: request.Emoji,
            Days: opts.Days,
            IsBadHabit: request.IsBadHabit,
            DueTime: opts.DueTime,
            DueEndTime: opts.DueEndTime,
            ReminderEnabled: opts.ReminderEnabled,
            ReminderTimes: opts.ReminderTimes,
            SlipAlertEnabled: opts.SlipAlertEnabled,
            ChecklistItems: opts.ChecklistItems,
            EndDate: opts.EndDate,
            ScheduledReminders: opts.ScheduledReminders,
            RelativeReminders: opts.RelativeReminders,
            RepeatReminder: opts.RepeatReminder,
            Position: nextPosition,
            IntervalWeeks: request.IntervalWeeks,
            StartDate: startDate,
            WeekStartDay: weekStartDay,
            MonthDays: request.MonthDays));

        if (habitResult.IsFailure)
            return habitResult.PropagateError<Guid>();

        var habit = habitResult.Value;
        if (startDate.HasValue)
        {
            if (habit.Schedule != HabitSchedule.Flexible)
            {
                var catchUp = habit.CatchUpDueDate(today, weekStartDay);
                if (catchUp.IsFailure)
                    return catchUp.PropagateError<Guid>();
            }
            else if (habit.NextDueDate < today)
                habit.PostponeTo(today);
        }

        var featureGate = await HabitCreationGates.CheckAsync(habit, payGate, cancellationToken);
        if (featureGate.IsFailure)
            return featureGate.PropagateError<Guid>();

        var subResult = await CreateSubHabitsAsync(request, habit, opts, (startDate, requestedDueDate), cancellationToken);
        if (subResult.IsFailure)
            return subResult.PropagateError<Guid>();

        var linkResult = await LinkTagsAndGoalsAsync(
            habit, request.UserId, request.TagIds, request.GoalIds, today, cancellationToken);
        if (linkResult.IsFailure)
            return linkResult.PropagateError<Guid>();

        await repos.HabitRepository.AddAsync(habit, cancellationToken);
        var habitId = habit.Id;
        if (linkResult.Value.Count > 0)
        {
            await goalCompletionService.SyncDerivedGoalsAsync(
                request.UserId,
                linkResult.Value,
                today,
                cancellationToken: cancellationToken);
        }
        else
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        await ProcessGamificationSafeAsync(request.UserId, cancellationToken);
        await ProcessOnboardingChecklistSafeAsync(request.UserId, OnboardingChecklistSignal.HabitCreated, cancellationToken);

        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success(habitId);
    }

    private async Task<Result> CreateSubHabitsAsync(
        CreateHabitCommand request, Habit parent,
        HabitCommandOptions opts, (DateOnly? StartDate, DateOnly? DueDate) stored, CancellationToken cancellationToken)
    {
        if (request.SubHabits is not { Count: > 0 })
            return Result.Success();

        var subPosition = 0;
        foreach (var subTitle in request.SubHabits)
        {
            var childResult = Habit.Create(new HabitCreateParams(parent.Schedule == HabitSchedule.General ? HabitSchedule.General
                    : parent.FrequencyUnit is null ? HabitSchedule.OneTime : HabitSchedule.Recurring,
                request.UserId,
                subTitle,
                request.FrequencyUnit,
                request.FrequencyQuantity,
                stored.StartDate ?? stored.DueDate ?? parent.NextDueDate,
                ParentHabitId: parent.Id,
                EndDate: opts.EndDate,
                Position: subPosition++,
                IntervalWeeks: request.IntervalWeeks,
                StartDate: stored.StartDate,
                MonthDays: request.MonthDays));

            if (childResult.IsFailure)
                return childResult.PropagateError();

            if (stored.StartDate.HasValue)
                childResult.Value.InheritResolvedOccurrence(parent);

            await repos.HabitRepository.AddAsync(childResult.Value, cancellationToken);
        }

        return Result.Success();
    }

    private async Task<Result<IReadOnlyList<Guid>>> LinkTagsAndGoalsAsync(
        Habit habit, Guid userId, IReadOnlyList<Guid>? tagIds,
        IReadOnlyList<Guid>? goalIds, DateOnly today, CancellationToken cancellationToken)
    {
        if (tagIds is { Count: > 0 })
        {
            var tags = await repos.TagRepository.FindTrackedAsync(
                t => tagIds.Contains(t.Id) && t.UserId == userId,
                cancellationToken);

            var tagsResolved = OwnershipValidation.AllResolved(tagIds, tags, t => t.Id, ErrorMessages.TagNotFound);
            if (tagsResolved.IsFailure)
                return tagsResolved.PropagateError<IReadOnlyList<Guid>>();

            foreach (var tag in tags)
                habit.AddTag(tag);
        }

        if (goalIds is { Count: > 0 })
        {
            var logCutoff = HabitMetricsCalculator.GetStreakLogCutoff(today);
            var goals = await repos.GoalRepository.FindTrackedAsync(
                g => goalIds.Contains(g.Id) && g.UserId == userId,
                q => q.Include(g => g.Habits).ThenInclude(h => h.Logs.Where(log => log.Date >= logCutoff)),
                cancellationToken);

            var goalsResolved = OwnershipValidation.AllResolved(goalIds, goals, g => g.Id, ErrorMessages.GoalNotFound);
            if (goalsResolved.IsFailure)
                return goalsResolved.PropagateError<IReadOnlyList<Guid>>();

            foreach (var goal in goals)
                habit.AddGoal(goal);

            return Result.Success<IReadOnlyList<Guid>>(goals.Select(g => g.Id).ToList());
        }

        return Result.Success<IReadOnlyList<Guid>>([]);
    }

    private async Task ProcessGamificationSafeAsync(Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            await gamificationService.ProcessHabitCreated(userId, cancellationToken);
        }
        catch (Exception ex)
        {
            LogGamificationHabitCreationFailed(logger, ex, userId);
        }
    }

    private async Task ProcessOnboardingChecklistSafeAsync(
        Guid userId, OnboardingChecklistSignal signal, CancellationToken cancellationToken)
    {
        try
        {
            await gamificationService.ProcessOnboardingChecklistAsync(userId, signal, cancellationToken);
        }
        catch (Exception ex)
        {
            LogOnboardingChecklistFailed(logger, ex, userId);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Gamification processing failed for habit creation by user {UserId}")]
    private static partial void LogGamificationHabitCreationFailed(ILogger logger, Exception ex, Guid userId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Onboarding checklist processing failed for user {UserId}")]
    private static partial void LogOnboardingChecklistFailed(ILogger logger, Exception ex, Guid userId);
}
