using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using OrgExplorer.Workflow.Updates;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class UpdateYieldAndNoticeSuppressionTests(WpfStaFixture sta)
{
    private sealed class ControlledFeed(Func<CancellationToken, Task<byte[]>> handler) : IReleaseFeed
    {
        public Func<CancellationToken, Task<byte[]>> Handler { get; set; } = handler;
        public Task<byte[]> ReadManifestAsync(CancellationToken cancellationToken) => Handler(cancellationToken);
    }

    private sealed class ControlledTransport(Func<AuthorizedRelease, CancellationToken, Task<Stream>> handler) : IReleasePackageTransport
    {
        public Func<AuthorizedRelease, CancellationToken, Task<Stream>> Handler { get; set; } = handler;
        public Task<Stream> OpenPackageAsync(AuthorizedRelease release, CancellationToken cancellationToken) =>
            Handler(release, cancellationToken);
    }

    private sealed class ControlledRestart(Action<AuthorizedRelease, string, string?> onRestart) : IUpdateRestart
    {
        public void ApplyAndRestart(AuthorizedRelease release, string packagePath, string? workspace) =>
            onRestart(release, packagePath, workspace);
    }

    private static void AssertNoticeTone(MainWindow window, Color bg, Color border, bool expectDismiss, string expectedText)
    {
        Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
        Assert.Equal(bg, (window.OperationalNotice.Background as SolidColorBrush)?.Color);
        Assert.Equal(border, (window.OperationalNotice.BorderBrush as SolidColorBrush)?.Color);
        Assert.Equal(expectDismiss, window.DismissNoticeButton.Visibility == Visibility.Visible);
        Assert.Contains(expectedText, window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task Routine_rate_limited_and_offline_update_checks_stay_quiet_while_verification_and_http_failures_surface_in_infobar() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("update-notices");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(workspace);

        var installedVersion = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        using var fixture = new SignedReleaseFixture();
        using var attacker = new SignedReleaseFixture();
        var trust = UpdateTrust.Parse(fixture.Configuration());

        void PrepareRememberedWorkspace(string dirName, bool checkOnStartup)
        {
            var dir = Path.Combine(host.Root, dirName);
            host.UseSettingsDirectory(dir, disableStartupUpdates: false);
            File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                $$"""{"schemaVersion":1,"checkOnStartup":{{(checkOnStartup ? "true" : "false")}}}""");
            using var prep = ApplicationWorkflow.CreateFileBacked();
            Assert.True(new WorkspaceSettings(Path.Combine(dir, "workspace-settings.json"))
                .OpenWorkspace(prep, workspace, WorkspaceOpenMode.ExistingOnly));
        }

        // 1. Startup Checking & UpToDate plus manual RateLimited (429) & Offline stay explicit in UpdateGuidance, Collapsed in OperationalNotice.
        PrepareRememberedWorkspace("s-quiet", checkOnStartup: true);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new ControlledFeed(async _ =>
        {
            arrived.TrySetResult();
            await hold.Task;
            return fixture.Sign(fixture.Manifest(installedVersion));
        });
        var quietWindow = host.CreateWindow(
            chooseFolder: _ => workspace,
            loadUpdateTrust: () => trust,
            createReleaseFeed: (_, _) => feed);
        try
        {
            var model = WpfTestHost.ModelOf(quietWindow);
            quietWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await arrived.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                model.IsWorkspaceCurrent && quietWindow.OpeningPanel.Visibility == Visibility.Collapsed &&
                quietWindow.UpdateGuidance.Text.Contains("Checking", StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);

            hold.TrySetResult();
            await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                quietWindow.CheckForUpdatesButton.IsEnabled &&
                quietWindow.UpdateGuidance.Text.Contains("up to date", StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);

            feed.Handler = _ => throw new ReleaseFeedException(ReleaseCheckStatus.RateLimited, "Update feed rate limited (HTTP 429).");
            WpfTestHost.Click(quietWindow.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                quietWindow.CheckForUpdatesButton.IsEnabled &&
                quietWindow.UpdateGuidance.Text.Contains("rate limited", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("unknown", quietWindow.UpdateGuidance.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("up to date", quietWindow.UpdateGuidance.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);

            feed.Handler = _ => throw new HttpRequestException("Simulated offline feed");
            WpfTestHost.Click(quietWindow.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                quietWindow.CheckForUpdatesButton.IsEnabled &&
                quietWindow.UpdateGuidance.Text.Contains("offline", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);

            // Manual Check for updates when already up to date renders inline in Settings -> Updates with TechnicalDetails collapsed.
            if (quietWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(quietWindow.OpenSettingsButton);
            Assert.False(quietWindow.TechnicalDetails.IsExpanded);
            var manualHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                feed.Handler = async _ =>
                {
                    await manualHold.Task;
                    return fixture.Sign(fixture.Manifest(installedVersion));
                };
                WpfTestHost.Click(quietWindow.CheckForUpdatesButton);
                await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                    !quietWindow.CheckForUpdatesButton.IsEnabled &&
                    quietWindow.UpdateGuidance.Text.Contains("Checking", StringComparison.Ordinal));
                Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);
            }
            finally
            {
                manualHold.TrySetResult();
            }
            await WpfTestHost.WaitUntilAsync(quietWindow, () =>
                quietWindow.CheckForUpdatesButton.IsEnabled &&
                quietWindow.UpdateGuidance.Text.Contains("up to date", StringComparison.Ordinal));
            WpfTestHost.Layout(quietWindow, 1100, 900);
            Assert.Equal(Visibility.Collapsed, quietWindow.OperationalNotice.Visibility);
            Assert.False(quietWindow.TechnicalDetails.IsExpanded);
            Assert.True(quietWindow.ApplicationVersion.ActualHeight > 0);
            Assert.True(quietWindow.UpdateGuidance.ActualHeight > 0);
            Assert.Equal(0, quietWindow.SettingsGuidance.ActualHeight);
        }
        finally
        {
            hold.TrySetResult();
            await WpfTestHost.CloseWindowCleanlyAsync(quietWindow);
        }

        // 2. Automatic startup RateLimited (429) and Offline stay Collapsed in OperationalNotice while explicit in UpdateGuidance.
        foreach (var (name, factory, expectedText) in new (string, Func<CancellationToken, Task<byte[]>>, string)[]
        {
            ("s-429", _ => throw new ReleaseFeedException(ReleaseCheckStatus.RateLimited, "Rate limited (HTTP 429)."), "rate limited"),
            ("s-off", _ => throw new HttpRequestException("Offline"), "offline")
        })
        {
            PrepareRememberedWorkspace(name, checkOnStartup: true);
            var w = host.CreateWindow(
                chooseFolder: _ => workspace,
                loadUpdateTrust: () => trust,
                createReleaseFeed: (_, _) => new ControlledFeed(factory));
            try
            {
                var m = WpfTestHost.ModelOf(w);
                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                await WpfTestHost.WaitUntilAsync(w, () =>
                    m.IsWorkspaceCurrent && w.OpeningPanel.Visibility == Visibility.Collapsed &&
                    w.CheckForUpdatesButton.IsEnabled &&
                    w.UpdateGuidance.Text.Contains(expectedText, StringComparison.OrdinalIgnoreCase));
                Assert.Contains("unknown", w.UpdateGuidance.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("up to date", w.UpdateGuidance.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Visibility.Collapsed, w.OperationalNotice.Visibility);
            }
            finally { await WpfTestHost.CloseWindowCleanlyAsync(w); }
        }

        // 3. Startup VerificationFailed (attacker signature) & HTTP 500 Failed surface in warm amber dismissible, re-surface, and auto-clear on UpToDate.
        PrepareRememberedWorkspace("s-verify", checkOnStartup: true);
        var verifyFeed = new ControlledFeed(_ => Task.FromResult(attacker.Sign(attacker.Manifest("9999.0.0"))));
        var verifyWindow = host.CreateWindow(
            chooseFolder: _ => workspace,
            loadUpdateTrust: () => trust,
            createReleaseFeed: (_, _) => verifyFeed);
        try
        {
            var m = WpfTestHost.ModelOf(verifyWindow);
            verifyWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(verifyWindow, () =>
                m.IsWorkspaceCurrent && verifyWindow.OpeningPanel.Visibility == Visibility.Collapsed &&
                verifyWindow.CheckForUpdatesButton.IsEnabled &&
                verifyWindow.UpdateGuidance.Text.Contains("project signature is invalid", StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, verifyWindow.SettingsPanel.Visibility);
            AssertNoticeTone(verifyWindow, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true, "project signature is invalid");

            WpfTestHost.Click(verifyWindow.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, verifyWindow.OperationalNotice.Visibility);
            Assert.Contains("project signature is invalid", verifyWindow.UpdateGuidance.Text, StringComparison.Ordinal);

            WpfTestHost.Click(verifyWindow.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(verifyWindow, () =>
                verifyWindow.CheckForUpdatesButton.IsEnabled &&
                verifyWindow.OperationalNotice.Visibility == Visibility.Visible);
            AssertNoticeTone(verifyWindow, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true, "project signature is invalid");

            verifyFeed.Handler = _ => throw new ReleaseFeedException(ReleaseCheckStatus.Failed, "Update feed failed (HTTP 500).");
            WpfTestHost.Click(verifyWindow.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(verifyWindow, () =>
                verifyWindow.CheckForUpdatesButton.IsEnabled &&
                verifyWindow.NoticeSummary.Text.Contains("HTTP 500", StringComparison.Ordinal));
            AssertNoticeTone(verifyWindow, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true, "HTTP 500");

            verifyFeed.Handler = _ => Task.FromResult(fixture.Sign(fixture.Manifest(installedVersion)));
            WpfTestHost.Click(verifyWindow.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(verifyWindow, () =>
                verifyWindow.CheckForUpdatesButton.IsEnabled &&
                verifyWindow.UpdateGuidance.Text.Contains("up to date", StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, verifyWindow.OperationalNotice.Visibility);
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(verifyWindow); }
    });

    [Fact]
    public Task Install_progress_and_failures_route_tones_and_refuse_unconfirmed_preferred_name_without_handoff() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("update-install-tones");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(workspace);

        var installedVersion = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        using var fixture = new SignedReleaseFixture { Package = WpfTestHost.CreateValidVelopackFullPackage("9999.0.0") };
        var trust = UpdateTrust.Parse(fixture.Configuration());

        var feed = new ControlledFeed(_ => Task.FromResult(fixture.Sign(fixture.Manifest("9999.0.0"))));
        var transport = new ControlledTransport((_, _) => throw new HttpRequestException("Missing package"));
        var handoffCalled = false;
        var restartShouldFail = false;

        using var observer = new PhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: observer),
            chooseFolder: _ => choices.Dequeue(),
            loadUpdateTrust: () => trust,
            createReleaseFeed: (_, _) => feed,
            createUpdateTransport: _ => transport,
            createUpdateRestart: _ => new ControlledRestart((_, _, _) =>
            {
                handoffCalled = true;
                if (restartShouldFail) throw new InvalidOperationException("Simulated restart failure");
            }));
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var originalBytes = WorkspaceFixtures.Bytes(workspace);

            // 1. DownloadFailed -> warm amber dismissible.
            WpfTestHost.Click(window.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.CheckForUpdatesButton.IsEnabled &&
                window.NoticeSummary.Text.Contains("Update DownloadFailed:", StringComparison.Ordinal));
            AssertNoticeTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true,
                "Update DownloadFailed: Missing package");
            WpfTestHost.Click(window.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // 2. Package VerificationFailed (tampered bytes) -> warm amber dismissible.
            transport.Handler = (_, _) => Task.FromResult<Stream>(new MemoryStream("tampered bytes"u8.ToArray()));
            WpfTestHost.Click(window.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.CheckForUpdatesButton.IsEnabled &&
                window.OperationalNotice.Visibility == Visibility.Visible);
            AssertNoticeTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true,
                "Update VerificationFailed: Package bytes do not match the project-authorized size and SHA256.");

            // 3. Unconfirmed Preferred-name writing refused (LocalWorkBlocked) -> warm amber dismissible, zero handoff, bytes unchanged.
            transport.Handler = (_, _) => Task.FromResult<Stream>(new MemoryStream(fixture.Package, writable: false));
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Unconfirmed update entry";
            WpfTestHost.Click(window.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.CheckForUpdatesButton.IsEnabled &&
                window.UpdateGuidance.Text.Contains("local writing was NOT safely saved", StringComparison.Ordinal));
            AssertNoticeTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true, "Automatic update paused");
            Assert.Equal(Visibility.Visible, window.PreferredNameEditorPanel.Visibility);
            Assert.Equal("Unconfirmed update entry", window.PreferredName.Text);
            Assert.False(handoffCalled);
            WpfTestHost.AssertWorkspaceBytesUnchanged(workspace, originalBytes);
            WpfTestHost.Click(window.CancelPreferredNameButton);

            // 4. WaitingForLocalWork (held Favorite commit) -> soft-blue non-dismissible, then InstallFailed -> warm amber dismissible, cleared on UpToDate.
            restartShouldFail = true;
            observer.Hold("local-sqlite-commit");
            try
            {
                WpfTestHost.Click(window.FavoriteButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                WpfTestHost.Click(window.CheckForUpdatesButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.OperationalNotice.Visibility == Visibility.Visible &&
                    window.NoticeSummary.Text.Contains("Waiting for pending local saves", StringComparison.Ordinal));
                AssertNoticeTone(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder, false, "Waiting for pending local saves");
            }
            finally { observer.Release(); }

            await WpfTestHost.WaitUntilAsync(window, () =>
                window.CheckForUpdatesButton.IsEnabled &&
                window.NoticeSummary.Text.Contains("Update InstallFailed:", StringComparison.Ordinal));
            AssertNoticeTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, true,
                "Update InstallFailed: Simulated restart failure");

            feed.Handler = _ => Task.FromResult(fixture.Sign(fixture.Manifest(installedVersion)));
            WpfTestHost.Click(window.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.CheckForUpdatesButton.IsEnabled &&
                window.UpdateGuidance.Text.Contains("up to date", StringComparison.Ordinal));
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
        }
        finally
        {
            observer.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Update_handoff_waits_for_writing_admitted_during_its_yield_and_hands_off_exact_durable_sqlite_bytes(bool preferredName) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("update-yield-" + (preferredName ? "pref" : "note"));
        var folder = Path.Combine(host.Root, "workspace");
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(folder, """
            {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000002",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"avery@example.com","displayName":"Avery","managerEmail":null}]}
            """, seed => noteId = seed.CreatePersonNote("avery@example.com", "Continuing", "Before the update")!.Id);

        using var fixture = new SignedReleaseFixture { Package = WpfTestHost.CreateValidVelopackFullPackage("9999.0.0") };
        var trust = UpdateTrust.Parse(fixture.Configuration());
        var feedArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new ControlledFeed(async _ =>
        {
            feedArrived.TrySetResult();
            await feedRelease.Task;
            return fixture.Sign(fixture.Manifest("9999.0.0"));
        });
        var transport = new ControlledTransport((_, _) => Task.FromResult<Stream>(new MemoryStream(fixture.Package, writable: false)));

        string? handoffSqliteHash = null;
        var handoffObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqliteFile = Path.Combine(folder, "workspace.sqlite");
        using var commitGate = new PhaseGateObserver();

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate),
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock,
            loadUpdateTrust: () => trust,
            createReleaseFeed: (_, _) => feed,
            createUpdateTransport: _ => transport,
            createUpdateRestart: _ => new ControlledRestart((_, _, _) =>
            {
                handoffSqliteHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sqliteFile)));
                handoffObserved.TrySetResult();
            }));
        var windowClosed = false;
        window.Closed += (_, _) => windowClosed = true;

        var intercepted = false;
        var heldBeforeRelease = false;
        var noEarlyHandoff = false;
        var observedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enabledDescriptor = DependencyPropertyDescriptor.FromProperty(UIElement.IsEnabledProperty, typeof(FrameworkElement))!;
        Task<bool>? noteFlush = null;

        var listenerRegistered = false;
        EventHandler onImportEnabled = (_, _) =>
        {
            if (window.OpenImportButton.IsEnabled || intercepted) return;
            intercepted = true;
            _ = window.Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    commitGate.Hold("local-sqlite-commit");
                    if (preferredName) WpfTestHost.Click(window.SavePreferredNameButton);
                    else noteFlush = window.PersonNotes.FlushPendingDraftAsync();
                    await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                    await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

                    noEarlyHandoff = handoffSqliteHash is null;
                    heldBeforeRelease = commitGate.IsEntered && !commitGate.IsReleased;
                    observedDone.TrySetResult();
                }
                catch (Exception ex)
                {
                    observedDone.TrySetException(ex);
                }
                finally
                {
                    commitGate.Release();
                }
            }, DispatcherPriority.Normal);
        };

        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            if (!preferredName) window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;

            var finalWriting = preferredName
                ? "Explicit Preferred name queued in update yield"
                : "Final private writing queued in update yield";

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.CheckForUpdatesButton);
            await feedArrived.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            WpfTestHost.Click(window.OpenSettingsButton);

            if (preferredName)
            {
                WpfTestHost.Click(window.EditPreferredNameButton);
                window.PreferredName.Text = finalWriting;
            }
            else
            {
                window.PersonNotes.MarkdownEditor.Text = finalWriting;
            }

            Assert.True(window.OpenImportButton.IsEnabled);
            enabledDescriptor.AddValueChanged(window.OpenImportButton, onImportEnabled);
            listenerRegistered = true;

            feedRelease.TrySetResult();
            await observedDone.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await handoffObserved.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            if (noteFlush is not null) Assert.True(await noteFlush);
            await WpfTestHost.WaitUntilAsync(window, () => windowClosed);

            Assert.True(intercepted);
            Assert.True(heldBeforeRelease);
            Assert.True(noEarlyHandoff);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sqliteFile))), handoffSqliteHash);

            using var reopened = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reopened.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly));
            if (preferredName)
                Assert.Equal(finalWriting, reopened.GetRelationships("avery@example.com")!.Person.PreferredName);
            else
                Assert.Equal(finalWriting, reopened.GetPersonNotes("avery@example.com").Single(n => n.Id == noteId).Markdown);
        }
        finally
        {
            feedRelease.TrySetResult();
            commitGate.Release();
            if (listenerRegistered)
                enabledDescriptor.RemoveValueChanged(window.OpenImportButton, onImportEnabled);
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
