using System;
using System.Threading;
using System.Threading.Tasks;

namespace ImmichReverseGeo.Web.Services;

public static class ScheduledRunWaiter
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan ScheduleCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>Returns the UTC time to replan from, or null when the deadline is due.</summary>
    public static async Task<DateTime?> WaitForReplanAsync(
        DateTimeOffset scheduledUtc,
        Func<Task<bool>> isCurrent,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var nextCheck = timeProvider.GetUtcNow() + ScheduleCheckInterval;
            await WaitUntilAsync(nextCheck < scheduledUtc ? nextCheck : scheduledUtc, timeProvider, cancellationToken);
            if (timeProvider.GetUtcNow() >= scheduledUtc)
            {
                return null; // Admission validates the deadline against the latest settings.
            }

            if (!await isCurrent())
            {
                var observedAt = timeProvider.GetUtcNow();
                return observedAt < scheduledUtc ? observedAt.UtcDateTime : null;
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
