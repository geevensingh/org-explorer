using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Condition = System.Windows.Automation.Condition;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static readonly List<Process> Applications = [];
    private static readonly ConditionalWeakTable<Process, BoundedProcessOutput> LaunchedOutputs = new();
    private static readonly ConditionalWeakTable<Process, object> TimedOutUiDiagnosticProbes = new();
    private static string diagnostics = "";
    private static ControlReadiness.UiWaitDeadlines currentUiDeadlines = ControlReadiness.OrdinaryUiDeadlines;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "--rich-scale-snapshot-fixture")
                return RunRichScaleSnapshotFixture(args);
            if (args.Length > 0 && args[0] == "--workspace-opening-fixture")
                return RunWorkspaceOpeningFixture(args);
            if (args.Length == 1 && args[0] is "--prepare-high-resolution" or "--verify-high-resolution" or "--verify-standard-display")
                return ConfigureDisplay(args[0]);
            var installer = args.Length == 4 && args[2] is "create" or "reopen" ||
                args.Length == 5 && args[2] == "update";
            if ((!installer && args.Length is < 1 or > 2) || !File.Exists(args[0]))
                throw new ArgumentException("Supply the normal built WPF executable path, optionally one named scenario.");
            var executable = Path.GetFullPath(args[0]);
            var selection = new DesktopScenarioSelection(AppContext.BaseDirectory);
            var actions = new Dictionary<string, Action<string>>
            {
                ["smoke-profile-and-pixels"] = root => RunSmokeProfileAndPixels(executable, root),
                ["smoke-notes-search-and-refresh"] = root => RunSmokeNotesSearchAndRefresh(executable, root),
                ["smoke-lifecycle-and-updates"] = root => RunSmokeLifecycleAndUpdates(executable, root),
                ["smoke-responsive-layout"] = root => RunSmokeResponsiveLayout(executable, root),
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
                var previousDeadlines = currentUiDeadlines;
                currentUiDeadlines = ControlReadiness.UiDeadlinesForScenario(name, selection.Scale);
                var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
                Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", Path.Combine(root, "app-settings"));
                try { actions[name](root); }
                catch
                {
                    foreach (var process in Applications)
                    {
                        try
                        {
                            process.Refresh();
                            if (!process.HasExited)
                                CaptureFailureEvidence(FindWindow(process, allowOpening: true), "failure-frame-" + process.Id);
                        }
                        catch { /* Best-effort failure screenshot must never obscure the primary assertion. */ }
                    }
                    throw;
                }
                finally
                {
                    foreach (var process in Applications) { StopApplication(process); process.Dispose(); }
                    Applications.Clear();
                    currentUiDeadlines = previousDeadlines;
                    Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings);
                }
            })).ToArray();
            return new SmokeScenarioRunner(scenarios).Run(fixtures, Path.Combine(results, "scenarios.json")) ? 0 : 1;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private sealed class ControlObservation
    {
        private readonly Dictionary<string, AutomationElement> controls = new(StringComparer.Ordinal);

        private ControlObservation(AutomationElementCollection elements)
        {
            foreach (AutomationElement element in elements)
                controls.TryAdd(element.Cached.AutomationId, element);
        }

        internal static ControlObservation Capture(AutomationElement window, params string[] ids) =>
            Capture(window, new CacheRequest { TreeScope = TreeScope.Element }, ids);

        internal static ControlObservation Capture(AutomationElement window, CacheRequest request, params string[] ids)
        {
            var conditions = ids.Distinct(StringComparer.Ordinal)
                .Select(id => (Condition)new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray();
            if (conditions.Length == 0) throw new ArgumentException("Supply the controls to observe.", nameof(ids));
            foreach (var property in new[] { AutomationElement.AutomationIdProperty, AutomationElement.NameProperty,
                AutomationElement.ControlTypeProperty, AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
                AutomationElement.IsKeyboardFocusableProperty, AutomationElement.HasKeyboardFocusProperty,
                AutomationElement.BoundingRectangleProperty, AutomationElement.HelpTextProperty, AutomationElement.ItemStatusProperty })
                request.Add(property);
            using (request.Activate())
                return new(window.FindAll(TreeScope.Descendants,
                    conditions.Length == 1 ? conditions[0] : new OrCondition(conditions)));
        }

        internal AutomationElement this[string id] => controls.TryGetValue(id, out var control)
            ? control : throw new InvalidOperationException("Missing actual UI control: " + id);

        internal bool Contains(string id) => controls.ContainsKey(id);

        internal bool IsVisible(string id) =>
            controls.TryGetValue(id, out var control) && !control.Cached.IsOffscreen;

        internal Rect Bounds(string id) => this[id].Cached.BoundingRectangle;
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
            return;
        }

        var report = BuildAbnormalExitDiagnostics(process);
        try
        {
            if (!string.IsNullOrWhiteSpace(diagnostics))
                File.AppendAllText(diagnostics, report);
            try { CaptureFailureEvidence(FindWindow(process, allowOpening: true), $"failure-frame-{process.Id}"); } catch { }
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
        Rect? observedBounds = null;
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
                        throw new InvalidOperationException("Actual application window refused maximize.", error);
                    }
                }, Await);
        }
        catch (TimeoutException error)
        {
            var nativeBounds = handle != IntPtr.Zero ? NativeResizeBounds(handle) : "nativeWindowHandle=0";
            throw new TimeoutException(
                $"Application window did not reach maximized state within {(int)currentUiDeadlines.Await.TotalSeconds} seconds. " +
                $"requestedState=Maximized; patternObserved={patternObserved}; maximizeRequested={maximizeRequested}; " +
                $"actualState={actualState}; interactionState={interactionState}; canMaximize={canMaximize}; isModal={isModal}; " +
                $"nativeMaximized={nativeMaximized}; windowPx={observedBounds}; {nativeBounds}", error);
        }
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

    private static int? TryReadProcessId(AutomationElement element)
    {
        try { return element.Current.ProcessId; }
        catch (ElementNotAvailableException) { return null; }
        catch (COMException) { return null; }
    }

    private static bool ProcessHasExited(int pid)
    {
        if (pid <= 0) return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    internal static void Click(AutomationElement window, string id, ControlType? controlType = null,
        Action<Func<bool>>? awaitState = null)
    {
        var pid = TryReadProcessId(window);
        ControlReadiness.AwaitAndInvokeEnabled(
            () => Find(window, id, controlType),
            control => control.Current.IsEnabled,
            control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern),
            pattern =>
            {
                using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
                pattern.Invoke();
            },
            error => error is ElementNotEnabledException ||
                (error is ElementNotAvailableException or COMException && pid is int activePid && !ProcessHasExited(activePid)),
            awaitState ?? Await);
    }

    private static string Value(AutomationElement window, string id) =>
        ((ValuePattern)Find(window, id).GetCurrentPattern(ValuePattern.Pattern)).Current.Value;

    private static bool IsVisible(AutomationElement window, string id) =>
        window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)) is { } element &&
        !element.Current.IsOffscreen;

    private static string Status(AutomationElement window) => window.Current.HelpText;
    private static string Activity(AutomationElement window) => window.Current.ItemStatus;
    private static string NoteFeedback(AutomationElement window, string scope) => Find(window, scope + "NotesSurface").Current.ItemStatus;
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

    private static void PickWorkspaceFolder(AutomationElement window, string? folder, string action = "OpenWorkspace",
        Action<Func<bool>>? awaitState = null)
    {
        var wait = awaitState ?? Await;
        if (folder is not null && !Directory.Exists(folder))
            throw new InvalidOperationException("The scenario must explicitly prepare a selectable folder before opening the native picker: " + folder);
        ControlReadiness.AwaitPattern(() => Find(window, action),
            control => control.Current.IsEnabled && !control.Current.IsOffscreen,
            control => (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern), wait).Invoke();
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
        wait(() => (picker = FindPicker()) is not null && !picker.Current.IsOffscreen);
        if (folder is not null)
        {
            AutomationElement FolderEntry() => Find(picker!, "1152", ControlType.Edit);
            var entry = ControlReadiness.AwaitPattern(FolderEntry, control => control.Current.IsEnabled,
                control => (ValuePattern)control.GetCurrentPattern(ValuePattern.Pattern), wait);
            entry.SetValue(Path.GetFullPath(folder));
            if (entry.Current.Value != Path.GetFullPath(folder))
                throw new InvalidOperationException("The native picker did not retain the requested folder entry.");
        }
        Click(picker!, folder is null ? "2" : "1", ControlType.Button, wait);
        wait(() => FindPicker() is null);
    }

    private static void ShowTechnicalSettings(AutomationElement window)
    {
        SetSettingsVisible(window, true);
        var details = Find(window, "TechnicalDetails");
        var expansion = (ExpandCollapsePattern)details.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        if (expansion.Current.ExpandCollapseState != ExpandCollapseState.Expanded) expansion.Expand();
        Await(() => expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded);
    }

    private static void SetSettingsVisible(AutomationElement window, bool visible, Action<Func<bool>>? awaitState = null)
    {
        var wait = awaitState ?? Await;
        bool IsOpen()
        {
            var title = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SettingsTitle"));
            return title is not null && !title.Current.IsOffscreen;
        }
        if (IsOpen() == visible) return;
        Click(window, "OpenSettings", awaitState: wait);
        wait(() => IsOpen() == visible);
    }

    private static void AwaitLocalWorkIdle(AutomationElement window) => Await(() => IsLocalWorkIdle(window));

    private static bool IsLocalWorkIdle(AutomationElement window)
    {
        if (Activity(window) != "Ready" || Status(window).StartsWith("Pending", StringComparison.Ordinal)) return false;
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
        var state = ControlObservation.Capture(window,
            "Email", "WorkspaceStart", "PersonNotesSurface", "TeamNotesSurface",
            "SettingsTitle", "WorkspaceStartupStatus", "RetryStartupWorkspace", "ChooseAnotherWorkspace",
            "NoticeSummary", "NoticeChooseWorkspace", "NoticeRetry", "WorkspaceSaveStatus");
        if (!state.Contains("Email"))
        {
            if (state.IsVisible("WorkspaceStart")) return true;
            if (state.IsVisible("WorkspaceStartupStatus") && state["WorkspaceStartupStatus"].Cached.Name.Length > 0)
                return state.IsVisible("SettingsTitle") &&
                    state.IsVisible("RetryStartupWorkspace") && state["RetryStartupWorkspace"].Cached.IsEnabled &&
                    state.IsVisible("ChooseAnotherWorkspace") && state["ChooseAnotherWorkspace"].Cached.IsEnabled;
            if (state.IsVisible("NoticeSummary") &&
                state["NoticeSummary"].Cached.Name.StartsWith("Workspace unavailable.", StringComparison.Ordinal))
                return state.IsVisible("SettingsTitle") &&
                    state.IsVisible("NoticeChooseWorkspace") && state["NoticeChooseWorkspace"].Cached.IsEnabled &&
                    state.IsVisible("NoticeRetry") && state["NoticeRetry"].Cached.IsEnabled;
            if (state.IsVisible("SettingsTitle"))
                return state.IsVisible("WorkspaceSaveStatus") &&
                    state["WorkspaceSaveStatus"].Cached.Name == "Workspace save status: All local changes saved";
            if (!state.Contains("WorkspaceStart")) throw new InvalidOperationException("Missing actual UI control: WorkspaceStart");
            throw new InvalidOperationException("Startup has neither a Person identity nor a purposeful starting view.");
        }
        return state["Email"].Cached.Name.Length == 0 ||
            !state["PersonNotesSurface"].Cached.ItemStatus.StartsWith("Pending", StringComparison.Ordinal) &&
            !state["TeamNotesSurface"].Cached.ItemStatus.StartsWith("Pending", StringComparison.Ordinal);
    }

    private static string CurrentPersonEmail(AutomationElement window) =>
        ControlReadiness.AwaitPersonIdentity(() => ObservePersonIdentity(window), Await);

    private static bool HasObservedPersonIdentity(AutomationElement window) =>
        ControlReadiness.HasObservedPersonIdentity(() => ObservePersonIdentity(window), Await);

    private static ControlReadiness.PersonIdentity ObservePersonIdentity(AutomationElement window)
    {
        var observed = ControlObservation.Capture(window, "Email", "WorkspaceStart");
        return new(
            observed.Contains("Email") ? observed["Email"].Cached.Name : null,
            observed.Contains("WorkspaceStart") ? observed["WorkspaceStart"].Cached.IsOffscreen : null);
    }

    private static void AwaitRestoredWorkspace(AutomationElement window, string workspace, string expectedEmail = "",
        Action<Func<bool>>? awaitState = null)
    {
        var expectedPath = Path.GetFullPath(workspace);
        bool? recoveryOffscreen = null;
        (awaitState ?? Await)(() =>
        {
            if (Activity(window) != "Ready") return false;
            var state = ControlObservation.Capture(window, "WorkspaceChrome", "Email", "WorkspaceStart",
                "WorkspaceStartupStatus", "NoticeSummary");
            if (!state.Contains("WorkspaceChrome")) return false;
            var chrome = state["WorkspaceChrome"].Cached;
            if (chrome.HelpText != expectedPath || chrome.ItemStatus != "Current validated local Workspace.") return false;
            var email = state.Contains("Email") ? state["Email"].Cached.Name : (state.IsVisible("WorkspaceStart") ? "" : null);
            if (email != expectedEmail) return false;
            var noticeRecovery = state.IsVisible("NoticeSummary") &&
                (state["NoticeSummary"].Cached.Name.Contains("remembered", StringComparison.OrdinalIgnoreCase) ||
                 state["NoticeSummary"].Cached.Name.Contains("no replacement was opened", StringComparison.OrdinalIgnoreCase));
            recoveryOffscreen = noticeRecovery ? false : state.Contains("WorkspaceStartupStatus")
                ? state["WorkspaceStartupStatus"].Cached.IsOffscreen : null;
            return true;
        });
        if (recoveryOffscreen == false)
            throw new InvalidOperationException("Opening restored the Workspace path but retained a startup recovery error.");
    }

    private static void AwaitRememberedWorkspace(AutomationElement window, string workspace,
        WorkspaceSettings preferences, Action<Func<bool>> awaitState)
    {
        if (preferences.PreferenceError is { } error) throw new InvalidOperationException(error);
        var expectedPath = Path.GetFullPath(workspace);
        var view = preferences.GetLastView(expectedPath) ??
            throw new InvalidOperationException("The reopen fixture has no independently remembered Person.");
        AwaitRestoredWorkspace(window, expectedPath, view.PersonEmail, awaitState);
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
        if (!process.WaitForExit((int)currentUiDeadlines.CloseExit.TotalMilliseconds))
            throw new TimeoutException($"App did not close normally within {(int)currentUiDeadlines.CloseExit.TotalSeconds} seconds.");
    }

    private static void CloseLocalOnlyWorkspace(Process process)
    {
        var window = FindWindow(process);
        AwaitLocalWorkIdle(window);
        Await(() => Find(window, "WorkspaceSyncStatus").Current.ItemStatus == "NotConfigured");
        if (!process.CloseMainWindow())
            throw new InvalidOperationException("The owned local-only app did not accept its native close request.");
        if (!process.WaitForExit((int)currentUiDeadlines.CloseExit.TotalMilliseconds))
            throw new TimeoutException(ExitDecisionVisible(window)
                ? "Local-only Workspace unexpectedly showed ExitDecision instead of closing cleanly."
                : $"Local-only Workspace did not close normally within {(int)currentUiDeadlines.CloseExit.TotalSeconds} seconds.");
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Local-only normal close failed: " + ReadProcessStandardError(process));
    }

    private static bool IsTransientUiAutomationError(Exception error) =>
        error is ElementNotAvailableException or COMException ||
        (error is InvalidOperationException invalid && invalid.Message.StartsWith("Missing actual UI control:", StringComparison.Ordinal));

    // Adaptive 20 ms -> 50 ms -> 100 ms polling keeps fast UIA transitions snappy while avoiding busy-spinning.
    internal static void Await(Func<bool> condition)
    {
        using var waiting = HarnessRuntime.Measure(HarnessRuntime.Work.NativeWait);
        var timeout = currentUiDeadlines.Await;
        ControlReadiness.AwaitCondition(
            () =>
            {
                using var observation = HarnessRuntime.Measure(HarnessRuntime.Work.Observation);
                return condition();
            },
            timeout,
            IsTransientUiAutomationError,
            TimeProvider.System,
            delay => Thread.Sleep(delay),
            poll => TimeSpan.FromMilliseconds(poll <= 10 ? 20 : poll <= 30 ? 50 : 100),
            $"Actual UI condition did not become true within {(int)timeout.TotalSeconds} seconds.");
    }

    private static void PumpUntil(Func<bool> complete)
    {
        using var waiting = HarnessRuntime.Measure(HarnessRuntime.Work.DispatcherWait);
        bool Observe()
        {
            using var observation = HarnessRuntime.Measure(HarnessRuntime.Work.Observation);
            return complete();
        }
        var timeout = currentUiDeadlines.Await;
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeout;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (Observe() || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        if (!Observe())
            throw new TimeoutException($"The dispatcher wait did not complete within {(int)timeout.TotalSeconds} seconds.");
    }

    private static IApplicationWorkflow OpenSmokeWorkspace(string folder)
    {
        var workflow = ApplicationWorkflow.CreateFileBacked();
        if (workflow.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly)) return workflow;
        var status = workflow.Status;
        workflow.Dispose();
        throw new InvalidOperationException(status);
    }

    private static PersonNote ReadSmokePersonNote(string folder, Guid id)
    {
        using var workflow = OpenSmokeWorkspace(folder);
        return workflow.People.SelectMany(person => workflow.GetPersonNotes(person.Email, includeArchived: true))
            .Single(note => note.Id == id);
    }

    private static Guid SmokeNoteId(string folder, string owner, string title, bool team = false)
    {
        using var workflow = OpenSmokeWorkspace(folder);
        return team ? workflow.GetTeamNotes(owner, includeArchived: true).Single(note => note.Title == title).Id :
            workflow.GetPersonNotes(owner, includeArchived: true).Single(note => note.Title == title).Id;
    }

    private static string SmokeSnapshotFolder(string workspace) =>
        Path.Combine(Path.GetDirectoryName(workspace)!, Path.GetFileName(workspace) + "-snapshots");

    private static string SmokePublicationFolder(string workspace, string? requested = null)
    {
        if (requested is not null) return requested;
        using var current = OpenSmokeWorkspace(workspace);
        return current.Synchronization.Folder ?? SmokeSnapshotFolder(workspace);
    }

    private static void ClosePublishedWorkspace(Process process, string workspace)
    {
        var window = FindWindow(process);
        PrepareSmokeNormalClose(workspace, () => PublishSmokeWorkspace(window, workspace));
        Close(process);
    }

    private static void PublishSmokeWorkspace(AutomationElement window, string workspace, string? synchronizationFolder = null,
        Action<Func<bool>>? awaitState = null)
    {
        var wait = awaitState ?? Await;
        PublishSmokeWorkspace(workspace, () =>
        {
            SetSettingsVisible(window, true, wait);
            var transport = SmokePublicationFolder(workspace, synchronizationFolder);
            if (Find(window, "SynchronizationFolder").Current.Name != transport)
            {
                Directory.CreateDirectory(transport);
                PickWorkspaceFolder(window, transport, "ConfigureSynchronizationFolder", wait);
            }
            wait(() => Find(window, "SynchronizationFolder").Current.Name == transport);
            Click(window, "SyncNow", awaitState: wait);
            wait(() => Find(window, "SyncNow").Current.IsEnabled &&
                Find(window, "SynchronizationStatus").Current.Name.Contains("Locally saved and published.", StringComparison.Ordinal));
        });
        SetSettingsVisible(window, false, wait);
    }

    private static void PublishSmokeWorkspace(string workspace, Action synchronize)
    {
        Guid? identity;
        using (var before = OpenSmokeWorkspace(workspace))
            identity = before.Synchronization.WorkspaceId;
        synchronize();
        using var published = OpenSmokeWorkspace(workspace);
        if (published.Synchronization.WorkspaceId != identity ||
            published.Synchronization.PublishedRevision != published.Synchronization.LocalRevision ||
            published.Synchronization.HasUnpublishedChanges)
            throw new InvalidOperationException("Synchronization did not publish the exact independently reopened current revision.");
    }

    private static void PrepareSmokeNormalClose(string workspace, Action publish)
    {
        Guid? identity, revision;
        string? configuredFolder;
        using (var before = OpenSmokeWorkspace(workspace))
        {
            identity = before.Synchronization.WorkspaceId;
            revision = before.Synchronization.LocalRevision;
            configuredFolder = before.Synchronization.Folder;
        }
        publish();
        using (var published = OpenSmokeWorkspace(workspace))
            if (published.Synchronization.WorkspaceId != identity || published.Synchronization.LocalRevision != revision ||
                published.Synchronization.PublishedRevision != revision || published.Synchronization.HasUnpublishedChanges ||
                configuredFolder is not null && published.Synchronization.Folder != configuredFolder)
                throw new InvalidOperationException("Normal-close preparation changed or failed to publish the exact independently reopened local revision.");
    }

    private static void PublishSmokeWorkspaceForClose(string workspace, string folder, Action publish)
    {
        using (var current = OpenSmokeWorkspace(workspace))
            if (current.Synchronization.Folder == folder &&
                current.Synchronization.LocalRevision is { } revision &&
                current.Synchronization.PublishedRevision == revision &&
                !current.Synchronization.HasUnpublishedChanges && current.CanSafelyClose)
                return;
        PublishSmokeWorkspace(workspace, publish);
    }

    private static void ReconcileSmokeLocalSaves(AutomationElement window)
    {
        Click(window, "NoticeRetry");
        Await(() => !Activity(window).Contains("Editing is paused", StringComparison.Ordinal) &&
            !Activity(window).Contains("Reconciling", StringComparison.Ordinal));
    }

    private sealed class SmokeSnapshotPeer : IDisposable
    {
        internal IApplicationWorkflow Workflow { get; }
        internal string Transport { get; }

        internal SmokeSnapshotPeer(string workspace)
        {
            Transport = SmokeSnapshotFolder(workspace);
            using var source = OpenSmokeWorkspace(workspace);
            Workflow = ApplicationWorkflow.CreateFileBacked();
            var peer = Path.Combine(Path.GetDirectoryName(workspace)!, "peer-" + Guid.NewGuid().ToString("N"));
            if (!Workflow.OpenWorkspace(peer))
                throw new InvalidOperationException(Workflow.Status);
            WorkspaceFixtures.JoinSnapshot(source, Workflow, Transport);
        }

        internal void Publish(Func<IApplicationWorkflow, bool> change)
        {
            if (!change(Workflow) || !Workflow.SyncNow())
                throw new InvalidOperationException(Workflow.Status + "\n" + Workflow.Synchronization.Summary);
        }

        public void Dispose() => Workflow.Dispose();
    }

    private static void AssertWorkspaceBytes(string root, Dictionary<string, byte[]> expected)
    {
        var actual = WorkspaceFixtures.Bytes(root);
        if (!expected.Keys.Order().SequenceEqual(actual.Keys.Order()))
            throw new InvalidOperationException("Workspace created or removed unexpected files.");
        foreach (var (path, bytes) in expected)
            if (!bytes.AsSpan().SequenceEqual(actual[path]))
                throw new InvalidOperationException("Workspace unexpectedly modified " + path);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResizeRect
    {
        public int Left, Top, Right, Bottom;
        public override readonly string ToString() =>
            $"[{Left},{Top}..{Right},{Bottom}; {Right - Left}x{Bottom - Top} px]";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResizeMonitorInfo
    {
        public int Size;
        public ResizeRect Monitor, WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyCursorInfo
    {
        public int Size, Flags;
        public IntPtr Cursor;
        public DisplayPoint Position;
    }

    private static double DpiScale(AutomationElement window) =>
        GetDpiForWindow((IntPtr)window.Current.NativeWindowHandle) / 96d;

    private static void ResizeWindow(AutomationElement window, double width, double height)
    {
        var scale = DpiScale(window);
        var handle = (IntPtr)window.Current.NativeWindowHandle;
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        var transform = (TransformPattern)window.GetCurrentPattern(TransformPattern.Pattern);
        var observed = window.Current.BoundingRectangle;
        var before = observed;
        state.SetWindowVisualState(WindowVisualState.Normal);
        transform.Resize(width * scale, height * scale);
        try
        {
            Await(() =>
            {
                observed = window.Current.BoundingRectangle;
                return Math.Abs(observed.Width / scale - width) < 2 && Math.Abs(observed.Height / scale - height) < 2;
            });
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException(
                $"Responsive resize did not reach {width}x{height} DIP within {(int)currentUiDeadlines.Await.TotalSeconds}s; before={before}; last={observed}; {NativeResizeBounds(handle)}", error);
        }
    }

    private static string NativeResizeBounds(IntPtr handle)
    {
        var window = GetWindowRect(handle, out var bounds) ? bounds.ToString() : $"Win32={Marshal.GetLastWin32Error()}";
        var client = GetClientRect(handle, out var clientBounds) ? clientBounds.ToString() : $"Win32={Marshal.GetLastWin32Error()}";
        var monitor = MonitorFromWindow(handle, 2);
        var info = new ResizeMonitorInfo { Size = Marshal.SizeOf<ResizeMonitorInfo>() };
        var screen = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info)
            ? $"monitorPx={info.Monitor}; workAreaPx={info.WorkArea}" : "monitor unavailable";
        return $"nativeWindowPx={window}; nativeMaximized={IsZoomed(handle)}; clientLocalPx={client}; currentDpi={GetDpiForWindow(handle)}; {screen}; primaryDesktopPx={GetSystemMetrics(0)}x{GetSystemMetrics(1)}";
    }

    private static double RenderedPeoplePercent(AutomationElement window)
    {
        var scale = DpiScale(window);
        var state = ControlObservation.Capture(window, "PeopleNavigation", "AdaptiveWorkspace");
        return 100 * state.Bounds("PeopleNavigation").Width / (state.Bounds("AdaptiveWorkspace").Width - 8 * scale);
    }

    private static void DragDivider(AutomationElement window, string id, double targetX)
    {
        Rect divider = default, viewport = default;
        Await(() =>
        {
            var controls = ControlObservation.Capture(window, id, "ProfileScroll", "AdaptiveWorkspace");
            if (!controls.Contains(id) || !controls.Contains("ProfileScroll") || !controls.Contains("AdaptiveWorkspace"))
                return false;
            divider = controls.Bounds(id);
            viewport = controls.Bounds("ProfileScroll");
            var host = controls.Bounds("AdaptiveWorkspace");
            var y = (int)Math.Max(divider.Top + 20, viewport.Top + 20);
            return controls[id].Cached.IsEnabled && !controls[id].Cached.IsOffscreen && !divider.IsEmpty && divider.Width > 0 &&
                !viewport.IsEmpty && !host.IsEmpty && y >= divider.Top && y < divider.Bottom &&
                targetX >= host.Left && targetX < host.Right;
        });
        var x = (int)(divider.Left + divider.Width / 2);
        var dragY = (int)Math.Max(divider.Top + 20, viewport.Top + 20);
        if (!SetCursorPos(x, dragY))
            throw new InvalidOperationException("The hosted interactive desktop could not position the divider pointer.");
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            Thread.Sleep(100);
            if (!SetCursorPos((int)targetX, dragY)) throw new InvalidOperationException("Hosted divider drag could not move.");
            Thread.Sleep(100);
        }
        finally { mouse_event(4, 0, 0, 0, 0); }
    }

    private static void PressCopyKey(byte key)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
    }

    private static void PressKeyChord(byte modifier, byte key, bool repeat = false)
    {
        const uint extended = 0x0001;
        const uint keyUp = 0x0002;
        var flags = key is 0x25 or 0x27 ? extended : 0u;
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
        keybd_event(modifier, 0, 0, 0);
        try
        {
            keybd_event(key, 0, flags, 0);
            if (repeat) keybd_event(key, 0, flags, 0);
            keybd_event(key, 0, flags | keyUp, 0);
        }
        finally { keybd_event(modifier, 0, keyUp, 0); }
    }

    private static Point AwaitClickablePoint(Func<AutomationElement> find, bool requireEnabled = true)
    {
        var point = new Point();
        ControlReadiness.AwaitControl(find,
            candidate => (!requireEnabled || candidate.Current.IsEnabled) && !candidate.Current.IsOffscreen &&
                candidate.TryGetClickablePoint(out point), Await);
        return point;
    }

    private static void PrimaryClick(Func<AutomationElement> find, bool requireEnabled = true)
    {
        var point = AwaitClickablePoint(find, requireEnabled);
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.NativeInvoke);
        if (!SetCursorPos((int)point.X, (int)point.Y))
            throw new InvalidOperationException("The hosted desktop could not primary-click the target.");
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
    }

    private static void HoverCopyValue(AutomationElement value, bool requireEnabled = true) =>
        MoveAbsolutePointer(AwaitClickablePoint(() => value, requireEnabled));

    private static void AssertCopyCursor(bool copyable)
    {
        var cursor = new CopyCursorInfo { Size = Marshal.SizeOf<CopyCursorInfo>() };
        static void Read(ref CopyCursorInfo info)
        {
            info.Size = Marshal.SizeOf<CopyCursorInfo>();
            if (!GetCursorInfo(ref info))
                throw new InvalidOperationException("Hosted cursor observation failed: Win32 " + Marshal.GetLastWin32Error());
        }
        Read(ref cursor);
        var hand = LoadCursor(IntPtr.Zero, (IntPtr)32649);
        if (hand == IntPtr.Zero) throw new InvalidOperationException("The hosted hand cursor is unavailable.");
        Await(() => { Read(ref cursor); return cursor.Flags == 1 && (cursor.Cursor == hand) == copyable; });
    }

    private static AutomationElement? FindCopyTooltip(AutomationElement window)
    {
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolTip));
        return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition) ??
            AutomationElement.RootElement.FindFirst(TreeScope.Descendants, condition);
    }

    private static void AwaitCopiedText(string expected) =>
        ClipboardObservation.AwaitText(expected, System.Windows.Clipboard.GetText, PumpUntil);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr window, out ResizeRect rect);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr window, out ResizeRect rect);
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref ResizeMonitorInfo info);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorInfo(ref CopyCursorInfo info);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();
}
