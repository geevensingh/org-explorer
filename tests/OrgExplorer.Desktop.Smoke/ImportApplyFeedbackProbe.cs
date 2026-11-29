using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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
    private static void DiagnoseImportApplyFeedback(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "import-feedback");
        using var store = ApplicationWorkflow.CreateFileBacked();
        var snapshot = Environment.GetEnvironmentVariable("ORG_IMPORT_PROBE_SNAPSHOT");
        var rich = snapshot is not null;
        var tick = Environment.GetEnvironmentVariable("ORG_IMPORT_PROBE_TICK") == "1";
        var owner = rich ? ScaleFixture.Target : "report@example.com";
        var manager = rich ? ScaleFixture.Email(12) : "new@example.com";
        if (snapshot is not null)
        {
            var input = Path.Combine(root, "input");
            Directory.CreateDirectory(input);
            File.Copy(snapshot, Path.Combine(input, Path.GetFileName(snapshot)));
            if (!store.OpenWorkspace(workspace) ||
                !store.ConfigureSynchronizationFolder(input, joinExistingWorkspace: true) || !store.SyncNow())
                throw new InvalidOperationException(store.Status);
            ScaleFixture.RequireRichPopulation(store, additionalPersonNotes: 2, additionalTeamNotes: 40);
        }
        else if (!store.OpenWorkspace(workspace) || !store.ApplyImport(store.PreviewImport("""
            {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000010",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com"},
             {"email":"old@example.com","displayName":"Old","managerEmail":null},
             {"email":"new@example.com","displayName":"New","managerEmail":null}]}
            """).Id))
            throw new InvalidOperationException(store.Status);
        if (!rich && tick && (!store.ConfigureSynchronizationFolder(Path.Combine(root, "transport")) || !store.SyncNow()))
            throw new InvalidOperationException(store.Status);
        var clock = new SnapshotClock();
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [store, (Func<Window, string?>)(_ => workspace), (Action<string>)(_ => { }), clock], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        Invoke("OpenSettingsButton");
        Invoke("OpenWorkspaceButton");
        PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
        IEnumerable<ReportingNode> Descendants(ReportingNode node) =>
            new[] { node }.Concat(node.Reports.SelectMany(Descendants));
        var report = model.ReportingRoots.SelectMany(Descendants)
            .Single(node => node.Person.Email == owner);
        Control<TreeView>("PeopleList").RaiseEvent(
            new RoutedPropertyChangedEventArgs<object>(null!, report, TreeView.SelectedItemChangedEvent));
        if (rich)
        {
            for (var sample = 0; sample < 21; sample++)
            {
                Invoke("EditProfileButton");
                Control<TextBox>("OfficeNumber").Text = $"Rich ordinary profile {sample:D2}";
                Invoke("SaveProfileButton");
                PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                    model.ProfileEdit is null &&
                    model.GetRelationships(owner)?.Person.OfficeNumber == $"Rich ordinary profile {sample:D2}");
            }
            Invoke("FavoriteButton");
            PumpUntil(() => model.GetRelationships(owner)?.Person.IsFavorite == false);
        }
        Invoke("OpenSettingsButton");
        Invoke("OpenImportButton");
        var import = Path.Combine(root, "refresh.json");
        File.WriteAllText(import, rich ? ScaleFixture.Batch(Enumerable.Range(0, ScaleFixture.Population).Select(index =>
        {
            var update = new Dictionary<string, object?> { ["email"] = ScaleFixture.Email(index) };
            if (index == 1000) update["managerEmail"] = manager;
            return update;
        }), 4) : """
            {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000011",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"report@example.com","managerEmail":"new@example.com"},
             {"email":"old@example.com"},{"email":"new@example.com"}]}
            """);
        Control<TextBox>("ImportPath").Text = import;
        Invoke("PreviewButton");
        PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
        var elapsed = Stopwatch.StartNew();
        var frames = new List<object>();
        void Capture(string boundary) => frames.Add(new
        {
            boundary, ms = elapsed.Elapsed.TotalMilliseconds,
            status = Control<TextBlock>("StatusText").Text,
            rootHelpText = AutomationProperties.GetHelpText(window),
            activity = Control<TextBlock>("WorkflowActivity").Text,
            modelStatus = model.Status,
            manager = model.GetRelationships(owner)?.Person.ManagerEmail
        });
        var descriptor = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
        EventHandler changed = (_, _) => Capture("status-change");
        descriptor.AddValueChanged(Control<TextBlock>("StatusText"), changed);
        try
        {
            Invoke("ApplyButton");
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                model.GetRelationships(owner)?.Person.ManagerEmail == manager);
            if (tick)
            {
                Capture("before-periodic-tick");
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges);
            }
            var drained = false;
            window.Dispatcher.BeginInvoke(() => drained = true, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            PumpUntil(() => drained);
            Capture("dispatcher-drained");
            using var reader = ApplicationWorkflow.CreateFileBacked();
            if (!reader.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                reader.GetRelationships(owner)?.Person.ManagerEmail != manager)
                throw new InvalidOperationException("The single actual Apply did not independently commit its reviewed Manager.");
            Console.WriteLine("DEBUG-import-feedback " + JsonSerializer.Serialize(new
            {
                nativeWindow = window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero,
                applyCount = 1, population = rich ? ScaleFixture.Population : 3,
                profileSaveCount = rich ? 21 : 0, periodicTick = tick, independentlyCommittedManager = manager,
                frames, oracle = AutomationProperties.GetHelpText(window).Contains("Import applied")
            }));
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Import feedback probe created a native window.");
            if (!AutomationProperties.GetHelpText(window).Contains("Import applied"))
                throw new InvalidOperationException("Exact scale Import-applied HelpText predicate is false after independently verified successful Apply.");
        }
        finally
        {
            descriptor.RemoveValueChanged(Control<TextBlock>("StatusText"), changed);
        }
    }
}
