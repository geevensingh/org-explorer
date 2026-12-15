using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class WindowsProcessJob : IDisposable
{
    private SafeFileHandle? job;

    internal WindowsProcessJob()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Process isolation requires Windows job objects.");
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Job object creation failed.");
        var limits = new ExtendedLimitInformation { Basic = new() { LimitFlags = 0x2000 } };
        if (!SetJobLimits(handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Job object kill-on-close configuration failed.");
        }
        job = handle;
    }

    internal bool TryAssign(Process process)
    {
        ObjectDisposedException.ThrowIf(job is null, this);
        if (AssignProcessToJobObject(job, process.Handle)) return true;
        var error = Marshal.GetLastWin32Error();
        if (process.HasExited) return false;
        throw new Win32Exception(error, $"Job object assignment failed for PID {process.Id}.");
    }

    public void Dispose()
    {
        job?.Dispose();
        job = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetJobLimits(SafeFileHandle job, int informationClass,
        ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

internal static class BoundedProcessRunner
{
    internal const string AdmissionGateVariable = "ORG_EXPLORER_JOB_ADMISSION_GATE";

    internal static readonly string[] ProfileRefreshShards =
    [
        "profile-core",
        "sqlite-core",
        "layout-tree",
        "cutover-c38-search",
        "cutover-reading-ack",
        "cutover-state",
        "cutover-retention",
        "opening-imports"
    ];

    internal sealed record WorkItem(
        string Name,
        Func<ProcessStartInfo> CreateStartInfo,
        TimeSpan Timeout,
        Action<WorkResult>? Validate = null);

    internal sealed record WorkResult(
        string Name,
        int ProcessId,
        int ExitCode,
        bool TimedOut,
        long StartedTimestamp,
        long FinishedTimestamp,
        string StandardOutput,
        string StandardError,
        Exception? Failure);

    internal static int ResolveParallelism(int? requested = null) =>
        Math.Clamp(requested ?? Environment.ProcessorCount, 1, 4);

    internal static void WaitForAdmissionGateIfPresent(TimeSpan? timeout = null)
    {
        var gateName = Environment.GetEnvironmentVariable(AdmissionGateVariable);
        Environment.SetEnvironmentVariable(AdmissionGateVariable, null);
        if (string.IsNullOrEmpty(gateName)) return;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Owned process admission requires Windows.");
        using var gate = EventWaitHandle.OpenExisting(gateName);
        if (!gate.WaitOne(timeout ?? TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Owned child process job admission timed out.");
    }

    internal static IReadOnlyList<WorkResult> Run(
        IReadOnlyList<WorkItem> items,
        int? maxParallelism = null,
        bool failFast = true,
        bool useAdmissionGate = true)
    {
        if (items.Count == 0) throw new ArgumentException("At least one work item is required.", nameof(items));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            if (string.IsNullOrWhiteSpace(item.Name) || !seen.Add(item.Name))
                throw new ArgumentException($"Work items require unique nonblank names: '{item.Name}'.", nameof(items));

        var limit = ResolveParallelism(maxParallelism);
        var results = new WorkResult?[items.Count];
        var active = new List<ActiveWorker>();
        var next = 0;
        var stopLaunching = false;
        try
        {
            while ((next < items.Count && !stopLaunching) || active.Count > 0)
            {
                while (!stopLaunching && next < items.Count && active.Count < limit)
                {
                    var index = next++;
                    var item = items[index];
                    var started = Stopwatch.GetTimestamp();
                    var start = item.CreateStartInfo();
                    start.UseShellExecute = false;
                    start.CreateNoWindow = true;
                    start.RedirectStandardOutput = true;
                    start.RedirectStandardError = true;
                    EventWaitHandle? gate = null;
                    if (useAdmissionGate)
                    {
                        var gateName = @"Local\OrgExplorer.BoundedProcess." + Guid.NewGuid().ToString("N");
                        gate = new EventWaitHandle(false, EventResetMode.AutoReset, gateName);
                        start.Environment[AdmissionGateVariable] = gateName;
                    }
                    else
                    {
                        start.Environment.Remove(AdmissionGateVariable);
                    }
                    WindowsProcessJob? job = null;
                    Process? process = null;
                    try
                    {
                        job = new WindowsProcessJob();
                        process = Process.Start(start)
                            ?? throw new InvalidOperationException($"Owned child process '{item.Name}' did not start.");
                        var stdout = process.StandardOutput.ReadToEndAsync();
                        var stderr = process.StandardError.ReadToEndAsync();
                        job.TryAssign(process);
                        gate?.Set();
                        active.Add(new(index, item, process, job, gate, stdout, stderr, started, Stopwatch.StartNew()));
                        job = null;
                        gate = null;
                        process = null;
                    }
                    finally
                    {
                        gate?.Dispose();
                        job?.Dispose();
                        if (process is not null)
                        {
                            try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); } }
                            catch (InvalidOperationException) { }
                            process.Dispose();
                        }
                    }
                }

                for (var i = active.Count - 1; i >= 0; i--)
                {
                    var worker = active[i];
                    var timedOut = !worker.Process.HasExited && worker.Timer.Elapsed >= worker.Item.Timeout;
                    if (!worker.Process.HasExited && !timedOut) continue;

                    active.RemoveAt(i);
                    var result = CompleteWorker(worker, timedOut);
                    results[worker.Index] = result;
                    if (failFast && (result.TimedOut || result.ExitCode != 0 || result.Failure is not null))
                    {
                        stopLaunching = true;
                        break;
                    }
                }

                if (stopLaunching) break;
#pragma warning disable RS0030 // Real-OS wait: bounded child process-tree exit and deadline poll across active OS processes
                if (active.Count > 0) Thread.Sleep(10);
#pragma warning restore RS0030
            }
        }
        finally
        {
            foreach (var worker in active)
                results[worker.Index] = TerminateWorker(worker);
            active.Clear();
        }

        return results.Where(result => result is not null).Cast<WorkResult>().ToArray();
    }

    private static WorkResult CompleteWorker(ActiveWorker worker, bool timedOut)
    {
        var pid = worker.Process.Id;
        var exitCode = -1;
        Exception? failure = null;
        try
        {
            if (timedOut)
            {
                worker.Job.Dispose();
                if (!worker.Process.HasExited)
                {
                    try { worker.Process.Kill(true); }
                    catch (InvalidOperationException) { }
                    worker.Process.WaitForExit(5000);
                }
            }
            else
            {
                worker.Process.WaitForExit(5000);
                worker.Job.Dispose();
            }
            if (worker.Process.HasExited) exitCode = worker.Process.ExitCode;
            var (stdout, stdoutError) = DrainOutput(worker.Stdout, worker.Item.Name, "stdout");
            var (stderr, stderrError) = DrainOutput(worker.Stderr, worker.Item.Name, "stderr");
            var finished = Stopwatch.GetTimestamp();
            failure = ResolveWorkerFailure(worker.Item.Name, worker.Item.Timeout, timedOut, exitCode, stdoutError, stderrError);
            var provisional = new WorkResult(worker.Item.Name, pid, exitCode, timedOut,
                worker.StartedTimestamp, finished, stdout, stderr, failure);
            if (failure is null && worker.Item.Validate is not null)
            {
                try { worker.Item.Validate(provisional); }
                catch (Exception validationError) { failure = validationError; }
            }
            return provisional with { Failure = failure };
        }
        finally
        {
            worker.Gate?.Dispose();
            worker.Job.Dispose();
            worker.Process.Dispose();
        }
    }

    private static WorkResult TerminateWorker(ActiveWorker worker)
    {
        var pid = worker.Process.Id;
        try
        {
            worker.Job.Dispose();
            if (!worker.Process.HasExited)
            {
                try { worker.Process.Kill(true); }
                catch (InvalidOperationException) { }
                worker.Process.WaitForExit(5000);
            }
            var exitCode = worker.Process.HasExited ? worker.Process.ExitCode : -1;
            var (stdout, _) = DrainOutput(worker.Stdout, worker.Item.Name, "stdout");
            var (stderr, _) = DrainOutput(worker.Stderr, worker.Item.Name, "stderr");
            return new(worker.Item.Name, pid, exitCode, TimedOut: false,
                worker.StartedTimestamp, Stopwatch.GetTimestamp(),
                stdout, stderr,
                new OperationCanceledException($"Owned child process '{worker.Item.Name}' was stopped after another worker failed."));
        }
        finally
        {
            worker.Gate?.Dispose();
            worker.Job.Dispose();
            worker.Process.Dispose();
        }
    }

    internal static Exception? ResolveWorkerFailure(string workerName, TimeSpan timeout, bool timedOut, int exitCode,
        Exception? stdoutError, Exception? stderrError)
    {
        if (timedOut)
            return new TimeoutException(
                $"Owned child process '{workerName}' exceeded its {timeout.TotalSeconds:F1}s timeout.");
        if (exitCode != 0)
            return new InvalidOperationException(
                $"Owned child process '{workerName}' exited with code {exitCode}.");
        return stdoutError ?? stderrError;
    }

    internal static (string Text, Exception? Error) DrainOutput(Task<string> stream, string workerName,
        string streamName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        try
        {
            if (!stream.Wait(limit))
                return ("", new TimeoutException(
                    $"Timed out capturing {streamName} from owned child process '{workerName}' after {limit.TotalSeconds:F1}s."));
            return (stream.Result, null);
        }
        catch (AggregateException error)
        {
            var inner = error.Flatten().InnerExceptions.FirstOrDefault() ?? error;
            return ("", new IOException(
                $"Failed capturing {streamName} from owned child process '{workerName}': {inner.Message}", inner));
        }
        catch (Exception error)
        {
            return ("", new IOException(
                $"Failed capturing {streamName} from owned child process '{workerName}': {error.Message}", error));
        }
    }

    private sealed record ActiveWorker(
        int Index,
        WorkItem Item,
        Process Process,
        WindowsProcessJob Job,
        EventWaitHandle? Gate,
        Task<string> Stdout,
        Task<string> Stderr,
        long StartedTimestamp,
        Stopwatch Timer);
}
