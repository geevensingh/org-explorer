using Microsoft.Extensions.Time.Testing;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyUpdateYield(Window window, string settings, HeldNotePublisher publisher)
    {
        VerifyUnconfirmedPreferredNameUpdate(window, settings);
        VerifyUpdateYieldPublication(window, settings, publisher, preferredName: false);
        VerifyUpdateYieldPublication(window, settings, publisher, preferredName: true);
        VerifyCompiledUpdateNotices(window.GetType(), settings);
    }

    private static void VerifyUnconfirmedPreferredNameUpdate(Window window, string settings)
    {
        var fixtureDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_UPDATE_FIXTURE")
            ?? throw new InvalidOperationException("The update drain requires the existing ephemeral trusted-update build.");
        var folder = Path.Combine(settings, "unconfirmed-name-workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(folder) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000004",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"avery@example.com","displayName":"Avery","managerEmail":null}]}
                """).Id))
                throw new InvalidOperationException("Unconfirmed name fixture failed: " + seed.Status);
        }
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible) Invoke("OpenSettingsButton");
        ChooseCompiledWorkspace(window, folder);
        PumpUntil(() => Control<TextBlock>("StatusText").Text == "Local SQLite Workspace opened.");
        var tree = Control<TreeView>("PeopleList");
        tree.RaiseEvent(new RoutedPropertyChangedEventArgs<object>(null!, tree.Items[0], TreeView.SelectedItemChangedEvent));
        var original = WorkspaceFixtures.Bytes(folder);
        using var configuration = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "trust.json")));
        var endpoint = new Uri(configuration.RootElement.GetProperty("manifestUrl").GetString()!);
        using var fixture = new SignedReleaseFixture();
        fixture.Key.ImportFromPem(File.ReadAllText(Path.Combine(fixtureDirectory, "ephemeral-private.pem")));
        fixture.Package = ControlledFullPackage("9999.0.0");
        File.WriteAllBytes(Path.Combine(fixtureDirectory, "package.nupkg"), fixture.Package);
        using var server = Task.Run(() => new LocalReleaseServer(
            () => fixture.Sign(fixture.Manifest("9999.0.0")), endpoint.Port)).GetAwaiter().GetResult();
        var feedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldResponse = feedRelease.Task;
        var handoff = Path.Combine(fixtureDirectory, "handoff.json");
        File.Delete(handoff);
        try
        {
            Invoke("OpenSettingsButton");
            Invoke("CheckForUpdatesButton");
            PumpUntil(() => server.RequestArrived.Task.IsCompleted);
            Invoke("OpenSettingsButton");
            Invoke("EditPreferredNameButton");
            Control<TextBox>("PreferredName").Text = "Unconfirmed update entry";
            feedRelease.TrySetResult();
            PumpUntil(() => Control<Button>("CheckForUpdatesButton").IsEnabled);
            if (!Control<TextBlock>("UpdateGuidance").Text.Contains("local writing was NOT safely saved", StringComparison.Ordinal) ||
                Control<FrameworkElement>("PreferredNameEditorPanel").Visibility != Visibility.Visible ||
                Control<TextBox>("PreferredName").Text != "Unconfirmed update entry" || File.Exists(handoff))
                throw new InvalidOperationException("The actual update command did not refuse unconfirmed Preferred-name writing without handoff.");
            AssertWorkspaceBytes(folder, original);
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            if (!reopened.OpenWorkspace(folder) || reopened.GetRelationships("avery@example.com")!.Person.PreferredName is not null)
                throw new InvalidOperationException("Update draining published an unconfirmed Preferred name.");
            Invoke("CancelPreferredNameButton");
        }
        finally { feedRelease.TrySetResult(); }
        Console.WriteLine("PASS: actual signed update command refuses unconfirmed Preferred-name writing, retains its entry and leaves durable bytes unchanged without handoff.");
    }

    private static void VerifyUpdateYieldPublication(Window window, string settings, HeldNotePublisher publisher, bool preferredName)
    {
        var fixtureDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_UPDATE_FIXTURE")
            ?? throw new InvalidOperationException("The update-yield experiment requires the existing ephemeral trusted-update build.");
        var folder = Path.Combine(settings, preferredName ? "preferred-name-workspace" : "workspace");
        publisher.Entered.Reset();
        publisher.Release.Reset();
        Guid noteId;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(folder) || !seed.ApplyImport(seed.PreviewImport("""
                    {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000002",
                     "observedAt":"2026-11-01T17:00:00Z","people":[
                     {"email":"avery@example.com","displayName":"Avery","managerEmail":null}]}
                    """).Id))
                throw new InvalidOperationException("Update-yield fixture failed: " + seed.Status);
            noteId = seed.CreatePersonNote("avery@example.com", "Continuing", "Before the update")!.Id;
        }
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible)
            Invoke("OpenSettingsButton");
        ChooseCompiledWorkspace(window, folder);
        PumpUntil(() => Control<TextBlock>("StatusText").Text == "Local SQLite Workspace opened.");
        var tree = Control<TreeView>("PeopleList");
        tree.RaiseEvent(new RoutedPropertyChangedEventArgs<object>(null!, tree.Items[0], TreeView.SelectedItemChangedEvent));
        var notes = Control<FrameworkElement>("PersonNotes");
        if (!preferredName) ((TabControl)notes.FindName("Views")).SelectedItem = notes.FindName("EditTab");
        var editor = preferredName ? Control<TextBox>("PreferredName") : (TextBox)notes.FindName("MarkdownEditor");
        var file = Path.Combine(folder, "workspace.sqlite");
        var finalWriting = preferredName ? "Explicit Preferred name queued in the update yield" : "Final private writing queued in the update yield";

        using var configuration = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "trust.json")));
        var endpoint = new Uri(configuration.RootElement.GetProperty("manifestUrl").GetString()!);
        using var fixture = new SignedReleaseFixture();
        fixture.Key.ImportFromPem(File.ReadAllText(Path.Combine(fixtureDirectory, "ephemeral-private.pem")));
        fixture.Package = ControlledFullPackage("9999.0.0");
        File.WriteAllBytes(Path.Combine(fixtureDirectory, "package.nupkg"), fixture.Package);
        using var server = Task.Run(() => new LocalReleaseServer(
            () => fixture.Sign(fixture.Manifest("9999.0.0")), endpoint.Port)).GetAwaiter().GetResult();
        var feedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldResponse = feedRelease.Task;
        var handoff = Path.Combine(fixtureDirectory, "handoff.json");
        File.Delete(handoff);

        var import = Control<Button>("OpenImportButton");
        var enabledProperty = DependencyPropertyDescriptor.FromProperty(UIElement.IsEnabledProperty, typeof(Button));
        var intercepted = false;
        var observed = false;
        var heldAtObservation = false;
        var bytesUnchanged = false;
        var updatePendingAtObservation = false;
        var noEarlyHandoff = false;
        var importBlockedAtObservation = false;
        Exception? experimentFailure = null;
        Task<bool>? noteSave = null;
        bool SavePending() => preferredName ? Control<TextBlock>("WorkflowActivity").Text != "Ready" :
            noteSave is { IsCompleted: false };
        EventHandler intercept = (_, _) =>
        {
            if (import.IsEnabled || intercepted) return;
            intercepted = true;
            // The real handoff disables Import before draining; Normal work runs at its first dispatcher yield.
            window.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    publisher.HoldNextNote = !preferredName;
                    publisher.HoldNextProfile = preferredName;
                    if (preferredName)
                        Invoke("SavePreferredNameButton");
                    else noteSave = (Task<bool>)notes.GetType().GetMethod("FlushPendingDraftAsync")!.Invoke(notes, null)!;
                    if (!publisher.Entered.Wait(TimeSpan.FromSeconds(5)))
                        throw new InvalidOperationException("The queued explicit name/note save did not reach the held local SQLite transaction.");
                }
                catch (Exception error) { experimentFailure = error; }
                window.Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        updatePendingAtObservation = !Control<Button>("CheckForUpdatesButton").IsEnabled;
                        noEarlyHandoff = !File.Exists(handoff);
                        importBlockedAtObservation = !Control<Button>("OpenImportButton").IsEnabled;
                        heldAtObservation = publisher.Entered.IsSet && !publisher.Release.IsSet && SavePending();
                        using var saved = OpenSmokeWorkspace(folder);
                        bytesUnchanged = preferredName
                            ? saved.GetRelationships("avery@example.com")!.Person.PreferredName is null
                            : saved.GetPersonNotes("avery@example.com").Single(note => note.Id == noteId).Markdown == "Before the update";
                    }
                    catch (Exception error) { experimentFailure = error; }
                    finally
                    {
                        observed = true;
                        publisher.Release.Set();
                    }
                }, DispatcherPriority.ContextIdle);
            }, DispatcherPriority.Normal);
        };
        enabledProperty.AddValueChanged(import, intercept);
        try
        {
            Invoke("OpenSettingsButton");
            Invoke("CheckForUpdatesButton");
            PumpUntil(() => server.RequestArrived.Task.IsCompleted);
            Invoke("OpenSettingsButton");
            if (preferredName) Invoke("EditPreferredNameButton");
            editor.Text = finalWriting;
            if (!preferredName) Invoke("OpenSettingsButton");
            feedRelease.TrySetResult();
            PumpUntil(() => observed);
            if (experimentFailure is not null) throw experimentFailure;
            PumpUntil(() => !SavePending() && Control<Button>("CheckForUpdatesButton").IsEnabled);
            if (noteSave is not null && !noteSave.GetAwaiter().GetResult() || !intercepted || !heldAtObservation ||
                !bytesUnchanged || !updatePendingAtObservation || !noEarlyHandoff || !importBlockedAtObservation)
                throw new InvalidOperationException("The experiment did not preserve the intended yield/local-commit barriers.");
        }
        finally
        {
            feedRelease.TrySetResult();
            publisher.Release.Set();
            enabledProperty.RemoveValueChanged(import, intercept);
            PumpUntil(() => !SavePending());
        }
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        if (!reopened.OpenWorkspace(folder)) throw new InvalidOperationException(reopened.Status);
        var durable = preferredName ? reopened.GetRelationships("avery@example.com")!.Person.PreferredName == finalWriting :
            reopened.GetPersonNotes("avery@example.com").Single(note => note.Id == noteId).Markdown == finalWriting;
        var handedOff = File.Exists(handoff);
        if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException("The update-yield experiment must never show a window or create its native handle.");
        Console.WriteLine($"UPDATE-YIELD: preferredName={preferredName}; intercepted={intercepted}; heldAtObservation={heldAtObservation}; " +
            $"bytesUnchangedBeforeRelease={bytesUnchanged}; updatePendingBeforeRelease={updatePendingAtObservation}; " +
            $"noEarlyHandoff={noEarlyHandoff}; finalWritingDurable={durable}; handoff={handedOff}; nativeHandle=0");
        if (!durable || !handedOff)
            throw new InvalidOperationException("The single update action must wait for the explicit name/note save admitted during its yield, then hand off the durable writing.");
        using var request = JsonDocument.Parse(File.ReadAllText(handoff));
        var hash = request.RootElement.GetProperty("workspaceFiles").GetProperty(Path.GetRelativePath(folder, file)).GetString();
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))) != hash)
            throw new InvalidOperationException("The installer boundary did not observe the final durable writing bytes.");
    }

    private static void VerifyCompiledUpdateNotices(Type windowType, string settingsRoot)
    {
        var fixtureDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_UPDATE_FIXTURE")
            ?? throw new InvalidOperationException("Compiled update-notice verification requires the build-time ephemeral trusted-update build.");
        var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        var packagePath = Path.Combine(fixtureDirectory, "package.nupkg");
        var workspace = Path.Combine(settingsRoot, "compiled-update-notices-workspace");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"39000000-0000-4000-8000-000000000009",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Update notice workspace seed failed: " + seed.Status);
        }

        using var configuration = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "trust.json")));
        var endpoint = new Uri(configuration.RootElement.GetProperty("manifestUrl").GetString()!);
        using var fixture = new SignedReleaseFixture();
        fixture.Key.ImportFromPem(File.ReadAllText(Path.Combine(fixtureDirectory, "ephemeral-private.pem")));
        var installedVersion = windowType.Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];

        string PrepareSettings(string name, bool checkOnStartup = true)
        {
            var dir = Path.Combine(settingsRoot, "upd-notices-" + name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                $$"""{"schemaVersion":1,"checkOnStartup":{{(checkOnStartup ? "true" : "false")}}}""");
            var wsSettings = new WorkspaceSettings(Path.Combine(dir, "workspace-settings.json"));
            using var prep = ApplicationWorkflow.CreateFileBacked();
            if (!wsSettings.OpenWorkspace(prep, workspace, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException(wsSettings.PreferenceError ?? prep.Status);
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            return dir;
        }

        LocalReleaseServer StartServer(Func<byte[]> response, int statusCode = 200) =>
            Task.Run(() => new LocalReleaseServer(response, endpoint.Port) { StatusCode = statusCode }).GetAwaiter().GetResult();

        try
        {
            // 1. Routine startup Checking... & UpToDate stay explicit in UpdateGuidance while keeping OperationalNotice Collapsed,
            // and manual RateLimited & Offline stay quiet in OperationalNotice.
            PrepareSettings("checking-uptodate-manual-quiet");
            using (var server = StartServer(() => fixture.Sign(fixture.Manifest(installedVersion))))
            {
                var holdFeed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                server.HoldResponse = holdFeed.Task;
                var quietWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                    [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                        (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
                try
                {
                    quietWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    PumpUntil(() => ((WorkspaceViewModel)((TreeView)quietWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                        ((FrameworkElement)quietWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                        server.RequestArrived.Task.IsCompleted &&
                        ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("Checking", StringComparison.Ordinal));
                    if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Routine startup update Checking... must NOT open OperationalNotice.");
                    holdFeed.TrySetResult();
                    PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.Ordinal));
                    if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("UpToDate check result must NOT open OperationalNotice.");

                    server.HoldResponse = null;
                    server.StatusCode = 429;
                    ((Button)quietWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("rate limited", StringComparison.OrdinalIgnoreCase));
                    if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Manual RateLimited check must keep OperationalNotice Collapsed.");

                    server.Dispose();
                    ((Button)quietWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((Button)quietWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)quietWindow.FindName("UpdateGuidance")).Text.Contains("offline", StringComparison.OrdinalIgnoreCase));
                    if (((FrameworkElement)quietWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Manual Offline check must keep OperationalNotice Collapsed.");
                }
                finally
                {
                    holdFeed.TrySetResult();
                    ClosePublishedCompiledWindow(quietWindow, awaitClosed: true);
                }
            }

            // 2. Automatic startup RateLimited and Offline keep OperationalNotice Collapsed while staying explicit in UpdateGuidance.
            PrepareSettings("startup-ratelimited");
            using (var rateLimitedServer = StartServer(() => fixture.Sign(fixture.Manifest(installedVersion)), statusCode: 429))
            {
                var rateWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                    [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                        (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
                try
                {
                    rateWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    PumpUntil(() => ((WorkspaceViewModel)((TreeView)rateWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                        ((FrameworkElement)rateWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                        ((Button)rateWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)rateWindow.FindName("UpdateGuidance")).Text.Contains("rate limited", StringComparison.OrdinalIgnoreCase));
                    var guidance = ((TextBlock)rateWindow.FindName("UpdateGuidance")).Text;
                    if (!guidance.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                        guidance.Contains("up to date", StringComparison.OrdinalIgnoreCase) ||
                        ((FrameworkElement)rateWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Automatic startup RateLimited must stay explicit in UpdateGuidance and Collapsed in OperationalNotice: " + guidance);
                }
                finally { ClosePublishedCompiledWindow(rateWindow, awaitClosed: true); }
            }

            PrepareSettings("startup-offline");
            var offlineWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                    (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
            try
            {
                offlineWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                PumpUntil(() => ((WorkspaceViewModel)((TreeView)offlineWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                    ((FrameworkElement)offlineWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                    ((Button)offlineWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                    ((TextBlock)offlineWindow.FindName("UpdateGuidance")).Text.Contains("offline", StringComparison.OrdinalIgnoreCase));
                var guidance = ((TextBlock)offlineWindow.FindName("UpdateGuidance")).Text;
                if (!guidance.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                    guidance.Contains("up to date", StringComparison.OrdinalIgnoreCase) ||
                    ((FrameworkElement)offlineWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Automatic startup Offline must stay explicit in UpdateGuidance and Collapsed in OperationalNotice: " + guidance);
            }
            finally { ClosePublishedCompiledWindow(offlineWindow, awaitClosed: true); }

            // 3. Startup VerificationFailed (attacker signature) & HTTP 500 Failed surface in warm amber dismissible with Settings closed,
            // re-surface on fresh check, and auto-clear on UpToDate.
            PrepareSettings("startup-verification-and-http500");
            using var attacker = new SignedReleaseFixture();
            using (var server = StartServer(() => attacker.Sign(attacker.Manifest("9999.0.0"))))
            {
                var verifyWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                    [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                        (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
                try
                {
                    verifyWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    PumpUntil(() => ((WorkspaceViewModel)((TreeView)verifyWindow.FindName("PeopleList")).DataContext).IsWorkspaceCurrent &&
                        ((FrameworkElement)verifyWindow.FindName("OpeningPanel")).Visibility == Visibility.Collapsed &&
                        ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("project signature is invalid", StringComparison.Ordinal));
                    if (((FrameworkElement)verifyWindow.FindName("SettingsPanel")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("SettingsPanel must stay closed after automatic Workspace reopen.");
                    AssertUnifiedNoticeState(verifyWindow, "ephemeral-startup-verification-failed",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                        "project signature is invalid");
                    ((Button)verifyWindow.FindName("DismissNoticeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Dismissing VerificationFailed must collapse OperationalNotice.");
                    if (!((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("project signature is invalid", StringComparison.Ordinal))
                        throw new InvalidOperationException("Dismissing OperationalNotice must not erase UpdateGuidance.");
                    ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility == Visibility.Visible);
                    AssertUnifiedNoticeState(verifyWindow, "ephemeral-verification-failed-resurfaced",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false,
                        "project signature is invalid");

                    server.StatusCode = 500;
                    ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)verifyWindow.FindName("NoticeSummary")).Text.Contains("HTTP 500", StringComparison.Ordinal));
                    AssertUnifiedNoticeState(verifyWindow, "ephemeral-http-500",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "HTTP 500");

                    server.StatusCode = 200;
                    server.Response = () => fixture.Sign(fixture.Manifest(installedVersion));
                    ((Button)verifyWindow.FindName("CheckForUpdatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((Button)verifyWindow.FindName("CheckForUpdatesButton")).IsEnabled &&
                        ((TextBlock)verifyWindow.FindName("UpdateGuidance")).Text.Contains("up to date", StringComparison.Ordinal));
                    if (((FrameworkElement)verifyWindow.FindName("OperationalNotice")).Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Subsequent UpToDate check must auto-clear prior update failure.");
                }
                finally { ClosePublishedCompiledWindow(verifyWindow, awaitClosed: true); }
            }

            // 4. Active install progress (WaitingForLocalWork -> soft blue non-dismissible) and install failures
            // (DownloadFailed, package VerificationFailed, LocalWorkBlocked, InstallFailed -> warm amber dismissible), cleared on UpToDate.
            PrepareSettings("install-progress-and-failures", checkOnStartup: false);
            fixture.Package = ControlledFullPackage("9999.0.0");
            using var observer = new SaveStatusObserver();
            using (var server = StartServer(() => fixture.Sign(fixture.Manifest("9999.0.0"))))
            {
                var installWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                    [ApplicationWorkflow.CreateFileBacked(fileObserver: observer), (Func<Window, string?>)(_ => workspace),
                        (Action<string>)(_ => { }), new FakeTimeProvider()], null)!;
                T Ctrl<T>(string name) where T : FrameworkElement => (T)installWindow.FindName(name);
                void ClickBtn(string name) => Ctrl<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try
                {
                    installWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    PumpUntil(() => ((WorkspaceViewModel)Ctrl<TreeView>("PeopleList").DataContext).IsWorkspaceCurrent &&
                        Ctrl<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                        Ctrl<TextBlock>("WorkflowActivity").Text == "Ready");
                    if (Ctrl<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("SettingsPanel must be closed.");

                    // DownloadFailed (missing controlled package.nupkg) -> warm amber dismissible!
                    File.Delete(packagePath);
                    ClickBtn("CheckForUpdatesButton");
                    PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                        Ctrl<TextBlock>("NoticeSummary").Text.Contains("DownloadFailed", StringComparison.Ordinal));
                    AssertUnifiedNoticeState(installWindow, "ephemeral-download-failed",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "DownloadFailed");
                    ClickBtn("DismissNoticeButton");
                    if (Ctrl<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Dismissing DownloadFailed must collapse OperationalNotice.");

                    // Package VerificationFailed (tampered package bytes) -> warm amber dismissible!
                    File.WriteAllBytes(packagePath, "tampered bytes"u8.ToArray());
                    ClickBtn("CheckForUpdatesButton");
                    PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                        Ctrl<TextBlock>("NoticeSummary").Text.Contains("VerificationFailed", StringComparison.Ordinal));
                    AssertUnifiedNoticeState(installWindow, "ephemeral-package-verification-failed",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "VerificationFailed");

                    // LocalWorkBlocked (unsubmitted Preferred-name draft with Settings closed) -> warm amber dismissible!
                    File.WriteAllBytes(packagePath, fixture.Package);
                    var model = (WorkspaceViewModel)Ctrl<TreeView>("PeopleList").DataContext;
                    var avery = model.ReportingRoots.Single().Reports.Single();
                    Ctrl<TreeView>("PeopleList").RaiseEvent(
                        new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));
                    ClickBtn("EditPreferredNameButton");
                    Ctrl<TextBox>("PreferredName").Text = "Blocking update draft";
                    ClickBtn("CheckForUpdatesButton");
                    PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                        Ctrl<TextBlock>("NoticeSummary").Text.Contains("Automatic update paused", StringComparison.Ordinal));
                    AssertUnifiedNoticeState(installWindow, "ephemeral-local-work-blocked",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "Automatic update paused");
                    ClickBtn("CancelPreferredNameButton");

                    // WaitingForLocalWork (real held local Favorite save) -> soft blue non-dismissible, then InstallFailed -> warm amber dismissible!
                    observer.Hold("local-sqlite-commit");
                    try
                    {
                        ClickBtn("FavoriteButton");
                        PumpUntil(() => observer.Entered.IsSet);
                        ClickBtn("CheckForUpdatesButton");
                        PumpUntil(() => Ctrl<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible &&
                            Ctrl<TextBlock>("NoticeSummary").Text.Contains("Waiting for pending local saves", StringComparison.Ordinal));
                        AssertUnifiedNoticeState(installWindow, "ephemeral-waiting-for-local-work-soft-blue",
                            UnifiedBlueBackground, UnifiedBlueBorder, expectDismiss: false, expectDetails: false,
                            "Waiting for pending local saves");
                    }
                    finally { observer.ClearHold(); }
                    PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                        Ctrl<TextBlock>("NoticeSummary").Text.Contains("InstallFailed", StringComparison.Ordinal));
                    AssertUnifiedNoticeState(installWindow, "ephemeral-install-failed-amber",
                        UnifiedAmberBackground, UnifiedAmberBorder, expectDismiss: true, expectDetails: false, "InstallFailed");

                    // Subsequent UpToDate check auto-clears InstallFailed!
                    server.Response = () => fixture.Sign(fixture.Manifest(installedVersion));
                    ClickBtn("CheckForUpdatesButton");
                    PumpUntil(() => Ctrl<Button>("CheckForUpdatesButton").IsEnabled &&
                        Ctrl<TextBlock>("UpdateGuidance").Text.Contains("up to date", StringComparison.Ordinal));
                    if (Ctrl<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Subsequent UpToDate check must clear prior InstallFailed notice.");
                }
                finally
                {
                    observer.ClearHold();
                    ClosePublishedCompiledWindow(installWindow, awaitClosed: true);
                }
            }

            Console.WriteLine("PASS: compiled ephemeral-trust update notice routing (quiet Checking/UpToDate/Offline/RateLimited, soft-blue WaitingForLocalWork, warm-amber VerificationFailed/HTTP 500/DownloadFailed/LocalWorkBlocked/InstallFailed) verified without runtime overrides or native windows.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings);
        }
    }
}
