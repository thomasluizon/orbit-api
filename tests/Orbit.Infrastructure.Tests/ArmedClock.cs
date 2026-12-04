using Microsoft.Extensions.Time.Testing;

namespace Orbit.Infrastructure.Tests;

internal sealed class ArmedClock : FakeTimeProvider
{
    private static readonly TimeSpan ArmGuard = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private readonly Dictionary<TimeSpan, int> _armed = [];
    private readonly List<(TimeSpan Due, int Count, TaskCompletionSource Done)> _waiters = [];

    internal int ArmedCount(TimeSpan due)
    {
        lock (_gate) return _armed.GetValueOrDefault(due);
    }

    internal Task WhenArmed(TimeSpan due, int count = 1)
    {
        lock (_gate)
        {
            if (_armed.GetValueOrDefault(due) >= count) return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((due, count, done));
            return done.Task.WaitAsync(ArmGuard);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_gate)
        {
            _armed[dueTime] = _armed.GetValueOrDefault(dueTime) + 1;
            foreach (var waiter in _waiters.Where(w => _armed.GetValueOrDefault(w.Due) >= w.Count))
                waiter.Done.TrySetResult();
        }
        return timer;
    }
}
