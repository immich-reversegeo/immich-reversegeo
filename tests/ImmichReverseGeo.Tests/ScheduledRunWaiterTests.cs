using System.Threading.Channels;
using Cronos;
using ImmichReverseGeo.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using ImmichReverseGeo.Web.Services;

namespace ImmichReverseGeo.Tests;

[TestClass]
public class ScheduledRunWaiterTests
{
    [TestMethod]
    public async Task ScheduleEdit_InvalidatesPendingDeadlineBeforeItCanRun()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var schedule = new ScheduleConfig { Cron = "0 * * * *", Enabled = true };
        var wait = ScheduledRunWaiter.WaitForReplanAsync(
            clock.GetUtcNow().AddHours(1), schedule.Cron,
            () => Task.FromResult<ScheduleConfig?>(schedule), clock, CancellationToken.None);
        var timer = await clock.NextTimerAsync();
        Assert.AreEqual(TimeSpan.FromMinutes(1), timer.DueTime);
        schedule.Enabled = false;
        clock.Advance(timer.DueTime);
        timer.Fire();

        var replan = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(replan.Replan);
        Assert.IsNull(replan.ObservedDeadlineUtc);
        Assert.IsFalse(clock.HasPendingTimer);
    }

    [TestMethod]
    [DataRow(true, "0 2 * * 1", true)]
    [DataRow(true, "15 2 * * 1", false)]
    [DataRow(false, "0 2 * * 1", false)]
    public async Task ScheduleChangedAtDeadline_AdmitsOnlyWhenTheUpdatedScheduleIncludesIt(
        bool enabled, string updatedCron, bool expectedAdmission)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 5, 1, 59, 30, TimeSpan.Zero));
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new ConfigService(NullLogger<ConfigService>.Instance, root.FullName);
            const string originalCron = "0 2 * * *";
            await service.SaveConfigAsync(new AppConfig
            {
                Schedule = new ScheduleConfig { Cron = originalCron, Enabled = true }
            });
            var deadline = clock.GetUtcNow().AddSeconds(30);
            var wait = ScheduledRunWaiter.WaitForReplanAsync(deadline, originalCron,
                async () => (await service.GetConfigAsync()).Schedule, clock, CancellationToken.None);
            var timer = await clock.NextTimerAsync();
            Assert.AreEqual(TimeSpan.FromSeconds(30), timer.DueTime);
            await service.UpdateConfigAsync(config =>
            {
                config.Schedule.Enabled = enabled;
                config.Schedule.Cron = updatedCron;
            });
            clock.Advance(timer.DueTime);
            timer.Fire();

            Assert.IsFalse((await wait.WaitAsync(TimeSpan.FromSeconds(5))).Replan);
            var admitted = await service.TryAdmitScheduledRunAsync(deadline.UtcDateTime, () => true);
            Assert.AreEqual(expectedAdmission, admitted);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task PollReplan_CrossingSharedMondayDeadlineStillSelectsIt()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 5, 1, 58, 50, TimeSpan.Zero));
        const string originalCron = "0 2 * * *";
        const string updatedCron = "0 2 * * 1";
        var deadline = SettingsValidation.NextRun(originalCron, clock.GetUtcNow().UtcDateTime)!.Value;
        var wait = ScheduledRunWaiter.WaitForReplanAsync(deadline, originalCron,
            () => Task.FromResult<ScheduleConfig?>(new() { Cron = updatedCron, Enabled = true }),
            clock, CancellationToken.None);
        var poll = await clock.NextTimerAsync();
        clock.Advance(poll.DueTime);
        poll.Fire();
        var replan = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(replan.Replan);
        Assert.AreEqual(deadline, replan.ObservedDeadlineUtc);

        clock.Advance(TimeSpan.FromSeconds(11)); // The next settings read crosses the deadline.
        Assert.IsTrue(clock.GetUtcNow().UtcDateTime > deadline);
        var replanned = ScheduledRunWaiter.NextDeadline(updatedCron, clock.GetUtcNow().UtcDateTime, replan.ObservedDeadlineUtc);
        Assert.AreEqual(deadline, replanned);
        var due = await ScheduledRunWaiter.WaitForReplanAsync(
            replanned!.Value, updatedCron,
            () => throw new AssertFailedException("No poll is needed for an already due deadline."),
            clock, CancellationToken.None);
        Assert.IsFalse(due.Replan);
    }

    [TestMethod]
    [DataRow("0 3 * * *")]
    [DataRow("0 2 * * *")]
    public async Task PollReplan_SecondSaveCannotScheduleAnElapsedDeadline(string originalCron)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 5, 1, 58, 50, TimeSpan.Zero));
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new ConfigService(NullLogger<ConfigService>.Instance, root.FullName);
            await service.SaveConfigAsync(new AppConfig
            {
                Schedule = new ScheduleConfig { Cron = originalCron, Enabled = true }
            });
            var deadline = SettingsValidation.NextRun(originalCron, clock.GetUtcNow().UtcDateTime)!.Value;
            var wait = ScheduledRunWaiter.WaitForReplanAsync(deadline, originalCron,
                async () => (await service.GetConfigAsync()).Schedule, clock, CancellationToken.None);
            var poll = await clock.NextTimerAsync();
            await service.UpdateConfigAsync(config => config.Schedule.Cron = "0 4 * * *");
            clock.Advance(poll.DueTime);
            poll.Fire();
            var replan = await wait.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(replan.Replan);
            Assert.AreEqual(new DateTime(2026, 1, 5, 4, 0, 0, DateTimeKind.Utc), replan.ObservedDeadlineUtc);

            clock.Advance(TimeSpan.FromSeconds(11));
            await service.UpdateConfigAsync(config => config.Schedule.Cron = "0 2 * * *");
            var latest = (await service.GetConfigAsync()).Schedule;
            var replanned = ScheduledRunWaiter.NextDeadline(latest.Cron, clock.GetUtcNow().UtcDateTime, replan.ObservedDeadlineUtc);

            Assert.AreEqual(new DateTime(2026, 1, 6, 2, 0, 0, DateTimeKind.Utc), replanned);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task AnnualCron_WaitsUntilNextOccurrenceWithoutOversizedTimers()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var next = CronExpression.Parse("0 0 1 1 *")
            .GetNextOccurrence(clock.GetUtcNow().UtcDateTime, TimeZoneInfo.Utc)
            ?? throw new InvalidOperationException("Annual cron must have a next occurrence.");
        var deadline = new DateTimeOffset(next);
        var wait = ScheduledRunWaiter.WaitUntilAsync(deadline, clock, CancellationToken.None);

        while (clock.GetUtcNow() < deadline)
        {
            Assert.IsFalse(wait.IsCompleted, "Processing must not start before the annual deadline.");
            var timer = await clock.NextTimerAsync();
            Assert.IsTrue(timer.DueTime > TimeSpan.Zero && timer.DueTime <= TimeSpan.FromDays(1));
            clock.Advance(timer.DueTime);
            timer.Fire();
        }

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(deadline, clock.GetUtcNow());
    }

    [TestMethod]
    public async Task FinalInterval_WaitsOnlyUntilTheDeadline()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var deadline = clock.GetUtcNow().AddDays(1).AddMinutes(10);
        var wait = ScheduledRunWaiter.WaitUntilAsync(deadline, clock, CancellationToken.None);
        var first = await clock.NextTimerAsync();
        clock.Advance(first.DueTime);
        first.Fire();

        var final = await clock.NextTimerAsync();
        Assert.AreEqual(TimeSpan.FromMinutes(10), final.DueTime);
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(final.DueTime);
        final.Fire();

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(deadline, clock.GetUtcNow());
    }

    [TestMethod]
    public async Task CancellationDuringLongWait_DisposesTimerAndStopsPromptly()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        using var cancellation = new CancellationTokenSource();
        var wait = ScheduledRunWaiter.WaitUntilAsync(clock.GetUtcNow().AddYears(1), clock, cancellation.Token);
        var timer = await clock.NextTimerAsync();

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(timer.IsDisposed);
    }

    [TestMethod]
    public async Task DeadlineAlreadyPassed_DoesNotCreateTimer()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));

        await ScheduledRunWaiter.WaitUntilAsync(clock.GetUtcNow().AddMinutes(-1), clock, CancellationToken.None);

        Assert.IsFalse(clock.HasPendingTimer);
    }

    [TestMethod]
    public async Task ClockMovesForwardPastDeadline_DoesNotWaitForOriginalDuration()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var wait = ScheduledRunWaiter.WaitUntilAsync(clock.GetUtcNow().AddDays(10), clock, CancellationToken.None);
        var timer = await clock.NextTimerAsync();

        clock.Advance(TimeSpan.FromDays(20));
        timer.Fire();

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(clock.HasPendingTimer);
    }

    [TestMethod]
    public async Task ClockMovesBackward_DoesNotStartBeforeUtcDeadline()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var deadline = clock.GetUtcNow().AddHours(1);
        var wait = ScheduledRunWaiter.WaitUntilAsync(deadline, clock, CancellationToken.None);
        var first = await clock.NextTimerAsync();

        clock.Advance(TimeSpan.FromHours(-1));
        first.Fire();

        var second = await clock.NextTimerAsync();
        Assert.IsFalse(wait.IsCompleted);
        Assert.AreEqual(TimeSpan.FromHours(2), second.DueTime);
        clock.Advance(second.DueTime);
        second.Fire();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private long _utcTicks = utcNow.UtcTicks;
        private readonly Channel<ManualTimer> _timers = Channel.CreateUnbounded<ManualTimer>();

        public bool HasPendingTimer => _timers.Reader.TryPeek(out _);

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan interval)
        {
            Interlocked.Add(ref _utcTicks, interval.Ticks);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            _timers.Writer.TryWrite(timer);
            return timer;
        }

        public Task<ManualTimer> NextTimerAsync() =>
            _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int _disposed;

        public TimeSpan DueTime { get; private set; } = dueTime;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool Change(TimeSpan newDueTime, TimeSpan period)
        {
            if (IsDisposed)
            {
                return false;
            }

            DueTime = newDueTime;
            return true;
        }

        public void Fire()
        {
            if (!IsDisposed)
            {
                callback(state);
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
