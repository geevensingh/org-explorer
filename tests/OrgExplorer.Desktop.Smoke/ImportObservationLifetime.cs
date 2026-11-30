using System.IO;
using System.Reflection;
using System.Windows;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    public class ImportObservationWorkflow : QueuedSynchronizationBoundary
    {
        public Action? SynchronizationEntered;
        public Action? SynchronizationExited;
        public Action<Exception?>? DisposalFinished;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var synchronizing = method!.Name == nameof(IApplicationWorkflow.SyncNow);
            Exception? failure = null;
            if (synchronizing) SynchronizationEntered?.Invoke();
            try { return base.Invoke(method, arguments); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                if (synchronizing) SynchronizationExited?.Invoke();
                if (method.Name == nameof(IDisposable.Dispose)) DisposalFinished?.Invoke(failure);
            }
        }
    }

    private sealed class ImportObservationFixture : IDisposable
    {
        private readonly ManualResetEventSlim entered = new(), release = new();
        private readonly FileStream? cleanupLease;
        private int active, disposals, disposedWhileActive;
        private bool hold;

        internal string Root { get; } = Path.GetFullPath(Path.Combine(".test-workspaces",
            "import-observation-" + Guid.NewGuid().ToString("N")));
        internal IApplicationWorkflow Store { get; }
        internal bool ForceError { get; }
        internal bool RefuseCleanup { get; }
        internal bool WindowOwnsStore { get; private set; }
        internal bool Closed { get; private set; }
        internal bool CloseRequestedWhileHeld { get; private set; }
        internal bool PublicationEntered => entered.IsSet;
        internal int Active => Volatile.Read(ref active);
        internal int Disposals => Volatile.Read(ref disposals);
        internal bool DisposedWhileActive => Volatile.Read(ref disposedWhileActive) != 0;
        internal Exception? DisposalFailure { get; private set; }
        internal TimeoutException Primary { get; } =
            new("Controlled Import observation failure during actual held periodic synchronization.");

        internal ImportObservationFixture(bool forceError, bool refuseCleanup)
        {
            ForceError = forceError;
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
                boundary.DisposalFinished = error =>
                {
                    if (Active != 0) Interlocked.Exchange(ref disposedWhileActive, 1);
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
        }

        internal void ArmPeriodicFailure() => hold = ForceError;
        internal void ReleasePublication() => release.Set();

        internal void DeleteAfterOwnedWork()
        {
            if (!Closed || Active != 0 || Disposals != 1 || DisposalFailure is not null)
                throw new InvalidOperationException("Import fixture deletion refused before actual closure, worker completion and single disposal.");
            Directory.Delete(Root, recursive: true);
        }

        internal void ReleaseAndDrain()
        {
            release.Set();
            PumpUntil(() => Active == 0);
        }

        public void Dispose()
        {
            release.Set();
            if (Active != 0)
                throw new InvalidOperationException("Import fixture still owns active synchronization; resources and directory are retained.");
            if (!WindowOwnsStore && Disposals == 0) Store.Dispose();
            cleanupLease?.Dispose();
            entered.Dispose();
            release.Dispose();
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
    }

    private static void VerifyImportObservationCase(Type windowType, bool forceError, bool refuseCleanup)
    {
        var fixture = new ImportObservationFixture(forceError, refuseCleanup);
        Exception? primary = null;
        try
        {
            Exception? observed = null;
            var returnedWhileActive = false;
            var previousError = Console.Error;
            using var diagnostics = new StringWriter();
            if (refuseCleanup) Console.SetError(diagnostics);
            try { RunImportApplyObservation(windowType, fixture.Root, fixture); }
            catch (Exception error) when (ReferenceEquals(error, fixture.Primary))
            {
                observed = error;
                returnedWhileActive = fixture.Active != 0;
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                Console.SetError(previousError);
                ImportObservationCleanup(primary ?? observed, fixture.ReleaseAndDrain, "drain");
            }
            if (returnedWhileActive || fixture.DisposedWhileActive)
                throw new InvalidOperationException("The compiled Import probe returned or disposed its workflow while actual periodic synchronization was active. " +
                    $"returnedWhileActive={returnedWhileActive}; disposedWhileActive={fixture.DisposedWhileActive}; disposalCount={fixture.Disposals}.");
            if (forceError && !ReferenceEquals(observed, fixture.Primary) || !forceError && observed is not null)
                throw new InvalidOperationException("Import fixture cleanup replaced or hid the initiating failure.");
            if (!fixture.Closed || fixture.Disposals != 1 || fixture.DisposalFailure is not null)
                throw new InvalidOperationException("Import verification did not close and dispose its owning workflow exactly once.");
            if (forceError && !fixture.CloseRequestedWhileHeld)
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
                previousError.Write(report);
                if (observed?.Data["ImportObservationCleanup-fixture"] is not IOException ||
                    !report.Contains("IMPORT-OBSERVATION-CLEANUP-FAILURE fixture:", StringComparison.Ordinal) ||
                    !Directory.Exists(fixture.Root))
                    throw new InvalidOperationException("Actual fixture cleanup refusal was hidden or replaced the primary failure.");
                Console.WriteLine("RETAINED: controlled Import cleanup-refusal fixture: " + fixture.Root);
            }
            else if (Directory.Exists(fixture.Root))
                throw new InvalidOperationException("Completed Import fixture was not released after its owned work.");
            Console.WriteLine($"PASS: actual compiled Import lifetime; forcedError={forceError}; " +
                $"cleanupRefusal={refuseCleanup}; closeRequestedWhileHeld={fixture.CloseRequestedWhileHeld}; " +
                $"workerEnded={fixture.Active == 0}; Closed={fixture.Closed}; disposalCount={fixture.Disposals}.");
        }
        catch (Exception error) { primary = error; throw; }
        finally { ImportObservationCleanup(primary, fixture.Dispose, "fixture-owner"); }
    }
}
