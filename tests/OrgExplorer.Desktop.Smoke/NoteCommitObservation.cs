using System.Diagnostics;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class NoteCommitObservation
{
    internal const int ContinuedEditCount = 20;
    internal const int ContinuedEditSpacingMs = 60;
    internal const int RichContinuedEditCount = 12;
    internal const string RichTypingVersion = "rich-note-continuous-v2";
    private readonly TimeProvider clock;
    private readonly long startedAt;
    private readonly CancellationTokenSource stopped = new();
    private readonly object pollGate = new();
    private Task? activeDelay;
    private TaskCompletionSource? pollWaiting;
    private readonly Task<double?> observed;

    private NoteCommitObservation(Func<bool> committed, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        startedAt = this.clock.GetTimestamp();
        // Collection must not postpone observation while the caller performs other native interactions.
        observed = Task.Run(async () =>
        {
            WorkerAdmittedMs = ElapsedMs;
            while (!stopped.IsCancellationRequested && this.clock.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(20))
            {
                var readStarted = ElapsedMs;
                FirstReadStartedMs ??= readStarted;
                var readStart = this.clock.GetTimestamp();
                var saved = committed();
                ReadMs += this.clock.GetElapsedTime(readStart).TotalMilliseconds;
                ReadCount++;
                if (saved)
                {
                    SuccessfulReadStartedMs = readStarted;
                    return (double?)ElapsedMs;
                }
                var delay = Task.Delay(TimeSpan.FromMilliseconds(5), this.clock, stopped.Token);
                TaskCompletionSource? notify;
                lock (pollGate)
                {
                    activeDelay = delay;
                    notify = pollWaiting;
                    pollWaiting = null;
                }
                notify?.TrySetResult();
                try { await delay.ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopped.IsCancellationRequested) { return null; }
            }
            if (stopped.IsCancellationRequested) return null;
            throw new TimeoutException("The requested note writing did not become observably durable within 20 seconds. " +
                $"Observer admitted at {WorkerAdmittedMs:F1} ms; first read at {FirstReadStartedMs:F1} ms; " +
                $"reads={ReadCount}; cumulative read time={ReadMs:F1} ms.");
        });
    }

    internal async Task<bool> AdvancePollAsync(Action<TimeSpan> advance, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (observed.IsCompleted) return false;
            Task? waiter = null;
            lock (pollGate)
            {
                if (activeDelay is { IsCompleted: false })
                {
                    activeDelay = null;
                }
                else
                {
                    pollWaiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    waiter = pollWaiting.Task;
                }
            }
            if (waiter is null)
            {
                advance(TimeSpan.FromMilliseconds(5));
                return true;
            }
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"NoteCommitObservation did not reach a poll wait within {limit.TotalSeconds:F1} seconds.");
            var winner = await Task.WhenAny(observed, waiter).WaitAsync(remaining).ConfigureAwait(false);
            if (ReferenceEquals(winner, observed) || observed.IsCompleted) return false;
        }
    }

    internal double RequestMs { get; private set; }
    internal double? WorkerAdmittedMs { get; private set; }
    internal double? FirstReadStartedMs { get; private set; }
    internal double? SuccessfulReadStartedMs { get; private set; }
    internal Task<double?> Completion => observed;
    internal double ElapsedMs => clock.GetElapsedTime(startedAt).TotalMilliseconds;
    internal int ReadCount { get; private set; }
    internal double ReadMs { get; private set; }

    internal (double[] RequestStartedMs, double[] RequestCompletedMs) ContinueTyping(Action<int> edit,
        int editCount = ContinuedEditCount, int spacingMs = ContinuedEditSpacingMs, Action<TimeSpan>? advance = null)
    {
        var started = new double[editCount];
        var completed = new double[started.Length];
        for (var index = 0; index < started.Length; index++)
        {
            if (index != 0)
            {
                var spacing = TimeSpan.FromMilliseconds(spacingMs);
                if (advance is not null) advance(spacing);
                else WaitForSpacing(spacing);
            }
            started[index] = ElapsedMs;
            edit(index);
            completed[index] = ElapsedMs;
        }
        return (started, completed);
    }

    private void WaitForSpacing(TimeSpan spacing)
    {
        if (spacing <= TimeSpan.Zero) return;
        using var ready = new ManualResetEventSlim(false);
        using var timer = clock.CreateTimer(static state => ((ManualResetEventSlim)state!).Set(),
            ready, spacing, Timeout.InfiniteTimeSpan);
        ready.Wait();
    }

    internal static void Run(Action request, Func<bool> committed, Action<NoteCommitObservation> body,
        TimeProvider? clock = null)
    {
        var observation = new NoteCommitObservation(committed, clock);
        Exception? primary = null;
        try
        {
            observation.Request(request);
            body(observation);
        }
        catch (Exception error) { primary = error; throw; }
        finally { observation.Stop(primary); }
    }

    internal static async Task RunAsync(Action request, Func<bool> committed, Func<NoteCommitObservation, Task> body,
        TimeProvider? clock = null)
    {
        var observation = new NoteCommitObservation(committed, clock);
        Exception? primary = null;
        try
        {
            observation.Request(request);
            await body(observation).ConfigureAwait(false);
        }
        catch (Exception error) { primary = error; throw; }
        finally { observation.Stop(primary); }
    }

    private void Request(Action request)
    {
        var start = clock.GetTimestamp();
        request();
        RequestMs = clock.GetElapsedTime(start).TotalMilliseconds;
    }

    internal double Complete()
    {
        return observed.GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("The durable-note observation was cancelled, not confirmed saved.");
    }

    internal void Cancel() => stopped.Cancel();

    private void Stop(Exception? primary)
    {
        stopped.Cancel();
        try
        {
            if (observed.GetAwaiter().GetResult() is null && primary is null)
                throw new InvalidOperationException("The durable-note observation was cancelled, not confirmed saved.");
        }
        catch (Exception secondary) when (primary is not null)
        {
            if (!ReferenceEquals(primary, secondary))
            {
                primary.Data["NoteCommitObservationSecondaryFailure"] = secondary;
                try { Console.Error.WriteLine("NOTE-COMMIT-OBSERVATION-SECONDARY " + secondary); }
                catch (Exception reporting) { primary.Data["NoteCommitObservationReportingFailure"] = reporting; }
            }
        }
        finally { stopped.Dispose(); }
    }
}
