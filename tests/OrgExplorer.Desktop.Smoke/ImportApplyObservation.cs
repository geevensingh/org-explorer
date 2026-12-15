using Microsoft.Extensions.Time.Testing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private sealed record ReviewedManagerChange(string Email, string OldManager, string NewManager,
        Guid BatchId, DateTimeOffset ObservedAt);

    private static bool ReviewedImportApplied(Func<string> activity, Func<string> status,
        Func<bool> controlsReady, string workspace, ReviewedManagerChange expected)
    {
        if (activity() != "Ready" || status().StartsWith("Pending", StringComparison.Ordinal) || !controlsReady())
            return false;
        using var reading = OpenSmokeWorkspace(workspace);
        return reading.GetRelationships(expected.Email)?.Person.ManagerEmail == expected.NewManager &&
            reading.GetProfileTimeline(expected.Email)?.Changes.Count(change =>
                change.Field == "managerEmail" && change.OldValue.ValueKind == JsonValueKind.String &&
                change.OldValue.GetString() == expected.OldManager &&
                change.NewValue.ValueKind == JsonValueKind.String &&
                change.NewValue.GetString() == expected.NewManager && change.Evidence.Source == ProfileChangeSource.Import &&
                change.Evidence.BatchId == expected.BatchId && change.Evidence.ObservedAt == expected.ObservedAt) == 1;
    }

    private static void RequireUnappliedReviewedImport(string workspace, ReviewedManagerChange expected)
    {
        using var reading = OpenSmokeWorkspace(workspace);
        var timeline = reading.GetProfileTimeline(expected.Email);
        if (reading.GetRelationships(expected.Email)?.Person.ManagerEmail != expected.OldManager || timeline is null ||
            timeline.Observations.Any(evidence => evidence.BatchId == expected.BatchId) ||
            timeline.Changes.Any(change => change.Evidence.BatchId == expected.BatchId))
            throw new InvalidOperationException("The reviewed Import does not start from its exact unapplied Manager/batch baseline.");
    }

    private static void RunImportApplyObservation(Type windowType, string root, ImportObservationFixture fixture)
    {
        var path = Path.Combine(root, "import-observation");
        var store = fixture.Store;
        if (!store.OpenWorkspace(path) || !store.ApplyImport(store.PreviewImport("""
            {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000010",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com"},
             {"email":"old@example.com","displayName":"Old manager","managerEmail":null},
             {"email":"new@example.com","displayName":"New manager","managerEmail":null}]}
            """).Id) || !store.ConfigureSynchronizationFolder(Path.Combine(root, "import-snapshots")) ||
            !store.SyncNow()) throw new InvalidOperationException(store.Status);
        var clock = new FakeTimeProvider();
        var window = CreateAutomaticSnapshotWindow(windowType, store, path, clock);
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var applyInvocations = 0;
        void Invoke(string name)
        {
            if (name == "ApplyButton") applyInvocations++;
            Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Exception? primary = null;
        void Cleanup(Action action, string phase) => ImportObservationCleanup(primary, action, phase);
        try
        {
            fixture.Attach(window);
            fixture.PrepareSetupFailure(window);
            var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
            var expected = new ReviewedManagerChange("report@example.com", "old@example.com", "new@example.com",
                Guid.Parse("91000000-0000-4000-8000-000000000011"), DateTimeOffset.Parse("2026-11-02T17:00:00Z"));
            bool Observed(ReviewedManagerChange? change = null) => ReviewedImportApplied(
                () => AutomationProperties.GetItemStatus(window), () => AutomationProperties.GetHelpText(window),
                () => Control<Button>("PreviewButton").IsEnabled && Control<TextBox>("ImportPath").IsEnabled &&
                    !Control<Button>("ApplyButton").IsEnabled, path, change ?? expected);
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
            Invoke("OpenSettingsButton");
            var manager = model.ReportingRoots.Single(node => node.Person.Email == "old@example.com");
            Control<TreeView>("PeopleList").RaiseEvent(new RoutedPropertyChangedEventArgs<object>(
                null!, manager.Reports.Single(node => node.Person.Email == expected.Email), TreeView.SelectedItemChangedEvent));
            Invoke("OpenSettingsButton");
            Invoke("OpenImportButton");
            var import = Path.Combine(root, "reviewed-manager.json");
            File.WriteAllText(import, """
                {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000011",
                 "observedAt":"2026-11-02T17:00:00Z","people":[
                 {"email":"report@example.com","managerEmail":"new@example.com"}]}
                """);
            Control<TextBox>("ImportPath").Text = import;
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            RequireUnappliedReviewedImport(path, expected);
            if (Observed()) throw new InvalidOperationException("Preview was mistaken for committed Import.");
            using (WorkspaceFixtures.LockLocalStore(path))
            {
                Invoke("ApplyButton");
                if (Observed()) throw new InvalidOperationException("In-flight Apply was mistaken for committed Import.");
                PumpUntil(() => model.HasFailedImport && model.LocalSave.Phase == LocalSavePhase.Failed &&
                    Control<Button>("OpenWorkspaceButton").IsEnabled);
                if (Observed()) throw new InvalidOperationException("Refused Apply was mistaken for committed Import.");
                RequireUnappliedReviewedImport(path, expected);
                if (fixture.Fault == ImportObservationFault.RefusedApply)
                {
                    if (!model.HasFailedImport || model.LocalSave.Phase != LocalSavePhase.Failed ||
                        model.PeopleNavigation.SelectedEmail != expected.Email || applyInvocations != 1)
                        throw new InvalidOperationException("The refused-Apply failure injection lost its actual failed local save.");
                    Console.WriteLine($"ACTUAL-REFUSED-IMPORT-FAILURE hasFailedImport={model.HasFailedImport}; " +
                        $"localSave={model.LocalSave.Phase}; owner={model.PeopleNavigation.SelectedEmail}; " +
                        $"batch={expected.BatchId}; observedAt={expected.ObservedAt:O}; ApplyInvocations={applyInvocations}; " +
                        "originalSqliteRefusalLease=held; freshUnappliedBatch=verified.");
                    fixture.FailAt(ImportObservationFault.RefusedApply);
                }
            }
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.CanEditLocalWorkspace && model.CanEnterImport &&
                Control<Button>("OpenWorkspaceButton").IsEnabled);
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Invoke("ApplyButton");
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<Button>("PreviewButton").IsEnabled && !Control<Button>("ApplyButton").IsEnabled);
            if (!Observed()) throw new InvalidOperationException("Reviewed Import was not observed before periodic synchronization.");
            if (applyInvocations != 2)
                throw new InvalidOperationException("The compiled Import probe did not retain exactly one refused and one corrected Apply request.");
            fixture.ArmPeriodicFailure();
            clock.Advance(TimeSpan.FromSeconds(60));
            if (fixture.ForceError)
            {
                PumpUntil(() => fixture.PublicationEntered);
                if (!model.IsSynchronizing || fixture.Active == 0)
                    throw new InvalidOperationException("The periodic Import publication was not actually held.");
                fixture.FailAt(ImportObservationFault.HeldPublication);
            }
            PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges &&
                !AutomationProperties.GetHelpText(window).Contains("Import applied", StringComparison.Ordinal));
            if (!Observed())
                throw new InvalidOperationException("Periodic synchronization hid the completed exact reviewed Import.");
            if (Observed(expected with { BatchId = Guid.Parse("91000000-0000-4000-8000-000000000012") }) ||
                Observed(expected with { ObservedAt = DateTimeOffset.Parse("2026-11-03T17:00:00Z") }) ||
                Observed(expected with { OldManager = "different@example.com" }))
                throw new InvalidOperationException("An unrelated reviewed batch/evidence was mistaken for this exact Import.");
            try
            {
                RequireUnappliedReviewedImport(path, expected);
                throw new InvalidOperationException("An already committed batch was accepted as an unapplied baseline.");
            }
            catch (InvalidOperationException error) when (error.Message ==
                "The reviewed Import does not start from its exact unapplied Manager/batch baseline.") { }
            LogicalDescendants(Control<FrameworkElement>("ImportPanel")).OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "BackToPeople")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<Button>("Manager").Content?.ToString() == "New manager");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Import observation verification cannot create a native window.");
        }
        catch (Exception error)
        {
            primary = error;
            fixture.RecordSetupFailure(error);
            fixture.InitiatingFailure = error;
            throw;
        }
        finally
        {
            Cleanup(() => CloseImportObservation(window, fixture, primary), "close-join");
            if (fixture.RetainFailedFixture)
                Cleanup(() => Console.WriteLine("RETAINED: failed Import observation fixture: " + fixture.Root),
                    "fixture-retention-report");
            else Cleanup(fixture.DeleteAfterOwnedWork, "fixture");
        }
        if (!fixture.Closed || fixture.ForcedClosures != 0)
            throw new InvalidOperationException("The compiled Import observation returned before actual Window.Closed.");
        Console.WriteLine("PASS: actual compiled Apply rejects preview/pending/refusal/unrelated batch evidence, survives periodic synchronization with exact fresh-store Manager proof and reaches actual Window.Closed; no native window.");
    }
}
