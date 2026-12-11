using Orbit.Domain.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Domain.Entities;

/// <summary>
/// Pure validation and normalization guards for <see cref="Habit"/> invariants.
/// Each method returns the matching <see cref="DomainErrors"/> entry on violation (or null when valid),
/// exactly as the factory and update paths expect; <see cref="NormalizeEmoji"/> trims and collapses
/// blank emoji to null.
/// </summary>
internal static class HabitInvariants
{
    public static AppError? ValidateScheduleOptions(
        HabitSchedule schedule, bool isBadHabit,
        FrequencyUnit? frequencyUnit, int? frequencyQuantity,
        IReadOnlyList<System.DayOfWeek>? days,
        int? intervalWeeks,
        IReadOnlyList<int>? monthDays = null)
    {
        if (!HasCompatibleFrequency(schedule, frequencyUnit))
            return DomainErrors.RecurrenceScheduleUnsatisfiable;

        if (schedule == HabitSchedule.General && (frequencyUnit is not null || frequencyQuantity is not null))
            return DomainErrors.GeneralHabitHasFrequency;

        if (schedule == HabitSchedule.General && isBadHabit)
            return DomainErrors.GeneralHabitIsBadHabit;

        if (frequencyUnit is not null && frequencyQuantity is null)
            return DomainErrors.FrequencyQuantityInvalid;

        if (frequencyQuantity is not null && frequencyQuantity <= 0)
            return DomainErrors.FrequencyQuantityInvalid;

        if (intervalWeeks is < 1 or > DomainConstants.MaxIntervalWeeks)
            return DomainErrors.IntervalWeeksInvalid;

        if (schedule == HabitSchedule.Flexible && frequencyUnit is null)
            return DomainErrors.FlexibleNeedsFrequencyUnit;

        if (schedule == HabitSchedule.Flexible && days?.Count > 0)
            return DomainErrors.FlexibleHasDays;

        if (schedule != HabitSchedule.Flexible && days?.Count > 0 && (frequencyQuantity != 1 || frequencyUnit != Enums.FrequencyUnit.Day))
            return DomainErrors.DaysRequireQuantityOne;

        return ValidateMonthDays(schedule, frequencyUnit, days, intervalWeeks, monthDays);
    }

    private static AppError? ValidateMonthDays(
        HabitSchedule schedule, FrequencyUnit? frequencyUnit,
        IReadOnlyList<System.DayOfWeek>? days, int? intervalWeeks,
        IReadOnlyList<int>? monthDays)
    {
        if (monthDays is not { Count: > 0 })
            return null;

        if (!MonthDaySchedule.IsValid(monthDays))
            return DomainErrors.MonthDaysInvalid;

        if (schedule != HabitSchedule.Recurring || frequencyUnit != Enums.FrequencyUnit.Month
            || days?.Count > 0 || intervalWeeks > 1)
            return DomainErrors.MonthDaysRequireMonth;

        return null;
    }

    private static bool HasCompatibleFrequency(HabitSchedule schedule, FrequencyUnit? frequencyUnit) => schedule switch
    {
        HabitSchedule.OneTime => frequencyUnit is null,
        HabitSchedule.Recurring => frequencyUnit is not null,
        HabitSchedule.Flexible or HabitSchedule.General => true,
        _ => false
    };

    public static AppError? ValidateStartDate(DateOnly? startDate, bool isGeneral,
        FrequencyUnit? frequencyUnit, DateOnly? endDate)
    {
        if (!startDate.HasValue)
            return null;
        if (startDate == DateOnly.MinValue)
            return DomainErrors.InvalidStartDate;
        if (isGeneral)
            return DomainErrors.GeneralHabitHasStartDate;
        if (frequencyUnit is null)
            return DomainErrors.OneTimeTaskHasStartDate;
        return endDate < startDate ? DomainErrors.EndDateBeforeStartDate : null;
    }

    public static AppError? ValidateDateOptions(
        TimeOnly? dueTime, TimeOnly? dueEndTime,
        DateOnly? endDate, FrequencyUnit? frequencyUnit,
        bool isGeneral, DateOnly dueDate, DateTime? createdAtUtc = null)
    {
        if (createdAtUtc is { } value && (value.Kind != DateTimeKind.Utc || value > DateTime.UtcNow))
            return DomainErrors.InvalidCreatedAtUtc;

        if (dueEndTime.HasValue && dueTime.HasValue && dueEndTime.Value <= dueTime.Value)
            return DomainErrors.EndTimeBeforeStartTime;

        if (endDate.HasValue && frequencyUnit is null)
            return isGeneral ? DomainErrors.GeneralHabitHasEndDate : DomainErrors.OneTimeTaskHasEndDate;

        if (endDate.HasValue && endDate.Value < dueDate)
            return DomainErrors.EndDateBeforeStartDate;

        return null;
    }

    public static AppError? ValidateScheduledReminders(
        IReadOnlyList<ScheduledReminderTime>? scheduledReminders)
    {
        if (scheduledReminders is null)
            return null;

        if (scheduledReminders.Count > DomainConstants.MaxScheduledReminders)
            return DomainErrors.MaxScheduledReminders.Format(DomainConstants.MaxScheduledReminders);

        if (scheduledReminders.Any(reminder => !Enum.IsDefined(reminder.When)))
            return DomainErrors.InvalidScheduledReminderWhen;

        var hasDuplicates = scheduledReminders
            .GroupBy(sr => (sr.When, sr.Time))
            .Any(g => g.Count() > 1);

        if (hasDuplicates)
            return DomainErrors.DuplicateScheduledReminders;

        return null;
    }

    public static AppError? ValidateReminderTimes(IReadOnlyList<int>? reminderTimes)
    {
        if (reminderTimes is null)
            return null;

        if (reminderTimes.Count > DomainConstants.MaxReminderTimes)
            return DomainErrors.MaxReminderTimes.Format(DomainConstants.MaxReminderTimes);

        if (reminderTimes.Any(minutes => minutes is < 0 or > DomainConstants.MaxReminderMinutesBefore))
            return DomainErrors.ReminderTimeOutOfRange.Format(DomainConstants.MaxReminderMinutesBefore);

        if (reminderTimes.Distinct().Count() != reminderTimes.Count)
            return DomainErrors.DuplicateReminderTimes;

        return null;
    }

    public static AppError? ValidateRelativeReminders(IReadOnlyList<RelativeReminderTime>? reminders)
    {
        if (reminders is null)
            return null;

        if (reminders.Count > DomainConstants.MaxRelativeReminders || reminders.Count != reminders.Distinct().Count())
            return DomainErrors.InvalidRelativeReminders;

        if (reminders.Any(r => (r.MinutesBefore.HasValue == r.When.HasValue)
            || (r.When.HasValue != r.Time.HasValue)
            || (r.MinutesBefore.HasValue && r.MinutesBefore.Value is < -1439 or > DomainConstants.MaxReminderMinutesBefore)
            || (r.When.HasValue && !Enum.IsDefined(r.When.Value))))
            return DomainErrors.InvalidRelativeReminders;

        return null;
    }

    public static AppError? ValidateEmoji(string? emoji)
    {
        if (emoji is null)
            return null;

        if (emoji.Trim().Length > DomainConstants.MaxHabitEmojiLength)
            return DomainErrors.EmojiTooLong.Format(DomainConstants.MaxHabitEmojiLength);

        return null;
    }

    public static string? NormalizeEmoji(string? emoji)
    {
        var normalized = emoji?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }
}
