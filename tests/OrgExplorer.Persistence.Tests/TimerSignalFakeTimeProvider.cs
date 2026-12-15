using Microsoft.Extensions.Time.Testing;

namespace OrgExplorer.Persistence.Tests;

internal sealed class TimerSignalFakeTimeProvider : FakeTimeProvider
{
    private TaskCompletionSource nextTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task CaptureNextTimer() => Volatile.Read(ref nextTimer).Task;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Exchange(ref nextTimer, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return timer;
    }
}
