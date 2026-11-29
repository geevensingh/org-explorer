using OrgExplorer.Desktop.Smoke;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class OpeningFocusCaptureTests
{
    private const string Fixture = "OrgExplorer-Opening-10000000000040008000000000000001";
    private const string Digest = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
    private static OpeningFocusCapture Bound(OpeningFocusCapture.Role role) =>
        OpeningFocusCapture.Create(role, Fixture, OpeningFocusCapture.FunctionalBase, "46203586218", "1", () => Digest);

    [Fact]
    [Trait("Category", "Runner")]
    public void Nonfinite_additional_bounds_are_a_sanitised_read_fault_not_loss_of_the_entire_outcome_artifact()
    {
        var capture = Bound(OpeningFocusCapture.Role.Parent);
        Assert.False(capture.ObservePredicate(() => false,
            () => new(Bounds: new(double.NaN, 0, 10, 10))));
        var sample = Assert.Single(capture.Snapshot.Samples);
        Assert.NotNull(sample.AdditionalFault);
        Assert.Null(sample.State);
        var output = "";
        Assert.False(capture.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException(), () => null,
            text => output = text, _ => { }));
        using var report = JsonDocument.Parse(output);
        Assert.False(report.RootElement.GetProperty("collectionComplete").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Binding_only_without_focus_observations_is_explicitly_incomplete_even_when_functional_verdict_passes()
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        channel.Probe(child, () => channel.PublishBinding(child.Snapshot.Binding!));
        var output = "";
        Assert.False(Bound(OpeningFocusCapture.Role.Parent).EmitOnce(OpeningFocusCapture.Outcome.Passed, null,
            () => channel.Read(Environment.ProcessId), text => output = text, _ => { }));
        using var report = JsonDocument.Parse(output);
        Assert.Equal("Passed", report.RootElement.GetProperty("functionalOutcome").GetString());
        Assert.False(report.RootElement.GetProperty("collectionComplete").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Rejected_cross_thread_probe_cannot_clear_an_existing_owned_probe()
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        var activeInside = -1;
        channel.Probe(child, () =>
        {
            channel.PublishBinding(child.Snapshot.Binding!);
            var rejected = Task.Run(() => channel.Probe(child, () =>
                throw new InvalidOperationException("This callback must not execute")));
            Assert.True(rejected.Wait(TimeSpan.FromSeconds(2)));
            activeInside = view.ReadInt32(16);
        });
        Assert.Equal(1, activeInside);
        Assert.Equal(1, child.Snapshot.DiagnosticFaultCount);
        Assert.False(channel.Read(Environment.ProcessId).Complete);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void False_native_predicate_stays_false_when_diagnostic_read_fails_and_messages_are_not_retained()
    {
        var capture = Bound(OpeningFocusCapture.Role.Parent);
        var calls = 0;
        Assert.False(capture.ObservePredicate(() => { calls++; return false; },
            () => throw new IOException("Private Person/note diagnostic text")));
        Assert.Equal(1, calls);
        var sample = Assert.Single(capture.Snapshot.Samples);
        Assert.False(sample.Predicate);
        Assert.Null(sample.ProviderFault);
        Assert.NotNull(sample.AdditionalFault);
        Assert.False(capture.Snapshot.Complete);
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(capture.Snapshot, OpeningFocusCapture.Json));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Additional_read_runs_outside_capture_lock_and_records_real_cost_and_producer_clock()
    {
        var capture = Bound(OpeningFocusCapture.Role.Parent);
        Assert.True(capture.ObservePredicate(() => true, () =>
        {
            var other = Task.Run(() => capture.Phase(OpeningFocusCapture.Boundary.BeforeRelease));
            Assert.True(other.Wait(TimeSpan.FromSeconds(2)));
            Thread.SpinWait(1000);
            return new(Enabled: true, Focusable: true);
        }));
        var report = capture.Snapshot;
        Assert.Equal(2, report.Samples.Length);
        Assert.True(report.AdditionalReadTicks > 0);
        Assert.True(report.PredicateTicks > 0);
        Assert.True(report.RecordingTicks > 0);
        Assert.Equal(Stopwatch.Frequency, report.Binding!.Frequency);
        Assert.Equal(Environment.ProcessId, report.Binding.ProcessId);
        Assert.All(report.Samples, sample => Assert.True(sample.Timestamp >= report.Binding.StartedTimestamp));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Invalid_provenance_and_hash_failure_are_explicit_and_never_serialise_invalid_environment_text()
    {
        var capture = OpeningFocusCapture.Create(OpeningFocusCapture.Role.Parent, "Private fixture",
            "Private SHA", "Private run", null, () => throw new IOException("Private hash path"));
        var report = capture.Snapshot;
        Assert.False(report.Complete);
        Assert.False(report.Binding!.Complete);
        Assert.Null(report.Binding.Revision);
        Assert.Null(report.Binding.RunId);
        Assert.Null(report.Binding.Fixture);
        Assert.Null(report.Binding.ProductAssemblySha256);
        Assert.Equal(OpeningFocusCapture.FaultStage.Hash, report.LastFaultStage);
        Assert.Equal(1, report.DiagnosticFaultCount);
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(report, OpeningFocusCapture.Json));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Shared_section_transports_owned_immutable_prefix_and_marks_active_probe_incomplete_without_retry()
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        channel.Probe(child, () =>
        {
            channel.PublishBinding(child.Snapshot.Binding!);
            channel.Publish(child.Capture(OpeningFocusCapture.Signal.KeyboardGot,
                OpeningFocusCapture.Boundary.Restored, () => new(
                    Logical: OpeningFocusCapture.Subject.Search, Keyboard: OpeningFocusCapture.Subject.Copy)));
            Assert.False(channel.Read(Environment.ProcessId).Complete);
        });
        var read = channel.Read(Environment.ProcessId);
        Assert.True(read.Complete);
        Assert.True(read.InclusiveProbeTicks > 0);
        Assert.True(read.ReadTicks > 0);
        Assert.Equal(Digest, read.Binding!.ProductAssemblySha256);
        var sample = Assert.Single(read.Samples);
        Assert.Equal(OpeningFocusCapture.Subject.Search, sample.State!.Logical);
        Assert.Equal(OpeningFocusCapture.Subject.Copy, sample.State.Keyboard);
        Assert.False(channel.Read(Environment.ProcessId + 1).Complete);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Corrupt_section_length_and_overflow_are_bounded_incomplete_not_passing_capture()
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        channel.Probe(child, () =>
        {
            channel.PublishBinding(child.Snapshot.Binding!);
            for (var i = 0; i < OpeningFocusCapture.Capacity + 3; i++)
                channel.Publish(child.Phase(OpeningFocusCapture.Boundary.FocusWait));
        });
        var read = channel.Read(Environment.ProcessId);
        Assert.False(read.Complete);
        Assert.Equal(OpeningFocusCapture.Capacity, read.Samples.Length);
        Assert.Equal(3, read.Overflow);
        view.Write(64, int.MaxValue);
        var corrupt = channel.Read(Environment.ProcessId);
        Assert.False(corrupt.Complete);
        Assert.NotNull(corrupt.ReadFault);
        Assert.Empty(corrupt.Samples);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Output_failure_attempts_one_artifact_preserves_functional_verdict_and_reports_sanitised_failure()
    {
        var capture = Bound(OpeningFocusCapture.Role.Parent);
        var original = new TimeoutException("Original focus failure");
        var writes = 0;
        var status = new List<string>();
        bool Emit() => capture.EmitOnce(OpeningFocusCapture.Outcome.Failed, original, () => null,
            _ => { writes++; throw new IOException("Private output path"); }, status.Add);
        Assert.False(Emit());
        Assert.False(Emit());
        Assert.Equal(1, writes);
        Assert.Contains("functional=Failed collectionComplete=false", Assert.Single(status));
        Assert.DoesNotContain("Private", status[0]);
        Assert.False(capture.Snapshot.Complete);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Matching_producer_hash_and_binding_are_required_separately_from_original_verdict()
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        channel.Probe(child, () =>
        {
            channel.PublishBinding(child.Snapshot.Binding!);
            channel.Publish(child.Phase(OpeningFocusCapture.Boundary.Constructed));
        });
        var parent = Bound(OpeningFocusCapture.Role.Parent);
        Assert.False(parent.ObservePredicate(() => false, () => null));
        var outputs = new List<string>();
        var statuses = new List<string>();
        Assert.True(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException("Private original"),
            () => channel.Read(Environment.ProcessId), outputs.Add, statuses.Add));
        using var report = JsonDocument.Parse(Assert.Single(outputs));
        Assert.True(report.RootElement.GetProperty("collectionComplete").GetBoolean());
        Assert.Equal("Failed", report.RootElement.GetProperty("functionalOutcome").GetString());
        Assert.DoesNotContain("Private", outputs[0]);
        var mismatched = OpeningFocusCapture.Create(OpeningFocusCapture.Role.Parent, Fixture,
            OpeningFocusCapture.FunctionalBase, "46203586218", "1", () => new string('0', 64));
        Assert.True(mismatched.ObservePredicate(() => true, () => null));
        Assert.False(mismatched.EmitOnce(OpeningFocusCapture.Outcome.Passed, null,
            () => channel.Read(Environment.ProcessId), _ => { }, _ => { }));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Fixed_capacity_reports_every_overflow_instead_of_claiming_complete_capture()
    {
        var capture = new OpeningFocusCapture();
        for (var i = 0; i < OpeningFocusCapture.Capacity + 7; i++)
            capture.Phase(OpeningFocusCapture.Boundary.FocusWait);
        Assert.Equal(OpeningFocusCapture.Capacity, capture.Phases.Length);
        Assert.Equal(7, capture.OverflowCount);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Original_predicate_exception_survives_additional_diagnostic_failure_without_replay()
    {
        var capture = new OpeningFocusCapture();
        var original = new InvalidOperationException("Original provider failure");
        var predicateCalls = 0;
        var diagnosticCalls = 0;
        Assert.Same(original, Assert.Throws<InvalidOperationException>(() => capture.ObservePredicate(() =>
        {
            predicateCalls++;
            throw original;
        }, () =>
        {
            diagnosticCalls++;
            throw new ArgumentException("Private diagnostic context");
        })));
        Assert.Equal(1, predicateCalls);
        Assert.Equal(1, diagnosticCalls);
        Assert.Equal(1, capture.DiagnosticFaultCount);
    }
}
