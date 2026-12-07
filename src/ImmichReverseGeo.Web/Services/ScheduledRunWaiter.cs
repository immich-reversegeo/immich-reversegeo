using System;
using System.Threading;
using System.Threading.Tasks;

namespace ImmichReverseGeo.Web.Services;

public static class ScheduledRunWaiter
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan ScheduleCheckInterval = TimeSpan.FromMinutes(1);

    public static async Task<bool> WaitUntilCurrentAsync(
        DateTimeOffset scheduledUtc,
        Func<Task<bool>> isCurrent,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        do
        {
            var nextCheck = timeProvider.GetUtcNow() + ScheduleCheckInterval;
            await WaitUntilAsync(nextCheck < scheduledUtc ? nextCheck : scheduledUtc, timeProvider, cancellationToken);
            if (!await isCurrent())
            {
                return false;
            }
        }
        while (timeProvider.GetUtcNow() < scheduledUtc);

        return true;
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
