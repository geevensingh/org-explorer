using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class NativeNoteChronologyClient
{
    private readonly string nonce, revision, runId, attempt, cwd, desktopHash, workflowHash, harnessHash, actorHash;
    private readonly DateTimeOffset deadline;
    private uint? observedServerProcessId;
    private NativeNoteChronologyClient(string executable, string nonce, string revision, string runId,
        string attempt, DateTimeOffset deadline)
    {
        this.nonce = nonce; this.revision = revision; this.runId = runId; this.attempt = attempt; this.deadline = deadline;
        cwd = Directory.GetCurrentDirectory();
        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        desktopHash = Hash(Path.ChangeExtension(executable, ".dll"));
        workflowHash = Hash(Path.Combine(Path.GetDirectoryName(executable)!, "OrgExplorer.Workflow.dll"));
        harnessHash = Hash(typeof(Program).Assembly.Location);
        actorHash = Hash(executable);
    }

    internal static NativeNoteChronologyClient? Prepare(string executable)
    {
        if (Environment.GetEnvironmentVariable("ORG_NATIVE_NOTE_CHRONOLOGY") != "1") return null;
        var nonce = Environment.GetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE_NONCE");
        var revision = Environment.GetEnvironmentVariable("GITHUB_SHA");
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT");
        if (Environment.GetEnvironmentVariable("ORG_NATIVE_FAILURE_PROBE") != "1" ||
            nonce is null || !Regex.IsMatch(nonce, "^[a-z0-9-]{8,64}$") ||
            revision is null || !Regex.IsMatch(revision, "^[0-9a-f]{40}$") ||
            run is null || !Regex.IsMatch(run, "^[1-9][0-9]*$") ||
            attempt is null || !Regex.IsMatch(attempt, "^[1-9][0-9]*$") ||
            !DateTimeOffset.TryParseExact(Environment.GetEnvironmentVariable("SCALE_DEADLINE_AT"),
                "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var deadline))
            throw new InvalidOperationException("Note snapshot collection requires explicit source-bound flag/nonce and original deadline.");
        return new(executable, nonce, revision, run, attempt, deadline);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    internal async Task<JsonElement> Read(int processId, bool invisible = false)
    {
        observedServerProcessId = null;
        var remaining = Math.Min(2000, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds);
        if (remaining <= 0) throw new TimeoutException("Original budget exhausted before teardown-only snapshot collection.");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
        using var pipe = new NamedPipeClientStream(".", $"org-explorer-note-{nonce}-{processId}",
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(cancellation.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actualPid) || actualPid != processId)
            throw new InvalidDataException("Snapshot pipe does not belong to the exact owned product PID.");
        observedServerProcessId = actualPid;
        await pipe.WriteAsync(Encoding.UTF8.GetBytes($"snapshot {nonce}\n"), cancellation.Token).ConfigureAwait(false);
        var length = new byte[4];
        await pipe.ReadExactlyAsync(length, cancellation.Token).ConfigureAwait(false);
        var size = BitConverter.ToInt32(length);
        if (size is < 1 or > 4 * 1024 * 1024) throw new InvalidDataException("Snapshot response is not bounded.");
        var bytes = new byte[size];
        await pipe.ReadExactlyAsync(bytes, cancellation.Token).ConfigureAwait(false);
        cancellation.Token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(bytes);
        var value = document.RootElement;
        Validate(value, processId, invisible);
        cancellation.Token.ThrowIfCancellationRequested();
        return value.Clone();
    }

    internal void Validate(JsonElement value, int processId, bool invisible = false)
    {
        foreach (var key in new[] { "protocol", "nonce", "revision", "runId", "runAttempt", "processId",
            "workingDirectory", "desktopDllSha256", "workflowDllSha256", "actorExeSha256", "timestampFrequency",
            "snapshotTimestamp", "capacity", "overflow", "bindingFailures", "complete", "events",
            "accepting", "baselineEligible", "releaseEligible" })
            if (!value.TryGetProperty(key, out _)) throw new InvalidDataException("Snapshot lacks a required binding or completeness field.");
        var expectedActor = invisible ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Environment.ProcessPath!))) : actorHash;
        if (value.GetProperty("protocol").GetInt32() != 1 || value.GetProperty("nonce").GetString() != nonce ||
            value.GetProperty("revision").GetString() != revision || value.GetProperty("runId").GetString() != runId ||
            value.GetProperty("runAttempt").GetString() != attempt || value.GetProperty("processId").GetInt32() != processId ||
            value.GetProperty("workingDirectory").GetString() != cwd ||
            value.GetProperty("desktopDllSha256").GetString() != desktopHash ||
            value.GetProperty("workflowDllSha256").GetString() != workflowHash ||
            value.GetProperty("actorExeSha256").GetString() != expectedActor ||
            value.GetProperty("timestampFrequency").GetInt64() != Stopwatch.Frequency ||
            value.GetProperty("snapshotTimestamp").GetInt64() <= 0 ||
            value.GetProperty("snapshotTimestamp").GetInt64() > Stopwatch.GetTimestamp() ||
            value.GetProperty("capacity").GetInt32() != 4096 ||
            value.GetProperty("events").GetArrayLength() > 4096 ||
            value.GetProperty("overflow").GetInt32() < 0 ||
            value.GetProperty("bindingFailures").GetInt32() < 0 ||
            value.GetProperty("complete").GetBoolean() != (value.GetProperty("overflow").GetInt32() == 0 &&
                value.GetProperty("bindingFailures").GetInt32() == 0) ||
            value.GetProperty("accepting").GetBoolean() || value.GetProperty("baselineEligible").GetBoolean() ||
            value.GetProperty("releaseEligible").GetBoolean())
            throw new InvalidDataException("Snapshot source/nonce/PID/binary/cwd/clock binding differs.");
    }

    internal void CaptureTeardown(int processId, bool invisible = false)
    {
        var timer = Stopwatch.StartNew();
        var captureStartedTimestamp = Stopwatch.GetTimestamp();
        long? snapshotReceivedTimestamp = null;
        JsonElement? snapshot = null;
        string? errorType = null;
        int? hresult = null;
        try
        {
            snapshot = Read(processId, invisible).GetAwaiter().GetResult();
            snapshotReceivedTimestamp = Stopwatch.GetTimestamp();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or JsonException or FormatException or CryptographicException or InvalidOperationException)
        {
            errorType = error.GetType().Name; hresult = error.HResult;
        }
        var complete = snapshot is { } value && value.GetProperty("complete").GetBoolean();
        var result = new
        {
            protocol = 1, nonce, revision, runId, runAttempt = attempt, processId,
            collectorHarnessDllSha256 = harnessHash, snapshot, complete, errorType, hresult,
            kernelServerProcessId = observedServerProcessId,
            readElapsedMs = timer.Elapsed.TotalMilliseconds, limitMs = 2000,
            captureTriggerStage = "existing-StopApplication-pre-Kill",
            captureStartedTimestamp, snapshotReceivedTimestamp,
            accepting = false, baselineEligible = false, releaseEligible = false
        };
        try
        {
            var remaining = Math.Min(2000 - timer.Elapsed.TotalMilliseconds, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds);
            if (remaining <= 0) throw new TimeoutException("Original bounded capture budget exhausted before writing snapshot evidence.");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
            var directory = Environment.GetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY")
                ?? throw new InvalidOperationException("Diagnostic results directory is unavailable.");
            var path = Path.Combine(directory, $"native-note-chronology-{processId}.json");
            if (File.Exists(path)) throw new InvalidDataException("Original chronology snapshot must not be overwritten.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
            cancellation.Token.ThrowIfCancellationRequested();
            File.WriteAllBytesAsync(path, bytes, cancellation.Token).GetAwaiter().GetResult();
            if (!complete) Console.Error.WriteLine($"NOTE-CHRONOLOGY incomplete=true processId={processId} type={errorType ?? "overflow-or-binding"}");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"NOTE-CHRONOLOGY incomplete=true processId={processId} outputType={error.GetType().Name} hresult={error.HResult:X8}");
        }
        Console.WriteLine($"NOTE-CHRONOLOGY teardown processId={processId} completedTimestamp={Stopwatch.GetTimestamp()} totalCaptureMs={timer.Elapsed.TotalMilliseconds:F4}");
    }
}
