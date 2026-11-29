using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Reading175;

// Only fixed primitive records cross the process boundary. No strings or provider objects.
internal sealed unsafe class PrimitiveCollector : IDisposable
{
    internal const int HeaderSize = 256, RecordSize = 64, ThreadLimit = 64, CapacityLimit = 131072;
    private const long Magic = 17520261129;
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly ThreadLocal<State> thread = new(() => new());
    private readonly int capacity;
    private byte* memory;
    private bool disposed;

    [StructLayout(LayoutKind.Sequential, Size = RecordSize)]
    internal struct Record
    {
        public long Version, Sequence, Ticks, Span, Parent;
        public int Site, Kind, ThreadId, HResult;
        public long Value;
    }

    internal sealed class State
    {
        internal int Slot = -1;
        internal long Span;
        internal int Site;
        internal bool FalseSeen;
    }

    internal sealed record Snapshot(long Frequency, long UtcTicks, long ClockBeforeTicks, long ClockAfterTicks,
        int ProcessId, string SessionTag, int RuntimeMajor, int RuntimeMinor, int RuntimeBuild, int RuntimeRevision,
        int ProcessArchitecture, long Attempted,
        long Overflow, long RecordedOverflow, long Races, long ThreadOverflow, long ProbeTicks, long MaxProbeTicks,
        long ProbeCalls, long TornRecords, long OutstandingPublicationRaces, long StackReconciliationRaces,
        bool ProducerChangedDuringRead, long ReadStartedTicks,
        long ReadFinishedTicks, Record[] Events, Record[] Active, Record[] UnreturnedEntries)
    {
        public bool Complete => Overflow == 0 && Races == 0 && ThreadOverflow == 0 && TornRecords == 0 &&
            OutstandingPublicationRaces == 0 && StackReconciliationRaces == 0 && !ProducerChangedDuringRead;
    }

    internal PrimitiveCollector(string path, int capacity = 65536, Guid sessionTag = default)
    {
        if (capacity is < 1 or > CapacityLimit) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
            file.SetLength(HeaderSize + (ThreadLimit + capacity) * RecordSize);
        mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
        view = mapping.CreateViewAccessor();
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        memory = pointer + view.PointerOffset;
        Long(0) = Magic;
        Long(8) = capacity;
        Long(16) = Stopwatch.Frequency;
        Long(120) = Stopwatch.GetTimestamp();
        Long(24) = DateTimeOffset.UtcNow.UtcTicks;
        Long(128) = Stopwatch.GetTimestamp();
        Long(32) = Environment.ProcessId;
        Long(160) = Environment.Version.Major;
        Long(168) = Environment.Version.Minor;
        Long(176) = Environment.Version.Build;
        Long(184) = Environment.Version.Revision;
        Long(192) = (int)RuntimeInformation.ProcessArchitecture;
        var tag = sessionTag.ToByteArray();
        Long(200) = BitConverter.ToInt64(tag, 0);
        Long(208) = BitConverter.ToInt64(tag, 8);
    }

    private ref long Long(int offset) => ref *(long*)(memory + offset);
    private ref Record At(int index) => ref *(Record*)(memory + HeaderSize + index * RecordSize);

