using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace OrgExplorer.Desktop.Smoke;

internal sealed class BoundedProcessOutput
{
    internal const int DefaultMaxChars = 4096;
    private readonly int maxChars;
    private readonly object gate = new();
    private readonly StringBuilder stdout = new();
    private readonly StringBuilder stderr = new();
    private readonly ManualResetEventSlim stdoutClosed = new(false);
    private readonly ManualResetEventSlim stderrClosed = new(false);
    private int stdoutTotalChars;
    private int stderrTotalChars;
    private int stdoutLines;
    private int stderrLines;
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
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) stdoutClosed.Set();
            else AppendStdout(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) stderrClosed.Set();
            else AppendStderr(e.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    internal void AppendStdout(string? line) => Append(stdout, line, ref stdoutLines, ref stdoutTotalChars, ref stdoutTruncated);

    internal void AppendStderr(string? line) => Append(stderr, line, ref stderrLines, ref stderrTotalChars, ref stderrTruncated);

    internal void CompleteStdout() => stdoutClosed.Set();

    internal void CompleteStderr() => stderrClosed.Set();

    internal bool WaitForCompletion(TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        if (!stdoutClosed.Wait(timeout)) return false;
        var remaining = timeout - deadline.Elapsed;
        return remaining > TimeSpan.Zero ? stderrClosed.Wait(remaining) : stderrClosed.IsSet;
    }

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

    private void Append(StringBuilder target, string? line, ref int lines, ref int totalChars, ref bool truncated)
    {
        if (line is null) return;
        lock (gate)
        {
            var prefix = lines > 0 ? Environment.NewLine : "";
            lines++;
            var combined = prefix + line;
            totalChars += combined.Length;
            if (truncated) return;
            var remaining = maxChars - target.Length;
            if (remaining <= 0)
            {
                truncated = true;
                return;
            }
            if (combined.Length <= remaining)
            {
                target.Append(combined);
            }
            else
            {
                target.Append(combined, 0, remaining);
                truncated = true;
            }
        }
    }

    internal sealed record StreamSnapshot(string Text, int TotalChars, bool Truncated);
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

internal static class StartupDiagnostics
{
    internal const int MaxFormattedWindows = 16;
    private const int MaxInlineStreamChars = 1024;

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
            text.AppendLine(CultureInfo.InvariantCulture, $"Top-level UIA windows for PID {processState.ProcessId}: none.");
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
                : $"[none; uiCaptureError={Quote(uiCaptureError)}]";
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
