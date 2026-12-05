using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class BoundedProcessOutput
{
    internal const int DefaultMaxChars = 4096;
    internal const int ReadBufferBytes = 1024;
    private readonly int maxChars;
    private readonly object gate = new();
    private readonly StringBuilder stdout = new();
    private readonly StringBuilder stderr = new();
    private readonly TaskCompletionSource stdoutClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stderrClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long stdoutTotalChars;
    private long stderrTotalChars;
    private bool stdoutTruncated;
    private bool stderrTruncated;
    private bool attached;

    internal BoundedProcessOutput(int maxChars = DefaultMaxChars)
    {
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        this.maxChars = maxChars;
    }

    internal void Attach(Process process)
    {
        lock (gate)
        {
            if (attached) throw new InvalidOperationException("Process output capture is already attached.");
            attached = true;
        }
        StartDrainThread("OrgExplorer.BoundedProcessOutput.Stdout", process.StandardOutput, AppendStdoutBuffer, stdoutClosed);
        StartDrainThread("OrgExplorer.BoundedProcessOutput.Stderr", process.StandardError, AppendStderrBuffer, stderrClosed);
    }

    internal void AppendStdout(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        AppendChunk(stdout, text.AsSpan(), ref stdoutTotalChars, ref stdoutTruncated);
    }

    internal void AppendStderr(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        AppendChunk(stderr, text.AsSpan(), ref stderrTotalChars, ref stderrTruncated);
    }

    internal void CompleteStdout() => stdoutClosed.TrySetResult();

    internal void CompleteStderr() => stderrClosed.TrySetResult();

    internal bool WaitForCompletion(TimeSpan timeout) =>
        Task.WhenAll(stdoutClosed.Task, stderrClosed.Task).Wait(timeout);

    internal StreamSnapshot SnapshotStdout()
    {
        lock (gate) return new(stdout.ToString(), stdoutTotalChars, stdoutTruncated);
    }

    internal StreamSnapshot SnapshotStderr()
    {
        lock (gate) return new(stderr.ToString(), stderrTotalChars, stderrTruncated);
    }

    internal ProcessOutputSnapshot Snapshot()
    {
        lock (gate)
            return new(
                Captured: true,
                new(stdout.ToString(), stdoutTotalChars, stdoutTruncated),
                new(stderr.ToString(), stderrTotalChars, stderrTruncated));
    }

    private void AppendStdoutBuffer(char[] buffer, int offset, int count) =>
        AppendChunk(stdout, buffer.AsSpan(offset, count), ref stdoutTotalChars, ref stdoutTruncated);

    private void AppendStderrBuffer(char[] buffer, int offset, int count) =>
        AppendChunk(stderr, buffer.AsSpan(offset, count), ref stderrTotalChars, ref stderrTruncated);

    private static void StartDrainThread(
        string name,
        StreamReader reader,
        Action<char[], int, int> append,
        TaskCompletionSource completed)
    {
        var thread = new Thread(() => DrainStream(reader, append, completed))
        {
            IsBackground = true,
            Name = name
        };
        thread.Start();
    }

    private static void DrainStream(
        StreamReader reader,
        Action<char[], int, int> append,
        TaskCompletionSource completed)
    {
        var stream = reader.BaseStream;
        var encoding = reader.CurrentEncoding;
        var decoder = encoding.GetDecoder();
        var byteBuffer = new byte[ReadBufferBytes];
        var charBuffer = new char[encoding.GetMaxCharCount(ReadBufferBytes) + 1];
        var checkBom = true;
        try
        {
            while (true)
            {
                var bytesRead = stream.Read(byteBuffer, 0, byteBuffer.Length);
                if (bytesRead <= 0) break;
                var charsRead = decoder.GetChars(byteBuffer, 0, bytesRead, charBuffer, 0, flush: false);
                if (charsRead <= 0) continue;
                var offset = 0;
                if (checkBom)
                {
                    checkBom = false;
                    if (charBuffer[0] == '\uFEFF')
                    {
                        offset = 1;
                        charsRead--;
                    }
                }
                if (charsRead > 0)
                    append(charBuffer, offset, charsRead);
            }
            var trailing = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, flush: true);
            if (trailing > 0)
                append(charBuffer, 0, trailing);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process disposal or broken pipe ends capture cleanly without faulting background threads.
        }
        finally
        {
            completed.TrySetResult();
        }
    }

    private void AppendChunk(StringBuilder target, ReadOnlySpan<char> chunk, ref long totalChars, ref bool truncated)
    {
        if (chunk.IsEmpty) return;
        lock (gate)
        {
            totalChars += chunk.Length;
            if (truncated) return;
            var remaining = maxChars - target.Length;
            if (remaining <= 0)
            {
                truncated = true;
                return;
            }
            if (chunk.Length <= remaining)
            {
                target.Append(chunk);
            }
            else
            {
                target.Append(chunk[..remaining]);
                truncated = true;
            }
        }
    }

    internal sealed record StreamSnapshot(string Text, long TotalChars, bool Truncated);
}

