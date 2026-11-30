using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using OrgExplorer.Workflow;

namespace OrgExplorer.TestFixtures;

internal enum AdmissionSlot
{
    Enqueued, Started, Returned, Faulted, WaitStarted, WaitSignaled, WaitFailed, FailureSnapshot,
    ReleaseStarted, ReleaseEnded, JoinStarted, JoinEnded, JoinFailed, DisposalStarted, DisposalEnded,
    DisposalFailed, Finished, Reserved17, Reserved18, Reserved19
}

internal enum AdmissionStage
{
    Unknown, ReadSnapshot, Commit, Write, Flush, Prepare, SyncRequest, Adopting, ShowEditor,
    EnterDraft, SelectPerson, Destination, HeldVerdict, Capture, Release, Outcome, HeldCheck,
    Provider, Pattern, CachedRead, Status, IndependentOpen, Bounds, Gdi, BitBlt, PngSave,
    GdiCleanup, ExecutableHash, MetadataOutput
}

internal struct AdmissionStamp
{
    public long Timestamp { get; set; }
    public int ThreadId { get; set; }
    public AdmissionStage Stage { get; set; }
    public int Event { get; set; }
    public Guid OperationId { get; set; }
    public string? ErrorType { get; set; }
    public int HResult { get; set; }
    public int ReturnCategory { get; set; }
    public int ProcessId { get; set; }
    public long KnownTransactionAt { get; set; }
    public long HoldEndedAt { get; set; }
    public long CompletedAt { get; set; }
    public bool HoldExpired { get; set; }
    public long SampleStartedAt { get; set; }
}

internal readonly record struct AdmissionWorkers(long Timestamp, TaskStatus? TaskState, int Available, int Minimum,
    int Maximum, int ThreadCount, long PendingWorkItemCount);

internal sealed record AdmissionReport(string Marker, Guid Nonce, Guid Attempt, string Scope,
    string? ExecutedSource, Guid ExecutedModuleId, string? RequestedSource, long Frequency, bool Complete, string Classification,
    int Overflow, int Unpublished, AdmissionStamp[] Lifecycle, AdmissionStamp[] Phases, AdmissionWorkers?[] Workers);

// Only fixed, content-free facts are written on the observed paths. Serialization is post-cleanup.
internal sealed class AdmissionDiagnostics(string scope, Guid nonce)
{
    private readonly AdmissionStamp[] lifecycle = new AdmissionStamp[20];
    private readonly int[] lifecyclePublished = new int[20];
    private readonly AdmissionStamp[] phases = new AdmissionStamp[64];
    private readonly int[] phasePublished = new int[64];
    private readonly AdmissionWorkers[] workers = new AdmissionWorkers[4];
    private readonly int[] workerPublished = new int[4];
    private readonly Guid attempt = Guid.NewGuid();
    private int phaseCount, workerCount, overflow;
    private bool reportFault;
    [ThreadStatic] private static AdmissionDiagnostics? current;
    internal static AdmissionDiagnostics? Current => current;

