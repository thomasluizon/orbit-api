using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Habits.Commands;

internal static class BulkHabitSubtree
{
    private const string DefaultTagColor = "#7c3aed";
    private static readonly BulkHabitItemValidator RootValidator = new(isRoot: true);
    private static readonly BulkHabitItemValidator ChildValidator = new(isRoot: false);

    internal static Result CheckLimits(IReadOnlyList<BulkHabitItem> roots, int maxDepth = int.MaxValue)
    {
        if (roots.Count > AppConstants.MaxBulkOperationSize)
            return Result.Failure(ErrorCopy.English(ValidationErrorCodes.BulkCreateLimit), ValidationErrorCodes.BulkCreateLimit);
        var pending = new Stack<(BulkHabitItem Item, int Depth)>(roots.Select(root => (root, 0)));
        var count = 0;
        while (pending.TryPop(out var next))
        {
            count++;
            if (next.Depth >= maxDepth)
                return Result.Failure(ErrorMessages.MaxDepthReached.Format(maxDepth));
            var children = next.Item.SubHabits ?? [];
            if (children.Count > AppConstants.MaxSubHabits)
                return Result.Failure(ErrorCopy.English(ValidationErrorCodes.SubHabitLimit), ValidationErrorCodes.SubHabitLimit);
            if (count + pending.Count + children.Count > AppConstants.MaxBulkOperationSize)
                return Result.Failure(ErrorCopy.English(ValidationErrorCodes.BulkCreateLimit), ValidationErrorCodes.BulkCreateLimit);
            foreach (var child in children)
                pending.Push((child, next.Depth + 1));
        }
        return Result.Success();
    }

    internal sealed record Node(Habit Habit, IReadOnlyList<Tag> Tags);

    internal static Result<IReadOnlyList<Node>> Build(
        Guid userId, BulkHabitItem root, DateOnly today, int rootPosition, int maxDepth,
        CancellationToken ct, out string? field)
    {
        field = null;
        var limits = CheckLimits([root], maxDepth);
        if (limits.IsFailure)
        {
            field = "SubHabits";
            return limits.PropagateError<IReadOnlyList<Node>>();
        }
        var nodes = new List<Node>();
        var pending = new Stack<(BulkHabitItem Item, Habit? Parent, int Position, int Depth)>();
        pending.Push((root, null, rootPosition, 0));
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            if (next.Depth >= maxDepth)
            {
                field = "SubHabits";
                return Result.Failure<IReadOnlyList<Node>>(ErrorMessages.MaxDepthReached.Format(maxDepth));
            }

            var habit = BuildHabit(userId, next.Item, next.Parent, today, next.Position);
            if (habit.IsFailure)
            {
                field = next.Parent is null ? DetermineField(habit.ErrorCode, habit.Error) : "SubHabits";
                return Failure(habit, next.Item, next.Parent);
            }

            var validation = (next.Parent is null ? RootValidator : ChildValidator).Validate(next.Item);
            if (!validation.IsValid)
            {
                field = next.Parent is null ? validation.Errors[0].PropertyName : "SubHabits";
                return Failure(Result.Failure(validation.ToString(), validation.Errors[0].ErrorCode), next.Item, next.Parent);
            }

            var tags = new List<Tag>();
            foreach (var name in next.Item.Tags ?? [])
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var tag = Tag.Create(userId, name, DefaultTagColor);
                if (tag.IsFailure)
                {
                    field = next.Parent is null ? "Tags" : "SubHabits";
                    return Failure(tag, next.Item, next.Parent);
                }
                tags.Add(tag.Value);
            }

