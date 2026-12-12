using System.Text.Json.Serialization;
using Orbit.Domain.Enums;

namespace Orbit.Domain.Models;

public sealed record ProactiveFacts(
    ProactiveTrigger Trigger,
    IReadOnlyList<string> HabitTitles,
    int? HabitCount = null,
    int? CurrentStreak = null,
    bool HasEstablishedStreak = false,
    Guid? GoalId = null,
    string? GoalTitle = null,
    string? TrackingStatus = null,
    int? TimedEventCount = null,
    int? TimedMinutes = null,
    DateOnly? PeriodFrom = null,
    DateOnly? PeriodTo = null,
    int? TotalCompletions = null,
    int? TotalScheduled = null,
    int? BadHabitSlips = null,
    bool? HadScheduledHabitsYesterday = null,
    bool? HadPositiveLogsYesterday = null,
    bool? HadRecentActivity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreviousCompletions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HabitWeek>? WeekHabits = null);

/// <summary>One habit or parent group of the reviewed week; entry i describes HabitTitles[i].</summary>
public sealed record HabitWeek(int Done, int Scheduled, int PreviousDone);

public sealed record ProactiveMessage(string Text, string ActionLabel, string ActionPrompt);
