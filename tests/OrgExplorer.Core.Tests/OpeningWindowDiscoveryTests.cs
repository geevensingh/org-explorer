using System.Diagnostics;
using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class OpeningWindowDiscoveryTests
{
    [Fact]
    [Trait("Category", "Runner")]
    public void Captured_loading_window_without_Explorer_controls_is_discoverable()
    {
        var controls = new HashSet<string>(StringComparer.Ordinal)
        {
            "TitleBar", "SystemMenuBar", "WorkspaceOpening", "OpeningLocation", "OpeningStep",
            "OpeningCompleted", "OpeningElapsed", "OpeningSlow", "OpeningDetails", "CopyOpeningDiagnostics"
        };
        Assert.True(ControlReadiness.IsApplicationWindow(controls.Contains, allowOpening: true),
            "Run 46200631022 compatibility-settings captured an actual loading window without OpenSettings.");
        Assert.False(ControlReadiness.IsApplicationWindow(controls.Contains));
        Assert.False(ControlReadiness.IsApplicationWindow(id => id == "TitleBar", allowOpening: true));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Startup_timeout_and_abnormal_exit_diagnostics_report_process_windows_and_output()
    {
        var summary = new ControlReadiness.WindowDiscoverySummary(
            Polls: 133,
            EverSawCandidateWindow: true,
            MaxCandidateCount: 2,
            LastCandidateCount: 1,
            TransientCandidateErrors: 3,
            FallbackCandidatesTried: 1);
        var processState = new ProcessStateSnapshot(
            ProcessId: 8272,
            HasExited: false,
            ExitCode: null,
            Responding: true,
            MainWindowHandle: 0x1A2B,
            MainWindowTitle: "Org explorer 0.1.0",
            TotalProcessorMs: 145.2,
            UserProcessorMs: 91.5,
            ThreadCount: 11,
            AgeMs: 20068.4,
            WorkingSetBytes: 64L * 1024 * 1024,
            ProbeError: null);
        var windows = new[]
        {
            new TopLevelWindowSnapshot(0x1001, "AuxiliaryClass", "ControlType.Window", "", "", true, true,
                "Empty", false, false, false, null),
            new TopLevelWindowSnapshot(0x1A2B, "HwndWrapper[OrgExplorer]", "ControlType.Window", "Org explorer", "",
                false, true, "0,0,1100,900", false, true, true, null)
        };
        var output = new BoundedProcessOutput(maxChars: 64);
        output.AppendStderr("Unhandled startup warning");
        output.AppendStdout("Diagnostic stdout line");

        var timeoutMessage = StartupDiagnostics.FormatWindowDiscoveryTimeout(
            8272, allowOpening: false, summary, processState, windows, output.Snapshot());

        Assert.StartsWith("Application window was not discovered within 20 seconds.", timeoutMessage);
        Assert.Contains("pid=8272; allowOpening=False; polls=133; everSawCandidateWindow=True; maxCandidateCount=2; lastCandidateCount=1; transientCandidateErrors=3; fallbackCandidatesTried=1", timeoutMessage);
        Assert.Contains("responding=True; mainWindowHandle=0x1A2B; mainWindowTitle=\"Org explorer 0.1.0\"", timeoutMessage);
        Assert.Contains("totalCpuMs=145.2; userCpuMs=91.5; threads=11; ageMs=20068.4; workingSetMb=64.0", timeoutMessage);
        Assert.Contains("hwnd=0x1001", timeoutMessage);
        Assert.Contains("hwnd=0x1A2B", timeoutMessage);
        Assert.Contains("hasOpenSettings=False, hasWorkspaceOpening=True, source=MainWindowHandleFallback", timeoutMessage);
        Assert.Contains("stderr=\"Unhandled startup warning\"", timeoutMessage);
        Assert.Contains("stdout=\"Diagnostic stdout line\"", timeoutMessage);

        var controls = new[]
        {
            new WindowControlsSnapshot(0x1001, Array.Empty<WindowControlEntry>(), null),
            new WindowControlsSnapshot(0x1A2B, [new WindowControlEntry("WorkspaceOpening", "Opening workspace")], null)
        };
        var abnormal = StartupDiagnostics.FormatAbnormalExitReport(processState, windows, controls, output.Snapshot());
        Assert.StartsWith("Abnormal scenario exit; app PID 8272.", abnormal);
        Assert.Contains("Top-level UIA windows for PID 8272: 2.", abnormal);
        Assert.Contains("Top-level window[0]: hwnd=0x1001", abnormal);
        Assert.Contains("Controls: none with AutomationId.", abnormal);
        Assert.Contains("Top-level window[1]: hwnd=0x1A2B", abnormal);
        Assert.Contains("WorkspaceOpening: Opening workspace", abnormal);
        Assert.Contains("Child stderr: Unhandled startup warning", abnormal);

        var noWindows = StartupDiagnostics.FormatAbnormalExitReport(
            processState with { MainWindowHandle = 0, MainWindowTitle = "" },
            Array.Empty<TopLevelWindowSnapshot>(),
            Array.Empty<WindowControlsSnapshot>(),
            ProcessOutputSnapshot.NotCaptured);
        Assert.Contains("Top-level UIA windows for PID 8272: none.", noWindows);
        Assert.Contains("Child stderr: <not captured>", noWindows);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Early_exit_formatting_preserves_exit_code_prefix_and_truncates_large_output_bounds()
    {
        var capture = new BoundedProcessOutput(maxChars: 24);
        capture.AppendStderr("first-line");
        capture.AppendStderr("second-line-exceeds-budget");
        capture.AppendStderr("third-line-still-counted");

        var snapshot = capture.Snapshot();
        Assert.True(snapshot.Captured);
        Assert.True(snapshot.Stderr.Truncated);
        Assert.Equal(24, snapshot.Stderr.Text.Length);
        Assert.True(snapshot.Stderr.TotalChars > 24);

        var message = StartupDiagnostics.FormatEarlyExit(4242, -532462766, allowOpening: true, polls: 3, snapshot);
        Assert.StartsWith("App exited with -532462766.", message);
        Assert.Contains("pid=4242; allowOpening=True; polls=3", message);
        Assert.Contains("truncated; totalChars=", message);
        Assert.Contains("stdout=<empty>", message);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Bounded_process_output_drains_real_child_stdout_and_stderr_without_deadlock()
    {
        var start = new ProcessStartInfo("dotnet", "--info")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start);
        Assert.NotNull(process);
        var output = new BoundedProcessOutput(maxChars: 128);
        output.Attach(process!);
        Assert.True(process!.WaitForExit(15000));
        Assert.True(output.WaitForCompletion(TimeSpan.FromSeconds(5)));

        var snapshot = output.Snapshot();
        Assert.True(snapshot.Captured);
        Assert.True(snapshot.Stdout.TotalChars > 128);
        Assert.True(snapshot.Stdout.Truncated);
        Assert.Equal(128, snapshot.Stdout.Text.Length);
    }
}
