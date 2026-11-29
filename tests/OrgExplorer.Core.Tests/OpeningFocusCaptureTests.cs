using OrgExplorer.Desktop.Smoke;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class OpeningFocusCaptureTests
{
    private const string Fixture = "OrgExplorer-Opening-10000000000040008000000000000001";
    private const string Digest = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
    private static OpeningFocusCapture Bound(OpeningFocusCapture.Role role) =>
        OpeningFocusCapture.Create(role, Fixture, OpeningFocusCapture.FunctionalBase, "46203586218", "1", () => Digest);
    private static OpeningFocusCapture.State NativeSearchState() =>
        new(Enabled: true, Focusable: true, Offscreen: false, Bounds: new(20, 20, 300, 30), BoundsEmpty: false);
    private static OpeningFocusCapture.State FixtureFocusState() => new(Enabled: true, Focusable: true,
        Visible: true, WindowActive: true, OpeningVisible: false, Logical: OpeningFocusCapture.Subject.Search,
        Keyboard: OpeningFocusCapture.Subject.Copy, EventSource: OpeningFocusCapture.Subject.Copy);
    private static OpeningFocusTerminal.Report Ended(OpeningFocusCapture child)
    {
        var wire = "";
        OpeningFocusTerminal.FinishChild(child, [], value => wire = value);
        var terminal = new OpeningFocusTerminal();
        terminal.ObserveAsync(new StringReader(wire + "\n")).GetAwaiter().GetResult();
        return terminal.Snapshot with { ExitCode = 0 };
    }

    private sealed class FaultingResource(Action disposing) : IDisposable
    {
        public void Dispose()
        {
            disposing();
            throw new IOException("Private child disposal path/Person/note");
        }
    }

        private sealed class HeldTerminalReader : TextReader
        {
            internal TaskCompletionSource<int> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
                new(End.Task);
        }

        private sealed class FailedTerminalReader : TextReader
        {
            public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(new IOException("Private child stream error"));
        }

        [Fact]
        [Trait("Category", "Runner")]
        public async Task Unfinished_or_faulted_child_observation_is_visible_without_adding_a_terminal_wait()
        {
            using var held = new HeldTerminalReader();
            var terminal = new OpeningFocusTerminal();
            var reading = terminal.ObserveAsync(held);
            Assert.False(reading.IsCompleted);
            Assert.Equal(OpeningFocusTerminal.Observation.Pending, terminal.Snapshot.Observation);
            Assert.False(terminal.Snapshot.Complete);
            held.End.SetResult(0);
            await reading.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(OpeningFocusTerminal.Observation.Ended, terminal.Snapshot.Observation);
            Assert.False(terminal.Snapshot.Complete);
            var failed = new OpeningFocusTerminal();
            await failed.ObserveAsync(new FailedTerminalReader());
            Assert.Equal(OpeningFocusTerminal.Observation.Faulted, failed.Snapshot.Observation);
            Assert.NotNull(failed.Snapshot.ReadFault);
            Assert.DoesNotContain("Private", JsonSerializer.Serialize(failed.Snapshot, OpeningFocusCapture.Json));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        [Trait("Category", "Runner")]
        public void Missing_substantive_parent_or_fixture_state_is_rejected_with_other_valid_evidence(bool parentMissing)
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
                    OpeningFocusCapture.Boundary.Restored, () => parentMissing
                        ? FixtureFocusState() : FixtureFocusState() with { WindowActive = null }));
            });
            var parent = Bound(OpeningFocusCapture.Role.Parent);
            Assert.False(parent.ObservePredicate(() => false, () => parentMissing
                ? NativeSearchState() with { BoundsEmpty = null } : NativeSearchState()));
            Assert.False(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException(),
                () => channel.Read(Environment.ProcessId), _ => { }, _ => { }, () => Ended(child)));
        }

        [Fact]
        [Trait("Category", "Runner")]
        public void Original_provider_fault_is_substantive_failure_evidence_not_a_fabricated_false_result()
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
                    OpeningFocusCapture.Boundary.Restored, FixtureFocusState));
            });
            var parent = Bound(OpeningFocusCapture.Role.Parent);
            var original = new InvalidOperationException("Private original provider context");
            Assert.Same(original, Assert.Throws<InvalidOperationException>(() =>
                parent.ObservePredicate(() => throw original, () => null)));
            var sample = Assert.Single(parent.Snapshot.Samples);
            Assert.Null(sample.Predicate);
            Assert.NotNull(sample.ProviderFault);
            var output = "";
            Assert.True(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, original,
                () => channel.Read(Environment.ProcessId), value => output = value, _ => { }, () => Ended(child)));
            Assert.DoesNotContain("Private", output);
        }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Delivered_terminal_line_followed_by_output_failure_cannot_mask_known_child_exit_status()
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
                OpeningFocusCapture.Boundary.Restored, FixtureFocusState));
        });
        var wire = "";
        Assert.False(OpeningFocusTerminal.FinishChild(child, [], value =>
        {
            wire = value;
            throw new IOException("Private failure after terminal delivery");
        }));
        Assert.Equal(1, child.Snapshot.DiagnosticFaultCount);
        var terminal = new OpeningFocusTerminal();
        await terminal.ObserveAsync(new StringReader(wire + "\n"));
        Assert.Equal(0, terminal.Snapshot.Message!.DiagnosticFaultCount);
        var parent = Bound(OpeningFocusCapture.Role.Parent);
        Assert.False(parent.ObservePredicate(() => false, NativeSearchState));
        Assert.False(parent.EmitOnce(OpeningFocusCapture.Outcome.Passed, null,
            () => channel.Read(Environment.ProcessId), _ => { }, _ => { },
            () => terminal.Snapshot with { ExitCode = OpeningFocusTerminal.OutputFailureExitCode }));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Owned_child_disposal_fault_reaches_bounded_terminal_observer_after_disposal_without_private_output()
    {
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        var disposed = false;
        var wire = "";
        OpeningFocusTerminal.FinishChild(child, [new FaultingResource(() => disposed = true)], text => wire = text);
        Assert.True(disposed);
        Assert.DoesNotContain("Private", wire);
        var terminal = new OpeningFocusTerminal();
        await terminal.ObserveAsync(new StringReader(wire + "\n"));
        var report = terminal.Snapshot;
        Assert.Equal(OpeningFocusTerminal.Observation.Ended, report.Observation);
        Assert.NotNull(report.Message);
        Assert.Equal(1, report.Message.DiagnosticFaultCount);
        Assert.Equal("System.IO.IOException", report.Message.LastDiagnosticFault!.Type);
        Assert.False(report.Complete);
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(report, OpeningFocusCapture.Json));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Terminal_stream_requires_eof_and_drops_bounded_private_or_oversized_output()
    {
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        var wire = "";
        OpeningFocusTerminal.FinishChild(child, [], text => wire = text);
        var terminal = new OpeningFocusTerminal();
        Assert.Equal(OpeningFocusTerminal.Observation.Unavailable, terminal.Snapshot.Observation);
        await terminal.ObserveAsync(new StringReader("Private raw stderr\n" +
            OpeningFocusTerminal.Prefix + new string('x', OpeningFocusTerminal.MaximumLineCharacters + 50) +
            "\n" + wire + "\n"));
        var report = terminal.Snapshot;
        Assert.Equal(OpeningFocusTerminal.Observation.Ended, report.Observation);
        Assert.NotNull(report.Message);
        Assert.Equal(1, report.Overflow);
        Assert.True(report.DiscardedLines >= 1);
        Assert.False(report.Complete);
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(report, OpeningFocusCapture.Json));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Terminal_output_failure_is_unpublished_not_a_passing_terminal_confirmation()
    {
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        var writes = 0;
        Assert.False(OpeningFocusTerminal.FinishChild(child, [], _ =>
        {
            writes++;
            throw new IOException("Private child stderr failure");
        }));
        Assert.Equal(1, writes);
        Assert.Equal(1, child.Snapshot.DiagnosticFaultCount);
        var terminal = new OpeningFocusTerminal();
        await terminal.ObserveAsync(new StringReader(""));
        Assert.Equal(OpeningFocusTerminal.Observation.Ended, terminal.Snapshot.Observation);
        Assert.Null(terminal.Snapshot.Message);
        Assert.False(terminal.Snapshot.Complete);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Late_owned_child_fault_after_published_prefix_cannot_emit_a_complete_final_collection()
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
                OpeningFocusCapture.Boundary.Restored, FixtureFocusState));
        });
        Assert.True(channel.Read(Environment.ProcessId).Complete);
        child.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, new IOException("Private disposal path"));
        var parent = Bound(OpeningFocusCapture.Role.Parent);
        Assert.False(parent.ObservePredicate(() => false, NativeSearchState));
        var output = "";
        var status = "";
        Assert.False(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException(),
            () => channel.Read(Environment.ProcessId), value => output = value, value => status = value,
            () => Ended(child)));
        using var report = JsonDocument.Parse(output);
        Assert.False(report.RootElement.GetProperty("collectionComplete").GetBoolean());
        Assert.Contains("collectionComplete=False", status);
        Assert.DoesNotContain("Private", output);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Phase_only_fixture_prefix_and_null_parent_state_are_not_substantive_focus_observations()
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
        Assert.False(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException(),
            () => channel.Read(Environment.ProcessId), _ => { }, _ => { }, () => Ended(child)));
    }

    [Theory]
    [InlineData("Timestamp", false)]
    [InlineData("ThreadId", false)]
    [InlineData("Signal", false)]
    [InlineData("PredicateTicks", false)]
    [InlineData("AdditionalReadTicks", false)]
    [InlineData("StartedTimestamp", true)]
    [InlineData("UtcAnchor", true)]
    [InlineData("HashTicks", true)]
    [InlineData("Frequency", true)]
    [InlineData("ProcessId", true)]
    [InlineData("ProductAssemblySha256", true)]
    [InlineData("RunId", true)]
    [InlineData("Fixture", true)]
    [Trait("Category", "Runner")]
    public void Missing_required_sample_or_binding_fields_are_not_deserialised_as_passing_defaults(
        string missing, bool binding)
    {
        using var section = MemoryMappedFile.CreateNew(null, OpeningFocusChannel.Bytes);
        using var view = section.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
        var channel = new OpeningFocusChannel(view);
        channel.Initialize();
        var child = Bound(OpeningFocusCapture.Role.Fixture);
        OpeningFocusCapture.Sample? sample = null;
        channel.Probe(child, () =>
        {
            channel.PublishBinding(child.Snapshot.Binding!);
            sample = child.Capture(OpeningFocusCapture.Signal.KeyboardGot,
                OpeningFocusCapture.Boundary.Restored, FixtureFocusState);
            channel.Publish(sample);
        });
        var node = JsonSerializer.SerializeToNode(binding ? (object)child.Snapshot.Binding! : sample!,
            OpeningFocusCapture.Json)!.AsObject();
        Assert.True(node.Remove(missing));
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        var offset = binding ? 64 : 2112;
        view.WriteArray(offset + 4, bytes, 0, bytes.Length);
        view.Write(offset, bytes.Length);
        var read = channel.Read(Environment.ProcessId);
        Assert.False(read.Complete);
        Assert.NotNull(read.ReadFault);
    }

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
                OpeningFocusCapture.Boundary.Restored, FixtureFocusState));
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
            channel.Publish(child.Capture(OpeningFocusCapture.Signal.KeyboardGot,
                OpeningFocusCapture.Boundary.Restored, FixtureFocusState));
        });
        var parent = Bound(OpeningFocusCapture.Role.Parent);
        Assert.False(parent.ObservePredicate(() => false, NativeSearchState));
        var outputs = new List<string>();
        var statuses = new List<string>();
        Assert.True(parent.EmitOnce(OpeningFocusCapture.Outcome.Failed, new TimeoutException("Private original"),
            () => channel.Read(Environment.ProcessId), outputs.Add, statuses.Add, () => Ended(child)));
        using var report = JsonDocument.Parse(Assert.Single(outputs));
        Assert.True(report.RootElement.GetProperty("collectionComplete").GetBoolean());
        Assert.Equal("Failed", report.RootElement.GetProperty("functionalOutcome").GetString());
        Assert.DoesNotContain("Private", outputs[0]);
        var mismatched = OpeningFocusCapture.Create(OpeningFocusCapture.Role.Parent, Fixture,
            OpeningFocusCapture.FunctionalBase, "46203586218", "1", () => new string('0', 64));
        Assert.True(mismatched.ObservePredicate(() => true, NativeSearchState));
        Assert.False(mismatched.EmitOnce(OpeningFocusCapture.Outcome.Passed, null,
            () => channel.Read(Environment.ProcessId), _ => { }, _ => { }, () => Ended(child)));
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