    internal static AdmissionDiagnostics? FromEnvironment(string scope)
    {
        var flag = Environment.GetEnvironmentVariable("ORG_EXPLORER_ADMISSION_DIAGNOSTIC");
        if (string.IsNullOrEmpty(flag) || flag == "0") return null;
        if (flag != "1" || !Guid.TryParseExact(Environment.GetEnvironmentVariable("ORG_EXPLORER_ADMISSION_NONCE"), "D", out var nonce) ||
            nonce == Guid.Empty)
            throw new InvalidOperationException("Passive admission diagnostics require flag 1 and a nonempty D-format nonce.");
        var diagnostic = new AdmissionDiagnostics(scope, nonce);
        Console.WriteLine("DIAGNOSTIC: admission-binding " + JsonSerializer.Serialize(new
        {
            marker = "passive-admission-binding-v1", nonce, diagnostic.attempt, scope,
            processId = Environment.ProcessId,
            assembly = typeof(AdmissionDiagnostics).Assembly.GetName().Name,
            informationalVersion = typeof(AdmissionDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            moduleId = typeof(AdmissionDiagnostics).Module.ModuleVersionId,
            expectedRevision = Environment.GetEnvironmentVariable("ORG_EXPLORER_ADMISSION_SOURCE"),
            lane = Environment.GetEnvironmentVariable("ORG_EXPLORER_ADMISSION_LANE"),
            requestedSource = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            workflowRef = Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_REF"),
            workflowSha = Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_SHA")
        }));
        return diagnostic;
    }

    internal IDisposable Activate()
    {
        var previous = current;
        current = this;
        return new Activation(previous);
    }
    private sealed class Activation(AdmissionDiagnostics? previous) : IDisposable
    {
        public void Dispose() => current = previous;
    }

    private static AdmissionStamp Stamp(AdmissionStage stage = AdmissionStage.Unknown, int eventKind = 0,
        Guid operation = default, Exception? error = null, int category = 0) => new()
    {
        Timestamp = Stopwatch.GetTimestamp(), ThreadId = Environment.CurrentManagedThreadId,
        Stage = stage, Event = eventKind, OperationId = operation,
        ErrorType = error?.GetType().FullName, HResult = error?.HResult ?? 0, ReturnCategory = category
    };

    internal void Mark(AdmissionSlot slot, Exception? error = null, int category = 0)
    {
        var index = (int)slot;
        if (Interlocked.CompareExchange(ref lifecyclePublished[index], -1, 0) != 0)
        { Interlocked.Increment(ref overflow); return; }
        lifecycle[index] = Stamp(error: error, category: category);
        Volatile.Write(ref lifecyclePublished[index], 1);
    }

    internal void Phase(AdmissionStage stage, int eventKind, Guid operation = default, Exception? error = null)
    {
        Append(Stamp(stage, eventKind, operation, error));
    }

    private void Append(AdmissionStamp value)
    {
        var index = Interlocked.Increment(ref phaseCount) - 1;
        if (index >= phases.Length) { Interlocked.Increment(ref overflow); return; }
        phases[index] = value;
        Volatile.Write(ref phasePublished[index], 1);
    }

    internal void Sample(AdmissionStage stage, long sampleStartedAt, Guid operation, int processId,
        long knownTransactionAt, long holdEndedAt, long completedAt, bool holdExpired, int kind)
    {
        var value = Stamp(stage, kind, operation);
        value.SampleStartedAt = sampleStartedAt;
        value.ProcessId = processId;
        value.KnownTransactionAt = knownTransactionAt;
        value.HoldEndedAt = holdEndedAt;
        value.CompletedAt = completedAt;
        value.HoldExpired = holdExpired;
        Append(value);
    }

    internal AdmissionReport PhaseReport(bool observationComplete, Guid? operation)
    {
        var count = Math.Min(Volatile.Read(ref phaseCount), phases.Length);
        var unpublished = Enumerable.Range(0, count).Count(i => Volatile.Read(ref phasePublished[i]) != 1);
        var values = phases.Take(count).ToArray();
        var complete = observationComplete && !reportFault && overflow == 0 && unpublished == 0 &&
            operation is { } id && id != Guid.Empty &&
            values.Any(p => p.Stage == AdmissionStage.Outcome && p.Event == -2) &&
            values.Where(p => p.SampleStartedAt > 0 && p.OperationId != Guid.Empty).All(p => p.OperationId == operation) &&
            values.Where(p => p.Event is -1 or -2 or -3).GroupBy(p => p.Stage)
                .Where(group => group.Any(p => p.Event == -1))
                .All(group => group.Count(p => p.Event == -1) == group.Count(p => p.Event is -2 or -3)) &&
            values.Where(p => p.Event == -1).All(p => values.Any(end => end.Stage == p.Stage &&
                end.Timestamp >= p.Timestamp && end.Event is -2 or -3));
        return new("passive-admission-v1", nonce, attempt, scope,
            typeof(AdmissionDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            typeof(AdmissionDiagnostics).Module.ModuleVersionId,
            Environment.GetEnvironmentVariable("GITHUB_SHA"), Stopwatch.Frequency, complete,
            complete ? "ObservedStagesNotCausalAttribution" : "Incomplete", overflow, unpublished, [], values, []);
    }

    internal void Observe(WorkspaceStoragePhase phase) => Phase(phase.Name switch
    {
        "local-sqlite-read-snapshot" => AdmissionStage.ReadSnapshot,
        "local-sqlite-commit" => AdmissionStage.Commit,
        _ => AdmissionStage.Unknown
    }, (int)phase.Kind, phase.Id);

    internal void Observe(WorkspaceFileEffect effect)
    {
        if (effect.Kind is WorkspaceFileEffectKind.Write or WorkspaceFileEffectKind.Flush)
            Phase(effect.Kind == WorkspaceFileEffectKind.Write ? AdmissionStage.Write : AdmissionStage.Flush, (int)effect.Kind);
    }

    internal void Snapshot(Task? task)
    {
        var index = Interlocked.Increment(ref workerCount) - 1;
        if (index >= workers.Length) { Interlocked.Increment(ref overflow); return; }
        ThreadPool.GetAvailableThreads(out var available, out _);
        ThreadPool.GetMinThreads(out var minimum, out _);
        ThreadPool.GetMaxThreads(out var maximum, out _);
        workers[index] = new(Stopwatch.GetTimestamp(), task?.Status, available, minimum, maximum,
            ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount);
        Volatile.Write(ref workerPublished[index], 1);
    }

    internal Task<T> Start<T>(Func<T> action, Func<Func<T>, Task<T>>? enqueue = null)
    {
        Mark(AdmissionSlot.Enqueued);
        Snapshot(null);
        return (enqueue ?? (work => Task.Run(work)))(() =>
        {
            Mark(AdmissionSlot.Started);
            Snapshot(null);
            try
            {
                var value = action();
                Mark(AdmissionSlot.Returned, category: value is null ? 0 : value is bool accepted ? accepted ? 1 : 2 : 3);
                return value;
            }
            catch (Exception error) { Mark(AdmissionSlot.Faulted, error); throw; }
        });
    }

    internal void JoinFailure(Task task, Exception error)
    {
        Mark(AdmissionSlot.JoinFailed, error);
        Snapshot(task);
        if (task.Status is TaskStatus.Faulted or TaskStatus.Canceled)
            Mark(AdmissionSlot.JoinEnded, category: 2);
    }

    internal AdmissionReport Report(AdmissionStage target, WorkspaceStoragePhaseKind kind)
    {
        var count = Math.Min(Volatile.Read(ref phaseCount), phases.Length);
        var unpublished = Enumerable.Range(0, count).Count(i => Volatile.Read(ref phasePublished[i]) != 1) +
            lifecyclePublished.Count(value => value == -1) +
            Enumerable.Range(0, Math.Min(workerCount, workers.Length)).Count(i => Volatile.Read(ref workerPublished[i]) != 1);
        var complete = !reportFault && overflow == 0 && unpublished == 0 &&
            lifecyclePublished[(int)AdmissionSlot.Enqueued] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.Started] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.WaitStarted] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.ReleaseStarted] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.ReleaseEnded] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.JoinStarted] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.JoinEnded] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.DisposalStarted] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.DisposalEnded] == 1 &&
            lifecyclePublished[(int)AdmissionSlot.Finished] == 1 &&
            ((lifecyclePublished[(int)AdmissionSlot.Returned] == 1) != (lifecyclePublished[(int)AdmissionSlot.Faulted] == 1));
        var wait = lifecyclePublished[(int)AdmissionSlot.WaitFailed] == 1
            ? lifecycle[(int)AdmissionSlot.WaitFailed].Timestamp : lifecycle[(int)AdmissionSlot.WaitSignaled].Timestamp;
        complete &= wait > 0 && ((lifecyclePublished[(int)AdmissionSlot.WaitFailed] == 1) !=
            (lifecyclePublished[(int)AdmissionSlot.WaitSignaled] == 1));
        var targetSeen = phases.Take(count).Any(p => p.Stage == target && p.Event == (int)kind && p.Timestamp <= wait);
        var started = lifecycle[(int)AdmissionSlot.Started].Timestamp;
        var returned = lifecycle[(int)AdmissionSlot.Returned].Timestamp;
        var faulted = lifecycle[(int)AdmissionSlot.Faulted].Timestamp;
        var classification = !complete ? "Incomplete" : targetSeen ? "TargetObserved" :
            started == 0 || started > wait ? "EnqueuedNotStartedAtWait" :
            returned > 0 && returned <= wait ? "ReturnedBeforeTarget" :
            faulted > 0 && faulted <= wait ? "FaultedBeforeTarget" : "StartedTargetNotObservedAtWait";
        return new("passive-admission-v1", nonce, attempt, scope,
            typeof(AdmissionDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            typeof(AdmissionDiagnostics).Module.ModuleVersionId,
            Environment.GetEnvironmentVariable("GITHUB_SHA"), Stopwatch.Frequency, complete, classification,
            overflow, unpublished, lifecycle.ToArray(), phases.Take(count).ToArray(),
            workers.Select((value, i) => workerPublished[i] == 1 ? (AdmissionWorkers?)value : null).ToArray());
    }

    internal void Emit(AdmissionStage target, WorkspaceStoragePhaseKind kind, Exception? original,
        Action<AdmissionReport>? output = null)
    {
        try { (output ?? (value => Console.WriteLine("DIAGNOSTIC: passive-admission " + JsonSerializer.Serialize(value))))(Report(target, kind)); }
        catch (Exception error)
        {
            reportFault = true;
            if (original is null) ExceptionDispatchInfo.Capture(error).Throw();
            original.Data["AdmissionDiagnosticFailure"] = new { Type = error.GetType().FullName, error.HResult, Complete = false };
            try { Console.Error.WriteLine($"ADMISSION-REPORT-FAULT type={error.GetType().FullName}; hresult=0x{error.HResult:X8}; complete=false"); }
            catch (Exception reportingError)
            {
                original.Data["AdmissionDiagnosticReportingFailure"] = new
                { Type = reportingError.GetType().FullName, reportingError.HResult, Complete = false };
            }
        }
    }

    internal sealed class Lifetime(IApplicationWorkflow workflow, AdmissionDiagnostics? diagnostic,
        AdmissionStage target, WorkspaceStoragePhaseKind kind, Action<AdmissionReport>? output = null) : IDisposable
    {
        internal Exception? Failure;
        public void Dispose()
        {
            diagnostic?.Mark(AdmissionSlot.DisposalStarted);
            try { workflow.Dispose(); diagnostic?.Mark(AdmissionSlot.DisposalEnded); }
            catch (Exception error) { Failure ??= error; diagnostic?.Mark(AdmissionSlot.DisposalFailed, error); throw; }
            finally
            {
                diagnostic?.Mark(AdmissionSlot.Finished);
                diagnostic?.Emit(target, kind, Failure, output);
            }
        }
    }
}
