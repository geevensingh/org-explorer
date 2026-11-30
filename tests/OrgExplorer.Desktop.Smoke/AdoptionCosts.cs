using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace OrgExplorer.Desktop.Smoke;

internal enum AdoptionCost
{
    SettingsInvoke, EditInvoke, FindEditor, EditorEnabled, EditorOffscreen, EditorPattern, EditorCachedPattern, SyncInvoke,
    IdentityRead, HeadingRead, EditorRead, SetValue, SelectPerson, SyncStatusRead, SyncEnabledRead,
    AdoptionPredicate, EditorPredicate, DraftPredicate, DestinationPredicate,
    AdoptionWait, EditorWait, DraftWait, DestinationWait, PublicReopen, PublicReopenDispose,
    CaptureDesktopMetric, CaptureBounds, CaptureOffscreen, CaptureGetDc, CaptureCreateDc, CaptureCreateBitmap, CaptureSelectBitmap,
    CaptureBitBlt, CaptureBitmapSource, CaptureFrameBuild, CaptureFileCreate, CapturePngEncodeAndWrite, CaptureMetadataWrite,
    CaptureExecutableHash, CaptureCleanup, CaptureProcessId, CaptureNativeHandle, CaptureDpi, ControlRead
}

internal enum AdoptionCallOutcome { Running, Returned, True, False, Fault }
internal readonly record struct AdoptionCostRecord(int Sequence, AdoptionCost Component,
    long StartedAt, long EndedAt, AdoptionCallOutcome Outcome, int HResult);
internal sealed record AdoptionCostSnapshot(long TimestampFrequency, bool Complete, int Attempted,
    int Dropped, AdoptionCostRecord[] Records);
internal sealed record AdoptionCostBinding(string ExpectedRevision, string ActualRevision,
    string RunId, string RunAttempt, int ProducerProcessId);
internal readonly record struct AdoptionGateSample(Guid OperationId, int ProcessId, int Kind,
    long BeganAt, long DeadlineAt, long HoldEndedAt, long PhaseEndedAt, bool HoldExpired,
    long TimestampFrequency, int PublicationSequence, int ReadAttempts, int ReadCostSequence = 0);
internal sealed record AdoptionCostReport(bool DiagnosticOnly, bool Complete, bool RecordedEvidenceComplete,
    bool BindingValid, bool GateTerminalObserved, int DroppedGateSamples, int ReportFailures,
    int LastReportHResult, AdoptionCostBinding Binding, AdoptionCostSnapshot Costs, AdoptionGateSample[] GateSamples);

internal sealed class AdoptionCosts : IDisposable
{
    internal const int Capacity = 2048;
    internal const int GateCapacity = 256;
    [ThreadStatic] private static AdoptionCosts? current;
    private readonly AdoptionCosts? previous;
    private readonly AdoptionCostRecord[] records = new AdoptionCostRecord[Capacity];
    private int attempted;
    private bool stopped;
    private readonly AdoptionGateSample[] gates = new AdoptionGateSample[GateCapacity];
    private int gateCount, reportFailures, lastReportHResult;

