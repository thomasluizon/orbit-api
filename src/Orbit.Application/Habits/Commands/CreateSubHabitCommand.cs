using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record CreateSubHabitCommand(
    Guid UserId,
    Guid ParentHabitId,
    string Title,
    string? Description,
    FrequencyUnit? FrequencyUnit = null,
    int? FrequencyQuantity = null,
    bool IsBadHabit = false,
    DateOnly? DueDate = null,
    HabitCommandOptions? Options = null,
    IReadOnlyList<Guid>? TagIds = null,
    string? Emoji = null,
    bool InheritParentFrequency = false,
    int? IntervalWeeks = null,
    DateOnly? StartDate = null,
    IReadOnlyList<int>? MonthDays = null) : IRequest<Result<Guid>>;

public class CreateSubHabitCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<Tag> tagRepository,
    IUserDateService userDateService,
    IUnitOfWork unitOfWork,
    IAppConfigService appConfigService,
    IPayGateService payGate,
    IMemoryCache cache) : IRequestHandler<CreateSubHabitCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateSubHabitCommand request, CancellationToken cancellationToken)
    {
        var parent = await habitRepository.FindOneTrackedAsync(
            h => h.Id == request.ParentHabitId && h.UserId == request.UserId,
            cancellationToken: cancellationToken);

        if (parent is null)
            return Result.Failure<Guid>(ErrorMessages.ParentHabitNotFound);

        var maxDepth = await appConfigService.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, cancellationToken);
        var depth = await GetDepthAsync(parent, habitRepository, cancellationToken);
        if (depth >= maxDepth - 1)
            return Result.Failure<Guid>(ErrorMessages.MaxDepthReached.Format(maxDepth));

        var userToday = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var siblings = await habitRepository.FindAsync(
            h => h.UserId == request.UserId && h.ParentHabitId == request.ParentHabitId && !h.IsDeleted,
            cancellationToken);
        var nextPosition = siblings.Count == 0
            ? 0
            : siblings.Max(h => h.Position ?? -1) + 1;

        var childResult = BuildHabit(request, parent, userToday, nextPosition);

        if (childResult.IsFailure)
            return childResult.PropagateError<Guid>();

        var child = childResult.Value;

        var gate = await HabitCreationGates.CheckAsync(child, payGate, cancellationToken);
        if (gate.IsFailure)
            return gate.PropagateError<Guid>();

        if (request.TagIds is { Count: > 0 })
        {
            var tags = await tagRepository.FindTrackedAsync(
                t => request.TagIds.Contains(t.Id) && t.UserId == request.UserId,
                cancellationToken);

            var tagsResolved = OwnershipValidation.AllResolved(request.TagIds, tags, t => t.Id, ErrorMessages.TagNotFound);
            if (tagsResolved.IsFailure)
                return tagsResolved.PropagateError<Guid>();

            foreach (var tag in tags)
                child.AddTag(tag);
        }

        await habitRepository.AddAsync(child, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, userToday);

        return Result.Success(childResult.Value.Id);
    }

    internal static async Task<Result> CheckArgumentsAsync(CreateSubHabitCommand request,
        IGenericRepository<Habit> repository, IUserDateService dates, IAppConfigService config, CancellationToken ct)
    {
        var parents = await repository.FindAsync(h => h.Id == request.ParentHabitId && h.UserId == request.UserId, ct);
        var parent = parents.FirstOrDefault();
        if (parent is null)
            return Result.Failure(ErrorMessages.ParentHabitNotFound);
        var maxDepth = await config.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, ct);
        if (await GetDepthAsync(parent, repository, ct) >= maxDepth - 1)
            return Result.Failure(ErrorMessages.MaxDepthReached.Format(maxDepth));
        var today = await dates.GetUserTodayAsync(request.UserId, ct);
        return BuildHabit(request, parent, today, 0);
    }

    private static Result<Habit> BuildHabit(CreateSubHabitCommand request, Habit parent, DateOnly userToday, int position)
    {
        var opts = request.Options ?? new HabitCommandOptions();

        var frequencyUnit = request.FrequencyUnit;
        var frequencyQuantity = request.FrequencyQuantity;
        var intervalWeeks = request.IntervalWeeks;
        var days = opts.Days;
        var monthDays = request.MonthDays;
        var hasExplicitCadence = frequencyUnit is not null
            || frequencyQuantity is not null
            || intervalWeeks is not null
            || days is { Count: > 0 }
            || monthDays is not null;
        if (request.InheritParentFrequency)
        {
            frequencyUnit ??= parent.FrequencyUnit;
            frequencyQuantity ??= parent.FrequencyQuantity;
            if (days is null && frequencyUnit == FrequencyUnit.Day && frequencyQuantity == 1)
                days = parent.Days.ToList();
            if (!hasExplicitCadence)
            {
                intervalWeeks = parent.IntervalWeeks;
                monthDays = parent.MonthDays;
            }
        }

        var schedule = LegacyHabitSchedule.Resolve(parent.Schedule == HabitSchedule.General, opts.IsFlexible, frequencyUnit, frequencyQuantity, request.IsBadHabit, days, intervalWeeks);
        if (schedule.IsFailure)
            return schedule.PropagateError<Habit>();

        var (startDate, dueDate) = OneTimeStartDate.Stored(schedule.Value, request.StartDate, request.DueDate);
        var childDueDate = startDate ?? dueDate ?? (parent.NextDueDate > userToday ? parent.NextDueDate : userToday);

        return Habit.Create(new HabitCreateParams(schedule.Value,
            request.UserId,
            request.Title,
            frequencyUnit,
            frequencyQuantity,
            childDueDate,
            request.Description,
            Emoji: request.Emoji,
            Days: days,
            IsBadHabit: request.IsBadHabit,
            DueTime: opts.DueTime,
            DueEndTime: opts.DueEndTime,
            ParentHabitId: parent.Id,
            ReminderEnabled: opts.ReminderEnabled,
            ReminderTimes: opts.ReminderTimes,
            SlipAlertEnabled: opts.SlipAlertEnabled,
            ChecklistItems: opts.ChecklistItems,
            EndDate: opts.EndDate,
            ScheduledReminders: opts.ScheduledReminders,
            RelativeReminders: opts.RelativeReminders,
            RepeatReminder: opts.RepeatReminder,
            Position: position,
            IntervalWeeks: intervalWeeks,
            StartDate: startDate,
            MonthDays: monthDays));

    }

    private static async Task<int> GetDepthAsync(Habit habit, IGenericRepository<Habit> repo, CancellationToken ct)
    {
        if (habit.ParentHabitId is null) return 0;

        var allHabits = await repo.FindAsync(h => h.UserId == habit.UserId, ct);
        var habitDict = allHabits.ToDictionary(h => h.Id);

        var depth = 0;
        var currentId = habit.ParentHabitId;
        while (currentId is not null && habitDict.TryGetValue(currentId.Value, out var parent))
        {
            depth++;
            currentId = parent.ParentHabitId;
        }
        return depth;
    }

}
