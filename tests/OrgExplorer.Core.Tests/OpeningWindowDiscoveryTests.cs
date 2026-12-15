using System.ComponentModel;
using System.Diagnostics;
using OrgExplorer.Desktop.Smoke;
using OrgExplorer.Installer.ProcessFixture;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Collection("RealOsProcessAndFilesystem")]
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
        capture.AppendStderr("first-line\n");
        capture.AppendStderr("second-line-exceeds-budget\n");
        capture.AppendStderr("third-line-still-counted");

        var snapshot = capture.Snapshot();
        Assert.True(snapshot.Captured);
        Assert.True(snapshot.Stderr.Truncated);
        Assert.Equal(24, snapshot.Stderr.Text.Length);
        Assert.Equal("first-line\nsecond-line-exceeds-budget\nthird-line-still-counted".Length, snapshot.Stderr.TotalChars);

        var message = StartupDiagnostics.FormatEarlyExit(4242, -532462766, allowOpening: true, polls: 3, snapshot);
        Assert.StartsWith("App exited with -532462766.", message);
        Assert.Contains("pid=4242; allowOpening=True; polls=3", message);
        Assert.Contains("truncated; totalChars=", message);
        Assert.Contains("stdout=<empty>", message);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Bounded_ui_diagnostic_capture_enforces_deadline_and_preserves_process_and_output_diagnostics()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var workerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = false;
        try
        {
            var elapsed = Stopwatch.StartNew();
            var captured = StartupDiagnostics.CaptureBoundedUiDiagnostics(isCancelled =>
            {
                try
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    observedCancellation = isCancelled();
                    return new(Array.Empty<TopLevelWindowSnapshot>(), Array.Empty<WindowControlsSnapshot>(), null, TimedOut: false);
                }
                finally
                {
                    workerFinished.TrySetResult();
                }
            }, TimeSpan.FromMilliseconds(150));
            elapsed.Stop();

            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)), "UI diagnostic worker did not start.");
            Assert.True(captured.TimedOut);
            Assert.Empty(captured.Windows);
            Assert.Empty(captured.Controls);
            Assert.Contains("timed out", captured.CaptureError, StringComparison.OrdinalIgnoreCase);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3),
                $"Bounded UI diagnostic capture did not return promptly after timeout ({elapsed.Elapsed}).");

            var processState = new ProcessStateSnapshot(
                9001, false, null, false, 0xBEEF, "Org explorer", 250.0, 200.0, 12, 20100.0, 96L * 1024 * 1024, null);
            var output = new BoundedProcessOutput();
            output.AppendStderr("stalled before window ready");
            var summary = new ControlReadiness.WindowDiscoverySummary(100, true, 1, 1, 0, 0);

            var timeoutText = StartupDiagnostics.FormatWindowDiscoveryTimeout(
                9001, allowOpening: false, summary, processState, captured.Windows, output.Snapshot(), captured.CaptureError);
            Assert.Contains("responding=False; mainWindowHandle=0xBEEF", timeoutText);
            Assert.Contains("topLevelWindows=[unavailable; uiCaptureError=", timeoutText);
            Assert.Contains("stderr=\"stalled before window ready\"", timeoutText);

            var abnormalText = StartupDiagnostics.FormatAbnormalExitReport(
                processState, captured.Windows, captured.Controls, output.Snapshot(), captured.CaptureError);
            Assert.Contains("Process state: hasExited=False; exitCode=unavailable; responding=False", abnormalText);
            Assert.Contains("Child stderr: stalled before window ready", abnormalText);
            Assert.Contains("UI diagnostic capture failed: UI diagnostic probe timed out", abnormalText);
            Assert.Contains("Top-level UIA windows for PID 9001: unavailable.", abnormalText);
        }
        finally
        {
            release.Set();
        }

        await workerFinished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(observedCancellation, "Stalled diagnostic worker should observe cancellation after timeout.");
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Terminate_process_suppresses_win32_error_only_when_exit_is_confirmed_and_propagates_live_kill_failures()
    {
        var kills = 0;
        var waits = 0;
        StartupDiagnostics.TerminateProcess(() => { }, () => true, () => kills++, () => waits++);
        Assert.Equal(0, kills);
        Assert.Equal(0, waits);

        var exitedAfterRace = false;
        StartupDiagnostics.TerminateProcess(
            refresh: () => { },
            hasExited: () => exitedAfterRace,
            kill: () =>
            {
                kills++;
                exitedAfterRace = true;
                throw new Win32Exception(5, "Access is denied.");
            },
            waitForExit: () => waits++);
        Assert.Equal(1, kills);
        Assert.Equal(0, waits);

        var liveFailure = new Win32Exception(5, "Access is denied while process remains alive.");
        var observedLive = Assert.Throws<Win32Exception>(() => StartupDiagnostics.TerminateProcess(
            refresh: () => { },
            hasExited: () => false,
            kill: () => throw liveFailure,
            waitForExit: () => waits++));
        Assert.Same(liveFailure, observedLive);
        Assert.Equal(0, waits);

        var unconfirmedCheck = 0;
        var observedUnconfirmed = Assert.Throws<Win32Exception>(() => StartupDiagnostics.TerminateProcess(
            refresh: () => { },
            hasExited: () => ++unconfirmedCheck == 1 ? false : throw new Win32Exception(5, "Cannot query exit state."),
            kill: () => throw liveFailure,
            waitForExit: () => waits++));
        Assert.Same(liveFailure, observedUnconfirmed);
        Assert.Equal(0, waits);

        StartupDiagnostics.TerminateProcess(() => { }, () => false, () => kills++, () => waits++);
        Assert.Equal(2, kills);
        Assert.Equal(1, waits);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("!")]
    [InlineData("unterminated-startup-error-without-newline")]
    public void Bounded_process_output_captures_unterminated_stderr_while_child_is_stalled(string message)
    {
        var token = Guid.NewGuid().ToString("N");
        var flushedName = @"Local\OrgExplorer-stream-flushed-" + token;
        var releaseName = @"Local\OrgExplorer-stream-release-" + token;
        using var flushed = new EventWaitHandle(false, EventResetMode.ManualReset, flushedName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        using var process = Process.Start(ProcessFixtureStart("stream-partial-stall", flushedName, releaseName, message));
        Assert.NotNull(process);
        try
        {
            var output = new BoundedProcessOutput(maxChars: 256);
            output.Attach(process!);
            Assert.True(flushed.WaitOne(TimeSpan.FromSeconds(10)), "Controlled child did not flush partial stderr.");

            var deadline = Stopwatch.StartNew();
            var observed = "";
            while (deadline.Elapsed < TimeSpan.FromSeconds(15))
            {
                observed = output.Snapshot().Stderr.Text;
                if (observed == message) break;
#pragma warning disable RS0030 // Real-OS wait: child process partial stderr pipe delivery while process remains stalled
                Thread.Sleep(25);
#pragma warning restore RS0030
            }

            process!.Refresh();
            Assert.False(process.HasExited, "Controlled child should still be stalled when partial stderr is observed.");
            Assert.Equal(message, observed);
            Assert.False(output.WaitForCompletion(TimeSpan.FromMilliseconds(50)));

            release.Set();
            Assert.True(process.WaitForExit(15000), "Controlled child did not exit after release.");
            Assert.Equal(0, process.ExitCode);
            Assert.True(output.WaitForCompletion(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            release.Set();
            process!.Refresh();
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(15000);
            }
        }
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Bounded_process_output_drains_both_stdout_and_stderr_past_pipe_capacity_and_truncation_cap_without_deadlock()
    {
        const int charsPerStream = 131072; // 128 KiB per stream (>32x 4 KiB pipe buffer and >32x 4,096-char cap)
        using var process = Process.Start(ProcessFixtureStart("stream-flood", charsPerStream.ToString()));
        Assert.NotNull(process);
        try
        {
            var output = new BoundedProcessOutput(maxChars: BoundedProcessOutput.DefaultMaxChars);
            output.Attach(process!);
            Assert.True(process!.WaitForExit(15000), "Controlled child deadlocked while flooding stdout and stderr.");
            Assert.Equal(0, process.ExitCode);
            Assert.True(output.WaitForCompletion(TimeSpan.FromSeconds(15)), "Stream drain tasks did not finish after child exit.");

            var snapshot = output.Snapshot();
            Assert.True(snapshot.Captured);

            Assert.True(snapshot.Stdout.Truncated);
            Assert.Equal(BoundedProcessOutput.DefaultMaxChars, snapshot.Stdout.Text.Length);
            Assert.Equal(charsPerStream, snapshot.Stdout.TotalChars);
            Assert.StartsWith("OUT:", snapshot.Stdout.Text, StringComparison.Ordinal);

            Assert.True(snapshot.Stderr.Truncated);
            Assert.Equal(BoundedProcessOutput.DefaultMaxChars, snapshot.Stderr.Text.Length);
            Assert.Equal(charsPerStream, snapshot.Stderr.TotalChars);
            Assert.StartsWith("ERR:", snapshot.Stderr.Text, StringComparison.Ordinal);
        }
        finally
        {
            process!.Refresh();
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(15000);
            }
        }
    }

    private static ProcessStartInfo ProcessFixtureStart(params string[] arguments)
    {
        var runtimeConfig = Path.ChangeExtension(typeof(OpeningWindowDiscoveryTests).Assembly.Location, ".runtimeconfig.json");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(runtimeConfig);
        start.ArgumentList.Add(typeof(DeferredUninstall).Assembly.Location);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }
}
