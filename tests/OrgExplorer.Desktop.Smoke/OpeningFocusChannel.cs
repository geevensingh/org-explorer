using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class OpeningFocusChannel(MemoryMappedViewAccessor view)
{
    private const int Magic = 0x171F0C05;
    private const int HeaderBytes = 64;
    private const int SlotBytes = 2048;
    internal const int Bytes = HeaderBytes + (OpeningFocusCapture.Capacity + 1) * SlotBytes;
    private int writerThread;
    private int probeDepth;
    private int published;
    private long probeTicks;
    internal sealed record ReadResult(OpeningFocusCapture.Binding? Binding,
        OpeningFocusCapture.Sample[] Samples, int CountBefore, int CountAfter, int Overflow, int Faults,
        bool ProbeActiveBefore, bool ProbeActiveAfter, long InclusiveProbeTicks,
        long ReadTicks, OpeningFocusCapture.Fault? ReadFault)
    {
        internal bool Complete => Binding?.Complete == true && CountBefore == CountAfter &&
            !ProbeActiveBefore && !ProbeActiveAfter && Overflow == 0 && Faults == 0 && ReadFault is null;
    }

    internal void Initialize()
    {
        if (view.Capacity != Bytes) throw new InvalidOperationException("Unexpected owned focus section size.");
        view.Write(0, Magic);
    }

    // Only the owned fixture's WPF thread publishes. Immutable slots are never overwritten.
    internal void Probe(OpeningFocusCapture capture, Action record)
    {
        var started = Stopwatch.GetTimestamp();
        var entered = false;
        try
        {
            if (writerThread == 0) writerThread = Environment.CurrentManagedThreadId;
            if (writerThread != Environment.CurrentManagedThreadId || view.ReadInt32(0) != Magic)
                throw new InvalidOperationException("Invalid focus producer or section protocol.");
            probeDepth++;
            entered = true;
            view.Write(16, 1);
            record();
        }
        catch (Exception error)
        {
            capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error);
        }
        finally
        {
            try
            {
                view.Write(8, checked((int)capture.OverflowCount));
                view.Write(12, checked((int)capture.DiagnosticFaultCount));
                view.Write(24, Interlocked.Add(ref probeTicks, Stopwatch.GetTimestamp() - started));
                Thread.MemoryBarrier();
                if (entered)
                {
                    probeDepth--;
                    view.Write(16, probeDepth == 0 ? 0 : 1);
                }
            }
            catch (Exception error) { capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error); }
        }
    }

    internal void PublishBinding(OpeningFocusCapture.Binding binding) => WriteSlot(0, binding);

    internal void Publish(OpeningFocusCapture.Sample? sample)
    {
        if (sample is null) return;
        if (sample.Sequence != published || published == OpeningFocusCapture.Capacity)
            throw new InvalidOperationException("Focus sequence is not a bounded immutable prefix.");
        WriteSlot(published + 1, sample);
        Thread.MemoryBarrier();
        view.Write(4, ++published);
    }

    private void WriteSlot<T>(int slot, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, OpeningFocusCapture.Json);
        if (bytes.Length > SlotBytes - sizeof(int))
            throw new InvalidOperationException("Focus record exceeds the fixed transport slot.");
        var offset = HeaderBytes + slot * SlotBytes;
        view.WriteArray(offset + sizeof(int), bytes, 0, bytes.Length);
        Thread.MemoryBarrier();
        view.Write(offset, bytes.Length);
    }

    internal ReadResult Read(int expectedProcessId)
    {
        var started = Stopwatch.GetTimestamp();
        var countBefore = 0;
        var countAfter = 0;
        var overflow = 0;
        var faults = 0;
        var activeBefore = false;
        var activeAfter = false;
        long ticks = 0;
        OpeningFocusCapture.Binding? binding = null;
        List<OpeningFocusCapture.Sample> samples = [];
        OpeningFocusCapture.Fault? failure = null;
        try
        {
            if (view.Capacity != Bytes || view.ReadInt32(0) != Magic)
                throw new InvalidOperationException("Invalid focus section header.");
            activeBefore = view.ReadInt32(16) != 0;
            countBefore = view.ReadInt32(4);
            if (countBefore is < 0 or > OpeningFocusCapture.Capacity)
                throw new InvalidOperationException("Invalid focus section count.");
            var candidateBinding = ReadSlot<OpeningFocusCapture.Binding>(0);
            if (candidateBinding?.Complete != true || candidateBinding.ProcessId != expectedProcessId ||
                candidateBinding.Producer != OpeningFocusCapture.Role.Fixture)
                throw new InvalidOperationException("Focus section producer binding does not match the owned fixture.");
            binding = candidateBinding;
            samples = new(countBefore);
            for (var i = 0; i < countBefore; i++)
            {
                var sample = ReadSlot<OpeningFocusCapture.Sample>(i + 1) ??
                    throw new InvalidOperationException("Focus prefix has an unpublished slot.");
                if (sample.Sequence != i || !sample.Valid(binding))
                    throw new InvalidOperationException("Focus prefix has invalid required sample data.");
                samples.Add(sample);
            }
            countAfter = view.ReadInt32(4);
            activeAfter = view.ReadInt32(16) != 0;
            overflow = view.ReadInt32(8);
            faults = view.ReadInt32(12);
            ticks = view.ReadInt64(24);
            if (countAfter is < 0 or > OpeningFocusCapture.Capacity || overflow < 0 || faults < 0 || ticks < 0)
                throw new InvalidOperationException("Invalid focus section counters.");
        }
        catch (Exception error) { failure = OpeningFocusCapture.Fault.From(error); }
        return new(binding, samples.ToArray(), countBefore, countAfter, overflow, faults, activeBefore, activeAfter,
            ticks, Stopwatch.GetTimestamp() - started, failure);
    }

    private T? ReadSlot<T>(int slot) where T : class
    {
        var offset = HeaderBytes + slot * SlotBytes;
        var length = view.ReadInt32(offset);
        if (length == 0) return null;
        if (length is < 0 or > SlotBytes - sizeof(int))
            throw new InvalidOperationException("Invalid focus slot length.");
        var bytes = new byte[length];
        view.ReadArray(offset + sizeof(int), bytes, 0, bytes.Length);
        if (view.ReadInt32(offset) != length)
            throw new InvalidOperationException("Focus slot changed during observation.");
        return JsonSerializer.Deserialize<T>(bytes, OpeningFocusCapture.Json);
    }
}
