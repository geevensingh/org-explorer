using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyNoteChronologyProtocol(Type windowType, string root)
    {
        var factory = windowType.Assembly.GetType("OrgExplorer.Desktop.NativeNoteChronology", throwOnError: true)!
            .GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<INoteSaveObserver?>>();
        var previousFlag = Environment.GetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY");
        var previousNonce = Environment.GetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE");
        var previousResults = Environment.GetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY");
        var client = noteChronology ?? throw new InvalidOperationException("Protocol checks require explicit fixture bindings.");
        try
        {
            Environment.SetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY", null);
            for (var warmup = 0; warmup < 100; warmup++)
                if (factory() is not null || NativeNoteChronologyClient.Prepare("missing-no-hash.exe") is not null)
                    throw new InvalidOperationException("Default mode created diagnostics.");
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var sample = 0; sample < 1000; sample++)
                if (factory() is not null || NativeNoteChronologyClient.Prepare("missing-no-hash.exe") is not null)
                    throw new InvalidOperationException("Default mode created diagnostics.");
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (allocated != 0) throw new InvalidOperationException($"Default diagnostic guards allocated {allocated} bytes.");
            Environment.SetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY", "1");
            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", "bad");
            try { factory(); throw new InvalidDataException("Invalid nonce was admitted."); }
            catch (InvalidOperationException) { }
            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", previousNonce);
            var observer = factory() ?? throw new InvalidOperationException("Explicit observer was not created.");
            var snapshot = client.Read(Environment.ProcessId, invisible: true).GetAwaiter().GetResult();
            var refusals = 0;
            foreach (var field in new[] { "nonce", "revision", "runId", "runAttempt", "workingDirectory",
                "desktopDllSha256", "workflowDllSha256", "actorExeSha256" })
            {
                var changed = JsonNode.Parse(snapshot.GetRawText())!.AsObject();
                changed[field] = "mismatch";
                try { client.Validate(System.Text.Json.JsonSerializer.SerializeToElement(changed), Environment.ProcessId, true); }
                catch (InvalidDataException) { refusals++; continue; }
                throw new InvalidOperationException("A mismatched snapshot binding was accepted: " + field);
            }
            foreach (var field in new[] { "processId", "timestampFrequency", "snapshotTimestamp", "capacity" })
            {
                var changed = JsonNode.Parse(snapshot.GetRawText())!.AsObject();
                changed[field] = -1;
                try { client.Validate(System.Text.Json.JsonSerializer.SerializeToElement(changed), Environment.ProcessId, true); }
                catch (InvalidDataException) { refusals++; continue; }
                throw new InvalidOperationException("A mismatched numeric snapshot binding was accepted: " + field);
            }
            var missing = JsonNode.Parse(snapshot.GetRawText())!.AsObject();
            missing.Remove("complete");
            try { client.Validate(System.Text.Json.JsonSerializer.SerializeToElement(missing), Environment.ProcessId, true); }
            catch (InvalidDataException) { refusals++; }
            if (refusals != 13) throw new InvalidOperationException("Missing completeness was accepted.");
            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", "local-causal-capture");
            _ = factory()!;
            var results = Path.GetFullPath(Path.Combine(".ci-results", "investigation",
                "note-chronology-contract-capture-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(results);
            Environment.SetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY", results);
            var capturedClient = NativeNoteChronologyClient.Prepare(Path.ChangeExtension(windowType.Assembly.Location, ".exe"))!;
            capturedClient.CaptureTeardown(Environment.ProcessId, invisible: true);
            using var captured = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(
                Path.Combine(results, $"native-note-chronology-{Environment.ProcessId}.json")));
            var receipt = captured.RootElement;
            if (!receipt.GetProperty("complete").GetBoolean() ||
                receipt.GetProperty("kernelServerProcessId").GetInt32() != Environment.ProcessId ||
                receipt.GetProperty("captureTriggerStage").GetString() != "existing-StopApplication-pre-Kill" ||
                receipt.GetProperty("snapshotReceivedTimestamp").GetInt64() < receipt.GetProperty("captureStartedTimestamp").GetInt64() ||
                receipt.GetProperty("accepting").GetBoolean() || receipt.GetProperty("baselineEligible").GetBoolean() ||
                receipt.GetProperty("releaseEligible").GetBoolean())
                throw new InvalidOperationException("Actual bounded artifact lost its kernel PID/stage/clock/isolation binding.");

            var workspace = Path.Combine(root, "protocol-workspace");
            using var store = ApplicationWorkflow.CreateFileBacked();
            if (!store.OpenWorkspace(workspace) || !store.ApplyImport(store.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000104",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                """).Id))
                throw new InvalidOperationException(store.Status);
            var note = store.CreateTeamNote("owner@example.com", "Protocol preservation", "# Exact unchanged writing")!;
            var basis = store.BeginNoteDraft(NoteScope.Team, note.OwnerEmail, note.Id)!;
            var observation = NoteSaveObservation.Capture("capacity-probe", basis, note.Title, note.Markdown);
            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", "local-causal-overflow");
            var overflow = factory()!;
            for (var index = 0; index < 4100; index++) overflow.ObserveNoteSave(observation);
            var overflowClient = NativeNoteChronologyClient.Prepare(Path.ChangeExtension(windowType.Assembly.Location, ".exe"))!;
            var overflowSnapshot = overflowClient.Read(Environment.ProcessId, true).GetAwaiter().GetResult();
            if (overflowSnapshot.GetProperty("complete").GetBoolean() ||
                overflowSnapshot.GetProperty("events").GetArrayLength() != 4096 ||
                overflowSnapshot.GetProperty("overflow").GetInt32() != 4)
                throw new InvalidOperationException("Overflow did not stay bounded and explicitly incomplete.");

            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", "local-causal-read-only");
            _ = factory()!;
            using (var pipe = new NamedPipeClientStream(".", $"org-explorer-note-local-causal-read-only-{Environment.ProcessId}",
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                pipe.ConnectAsync(cancellation.Token).GetAwaiter().GetResult();
                pipe.WriteAsync(Encoding.UTF8.GetBytes("exit\n"), cancellation.Token).AsTask().GetAwaiter().GetResult();
                if (pipe.ReadAsync(new byte[1], cancellation.Token).AsTask().GetAwaiter().GetResult() != 0)
                    throw new InvalidOperationException("The read-only endpoint admitted a command.");
            }
            var absentClient = NativeNoteChronologyClient.Prepare(Path.ChangeExtension(windowType.Assembly.Location, ".exe"))!;
            var waiting = Stopwatch.StartNew();
            try { absentClient.Read(Environment.ProcessId, true).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { refusals++; }
            if (refusals != 14) throw new InvalidOperationException("A consumed endpoint admitted a second request.");
            using var independent = ApplicationWorkflow.CreateFileBacked();
            if (!independent.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                independent.BeginNoteDraft(NoteScope.Team, note.OwnerEmail, note.Id)?.Markdown != note.Markdown)
                throw new InvalidOperationException("Snapshot requests changed real writing.");
            Console.WriteLine($"PASS: chronology protocol default allocated={allocated}; bindingRefusals=13; overflow=4096/4 incomplete; " +
                $"non-snapshot verb rejected; consumed endpoint timeout={waiting.Elapsed.TotalMilliseconds:F1}ms; real writing independently unchanged; no native window.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY", previousFlag);
            Environment.SetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE", previousNonce);
            Environment.SetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY", previousResults);
        }
    }
}