internal sealed record ProcessOutputSnapshot(
    bool Captured,
    BoundedProcessOutput.StreamSnapshot Stdout,
    BoundedProcessOutput.StreamSnapshot Stderr)
{
    internal static readonly ProcessOutputSnapshot NotCaptured = new(
        Captured: false,
        new("", 0, false),
        new("", 0, false));
}

internal sealed record ProcessStateSnapshot(
    int ProcessId,
    bool? HasExited,
    int? ExitCode,
    bool? Responding,
    long? MainWindowHandle,
    string? MainWindowTitle,
    double? TotalProcessorMs,
    double? UserProcessorMs,
    int? ThreadCount,
    double? AgeMs,
    long? WorkingSetBytes,
    string? ProbeError);

internal sealed record TopLevelWindowSnapshot(
    long NativeWindowHandle,
    string? ClassName,
    string? ControlType,
    string? Name,
    string? AutomationId,
    bool? IsOffscreen,
    bool? IsEnabled,
    string? Bounds,
    bool? HasOpenSettings,
    bool? HasWorkspaceOpening,
    bool FromMainWindowHandleFallback,
    string? ProbeError);

internal sealed record WindowControlEntry(string AutomationId, string Name);

internal sealed record WindowControlsSnapshot(
    long NativeWindowHandle,
    IReadOnlyList<WindowControlEntry> Controls,
    string? SkippedOrError);

internal sealed record UiDiagnosticCaptureResult(
    IReadOnlyList<TopLevelWindowSnapshot> Windows,
    IReadOnlyList<WindowControlsSnapshot> Controls,
    string? CaptureError,
    bool TimedOut);

internal static class StartupDiagnostics
{
    internal const int MaxFormattedWindows = 16;
    internal static readonly TimeSpan DefaultUiCaptureTimeout = TimeSpan.FromSeconds(5);
    private const int MaxInlineStreamChars = 1024;

