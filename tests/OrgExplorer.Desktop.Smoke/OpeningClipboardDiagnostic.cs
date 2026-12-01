using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class OpeningClipboardDiagnostic
{
    internal sealed record Failure(string Type, int HResult);
    internal sealed record Stamp(DateTimeOffset Utc, long Ticks, int Thread, string Apartment);
    internal sealed record Read(long Ordinal, Stamp Start, Stamp End, string Outcome, Failure? Error);
    internal sealed record OwnerState(long Hwnd, int? Pid, string Identity, int? Win32Error);
    internal sealed record Life(int Pid, DateTimeOffset CreatedAt, bool HasExited, int? ExitCode);
    internal sealed record Binaries(string ProductSha256, string HarnessSha256, string Runtime);
    internal sealed record Query<T>(Stamp Start, Stamp End, T? Value, Failure? Error);
    internal sealed record Evidence(
        int SchemaVersion, bool DiagnosticOnly, bool Complete, string Observation, string Boundary,
        string FunctionalReadOutcome, int HarnessPid, int FixturePid, long Frequency, int DeadlineSeconds,
        long ReadsStarted, long ReadsCompleted, long Returned, long Busy, long Unexpected,
        double ReadMs, double MaxReadMs, Read? First, Read? Last, Read? Fault, bool LostOrRacy,
        Query<OwnerState>? Owner, Query<Life>? Harness, Query<Life>? Fixture, Query<Binaries>? BinaryIdentity,
        Failure? CollectorFailure, bool RequiredFieldsAvailable,
        string RawNativeError, string Interpretation);

    private readonly int harnessPid;
    private readonly int fixturePid;
    private readonly Func<OwnerState> owner;
    private readonly Func<Life> harness;
    private readonly Func<Life> fixture;
    private readonly Func<Binaries> binaries;
    private readonly Action<Evidence> publish;
    private long started, completed, returned, busy, unexpected, elapsed, maximum;
    private bool active, accepted, published, lostOrRacy;
    private Read? first, last, fault;
    private Failure? collectorFailure;
    internal Failure? OutputFailure { get; private set; }

    internal OpeningClipboardDiagnostic(int harnessPid, int fixturePid,
        Func<OwnerState> owner, Func<Life> harness, Func<Life> fixture,
        Func<Binaries> binaries, Action<Evidence> publish)
    {
        this.harnessPid = harnessPid;
        this.fixturePid = fixturePid;
        this.owner = owner;
        this.harness = harness;
        this.fixture = fixture;
        this.binaries = binaries;
        this.publish = publish;
    }

    private static Stamp Now() => new(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(),
        Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState().ToString());
    private static Failure Error(Exception error) => new(error.GetType().FullName!, error.HResult);

    private void Observe(Action action)
    {
        // This catch isolates diagnostic work only; it never classifies a read as retryable.
        try { action(); }
        catch (Exception error) { collectorFailure ??= Error(error); }
    }

    internal string ReadText(Func<string> read)
    {
        Stamp? start = null;
        long ordinal = 0;
        Observe(() =>
        {
            if (active) lostOrRacy = true;
            active = true;
            ordinal = ++started;
            start = Now();
        });
        try
        {
            var result = read();
            Observe(() => EndRead(ordinal, start, "Returned", null));
            return result;
        }
        catch (Exception error)
        {
            var immediate = Error(error);
            Observe(() => EndRead(ordinal, start,
                error is COMException && immediate.HResult == unchecked((int)0x800401D0)
                    ? "Busy" : "Unexpected", immediate));
            throw;
        }
    }

    private void EndRead(long ordinal, Stamp? start, string outcome, Failure? error)
    {
        var end = Now();
        completed++;
        active = false;
        if (start is null) { lostOrRacy = true; return; }
        var record = new Read(ordinal, start, end, outcome, error);
        first ??= record;
        last = record;
        var ticks = end.Ticks - start.Ticks;
        if (ticks < 0 || start.Thread != end.Thread || ordinal != completed) lostOrRacy = true;
        elapsed += ticks;
        maximum = Math.Max(maximum, ticks);
        if (outcome == "Returned") returned++;
        else if (outcome == "Busy") busy++;
        else { unexpected++; fault ??= record; }
    }

    internal void Accepted() => Observe(() => accepted = true);
    internal void BeforeCleanup() => Observe(() =>
    {
        if (fault is null || published) return;
        published = true;
        var ownerQuery = QueryOnce(owner);
        var harnessQuery = QueryOnce(harness);
        var fixtureQuery = QueryOnce(fixture);
        Emit("FaultObserved", "BeforeCleanup", ownerQuery, harnessQuery, fixtureQuery);
    });

    internal void AfterCleanup() => Observe(() =>
    {
        if (published) return;
        published = true;
        Emit(fault is not null ? "LostPreCleanupBoundary" : accepted ? "NoFaultObserved" :
            started == 0 ? "TargetReadNotReached" : "ReadNotAccepted",
            "AfterCleanup", null, null, null);
    });

    private Query<T> QueryOnce<T>(Func<T> query)
    {
        var start = Now();
        try
        {
            var value = query();
            return new(start, Now(), value, null);
        }
        catch (Exception error) { return new(start, Now(), default, Error(error)); }
    }

    private void Emit(string observation, string boundary, Query<OwnerState>? ownerQuery,
        Query<Life>? harnessQuery, Query<Life>? fixtureQuery)
    {
        var binary = QueryOnce(binaries);
        var available = fault is not null && boundary == "BeforeCleanup" &&
            collectorFailure is null && !lostOrRacy && started == completed && unexpected == 1 &&
            ownerQuery is { Error: null, Value: { Hwnd: not 0, Pid: > 0, Win32Error: null } } &&
            harnessQuery is { Error: null, Value: not null } && harnessQuery.Value.Pid == harnessPid &&
            fixtureQuery is { Error: null, Value: not null } && fixtureQuery.Value.Pid == fixturePid &&
            binary is { Error: null, Value: not null } &&
            !string.IsNullOrWhiteSpace(binary.Value.ProductSha256) &&
            !string.IsNullOrWhiteSpace(binary.Value.HarnessSha256) && !string.IsNullOrWhiteSpace(binary.Value.Runtime) &&
            fault.End.Ticks <= ownerQuery.Start.Ticks && ownerQuery.End.Ticks <= harnessQuery.Start.Ticks &&
            harnessQuery.End.Ticks <= fixtureQuery.Start.Ticks;
        var evidence = new Evidence(1, true, false, observation, boundary,
            fault is not null ? "UnexpectedReadFailed" : accepted ? "AcceptedRead" : "Unknown",
            harnessPid, fixturePid, Stopwatch.Frequency, 20, started, completed, returned, busy, unexpected,
            elapsed * 1000d / Stopwatch.Frequency, maximum * 1000d / Stopwatch.Frequency,
            first, last, fault, lostOrRacy, ownerQuery, harnessQuery, fixtureQuery, binary, collectorFailure, available,
            "Unavailable/translated: managed exception HResult only; no raw HRESULT or IErrorInfo was independently retained.",
            "No contents/formats/data objects. Owner/liveness queries are sequential AFTER the fault, not atomic read-time state. Null owner does not prove an empty clipboard. No overhead is subtracted.");
        try { publish(evidence); }
        catch (Exception error) { OutputFailure = Error(error); }
    }
}
