using System;
using System.Threading;
using System.Threading.Tasks;
using ImmichReverseGeo.Core.Models;

namespace ImmichReverseGeo.Web.Services;

public static class ScheduledRunWaiter
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan ScheduleCheckInterval = TimeSpan.FromMinutes(1);

    public static DateTime? NextDeadline(string? cron, DateTime utcNow, DateTime? observedDeadlineUtc)
    {
        if (observedDeadlineUtc is { } deadline && deadline <= utcNow
            && SettingsValidation.NextRun(cron, deadline, inclusive: true) == deadline)
        {
            return deadline;
        }

        return SettingsValidation.NextRun(cron, utcNow);
    }

    /// <summary>Waits for the deadline or calculates the next occurrence of a changed schedule as observed during a poll.</summary>
    public static async Task<(bool Replan, DateTime? ObservedDeadlineUtc)> WaitForReplanAsync(
        DateTimeOffset scheduledUtc,
        string scheduledCron,
        Func<Task<ScheduleConfig?>> readSchedule,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var nextCheck = timeProvider.GetUtcNow() + ScheduleCheckInterval;
            await WaitUntilAsync(nextCheck < scheduledUtc ? nextCheck : scheduledUtc, timeProvider, cancellationToken);
            if (timeProvider.GetUtcNow() >= scheduledUtc)
            {
                return (false, null); // Admission validates the deadline against the latest settings.
            }

            var current = await readSchedule();
            if (current?.Enabled != true || current.Cron != scheduledCron)
            {
                var observedAt = timeProvider.GetUtcNow();
                if (observedAt >= scheduledUtc)
                {
                    return (false, null);
                }

                var next = current?.Enabled == true ? SettingsValidation.NextRun(current.Cron, observedAt.UtcDateTime) : null;
                return (true, next);
            }
        }
    }

    public static async Task WaitUntilAsync(
        DateTimeOffset scheduledUtc,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = scheduledUtc - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            var delay = remaining < MaximumDelay ? remaining : MaximumDelay;
            await Task.Delay(delay, timeProvider, cancellationToken);
        }
    }
}
