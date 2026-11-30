using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

internal sealed class NativeNoteChronology : INoteSaveObserver
{
    private const int Capacity = 4096;
    private readonly object gate = new();
    private readonly NoteSaveObservation?[] events = new NoteSaveObservation[Capacity];
    private readonly Dictionary<int, NoteSaveObservation> submissions = [];
    private readonly Dictionary<int, NoteSaveObservation> coreRequests = [];
    private readonly Dictionary<int, NoteSaveObservation> notifications = [];
    private readonly string nonce, revision, runId, attempt, desktopHash, workflowHash, executableHash, cwd;
    private readonly DateTimeOffset deadline;
    private int count, overflow, bindingFailures, uncoveredCoreRequests;

    internal static NativeNoteChronology? Create()
    {
        if (Environment.GetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY") != "1") return null;
        var nonce = Environment.GetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE");
        var revision = Environment.GetEnvironmentVariable("GITHUB_SHA");
        var runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT");
        if (Environment.GetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE") != "1" ||
            nonce is null || !Regex.IsMatch(nonce, "^[a-z0-9-]{8,64}$") ||
            revision is null || !Regex.IsMatch(revision, "^[0-9a-f]{40}$") ||
            runId is null || !Regex.IsMatch(runId, "^[1-9][0-9]*$") ||
            attempt is null || !Regex.IsMatch(attempt, "^[1-9][0-9]*$") ||
            !DateTimeOffset.TryParseExact(Environment.GetEnvironmentVariable("SCALE_DEADLINE_AT"),
                "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var deadline))
            throw new InvalidOperationException("Note chronology requires explicit flag, nonce, source/run/attempt and original deadline.");
        return new(nonce, revision, runId, attempt, deadline);
    }

    private NativeNoteChronology(string nonce, string revision, string runId, string attempt, DateTimeOffset deadline)
    {
        this.nonce = nonce;
        this.revision = revision;
        this.runId = runId;
        this.attempt = attempt;
        this.deadline = deadline;
        cwd = Directory.GetCurrentDirectory();
        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        desktopHash = Hash(typeof(MainWindow).Assembly.Location);
        workflowHash = Hash(typeof(WorkspaceViewModel).Assembly.Location);
        executableHash = Hash(Environment.ProcessPath ?? throw new InvalidOperationException("Actor executable is unavailable."));
        var pipe = new NamedPipeServerStream($"org-explorer-note-{nonce}-{Environment.ProcessId}",
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        new Thread(() => Serve(pipe)) { IsBackground = true, Name = "Opt-in note chronology snapshot" }.Start();
    }

    public NoteSaveObservation? CurrentNotification
    {
        get { lock (gate) return notifications.GetValueOrDefault(Environment.CurrentManagedThreadId); }
    }

    public void Observe(WorkspaceFileEffect effect) { }

    public void ObserveNoteSave(NoteSaveObservation observation)
    {
        lock (gate)
        {
            var thread = observation.ThreadId;
            if (observation.Phase == "submitted")
            {
                if (submissions.Count < 64 || submissions.ContainsKey(thread)) submissions[thread] = observation;
                else bindingFailures++;
            }
            if (observation.Phase == "core-enter")
            {
                // Direct public saves have no admitted autosave generation; never assign their transactions to one.
                if (submissions.TryGetValue(thread, out var submitted) && SameRequest(submitted, observation))
                {
                    observation = observation with
                    {
                        SubmissionId = submitted.SubmissionId, SubmittedGeneration = submitted.SubmittedGeneration,
                        CurrentGeneration = null, Retained = null, CoveredSubmission = true
                    };
                    if (coreRequests.Count < 64 || coreRequests.ContainsKey(thread)) coreRequests[thread] = observation;
                    else bindingFailures++;
                }
                else if (submissions.ContainsKey(thread)) bindingFailures++;
                else uncoveredCoreRequests++;
            }
            if (observation.Phase is "core-return" or "core-fault")
            {
                if (coreRequests.Remove(thread, out var request) && SameRequest(request, observation))
                    observation = observation with
                    {
                        SubmissionId = request.SubmissionId, SubmittedGeneration = request.SubmittedGeneration,
                        CurrentGeneration = null, Retained = null, CoveredSubmission = true
                    };
                else if (submissions.ContainsKey(thread)) bindingFailures++;
                submissions.Remove(thread);
            }
            if (observation.Phase == "notify-start")
            {
                if (notifications.Count < 64 || notifications.ContainsKey(thread)) notifications[thread] = observation;
                else bindingFailures++;
            }
            if (observation.Phase == "notify-end") notifications.Remove(thread);
            Append(observation);
        }
    }

    public void ObservePhase(WorkspaceStoragePhase phase)
    {
        if (phase.Name != "local-sqlite-commit") return;
        var timestamp = Stopwatch.GetTimestamp();
        var thread = Environment.CurrentManagedThreadId;
        lock (gate)
        {
            if (!coreRequests.TryGetValue(thread, out var request)) return;
            Append(request with
            {
                Phase = "commit-" + phase.Kind.ToString().ToLowerInvariant(),
                Timestamp = timestamp, ThreadId = thread,
                StoragePhaseId = phase.Id, CoveredSubmission = true
            });
        }
    }

    private static bool SameRequest(NoteSaveObservation left, NoteSaveObservation right) =>
        left.Scope == right.Scope && left.Id == right.Id && left.Owner == right.Owner &&
        left.TitleSha256 == right.TitleSha256 && left.WritingSha256 == right.WritingSha256;

    private void Append(NoteSaveObservation observation)
    {
        if (count == Capacity) { overflow++; return; }
        events[count++] = observation with { ObservationTicks = Stopwatch.GetTimestamp() - observation.Timestamp };
    }

    private void Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                pipe.WaitForConnection();
                var remaining = Math.Min(2000, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds);
                if (remaining <= 0) throw new TimeoutException("Original note snapshot deadline exhausted.");
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
                var request = new byte[96];
                var used = 0;
                while (used < request.Length)
                {
                    var read = pipe.ReadAsync(request.AsMemory(used, 1), cancellation.Token).AsTask().GetAwaiter().GetResult();
                    if (read == 0) throw new InvalidDataException("Incomplete read-only snapshot request.");
                    if (request[used++] == (byte)'\n') break;
                }
                if (Encoding.UTF8.GetString(request, 0, used) != $"snapshot {nonce}\n")
                    throw new InvalidDataException("Only one nonce-bound read-only snapshot request is supported.");
                NoteSaveObservation?[] snapshot;
                int lost, mismatched, uncovered;
                long snapshotTimestamp;
                lock (gate)
                {
                    snapshot = events[..count];
                    lost = overflow;
                    mismatched = bindingFailures;
                    uncovered = uncoveredCoreRequests;
                    snapshotTimestamp = Stopwatch.GetTimestamp();
                }
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    protocol = 1, nonce, revision, runId, runAttempt = attempt, processId = Environment.ProcessId,
                    workingDirectory = cwd, desktopDllSha256 = desktopHash, workflowDllSha256 = workflowHash,
                    actorExeSha256 = executableHash, timestampFrequency = Stopwatch.Frequency,
                    snapshotTimestamp, capacity = Capacity, overflow = lost,
                    bindingFailures = mismatched, uncoveredCoreRequests = uncovered,
                    complete = lost == 0 && mismatched == 0,
                    events = snapshot, accepting = false, baselineEligible = false, releaseEligible = false
                });
                if (payload.Length > 4 * 1024 * 1024) throw new InvalidDataException("Bounded snapshot exceeded its payload ceiling.");
                cancellation.Token.ThrowIfCancellationRequested();
                pipe.WriteAsync(BitConverter.GetBytes(payload.Length), cancellation.Token).AsTask().GetAwaiter().GetResult();
                pipe.WriteAsync(payload, cancellation.Token).AsTask().GetAwaiter().GetResult();
                pipe.FlushAsync(cancellation.Token).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                OperationCanceledException or TimeoutException or JsonException)
            {
                Console.Error.WriteLine($"NOTE-CHRONOLOGY incomplete=true type={error.GetType().Name} hresult={error.HResult:X8}");
            }
        }
    }
}
