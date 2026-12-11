using Orbit.Domain.Enums;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// A one-time task has a due date and no recurrence anchor. An external caller that sends a start date for such a task
/// means its due date. A start date that differs from an explicit due date stays apart, so the validator names both fields.
/// </summary>
internal static class OneTimeStartDate
{
    public static (DateOnly? StartDate, DateOnly? DueDate) Fold(DateOnly? startDate, DateOnly? dueDate) =>
        startDate is { } start && start != DateOnly.MinValue && (dueDate is null || dueDate == start)
            ? (null, start)
            : (startDate, dueDate);

    /// <summary>
    /// Applies <see cref="Fold"/> to a top-level habit once its schedule is resolved. A recurring, flexible or general
    /// habit keeps its start date as sent, so the recurrence anchor meaning and the domain guards stay as they are.
    /// </summary>
    public static (DateOnly? StartDate, DateOnly? DueDate) Stored(HabitSchedule schedule, DateOnly? startDate, DateOnly? dueDate) =>
        schedule == HabitSchedule.OneTime ? Fold(startDate, dueDate) : (startDate, dueDate);
}
