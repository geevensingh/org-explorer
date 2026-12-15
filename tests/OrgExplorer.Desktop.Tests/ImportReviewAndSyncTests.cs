using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ImportReviewAndSyncTests(WpfStaFixture sta)
{
    public class PreviewSyncBoundary : DispatchProxy
    {
        public IApplicationWorkflow Inner = null!;
        public Action? BeforePreviewImportFile;
        public Action? BeforeConfigure;
        public int SyncCompletions;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var isPreviewFile = method!.Name == nameof(IApplicationWorkflow.PreviewImportFile);
            var isSyncNow = method.Name == nameof(IApplicationWorkflow.SyncNow);
            if (isPreviewFile) BeforePreviewImportFile?.Invoke();
            if (method.Name == nameof(IApplicationWorkflow.ConfigureSynchronizationFolder)) BeforeConfigure?.Invoke();
            try
            {
                return method.Invoke(Inner, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            finally
            {
                if (isSyncNow) Interlocked.Increment(ref SyncCompletions);
            }
        }
    }

    [Fact]
    public Task Import_preview_shows_inline_validating_status_survives_same_revision_sync_and_invalidates_on_changed_revision() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-preview-sync");
        var path = Path.Combine(host.Root, "local");
        var transport = Path.Combine(host.Root, "sync");
        var holdPublish = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdPublish));
        var innerStore = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        Assert.True(innerStore.OpenWorkspace(path));
        Assert.True(innerStore.ApplyImport(innerStore.PreviewImport("""
            {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com","officeNumber":"0001A"},
             {"email":"old@example.com","displayName":"Old manager","managerEmail":null}]}
            """).Id));
        Assert.True(innerStore.ConfigureSynchronizationFolder(transport));
        Assert.True(innerStore.SyncNow());

        var proxy = DispatchProxy.Create<IApplicationWorkflow, PreviewSyncBoundary>();
        var boundary = (PreviewSyncBoundary)(object)proxy;
        boundary.Inner = innerStore;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(application: proxy, chooseFolder: _ => choices.Dequeue());
        var batchNumber = 10;
        string WriteBatch(string office)
        {
            var id = batchNumber++;
            var file = Path.Combine(host.Root, $"batch-{id}.json");
            File.WriteAllText(file, $$"""
                {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000{{id:000}}",
                 "observedAt":"2026-11-{{id:00}}T17:00:00Z","people":[
                 {"email":"report@example.com","officeNumber":"{{office}}"}]}
                """);
            return file;
        }

        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            // 1. Periodic sync firing BEFORE preview (completing after) on same revision keeps preview Apply enabled.
            Assert.True(model.EditFavorite("old@example.com", true));
            window.ImportPath.Text = WriteBatch("1001A");
            publisher.Reset();
            Volatile.Write(ref holdPublish, true);
            var syncBefore = Volatile.Read(ref boundary.SyncCompletions);
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                WpfTestHost.Click(window.PreviewButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.WorkflowActivity.Text == "Ready" && window.PreviewButton.IsEnabled);
            }
            finally
            {
                Volatile.Write(ref holdPublish, false);
                publisher.Release();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                Volatile.Read(ref boundary.SyncCompletions) > syncBefore && !model.IsSynchronizing);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            Assert.True(window.ApplyButton.IsEnabled);
            Assert.Equal(Visibility.Visible, window.ImportImpactText.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ImportDiagnostics.Visibility);

            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.PreviewButton.IsEnabled && !window.ApplyButton.IsEnabled);

            // 2. While validating preview, WorkspaceSaveStatus spins and polite-live ImportPreviewStatus is visible;
            // periodic sync DURING preview preserves valid Apply.
            Assert.True(model.EditFavorite("old@example.com", false));
            window.ImportPath.Text = WriteBatch("1002A");
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateRelease = host.Track(new ManualResetEventSlim());
            boundary.BeforePreviewImportFile = () =>
            {
                gateEntered.TrySetResult();
                if (!gateRelease.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("BeforePreviewImportFile gate was not released.");
            };
            try
            {
                WpfTestHost.Click(window.PreviewButton);
                await gateEntered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();

                Assert.Equal("Saving", AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
                Assert.Equal("Validating Import preview...", window.WorkspaceSaveStatus.ToolTip as string);
                Assert.Equal(Visibility.Visible, window.ImportPreviewStatus.Visibility);
                Assert.Equal("Validating Import preview...", window.ImportPreviewStatus.Text);
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(window.ImportPreviewStatus));
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

                var syncDuring = Volatile.Read(ref boundary.SyncCompletions);
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    Volatile.Read(ref boundary.SyncCompletions) > syncDuring && !model.IsSynchronizing);
            }
            finally
            {
                boundary.BeforePreviewImportFile = null;
                gateRelease.Set();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.ApplyButton.IsEnabled);
            Assert.Equal("Saved", AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
            Assert.Equal(Visibility.Collapsed, window.ImportPreviewStatus.Visibility);
            Assert.Equal("", window.ImportPreviewStatus.Text);

            // 3. External SQLite commit + periodic sync changes revision and invalidates stale preview immediately
            //    during slow publication (before releasing publisher) as well as after sync finishes.
            using (var external = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(external.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.True(external.ApplyImport(external.PreviewImport("""
                    {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000099",
                     "observedAt":"2026-11-25T17:00:00Z","people":[
                     {"email":"external@example.com","displayName":"External Person","managerEmail":null}]}
                    """).Id));
            }
            publisher.Reset();
            Volatile.Write(ref holdPublish, true);
            var syncInvalid = Volatile.Read(ref boundary.SyncCompletions);
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.IsSynchronizing && model.Synchronization.Phase == WorkspaceSynchronizationPhase.Publishing);
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

                Assert.True(model.IsSynchronizing);
                Assert.False(window.ApplyButton.IsEnabled);
                Assert.True(window.PreviewButton.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.ImportImpactText.Visibility);
                Assert.Equal(Visibility.Visible, window.ImportDiagnostics.Visibility);
                Assert.Contains("Preview again", window.ImportDiagnostics.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(window.ImportDiagnostics.Text, AutomationProperties.GetName(window.ImportDiagnostics));
                Assert.DoesNotContain(window.PreviewText.Items.Cast<object>(), item => item is not string);
                Assert.Contains("Preview again", AutomationProperties.GetName(window.PreviewText), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Volatile.Write(ref holdPublish, false);
                publisher.Release();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                Volatile.Read(ref boundary.SyncCompletions) > syncInvalid && !model.IsSynchronizing);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            Assert.False(window.ApplyButton.IsEnabled);
            Assert.True(window.PreviewButton.IsEnabled);
            Assert.Equal(Visibility.Collapsed, window.ImportImpactText.Visibility);
            Assert.Equal(Visibility.Visible, window.ImportDiagnostics.Visibility);
            Assert.Contains("Preview again", window.ImportDiagnostics.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(window.ImportDiagnostics.Text, AutomationProperties.GetName(window.ImportDiagnostics));

            // 4. Missing import file surfaces ImportDiagnostics and disables Apply without mutating Workspace bytes.
            var beforeBytes = WorkspaceFixtures.Bytes(path);
            window.ImportPath.Text = Path.Combine(host.Root, "does-not-exist.json");
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.ImportDiagnostics.Visibility == Visibility.Visible);
            Assert.False(window.ApplyButton.IsEnabled);
            WpfTestHost.AssertWorkspaceBytesUnchanged(path, beforeBytes);
        }
        finally
        {
            Volatile.Write(ref holdPublish, false);
            publisher.Release();
            boundary.BeforePreviewImportFile = null;
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Import_review_disclosures_expose_long_multiline_archive_and_tall_details_to_ui_automation_and_scrolling() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-review-ui");
        var path = Path.Combine(host.Root, "local");
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000077",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery","managerEmail":"morgan@example.com",
              "department":"Research","officeCountry":"Canada","officeNumber":"007B"},
             {"email":"morgan@example.com","displayName":"Morgan","managerEmail":null},
             {"email":"V-reference@example.com","displayName":"Vendor","managerEmail":"morgan@example.com"},
             {"email":"v-child@example.com","displayName":"Vendor child","managerEmail":"V-reference@example.com"},
             {"email":"archived.reference@example.com","displayName":"Archived","managerEmail":null,"archived":true}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var beforeBytes = WorkspaceFixtures.Bytes(path);
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);

            // 1. Enter on ImportPath previews, shows impact/diagnostics/unchanged list, and invalid graph blocks whole batch.
            var importFile = Path.Combine(host.Root, "review.json");
            File.WriteAllText(importFile, """
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000073",
                 "observedAt":"2026-10-02T17:00:00Z","people":[
                 {"email":"morgan@example.com"},
                 {"email":"avery@example.com","officeNumber":"123","department":null},
                 {"email":"archived.reference@example.com","archived":true}]}
                """);
            window.ImportPath.Text = importFile;
            var enter = WpfTestHost.RaiseKey(window, window.ImportPath, Key.Enter, Keyboard.KeyDownEvent);
            Assert.True(enter.Handled);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Layout(window, 1100, 900);

            var rootVisual = (FrameworkElement)window.Content;
            Assert.Equal(2, window.PreviewText.Items.Count);
            Assert.Equal("People added: 0; Existing people changed: 1; No Person changes: 2", window.ImportImpactText.Text);
            Assert.Equal(Visibility.Visible, window.ImportDiagnostics.Visibility);
            Assert.Contains("older evidence", window.ImportDiagnostics.Text, StringComparison.Ordinal);
            Assert.Equal(window.ImportDiagnostics.Text,
                UIElementAutomationPeer.CreatePeerForElement(window.ImportDiagnostics)!.GetName());
            Assert.True(
                window.ImportDiagnostics.TransformToAncestor(rootVisual).Transform(new Point(0, window.ImportDiagnostics.ActualHeight)).Y <=
                window.ImportImpactText.TransformToAncestor(rootVisual).Transform(new Point()).Y);

            var unchanged = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>()
                .Single(e => AutomationProperties.GetAutomationId(e) == "ImportUnchanged");
            Assert.False(unchanged.IsExpanded);
            Assert.Equal("No Person changes: 2", AutomationProperties.GetName(unchanged));
            unchanged.IsExpanded = true;
            rootVisual.UpdateLayout();
            var identities = WpfTestHost.VisualDescendants(unchanged).OfType<ListBox>().Single();
            Assert.Equal(["morgan@example.com", "archived.reference@example.com"], identities.Items.Cast<string>().ToArray());
            Assert.True(VirtualizingPanel.GetIsVirtualizing(identities));
            Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(identities));
            unchanged.IsExpanded = false;

            File.WriteAllText(importFile, """
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000074",
                 "observedAt":"2026-11-02T17:00:00Z","people":[
                 {"email":"avery@example.com","managerEmail":"missing@example.com"}]}
                """);
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.PreviewButton.IsEnabled && window.StatusText.Text.Contains("Import rejected", StringComparison.Ordinal));
            Assert.False(window.ApplyButton.IsEnabled);
            Assert.Empty(window.PreviewText.Items);
            Assert.Equal(Visibility.Collapsed, window.ImportImpactText.Visibility);
            Assert.Contains("missing@example.com", window.ImportDiagnostics.Text, StringComparison.Ordinal);

            // 2. Summary adapts inline -> count -> inline across 1100/700/1100 without clipping glyphs.
            File.WriteAllText(importFile, """
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000075",
                 "observedAt":"2026-11-02T17:00:00Z","people":[
                 {"email":"avery@example.com","officeState":"Washington","officeCountry":"United States of America"}]}
                """);
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            foreach (var (width, expectedSummary) in new[]
            {
                (1100, "Office state: (none) → Washington; Office country: Canada → United States of America"),
                (700, "2 changes"),
                (1100, "Office state: (none) → Washington; Office country: Canada → United States of America")
            })
            {
                WpfTestHost.Layout(window, width, 900);
                var single = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>().Single();
                Assert.False(single.IsExpanded);
                var summary = WpfTestHost.VisualDescendants(single).OfType<TextBox>()
                    .Single(t => AutomationProperties.GetAutomationId(t) == "ImportSummary");
                var identity = WpfTestHost.VisualDescendants(single).OfType<TextBox>()
                    .Single(t => AutomationProperties.GetAutomationId(t) == "ImportIdentity");
                Assert.Equal(expectedSummary, summary.Text);
                Assert.Equal(TextWrapping.NoWrap, summary.TextWrapping);
                foreach (var text in new[] { identity, summary })
                {
                    for (var index = 0; index < text.Text.Length; index++)
                    {
                        var glyph = text.GetRectFromCharacterIndex(index);
                        Assert.False(glyph.IsEmpty);
                        Assert.True(glyph.Height > 0 && glyph.Left >= 0 &&
                            glyph.Right <= text.ActualWidth && glyph.Bottom <= text.ActualHeight,
                            $"Clipped Import header glyph at width={width}, index={index}: '{text.Text[index]}'.");
                    }
                }
            }

            // 3. Compact 700x500 multi-entry disclosure: expand long, multiline, and Archive rows and verify UIA + scroll reachability.
            var longValue = new string('W', 160) + " complete end";
            File.WriteAllText(importFile, $$"""
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000078",
                 "observedAt":"2026-11-03T17:00:00Z","people":[
                 {"email":"avery@example.com","displayName":"Updated Avery","alias":"updated","jobTitle":"Engineer",
                  "department":"Research","officeNumber":"0099","officeState":"WA","officeCountry":"USA","isFavorite":true},
                 {"email":"morgan@example.com","officeBuilding":{{JsonSerializer.Serialize(longValue)}}},
                 {"email":"V-reference@example.com","officeBuilding":"North floor\nSouth floor"},
                 {"email":"v-child@example.com","officeBuilding":{{JsonSerializer.Serialize(longValue)}},"managerEmail":null,"archived":true,"isFavorite":true},
                 {"email":"archived.reference@example.com","officeBuilding":{{JsonSerializer.Serialize(longValue)}},"archived":false},
                 {"email":"new.reference@example.com","displayName":"New reference","managerEmail":null}]}
                """);
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Layout(window, 700, 500);

            var scrolling = WpfTestHost.VisualDescendants(window.PreviewText).OfType<ScrollViewer>().First();
            var viewport = (ScrollContentPresenter)scrolling.Template.FindName("PART_ScrollContentPresenter", scrolling);
            var scrollProvider = (IScrollProvider)UIElementAutomationPeer.CreatePeerForElement(scrolling)!
                .GetPattern(PatternInterface.Scroll)!;
            Assert.True(scrollProvider.VerticallyScrollable);

            var allDisclosures = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>().ToArray();
            Assert.Equal("archived.reference@example.com — Reactivate; 2 changes",
                AutomationProperties.GetName(allDisclosures.Single(e => AutomationProperties.GetAutomationId(e) == "ImportPerson:archived.reference@example.com")));
            Assert.Equal("new.reference@example.com — Add",
                AutomationProperties.GetName(allDisclosures.Single(e => AutomationProperties.GetAutomationId(e) == "ImportPerson:new.reference@example.com")));

            foreach (var (email, expectedDetail) in new[]
            {
                ("morgan@example.com", "Office building: (none) → " + longValue),
                ("V-reference@example.com", "Office building: (none) → North floor\nSouth floor"),
                ("v-child@example.com", "Archive: Current → Archived; retain profile and local context")
            })
            {
                var disclosure = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>()
                    .Single(e => AutomationProperties.GetAutomationId(e) == "ImportPerson:" + email);
                Assert.False(disclosure.IsExpanded);
                var toggle = WpfTestHost.VisualDescendants(disclosure).OfType<ToggleButton>().First();
                Assert.True(toggle.Focusable && KeyboardNavigation.GetIsTabStop(toggle));

                var toggleProvider = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(toggle)!
                    .GetPattern(PatternInterface.Toggle)!;
                toggleProvider.Toggle();
                rootVisual.UpdateLayout();
                Assert.True(disclosure.IsExpanded);

                var detail = WpfTestHost.VisualDescendants(disclosure).OfType<TextBox>()
                    .Single(t => t.Text == expectedDetail);
                Assert.Equal(TextWrapping.Wrap, detail.TextWrapping);

                var disclosurePeer = UIElementAutomationPeer.CreatePeerForElement(disclosure)!;
                disclosurePeer.ResetChildrenCache();
                var detailPeer = WpfTestHost.AutomationPeerDescendants(disclosurePeer).Single(p =>
                    p.GetAutomationId() == "ImportDetail" &&
                    p.GetAutomationControlType() == AutomationControlType.Edit &&
                    p.GetName() == expectedDetail);
                var textProvider = Assert.IsAssignableFrom<ITextProvider>(detailPeer.GetPattern(PatternInterface.Text));
                Assert.Equal(expectedDetail, textProvider.DocumentRange.GetText(-1).Replace("\r\n", "\n"));
                Assert.Equal("Segoe UI", textProvider.DocumentRange.GetAttributeValue(TextPattern.FontNameAttribute.Id));
                Assert.Equal(10.5d, textProvider.DocumentRange.GetAttributeValue(TextPattern.FontSizeAttribute.Id));

                var reading = detail.TransformToAncestor(rootVisual).TransformBounds(new Rect(detail.RenderSize));
                var currentViewport = viewport.TransformToAncestor(rootVisual).TransformBounds(new Rect(viewport.RenderSize));
                if (!currentViewport.Contains(reading))
                {
                    scrollProvider.SetScrollPercent(-1, ImportDetailScrollPercent(
                        currentViewport, reading, scrollProvider.VerticalScrollPercent, scrollProvider.VerticalViewSize));
                    await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                    rootVisual.UpdateLayout();
                }

                var visible = viewport.TransformToAncestor(rootVisual).TransformBounds(new Rect(viewport.RenderSize));
                for (var index = 0; index < expectedDetail.Length; index++)
                {
                    if (expectedDetail[index] is '\r' or '\n') continue;
                    var character = detail.GetRectFromCharacterIndex(index);
                    character.Union(detail.GetRectFromCharacterIndex(index, trailingEdge: true));
                    var glyph = detail.TransformToAncestor(rootVisual).TransformBounds(character);
                    Assert.False(glyph.IsEmpty);
                    Assert.True(glyph.Width > 0 && glyph.Height > 0 && visible.Contains(glyph),
                        $"Import detail glyph not reachable by scrolling: email={email}; index={index}; glyph={glyph}; viewport={visible}; offset={scrolling.VerticalOffset}.");
                }

                toggleProvider.Toggle();
                rootVisual.UpdateLayout();
                Assert.False(disclosure.IsExpanded);
            }

            // 4. Viewport-taller 80-line multiline detail reaches its final characters and following fields via scrolling.
            var tallMultiline = string.Join("\n", Enumerable.Range(1, 80).Select(line => $"Floor {line:00} complete value")) +
                "\nFinal building characters";
            File.WriteAllText(importFile, $$"""
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000079",
                 "observedAt":"2026-11-04T17:00:00Z","people":[
                 {"email":"avery@example.com","officeBuilding":{{JsonSerializer.Serialize(tallMultiline)}},
                  "officeNumber":"FINAL-0099","officeState":"WA"}]}
                """);
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Layout(window, 700, 700);

            var tallDisclosure = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>().Single();
            tallDisclosure.IsExpanded = true;
            rootVisual.UpdateLayout();
            var tallBuilding = WpfTestHost.VisualDescendants(tallDisclosure).OfType<TextBox>()
                .Single(t => t.Text.StartsWith("Office building:", StringComparison.Ordinal));
            var tallNumber = WpfTestHost.VisualDescendants(tallDisclosure).OfType<TextBox>()
                .Single(t => t.Text == "Office number: 007B → FINAL-0099");
            var tallState = WpfTestHost.VisualDescendants(tallDisclosure).OfType<TextBox>()
                .Single(t => t.Text == "Office state: (none) → WA");
            Assert.Equal("Office building: (none) → " + tallMultiline, tallBuilding.Text);
            Assert.True(tallBuilding.ActualHeight > viewport.ActualHeight);

            scrolling.ScrollToEnd();
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            rootVisual.UpdateLayout();
            var scrolledViewport = viewport.TransformToAncestor(rootVisual).TransformBounds(new Rect(viewport.RenderSize));
            foreach (var text in new[] { tallBuilding, tallNumber, tallState })
            {
                var finalChar = text.GetRectFromCharacterIndex(text.Text.Length - 1);
                finalChar.Union(text.GetRectFromCharacterIndex(text.Text.Length - 1, trailingEdge: true));
                var finalGlyph = text.TransformToAncestor(rootVisual).TransformBounds(finalChar);
                Assert.False(finalGlyph.IsEmpty);
                Assert.True(finalGlyph.Width > 0 && finalGlyph.Height > 0 && scrolledViewport.Contains(finalGlyph),
                    $"Scrolling tall Import detail did not expose final glyph for '{text.Text[^24..]}': glyph={finalGlyph}; viewport={scrolledViewport}.");
            }

            // 5. Ten-warning overflow scrolls independently to the final warning character at both 700x700 and 700x500
            //    while keeping the impact count and Person review visible and usable.
            File.WriteAllText(importFile, """
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000076",
                 "observedAt":"2026-10-02T17:00:00Z","people":[
                 {"email":"avery@example.com","displayName":"Avery","managerEmail":"morgan@example.com",
                  "department":"Research","officeCountry":"Canada","officeNumber":"FINAL-0099"},
                 {"email":"morgan@example.com","displayName":"Morgan","managerEmail":null},
                 {"email":"archived.reference@example.com","displayName":"Archived","managerEmail":null,"archived":true}]}
                """);
            string expectedWarnings;
            using (var checkWorkflow = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(checkWorkflow.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                var tenWarningPreview = checkWorkflow.PreviewImportFile(importFile);
                Assert.True(tenWarningPreview.CanApply);
                Assert.Equal(10, tenWarningPreview.Warnings.Count);
                expectedWarnings = string.Join("\n",
                    tenWarningPreview.Errors.Concat(tenWarningPreview.Warnings).Concat(tenWarningPreview.Messages));
            }
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ApplyButton.IsEnabled && window.ImportDiagnostics.Text == expectedWarnings);

            foreach (var height in new[] { 700d, 500d })
            {
                WpfTestHost.Layout(window, 700, height);
                var diagBounds = window.ImportDiagnostics.TransformToAncestor(rootVisual)
                    .TransformBounds(new Rect(window.ImportDiagnostics.RenderSize));
                var impactBounds = window.ImportImpactText.TransformToAncestor(rootVisual)
                    .TransformBounds(new Rect(window.ImportImpactText.RenderSize));
                var listBounds = window.PreviewText.TransformToAncestor(rootVisual)
                    .TransformBounds(new Rect(window.PreviewText.RenderSize));

                Assert.Equal(expectedWarnings,
                    UIElementAutomationPeer.CreatePeerForElement(window.ImportDiagnostics)!.GetName());
                Assert.False(impactBounds.IsEmpty);
                Assert.True(impactBounds.Bottom <= height,
                    $"ImportImpactText clipped at 700x{height}: counts={impactBounds}.");
                Assert.True(diagBounds.Bottom <= impactBounds.Top,
                    $"ImportDiagnostics overlapped ImportImpactText at 700x{height}: diag={diagBounds}; counts={impactBounds}.");
                Assert.True(listBounds.Height >= 72 && listBounds.Bottom <= height,
                    $"PreviewText lost usable space at 700x{height}: list={listBounds}.");

                var diagScroll = Assert.IsAssignableFrom<IScrollProvider>(
                    UIElementAutomationPeer.CreatePeerForElement(window.ImportDiagnostics)!
                        .GetPattern(PatternInterface.Scroll));
                Assert.True(diagScroll.VerticallyScrollable,
                    $"Ten-warning ImportDiagnostics must be vertically scrollable at 700x{height}.");
                diagScroll.SetScrollPercent(-1, 100);
                await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
                rootVisual.UpdateLayout();

                Assert.Equal(expectedWarnings, window.ImportDiagnostics.Text);
                var finalWarningGlyph = window.ImportDiagnostics.GetRectFromCharacterIndex(
                    window.ImportDiagnostics.Text.Length - 1);
                Assert.False(finalWarningGlyph.IsEmpty);
                Assert.True(finalWarningGlyph.Top >= 0 && finalWarningGlyph.Bottom <= window.ImportDiagnostics.ActualHeight,
                    $"Scrolling ten warnings at 700x{height} did not expose final character: glyph={finalWarningGlyph}; height={window.ImportDiagnostics.ActualHeight}.");

                var averyDisclosure = WpfTestHost.VisualDescendants(window.PreviewText).OfType<Expander>()
                    .Single(e => AutomationProperties.GetAutomationId(e) == "ImportPerson:avery@example.com");
                Assert.False(averyDisclosure.IsExpanded);
                Assert.Equal("avery@example.com — 1 change",
                    UIElementAutomationPeer.CreatePeerForElement(averyDisclosure)!.GetName());
                var averyBounds = averyDisclosure.TransformToAncestor(rootVisual)
                    .TransformBounds(new Rect(averyDisclosure.RenderSize));
                Assert.True(listBounds.Contains(averyBounds),
                    $"Person review entry clipped at 700x{height}: entry={averyBounds}; list={listBounds}.");

                var averyToggle = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(
                    WpfTestHost.VisualDescendants(averyDisclosure).OfType<ToggleButton>().First())!
                    .GetPattern(PatternInterface.Toggle)!;
                averyToggle.Toggle();
                rootVisual.UpdateLayout();
                Assert.True(averyDisclosure.IsExpanded);
                Assert.Contains(WpfTestHost.VisualDescendants(averyDisclosure).OfType<TextBox>(),
                    t => AutomationProperties.GetAutomationId(t) == "ImportDetail" &&
                         t.Text == "Office number: 007B → FINAL-0099");
                averyToggle.Toggle();
                rootVisual.UpdateLayout();
                Assert.False(averyDisclosure.IsExpanded);
            }

            WpfTestHost.AssertWorkspaceBytesUnchanged(path, beforeBytes);
            var back = WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
            WpfTestHost.Click(back);
            Assert.False(window.ApplyButton.IsEnabled);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    private static double ImportDetailScrollPercent(Rect viewport, Rect detail, double percent, double viewSize)
    {
        Assert.False(viewport.IsEmpty || detail.IsEmpty);
        Assert.True(viewport.Height > 0 && detail.Height > 0 && detail.Height <= viewport.Height,
            $"Import detail reveal requires a fitting height: detail={detail}; viewport={viewport}.");
        Assert.True(double.IsFinite(percent) && percent is >= 0 and <= 100 &&
            double.IsFinite(viewSize) && viewSize is > 0 and < 100,
            $"Scrollable viewport required: percent={percent}; viewSize={viewSize}.");
        var extent = viewport.Height * (100 / viewSize - 1);
        var delta = detail.Top + detail.Height / 2 - viewport.Top - viewport.Height / 2;
        return Math.Clamp(percent + delta * 100 / extent, 0, 100);
    }

    [Fact]
    public Task Import_recovery_admission_allows_retrying_own_failed_import_while_independent_invalid_note_still_blocks() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-recovery");
        var path = Path.Combine(host.Root, "local");
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000109",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null,"jobTitle":"Original title"}]}
            """, seed => noteId = seed.CreatePersonNote("owner@example.com", "Independent note", "Original writing")!.Id);

        var importFile = Path.Combine(host.Root, "retry.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000110",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"owner@example.com","jobTitle":"Reviewed retry title"}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            void BackToPeople() => WpfTestHost.Click(
                WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                    .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople"));

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = importFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            var revision = model.Synchronization.LocalRevision;

            using (WorkspaceFixtures.LockLocalStore(path))
            {
                WpfTestHost.Click(window.ApplyButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.HasFailedImport && model.LocalSave.Phase == LocalSavePhase.Failed &&
                    window.OpenWorkspaceButton.IsEnabled);
                BackToPeople();
            }

            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && model.CanEnterImport && window.OpenWorkspaceButton.IsEnabled);
            var error = model.LocalSaveError;
            Assert.NotNull(error);
            Assert.True(model.HasFailedImport);
            Assert.False(model.CanSafelyClose);

            // Re-entering Import with its own retained failure succeeds; preview does not clear error or mutate; Apply succeeds.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.True(model.IsImportOpen);
            Assert.Equal(error, model.LocalSaveError);

            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            Assert.Equal(error, model.LocalSaveError);
            Assert.Equal(revision, model.Synchronization.LocalRevision);

            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSaveError is null && !model.HasFailedImport && model.CanSafelyClose);
            BackToPeople();

            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Reviewed retry title", reopened.GetRelationships("owner@example.com")!.Person.JobTitle);
            }

            // Independent invalid note STILL blocks Import entry.
            WpfTestHost.SelectTreePerson(window, "owner@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId)?.Error is not null);
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.False(model.IsImportOpen);
            Assert.False(model.CanEnterImport);
            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Reviewed_import_apply_keeps_import_controls_usable_across_periodic_sync_and_updates_manager_on_return_to_people() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-apply-obs");
        var path = Path.Combine(host.Root, "local");
        var syncFolder = Path.Combine(host.Root, "sync");
        var batchId = Guid.Parse("91000000-0000-4000-8000-000000000011");
        var observedAt = DateTimeOffset.Parse("2026-11-02T17:00:00Z");

        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000010",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com"},
             {"email":"old@example.com","displayName":"Old manager","managerEmail":null},
             {"email":"new@example.com","displayName":"New manager","managerEmail":null}]}
            """, seed =>
        {
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        });

        var importFile = Path.Combine(host.Root, "reviewed-manager.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"91000000-0000-4000-8000-000000000011",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"report@example.com","managerEmail":"new@example.com"}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "report@example.com");
            Assert.Equal("Old manager", window.Manager.Content?.ToString());

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = importFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);

            void AssertFreshManagerCommitted()
            {
                using var reopened = ApplicationWorkflow.CreateFileBacked();
                Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("new@example.com", reopened.GetRelationships("report@example.com")!.Person.ManagerEmail);
                var timeline = reopened.GetProfileTimeline("report@example.com")!;
                Assert.Single(timeline.Changes, change =>
                    change.Field == "managerEmail" &&
                    change.OldValue.ValueKind == JsonValueKind.String &&
                    change.OldValue.GetString() == "old@example.com" &&
                    change.NewValue.ValueKind == JsonValueKind.String &&
                    change.NewValue.GetString() == "new@example.com" &&
                    change.Evidence.Source == ProfileChangeSource.Import &&
                    change.Evidence.BatchId == batchId &&
                    change.Evidence.ObservedAt == observedAt);
            }

            void AssertImportControlsUsable()
            {
                Assert.True(model.IsImportOpen);
                Assert.Equal("Ready", AutomationProperties.GetItemStatus(window));
                Assert.False(AutomationProperties.GetHelpText(window).StartsWith("Pending", StringComparison.Ordinal));
                Assert.True(window.PreviewButton.IsEnabled);
                Assert.True(window.ImportPath.IsEnabled);
                Assert.False(window.ApplyButton.IsEnabled);
            }

            // Refused Apply leaves baseline unapplied.
            using (WorkspaceFixtures.LockLocalStore(path))
            {
                WpfTestHost.Click(window.ApplyButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.HasFailedImport && model.LocalSave.Phase == LocalSavePhase.Failed &&
                    window.OpenWorkspaceButton.IsEnabled);
                using var unchanged = ApplicationWorkflow.CreateFileBacked();
                Assert.True(unchanged.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("old@example.com", unchanged.GetRelationships("report@example.com")!.Person.ManagerEmail);
                Assert.DoesNotContain(unchanged.GetProfileTimeline("report@example.com")!.Observations,
                    evidence => evidence.BatchId == batchId);
            }

            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && model.CanEnterImport && window.OpenWorkspaceButton.IsEnabled);
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);

            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.PreviewButton.IsEnabled && !window.ApplyButton.IsEnabled);

            // Before periodic synchronization tick: Import controls remain usable and Manager change is durable.
            AssertImportControlsUsable();
            AssertFreshManagerCommitted();

            // Periodic synchronization tick publishes and updates status without breaking Import controls.
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges &&
                !AutomationProperties.GetHelpText(window).Contains("Import applied", StringComparison.Ordinal));
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            // After periodic synchronization tick: Import controls remain usable and Manager change stays intact.
            AssertImportControlsUsable();
            AssertFreshManagerCommitted();

            var back = WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
            WpfTestHost.Click(back);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.Email.Text == "report@example.com" &&
                window.Manager.Content?.ToString() == "New manager");
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Incoming_snapshot_waits_for_sixty_second_cadence_and_sync_now_adopts_immediately() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("sync-cadence");
        var workspace = Path.Combine(host.Root, "incoming");
        var syncFolder = Path.Combine(host.Root, "sync");
        Directory.CreateDirectory(syncFolder);
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000105",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """, seed =>
        {
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        });

        using var peer = ApplicationWorkflow.CreateFileBacked();
        Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
        Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
        Assert.True(peer.SyncNow());

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");

            Assert.True(peer.EditPreferredName("owner@example.com", "Complete incoming continuation"));
            Assert.True(peer.SyncNow());

            host.SyncClock.Advance(TimeSpan.FromSeconds(59));
            await WpfTestHost.SettleAsync();
            Assert.Equal("Owner", window.ProfileHeading.Text);
            Assert.False(model.IsSynchronizing);

            host.SyncClock.Advance(TimeSpan.FromSeconds(1));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == "Complete incoming continuation (Owner)" && !model.IsSynchronizing);
            Assert.Equal("owner@example.com", model.PeopleNavigation.SelectedEmail);
            Assert.Null(model.LocalSaveError);

            Assert.True(peer.EditPreferredName("owner@example.com", "Manually received continuation"));
            Assert.True(peer.SyncNow());
            var expectedRevision = peer.Synchronization.LocalRevision;
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.SyncNowButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == "Manually received continuation (Owner)" && window.SyncNowButton.IsEnabled);

            Assert.Equal("owner@example.com", model.PeopleNavigation.SelectedEmail);
            Assert.Null(model.LocalSaveError);
            using (var independent = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(independent.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Manually received continuation",
                    independent.GetRelationships("owner@example.com")?.Person.PreferredName);
                Assert.Equal(expectedRevision, independent.Synchronization.LocalRevision);
                Assert.Equal(expectedRevision, independent.Synchronization.PublishedRevision);
                Assert.False(independent.Synchronization.HasUnpublishedChanges);
            }
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Queued_configure_and_join_synchronization_folder_reject_replaced_workspace_without_creating_folder(bool join) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost(join ? "sync-join-own" : "sync-cfg-own");
        var source = Path.Combine(host.Root, "cfg-src");
        var replacement = Path.Combine(host.Root, "cfg-rep");
        var blockedFolder = Path.Combine(host.Root, "cfg-dir");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, PreviewSyncBoundary>();
        var boundary = (PreviewSyncBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var nextChoice = source;
        var cfgWindow = host.CreateWindow(application: proxy, chooseFolder: _ => nextChoice);
        try
        {
            var cfgModel = WpfTestHost.ModelOf(cfgWindow);
            if (cfgWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(cfgWindow.OpenSettingsButton);
            WpfTestHost.Click(cfgWindow.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                cfgModel.IsWorkspaceCurrent && cfgWindow.OpenWorkspaceButton.IsEnabled);
            var originalId = cfgModel.Synchronization.WorkspaceId;

            if (cfgWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(cfgWindow.OpenSettingsButton);
            var triggerButton = join
                ? cfgWindow.JoinSynchronizationFolderButton
                : cfgWindow.ConfigureSynchronizationFolderButton;
            Assert.True(triggerButton.IsEnabled);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = host.Track(new ManualResetEventSlim());
            boundary.BeforeConfigure = () =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("BeforeConfigure gate was not released.");
            };
            nextChoice = blockedFolder;
            WpfTestHost.Click(triggerButton);
            try
            {
                await entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
                nextChoice = replacement;
                WpfTestHost.Click(cfgWindow.OpenWorkspaceButton);
                await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                    cfgModel.Compatibility.WorkspacePath == replacement && cfgWindow.OpenWorkspaceButton.IsEnabled);
                Assert.NotEqual(originalId, cfgModel.Synchronization.WorkspaceId);
            }
            finally
            {
                boundary.BeforeConfigure = null;
                release.Set();
            }
            await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                cfgWindow.SyncNowButton.IsEnabled || cfgWindow.ConfigureSynchronizationFolderButton.IsEnabled);
            Assert.Equal(replacement, cfgModel.Compatibility.WorkspacePath);
            Assert.Null(cfgModel.Synchronization.Folder);
            Assert.False(Directory.Exists(blockedFolder));
            Assert.Contains("changed", cfgModel.Status, StringComparison.OrdinalIgnoreCase);

            Assert.True(cfgModel.ConfigureSynchronizationFolder(Path.Combine(host.Root, "cfg-cleanup")));
            Assert.True(cfgModel.SyncNow());
        }
        finally
        {
            boundary.BeforeConfigure = null;
            await WpfTestHost.CloseWindowCleanlyAsync(cfgWindow);
        }
    });
}