            nodes.Add(new(habit.Value, tags));
            var children = next.Item.SubHabits ?? [];
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push((children[i], habit.Value, i, next.Depth + 1));
        }

        return Result.Success<IReadOnlyList<Node>>(nodes);
    }

    private static Result<IReadOnlyList<Node>> Failure(Result failure, BulkHabitItem item, Habit? parent) =>
        new(default, false, parent is null ? failure.Error : $"Sub-habit '{item.Title}' failed: {failure.Error}",
            failure.ErrorCode, failure.ErrorArgs);

    private static Result<Habit> BuildHabit(
        Guid userId, BulkHabitItem item, Habit? parent, DateOnly today, int position)
    {
        var inheritsCadence = !HasExplicitCadence(item) && item.InheritParentFrequency;
        var frequencyUnit = item.FrequencyUnit ?? (item.InheritParentFrequency ? parent?.FrequencyUnit : null);
        var frequencyQuantity = item.FrequencyQuantity ?? (item.InheritParentFrequency ? parent?.FrequencyQuantity : null);
        var days = item.Days;
        if (days is null && frequencyUnit == FrequencyUnit.Day && frequencyQuantity == 1)
            days = item.InheritParentFrequency ? parent?.Days.ToList() : null;

        var schedule = LegacyHabitSchedule.Resolve(parent is null ? item.IsGeneral : parent.Schedule == HabitSchedule.General, item.IsFlexible, frequencyUnit, frequencyQuantity, item.IsBadHabit, days, item.IntervalWeeks);
        if (schedule.IsFailure)
            return schedule.PropagateError<Habit>();

        var (startDate, dueDate) = parent is null
            ? OneTimeStartDate.Stored(schedule.Value, item.StartDate, item.DueDate)
            : (item.StartDate, item.DueDate);

        return Habit.Create(new HabitCreateParams(schedule.Value,
            userId, item.Title, frequencyUnit, frequencyQuantity,
            startDate ?? dueDate ?? parent?.NextDueDate ?? today, item.Description,
            Emoji: item.Emoji,
            Days: days,
            IsBadHabit: item.IsBadHabit,
            SlipAlertEnabled: item.SlipAlertEnabled,
            StartDate: startDate,
            DueTime: item.DueTime,
            DueEndTime: item.DueEndTime,
            ReminderEnabled: item.ReminderEnabled,
            ReminderTimes: item.ReminderTimes,
            ScheduledReminders: item.ScheduledReminders,
            RelativeReminders: item.RelativeReminders,
            RepeatReminder: item.RepeatReminder,
            EndDate: item.EndDate,
            ChecklistItems: item.ChecklistItems,
            ParentHabitId: parent?.Id,
            Position: position,
            GoogleEventId: item.GoogleEventId,
            IntervalWeeks: item.IntervalWeeks ?? (inheritsCadence ? parent?.IntervalWeeks : null),
            MonthDays: ResolveMonthDays(item, parent, inheritsCadence)));
    }

    private static IReadOnlyList<int>? ResolveMonthDays(BulkHabitItem item, Habit? parent, bool inheritsCadence) =>
        item.MonthDays ?? (inheritsCadence && parent?.MonthDays is { Count: > 0 } inherited ? inherited : null);

    private static bool HasExplicitCadence(BulkHabitItem item) =>
        item.FrequencyUnit is not null || item.FrequencyQuantity is not null
        || item.IntervalWeeks is not null || item.Days is not null || item.MonthDays is not null;

    private static string? DetermineField(string? code, string error)
    {
        if (code == DomainErrors.FrequencyQuantityInvalid.Code)
            return nameof(BulkHabitItem.FrequencyQuantity);
        if (code == DomainErrors.IntervalWeeksInvalid.Code)
            return nameof(BulkHabitItem.IntervalWeeks);
        if (code == DomainErrors.MonthDaysInvalid.Code || code == DomainErrors.MonthDaysRequireMonth.Code)
            return nameof(BulkHabitItem.MonthDays);
        if (code == DomainErrors.EndDateBeforeStartDate.Code || code == DomainErrors.OneTimeTaskHasEndDate.Code)
            return nameof(BulkHabitItem.EndDate);
        if (code == DomainErrors.EndTimeBeforeStartTime.Code)
            return nameof(BulkHabitItem.DueEndTime);
        if (code == DomainErrors.BadHabitNegatedName.Code)
            return nameof(BulkHabitItem.IsBadHabit);
        if (error.Contains("title", StringComparison.OrdinalIgnoreCase))
            return "Title";
        if (error.Contains("frequency", StringComparison.OrdinalIgnoreCase))
            return "FrequencyUnit";
        if (error.Contains("days", StringComparison.OrdinalIgnoreCase))
            return "Days";
        return null;
    }
}