    internal AdoptionCosts() { previous = current; current = this; }
    internal static T Call<T>(AdoptionCost component, Func<T> action)
    {
        var costs = current;
        if (costs is null) return action();
        var index = costs.attempted;
        if (costs.attempted < int.MaxValue) costs.attempted++;
        var started = Stopwatch.GetTimestamp();
        if (index < Capacity) costs.records[index] = new(index + 1, component, started, 0, AdoptionCallOutcome.Running, 0);
        var outcome = AdoptionCallOutcome.Fault;
        var hResult = 0;
        try
        {
            var result = action();
            outcome = result is bool predicate
                ? predicate ? AdoptionCallOutcome.True : AdoptionCallOutcome.False
                : AdoptionCallOutcome.Returned;
            return result;
        }
        catch (Exception error) { hResult = error.HResult; throw; }
        finally
        {
            if (index < Capacity)
                costs.records[index] = new(index + 1, component, started, Stopwatch.GetTimestamp(), outcome, hResult);
        }
    }
    internal static void Call(AdoptionCost component, Action action) => Call(component, () => { action(); return 0; });
    internal AdoptionCostSnapshot Snapshot()
    {
        var saved = records[..Math.Min(attempted, Capacity)];
        return new(Stopwatch.Frequency, stopped && attempted > 0 && attempted <= Capacity && saved.All(value => value.EndedAt != 0),
            attempted, Math.Max(0, attempted - Capacity), saved);
    }
    internal static void Gate(AdoptionGateSample sample)
    {
        if (current is { } costs) costs.ObserveGate(sample with { ReadCostSequence = costs.attempted });
    }
    internal void ObserveGate(AdoptionGateSample sample)
    {
        var index = gateCount;
        if (gateCount < int.MaxValue) gateCount++;
        if (index < GateCapacity) gates[index] = sample;
    }
    internal AdoptionCostReport Report(AdoptionCostBinding binding)
    {
        var snapshot = Snapshot();
        var samples = gates[..Math.Min(gateCount, GateCapacity)];
        var first = samples.FirstOrDefault();
        var bound = Regex.IsMatch(binding.ExpectedRevision, "^(?:[a-f0-9]{40}|[a-f0-9]{64})$") &&
            binding.ExpectedRevision == binding.ActualRevision && Regex.IsMatch(binding.RunId, "^[1-9][0-9]*$") &&
            Regex.IsMatch(binding.RunAttempt, "^[1-9][0-9]*$") && binding.ProducerProcessId > 0;
        var valid = samples.Length > 0 && first.OperationId != Guid.Empty && first.BeganAt > 0 &&
            first.Kind == 0 && first.HoldEndedAt == 0 &&
            samples.All(value => value.OperationId == first.OperationId && value.ProcessId == binding.ProducerProcessId &&
                value.BeganAt == first.BeganAt && value.TimestampFrequency == Stopwatch.Frequency &&
                value.DeadlineAt == value.BeganAt + Stopwatch.Frequency && value.Kind is >= 0 and <= 2 &&
                value.PublicationSequence > 0 && value.PublicationSequence % 2 == 0 && value.ReadAttempts is >= 1 and <= 64 &&
                (value.HoldEndedAt == 0 || value.HoldEndedAt >= value.BeganAt) &&
                (!value.HoldExpired || value.HoldEndedAt >= value.DeadlineAt) &&
                (value.PhaseEndedAt == 0 || value.PhaseEndedAt >= value.HoldEndedAt && value.HoldEndedAt > 0) &&
                (value.Kind == 0 ? value.PhaseEndedAt == 0 : value.PhaseEndedAt > 0)) &&
            samples.Zip(samples.Skip(1)).All(pair =>
                pair.First.PublicationSequence <= pair.Second.PublicationSequence &&
                pair.First.HoldEndedAt <= pair.Second.HoldEndedAt && pair.First.PhaseEndedAt <= pair.Second.PhaseEndedAt &&
                (pair.First.Kind == 0 || pair.First.Kind == pair.Second.Kind) &&
                (pair.First.PublicationSequence != pair.Second.PublicationSequence ||
                    pair.First with { ReadAttempts = 0, ReadCostSequence = 0 } ==
                    pair.Second with { ReadAttempts = 0, ReadCostSequence = 0 }));
        var terminal = valid && samples[^1].Kind != 0 && samples[^1].PhaseEndedAt > 0;
        var complete = snapshot.Complete && bound && valid && terminal && gateCount <= GateCapacity &&
            reportFailures == 0 && !snapshot.Records.Any(value =>
                value.Component == AdoptionCost.ControlRead && value.Outcome == AdoptionCallOutcome.Fault);
        return new(true, false, complete, bound && valid, terminal, Math.Max(0, gateCount - GateCapacity),
            reportFailures, lastReportHResult, binding, snapshot, samples);
    }
    internal void TryReport(AdoptionCostBinding binding, Action<AdoptionCostReport> write)
    {
        try { write(Report(binding)); }
        catch (Exception error)
        {
            ReportFailed(error);
            try { Console.Error.WriteLine("DIAGNOSTIC: held-adoption-report-failure diagnosticsComplete=false"); }
            catch (Exception fallback) { ReportFailed(fallback); }
        }
    }
    internal void ReportFailed(Exception error)
    {
        if (reportFailures < int.MaxValue) reportFailures++;
        lastReportHResult = error.HResult;
    }
    internal static void PublishComponentSidecar(string path, byte[] bytes, Action<FileStream>? beforeDurableFlush = null)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".stage";
        using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            output.Write(bytes);
            beforeDurableFlush?.Invoke(output);
            output.Flush(flushToDisk: true);
        }
        File.Move(staging, path, overwrite: false);
    }
    public void Dispose()
    {
        if (stopped) return;
        current = previous;
        stopped = true;
    }
}