    internal static UiDiagnosticCaptureResult CaptureBoundedUiDiagnostics(
        Func<Func<bool>, UiDiagnosticCaptureResult> probe,
        TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var cancelled = false;
        var completion = new TaskCompletionSource<UiDiagnosticCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                var result = probe(() => Volatile.Read(ref cancelled));
                completion.TrySetResult(result);
            }
            catch (Exception error)
            {
                completion.TrySetResult(new(
                    Array.Empty<TopLevelWindowSnapshot>(),
                    Array.Empty<WindowControlsSnapshot>(),
                    $"{error.GetType().Name}: {error.Message}",
                    TimedOut: false));
            }
        })
        {
            IsBackground = true,
            Name = "OrgExplorer.StartupDiagnostics.UiProbe"
        };
        if (OperatingSystem.IsWindows())
            worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        if (completion.Task.Wait(timeout))
            return completion.Task.Result;

        Volatile.Write(ref cancelled, true);
        return new(
            Array.Empty<TopLevelWindowSnapshot>(),
            Array.Empty<WindowControlsSnapshot>(),
            string.Create(CultureInfo.InvariantCulture,
                $"UI diagnostic probe timed out after {timeout.TotalSeconds:F1}s; continuing without waiting for UI Automation."),
            TimedOut: true);
    }

    internal static void TerminateProcess(
        Action refresh,
        Func<bool> hasExited,
        Action kill,
        Action waitForExit)
    {
        bool ConfirmedExited()
        {
            try
            {
                refresh();
                return hasExited();
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
                return false;
            }
        }

        if (ConfirmedExited()) return;
        try
        {
            kill();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException && ConfirmedExited())
        {
            return;
        }
        waitForExit();
    }

    internal static string FormatEarlyExit(
        int processId,
        int exitCode,
        bool allowOpening,
        int polls,
        ProcessOutputSnapshot output,
        string phase = "window discovery")
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"App exited with {exitCode}. phase={phase}; pid={processId}; allowOpening={allowOpening}; polls={polls}; " +
            $"stderr={FormatInlineStream(output.Captured, output.Stderr)}; " +
            $"stdout={FormatInlineStream(output.Captured, output.Stdout)}");
    }

    internal static string FormatWindowDiscoveryTimeout(
        int processId,
        bool allowOpening,
        ControlReadiness.WindowDiscoverySummary summary,
        ProcessStateSnapshot processState,
        IReadOnlyList<TopLevelWindowSnapshot> windows,
        ProcessOutputSnapshot output,
        string? uiCaptureError = null)
    {
        var text = new StringBuilder();
        text.Append("Application window was not discovered within 20 seconds. ");
        text.Append(CultureInfo.InvariantCulture,
            $"pid={processId}; allowOpening={allowOpening}; polls={summary.Polls}; " +
            $"everSawCandidateWindow={summary.EverSawCandidateWindow}; maxCandidateCount={summary.MaxCandidateCount}; " +
            $"lastCandidateCount={summary.LastCandidateCount}; transientCandidateErrors={summary.TransientCandidateErrors}; " +
            $"fallbackCandidatesTried={summary.FallbackCandidatesTried}; ");
        text.Append("process={");
        text.Append(FormatProcessState(processState));
        text.Append("}; topLevelWindows=");
        text.Append(FormatWindowsInline(windows, uiCaptureError));
        text.Append("; stderr=");
        text.Append(FormatInlineStream(output.Captured, output.Stderr));
        text.Append("; stdout=");
        text.Append(FormatInlineStream(output.Captured, output.Stdout));
        return text.ToString();
    }

    internal static string FormatAbnormalExitReport(
        ProcessStateSnapshot processState,
        IReadOnlyList<TopLevelWindowSnapshot> windows,
        IReadOnlyList<WindowControlsSnapshot> controls,
        ProcessOutputSnapshot output,
        string? uiCaptureError = null)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Abnormal scenario exit; app PID {processState.ProcessId}.");
        text.AppendLine("Process state: " + FormatProcessState(processState));
        text.AppendLine("Child stderr: " + FormatBlockStream(output.Captured, output.Stderr));
        text.AppendLine("Child stdout: " + FormatBlockStream(output.Captured, output.Stdout));
        if (!string.IsNullOrWhiteSpace(uiCaptureError))
            text.AppendLine("UI diagnostic capture failed: " + uiCaptureError);
        if (windows.Count == 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Top-level UIA windows for PID {processState.ProcessId}: {(string.IsNullOrWhiteSpace(uiCaptureError) ? "none" : "unavailable")}.");
            return text.ToString();
        }
        text.AppendLine(CultureInfo.InvariantCulture, $"Top-level UIA windows for PID {processState.ProcessId}: {windows.Count}.");
        var limit = Math.Min(windows.Count, MaxFormattedWindows);
        for (var i = 0; i < limit; i++)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Top-level window[{i}]: {FormatWindow(windows[i])}");
            var windowControls = i < controls.Count ? controls[i] : null;
            if (windowControls is null) continue;
            if (!string.IsNullOrWhiteSpace(windowControls.SkippedOrError))
                text.AppendLine("  Controls: " + windowControls.SkippedOrError);
            else if (windowControls.Controls.Count == 0)
                text.AppendLine("  Controls: none with AutomationId.");
            else
                foreach (var control in windowControls.Controls)
                    text.AppendLine($"{control.AutomationId}: {control.Name}");
        }
        if (windows.Count > limit)
            text.AppendLine(CultureInfo.InvariantCulture, $"Top-level windows omitted: {windows.Count - limit}.");
        return text.ToString();
    }

    internal static string FormatProcessState(ProcessStateSnapshot state)
    {
        var parts = new List<string>(11)
        {
            $"hasExited={FormatNullable(state.HasExited)}",
            $"exitCode={FormatNullable(state.ExitCode)}",
            $"responding={FormatNullable(state.Responding)}",
            $"mainWindowHandle={(state.MainWindowHandle is { } handle ? $"0x{handle:X}" : "unavailable")}",
            $"mainWindowTitle={Quote(state.MainWindowTitle)}",
            $"totalCpuMs={FormatDouble(state.TotalProcessorMs)}",
            $"userCpuMs={FormatDouble(state.UserProcessorMs)}",
            $"threads={FormatNullable(state.ThreadCount)}",
            $"ageMs={FormatDouble(state.AgeMs)}",
            $"workingSetMb={(state.WorkingSetBytes is { } bytes ? (bytes / (1024d * 1024d)).ToString("F1", CultureInfo.InvariantCulture) : "unavailable")}"
        };
        if (!string.IsNullOrWhiteSpace(state.ProbeError))
            parts.Add($"probeError={Quote(state.ProbeError)}");
        return string.Join("; ", parts);
    }

    internal static string FormatWindow(TopLevelWindowSnapshot window)
    {
        var parts = new List<string>(12)
        {
            $"hwnd=0x{window.NativeWindowHandle:X}",
            $"class={Quote(window.ClassName)}",
            $"type={Quote(window.ControlType)}",
            $"name={Quote(window.Name)}",
            $"automationId={Quote(window.AutomationId)}",
            $"offscreen={FormatNullable(window.IsOffscreen)}",
            $"enabled={FormatNullable(window.IsEnabled)}",
            $"bounds={window.Bounds ?? "unavailable"}",
            $"hasOpenSettings={FormatNullable(window.HasOpenSettings)}",
            $"hasWorkspaceOpening={FormatNullable(window.HasWorkspaceOpening)}"
        };
        if (window.FromMainWindowHandleFallback)
            parts.Add("source=MainWindowHandleFallback");
        if (!string.IsNullOrWhiteSpace(window.ProbeError))
            parts.Add($"probeError={Quote(window.ProbeError)}");
        return string.Join(", ", parts);
    }

    private static string FormatWindowsInline(IReadOnlyList<TopLevelWindowSnapshot> windows, string? uiCaptureError)
    {
        if (windows.Count == 0)
            return string.IsNullOrWhiteSpace(uiCaptureError)
                ? "[none]"
                : $"[unavailable; uiCaptureError={Quote(uiCaptureError)}]";
        var limit = Math.Min(windows.Count, MaxFormattedWindows);
        var entries = new List<string>(limit + 2);
        for (var i = 0; i < limit; i++)
            entries.Add("{" + FormatWindow(windows[i]) + "}");
        if (windows.Count > limit)
            entries.Add(string.Create(CultureInfo.InvariantCulture, $"+{windows.Count - limit} more"));
        if (!string.IsNullOrWhiteSpace(uiCaptureError))
            entries.Add($"uiCaptureError={Quote(uiCaptureError)}");
        return "[" + string.Join("; ", entries) + "]";
    }

    private static string FormatInlineStream(bool captured, BoundedProcessOutput.StreamSnapshot stream)
    {
        if (!captured) return "<not captured>";
        if (stream.TotalChars == 0) return "<empty>";
        var singleLine = stream.Text.Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n");
        var clipped = singleLine.Length > MaxInlineStreamChars;
        var text = clipped ? singleLine[..MaxInlineStreamChars] : singleLine;
        var suffix = stream.Truncated || clipped
            ? string.Create(CultureInfo.InvariantCulture, $" (truncated; totalChars={stream.TotalChars})")
            : "";
        return Quote(text) + suffix;
    }

    private static string FormatBlockStream(bool captured, BoundedProcessOutput.StreamSnapshot stream)
    {
        if (!captured) return "<not captured>";
        if (stream.TotalChars == 0) return "<empty>";
        return stream.Truncated
            ? string.Create(CultureInfo.InvariantCulture, $"{stream.Text}{Environment.NewLine}<truncated; totalChars={stream.TotalChars}>")
            : stream.Text;
    }

    private static string FormatNullable<T>(T? value) where T : struct =>
        value is { } present ? Convert.ToString(present, CultureInfo.InvariantCulture) ?? "unavailable" : "unavailable";

    private static string FormatDouble(double? value) =>
        value is { } present ? present.ToString("F1", CultureInfo.InvariantCulture) : "unavailable";

    private static string Quote(string? value) =>
        value is null ? "unavailable" : $"\"{value.Replace("\"", "'")}\"";
}
