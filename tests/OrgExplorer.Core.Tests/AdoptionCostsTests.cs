using OrgExplorer.Desktop.Smoke;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class AdoptionCostsTests
{
    [Fact]
    public void Each_existing_call_runs_once_and_retains_its_own_result_fault_and_nested_interval()
    {
        using var costs = new AdoptionCosts();
        var calls = 0;
        var original = new IOException("Original provider fault");
        Assert.True(AdoptionCosts.Call(AdoptionCost.EditorPredicate, () =>
        {
            calls++;
            return AdoptionCosts.Call(AdoptionCost.EditorEnabled, () => { calls++; return true; });
        }));
        Assert.False(AdoptionCosts.Call(AdoptionCost.DraftPredicate, () => { calls++; return false; }));
        Assert.Same(original, Assert.Throws<IOException>(() =>
            AdoptionCosts.Call<int>(AdoptionCost.EditorRead, () => { calls++; throw original; })));
        Assert.Equal(4, calls);
        costs.Dispose();
        var snapshot = costs.Snapshot();
        Assert.True(snapshot.Complete);
        Assert.Equal(4, snapshot.Attempted);
        Assert.Equal(0, snapshot.Dropped);
        Assert.Collection(snapshot.Records,
            entry => Assert.Equal(AdoptionCost.EditorPredicate, entry.Component),
            entry => Assert.Equal(AdoptionCost.EditorEnabled, entry.Component),
            entry => Assert.Equal(AdoptionCallOutcome.False, entry.Outcome),
            entry => { Assert.Equal(AdoptionCallOutcome.Fault, entry.Outcome); Assert.Equal(original.HResult, entry.HResult); });
        Assert.All(snapshot.Records, entry => Assert.True(entry.StartedAt > 0 && entry.EndedAt >= entry.StartedAt));
        Assert.True(snapshot.Records[0].StartedAt <= snapshot.Records[1].StartedAt);
        Assert.True(snapshot.Records[0].EndedAt >= snapshot.Records[1].EndedAt);
    }

    [Fact]
    public void An_unfinished_collection_cannot_claim_completeness_even_after_one_returned_call()
    {
        using var costs = new AdoptionCosts();
        AdoptionCosts.Call(AdoptionCost.EditorRead, () => 1);
        Assert.False(costs.Snapshot().Complete);
    }

    [Fact]
    public void Overflow_and_in_flight_calls_remain_explicit_without_repeating_or_dropping_the_functional_call()
    {
        using var costs = new AdoptionCosts();
        var calls = 0;
        AdoptionCosts.Call(AdoptionCost.PublicReopen, () =>
        {
            calls++;
            Assert.False(costs.Snapshot().Complete);
            Assert.Equal(AdoptionCallOutcome.Running, Assert.Single(costs.Snapshot().Records).Outcome);
        });
        for (var index = 0; index < AdoptionCosts.Capacity; index++)
            AdoptionCosts.Call(AdoptionCost.EditorRead, () => calls++);
        costs.Dispose();
        var snapshot = costs.Snapshot();
        Assert.Equal(AdoptionCosts.Capacity + 1, calls);
        Assert.Equal(AdoptionCosts.Capacity, snapshot.Records.Length);
        Assert.Equal(1, snapshot.Dropped);
        Assert.False(snapshot.Complete);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("run")]
    [InlineData("process")]
    [InlineData("frequency")]
    [InlineData("operation")]
    [InlineData("uncommitted")]
    [InlineData("partial-end")]
    [InlineData("missing")]
    [InlineData("interrupted")]
    [InlineData("missing-begin")]
    [InlineData("deadline")]
    [InlineData("backward-sequence")]
    [InlineData("unbounded-read")]
    [InlineData("changed-published-state")]
    public void Missing_partial_or_mismatched_phase_evidence_cannot_be_complete(string damage)
    {
        using var costs = new AdoptionCosts();
        AdoptionCosts.Call(AdoptionCost.EditorRead, () => 1);
        var binding = new AdoptionCostBinding(new('a', 40), new('a', 40), "123", "1", 42);
        var began = Stopwatch.GetTimestamp();
        var first = new AdoptionGateSample(Guid.NewGuid(), 42, 0, began, began + Stopwatch.Frequency,
            0, 0, false, Stopwatch.Frequency, 2, 1);
        var end = first with { Kind = 1, HoldEndedAt = began + 10, PhaseEndedAt = began + 20, PublicationSequence = 6 };
        if (damage == "revision") binding = binding with { ActualRevision = new('b', 40) };
        if (damage == "run") binding = binding with { RunId = "" };
        if (damage == "process") end = end with { ProcessId = 99 };
        if (damage == "frequency") end = end with { TimestampFrequency = 1 };
        if (damage == "operation") end = end with { OperationId = Guid.NewGuid() };
        if (damage == "uncommitted") end = end with { PublicationSequence = 5 };
        if (damage == "partial-end") end = end with { PhaseEndedAt = 0 };
        if (damage == "deadline") end = end with { DeadlineAt = began + 1 };
        if (damage == "backward-sequence") end = end with { PublicationSequence = 2 };
        if (damage == "unbounded-read") end = end with { ReadAttempts = 65 };
        if (damage == "changed-published-state") end = end with { PublicationSequence = first.PublicationSequence };
        if (damage is not ("missing" or "missing-begin")) costs.ObserveGate(first with
            { PublicationSequence = damage == "backward-sequence" ? 4 : first.PublicationSequence });
        if (damage is not ("interrupted" or "missing")) costs.ObserveGate(end);
        costs.Dispose();
        var report = costs.Report(binding);
        Assert.False(report.RecordedEvidenceComplete);
        Assert.True(report.DiagnosticOnly);
        Assert.False(report.Complete);
    }

    [Fact]
    public void Complete_observed_terminal_failure_is_evidence_not_functional_success_and_report_fault_preserves_the_original()
    {
        using var costs = new AdoptionCosts();
        var binding = new AdoptionCostBinding(new('a', 40), new('a', 40), "123", "1", 42);
        var began = Stopwatch.GetTimestamp();
        var first = new AdoptionGateSample(Guid.NewGuid(), 42, 0, began, began + Stopwatch.Frequency,
            0, 0, false, Stopwatch.Frequency, 2, 1);
        costs.ObserveGate(first);
        costs.ObserveGate(first with { Kind = 2, HoldEndedAt = began + 10, PhaseEndedAt = began + 20, PublicationSequence = 6 });
        AdoptionCosts.Call(AdoptionCost.SetValue, () => { });
        costs.Dispose();
        Assert.True(costs.Report(binding).RecordedEvidenceComplete);
        var original = new IOException("Original functional failure");
        var output = new UnauthorizedAccessException("Diagnostic output refused");
        Assert.Same(original, Assert.Throws<IOException>((Action)(() =>
        {
            try { throw original; }
            finally { costs.TryReport(binding, _ => throw output); }
        })));
        var failed = costs.Report(binding);
        Assert.False(failed.RecordedEvidenceComplete);
        Assert.Equal(1, failed.ReportFailures);
        Assert.Equal(output.HResult, failed.LastReportHResult);
    }

    [Fact]
    public void Gate_sample_overflow_remains_incomplete_and_an_instrumented_native_failure_retains_last_error()
    {
        using var costs = new AdoptionCosts();
        var began = Stopwatch.GetTimestamp();
        var first = new AdoptionGateSample(Guid.NewGuid(), 42, 0, began, began + Stopwatch.Frequency,
            0, 0, false, Stopwatch.Frequency, 2, 1);
        for (var index = 0; index < AdoptionCosts.GateCapacity + 1; index++) costs.ObserveGate(first);
        Assert.False(AdoptionCosts.Call(AdoptionCost.CaptureBitBlt, () =>
        {
            Marshal.SetLastPInvokeError(1234);
            return false;
        }));
        Assert.Equal(1234, Marshal.GetLastPInvokeError());
        costs.Dispose();
        var report = costs.Report(new(new('a', 40), new('a', 40), "123", "1", 42));
        Assert.False(report.RecordedEvidenceComplete);
        Assert.Equal(1, report.DroppedGateSamples);
        Assert.Equal(AdoptionCosts.GateCapacity, report.GateSamples.Length);
    }
}
