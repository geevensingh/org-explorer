using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static readonly List<Process> Applications = [];
    private static readonly ConditionalWeakTable<Process, BoundedProcessOutput> LaunchedOutputs = new();
    private static readonly ConditionalWeakTable<Process, object> TimedOutUiDiagnosticProbes = new();
    private static string diagnostics = "";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            BoundedProcessRunner.WaitForAdmissionGateIfPresent();
            if (args.Length == 3 && args[0] == "--profile-refresh-shard")
                return RunProfileRefreshShard(Path.GetFullPath(args[2]), args[1]);
            if (args.Length > 0 && args[0] == "--local-save-recovery-fixture")
                return RunLocalSaveRecoveryFixture(args);
            if (args.Length > 0 && args[0] is "--automatic-snapshot-fixture" or "--rich-scale-snapshot-fixture")
                return RunAutomaticSnapshotFixture(args);
            if (args.Length > 0 && args[0] == "--workspace-exit-fixture")
                return RunWorkspaceExitFixture(args);
            if (args.Length > 0 && args[0] == "--workspace-opening-fixture")
                return RunWorkspaceOpeningFixture(args);
            if (args.Length > 0 && args[0] == "--held-snapshot-fixture")
                return RunHeldSnapshotFixture(args);
            if (args.Length == 1 && args[0] is "--prepare-high-resolution" or "--verify-high-resolution" or "--verify-standard-display")
                return ConfigureDisplay(args[0]);
            var installer = args.Length == 4 && args[2] is "create" or "reopen" ||
                args.Length == 5 && args[2] == "update";
            if ((!installer && args.Length is < 1 or > 2) || !File.Exists(args[0]))
                throw new ArgumentException("Supply the normal built WPF executable path, optionally one named scenario.");
            var executable = Path.GetFullPath(args[0]);
            if (args.Length == 2 && args[1] == "--verify-ui-scale-handoff")
                return VerifyUiScaleLogicalHandoff(executable);
            if (args.Length == 2 && args[1] == "--verify-cutover-publication")
                return VerifyHostedCutoverContracts(executable, VerifyHostedPublicationContract);
            if (args.Length == 2 && args[1] == "--verify-cutover-note-modes")
                return VerifyHostedCutoverContracts(executable, VerifyHostedNoteModeContracts);
            if (args.Length == 2 && args[1] == "--verify-cutover-acknowledgment")
                return VerifyHostedCutoverContracts(executable, VerifyHostedAcknowledgmentContract);
            if (args.Length == 2 && args[1] == "--verify-cutover-failure-feedback")
                return VerifyHostedCutoverContracts(executable, VerifyHostedMutationFeedbackContracts);
            if (args.Length == 2 && args[1] == "--verify-cutover-incoming")
                return VerifyHostedCutoverContracts(executable, VerifyHostedIncomingContract);
            if (args.Length == 2 && args[1] == "--verify-cutover-close-publication")
                return VerifyHostedCutoverContracts(executable, VerifyHostedClosePublicationContracts);
            if (args.Length == 2 && args[1] == "--verify-cutover-recovery-copy")
                return VerifyHostedCutoverContracts(executable, VerifyRecoveredCopyContract);
            if (args.Length == 2 && args[1] == "--verify-quiet-save-status")
                return VerifyHostedCutoverContracts(executable, VerifyQuietSaveStatusContracts);
            if (args.Length == 2 && args[1] == "--verify-contextual-infobar")
                return VerifyHostedCutoverContracts(executable, VerifyContextualInfobarContracts);
            if (args.Length == 2 && args[1] == "--verify-unified-notices")
                return VerifyHostedCutoverContracts(executable, VerifyUnifiedInfobarNoticesContracts);
            if (args.Length == 2 && args[1] == "--verify-keyboard-shortcuts")
                return VerifyHostedCutoverContracts(executable, VerifyKeyboardShortcutsContracts);
            if (args.Length == 2 && args[1] == "--verify-local-recovery-cleanup")
                return VerifyHostedCutoverContracts(executable, VerifyLocalRecoveryCleanup);
            if (args.Length == 2 && args[1] == "--verify-independent-note-leave")
                return VerifyHostedCutoverContracts(executable, VerifyIndependentNoteLeaveContract);
            if (args.Length == 2 && args[1] == "--verify-import-recovery-admission")
                return VerifyHostedCutoverContracts(executable, VerifyImportRecoveryAdmission);
            if (args.Length == 2 && args[1] == "--verify-import-preview-sync")
                return VerifyHostedCutoverContracts(executable, VerifyImportPreviewSynchronization);
            if (args.Length == 2 && args[1] == "--verify-import-apply-observation")
                return VerifyHostedCutoverContracts(executable, VerifyImportApplyObservation);
            if (args.Length == 2 && args[1] == "--verify-import-apply-failure-cleanup")
                return VerifyHostedCutoverContracts(executable, VerifyImportObservationFailureCleanup);
            if (args.Length == 2 && args[1] == "--verify-import-review")
                return VerifyHostedCutoverContracts(executable, VerifyCompiledImportReview);
            if (args.Length == 2 && args[1] == "--verify-import-review-reused")
                return VerifyHostedCutoverContracts(executable, VerifyCompiledReusedImportReview);
            if (args.Length == 2 && args[1] == "--diagnose-rich-navigation")
                return VerifyHostedCutoverContracts(executable, DiagnoseCompiledRichNavigation);
            if (args.Length == 2 && args[1] == "--verify-manager-choice-demand")
                return VerifyHostedCutoverContracts(executable, VerifyManagerChoiceDemand);
            if (args.Length == 2 && args[1] == "--verify-current-search-storage")
                return VerifyHostedCutoverContracts(executable, VerifyCurrentSearchStorage);
            if (args.Length == 2 && args[1] == "--verify-inherited-note-mode")
                return VerifyHostedCutoverContracts(executable, VerifyRetainedInheritedTeamNoteMode);
            if (args.Length == 2 && args[1] == "--verify-people-opening")
                return VerifyHostedCutoverContracts(executable, VerifyAutomaticPeopleReading);
            if (args.Length == 2 && args[1] == "--verify-actual39-functional")
                return VerifyHostedCutoverContracts(executable, VerifyActual39FunctionalContracts);
            if (args.Length == 2 && args[1] == "--verify-note-read-demand")
                return VerifyHostedCutoverContracts(executable, VerifyNoteReadDemand);
            if (args.Length == 2 && args[1] == "--verify-normal-close-publication-preparation")
                return VerifyHostedCutoverContracts(executable, VerifyNormalClosePublicationPreparation);
            if (args.Length == 2 && args[1] == "--verify-rich-host-restoration")
                return VerifyHostedCutoverContracts(executable, VerifyRichHostRestoration);
            if (args.Length == 2 && args[1] == "--verify-compact-identity")
                return VerifyHostedCutoverContracts(executable, VerifyCompactIdentityReplay);
            if (args.Length == 2 && args[1] == "--verify-incoming-smoke-publication")
                return VerifyHostedCutoverContracts(executable, VerifyIncomingSmokePublication);
            if (args.Length == 2 && args[1] == "--verify-actualc38-note-readiness")
                return VerifyHostedCutoverContracts(executable, VerifyActualC38NoteReadinessContracts);
            if (args.Length == 2 && args[1] == "--verify-current1eee-note-contexts")
                return VerifyHostedCutoverContracts(executable, VerifyCurrent1eeeNoteContracts);
            if (args.Length == 2 && args[1] == "--verify-person-search-integration")
                return VerifyHostedCutoverContracts(executable, VerifyPersonSearchIntegration);
            if (args.Length == 2 && args[1] == "--verify-retained-search-overlay")
                return VerifyHostedCutoverContracts(executable,
                    (type, root) => VerifyPersonSearchIntegration(type, root, retainedOnly: true));
            if (args.Length == 2 && args[1] == "--verify-cutover-ordinary-fixture-state")
                return VerifyHostedCutoverContracts(executable, VerifyHostedOrdinaryFixtureStateContracts);
            if (args.Length == 2 && args[1] == "--verify-xaml") return VerifyCompiledXaml(executable);
            if (args.Length == 2 && args[1] == "--verify-workspace-opening")
                return VerifyCompiledXaml(executable, verifyWorkspaceOpening: true);
            if (args.Length == 2 && args[1] == "--verify-profile-submission") return VerifyProfileSubmissionDeadline();
            if (args.Length == 2 && args[1] == "--verify-team-name-copy")
                return VerifyHostedCutoverContracts(executable, VerifyCompiledOwnedTeamNameProfile);
            if (args.Length == 2 && args[1] == "--verify-exit") return VerifyCompiledXaml(executable, verifyExit: true);
            if (args.Length == 2 && args[1] == "--verify-exit-host-startup")
                return VerifyCompiledXaml(executable, verifyExitStartup: true);
            if (args.Length == 2 && args[1] == "--verify-snapshot-adoption")
                return VerifyCompiledXaml(executable, verifySnapshotAdoption: true);
            if (args.Length == 2 && args[1] == "--verify-legacy-save-feedback")
                return VerifyCompiledXaml(executable, verifyLegacySaveFeedback: true);
            if (args.Length == 2 && args[1] == "--verify-preferred-name-retention")
                return VerifyCompiledXaml(executable, verifyPreferredNameRetention: true);
            if (args.Length == 2 && args[1] == "--verify-preferred-name-snapshot-deferral")
                return VerifyCompiledXaml(executable, verifyPreferredSnapshotDeferral: true);
            if (args.Length == 2 && args[1] == "--verify-profile-note-refresh")
                return HarnessRuntime.Run("compiled-profile-note-refresh",
                    () => VerifyCompiledXaml(executable, verifyProfileNoteRefresh: true));
            if (args.Length == 2 && args[1] == "--verify-profile-refresh")
                return HarnessRuntime.Run("compiled-profile-refresh",
                    () => RunCompiledProfileRefresh(executable));
            if (args.Length == 2 && args[1] == "--verify-tree-presentation")
                return HarnessRuntime.Run("compiled-tree-presentation",
                    () => VerifyCompiledXaml(executable, verifyTreePresentation: true));
            if (args.Length == 2 && args[1] == "--verify-reporting-live-refresh")
                return VerifyHostedCutoverContracts(executable, (type, root) =>
                {
                    VerifyReportingLiveNameRefresh(type, root);
                    VerifyReopenedPeoplePreference(type, Path.Combine(root, "short-root"), shortenRoot: true);
                    VerifyReopenedPeoplePreference(type, Path.Combine(root, "reopen"));
                    VerifyReopenedPeoplePreference(type, Path.Combine(root, "reopen-ceiling"), layoutWidth: 1100);
                });
            if (args.Length == 2 && args[1] == "--verify-update-yield")
                return HarnessRuntime.Run("compiled-update-yield",
                    () => VerifyCompiledXaml(executable, verifyUpdateYield: true));
            var selection = new DesktopScenarioSelection(AppContext.BaseDirectory);
            var actions = new Dictionary<string, Action<string>>
            {
                ["profile-journey"] = root => RunProfileJourney(executable, root),
                ["draft-navigation"] = root => RunNavigationFeedbackFlow(executable, root),
                ["person-note-rendering"] = root => RunPersonNoteFlow(executable, root),
                ["team-context-history"] = root => RunTeamContextFlow(executable, root),
                ["search-favorites"] = root => RunSearchFavoriteFlow(executable, root),
                ["archival-navigation"] = root => RunPersonArchivalFlow(executable, root),
                ["compatibility-settings"] = root => RunWorkspaceCompatibilityFlow(executable, root),
                ["update-settings"] = root => RunUpdateSettingsFlow(executable, root),
                ["external-refresh"] = root => RunExternalRefreshFlow(executable, root),
                ["responsive-workspace"] = root => RunSearchFavoriteFlow(executable, root, responsive: true),
                ["responsive-draft-navigation"] = root => RunNavigationFeedbackFlow(executable, root, responsive: true),
                ["responsive-team-history"] = root => RunTeamContextFlow(executable, root, responsive: true),
                ["scale-navigation-rendering"] = root => RunScaleNavigationFlow(executable, root),
                ["scale-mutation-save-prefix"] = root => RunScaleMutationPrefix(executable, root),
                ["scale-mutation-delivery-tail"] = root => RunScaleMutationTail(executable, root)
            };
            if (!selection.All.Order().SequenceEqual(actions.Keys.Order()))
                throw new InvalidOperationException("The desktop manifests and real scenario implementations differ.");
            if (installer) actions.Add("installer-" + args[2], root =>
            {
                if (args[2] == "update") RunInstalledAutomaticUpdate(args, root);
                else RunInstallerFlow(args, root);
            });
            var selected = installer ? ["installer-" + args[2]] : selection.Select(args.Length == 1 ? null : args[1]);
            if (selected.Intersect(selection.HighResolution.Concat(selection.Scale)).Any())
                HostedDisplayPreparation.Verify(new WindowsHostedDisplay().Read());
            var results = Path.GetFullPath(Environment.GetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY") ??
                Path.Combine(".ci-results", "desktop"));
            Directory.CreateDirectory(results);
            var fixtures = Path.GetFullPath(Path.Combine(".test-workspaces", "desktop-" + Guid.NewGuid().ToString("N")));
            var scenarios = selected.Select(name => new SmokeScenario(name, root =>
            {
                diagnostics = Path.Combine(results, name + "-ui.log");
                var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
                Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", Path.Combine(root, "app-settings"));
                try { actions[name](root); }
                finally
                {
                    foreach (var process in Applications) { StopApplication(process); process.Dispose(); }
                    Applications.Clear();
                    Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings);
                }
            })).ToArray();
            return new SmokeScenarioRunner(scenarios).Run(fixtures, Path.Combine(results, "scenarios.json")) ? 0 : 1;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    internal static Process Launch(string path)
    {
        var settings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(settings) || !Path.IsPathFullyQualified(settings))
            throw new InvalidOperationException("Desktop fixtures require an explicit isolated app-settings directory before launching.");
        var start = new ProcessStartInfo(Path.GetFullPath(path))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var process = Process.Start(start)
            ?? throw new InvalidOperationException("WPF application did not launch.");
        var output = new BoundedProcessOutput();
        output.Attach(process);
        LaunchedOutputs.Add(process, output);
        Applications.Add(process);
        return process;
    }

    internal static ProcessOutputSnapshot SnapshotProcessOutput(Process process, bool waitBrieflyIfExited = false)
    {
        if (!LaunchedOutputs.TryGetValue(process, out var captured))
            return ProcessOutputSnapshot.NotCaptured;
        if (waitBrieflyIfExited)
            captured.WaitForCompletion(TimeSpan.FromMilliseconds(250));
        return captured.Snapshot();
    }

    internal static string ReadProcessStandardError(Process process)
    {
        if (LaunchedOutputs.TryGetValue(process, out var captured))
        {
            captured.WaitForCompletion(TimeSpan.FromMilliseconds(250));
            return captured.SnapshotStderr().Text;
        }
        try
        {
            return process.StartInfo.RedirectStandardError ? process.StandardError.ReadToEnd() : "<stderr not redirected>";
        }
        catch (InvalidOperationException error)
        {
            return $"<stderr unavailable: {error.Message}>";
        }
    }

    private static ProcessStateSnapshot CaptureProcessState(Process process, int? knownPid = null)
    {
        var pid = knownPid ?? SafeProcessRead(() => (int?)process.Id) ?? -1;
        string? probeError = null;
        try { process.Refresh(); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            probeError = $"{error.GetType().Name}: {error.Message}";
        }
        var hasExited = SafeProcessRead(() => (bool?)process.HasExited);
        var exitCode = hasExited == true ? SafeProcessRead(() => (int?)process.ExitCode) : null;
        var responding = hasExited == false ? SafeProcessRead(() => (bool?)process.Responding) : null;
        var mainWindowHandle = hasExited == false ? SafeProcessRead(() => (long?)process.MainWindowHandle.ToInt64()) : null;
        var mainWindowTitle = hasExited == false ? SafeProcessRead(() => process.MainWindowTitle) : null;
        var totalProcessorMs = SafeProcessRead(() => (double?)process.TotalProcessorTime.TotalMilliseconds);
        var userProcessorMs = SafeProcessRead(() => (double?)process.UserProcessorTime.TotalMilliseconds);
        var threadCount = hasExited == false ? SafeProcessRead(() => (int?)process.Threads.Count) : null;
        var ageMs = SafeProcessRead(() => (double?)(DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds);
        var workingSetBytes = hasExited == false ? SafeProcessRead(() => (long?)process.WorkingSet64) : null;
        return new(pid, hasExited, exitCode, responding, mainWindowHandle, mainWindowTitle,
            totalProcessorMs, userProcessorMs, threadCount, ageMs, workingSetBytes, probeError);
    }

    private static T? SafeProcessRead<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return default;
        }
    }

    private static UiDiagnosticCaptureResult CaptureTopLevelWindowDiagnostics(
        Process process, ProcessStateSnapshot processState, bool includeControls)
    {
        if (processState.ProcessId <= 0 || processState.HasExited == true)
            return new(Array.Empty<TopLevelWindowSnapshot>(), Array.Empty<WindowControlsSnapshot>(), null, TimedOut: false);
        if (TimedOutUiDiagnosticProbes.TryGetValue(process, out _))
            return new(Array.Empty<TopLevelWindowSnapshot>(), Array.Empty<WindowControlsSnapshot>(),
                "UI diagnostic probe skipped because a prior UI diagnostic probe already timed out for this process.",
                TimedOut: true);

        var result = StartupDiagnostics.CaptureBoundedUiDiagnostics(
            isCancelled => CaptureTopLevelWindowDiagnosticsCore(processState, includeControls, isCancelled),
            StartupDiagnostics.DefaultUiCaptureTimeout);
        if (result.TimedOut)
            TimedOutUiDiagnosticProbes.AddOrUpdate(process, new object());
        return result;
    }

    private static UiDiagnosticCaptureResult CaptureTopLevelWindowDiagnosticsCore(
        ProcessStateSnapshot processState, bool includeControls, Func<bool> isCancelled)
    {
        var windows = new List<TopLevelWindowSnapshot>();
        var controls = new List<WindowControlsSnapshot>();
        if (processState.ProcessId <= 0 || processState.HasExited == true || isCancelled())
            return new(windows, controls, null, TimedOut: false);

        try
        {
            var pid = processState.ProcessId;
            var windowCache = new CacheRequest { TreeScope = TreeScope.Element };
            windowCache.Add(AutomationElement.ProcessIdProperty);
            windowCache.Add(AutomationElement.NativeWindowHandleProperty);
            windowCache.Add(AutomationElement.ClassNameProperty);
            windowCache.Add(AutomationElement.ControlTypeProperty);
            windowCache.Add(AutomationElement.NameProperty);
            windowCache.Add(AutomationElement.AutomationIdProperty);
            windowCache.Add(AutomationElement.IsOffscreenProperty);
            windowCache.Add(AutomationElement.IsEnabledProperty);
            windowCache.Add(AutomationElement.BoundingRectangleProperty);

            var candidates = new List<(AutomationElement Element, bool FromFallback)>();
            var seenHandles = new HashSet<long>();
            using (windowCache.Activate())
            {
                var found = AutomationElement.RootElement.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ProcessIdProperty, pid));
                for (var i = 0; i < found.Count; i++)
                {
                    if (isCancelled()) return new(windows, controls, null, TimedOut: true);
                    var item = found[i];
                    candidates.Add((item, false));
                    try
                    {
                        var hwnd = (long)item.Cached.NativeWindowHandle;
                        if (hwnd != 0) seenHandles.Add(hwnd);
                    }
                    catch (ElementNotAvailableException) { }
                }
            }

            if (isCancelled()) return new(windows, controls, null, TimedOut: true);

            if (processState.MainWindowHandle is { } mainHwnd and not 0 && !seenHandles.Contains(mainHwnd))
            {
                try
                {
                    var fromHandle = AutomationElement.FromHandle((IntPtr)mainHwnd);
                    if (fromHandle is not null)
                    {
                        var cachedFallback = fromHandle.GetUpdatedCache(windowCache);
                        if (cachedFallback.Cached.ProcessId == pid)
                            candidates.Add((cachedFallback, true));
                    }
                }
                catch (Exception error) when (error is ElementNotAvailableException or ArgumentException or InvalidOperationException or COMException)
                {
                    windows.Add(new(mainHwnd, null, null, null, null, null, null, null, null, null,
                        FromMainWindowHandleFallback: true, ProbeError: $"{error.GetType().Name}: {error.Message}"));
                    if (includeControls)
                        controls.Add(new(mainHwnd, Array.Empty<WindowControlEntry>(),
                            $"fallback handle probe failed: {error.GetType().Name}: {error.Message}"));
                }
            }

            var markerCondition = new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "OpenSettings"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceOpening"));
            var markerCache = new CacheRequest { TreeScope = TreeScope.Element };
            markerCache.Add(AutomationElement.AutomationIdProperty);
            var controlCache = new CacheRequest { TreeScope = TreeScope.Element };
            controlCache.Add(AutomationElement.AutomationIdProperty);
            controlCache.Add(AutomationElement.NameProperty);

            foreach (var (element, fromFallback) in candidates)
            {
                if (isCancelled()) return new(windows, controls, null, TimedOut: true);
                long hwnd = 0;
                string? className = null, controlType = null, name = null, automationId = null, bounds = null, probeError = null;
                bool? isOffscreen = null, isEnabled = null, hasOpenSettings = null, hasWorkspaceOpening = null;
                IReadOnlyList<WindowControlEntry> entries = Array.Empty<WindowControlEntry>();
                string? controlsStatus = null;
                try
                {
                    var cached = element.Cached;
                    hwnd = cached.NativeWindowHandle;
                    className = cached.ClassName;
                    controlType = cached.ControlType?.ProgrammaticName;
                    name = cached.Name;
                    automationId = cached.AutomationId;
                    isOffscreen = cached.IsOffscreen;
                    isEnabled = cached.IsEnabled;
                    bounds = cached.BoundingRectangle.ToString();

                    if (processState.Responding == false)
                    {
                        probeError = "descendant probe skipped because process is not responding";
                        controlsStatus = probeError;
                    }
                    else if (windows.Count >= StartupDiagnostics.MaxFormattedWindows)
                    {
                        probeError = "descendant probe skipped beyond formatted window limit";
                        controlsStatus = probeError;
                    }
                    else if (isCancelled())
                    {
                        return new(windows, controls, null, TimedOut: true);
                    }
                    else if (includeControls)
                    {
                        var list = new List<WindowControlEntry>();
                        var openSettings = false;
                        var workspaceOpening = false;
                        using (controlCache.Activate())
                        {
                            var descendants = element.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                            for (var j = 0; j < descendants.Count; j++)
                            {
                                var id = descendants[j].Cached.AutomationId;
                                if (id.Length == 0) continue;
                                if (id == "OpenSettings") openSettings = true;
                                else if (id == "WorkspaceOpening") workspaceOpening = true;
                                list.Add(new(id, descendants[j].Cached.Name));
                            }
                        }
                        hasOpenSettings = openSettings;
                        hasWorkspaceOpening = workspaceOpening;
                        entries = list;
                    }
                    else
                    {
                        var openSettings = false;
                        var workspaceOpening = false;
                        using (markerCache.Activate())
                        {
                            var markers = element.FindAll(TreeScope.Descendants, markerCondition);
                            for (var j = 0; j < markers.Count; j++)
                            {
                                var id = markers[j].Cached.AutomationId;
                                if (id == "OpenSettings") openSettings = true;
                                else if (id == "WorkspaceOpening") workspaceOpening = true;
                            }
                        }
                        hasOpenSettings = openSettings;
                        hasWorkspaceOpening = workspaceOpening;
                    }
                }
                catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException)
                {
                    probeError = $"{error.GetType().Name}: {error.Message}";
                    controlsStatus = probeError;
                }

                windows.Add(new(hwnd, className, controlType, name, automationId, isOffscreen, isEnabled,
                    bounds, hasOpenSettings, hasWorkspaceOpening, fromFallback, probeError));
                if (includeControls)
                    controls.Add(new(hwnd, entries, controlsStatus));
            }

            return new(windows, controls, null, TimedOut: false);
        }
        catch (Exception error)
        {
            return new(windows, controls, $"{error.GetType().Name}: {error.Message}", TimedOut: false);
        }
    }

    private static string BuildAbnormalExitDiagnostics(Process process)
    {
        var processState = CaptureProcessState(process);
        var ui = CaptureTopLevelWindowDiagnostics(process, processState, includeControls: true);
        var output = SnapshotProcessOutput(process);
        return StartupDiagnostics.FormatAbnormalExitReport(processState, ui.Windows, ui.Controls, output, ui.CaptureError);
    }

    private static void StopApplication(Process process)
    {
        try
        {
            process.Refresh();
            if (process.HasExited) return;
        }
        catch (InvalidOperationException)
        {
            /* A using-scoped scenario already disposed this process. */
            return;
        }

        var report = BuildAbnormalExitDiagnostics(process);
        try
        {
            if (!string.IsNullOrWhiteSpace(diagnostics))
                File.AppendAllText(diagnostics, report);
        }
        finally
        {
            StartupDiagnostics.TerminateProcess(
                refresh: process.Refresh,
                hasExited: () => process.HasExited,
                kill: () => process.Kill(true),
                waitForExit: () => process.WaitForExit(5000));
        }
    }

    internal static AutomationElement FindWindow(Process process, bool allowOpening = false)
    {
        var pid = process.Id;
        var processCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, pid);
        var openSettingsCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, "OpenSettings");
        var openingCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceOpening");
        return ControlReadiness.AwaitApplicationWindow<AutomationElement>(
            ensureRunning: polls =>
            {
                process.Refresh();
                if (process.HasExited)
                    throw new InvalidOperationException(StartupDiagnostics.FormatEarlyExit(
                        pid, process.ExitCode, allowOpening, polls,
                        SnapshotProcessOutput(process, waitBrieflyIfExited: true)));
            },
            findTopLevelWindows: () =>
            {
                using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
                var found = AutomationElement.RootElement.FindAll(TreeScope.Children, processCondition);
                if (found.Count == 0) return Array.Empty<AutomationElement>();
                var list = new AutomationElement[found.Count];
                for (var i = 0; i < found.Count; i++) list[i] = found[i];
                return list;
            },
            findFallbackWindow: candidates =>
            {
                IntPtr handle;
                try { handle = process.MainWindowHandle; }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return null; }
                if (handle == IntPtr.Zero) return null;
                foreach (var candidate in candidates)
                {
                    try
                    {
                        if ((IntPtr)candidate.Current.NativeWindowHandle == handle) return null;
                    }
                    catch (ElementNotAvailableException) { }
                }
                using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
                AutomationElement? element;
                try { element = AutomationElement.FromHandle(handle); }
                catch (ArgumentException) { return null; }
                if (element is null) return null;
                return element.Current.ProcessId == pid ? element : null;
            },
            containsControl: (window, id) =>
            {
                using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
                var condition = id switch
                {
                    "OpenSettings" => openSettingsCondition,
                    "WorkspaceOpening" => openingCondition,
                    _ => new PropertyCondition(AutomationElement.AutomationIdProperty, id)
                };
                return window.FindFirst(TreeScope.Descendants, condition) is not null;
            },
            isTransientCandidateError: error => error is ElementNotAvailableException,
            awaitState: Await,
            allowOpening: allowOpening,
            onTimeout: (summary, error) =>
            {
                var processState = CaptureProcessState(process, pid);
                var ui = CaptureTopLevelWindowDiagnostics(process, processState, includeControls: false);
                var output = SnapshotProcessOutput(process, waitBrieflyIfExited: processState.HasExited == true);
                return new TimeoutException(
                    StartupDiagnostics.FormatWindowDiscoveryTimeout(
                        pid, allowOpening, summary, processState, ui.Windows, output, ui.CaptureError),
                    error);
            });
    }

    internal static AutomationElement Window(Process process, bool allowOpening = false)
    {
        var window = FindWindow(process, allowOpening);
        MaximizeWindow(process, window, allowOpening);
        return window;
    }

    private static void MaximizeWindow(Process process, AutomationElement window, bool allowOpening = false)
    {
        var pid = process.Id;
        var windowState = new CacheRequest { TreeScope = TreeScope.Element };
        windowState.Add(AutomationElement.NativeWindowHandleProperty);
        windowState.Add(AutomationElement.BoundingRectangleProperty);
        windowState.Add(WindowPattern.Pattern);
        windowState.Add(WindowPattern.WindowVisualStateProperty);
        windowState.Add(WindowPattern.WindowInteractionStateProperty);
        windowState.Add(WindowPattern.CanMaximizeProperty);
        windowState.Add(WindowPattern.IsModalProperty);
        var maximizeRequested = false;
        var patternObserved = false;
        var polls = 0;
        WindowVisualState? actualState = null;
        WindowInteractionState? interactionState = null;
        bool? canMaximize = null, isModal = null, nativeMaximized = null;
        System.Windows.Rect? observedBounds = null;
        var handle = IntPtr.Zero;
        try
        {
            ControlReadiness.AwaitMaximizedWindow<WindowPattern>(
                () =>
                {
                    polls++;
                    process.Refresh();
                    if (process.HasExited)
                        throw new InvalidOperationException(StartupDiagnostics.FormatEarlyExit(
                            pid, process.ExitCode, allowOpening, polls,
                            SnapshotProcessOutput(process, waitBrieflyIfExited: true), phase: "window maximize"));
                    var cached = window.GetUpdatedCache(windowState);
                    handle = (IntPtr)cached.Cached.NativeWindowHandle;
                    observedBounds = cached.Cached.BoundingRectangle;
                    nativeMaximized = handle != IntPtr.Zero && IsZoomed(handle);
                    if (!cached.TryGetCachedPattern(WindowPattern.Pattern, out var rawPattern) ||
                        rawPattern is not WindowPattern pattern)
                    {
                        patternObserved = false;
                        actualState = null;
                        interactionState = null;
                        canMaximize = null;
                        isModal = null;
                        return null;
                    }
                    patternObserved = true;
                    var current = pattern.Cached;
                    actualState = current.WindowVisualState;
                    interactionState = current.WindowInteractionState;
                    canMaximize = current.CanMaximize;
                    isModal = current.IsModal;
                    return new(pattern,
                        interactionState == WindowInteractionState.ReadyForUserInteraction,
                        canMaximize.Value, isModal.Value,
                        actualState == WindowVisualState.Maximized, nativeMaximized.Value);
                },
                pattern =>
                {
                    maximizeRequested = true;
                    try { pattern.SetWindowVisualState(WindowVisualState.Maximized); }
                    catch (ElementNotAvailableException error)
                    {
                        // Await may retry unavailable observations, never a refused maximize action.
                        throw new InvalidOperationException("Actual application window refused maximize.", error);
                    }
                }, Await);
        }
        catch (TimeoutException error)
        {
            var nativeBounds = handle != IntPtr.Zero
                ? NativeResizeBounds(handle)
                : "nativeWindowHandle=0";
            throw new TimeoutException(
                "Application window did not reach maximized state within 20 seconds. " +
                $"requestedState=Maximized; patternObserved={patternObserved}; maximizeRequested={maximizeRequested}; " +
                $"actualState={actualState}; interactionState={interactionState}; canMaximize={canMaximize}; isModal={isModal}; " +
                $"nativeMaximized={nativeMaximized}; windowPx={observedBounds}; {nativeBounds}", error);
        }
    }

    private static string DescribeWindowState(AutomationElement window)
    {
        var handle = (IntPtr)window.Current.NativeWindowHandle;
        var visualState = window.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern)
            ? ((WindowPattern)pattern).Current.WindowVisualState.ToString() : "unavailable";
        return $"visualState={visualState}; nativeMaximized={handle != IntPtr.Zero && IsZoomed(handle)}";
    }
    internal static AutomationElement Find(AutomationElement window, string id, ControlType? controlType = null)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
        Condition condition = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        if (controlType is not null)
            condition = new AndCondition(condition, new PropertyCondition(AutomationElement.ControlTypeProperty, controlType));
        return window.FindFirst(TreeScope.Descendants, condition)
            ?? throw new InvalidOperationException("Missing actual UI control: " + id);
    }
    internal static void Set(AutomationElement window, string id, string value)
    {
        var pattern = ControlReadiness.AwaitPattern(() => Find(window, id), control => control.Current.IsEnabled,
            control => (ValuePattern)control.GetCurrentPattern(ValuePattern.Pattern), Await);
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeSetValue);
        pattern.SetValue(value);
    }
    internal static void Click(AutomationElement window, string id, ControlType? controlType = null)
    {
        var pattern = ControlReadiness.AwaitPattern(() => Find(window, id, controlType), control => control.Current.IsEnabled,
            control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern), Await);
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
        pattern.Invoke();
    }
    private static string Status(AutomationElement window) => window.Current.HelpText;
    private static string Activity(AutomationElement window) => window.Current.ItemStatus;
    private static string NoteFeedback(AutomationElement window, string scope) =>
        Find(window, scope + "NotesSurface").Current.ItemStatus;
    private static string Freshness(AutomationElement window) => Find(window, "WorkspaceChrome").Current.ItemStatus;
    private static string WorkspacePath(AutomationElement window) => Find(window, "WorkspaceChrome").Current.HelpText;

    private static void AwaitCompactPeopleOverlayDismissed(AutomationElement window, bool requireOpenPeopleFocus = false) =>
        Await(() =>
        {
            if (!requireOpenPeopleFocus) return !IsVisible(window, "PeopleNavigation");
            var state = ControlObservation.Capture(window, "PeopleNavigation", "OpenPeople");
            return !state.IsVisible("PeopleNavigation") && state.Contains("OpenPeople") &&
                state["OpenPeople"].Cached.HasKeyboardFocus;
        });

    private static void DismissCompactPeopleOverlay(AutomationElement window, bool requireOpenPeopleFocus = false)
    {
        Click(window, "OpenPeople");
        AwaitCompactPeopleOverlayDismissed(window, requireOpenPeopleFocus);
    }

    private static void PickWorkspaceFolder(AutomationElement window, string? folder,
        string action = "OpenWorkspace", Action? observePicker = null)
    {
        RequireSmokeSelectableFolder(folder);
        ControlReadiness.AwaitPattern(() => Find(window, action),
            control => control.Current.IsEnabled && !control.Current.IsOffscreen,
            control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern), Await).Invoke();
        AutomationElement? FindPicker()
        {
            var condition = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
                new PropertyCondition(AutomationElement.NameProperty, "Open Workspace"));
            return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition) ??
                window.FindFirst(TreeScope.Descendants, condition);
        }
        AutomationElement? picker = null;
        Await(() => (picker = FindPicker()) is not null && !picker.Current.IsOffscreen);
        observePicker?.Invoke();
        if (folder is not null)
        {
            AutomationElement FolderEntry() => Find(picker!, "1152", ControlType.Edit);
            var entry = ControlReadiness.AwaitPattern(FolderEntry, control => control.Current.IsEnabled,
                control => (ValuePattern)control.GetCurrentPattern(ValuePattern.Pattern), Await);
            entry.SetValue(Path.GetFullPath(folder));
            if (entry.Current.Value != Path.GetFullPath(folder))
                throw new InvalidOperationException("The native picker did not retain the requested folder entry.");
        }
        Click(picker!, folder is null ? "2" : "1", ControlType.Button);
        Await(() => FindPicker() is null);
    }

    private static void RequireSmokeSelectableFolder(string? folder)
    {
        if (folder is not null && !Directory.Exists(folder))
            throw new InvalidOperationException("The scenario must explicitly prepare a selectable folder before opening the native picker: " + folder);
    }

    private static void ShowTechnicalSettings(AutomationElement window)
    {
        SetSettingsVisible(window, true);
        var details = Find(window, "TechnicalDetails");
        var expansion = (ExpandCollapsePattern)details.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        if (expansion.Current.ExpandCollapseState != ExpandCollapseState.Expanded) expansion.Expand();
        Await(() => expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded);
    }
    private static void SetSettingsVisible(AutomationElement window, bool visible)
    {
        bool IsOpen()
        {
            var title = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SettingsTitle"));
            return title is not null && !title.Current.IsOffscreen;
        }
        if (IsOpen() == visible) return;
        Click(window, "OpenSettings");
        Await(() => IsOpen() == visible);
    }
    private static void AwaitLocalWorkIdle(AutomationElement window)
    {
        Await(() => IsLocalWorkIdle(window));
    }
    private static bool IsLocalWorkIdle(AutomationElement window) =>
        LocalWorkObservation.Observe(() => Activity(window), () => Status(window), () => ReadIdleControls(window));

    private static IReadOnlyList<LocalWorkObservation.Control> ReadIdleControls(AutomationElement window)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.ItemStatusProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        AutomationElementCollection controls;
        using (cache.Activate())
            controls = window.FindAll(TreeScope.Descendants, new OrCondition(
                new[] { "Email", "WorkspaceStart", "PersonNotesSurface", "TeamNotesSurface",
                    "SettingsTitle", "WorkspaceStartupStatus", "RetryStartupWorkspace", "ChooseAnotherWorkspace",
                    "NoticeSummary", "NoticeChooseWorkspace", "NoticeRetry", "WorkspaceSaveStatus" }
                    .Select(id => new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray()));
        return controls.Cast<AutomationElement>().Select(control => new LocalWorkObservation.Control(
            control.Cached.AutomationId, control.Cached.Name, control.Cached.ItemStatus,
            control.Cached.IsOffscreen, control.Cached.IsEnabled)).ToArray();
    }
    private static void AssertValue(AutomationElement window, string id, string expected)
    {
        var actual = Value(window, id);
        if (actual != expected) throw new InvalidOperationException($"{id}: expected '{expected}', got '{actual}'.");
    }
    internal static void OpenPerson(AutomationElement window, params string[] ancestors)
    {
        AwaitLocalWorkIdle(window);
        EnsurePeopleBrowsing(window);
        foreach (var email in ancestors)
        {
            AutomationElement? ancestor = null;
            Await(() => (ancestor = Find(window, "People").FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, email))) is not null);
            var expand = (ExpandCollapsePattern)ancestor!.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            expand.Expand();
            Await(() => expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded);
            expand.Collapse();
            Await(() => expand.Current.ExpandCollapseState == ExpandCollapseState.Collapsed);
            expand.Expand();
        }
        SelectTreePerson(window, "avery@example.com");
        Await(() => Find(window, "EditPreferredName").Current.IsEnabled);
    }
    private static void NavigateToManager(AutomationElement window, string email)
    {
        AwaitLocalWorkIdle(window);
        Click(window, "NavigateManager");
        Await(() => Find(window, "Email").Current.Name == email);
    }
    internal static void Close(Process process)
    {
        AwaitLocalWorkIdle(FindWindow(process));
        process.CloseMainWindow();
        if (!process.WaitForExit(10000)) throw new TimeoutException("App did not close normally.");
    }
    internal static void Await(Func<bool> condition)
    {
        using var waiting = HarnessRuntime.Measure(HarnessRuntime.Work.NativeWait);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(20))
        {
            try
            {
                using var observation = HarnessRuntime.Measure(HarnessRuntime.Work.Observation);
                if (condition()) return;
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Missing actual UI control:", StringComparison.Ordinal)) { }
            Thread.Sleep(100);
        }
        throw new TimeoutException("Actual UI condition did not become true within 20 seconds.");
    }
}
