using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Observability;

namespace Orbit.Infrastructure.Tests.Memory;

public class ProcessMemoryMonitorTests
{
    [Fact]
    public void Observe_WarnsAtTheBudgetRepeatsAfterFiveMinutesAndReportsRecovery()
    {
        var logger = new CaptureLogger();
        var breakdowns = new List<TimeSpan>();
        var monitor = new ProcessMemoryMonitor(logger, TimeProvider.System, ProcessMemorySnapshot.Read, uptime =>
        {
            breakdowns.Add(uptime);
            return $"{{\"uptimeSeconds\":{uptime.TotalSeconds}}}";
        });
        var nowAtUtc = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var snapshot = Snapshot(ApiMemoryBudget.WarningBytes - 1);
        monitor.Observe(snapshot, nowAtUtc);
        logger.Logs.Should().BeEmpty();
        var high = Snapshot(ApiMemoryBudget.WarningBytes);
        monitor.Observe(high, nowAtUtc);
        monitor.Observe(high, nowAtUtc.AddSeconds(30));
        monitor.Observe(high, nowAtUtc.AddMinutes(5));
        logger.Logs.Should().HaveCount(4).And.OnlyContain(log => log.Level == LogLevel.Warning);
        logger.Logs[0].Message.Should().Contain("314572800").And.Contain("536870912").And.Contain("268435456");
        logger.Logs[1].Message.Should().Be("API memory breakdown {\"uptimeSeconds\":0}");
        logger.Logs[3].Message.Should().Be("API memory breakdown {\"uptimeSeconds\":300}");
        breakdowns.Should().Equal(TimeSpan.Zero, TimeSpan.FromMinutes(5));
        monitor.Observe(snapshot, nowAtUtc.AddMinutes(6));
        monitor.Observe(snapshot, nowAtUtc.AddMinutes(7));
        logger.Logs.Should().HaveCount(5);
        logger.Logs[4].Level.Should().Be(LogLevel.Information);
        monitor.Observe(high, nowAtUtc.AddMinutes(7));
        logger.Logs.Should().HaveCount(7);
    }

    [Fact]
    public void Observe_ReadsTheBreakdownAtMostOncePerWarningIntervalWhileTheMemoryStaysHigh()
    {
        var logger = new CaptureLogger();
        var reads = 0;
        var monitor = new ProcessMemoryMonitor(logger, TimeProvider.System, ProcessMemorySnapshot.Read, _ =>
        {
            reads++;
            return "{}";
        });
        var nowAtUtc = DateTimeOffset.UnixEpoch;
        var high = Snapshot(ApiMemoryBudget.WarningBytes);

        for (var sample = 0; sample < 40; sample++)
            monitor.Observe(high, nowAtUtc.AddSeconds(30 * sample));

        reads.Should().Be(4, "twenty minutes of samples every 30 seconds give one warning per five-minute interval");
        logger.Logs.Where(log => log.Message.StartsWith("API memory breakdown ", StringComparison.Ordinal))
            .Should().HaveCount(4).And.OnlyContain(log => log.Level == LogLevel.Warning);
    }

    [Fact]
    public void Observe_DoesNotWriteDisabledLogs()
    {
        var logger = new CaptureLogger(enabled: false);
        var reads = 0;
        using var monitor = new ProcessMemoryMonitor(logger, TimeProvider.System, ProcessMemorySnapshot.Read, _ =>
        {
            reads++;
            return "{}";
        });
        var nowAtUtc = DateTimeOffset.UnixEpoch;
        var high = Snapshot(ApiMemoryBudget.WarningBytes);

        monitor.Observe(high, nowAtUtc);
        monitor.Observe(Snapshot(1), nowAtUtc.AddSeconds(30));

        logger.Logs.Should().BeEmpty();
        reads.Should().Be(0, "a disabled warning must not pay for the smaps read");
    }