    internal Scope Enter(int site)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var started = Stopwatch.GetTimestamp();
        var state = thread.Value!;
        if (state.Slot == -1)
        {
            var slot = Interlocked.Increment(ref Long(104)) - 1;
            state.Slot = slot < ThreadLimit ? (int)slot : -2;
            if (state.Slot == -2) Interlocked.Increment(ref Long(72));
        }
        var previous = state.Span;
        var previousSite = state.Site;
        var previousFalse = state.FalseSeen;
        var span = Interlocked.Increment(ref Long(112));
        state.Span = span;
        state.Site = site;
        state.FalseSeen = false;
        var record = New(site, 1, span, previous);
        Publish(record);
        Active(state, record);
        var scope = new Scope(this, state, span, previous, previousSite, previousFalse, Environment.CurrentManagedThreadId);
        Meter(started);
        return scope;
    }

    internal bool Guard(int site, bool value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (value) return value;
        var started = Stopwatch.GetTimestamp();
        var state = thread.Value!;
        if (!state.FalseSeen)
        {
            state.FalseSeen = true;
            Publish(New(site, 4, state.Span, 0));
        }
        Meter(started);
        return value;
    }

    internal int ProductId(int value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var started = Stopwatch.GetTimestamp();
        if (Interlocked.Exchange(ref Long(152), value) != value)
        {
            var record = New(0, 6, thread.Value!.Span, 0);
            record.Value = value;
            Publish(record);
        }
        Meter(started);
        return value;
    }

    private static Record New(int site, int kind, long span, long parent, int hResult = 0) => new()
    {
        Ticks = Stopwatch.GetTimestamp(), Span = span, Parent = parent, Site = site,
        Kind = kind, ThreadId = Environment.CurrentManagedThreadId, HResult = hResult
    };

    private void Publish(Record record)
    {
        var sequence = Interlocked.Increment(ref Long(40));
        if (sequence > capacity)
        {
            Interlocked.Increment(ref Long(48));
            return;
        }
        record.Sequence = sequence;
        Store(ref At(ThreadLimit + (int)sequence - 1), record);
    }

    private static void Store(ref Record target, Record value)
    {
        var version = Interlocked.Increment(ref target.Version);
        target.Sequence = value.Sequence;
        target.Ticks = value.Ticks;
        target.Span = value.Span;
        target.Parent = value.Parent;
        target.Site = value.Site;
        target.Kind = value.Kind;
        target.ThreadId = value.ThreadId;
        target.HResult = value.HResult;
        target.Value = value.Value;
        Volatile.Write(ref target.Version, version + 1);
    }

    private void Active(State state, Record record)
    {
        if (state.Slot >= 0) Store(ref At(state.Slot), record);
    }

    private void Meter(long started)
    {
        var ticks = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref Long(80), ticks);
        Interlocked.Increment(ref Long(96));
        long maximum;
        do { maximum = Interlocked.Read(ref Long(88)); }
        while (ticks > maximum && Interlocked.CompareExchange(ref Long(88), ticks, maximum) != maximum);
    }

    internal sealed class Scope : IDisposable
    {
        private readonly PrimitiveCollector owner;
        private readonly State state;
        private readonly long span, previous;
        private readonly int previousSite, threadId;
        private readonly bool previousFalse;
        private int hResult;
        private long value = -1;
        private bool fault, ended;

        internal Scope(PrimitiveCollector owner, State state, long span, long previous, int previousSite,
            bool previousFalse, int threadId)
        {
            this.owner = owner; this.state = state; this.span = span; this.previous = previous;
            this.previousSite = previousSite; this.previousFalse = previousFalse; this.threadId = threadId;
        }

        internal void Fault(int value) { hResult = value; fault = true; }
        internal void Returned(bool present, bool? boolean)
        {
            value = boolean.HasValue ? (boolean.Value ? 2 : 3) : present ? 1 : 0;
        }
        internal void ReturnedVoid() { value = 4; }

        public void Dispose()
        {
            if (ended || owner.disposed) return;
            ended = true;
            var started = Stopwatch.GetTimestamp();
            if (threadId != Environment.CurrentManagedThreadId || state.Span != span)
            {
                Interlocked.Increment(ref owner.Long(64));
                owner.Meter(started);
                return;
            }
            var returned = New(state.Site, fault ? 3 : 2, span, previous, hResult);
            returned.Value = value;
            owner.Publish(returned);
            state.Span = previous;
            state.Site = previousSite;
            state.FalseSeen = previousFalse;
            owner.Active(state, New(previousSite, previous == 0 ? 0 : 1, previous, 0));
            owner.Meter(started);
        }
    }

    internal static Snapshot Read(string path)
    {
        var started = Stopwatch.GetTimestamp();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, false);
        using var input = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        long ReadLong(int offset) => input.ReadInt64(offset);
        var capacity = ReadLong(8);
        if (ReadLong(0) != Magic || capacity is < 1 or > CapacityLimit ||
            file.Length != HeaderSize + (ThreadLimit + capacity) * RecordSize ||
            ReadLong(16) <= 0 || ReadLong(24) <= 0 || ReadLong(32) <= 0 || ReadLong(160) <= 0 ||
            ReadLong(128) < ReadLong(120))
            throw new InvalidDataException("Invalid bounded primitive transport.");
        var attempted = ReadLong(40);
        var probeCalls = ReadLong(96);
        var spanReservations = ReadLong(112);
        var recordedOverflow = ReadLong(48);
        if (attempted < 0 || spanReservations < 0 || recordedOverflow < 0)
            throw new InvalidDataException("Invalid primitive publication counters.");
        long torn = 0;
        Record? ReadRecord(int index)
        {
            var offset = HeaderSize + index * RecordSize;
            var before = input.ReadInt64(offset);
            Thread.MemoryBarrier();
            input.Read(offset, out Record record);
            Thread.MemoryBarrier();
            var after = input.ReadInt64(offset);
            if ((before & 1) != 0 || before != after || before == 0 && record.Kind != 0)
            { torn++; return null; }
            return record;
        }
        var active = Enumerable.Range(0, ThreadLimit).Select(ReadRecord)
            .Where(record => record.HasValue && record.Value.Span != 0).Select(record => record!.Value).ToArray();
        var events = Enumerable.Range(0, (int)Math.Min(attempted, capacity))
            .Select(index => ReadRecord(ThreadLimit + index))
            .Where(record => record.HasValue && record.Value.Version != 0)
            .Select(record => record!.Value).ToArray();
        if (events.Length != Math.Min(attempted, capacity)) torn++;
        var returnedSpans = events.Where(e => e.Kind is 2 or 3).Select(e => e.Span).ToHashSet();
        var outstandingRaces = active.LongCount(e => returnedSpans.Contains(e.Span));
        var stacks = new Dictionary<int, List<Record>>();
        var enteredSpans = new HashSet<long>();
        long stackRaces = 0;
        foreach (var record in events)
        {
            if (record.Kind is 4 or 6) continue;
            if (record.ThreadId <= 0 || record.Span <= 0 || record.Kind is not (1 or 2 or 3))
            { stackRaces++; continue; }
            if (!stacks.TryGetValue(record.ThreadId, out var stack))
                stacks.Add(record.ThreadId, stack = []);
            if (record.Kind == 1)
            {
                if (!enteredSpans.Add(record.Span)) { stackRaces++; continue; }
                if (record.Parent != (stack.Count == 0 ? 0 : stack[^1].Span)) stackRaces++;
                stack.Add(record);
            }
            else if (stack.Count == 0 || stack[^1].Span != record.Span)
                stackRaces++;
            else
            {
                if (stack[^1].Parent != record.Parent || stack[^1].Site != record.Site) stackRaces++;
                stack.RemoveAt(stack.Count - 1);
            }
        }
        if (spanReservations != enteredSpans.Count) stackRaces++;
        var activeThreads = active.GroupBy(record => record.ThreadId).ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var (threadId, stack) in stacks)
        {
            if (stack.Count == 0) continue;
            if (!activeThreads.TryGetValue(threadId, out var slots) || slots.Length != 1 ||
                slots[0].Kind != 1 || slots[0].Span != stack[^1].Span || slots[0].Site != stack[^1].Site)
                stackRaces++;
        }
        foreach (var (threadId, slots) in activeThreads)
            if (!stacks.TryGetValue(threadId, out var stack) || stack.Count == 0)
                stackRaces++;
        var unreturned = stacks.Values.SelectMany(stack => stack).OrderBy(record => record.Sequence).ToArray();
        var changed = attempted != ReadLong(40) || probeCalls != ReadLong(96) || spanReservations != ReadLong(112) ||
            recordedOverflow != ReadLong(48);
        var tag = new byte[16];
        input.ReadArray(200, tag, 0, tag.Length);
        return new(ReadLong(16), ReadLong(24), ReadLong(120), ReadLong(128), (int)ReadLong(32),
            new Guid(tag).ToString("N"),
            (int)ReadLong(160), (int)ReadLong(168), (int)ReadLong(176), (int)ReadLong(184), (int)ReadLong(192),
            attempted, Math.Max(recordedOverflow, Math.Max(0, attempted - capacity)), recordedOverflow,
            ReadLong(64), ReadLong(72), ReadLong(80), ReadLong(88), probeCalls, torn, outstandingRaces, stackRaces, changed, started,
            Stopwatch.GetTimestamp(), events, active, unreturned);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        view.Flush();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        memory = null;
        view.Dispose();
        mapping.Dispose();
        thread.Dispose();
    }
}
