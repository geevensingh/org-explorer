using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class OpeningFocusTerminal
{
    internal const string Prefix = OpeningFocusCapture.Prefix + "-terminal ";
    internal const int MaximumLineCharacters = 2048;
    internal const int OutputFailureExitCode = 171;
    internal enum Observation { Unavailable, Pending, Ended, Faulted }
    internal sealed record Message([property: JsonRequired] int SchemaVersion,
        [property: JsonRequired] OpeningFocusCapture.Binding Binding, [property: JsonRequired] long Timestamp,
        [property: JsonRequired] int ThreadId, [property: JsonRequired] long DiagnosticFaultCount,
        [property: JsonRequired] long OverflowCount, [property: JsonRequired] OpeningFocusCapture.FaultStage? LastFaultStage,
        [property: JsonRequired] OpeningFocusCapture.Fault? LastDiagnosticFault)
    {
        internal bool Valid => SchemaVersion == 1 && Binding?.Complete == true &&
            Binding.Producer == OpeningFocusCapture.Role.Fixture && Timestamp >= Binding.StartedTimestamp &&
            ThreadId > 0 && DiagnosticFaultCount >= 0 && OverflowCount >= 0 &&
            (DiagnosticFaultCount == 0 ? LastFaultStage is null && LastDiagnosticFault is null :
                LastFaultStage is not null && Enum.IsDefined(LastFaultStage.Value) && LastDiagnosticFault?.Valid == true);
    }
    internal sealed record Report(Observation Observation, Message? Message, long DiscardedLines,
        long Overflow, long Duplicates, OpeningFocusCapture.Fault? ReadFault, long Frequency,
        long StartedTimestamp, long ObservedTimestamp, int ReaderThreadId, long ReadElapsedTicks, long ParsingTicks,
        int? ExitCode = null)
    {
        internal bool Complete => Observation == Observation.Ended && Message?.Valid == true &&
            Message.DiagnosticFaultCount == 0 && Message.OverflowCount == 0 &&
            DiscardedLines == 0 && Overflow == 0 && Duplicates == 0 && ReadFault is null &&
            ExitCode == 0 && Frequency == Stopwatch.Frequency && StartedTimestamp > 0 &&
            ObservedTimestamp >= StartedTimestamp && ReaderThreadId > 0 && ReadElapsedTicks >= 0 && ParsingTicks >= 0;
    }
    private readonly object gate = new();
    private Observation observation;
    private Message? message;
    private OpeningFocusCapture.Fault? readFault;
    private long discarded, overflow, duplicates, started, ended, parsingTicks;
    private int readerThreadId;
    internal Report Snapshot
    {
        get
        {
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                return new(observation, message, discarded, overflow, duplicates, readFault,
                    Stopwatch.Frequency, started, now, readerThreadId,
                    started == 0 ? 0 : (ended == 0 ? now : ended) - started, parsingTicks);
            }
        }
    }

    internal async Task ObserveAsync(TextReader reader)
    {
        lock (gate)
        {
            if (observation != Observation.Unavailable)
                throw new InvalidOperationException("The owned child stream can be observed only once.");
            started = Stopwatch.GetTimestamp();
            readerThreadId = Environment.CurrentManagedThreadId;
            observation = Observation.Pending;
        }
        var chunk = new char[128];
        var line = new char[MaximumLineCharacters];
        var length = 0;
        var dropping = false;
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(chunk.AsMemory()).ConfigureAwait(false);
                var parseStarted = Stopwatch.GetTimestamp();
                lock (gate) { readerThreadId = Environment.CurrentManagedThreadId; }
                if (count == 0)
                {
                    lock (gate)
                    {
                        if (length > 0 || dropping) discarded++;
                        ended = Stopwatch.GetTimestamp();
                        observation = Observation.Ended;
                    }
                    break;
                }
                for (var i = 0; i < count; i++)
                {
                    var character = chunk[i];
                    if (character == '\n')
                    {
                        if (dropping || length < Prefix.Length)
                            lock (gate) { discarded++; }
                        else ReadLine(line, length);
                        length = 0;
                        dropping = false;
                    }
                    else if (character != '\r' && !dropping)
                    {
                        if (length == line.Length)
                        {
                            dropping = true;
                            lock (gate) { overflow++; }
                        }
                        else
                        {
                            line[length] = character;
                            if (length < Prefix.Length && character != Prefix[length]) dropping = true;
                            length++;
                        }
                    }
                }
                lock (gate) { parsingTicks += Stopwatch.GetTimestamp() - parseStarted; }
            }
        }
        catch (Exception error)
        {
            var fault = OpeningFocusCapture.Fault.From(error);
            lock (gate)
            {
                readFault = fault;
                ended = Stopwatch.GetTimestamp();
                observation = Observation.Faulted;
            }
        }
    }

    private void ReadLine(char[] line, int length)
    {
        try
        {
            var candidate = JsonSerializer.Deserialize<Message>(
                new string(line, Prefix.Length, length - Prefix.Length), OpeningFocusCapture.Json);
            if (candidate?.Valid != true)
                throw new InvalidOperationException("Invalid owned child terminal data.");
            lock (gate)
            {
                if (message is null) message = candidate;
                else duplicates++;
            }
        }
        catch (Exception error)
        {
            var fault = OpeningFocusCapture.Fault.From(error);
            lock (gate) { discarded++; readFault = fault; }
        }
    }

    internal static bool FinishChild(OpeningFocusCapture capture, IDisposable?[] resources, Action<string> write)
    {
        foreach (var resource in resources)
            try { resource?.Dispose(); }
            catch (Exception error) { capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error); }
        try
        {
            var report = capture.Snapshot;
            var terminal = new Message(1, report.Binding!, Stopwatch.GetTimestamp(),
                Environment.CurrentManagedThreadId, report.DiagnosticFaultCount, report.OverflowCount,
                report.LastFaultStage, report.LastDiagnosticFault);
            var line = Prefix + JsonSerializer.Serialize(terminal, OpeningFocusCapture.Json);
            if (line.Length > MaximumLineCharacters)
                throw new InvalidOperationException("Owned child terminal exceeds the bounded line.");
            write(line);
            return true;
        }
        catch (Exception error)
        {
            capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Emit, error);
            return false;
        }
    }
}
