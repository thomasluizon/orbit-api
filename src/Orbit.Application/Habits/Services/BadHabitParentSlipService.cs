using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

internal static class BadHabitParentSlipService
{
    public static async Task<Result> RemoveIfIncompleteAsync(
        Habit child, DateOnly date, IGenericRepository<Habit> habits, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { child.Id };
        while (await LoadParentAsync(child, date, habits, cancellationToken) is { } parent && visited.Add(parent.Id))
        {
            if (await AllChildrenSlippedAsync(parent, date, habits, cancellationToken))
                break;
            var slips = parent.Logs.Where(log => IsSlipOnDate(log, date)).ToArray();
            foreach (var slip in slips)
            {
                var unlogged = parent.Unlog(date, slip.Id);
                if (unlogged.IsFailure)
                    return unlogged;
            }
            child = parent;
        }
        return Result.Success();
    }

    private static async Task<Habit?> LoadParentAsync(
        Habit child, DateOnly date, IGenericRepository<Habit> habits, CancellationToken cancellationToken)
    {
        if (!child.IsBadHabit || child.ParentHabitId is null)
            return null;

        return await habits.FindOneTrackedAsync(
            habit => habit.Id == child.ParentHabitId && habit.UserId == child.UserId
                && habit.IsBadHabit && !habit.IsDeleted,
            query => query.Include(habit => habit.Logs.Where(log => log.Date == date)),
            cancellationToken);
    }

    private static async Task<bool> AllChildrenSlippedAsync(
        Habit parent, DateOnly date, IGenericRepository<Habit> habits, CancellationToken cancellationToken)
    {
        var children = await habits.FindTrackedAsync(
            habit => habit.ParentHabitId == parent.Id && habit.UserId == parent.UserId
                && habit.IsBadHabit && !habit.IsDeleted,
            query => query.Include(habit => habit.Logs.Where(log => log.Date == date)),
            cancellationToken);
        return children.Count > 0 && children.All(child => child.Logs.Any(log => IsSlipOnDate(log, date)));
    }

    private static bool IsSlipOnDate(HabitLog log, DateOnly date) =>
        log.Date == date && log.IsSlip && log.Value > 0 && !log.IsDeleted;
}
