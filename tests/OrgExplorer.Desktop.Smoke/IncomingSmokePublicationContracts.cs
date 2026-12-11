using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyReportingLiveNameRefresh(Type windowType, string root)
    {
        var path = Path.Combine(root, "workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(path) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000224",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"avery@example.com","displayName":"Avery Directory","preferredName":"Ave Preferred","managerEmail":null}]}
                """).Id) || seed.CreatePersonNote("avery@example.com", "Individual context", "# Original writing") is null)
                throw new InvalidOperationException(seed.Status);
        var choice = path;
        var clock = new SnapshotClock();
        using var store = ApplicationWorkflow.CreateFileBacked();
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [store, (Func<Window, string?>)(_ => choice), (Action<string>)(_ => { }),
                new SnapshotClock(), TimeProvider.System, TimeProvider.System, clock], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void Layout()
        {
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(1100, 900));
            content.Arrange(new Rect(0, 0, 1100, 900));
            content.UpdateLayout();
        }
        void Settle()
        {
            var done = false;
            window.Dispatcher.BeginInvoke(() => done = true, DispatcherPriority.ApplicationIdle);
            PumpUntil(() => done);
            Layout();
        }
        void Synchronize()
        {
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible)
                Invoke("OpenSettingsButton");
            if (model.Synchronization.Folder is null)
            {
                choice = SmokeSnapshotFolder(path);
                Directory.CreateDirectory(choice);
                Invoke("ConfigureSynchronizationFolderButton");
                PumpUntil(() => !model.IsSynchronizing && Control<Button>("SyncNowButton").IsEnabled);
            }
            Invoke("SyncNowButton");
            PumpUntil(() => !model.IsSynchronizing && Control<Button>("SyncNowButton").IsEnabled &&
                Control<TextBlock>("SynchronizationStatus").Text.Contains("Locally saved and published.", StringComparison.Ordinal));
            Invoke("OpenSettingsButton");
            Settle();
        }
        try
        {
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
            if (Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Visible)
                Invoke("OpenSettingsButton");
            Control<TreeView>("PeopleList").RaiseEvent(new RoutedPropertyChangedEventArgs<object>(
                null!, model.ReportingRoots.Single(), TreeView.SelectedItemChangedEvent));
            Layout();
            var liveName = "Live tree " + new string('W', 200);
            Invoke("EditPreferredNameButton");
            Control<TextBox>("PreferredName").Text = liveName;
            Invoke("SavePreferredNameButton");
            PumpUntil(() => Control<TextBlock>("ProfileHeading").Text == liveName + " (Avery Directory)" &&
                Control<FrameworkElement>("PreferredNameEditorPanel").Visibility != Visibility.Visible);
            Settle();
            clock.Advance(TimeSpan.FromMilliseconds(150));
            Settle();
            var divider = Control<GridSplitter>("PeopleDivider");
            var beforeManual = Control<Grid>("ExplorerPanel").ColumnDefinitions[0].ActualWidth;
            divider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                new UnshownInputSource { RootVisual = (FrameworkElement)window.Content }, 0, Key.Left)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Settle();
            var manual = Control<Grid>("ExplorerPanel").ColumnDefinitions[0].ActualWidth;
            if (manual <= 240 || Math.Abs(manual - beforeManual + 10) > 1 ||
                Control<Grid>("ExplorerPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Live-name refresh requires the actual visible wide manual allocation before publication.");
            var prior = model.Synchronization.LocalRevision;
            PublishSmokePreferredName(path, "avery@example.com", "Accepted refresh " + liveName, Synchronize);
            using (var observed = OpenSmokeWorkspace(path))
                Console.WriteLine("REPORTING-LIVE-REFRESH " + JsonSerializer.Serialize(new
                {
                    prior, current = model.Synchronization.LocalRevision,
                    durable = observed.Synchronization.LocalRevision,
                    published = observed.Synchronization.PublishedRevision,
                    folder = model.Synchronization.Folder,
                    heading = Control<TextBlock>("ProfileHeading").Text,
                    selected = model.PeopleNavigation.SelectedEmail,
                    model.Status
                }));
            PumpUntil(() => Control<TextBlock>("ProfileHeading").Text == "Accepted refresh " + liveName + " (Avery Directory)");
            clock.Advance(TimeSpan.FromSeconds(2.1));
            Settle();
            var notes = Control<UserControl>("PersonNotes");
            var reading = (FlowDocumentScrollViewer)notes.FindName("Reading");
            using var accepted = OpenSmokeWorkspace(path);
            if (accepted.Synchronization.LocalRevision == prior ||
                accepted.Synchronization.PublishedRevision != accepted.Synchronization.LocalRevision ||
                accepted.Synchronization.HasUnpublishedChanges ||
                model.Synchronization.LocalRevision != accepted.Synchronization.LocalRevision ||
                model.PeopleNavigation.SelectedEmail != "avery@example.com" ||
                Math.Abs(Control<Grid>("ExplorerPanel").ColumnDefinitions[0].ActualWidth - manual) > 1 ||
                !new TextRange(reading.Document.ContentStart, reading.Document.ContentEnd).Text.Contains("Original writing"))
                throw new InvalidOperationException("Published live refresh lost exact accepted revision, Person, Read writing or manual overflow pause. " +
                    $"prior={prior}; accepted={accepted.Synchronization.LocalRevision}; published={accepted.Synchronization.PublishedRevision}; " +
                    $"current={model.Synchronization.LocalRevision}; owner={model.PeopleNavigation.SelectedEmail}; " +
                    $"manual={manual}; actual={Control<Grid>("ExplorerPanel").ColumnDefinitions[0].ActualWidth}; " +
                    $"reading={new TextRange(reading.Document.ContentStart, reading.Document.ContentEnd).Text}");
            PublishSmokePreferredName(path, "avery@example.com", "Ave Preferred", Synchronize);
            PumpUntil(() => Control<TextBlock>("ProfileHeading").Text == "Ave Preferred (Avery Directory)");
            Invoke("OpenSettingsButton");
            Settle();
            var idleControls = new[] { "Email", "PersonNotes", "TeamNotes", "SettingsTitle", "WorkspaceSaveStatus" }
                .Select(name => Control<FrameworkElement>(name))
                .Where(Displayed)
                .Select(element =>
                {
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(element)
                        ?? throw new InvalidOperationException("Compiled close readiness requires the actual control peer.");
                    return new LocalWorkObservation.Control(peer.GetAutomationId(), peer.GetName(), peer.GetItemStatus(),
                        Enabled: peer.IsEnabled());
                }).ToArray();
            Console.WriteLine("COMPILED-SETTINGS-CLOSE-READINESS " + JsonSerializer.Serialize(new
            {
                activity = System.Windows.Automation.AutomationProperties.GetItemStatus(window),
                status = System.Windows.Automation.AutomationProperties.GetHelpText(window),
                controls = idleControls,
                model.Synchronization
            }));
            if (!LocalWorkObservation.Observe(
                () => System.Windows.Automation.AutomationProperties.GetItemStatus(window),
                () => System.Windows.Automation.AutomationProperties.GetHelpText(window),
                () => idleControls))
                throw new InvalidOperationException("Published Settings must satisfy the same local-idle guard before normal Close.");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Reporting live refresh must not create a native window.");
            var bytesBeforeClose = WorkspaceFixtures.Bytes(path);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            PumpUntil(() => closed);
            AssertWorkspaceBytes(path, bytesBeforeClose);
            Console.WriteLine("PASS: actual compiled long-name Save, published peer refresh and restoration preserve exact accepted revision, Person, Read writing, manual overflow pause and published Settings close readiness.");

            bool Displayed(FrameworkElement element)
            {
                for (DependencyObject? current = element; current is not null && current != window;
                    current = System.Windows.Media.VisualTreeHelper.GetParent(current))
                    if (current is UIElement { Visibility: not Visibility.Visible }) return false;
                return true;
            }
        }
        finally { window.Close(); }
    }

    private static void VerifyIncomingSmokePublication(Type windowType, string root)
    {
        var path = Path.Combine(root, "workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(path) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000115",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                """).Id) || seed.CreatePersonNote("owner@example.com", "Exact note", "# Original writing") is null)
                throw new InvalidOperationException(seed.Status);
        using var peer = new SmokeSnapshotPeer(path);
        var id = SmokeNoteId(path, "owner@example.com", "Exact note");
        using var store = ApplicationWorkflow.CreateFileBacked();
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [store, (Func<Window, string?>)(_ => path), (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        Invoke("OpenSettingsButton");
        Invoke("OpenWorkspaceButton");
        PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
        if (Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Visible)
            Invoke("OpenSettingsButton");
        Control<TreeView>("PeopleList").RaiseEvent(new RoutedPropertyChangedEventArgs<object>(
            null!, model.ReportingRoots.Single(), TreeView.SelectedItemChangedEvent));
        if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible)
            Invoke("OpenSettingsButton");
        PumpUntil(() => Control<FrameworkElement>("SettingsPanel").Visibility == Visibility.Visible &&
            Control<Button>("SyncNowButton").IsEnabled);
        var prior = model.Synchronization.LocalRevision;
        peer.Publish(source => source.EditPreferredName("owner@example.com", "Incoming owner") &&
            source.EditPersonNote(id, "Exact note", "# Incoming exact writing"));
        var incoming = peer.Workflow.Synchronization.LocalRevision;
        if (incoming == prior)
            throw new InvalidOperationException("The publication replay requires a genuinely newer independent incoming version.");
        void Synchronize()
        {
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                !Control<Button>("SyncNowButton").IsEnabled)
                throw new InvalidOperationException("Incoming publication requires the actual enabled Settings Sync control.");
            Invoke("SyncNowButton");
            PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges &&
                model.Synchronization.PublishedRevision == model.Synchronization.LocalRevision);
        }
        try { PublishSmokeWorkspace(path, Synchronize); }
        finally
        {
            Console.WriteLine("INCOMING-SMOKE-PUBLICATION " + JsonSerializer.Serialize(new
            {
                prior, incoming, model.Synchronization,
                selected = model.PeopleNavigation.SelectedEmail,
                person = model.GetRelationships("owner@example.com")?.Person,
                note = model.GetPersonNotes("owner@example.com").Single()
            }));
        }
        Invoke("OpenSettingsButton");
        var notes = Control<UserControl>("PersonNotes");
        var reading = (FlowDocumentScrollViewer)notes.FindName("Reading");
        PumpUntil(() => Control<TextBlock>("ProfileHeading").Text == "Incoming owner (Owner)" &&
            new TextRange(reading.Document.ContentStart, reading.Document.ContentEnd).Text.Contains("Incoming exact writing", StringComparison.Ordinal));
        using (var independent = OpenSmokeWorkspace(path))
            if (independent.Synchronization.LocalRevision != incoming ||
                independent.Synchronization.PublishedRevision != incoming || independent.Synchronization.HasUnpublishedChanges ||
                independent.GetRelationships("owner@example.com")?.Person.PreferredName != "Incoming owner" ||
                independent.BeginNoteDraft(NoteScope.Person, "owner@example.com", id)?.Markdown != "# Incoming exact writing" ||
                model.PersonNotesView.SelectedNote?.Id != id || model.PersonNotesView.IsEditing)
                throw new InvalidOperationException("Incoming publication did not preserve the exact adopted/published version, data and current Read selection.");
        peer.Publish(source => source.EditPreferredName("owner@example.com", "Second incoming owner") &&
            source.EditPersonNote(id, "Exact note", "# Second incoming exact writing"));
        var secondIncoming = peer.Workflow.Synchronization.LocalRevision;
        Invoke("OpenSettingsButton");
        var rejectedChangedCloseHead = false;
        try { PrepareSmokeNormalClose(path, () => PublishSmokeWorkspace(path, Synchronize)); }
        catch (InvalidOperationException error) when (error.Message ==
            "Normal-close preparation changed or failed to publish the exact independently reopened local revision.")
        {
            rejectedChangedCloseHead = true;
        }
        using (var independent = OpenSmokeWorkspace(path))
            if (!rejectedChangedCloseHead || secondIncoming == incoming ||
                independent.Synchronization.LocalRevision != secondIncoming ||
                independent.Synchronization.PublishedRevision != secondIncoming ||
                independent.Synchronization.HasUnpublishedChanges ||
                independent.GetRelationships("owner@example.com")?.Person.PreferredName != "Second incoming owner" ||
                independent.BeginNoteDraft(NoteScope.Person, "owner@example.com", id)?.Markdown != "# Second incoming exact writing")
                throw new InvalidOperationException("Close-only preparation failed to detect a changed head or lost the correctly adopted/published incoming version.");
        Console.WriteLine("CLOSE-PREPARATION-CHANGED-HEAD " + JsonSerializer.Serialize(new
        {
            incoming, secondIncoming, rejectedChangedCloseHead, model.Synchronization,
            person = model.GetRelationships("owner@example.com")?.Person,
            note = model.GetPersonNotes("owner@example.com").Single()
        }));
        Invoke("OpenSettingsButton");
        PumpUntil(() => Control<TextBlock>("ProfileHeading").Text == "Second incoming owner (Owner)" &&
            new TextRange(reading.Document.ContentStart, reading.Document.ContentEnd).Text.Contains("Second incoming exact writing", StringComparison.Ordinal));
        if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException("Incoming publication verification cannot create a native window.");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        PumpUntil(() => closed);
        Console.WriteLine("PASS: general publication accepts real two-store incoming adoption through compiled Sync with exact independent current/published revision/data; close-only preparation still rejects an unexpectedly changed head without losing it. Current Read and normal Closed preserved.");
    }
}
