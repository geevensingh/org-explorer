using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class OpeningFocusCapture
{
    internal const string Prefix = "DEBUG-171-focus";
    internal const string FunctionalBase = "d104c6bc3d2149f871c17a8f8833d2c02de046e3";
    internal const int Capacity = 256;
    internal enum Role { Parent, Fixture }
    internal enum Boundary { Constructed, FirstFrame, BeforeRelease, Restored, FocusWait, Outcome }
    internal enum Signal { Phase, Poll, Activated, Deactivated, OpeningVisibility, LogicalGot, LogicalLost, KeyboardGot, KeyboardLost }
    internal enum Subject { Search, Copy, OtherOwned, Outside }
    internal enum Outcome { Passed, Failed, Interrupted }
    internal enum FaultStage { Hash, AdditionalRead, Record, Transport, Emit }
    internal sealed record Fault([property: JsonRequired] string Type, [property: JsonRequired] int HResult)
    {
        internal bool Valid => Type is { Length: > 0 and <= 128 };
        internal static Fault From(Exception error)
        {
            var type = error.GetType().FullName ?? error.GetType().Name;
            return new(type[..Math.Min(128, type.Length)], error.HResult);
        }
    }
    internal sealed record Rectangle(double X, double Y, double Width, double Height);
    internal sealed record State(bool? Enabled = null, bool? Focusable = null, bool? Offscreen = null,
        Rectangle? Bounds = null, bool? WindowActive = null, bool? OpeningVisible = null,
        Subject? Logical = null, Subject? Keyboard = null, Subject? EventSource = null,
        bool? Visible = null, bool? BoundsEmpty = null);
    internal sealed record Sample([property: JsonRequired] long Sequence,
        [property: JsonRequired] long Timestamp, [property: JsonRequired] int ThreadId,
        [property: JsonRequired] Signal Signal, [property: JsonRequired] Boundary Boundary,
        [property: JsonRequired] bool? Predicate, [property: JsonRequired] State? State,
        [property: JsonRequired] Fault? ProviderFault, [property: JsonRequired] Fault? AdditionalFault,
        [property: JsonRequired] long PredicateTicks, [property: JsonRequired] long AdditionalReadTicks)
    {
        internal bool Valid(Binding producer) => Sequence >= 0 && Timestamp >= producer.StartedTimestamp &&
            ThreadId > 0 && PredicateTicks >= 0 && AdditionalReadTicks >= 0 &&
            Enum.IsDefined(Signal) && Enum.IsDefined(Boundary) &&
            (ProviderFault is null || ProviderFault.Valid) && (AdditionalFault is null || AdditionalFault.Valid) &&
            (Signal == Signal.Poll
                ? producer.Producer == Role.Parent && Predicate.HasValue != (ProviderFault is not null) &&
                    (NativeState(State) || ProviderFault is not null || AdditionalFault is not null)
                : Predicate is null && ProviderFault is null &&
                    (Signal == Signal.Phase || FixtureState(State) || AdditionalFault is not null));
    }
    internal sealed record Binding([property: JsonRequired] string? Revision,
        [property: JsonRequired] string? RunId, [property: JsonRequired] string? RunAttempt,
        [property: JsonRequired] string? Fixture, [property: JsonRequired] Role Producer,
        [property: JsonRequired] int ProcessId, [property: JsonRequired] string? ProductAssemblySha256,
        [property: JsonRequired] long Frequency, [property: JsonRequired] long StartedTimestamp,
        [property: JsonRequired] DateTimeOffset UtcAnchor, [property: JsonRequired] long HashTicks)
    {
        internal bool Complete => Hex(Revision, 40, 64) is not null && Number(RunId) is not null &&
            Number(RunAttempt) is not null && ValidFixture(Fixture) && Hex(ProductAssemblySha256, 64) is not null &&
            Enum.IsDefined(Producer) && ProcessId > 0 && Frequency == Stopwatch.Frequency &&
            StartedTimestamp > 0 && UtcAnchor != default && HashTicks >= 0;
    }
    internal sealed record Report(Binding? Binding, Sample[] Samples, long OverflowCount,
        long DiagnosticFaultCount, FaultStage? LastFaultStage, Fault? LastDiagnosticFault,
        long ProviderFaultCount, long PredicateTicks, long AdditionalReadTicks, long RecordingTicks)
    {
        internal bool Complete => Binding?.Complete == true && OverflowCount == 0 && DiagnosticFaultCount == 0;
    }
    internal static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    private static string? Hex(string? value, params int[] lengths) =>
        value is not null && lengths.Contains(value.Length) && value.All(Uri.IsHexDigit) ? value : null;
    private static string? Number(string? value) => value is { Length: > 0 and <= 32 } &&
        value.All(character => character is >= '0' and <= '9') ? value : null;
    private static bool ValidFixture(string? fixture) => fixture is not null &&
        fixture.StartsWith("OrgExplorer-Opening-", StringComparison.Ordinal) &&
        Guid.TryParseExact(fixture["OrgExplorer-Opening-".Length..], "N", out _);
    private static bool NativeState(State? state) => state is
        { Enabled: not null, Focusable: not null, Offscreen: not null, BoundsEmpty: not null } &&
        (state.BoundsEmpty == true ? state.Bounds is null : state.Bounds is { } bounds &&
            double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
            double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height));
    private static bool FixtureState(State? state) => state is
        { Enabled: not null, Focusable: not null, Visible: not null, WindowActive: not null,
            OpeningVisible: not null, Logical: not null, Keyboard: not null, EventSource: not null } &&
        Enum.IsDefined(state.Logical.Value) && Enum.IsDefined(state.Keyboard.Value) &&
        Enum.IsDefined(state.EventSource.Value);
    private readonly object gate = new();
    private readonly Sample?[] samples = new Sample?[Capacity];
    private readonly Binding? binding;
    private int count;
    private long overflow, diagnosticFaults, providerFaults, predicateTicks, additionalTicks, recordingTicks;
    private Fault? lastFault;
    private FaultStage? lastFaultStage;
    private int emitted;

    internal OpeningFocusCapture(Binding? binding = null) => this.binding = binding;
    internal long DiagnosticFaultCount => Interlocked.Read(ref diagnosticFaults);
    internal long OverflowCount => Interlocked.Read(ref overflow);
    internal Boundary[] Phases => Snapshot.Samples.Where(sample => sample.Signal == Signal.Phase)
        .Select(sample => sample.Boundary).ToArray();
    internal Report Snapshot
    {
        get
        {
            lock (gate)
                return new(binding, samples.Take(count).Select(sample => sample!).ToArray(),
                    Interlocked.Read(ref overflow), Interlocked.Read(ref diagnosticFaults), lastFaultStage, lastFault,
                    Interlocked.Read(ref providerFaults), Interlocked.Read(ref predicateTicks),
                    Interlocked.Read(ref additionalTicks), Interlocked.Read(ref recordingTicks));
        }
    }

    internal static OpeningFocusCapture Create(Role role, string fixture, string? revision, string? runId,
        string? attempt, Func<string> hash)
    {
        var validFixture = ValidFixture(fixture);
        var started = Stopwatch.GetTimestamp();
        string? digest = null;
        Exception? failure = null;
        try { digest = Hex(hash(), 64); }
        catch (Exception error) { failure = error; }
        var capture = new OpeningFocusCapture(new(Hex(revision, 40, 64), Number(runId), Number(attempt),
            validFixture ? fixture : null, role, Environment.ProcessId, digest, Stopwatch.Frequency,
            Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp() - started));
        if (failure is not null) capture.DiagnosticFault(FaultStage.Hash, failure);
        return capture;
    }

    internal void DiagnosticFault(FaultStage stage, Exception error)
    {
        var fault = Fault.From(error);
        Interlocked.Increment(ref diagnosticFaults);
        lock (gate) { lastFault = fault; lastFaultStage = stage; }
    }

    internal Sample? Phase(Boundary boundary) => Capture(Signal.Phase, boundary, () => null);

    internal Sample? Capture(Signal signal, Boundary boundary, Func<State?> read) =>
        Record(signal, boundary, null, null, 0, read);

    internal bool ObservePredicate(Func<bool> predicate, Func<State?> observeAdditionalState,
        Action<Sample?>? publish = null)
    {
        bool? result = null;
        Fault? original = null;
        var started = Stopwatch.GetTimestamp();
        try { return (result = predicate()).Value; }
        catch (Exception error)
        {
            original = Fault.From(error);
            Interlocked.Increment(ref providerFaults);
            throw;
        }
        finally
        {
            var duration = Stopwatch.GetTimestamp() - started;
            var sample = Record(Signal.Poll, Boundary.FocusWait, result, original, duration, observeAdditionalState);
            if (publish is not null)
                try { publish(sample); }
                catch (Exception error) { DiagnosticFault(FaultStage.Transport, error); }
        }
    }

    private Sample? Record(Signal signal, Boundary boundary, bool? predicate, Fault? original,
        long originalTicks, Func<State?> read)
    {
        var started = Stopwatch.GetTimestamp();
        State? state = null;
        Fault? additional = null;
        try
        {
            state = read();
            if (state?.Bounds is { } bounds && (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)))
                throw new InvalidOperationException("Nonfinite diagnostic geometry.");
        }
        catch (Exception error)
        {
            state = null;
            additional = Fault.From(error);
            DiagnosticFault(FaultStage.AdditionalRead, error);
        }
        var readTicks = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref predicateTicks, originalTicks);
        Interlocked.Add(ref additionalTicks, readTicks);
        var appendStarted = Stopwatch.GetTimestamp();
        try
        {
            lock (gate)
            {
                if (count == Capacity) { Interlocked.Increment(ref overflow); return null; }
                var sample = new Sample(count, Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId,
                    signal, boundary, predicate, state, original, additional, originalTicks, readTicks);
                samples[count++] = sample;
                return sample;
            }
        }
        catch (Exception error) { DiagnosticFault(FaultStage.Record, error); return null; }
        finally { Interlocked.Add(ref recordingTicks, Stopwatch.GetTimestamp() - appendStarted); }
    }

    internal bool EmitOnce(Outcome verdict, Exception? original, Func<OpeningFocusChannel.ReadResult?> readFixture,
        Action<string> write, Action<string> status, Func<OpeningFocusTerminal.Report?>? readTerminal = null)
    {
        if (Interlocked.Exchange(ref emitted, 1) != 0) return false;
        var started = Stopwatch.GetTimestamp();
        try
        {
            OpeningFocusChannel.ReadResult? fixture = null;
            try { fixture = readFixture(); }
            catch (Exception error) { DiagnosticFault(FaultStage.Transport, error); }
            OpeningFocusTerminal.Report? terminal = null;
            try { terminal = readTerminal?.Invoke(); }
            catch (Exception error) { DiagnosticFault(FaultStage.Transport, error); }
            var parent = Snapshot;
            var child = fixture;
            var parentSampleSchemaComplete = parent.Binding?.Complete == true &&
                parent.Samples.All(sample => sample.Valid(parent.Binding));
            var focusObservationPresent = parentSampleSchemaComplete &&
                parent.Samples.Any(sample => sample.Signal == Signal.Poll);
            var fixtureObservationPresent = child?.Binding?.Complete == true &&
                child.Samples.Any(sample => sample.Signal != Signal.Phase && FixtureState(sample.State));
            var terminalObservationComplete = terminal?.Complete == true && child?.Binding is not null &&
                terminal.Message?.Binding == child.Binding;
            var complete = focusObservationPresent && fixtureObservationPresent &&
                terminalObservationComplete && parent.Complete && child?.Complete == true &&
                child.Binding?.Revision == parent.Binding?.Revision &&
                child.Binding?.RunId == parent.Binding?.RunId &&
                child.Binding?.RunAttempt == parent.Binding?.RunAttempt &&
                child.Binding?.Fixture == parent.Binding?.Fixture &&
                child.Binding?.ProductAssemblySha256 == parent.Binding?.ProductAssemblySha256;
            write(JsonSerializer.Serialize(new
            {
                prefix = Prefix, schemaVersion = 2, functionalBase = FunctionalBase,
                functionalOutcome = verdict, functionalFault = original is null ? null : Fault.From(original),
                collectionComplete = complete, focusObservationPresent, fixtureObservationPresent,
                parentSampleSchemaComplete, terminalObservationComplete,
                emissionConfirmationRequired = true, parent, fixture, terminal,
                interpretation = "Published-prefix observations, not atomic state or producer quiescence. " +
                    "Diagnostic read, recording, hash and transport costs perturb execution; no time is deducted."
            }, Json));
            status($"{Prefix} functional={verdict} collectionComplete={complete} " +
                $"emitTicks={Stopwatch.GetTimestamp() - started} frequency={Stopwatch.Frequency}");
            return complete;
        }
        catch (Exception error)
        {
            DiagnosticFault(FaultStage.Emit, error);
            try
            {
                status($"{Prefix} functional={verdict} collectionComplete=false outputFault=" +
                    $"{error.GetType().Name} hResult={error.HResult} emitTicks={Stopwatch.GetTimestamp() - started} " +
                    $"frequency={Stopwatch.Frequency}");
            }
            catch (Exception fallback) { DiagnosticFault(FaultStage.Emit, fallback); }
            return false;
        }
    }
}
