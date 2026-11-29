using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;

namespace Reading175;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["hold-fixture", var heldPath])
        {
            using var producer = new PrimitiveCollector(heldPath, 32);
            using var request = producer.Enter(175);
            File.WriteAllText(heldPath + ".ready", "");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (args is ["overlay", var root, var tools])
        {
            Preparation.Apply(root, tools);
            return 0;
        }
        if (args is ["snapshot", var transport, var output])
        {
            var snapshot = PrimitiveCollector.Read(transport);
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, snapshot, new JsonSerializerOptions { IncludeFields = true });
            return snapshot.Complete ? 0 : 2;
        }
        if (args is ["self-test"])
        {
            var path = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var producer = new PrimitiveCollector(path, 16, Guid.Parse("17500000-0000-4000-8000-000000000001")))
                {
                    var request = producer.Enter(12);
                    producer.Guard(13, false);
                    producer.Guard(13, false);
                    var returned = producer.Enter(14);
                    returned.Dispose();
                    // The original watchdog may terminate a producer before this scope returns.
                    GC.KeepAlive(request);
                }
                var result = PrimitiveCollector.Read(path);
                Require(result.Events.Select(e => e.Kind).SequenceEqual([1, 4, 1, 2]),
                    "One first false guard, no replay, and unchanged return boundaries.");
                Require(result.Active.Single().Site == 12, "An interrupted request survives producer exit.");
                Require(result.Frequency == Stopwatch.Frequency && result.ProcessId == Environment.ProcessId,
                    "Producer clocks and actual process binding.");
                Require(result.SessionTag == "17500000000040008000000000000001",
                    "An independently bound collection nonce cannot be substituted with stale transport.");
                Console.WriteLine("PASS: primitive boundaries and interrupted request persist without UI.");
            }
            finally { File.Delete(path); }
            var bounded = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var producer = new PrimitiveCollector(bounded, 2))
                {
                    using var first = producer.Enter(1);
                    using var second = producer.Enter(2);
                    producer.Guard(3, false);
                }
                var result = PrimitiveCollector.Read(bounded);
                Require(result.Events.Length == 2 && result.Overflow == 3 && !result.Complete,
                    "Overflow is explicit and storage remains bounded.");
                using (var stream = new FileStream(bounded, FileMode.Open, FileAccess.Write))
                {
                    stream.Position = PrimitiveCollector.HeaderSize + PrimitiveCollector.ThreadLimit * PrimitiveCollector.RecordSize;
                    stream.Write(BitConverter.GetBytes(3L));
                }
                Require(PrimitiveCollector.Read(bounded).TornRecords > 0,
                    "A kill during publication cannot produce success-shaped evidence.");
                Require(result.ProbeCalls == 5 && result.ProbeTicks >= result.MaxProbeTicks,
                    "Measured producer recording overhead remains explicit.");
                Console.WriteLine("PASS: fixed transport limits, torn publication and measured probe cost.");
            }
            finally { File.Delete(bounded); }
            var faults = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var producer = new PrimitiveCollector(faults, 32))
                {
                    var original = new IOException("Private text must never enter primitive evidence.");
                    try { ProbeCall.Run<int>(producer, 21, () => throw original); }
                    catch (IOException error) { Require(ReferenceEquals(error, original), "Original exception identity."); }
                    var calls = 0;
                    Require(ProbeCall.Run(producer, 22, () => { calls++; return 42; }) == 42 && calls == 1,
                        "Original request runs once with its unchanged result.");
                    Require(!ProbeCall.Run(producer, 25, () => false), "False provider return remains false.");
                    Require(ProbeCall.Run<object?>(producer, 26, () => null) is null, "Null provider return remains null.");
                    producer.ProductId(12345);
                    producer.ProductId(12345);
                    var first = producer.Enter(23);
                    var second = producer.Enter(24);
                    first.Dispose();
                    second.Dispose();
                }
                var result = PrimitiveCollector.Read(faults);
                Require(result.Events.Any(e => e.Site == 21 && e.Kind == 3 && e.HResult == unchecked((int)0x80131620)),
                    "Fault retains only primitive HResult, not private messages.");
                Require(result.Races == 1 && !result.Complete, "Unbalanced scope race is explicit.");
                Require(result.Events.Count(e => e.Kind == 6 && e.Value == 12345) == 1,
                    "Only observed original process IDs, with bounded duplicate suppression.");
                Console.WriteLine("PASS: original results/exceptions preserved; scope races remain incomplete.");
                Require(result.Events.Any(e => e.Site == 25 && e.Kind == 2 && e.Value == 3) &&
                    result.Events.Any(e => e.Site == 26 && e.Kind == 2 && e.Value == 0),
                    "Only original boolean/null return states are retained.");
                using (var stream = new FileStream(faults, FileMode.Open, FileAccess.Write))
                {
                    // Simulate termination between a completed return record and its slot restoration.
                    stream.Position = PrimitiveCollector.HeaderSize + 60 * PrimitiveCollector.RecordSize;
                    stream.Write(BitConverter.GetBytes(2L));
                    stream.Position += 16;
                    stream.Write(BitConverter.GetBytes(result.Events.First(e => e.Kind == 2).Span));
                }
                Require(PrimitiveCollector.Read(faults).OutstandingPublicationRaces == 1,
                    "A stale active slot after a returned request is explicit, not an at-kill provider claim.");
            }
            finally { File.Delete(faults); }
            var unavailable = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(unavailable, "");
            try
            {
                var session = ProbeSession.Open(unavailable, (_, _) => throw new IOException("private writer failure"));
                Require(session.Producer is null && session.OpenHResult != 0 && session.ReportFailed,
                    "Unavailable transport and failed fallback output are explicit, never retries.");
                Require(ProbeCall.Run(session.Producer, 1, () => 42) == 42,
                    "Diagnostic transport failure cannot replace an original functional result.");
                Console.WriteLine("PASS: transport/output faults preserve the original action outcome.");
            }
            finally { File.Delete(unavailable); }
            var concurrent = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var producer = new PrimitiveCollector(concurrent, 512))
                {
                    var workers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
                    {
                        for (var i = 0; i < 100; i++)
                        {
                            using var scope = producer.Enter(31);
                        }
                    })).ToArray();
                    foreach (var worker in workers) worker.Start();
                    foreach (var worker in workers) worker.Join();
                }
                var result = PrimitiveCollector.Read(concurrent);
                Require(result.Complete && result.Events.Length == 400 && result.Active.Length == 0 &&
                    result.Events.Where(e => e.Kind == 1).Select(e => e.Span).Distinct().Count() == 200,
                    "Parallel producers publish unique matched boundaries without clobbering.");
            }
            finally { File.Delete(concurrent); }
            var threads = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var producer = new PrimitiveCollector(threads, 256))
                    for (var i = 0; i < 65; i++)
                    {
                        var worker = new Thread(() => { using var scope = producer.Enter(32); });
                        worker.Start();
                        worker.Join();
                    }
                var result = PrimitiveCollector.Read(threads);
                Require(result.ThreadOverflow == 1 && !result.Complete, "Thread-slot exhaustion is explicit.");
                Console.WriteLine("PASS: parallel publication and fixed thread-slot exhaustion.");
            }
            finally { File.Delete(threads); }
            const string originalSource = """
                class Program {
                  static bool Await(System.Func<bool> condition) {
                    while (true) { if (condition()) return true; }
                  }
                  static bool Read(Control window) {
                    return window.FindFirst(1).Current.IsEnabled && window.Current.Name == "untouched";
                  }
                }
                """;
            var overlay = new Overlay("fixture.cs");
            var rewritten = overlay.Apply(originalSource);
            Require(rewritten.Contains("ReadingProbe.Call") && rewritten.Contains("ReadingProbe.Guard"),
                "Existing provider calls and original guards have observable boundaries.");
            Require(Overlay.Remove(rewritten) == Overlay.Normalize(originalSource),
                "Removing observation-only wrappers restores every original token.");
            Require(overlay.Sites.All(s => s.Line > 0 && s.Path == "fixture.cs") &&
                overlay.Sites.Any(s => s.Kind == "method"),
                "Source-bound fixed numeric sites, not captured control names or values.");
            Console.WriteLine("PASS: source-preserving overlay wraps existing calls/guards without replay.");
            var scratch = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(scratch, "eng"));
            Directory.CreateDirectory(Path.Combine(scratch, "tests", "OrgExplorer.Desktop.Smoke"));
            try
            {
                File.WriteAllText(Path.Combine(scratch, "eng", "Run-CiLane.ps1"), "invalid original runner");
                var rejected = false;
                try { Preparation.Apply(scratch, AppContext.BaseDirectory); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected && File.ReadAllText(Path.Combine(scratch, "eng", "Run-CiLane.ps1")) == "invalid original runner",
                    "Runner identity/anchors fail closed before mutation.");
                Console.WriteLine("PASS: unrecognized original runner cannot be instrumented.");
            }
            finally { Directory.Delete(scratch, true); }
            var killed = Path.Combine(Path.GetTempPath(), "reading175-" + Guid.NewGuid().ToString("N"));
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { typeof(Program).Assembly.Location, "hold-fixture", killed })
                start.ArgumentList.Add(argument);
            using (var child = Process.Start(start)!)
            {
                try
                {
                    var wait = Stopwatch.StartNew();
                    while (!File.Exists(killed + ".ready") && !child.HasExited && wait.Elapsed < TimeSpan.FromSeconds(10))
                        Thread.Sleep(10);
                    Require(File.Exists(killed + ".ready"), "Owned non-UI producer must reach its real held request.");
                    child.Kill(true);
                    child.WaitForExit();
                    var result = PrimitiveCollector.Read(killed);
                    Require(result.Complete && result.Active.Single().Site == 175 &&
                        result.ProcessId == child.Id && result.ClockAfterTicks >= result.ClockBeforeTicks,
                        "A real original-style process kill leaves bounded request state and producer clock binding.");
                    Console.WriteLine("PASS: persisted request survives actual owned-process termination, no UI.");
                }
                finally
                {
                    if (!child.HasExited) { child.Kill(true); child.WaitForExit(); }
                    File.Delete(killed);
                    File.Delete(killed + ".ready");
                }
            }
            return 0;
        }
        throw new ArgumentException("Use self-test.");
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
