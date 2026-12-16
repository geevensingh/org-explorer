using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class NoteControlsAndMarkdownTests(WpfStaFixture sta)
{
    public class NoteBaseCaptureProxy : DispatchProxy
    {
        public IApplicationWorkflow Inner = null!;
        public int NoteBaseCaptures;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == nameof(IApplicationWorkflow.BeginNoteDraft))
                Interlocked.Increment(ref NoteBaseCaptures);
            try
            {
                return method.Invoke(Inner, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }
    }

    [Fact]
    public Task Markdown_reading_decodes_HTML_entities_suppresses_images_without_network_fetch_and_guards_links() => sta.RunAsync(async () =>
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var markdown = "# Private context\nMeeting with **Avery** and *Morgan*.\n"
            + "R&amp;D &#169; &#x1F680; &lt;script&gt;\n\n"
            + $"![Remote portrait](http://127.0.0.1:{port}/portrait.png)\n\n"
            + $"<img src=\"http://127.0.0.1:{port}/html.png\">\n\n"
            + $"[External reference](https://example.com/docs)\n\n"
            + "[Unsafe script](javascript:alert(1))\n\n"
            + "[Local file](file:///C:/Windows/win.ini)\n\n"
            + "- Bullet item\n\n> Quoted context\n\n```\ncode line\n```\n\n---";

        var openedLinks = new List<Uri>();
        var document = PrivateMarkdownReading.Create(markdown, uri => openedLinks.Add(uri));
        var text = new TextRange(document.ContentStart, document.ContentEnd).Text;

        Assert.Equal("Segoe UI", document.FontFamily.Source);
        Assert.Equal(14, document.FontSize);
        Assert.Equal(22, document.LineHeight);
        Assert.Contains("Private context", text, StringComparison.Ordinal);
        Assert.Contains("Meeting with Avery and Morgan.", text, StringComparison.Ordinal);
        Assert.Contains("R&D \u00A9 \U0001F680 <script>", text, StringComparison.Ordinal);
        Assert.Contains("[Image not loaded: Remote portrait]", text, StringComparison.Ordinal);
        Assert.Contains("Bullet item", text, StringComparison.Ordinal);
        Assert.Contains("Quoted context", text, StringComparison.Ordinal);
        Assert.Contains("code line", text, StringComparison.Ordinal);
        Assert.Contains("────────", text, StringComparison.Ordinal);

        // Only explicit HTTP/HTTPS links become clickable Hyperlinks; javascript:/file: stay non-clickable Span with safety tooltip.
        var inlines = document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).ToArray();
        var hyperlinks = inlines.OfType<Hyperlink>().ToArray();
        Assert.Single(hyperlinks);
        Assert.Equal("Open externally: https://example.com/docs", hyperlinks[0].ToolTip);
        hyperlinks[0].DoClick();
        Assert.Equal([new Uri("https://example.com/docs")], openedLinks);

        var guardedSpans = inlines.OfType<Span>().Where(s => s is not Hyperlink && s.ToolTip is string tip &&
            tip.Contains("Only explicit HTTP/HTTPS", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, guardedSpans.Length);

        // Also verify full PersonNotesControl Read rendering on MainWindow never connects to loopback.
        using var host = new WpfTestHost("markdown-render");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"20000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":null}]}
            """, seed => Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Private meeting", markdown)));

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);

            Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);
            Assert.False(window.PersonNotes.OtherNotes.IsExpanded);
            Assert.Equal("Person note title", AutomationProperties.GetName(window.PersonNotes.NoteTitle));
            Assert.Equal("Person note Markdown", AutomationProperties.GetName(window.PersonNotes.MarkdownEditor));
            var rendered = new TextRange(
                window.PersonNotes.Reading.Document.ContentStart,
                window.PersonNotes.Reading.Document.ContentEnd).Text;
            Assert.Contains("R&D \u00A9 \U0001F680 <script>", rendered, StringComparison.Ordinal);
            Assert.Contains("[Image not loaded: Remote portrait]", rendered, StringComparison.Ordinal);
            Assert.False(listener.Pending(), "Markdown rendering must never initiate HTTP requests.");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Read_only_navigation_never_assigns_hidden_editors_and_toggling_edit_populates_without_mutating() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("note-read-demand");
        var path = Path.Combine(host.Root, "workspace");
        var ids = new Dictionary<(NoteScope, string), Guid>();
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000112",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":"manager@example.com"},
             {"email":"manager@example.com","displayName":"Manager","managerEmail":null}]}
            """, seed =>
        {
            foreach (var scope in Enum.GetValues<NoteScope>())
                foreach (var owner in new[] { "owner@example.com", "manager@example.com" })
                    ids[(scope, owner)] = scope == NoteScope.Person
                        ? seed.CreatePersonNote(owner, scope + " " + owner, "# Exact " + scope + " body " + owner)!.Id
                        : seed.CreateTeamNote(owner, scope + " " + owner, "# Exact " + scope + " body " + owner)!.Id;
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);

            UserControl Surface(NoteScope scope) => scope == NoteScope.Person ? window.PersonNotes : window.TeamNotes;
            TextBox TitleBox(NoteScope scope) => (TextBox)Surface(scope).FindName("NoteTitle");
            TextBox BodyBox(NoteScope scope) => (TextBox)Surface(scope).FindName("MarkdownEditor");
            TextBlock Heading(NoteScope scope) => (TextBlock)Surface(scope).FindName("NoteHeading");
            TabControl Views(NoteScope scope) => (TabControl)Surface(scope).FindName("Views");
            TabItem ReadTab(NoteScope scope) => (TabItem)Surface(scope).FindName("ReadTab");
            TabItem EditTab(NoteScope scope) => (TabItem)Surface(scope).FindName("EditTab");
            Button Discard(NoteScope scope) => (Button)Surface(scope).FindName("DiscardButton");
            FlowDocumentScrollViewer Reading(NoteScope scope) => (FlowDocumentScrollViewer)Surface(scope).FindName("Reading");

            var textAssignments = 0;
            TextChangedEventHandler onTextChanged = (_, _) => textAssignments++;
            foreach (var scope in Enum.GetValues<NoteScope>())
            {
                TitleBox(scope).TextChanged += onTextChanged;
                BodyBox(scope).TextChanged += onTextChanged;
            }
            try
            {
                foreach (var owner in new[] { "owner@example.com", "manager@example.com", "owner@example.com" })
                {
                    WpfTestHost.SelectTreePerson(window, owner);
                    foreach (var scope in Enum.GetValues<NoteScope>())
                    {
                        Assert.Equal(scope + " " + owner, Heading(scope).Text);
                        Assert.Same(ReadTab(scope), Views(scope).SelectedItem);
                        var bodyText = new TextRange(Reading(scope).Document.ContentStart, Reading(scope).Document.ContentEnd).Text;
                        Assert.Contains("Exact " + scope + " body " + owner, bodyText, StringComparison.Ordinal);
                    }
                }
            }
            finally
            {
                foreach (var scope in Enum.GetValues<NoteScope>())
                {
                    TitleBox(scope).TextChanged -= onTextChanged;
                    BodyBox(scope).TextChanged -= onTextChanged;
                }
            }
            Assert.Equal(0, textAssignments);

            // Toggling to EditTab populates exact writing without advancing LocalRevision; clearing title retains invalid draft across owner switch.
            foreach (var scope in Enum.GetValues<NoteScope>())
            {
                var revision = model.Synchronization.LocalRevision;
                Views(scope).SelectedItem = EditTab(scope);
                Assert.Equal(scope + " owner@example.com", TitleBox(scope).Text);
                Assert.Equal("# Exact " + scope + " body owner@example.com", BodyBox(scope).Text);
                Assert.Equal(revision, model.Synchronization.LocalRevision);
                Assert.Null(model.GetRetainedNoteDraft(scope, ids[(scope, "owner@example.com")]));

                TitleBox(scope).Text = "";
                BodyBox(scope).Text = "Retained " + scope + " writing";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.GetRetainedNoteDraft(scope, ids[(scope, "owner@example.com")])?.Error is not null);
                var retained = model.GetRetainedNoteDraft(scope, ids[(scope, "owner@example.com")])!;

                WpfTestHost.SelectTreePerson(window, "manager@example.com");
                WpfTestHost.SelectTreePerson(window, "owner@example.com");
                Assert.Same(EditTab(scope), Views(scope).SelectedItem);
                Assert.Equal("", TitleBox(scope).Text);
                Assert.Equal(retained.Markdown, BodyBox(scope).Text);
                Assert.Same(retained.Basis, model.GetRetainedNoteDraft(scope, ids[(scope, "owner@example.com")])!.Basis);

                WpfTestHost.Click(Discard(scope));
                Views(scope).SelectedItem = ReadTab(scope);
            }
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Note_modes_discard_archived_read_inherited_review_and_held_export_input_preserve_exact_writing_and_identity() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("note-modes-full");
        var path = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000075",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
            """);

        using var commitGate = new PhaseGateObserver();
        var holdExport = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdExport));
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate, filePublisher: publisher),
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);

            // 1. Uncommitted invalid new note discard manufactures NO saved record across both scopes.
            foreach (var scope in new[] { NoteScope.Person, NoteScope.Team })
            {
                var surface = scope == NoteScope.Person ? (UserControl)window.PersonNotes : window.TeamNotes;
                WpfTestHost.SelectTreePerson(window, "morgan@example.com");
                WpfTestHost.Click((Button)surface.FindName("NewButton"));
                var id = model.GetOwnedNotesView(scope).SelectedNote!.Id;
                ((TextBox)surface.FindName("NoteTitle")).Text = "";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.GetRetainedNoteDraft(scope, id) is { IsSaving: false, Error: not null });
                WpfTestHost.Click((Button)surface.FindName("DiscardButton"));
                Assert.True(model.GetOwnedNotesView(scope).IsEmpty);
                Assert.Null(model.GetOwnedNotesView(scope).SelectedNote);
                Assert.Equal(Visibility.Visible, ((TextBlock)surface.FindName("EmptyNotes")).Visibility);
                using var check = ApplicationWorkflow.CreateFileBacked();
                Assert.True(check.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.DoesNotContain(check.GetPersonNotes("morgan@example.com", true), n => n.Id == id);
                Assert.DoesNotContain(check.GetTeamNotes("morgan@example.com", true), n => n.Id == id);
            }

            // 2. Clean return is Read; pending and failed drafts retain Edit across A-B-A without cross-owner leakage.
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.PersonNotes.NewButton);
            var personNoteId = model.PersonNotesView.SelectedNote!.Id;
            window.PersonNotes.NoteTitle.Text = "Private meeting";
            window.PersonNotes.MarkdownEditor.Text = "# Private context\nSaved body";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, personNoteId) is null && model.CanSafelyClose);

            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            Assert.Equal("", window.PersonNotes.NoteHeading.Text);
            Assert.False(window.PersonNotes.MarkdownEditor.IsEnabled);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            Assert.False(model.PersonNotesView.IsEditing);
            Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);

            // Pending held commit retains Edit across A-B-A.
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            commitGate.Hold("local-sqlite-commit");
            try
            {
                window.PersonNotes.MarkdownEditor.Text = "Pending exact writing";
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                WpfTestHost.SelectTreePerson(window, "morgan@example.com");
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                Assert.True(model.PersonNotesView.IsEditing);
                Assert.Equal("Pending exact writing", window.PersonNotes.MarkdownEditor.Text);
            }
            finally { commitGate.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, personNoteId) is null && model.CanSafelyClose);

            // 3. Archived Person note Read tab exposes ITextProvider without an attached MarkdownEditor.
            WpfTestHost.Click(window.PersonNotes.ArchiveButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetPersonNotes("avery@example.com", true).Single(n => n.Id == personNoteId).Archived);
            window.PersonNotes.IncludeArchived.IsChecked = true;
            window.PersonNotes.NotesList.SelectedItem = window.PersonNotes.NotesList.Items.Cast<OwnedNote>()
                .Single(n => n.Id == personNoteId);
            window.PersonNotes.ReadTab.IsSelected = true;
            WpfTestHost.Layout(window, 1100, 900);
            Assert.False(window.PersonNotes.MarkdownEditor.IsDescendantOf(window.PersonNotes));
            Assert.True(window.PersonNotes.Reading.IsDescendantOf(window.PersonNotes));
            var readTextProvider = Assert.IsAssignableFrom<ITextProvider>(
                UIElementAutomationPeer.CreatePeerForElement(window.PersonNotes.Reading)!.GetPattern(PatternInterface.Text));
            Assert.Contains("Pending exact writing", readTextProvider.DocumentRange.GetText(-1), StringComparison.Ordinal);

            // 4. Inherited Team-note owner review link retains the same unsaved Team note's Edit OR explicit Read mode.
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.Click(window.TeamNotes.NewButton);
            var teamNoteId = model.TeamNotesView.SelectedNote!.Id;
            window.TeamNotes.NoteTitle.Text = "Morgan context";
            window.TeamNotes.MarkdownEditor.Text = "Saved inherited writing";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Team, teamNoteId) is null && model.CanSafelyClose);

            window.TeamNotes.NoteTitle.Text = "";
            window.TeamNotes.MarkdownEditor.Text = "Retained inherited writing";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Team, teamNoteId)?.Error is not null);
            foreach (var expectEditing in new[] { true, false })
            {
                window.TeamNotes.Views.SelectedItem = expectEditing ? window.TeamNotes.EditTab : window.TeamNotes.ReadTab;
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                window.TeamNotes.CurrentTeamContext.IsExpanded = true;
                var reviewLink = window.TeamNotes.ReviewOwners.Children.OfType<Button>()
                    .Single(b => AutomationProperties.GetAutomationId(b) == "ReviewTeamNote-" + teamNoteId);
                WpfTestHost.Click(reviewLink);
                Assert.Equal("morgan@example.com", model.PeopleNavigation.SelectedEmail);
                Assert.Equal(teamNoteId, model.TeamNotesView.SelectedNote?.Id);
                Assert.Equal(expectEditing, model.TeamNotesView.IsEditing);
            }
            WpfTestHost.Click(window.TeamNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);

            // 5. Held automatic snapshot export still allows TeamNotes IValueProvider.SetValue + BringIntoView + durable commit.
            var syncFolder = Path.Combine(host.Root, "sync");
            Directory.CreateDirectory(syncFolder);
            Assert.True(model.ConfigureSynchronizationFolder(syncFolder));
            window.TeamNotes.Views.SelectedItem = window.TeamNotes.EditTab;
            WpfTestHost.Layout(window, 1024, 670);
            publisher.Reset();
            Volatile.Write(ref holdExport, true);
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                var valueProvider = (IValueProvider)UIElementAutomationPeer
                    .CreatePeerForElement(window.TeamNotes.MarkdownEditor)!.GetPattern(PatternInterface.Value)!;
                valueProvider.SetValue("Newer writing during automatic export");
                window.TeamNotes.MarkdownEditor.BringIntoView();
                WpfTestHost.Layout(window, 1024, 670);
                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.GetRetainedNoteDraft(NoteScope.Team, teamNoteId) is null);
                Assert.True(model.IsSynchronizing);
                using var reopened = ApplicationWorkflow.CreateFileBacked();
                Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Newer writing during automatic export",
                    reopened.BeginNoteDraft(NoteScope.Team, "morgan@example.com", teamNoteId)?.Markdown);
            }
            finally
            {
                Volatile.Write(ref holdExport, false);
                publisher.Release();
            }
            // 6. Failed explicit profile Save leaves clean note in Read without PersonNoteMarkdown peer; explicit Edit realizes disabled IValueProvider.
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.Click(window.PersonNotes.NewButton);
            var cleanNoteId = model.PersonNotesView.SelectedNote!.Id;
            window.PersonNotes.NoteTitle.Text = "Clean recovery note";
            window.PersonNotes.MarkdownEditor.Text = "Exact recovery reading";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, cleanNoteId) is null && model.CanSafelyClose);

            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Retained failure department";
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            using (WorkspaceFixtures.LockLocalStore(path))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && !window.Department.IsEnabled);
                WpfTestHost.SelectTreePerson(window, "avery@example.com");
                WpfTestHost.SelectTreePerson(window, "morgan@example.com");
                WpfTestHost.Layout(window, 1100, 900);

                Assert.False(model.PersonNotesView.IsEditing);
                Assert.Same(window.PersonNotes.ReadTab, window.PersonNotes.Views.SelectedItem);
                Assert.Equal("Retained failure department", window.Department.Text);
                Assert.DoesNotContain(
                    WpfTestHost.AutomationPeerDescendants(UIElementAutomationPeer.CreatePeerForElement(window.PersonNotes)!),
                    peer => peer.GetAutomationId() == "PersonNoteMarkdown");

                window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
                WpfTestHost.Layout(window, 1100, 900);
                var editPeer = UIElementAutomationPeer.CreatePeerForElement(window.PersonNotes.MarkdownEditor)!;
                var valueProvider = Assert.IsAssignableFrom<IValueProvider>(editPeer.GetPattern(PatternInterface.Value));
                Assert.Equal("Exact recovery reading", valueProvider.Value);
                Assert.True(editPeer.IsEnabled());
                Assert.True(valueProvider.IsReadOnly);
                Assert.True(window.PersonNotes.MarkdownEditor.IsReadOnly);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && window.Department.IsEnabled && !window.PersonNotes.MarkdownEditor.IsReadOnly);
            WpfTestHost.Click(window.CancelProfileButton);
        }
        finally
        {
            commitGate.Release();
            Volatile.Write(ref holdExport, false);
            publisher.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public Task Note_control_caches_committed_receipt_fingerprint_and_clears_on_error_without_redundant_base_captures(NoteScope scope) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("note-receipt");
        var workspace = Path.Combine(host.Root, "workspace");
        using var store = ApplicationWorkflow.CreateFileBacked();
        Assert.True(store.OpenWorkspace(workspace));
        Assert.True(store.ApplyImport(store.PreviewImport("""
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000104",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null},
             {"email":"other@example.com","displayName":"Other","managerEmail":"owner@example.com"}]}
            """).Id));
        var first = store.SaveNoteDraft(store.BeginNoteDraft(scope, "owner@example.com")!, "Original title", "# Original body")!;
        var other = store.SaveNoteDraft(store.BeginNoteDraft(scope, "other@example.com")!, first.Title, first.Markdown)!;

        var proxy = DispatchProxy.Create<IApplicationWorkflow, NoteBaseCaptureProxy>();
        var observer = (NoteBaseCaptureProxy)(object)proxy;
        observer.Inner = store;
        using var model = new WorkspaceViewModel(proxy, noteAutosaveTimeProvider: host.NoteAutosaveClock);

        UserControl surface = scope == NoteScope.Person ? new PersonNotesControl() : new TeamNotesControl();
        void Open(string? email)
        {
            if (surface is PersonNotesControl p) p.OpenPerson(email);
            else ((TeamNotesControl)surface).OpenPerson(email);
        }
        void OpenNote(Guid id)
        {
            if (surface is PersonNotesControl p) p.OpenNote(id);
            else ((TeamNotesControl)surface).OpenNote(id);
        }
        void Refresh()
        {
            if (surface is PersonNotesControl p) p.RefreshExternalWorkspace();
            else ((TeamNotesControl)surface).RefreshExternalWorkspace();
        }
        if (surface is PersonNotesControl personControl) personControl.Attach(model, () => { });
        else ((TeamNotesControl)surface).Attach(model, () => { });

        void AssertReceipt(NoteDraft? expected) =>
            Assert.Equal(expected?.AcceptedWritingFingerprint ?? "", AutomationProperties.GetHelpText(surface));

        void AssertCached()
        {
            var captures = Volatile.Read(ref observer.NoteBaseCaptures);
            for (var i = 0; i < 4; i++) Refresh();
            Assert.Equal(captures, Volatile.Read(ref observer.NoteBaseCaptures));
        }

        Open(first.OwnerEmail);
        AssertReceipt(first);
        AssertCached();

        first = store.SaveNoteDraft(first, "Changed title", first.Markdown)!;
        Refresh();
        AssertReceipt(first);
        AssertCached();

        first = store.SaveNoteDraft(first, first.Title, "# Changed body")!;
        Refresh();
        AssertReceipt(first);
        AssertCached();

        Open(other.OwnerEmail);
        AssertReceipt(other);
        Open(null);
        AssertReceipt(null);
        Open(first.OwnerEmail);
        AssertReceipt(first);

        var second = store.SaveNoteDraft(store.BeginNoteDraft(scope, first.OwnerEmail)!, first.Title, first.Markdown)!;
        OpenNote(second.Id);
        AssertReceipt(second);
        AssertCached();

        // Reopening resets receipt cache lifetime; invalid retained draft clears receipt; discard restores it.
        var beforeReopen = Volatile.Read(ref observer.NoteBaseCaptures);
        Assert.True(model.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
        Assert.True(model.OpenOwnedNotes(scope, first.OwnerEmail));
        Assert.True(model.OpenOwnedNote(scope, second.Id));
        Refresh();
        AssertReceipt(second);
        Assert.True(Volatile.Read(ref observer.NoteBaseCaptures) > beforeReopen);
        AssertCached();

        model.UpdateNoteDraft(scope, second.Id, "", "# Rejected writing");
        host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
        await WorkspaceSignals.WaitForAsync(model, () => model.GetRetainedNoteDraft(scope, second.Id)?.Error is not null);
        Refresh();
        AssertReceipt(null);

        model.DiscardUnsavedChanges(second.Id);
        Refresh();
        AssertReceipt(second);
        AssertCached();
    });

    public class HeldAcceptedNoteReturnProxy : DispatchProxy
    {
        private readonly object gate = new();
        private bool armed;
        public IApplicationWorkflow Inner = null!;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release = null!;

        public void Arm()
        {
            lock (gate) armed = true;
        }

        public void DisarmAndRelease()
        {
            lock (gate) armed = false;
            Release.Set();
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            object? result;
            try
            {
                result = method!.Invoke(Inner, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            var shouldHold = false;
            if (method.Name == nameof(IApplicationWorkflow.SaveNoteDraft) && result is NoteDraft)
            {
                lock (gate)
                {
                    if (armed)
                    {
                        armed = false;
                        shouldHold = true;
                    }
                }
            }
            if (shouldHold)
            {
                Entered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("HeldAcceptedNoteReturnProxy was not released.");
            }
            return result;
        }
    }

    private sealed class SequentialNoteCommitBarrier : IWorkspaceFileObserver, IDisposable
    {
        private readonly object gate = new();
        private bool armed;
        private int commits;

        public TaskCompletionSource[] Entered { get; } =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        public ManualResetEventSlim[] Release { get; } = [new(false), new(false)];

        public void Arm()
        {
            lock (gate) armed = true;
        }

        public void DisarmAndRelease()
        {
            lock (gate) armed = false;
            foreach (var signal in Release) signal.Set();
        }

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-commit" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            int index;
            lock (gate)
            {
                if (!armed) return;
                index = commits++;
            }
            if (index >= Entered.Length) return;
            Entered[index].TrySetResult();
            if (!Release[index].Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException($"SequentialNoteCommitBarrier commit {index} was not released.");
        }

        public void Dispose()
        {
            DisarmAndRelease();
            foreach (var signal in Release) signal.Dispose();
        }
    }

    private sealed class HeldNoteNotifications(SynchronizationContext inner) : SynchronizationContext, IDisposable
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> queued = new();
        private bool released;

        public override void Send(SendOrPostCallback callback, object? state) => inner.Send(callback, state);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                if (!released)
                {
                    queued.Enqueue((callback, state));
                    return;
                }
            }
            inner.Post(callback, state);
        }

        public void Release()
        {
            lock (gate)
            {
                released = true;
                while (queued.TryDequeue(out var item)) inner.Post(item.Callback, item.State);
            }
        }

        public void Dispose() => Release();
    }

    [Theory]
    [InlineData(NoteScope.Person, "ordinary")]
    [InlineData(NoteScope.Person, "accepted-return")]
    [InlineData(NoteScope.Person, "queued-notification")]
    [InlineData(NoteScope.Team, "ordinary")]
    [InlineData(NoteScope.Team, "accepted-return")]
    [InlineData(NoteScope.Team, "queued-notification")]
    public Task Note_accessibility_receipt_waits_for_committed_delivery_and_acknowledges_accepted_write_while_newer_draft_is_pending(
        NoteScope scope, string delivery) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("ack-" + scope + "-" + delivery);
        var workspace = Path.Combine(host.Root, "workspace");
        var transport = Path.Combine(host.Root, "snapshots");
        Directory.CreateDirectory(transport);
        Guid noteId = Guid.Empty;
        string originalFingerprint = "";
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000103",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """, seed =>
        {
            noteId = scope == NoteScope.Person
                ? seed.CreatePersonNote("owner@example.com", "Receipt title", "# Original")!.Id
                : seed.CreateTeamNote("owner@example.com", "Receipt title", "# Original")!.Id;
            originalFingerprint = seed.BeginNoteDraft(scope, "owner@example.com", noteId)!.AcceptedWritingFingerprint!;
            Assert.True(seed.ConfigureSynchronizationFolder(transport));
            Assert.True(seed.SyncNow());
        });

        using var barrier = new SequentialNoteCommitBarrier();
        using var returnRelease = new ManualResetEventSlim(false);
        using var notifications = new HeldNoteNotifications(SynchronizationContext.Current!);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, HeldAcceptedNoteReturnProxy>();
        var acceptedReturn = (HeldAcceptedNoteReturnProxy)(object)proxy;
        acceptedReturn.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: barrier);
        acceptedReturn.Release = returnRelease;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: proxy,
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");

            UserControl surface = scope == NoteScope.Person ? window.PersonNotes : window.TeamNotes;
            var views = (TabControl)surface.FindName("Views");
            var editTab = (TabItem)surface.FindName("EditTab");
            var titleBox = (TextBox)surface.FindName("NoteTitle");
            var bodyBox = (TextBox)surface.FindName("MarkdownEditor");
            var newButton = (Button)surface.FindName("NewButton");

            views.SelectedItem = editTab;
            var body = (IValueProvider)UIElementAutomationPeer.CreatePeerForElement(bodyBox)!
                .GetPattern(PatternInterface.Value)!;
            Assert.Equal(originalFingerprint, AutomationProperties.GetHelpText(surface));

            const string prefix = "# First accepted request";
            const string final = "# First accepted request\nNewer pending writing";
            var prefixFingerprint = NoteDraft.WritingFingerprint(scope, noteId, "owner@example.com", "Receipt title", prefix);
            var finalFingerprint = NoteDraft.WritingFingerprint(scope, noteId, "owner@example.com", "Receipt title", final);
            Assert.NotEqual(originalFingerprint, prefixFingerprint);
            Assert.NotEqual(prefixFingerprint, finalFingerprint);

            barrier.Arm();
            if (delivery == "accepted-return") acceptedReturn.Arm();
            try
            {
                var previousContext = SynchronizationContext.Current;
                try
                {
                    if (delivery == "queued-notification") SynchronizationContext.SetSynchronizationContext(notifications);
                    body.SetValue(prefix);
                }
                finally { SynchronizationContext.SetSynchronizationContext(previousContext); }

                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await barrier.Entered[0].Task.WaitAsync(WpfTestHost.DefaultTimeout);

                // Queue newer draft while first commit is still held: receipt must NOT acknowledge before commit.
                body.SetValue(final);
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                Assert.Equal(originalFingerprint, AutomationProperties.GetHelpText(surface));
                Assert.NotEqual(prefixFingerprint, AutomationProperties.GetHelpText(surface));
                using (var preCommit = ApplicationWorkflow.CreateFileBacked())
                {
                    Assert.True(preCommit.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                    Assert.Equal("# Original", preCommit.BeginNoteDraft(scope, "owner@example.com", noteId)?.Markdown);
                }

                // Release first SQLite commit.
                barrier.Release[0].Set();

                if (delivery == "accepted-return")
                {
                    // Committed on disk, but SaveNoteDraft return is held before delivery to WorkspaceViewModel.
                    await acceptedReturn.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
                    await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                    Assert.Equal(originalFingerprint, AutomationProperties.GetHelpText(surface));
                    Assert.NotEqual(prefixFingerprint, AutomationProperties.GetHelpText(surface));
                    using (var committed = ApplicationWorkflow.CreateFileBacked())
                    {
                        Assert.True(committed.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                        Assert.Equal(prefix, committed.BeginNoteDraft(scope, "owner@example.com", noteId)?.Markdown);
                    }
                    acceptedReturn.Release.Set();
                }

                // Autosave worker immediately advances to the second commit (final), held at barrier.Entered[1].
                await barrier.Entered[1].Task.WaitAsync(WpfTestHost.DefaultTimeout);

                if (delivery == "queued-notification")
                {
                    // Model accepted prefix as its Basis, but the UI notification is still queued and undelivered.
                    await WpfTestHost.WaitUntilAsync(window, () =>
                        model.GetRetainedNoteDraft(scope, noteId)?.Basis.Markdown == prefix);
                    await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                    Assert.Equal(originalFingerprint, AutomationProperties.GetHelpText(surface));
                    Assert.NotEqual(prefixFingerprint, AutomationProperties.GetHelpText(surface));
                    notifications.Release();
                }

                // Once delivered, receipt must acknowledge prefix even while newer draft (final) is pending.
                await WpfTestHost.WaitUntilAsync(window, () =>
                    AutomationProperties.GetHelpText(surface) == prefixFingerprint);
                var pending = model.GetRetainedNoteDraft(scope, noteId);
                Assert.NotNull(pending);
                Assert.True(pending!.IsSaving);
                Assert.Null(pending.Error);
                Assert.Equal(prefix, pending.Basis.Markdown);
                Assert.Equal(final, pending.Markdown);
                Assert.Equal(final, body.Value);
                Assert.False(model.CanSafelyClose);
                Assert.StartsWith("Pending private note edits", AutomationProperties.GetItemStatus(surface), StringComparison.Ordinal);
                Assert.Equal(prefixFingerprint, AutomationProperties.GetHelpText(surface));
                using (var accepted = ApplicationWorkflow.CreateFileBacked())
                {
                    Assert.True(accepted.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                    Assert.Equal(prefix, accepted.BeginNoteDraft(scope, "owner@example.com", noteId)?.Markdown);
                }
            }
            finally
            {
                barrier.DisarmAndRelease();
                acceptedReturn.DisarmAndRelease();
                notifications.Release();
            }

            // Second commit completes: receipt updates to final and survives SyncNow publication feedback.
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanSafelyClose && AutomationProperties.GetHelpText(surface) == finalFingerprint);
            using (var finalReopen = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(finalReopen.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal(final, finalReopen.BeginNoteDraft(scope, "owner@example.com", noteId)?.Markdown);
            }

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.SyncNowButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges && window.SyncNowButton.IsEnabled);
            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.Equal("Locally saved and published. Provider delivery elsewhere is unknown.",
                AutomationProperties.GetItemStatus(surface));
            Assert.Equal(finalFingerprint, AutomationProperties.GetHelpText(surface));

            // Unsaved creation and failed first save must expose an empty receipt.
            WpfTestHost.Click(newButton);
            var newId = model.GetOwnedNotesView(scope).SelectedNote!.Id;
            Assert.Null(model.GetRetainedNoteDraft(scope, newId)?.Basis.AcceptedWritingFingerprint);
            Assert.Equal("", AutomationProperties.GetHelpText(surface));
            titleBox.Text = "";
            body.SetValue("# Failed first save");
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(scope, newId)?.Error is not null);
            Assert.Equal("", AutomationProperties.GetHelpText(surface));
            model.DiscardUnsavedChanges(newId);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            barrier.DisarmAndRelease();
            acceptedReturn.DisarmAndRelease();
            notifications.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Retained_note_creation_failure_survives_refresh_and_deferred_snapshot_with_local_writing_details_until_reconciled() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("note-create-fail");
        var folder = Path.Combine(host.Root, "workspace");
        var transport = Path.Combine(host.Root, "snapshots");
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"89000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery","managerEmail":null}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            if (window.SettingsPanel.Visibility == Visibility.Visible)
                WpfTestHost.Click(window.OpenSettingsButton);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            foreach (var scope in new[] { NoteScope.Person, NoteScope.Team })
            {
                UserControl notes = scope == NoteScope.Person ? window.PersonNotes : window.TeamNotes;
                var status = (TextBlock)notes.FindName("NoteStatus");
                var newButton = (Button)notes.FindName("NewButton");
                int Count() => scope == NoteScope.Person
                    ? model.GetPersonNotes("avery@example.com").Count
                    : model.GetTeamNotes("avery@example.com").Count;

                var originalCount = Count();
                using (WorkspaceFixtures.LockLocalStore(folder))
                {
                    WpfTestHost.Click(newButton);
                    await WpfTestHost.WaitUntilAsync(window, () =>
                        model.LocalSaveError is not null && status.Text.Contains("NOT saved", StringComparison.Ordinal));
                }

                var retained = model.LocalSaveError!;
                var retainedNoteStatus = status.Text;
                Assert.Equal(originalCount, Count());
                Assert.False(model.CanSafelyClose);

                using (var peer = ApplicationWorkflow.CreateFileBacked())
                {
                    using (var source = ApplicationWorkflow.CreateFileBacked())
                    {
                        Assert.True(source.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
                        Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer-" + scope)));
                        WorkspaceFixtures.JoinSnapshot(source, peer, transport);
                    }
                    Assert.True(peer.EditPersonText("avery@example.com", PersonTextField.OfficeNumber, "Delivered " + scope));
                    Assert.True(peer.SyncNow());
                }

                Assert.True(model.RefreshWorkspace());
                model.SyncNow();
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

                Assert.Equal(retained, model.LocalSaveError);
                Assert.False(model.CanSafelyClose);
                Assert.Equal(Visibility.Visible, status.Visibility);
                Assert.Equal(retainedNoteStatus, status.Text);
                Assert.Contains("NOT saved", status.Text, StringComparison.Ordinal);
                Assert.Equal(retained, window.LocalWritingDetails.Text);
                Assert.Equal(retained, AutomationProperties.GetItemStatus(notes));

                using (File.Open(Path.Combine(folder, "workspace.sqlite"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.False(model.RefreshWorkspace());
                    await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                    Assert.False(model.IsWorkspaceCurrent);
                    Assert.Contains("NOT saved", status.Text, StringComparison.Ordinal);
                }

                Assert.True(model.ReconcileLocalSaves());
                Assert.True(model.RefreshWorkspace());
                model.DiscardUnsavedChanges();
                Assert.True(model.SyncNow());

                WpfTestHost.Click(newButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    Count() == originalCount + 1 &&
                    status.Visibility == Visibility.Collapsed &&
                    model.LocalSaveError is null);
            }
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
