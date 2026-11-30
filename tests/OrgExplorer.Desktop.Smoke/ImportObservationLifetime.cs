using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private enum ImportObservationFault { None, Setup, RefusedApply, HeldPublication }

    public class ImportObservationWorkflow : QueuedSynchronizationBoundary
    {
        public Action? SynchronizationEntered;
        public Action? SynchronizationExited;
        public Action? BackendEntered;
        public Action? BackendExited;
        public Action? DisposalStarted;
        public Action<Exception?>? DisposalFinished;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var synchronizing = method!.Name == nameof(IApplicationWorkflow.SyncNow);
            var disposing = method.Name == nameof(IDisposable.Dispose);
            Exception? failure = null;
            if (disposing) DisposalStarted?.Invoke();
            else BackendEntered?.Invoke();
            if (synchronizing) SynchronizationEntered?.Invoke();
            try { return base.Invoke(method, arguments); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                if (synchronizing) SynchronizationExited?.Invoke();
                if (disposing) DisposalFinished?.Invoke(failure);
                else BackendExited?.Invoke();
            }
        }
    }

    private sealed class ImportObservationFixture : IDisposable
    {
        private readonly ManualResetEventSlim entered = new(), release = new();
        private readonly FileStream? cleanupLease;
        private int active, backendActive, disposals, disposedWhileActive;
        private bool hold;

        internal string Root { get; } = Path.GetFullPath(Path.Combine(".test-workspaces",
            "import-observation-" + Guid.NewGuid().ToString("N")));
        internal IApplicationWorkflow Store { get; }
        internal bool ForceError { get; }
        internal ImportObservationFault Fault { get; }
        internal bool RefuseCleanup { get; }
        internal bool WindowOwnsStore { get; private set; }
        internal bool Closed { get; private set; }
        internal bool CloseRequestedWhileHeld { get; private set; }
        internal WorkspaceViewModel? Model { get; private set; }
        internal Exception? InitiatingFailure { get; set; }
        internal bool ExitCanceledAndDrained { get; set; }
        internal int ForcedClosures { get; set; }
        internal bool FaultReached { get; private set; }
        internal bool RetainFailedFixture => Fault is ImportObservationFault.Setup or ImportObservationFault.RefusedApply ||
            ForcedClosures != 0;
        internal bool PublicationEntered => entered.IsSet;
        internal int Active => Volatile.Read(ref active);
        internal int BackendActive => Volatile.Read(ref backendActive);
        internal int Disposals => Volatile.Read(ref disposals);
        internal bool DisposedWhileActive => Volatile.Read(ref disposedWhileActive) != 0;
        internal Exception? DisposalFailure { get; private set; }
        internal Exception Primary { get; private set; } =
            new TimeoutException("Controlled Import observation failure during actual held periodic synchronization.");

        internal ImportObservationFixture(bool forceError, bool refuseCleanup,
            ImportObservationFault fault = ImportObservationFault.HeldPublication)
        {
            ForceError = forceError;
            Fault = forceError ? fault : ImportObservationFault.None;
            RefuseCleanup = refuseCleanup;
            try
            {
                Directory.CreateDirectory(Root);
                if (refuseCleanup)
                    cleanupLease = File.Open(Path.Combine(Root, "cleanup-refusal.txt"),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                var publisher = new AutomaticSnapshotPublicationGate(() => hold, entered.Set,
                    () => release.Wait(TimeSpan.FromSeconds(20)));
                Store = DispatchProxy.Create<IApplicationWorkflow, ImportObservationWorkflow>();
                var boundary = (ImportObservationWorkflow)Store;
                boundary.Inner = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
                boundary.SynchronizationEntered = () => Interlocked.Increment(ref active);
                boundary.SynchronizationExited = () => Interlocked.Decrement(ref active);
                boundary.BackendEntered = () => Interlocked.Increment(ref backendActive);
                boundary.BackendExited = () => Interlocked.Decrement(ref backendActive);
                boundary.DisposalStarted = () =>
                {
                    if (Active != 0 || BackendActive != 0) Interlocked.Exchange(ref disposedWhileActive, 1);
                };
                boundary.DisposalFinished = error =>
                {
                    if (Active != 0 || BackendActive != 0) Interlocked.Exchange(ref disposedWhileActive, 1);
                    DisposalFailure = error;
                    Interlocked.Increment(ref disposals);
                };
            }
            catch (Exception error)
            {
                ImportObservationCleanup(error, () => cleanupLease?.Dispose(), "construction-lease");
                ImportObservationCleanup(error, entered.Dispose, "construction-entered");
                ImportObservationCleanup(error, release.Dispose, "construction-release");
                throw;
            }
        }

        internal void Attach(Window window)
        {
            WindowOwnsStore = true;
            window.Closing += (_, _) => CloseRequestedWhileHeld |= Active != 0 && !release.IsSet;
            window.Closed += (_, _) => Closed = true;
            Model = (WorkspaceViewModel)((TreeView)window.FindName("PeopleList")).DataContext;
        }

        internal void PrepareSetupFailure(Window window)
        {
            if (Fault == ImportObservationFault.Setup)
                ((TreeView)window.FindName("PeopleList")).DataContext = new object();
        }

        internal void RecordSetupFailure(Exception error)
        {
            if (Fault == ImportObservationFault.Setup && error is InvalidCastException)
            {
                Primary = error;
                FaultReached = true;
            }
        }

        internal void FailAt(ImportObservationFault phase)
        {
            if (Fault == phase)
            {
                FaultReached = true;
                throw Primary;
            }
        }

        internal void ArmPeriodicFailure() => hold = Fault == ImportObservationFault.HeldPublication;
        internal void ReleasePublication() => release.Set();

        internal void DeleteAfterOwnedWork()
        {
            if (!Closed || Active != 0 || BackendActive != 0 || Disposals != 1 || DisposalFailure is not null)
                throw new InvalidOperationException("Import fixture deletion refused before actual closure, worker completion and single disposal.");
            Directory.Delete(Root, recursive: true);
        }

        internal void ReleaseAndDrain()
        {
            release.Set();
            PumpUntil(() => Active == 0 && BackendActive == 0 && Model?.IsSynchronizing != true);
        }

        public void Dispose()
        {
            release.Set();
            if (Active != 0 || BackendActive != 0 || Model?.IsSynchronizing == true ||
                WindowOwnsStore && (!Closed || Disposals != 1 || DisposalFailure is not null))
                throw new InvalidOperationException("Import fixture still owns unfinished window/backend lifetime; resources and directory are retained.");
            if (!WindowOwnsStore && Disposals == 0) Store.Dispose();
            cleanupLease?.Dispose();
            entered.Dispose();
            release.Dispose();
        }
    }

    private static void CloseImportObservation(Window window, ImportObservationFixture fixture, Exception? primary)
    {
        var cancelRequested = false;
        var overrideAttached = false;
        bool Drained() => fixture.Active == 0 && fixture.BackendActive == 0 &&
            fixture.Model?.IsSynchronizing != true &&
            (fixture.Model is null || fixture.Model.LocalSave.OutstandingRequests == 0) &&
            ((Button)window.FindName("OpenWorkspaceButton")).IsEnabled;
        void AllowFailedProbeCleanup(object? sender, CancelEventArgs args)
        {
            if (primary is null || !ReferenceEquals(primary, fixture.InitiatingFailure) ||
                !ReferenceEquals(sender, window) || !fixture.ExitCanceledAndDrained || !Drained())
                throw new InvalidOperationException("Import failure cleanup cannot bypass normal exit without its original error and canceled, drained owner.");
            fixture.ForcedClosures++;
            args.Cancel = false;
        }
        try
        {
            window.Close();
            fixture.ReleasePublication();
            PumpUntil(() =>
            {
                if (fixture.Closed)
                    return fixture.Disposals == 1 && fixture.DisposalFailure is null &&
                        fixture.Active == 0 && fixture.BackendActive == 0 && fixture.Model?.IsSynchronizing != true;
                if (primary is not null && Drained() &&
                    fixture.Model is { } model && (model.HasFailedImport || model.LocalSave.EditsPaused))
                {
                    if (!cancelRequested)
                    {
                        ((Button)window.FindName("CancelExitButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        cancelRequested = true;
                        return false;
                    }
                    if (((FrameworkElement)window.FindName("ExitDecision")).Visibility == Visibility.Collapsed &&
                        !overrideAttached)
                    {
                        fixture.ExitCanceledAndDrained = true;
                        window.Closing += AllowFailedProbeCleanup;
                        overrideAttached = true;
                        window.Close();
                    }
                }
                return false;
            });
        }
        finally
        {
            if (overrideAttached) window.Closing -= AllowFailedProbeCleanup;
            fixture.ReleasePublication();
        }
    }

    private static void ImportObservationCleanup(Exception? primary, Action action, string phase)
    {
        try { action(); }
        catch (Exception secondary) when (primary is not null)
        {
            primary.Data["ImportObservationCleanup-" + phase] = secondary;
            try { Console.Error.WriteLine($"IMPORT-OBSERVATION-CLEANUP-FAILURE {phase}: {secondary}"); }
            catch (Exception reporting) { primary.Data["ImportObservationCleanupReportingFailure"] = reporting; }
        }
    }

    private static void VerifyImportApplyObservation(Type windowType, string root)
    {
        VerifyImportObservationCase(windowType, forceError: true, refuseCleanup: false);
        VerifyImportObservationCase(windowType, forceError: false, refuseCleanup: false);
        VerifyImportObservationCase(windowType, forceError: true, refuseCleanup: true);
        VerifyImportObservationFailureCleanup(windowType, root);
    }

    private static void VerifyImportObservationFailureCleanup(Type windowType, string root)
    {
        var failures = new List<Exception>();
        foreach (var fault in new[] { ImportObservationFault.Setup, ImportObservationFault.RefusedApply })
        {
            try { VerifyImportObservationCase(windowType, forceError: true, refuseCleanup: false, fault: fault); }
            catch (Exception error)
            {
                ImportObservationCleanup(error,
                    () => Console.Error.WriteLine($"IMPORT-OBSERVATION-REGRESSION-FAILURE {fault}: {error}"),
                    "regression-report");
                failures.Add(error);
            }
        }
        try { VerifyImportObservationReporting(windowType, refuseReporting: false); }
        catch (Exception error) { failures.Add(error); }
        try { VerifyImportObservationReporting(windowType, refuseReporting: true); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0)
            throw new AggregateException("Actual compiled Import failure cleanup did not satisfy its lifetime/reporting contract.", failures);
    }

    private sealed class ImportDiagnosticWriter(bool refuse) : StringWriter
    {
        internal IOException Failure { get; } = new("Controlled secondary diagnostic destination refusal.");
        public override void Write(string? value)
        {
            if (refuse && value?.Contains("IMPORT-OBSERVATION-CLEANUP-FAILURE fixture:", StringComparison.Ordinal) == true)
                throw Failure;
            base.Write(value);
        }
    }

    private static void VerifyImportObservationReporting(Type windowType, bool refuseReporting)
    {
        var previous = Console.Error;
        using var output = new ImportDiagnosticWriter(refuseReporting);
        var assertion = new InvalidOperationException("Controlled lifetime assertion after actual probe cleanup.");
        var asserted = false;
        Exception? observed = null;
        Console.SetError(output);
        try
        {
            VerifyImportObservationCase(windowType, forceError: true, refuseCleanup: true, afterProbe: primary =>
            {
                if (primary?.Data["ImportObservationCleanup-fixture"] is not IOException ||
                    refuseReporting && !ReferenceEquals(primary.Data["ImportObservationCleanup-diagnostics"], output.Failure))
                    throw new InvalidOperationException("Actual primary/secondary diagnostic failure identities were not preserved.");
                asserted = true;
                throw assertion;
            });
        }
        catch (Exception error) { observed = error; }
        finally { Console.SetError(previous); }
        if (!asserted || !ReferenceEquals(observed, assertion) ||
            !refuseReporting && !output.ToString().Contains("IMPORT-OBSERVATION-CLEANUP-FAILURE fixture:", StringComparison.Ordinal))
            throw new InvalidOperationException("Actual cleanup stderr was lost or reporting replaced the initiating assertion.", observed);
        Console.WriteLine($"PASS: actual compiled Import cleanup diagnostics survive later assertion; reportingRefused={refuseReporting}.");
    }

    private static void VerifyImportObservationCase(Type windowType, bool forceError, bool refuseCleanup,
        ImportObservationFault fault = ImportObservationFault.HeldPublication, Action<Exception?>? afterProbe = null)
    {
        var fixture = new ImportObservationFixture(forceError, refuseCleanup, fault);
        Exception? primary = null;
        try
        {
            Exception? observed = null;
            var returnedWhileActive = false;
            var previousError = Console.Error;
            using var diagnostics = new StringWriter();
            if (refuseCleanup) Console.SetError(diagnostics);
            try { RunImportApplyObservation(windowType, fixture.Root, fixture); }
            catch (Exception error) when (ReferenceEquals(error, fixture.Primary) ||
                fixture.Fault == ImportObservationFault.Setup && error is InvalidCastException)
            {
                fixture.RecordSetupFailure(error);
                observed = error;
                returnedWhileActive = fixture.Active != 0;
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                Console.SetError(previousError);
                if (refuseCleanup)
                    ImportObservationCleanup(primary ?? observed,
                        () => previousError.Write(diagnostics.ToString()), "diagnostics");
                ImportObservationCleanup(primary ?? observed, fixture.ReleaseAndDrain, "drain");
            }
            afterProbe?.Invoke(observed);
            if (returnedWhileActive || fixture.DisposedWhileActive)
                throw new InvalidOperationException("The compiled Import probe returned or disposed its workflow while actual periodic synchronization was active. " +
                    $"returnedWhileActive={returnedWhileActive}; disposedWhileActive={fixture.DisposedWhileActive}; disposalCount={fixture.Disposals}.");
            if (forceError && !ReferenceEquals(observed, fixture.Primary) || !forceError && observed is not null)
                throw new InvalidOperationException("Import fixture cleanup replaced or hid the initiating failure.");
            if (!fixture.Closed || fixture.Disposals != 1 || fixture.DisposalFailure is not null)
                throw new InvalidOperationException("Import verification did not close and dispose its owning workflow exactly once. " +
                    $"fault={fixture.Fault}; Closed={fixture.Closed}; active={fixture.Active}; disposalCount={fixture.Disposals}; " +
                    $"cleanupFaults={string.Join(",", observed?.Data.Keys.Cast<object>() ?? [])}.");
            if (forceError && !fixture.FaultReached ||
                fixture.BackendActive != 0 || fixture.ForcedClosures != (fault == ImportObservationFault.RefusedApply ? 1 : 0) ||
                fixture.ForcedClosures != 0 && (!fixture.ExitCanceledAndDrained || !ReferenceEquals(observed, fixture.InitiatingFailure)))
                throw new InvalidOperationException("Import cleanup lost its terminal backend or guarded failure-only closure boundary.");
            if (fault == ImportObservationFault.HeldPublication && forceError && !fixture.CloseRequestedWhileHeld)
                throw new InvalidOperationException("Import cleanup did not request normal exit while the same periodic publication was held.");
            var cleanupFailures = observed?.Data.Keys.Cast<object>().OfType<string>()
                .Where(key => key.StartsWith("ImportObservationCleanup-", StringComparison.Ordinal)).ToArray() ?? [];
            if (cleanupFailures.Length != (refuseCleanup ? 1 : 0) ||
                refuseCleanup && cleanupFailures[0] != "ImportObservationCleanup-fixture" ||
                observed?.Data.Contains("ImportObservationCleanupReportingFailure") == true)
                throw new InvalidOperationException("Import lifetime verification observed an unexpected or unreported cleanup failure.");
            if (refuseCleanup)
            {
                var report = diagnostics.ToString();
                if (observed?.Data["ImportObservationCleanup-fixture"] is not IOException ||
                    !report.Contains("IMPORT-OBSERVATION-CLEANUP-FAILURE fixture:", StringComparison.Ordinal) ||
                    !Directory.Exists(fixture.Root))
                    throw new InvalidOperationException("Actual fixture cleanup refusal was hidden or replaced the primary failure.");
                Console.WriteLine("RETAINED: controlled Import cleanup-refusal fixture: " + fixture.Root);
            }
            else if (fixture.RetainFailedFixture)
            {
                if (!Directory.Exists(fixture.Root))
                    throw new InvalidOperationException("The failed Import probe lost its retained fixture.");
            }
            else if (Directory.Exists(fixture.Root))
                throw new InvalidOperationException("Completed Import fixture was not released after its owned work.");
            Console.WriteLine($"PASS: actual compiled Import lifetime; fault={fixture.Fault}; forcedError={forceError}; " +
                $"cleanupRefusal={refuseCleanup}; closeRequestedWhileHeld={fixture.CloseRequestedWhileHeld}; " +
                $"workerEnded={fixture.Active == 0}; backendEnded={fixture.BackendActive == 0}; Closed={fixture.Closed}; " +
                $"disposalCount={fixture.Disposals}; forcedFailureCleanup={fixture.ForcedClosures}.");
        }
        catch (Exception error) { primary = error; throw; }
        finally { ImportObservationCleanup(primary, fixture.Dispose, "fixture-owner"); }
    }
}