    [Fact]
    public void Observe_DecidesOnAnonymousPlusShmemMemoryAndIgnoresReclaimableFilePages()
    {
        var logger = new CaptureLogger();
        var monitor = new ProcessMemoryMonitor(logger, TimeProvider.System, ProcessMemorySnapshot.Read, _ => "{}");
        var nowAtUtc = DateTimeOffset.UnixEpoch;
        var half = ApiMemoryBudget.WarningBytes / 2;

        monitor.Observe(new ProcessMemorySnapshot(ApiMemoryBudget.ContainerBytes, half, half - 1, 100, 200, ApiMemoryBudget.HeapBytes), nowAtUtc);
        logger.Logs.Should().BeEmpty("file pages fill the working set, but the kernel reclaims them before it kills the container");

        monitor.Observe(new ProcessMemorySnapshot(ApiMemoryBudget.WarningBytes, half, ApiMemoryBudget.WarningBytes - half, 100, 200, ApiMemoryBudget.HeapBytes),
            nowAtUtc.AddSeconds(30));
        logger.Logs.Should().HaveCount(2);
        logger.Logs[1].Should().Be((LogLevel.Warning, "API memory breakdown {}"));
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            logger.Logs[0].Should().Be((LogLevel.Warning, string.Create(CultureInfo.InvariantCulture,
                $"API memory budget exceeded: anonymous plus shmem {ApiMemoryBudget.WarningBytes} bytes ({ApiMemoryBudget.WarningBytes * 100d / ApiMemoryBudget.ContainerBytes:F1}% of {ApiMemoryBudget.ContainerBytes}); anonymous {half} bytes; shmem {ApiMemoryBudget.WarningBytes - half} bytes; working set {ApiMemoryBudget.WarningBytes} bytes; managed 100 bytes; committed heap 200 bytes; heap limit {ApiMemoryBudget.HeapBytes} bytes")));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void ParseStatus_ReadsAnonymousAndShmemKilobytesFromTheKernelFormat()
    {
        string[] status = ["Name:\tdotnet", "VmRSS:\t  271360 kB", "RssAnon:\t   72120 kB", "RssFile:\t  152168 kB", "RssShmem:\t   47072 kB", "Threads:\t41"];

        ProcessMemorySnapshot.ParseStatus(status).Should().Be(new ProcessStatusMemory(72120L * 1024, 47072L * 1024, null));
    }

    [Theory]
    [InlineData("RssAnon", "RssShmem:\t0 kB")]
    [InlineData("RssShmem", "RssAnon:\t0 kB")]
    [InlineData("RssAnon", "RssAnon:\t12 MB", "RssShmem:\t0 kB")]
    [InlineData("RssAnon", "RssAnon:\t-12 kB", "RssShmem:\t0 kB")]
    [InlineData("RssShmem", "RssAnon:\t0 kB", "RssShmem:\t9223372036854775807 kB")]
    public void ParseStatus_NamesTheMissingOrMalformedField(string field, params string[] status)
    {
        ProcessMemorySnapshot.ParseStatus(status).Should().Be(ProcessStatusMemory.Unavailable(field));
    }

    [Fact]
    public void Read_CountsTheWorkingSetAsAnonymousMemoryWhenAStatusFieldIsUnavailable()
    {
        var snapshot = ProcessMemorySnapshot.Read(() => ["VmRSS:\t  271360 kB", "RssShmem:\t   47072 kB"]);

        snapshot.UnavailableStatusField.Should().Be("RssAnon");
        snapshot.AnonymousBytes.Should().Be(snapshot.WorkingSetBytes).And.BePositive();
        snapshot.ShmemBytes.Should().Be(0);
    }

    [Fact]
    public void Read_NamesTheStatusFileWhenTheKernelRefusesTheRead()
    {
        var snapshot = ProcessMemorySnapshot.Read(() => throw new IOException("The status read failed."));

        snapshot.UnavailableStatusField.Should().Be(ProcessMemorySnapshot.StatusPath);
        snapshot.AnonymousBytes.Should().Be(snapshot.WorkingSetBytes);
    }

    [Fact]
    public void Read_HasNoUnavailableFieldWithoutAStatusFile()
    {
        var snapshot = ProcessMemorySnapshot.Read(() => null);

        snapshot.UnavailableStatusField.Should().BeNull();
        snapshot.AnonymousBytes.Should().Be(snapshot.WorkingSetBytes);
        snapshot.ShmemBytes.Should().Be(0);
    }

    [Fact]
    public void Snapshot_ReadsTheCurrentProcessWithoutCollectingTheHeap()
    {
        var snapshot = ProcessMemorySnapshot.Read();
        snapshot.UnavailableStatusField.Should().BeNull();
        snapshot.WorkingSetBytes.Should().BePositive();
        snapshot.AnonymousBytes.Should().BePositive();
        snapshot.ShmemBytes.Should().BeGreaterThanOrEqualTo(0);
        snapshot.UnreclaimableBytes.Should().Be(snapshot.AnonymousBytes + snapshot.ShmemBytes);
        snapshot.ManagedBytes.Should().BePositive();
        snapshot.HeapLimitBytes.Should().BePositive();
        if (OperatingSystem.IsLinux())
            snapshot.UnreclaimableBytes.Should().BeLessThanOrEqualTo(snapshot.WorkingSetBytes);
    }

    private static ProcessMemorySnapshot Snapshot(long unreclaimableBytes) =>
        new(unreclaimableBytes, unreclaimableBytes, 0, 100, 200, ApiMemoryBudget.HeapBytes);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LogsStartupObservesEveryThirtySecondsAndStopsOnCancellation(bool loggingEnabled)
    {
        var logger = new CaptureLogger(loggingEnabled);
        var time = new PeriodicTestClock();
        var sampledAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var high = Snapshot(ApiMemoryBudget.WarningBytes);
        var snapshots = new ConcurrentQueue<ProcessMemorySnapshot>([high, Snapshot(1)]);
        var breakdowns = new ConcurrentQueue<TimeSpan>();
        using var monitor = new ProcessMemoryMonitor(logger, time, () =>
        {
            if (!snapshots.TryDequeue(out var snapshot))
                throw new InvalidOperationException("Memory sampling continued after the expected observations.");
            if (snapshots.IsEmpty)
                sampledAgain.TrySetResult();
            return snapshot;
        }, uptime =>
        {
            breakdowns.Enqueue(uptime);
            return $"{{\"uptimeSeconds\":{uptime.TotalSeconds}}}";
        });

        await monitor.StartAsync(CancellationToken.None);
        try
        {
            await time.TimerCreated.WaitAsync(TimeSpan.FromSeconds(10));
            snapshots.Should().HaveCount(1);
            time.DueTime.Should().Be(TimeSpan.FromSeconds(30));
            time.Period.Should().Be(TimeSpan.FromSeconds(30));
            if (loggingEnabled)
            {
                logger.Logs.Should().HaveCount(5);
                logger.Logs[0].Should().Be((LogLevel.Information,
                    $"API memory budget {ApiMemoryBudget.ContainerBytes} bytes; anonymous plus shmem warning {ApiMemoryBudget.WarningBytes} bytes; heap limit {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes} bytes; server GC {GCSettings.IsServerGC}"));
                logger.Logs[1].Should().Be((LogLevel.Information,
                    $"API GC configuration {JsonSerializer.Serialize(GC.GetConfigurationVariables())}"));
                logger.Logs[2].Should().Be((LogLevel.Information, "API memory breakdown at startup {\"uptimeSeconds\":0}"));
                logger.Logs[3].Level.Should().Be(LogLevel.Warning);
                logger.Logs[3].Message.Should().Contain("API memory budget exceeded");
                logger.Logs[4].Should().Be((LogLevel.Warning, "API memory breakdown {\"uptimeSeconds\":0}"));
                breakdowns.Should().Equal(TimeSpan.Zero, TimeSpan.Zero);
            }
            else
                breakdowns.Should().BeEmpty();

            time.Advance(TimeSpan.FromSeconds(29));
            snapshots.Should().HaveCount(1);
            logger.Logs.Should().HaveCount(loggingEnabled ? 5 : 0);

            time.Advance(TimeSpan.FromSeconds(1));
            await sampledAgain.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        monitor.ExecuteTask.Should().NotBeNull();
        monitor.ExecuteTask!.IsCompleted.Should().BeTrue();
        monitor.ExecuteTask.IsFaulted.Should().BeFalse();
        time.TimerDisposed.Should().BeTrue();
        snapshots.Should().BeEmpty();
        if (loggingEnabled)
        {
            logger.Logs.Should().HaveCount(6);
            logger.Logs[5].Should().Be((LogLevel.Information,
                $"API memory anonymous plus shmem recovered below budget: 1 bytes; warning {ApiMemoryBudget.WarningBytes} bytes"));
        }
        else
            logger.Logs.Should().BeEmpty();

        time.Advance(TimeSpan.FromSeconds(30));
        logger.Logs.Should().HaveCount(loggingEnabled ? 6 : 0);
    }

    [Theory]
    [InlineData("RssAnon", "VmRSS:\t  271360 kB", "RssFile:\t  152168 kB", "RssShmem:\t   47072 kB")]
    [InlineData("RssShmem", "VmRSS:\t  271360 kB", "RssAnon:\t   72120 kB", "RssFile:\t  152168 kB")]
    [InlineData("RssAnon", "RssAnon:\t   72 MB", "RssShmem:\t   47072 kB")]
    [InlineData("RssShmem", "RssAnon:\t   72120 kB", "RssShmem:\t   x kB")]
    public async Task ExecuteAsync_KeepsSamplingAndNamesTheFieldOnceWhenTheStatusLacksAMemoryField(
        string field, params string[] status)
    {
        var logger = new CaptureLogger();
        var time = new PeriodicTestClock();
        var samples = 0;
        var sampledTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampledThreeTimes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor = new ProcessMemoryMonitor(logger, time, () =>
        {
            var snapshot = ProcessMemorySnapshot.Read(() => status);
            var sample = Interlocked.Increment(ref samples);
            if (sample == 2)
                sampledTwice.TrySetResult();
            if (sample == 3)
                sampledThreeTimes.TrySetResult();
            return snapshot;
        });

        await monitor.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAny(time.TimerCreated, monitor.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(10));
            monitor.ExecuteTask!.IsFaulted.Should().BeFalse("a missing status field must not stop the API host: {0}",
                monitor.ExecuteTask.Exception?.InnerException);
            // PeriodicTimer holds one pending tick, so a second tick before the loop takes the first is lost: https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Threading/PeriodicTimer.cs
            time.Advance(TimeSpan.FromSeconds(30));
            await sampledTwice.Task.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(30));
            await sampledThreeTimes.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        monitor.ExecuteTask!.IsFaulted.Should().BeFalse();
        logger.Logs.Where(log => log.Message.Contains("is unavailable", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Should().Be((LogLevel.Warning,
                $"API memory status field {field} is unavailable in /proc/self/status; the monitor decides on the working set"));
    }

    private sealed class PeriodicTestClock : TimeProvider
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset _nowAtUtc = DateTimeOffset.UnixEpoch;
        private DateTimeOffset _nextTickAtUtc;
        private TimerCallback? _callback;
        private object? _state;

        internal Task TimerCreated => _timerCreated.Task;
        internal TimeSpan DueTime { get; private set; }
        internal TimeSpan Period { get; private set; }
        internal bool TimerDisposed { get; private set; }

        public override DateTimeOffset GetUtcNow() => _nowAtUtc;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            Period = period;
            _nextTickAtUtc = _nowAtUtc + dueTime;
            var timer = Substitute.For<ITimer>();
            timer.When(value => value.Dispose()).Do(_ => TimerDisposed = true);
            _timerCreated.TrySetResult();
            return timer;
        }

        internal void Advance(TimeSpan elapsed)
        {
            _nowAtUtc += elapsed;
            while (!TimerDisposed && _callback is not null && _nextTickAtUtc <= _nowAtUtc)
            {
                _nextTickAtUtc += Period;
                _callback(_state);
            }
        }
    }

    private sealed class CaptureLogger(bool enabled = true) : ILogger<ProcessMemoryMonitor>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _logs = new();
        internal (LogLevel Level, string Message)[] Logs => _logs.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => enabled;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _logs.Enqueue((logLevel, formatter(state, exception)));
    }
}
