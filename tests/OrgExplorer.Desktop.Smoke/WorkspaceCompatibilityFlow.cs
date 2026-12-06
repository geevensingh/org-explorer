using System.IO;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunWorkspaceCompatibilityFlow(string executable, string root)
    {
        HarnessRuntime.Run("native-workspace-opening", () => VerifyHostedWorkspaceOpening(executable, root));
        var workspace = Path.Combine(root, "current");
        WorkspaceFixtures.CopyCurrent(workspace);
        using var process = Launch(executable);
        try
        {
            var window = Window(process);
            Await(() => Status(window) == "Choose a Workspace.");
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "SettingsTitle", "OpenWorkspace");
                return !state["SettingsTitle"].Cached.IsOffscreen && state["OpenWorkspace"].Cached.IsEnabled;
            });
            ShowTechnicalSettings(window);
            var firstRun = ControlObservation.Capture(window, "WorkspacePath", "OpenWorkspace");
            if (firstRun["WorkspacePath"].Cached.Name != "No Workspace open")
                throw new InvalidOperationException("First-run Settings invented a current Workspace path.");
            if (!firstRun["OpenWorkspace"].Cached.IsEnabled)
                throw new InvalidOperationException("First launch did not leave usable Workspace-opening controls.");
            Await(() => Find(window, "SettingsGuidance").Current.Name.Contains("Settings"));
            AssertNoFakeUpdater(window);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace, "casey@example.com");
            AssertEverydayChrome(window);
            AssertSelectedPeopleRow(window, "casey@example.com");
            OpenPerson(window, "casey@example.com", "alex@example.com");
            Await(() => Find(window, "ProfileHeading").Current.Name == "Ave (Avery Example)");
            Await(() => Find(window, "FavoriteCount").Current.Name == "Favorites: 3");
            if (Find(window, "ToggleFavorite").Current.Name != "Unmark favorite")
                throw new InvalidOperationException("Current Workspace lost favorite state.");
            AssertProfileValue(window, "OfficeNumber", "0009C");
            AssertPhotoVisible(window);
            if (!Find(window, "DirectoryName").Current.Name.Contains("Avery Example"))
                throw new InvalidOperationException("Current profile lost its Directory name.");
            Click(window, "EditPreferredName");
            var entry = PreferredNameEntry(window);
            Set(entry, "PreferredName", "SQLite UI edit");
            Click(entry, "SavePreferredName");
            Await(() => Status(window) == "Saved locally.");
            AssertPreferredNameReading(window, "SQLite UI edit (Avery Example)", "Edit");
            var unsupported = Path.Combine(root, "future-readable-format");
            WorkspaceFixtures.CopyVersion(99, unsupported);
            var before = WorkspaceFixtures.Bytes(unsupported);
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, unsupported);
            Await(() => Status(window).Contains("does not migrate"));
            AssertOpeningFailureSettings(window, unsupported, "Checking location and format");
            CaptureVisualEvidence(window, "workspace-opening-manual-failure");
            SetSettingsVisible(window, false);
            var mutationState = "";
            try
            {
                Await(() =>
                {
                    var edit = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "EditPreferredName"));
                    var favorite = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "ToggleFavorite"));
                    mutationState = $"Preferred name: present={edit is not null}, enabled={edit?.Current.IsEnabled}; " +
                        $"Favorite: present={favorite is not null}, enabled={favorite?.Current.IsEnabled}.";
                    return edit?.Current.IsEnabled != true && favorite?.Current.IsEnabled != true;
                });
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException("Unsupported readable-file Workspace did not present disabled mutation controls. " +
                    mutationState, error);
            }
            if (HasObservedPersonIdentity(window))
                throw new InvalidOperationException("Unsupported readable-file Workspace fabricated a Person.");
            OpenImportView(window);
            if (Find(window, "ApplyImport").Current.IsEnabled)
                throw new InvalidOperationException("Incompatible external Workspace left Import application enabled.");
            ReturnToPeople(window);
            ShowTechnicalSettings(window);
            Await(() => Find(window, "SettingsGuidance").Current.Name.Contains("does not migrate") &&
                Find(window, "SettingsGuidance").Current.Name.Contains("empty folder"));
            AssertNoFakeUpdater(window);
            Click(window, "RetryWorkspace");
            Await(() => Status(window).Contains("does not migrate"));
            AssertWorkspaceBytes(unsupported, before);
            PickWorkspaceFolder(window, workspace);
            SetSettingsVisible(window, false);
            OpenPerson(window, "casey@example.com", "alex@example.com");
            AssertPreferredNameReading(window, "SQLite UI edit (Avery Example)", "Edit");
            Click(window, "EditPreferredName");
            entry = PreferredNameEntry(window);
            if (!Find(entry, "PreferredName").Current.IsEnabled || !Find(entry, "SavePreferredName").Current.IsEnabled)
                throw new InvalidOperationException("Validated Workspace did not restore explicit Preferred-name editing.");
            Click(entry, "CancelPreferredName");
            ClosePublishedWorkspace(process, workspace);
        }
        finally
        {
            StopApplication(process);
        }

        var legacyWorkspace = Path.Combine(root, "older-rejected");
        WorkspaceFixtures.CopyVersionOne(legacyWorkspace);
        var originals = WorkspaceFixtures.Bytes(legacyWorkspace);
        var directories = Directory.GetDirectories(legacyWorkspace, "*", SearchOption.AllDirectories).Order().ToArray();
        var recoveryWorkspace = Path.Combine(root, "supported-alternative");
        WorkspaceFixtures.CopyCurrent(recoveryWorkspace);
        using var recovery = Launch(executable);
        try
        {
            var window = Window(recovery);
            AwaitRestoredWorkspace(window, workspace, "avery@example.com");
            SetSettingsVisible(window, true);
            using (File.Open(Path.Combine(legacyWorkspace, "workspace.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                PickWorkspaceFolder(window, legacyWorkspace);
                Await(() => Status(window).Contains("does not migrate"));
                ShowTechnicalSettings(window);
                Await(() => Find(window, "SettingsGuidance").Current.Name.Contains("does not migrate"));
                SetSettingsVisible(window, false);
                var edit = window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "EditPreferredName"));
                if (edit?.Current.IsEnabled == true || HasObservedPersonIdentity(window))
                    throw new InvalidOperationException("Older Workspace falsely loaded a writable profile.");
                OpenImportView(window);
                if (Find(window, "ApplyImport").Current.IsEnabled)
                    throw new InvalidOperationException("Older Workspace enabled Import application.");
                ReturnToPeople(window);
                AssertWorkspaceBytes(legacyWorkspace, originals);
            }
            SetSettingsVisible(window, true);
            Click(window, "RetryWorkspace");
            Await(() => Status(window).Contains("does not migrate"));
            AssertWorkspaceBytes(legacyWorkspace, originals);
            if (File.Exists(Path.Combine(legacyWorkspace, ".workspace.lock")) ||
                !directories.SequenceEqual(Directory.GetDirectories(legacyWorkspace, "*", SearchOption.AllDirectories).Order()))
                throw new InvalidOperationException("Older Workspace rejection mutated its directories or lock.");
            SetSettingsVisible(window, true);
            PickWorkspaceFolder(window, recoveryWorkspace);
            AwaitRestoredWorkspace(window, recoveryWorkspace, "casey@example.com");
            OpenPerson(window, "casey@example.com", "alex@example.com");
            AssertProfileValue(window, "OfficeNumber", "0009C");
            ClosePublishedWorkspace(recovery, recoveryWorkspace);
        }
        finally
        {
            StopApplication(recovery);
        }
        RunStartupRecoveryFlow(executable, root, recoveryWorkspace);
        HarnessRuntime.Run("native-sqlite", () => RunLocalSqliteWorkspaceFlow(executable, root));
    }

    private static void RunStartupRecoveryFlow(string executable, string root, string workspace)
    {
        var moved = Path.Combine(root, "temporarily-moved");
        Directory.Move(workspace, moved);
        using (var retry = Launch(executable))
        {
            try
            {
                var window = Window(retry);
                AwaitStartupRecovery(window, workspace);
                if (Directory.Exists(workspace))
                    throw new InvalidOperationException("Startup recreated a missing Workspace.");
                AssertOpeningFailureSettings(window, workspace, "Checking location and format");
                CaptureVisualEvidence(window, "workspace-opening-startup-failure");
                Directory.Move(moved, workspace);
                Find(window, "RetryStartupWorkspace").SetFocus();
                Await(() => Find(window, "RetryStartupWorkspace").Current.HasKeyboardFocus);
                PressCopyKey(0x20);
                AwaitRestoredWorkspace(window, workspace, "avery@example.com");
                OpenPerson(window, "casey@example.com", "alex@example.com");
                Await(() => Find(window, "ProfileHeading").Current.Name == "Ave (Avery Example)");
                AssertProfileValue(window, "OfficeNumber", "0009C");
                AssertPreferredNameReading(window, "Ave (Avery Example)", "Edit");
                ClosePublishedWorkspace(retry, workspace);
            }
            finally { StopApplication(retry); }
        }

        Directory.Move(workspace, moved);
        var invalid = Path.Combine(root, "invalid-workspace");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "workspace.json"), "{invalid");
        var invalidBytes = WorkspaceFixtures.Bytes(invalid);
        using (var failedManual = Launch(executable))
        {
            try
            {
                var window = Window(failedManual);
                AwaitStartupRecovery(window, workspace);
                SetSettingsVisible(window, true);
                PickWorkspaceFolder(window, invalid);
                Await(() => Status(window).Contains("could not be opened"));
                AssertOpeningFailureSettings(window, invalid, "Checking location and format");
                var failure = Find(window, "WorkspaceStartupStatus").Current.Name;
                var preferencesPath = Path.Combine(
                    Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")!, "workspace-settings.json");
                var preferences = File.ReadAllBytes(preferencesPath);
                PickWorkspaceFolder(window, null, "ChooseAnotherWorkspace");
                Await(() =>
                {
                    var state = ControlObservation.Capture(window, "SettingsTitle", "WorkspaceStartupStatus");
                    return !state["SettingsTitle"].Cached.IsOffscreen &&
                        state["WorkspaceStartupStatus"].Cached.Name == failure;
                });
                if (!preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                    throw new InvalidOperationException("Cancelling recovery selection changed the remembered successful destination.");
                AssertWorkspaceBytes(invalid, invalidBytes);
                File.Delete(Path.Combine(invalid, "workspace.json"));
                File.WriteAllText(Path.Combine(invalid, "local-workspace.format"), "OrgExplorer local SQLite Workspace");
                var interruptedBytes = WorkspaceFixtures.Bytes(invalid);
                PrimaryClick(() => Find(window, "RetryStartupWorkspace"));
                AssertOpeningFailureSettings(window, invalid, "Reading and validating saved data");
                AssertWorkspaceBytes(invalid, interruptedBytes);
                Close(failedManual);
            }
            finally { StopApplication(failedManual); }
        }

        var alternate = Path.Combine(root, "alternate-workspace");
        WorkspaceFixtures.CopyCurrent(alternate);
        using (var choose = Launch(executable))
        {
            try
            {
                var window = Window(choose);
                AwaitStartupRecovery(window, workspace);
                if (Directory.Exists(workspace))
                    throw new InvalidOperationException("A failed manual attempt replaced the remembered Workspace.");
                SetSettingsVisible(window, true);
                PickWorkspaceFolder(window, alternate, "ChooseAnotherWorkspace");
                AwaitRestoredWorkspace(window, alternate, "casey@example.com");
                ClosePublishedWorkspace(choose, alternate);
            }
            finally { StopApplication(choose); }
        }
        using var reopened = Launch(executable);
        try
        {
            var window = Window(reopened);
            AwaitRestoredWorkspace(window, alternate, "casey@example.com");
            OpenPerson(window, "casey@example.com", "alex@example.com");
            Await(() => Find(window, "ProfileHeading").Current.Name == "Ave (Avery Example)");
            AssertProfileValue(window, "OfficeNumber", "0009C");
            AssertPreferredNameReading(window, "Ave (Avery Example)", "Edit");
            ClosePublishedWorkspace(reopened, alternate);
        }
        finally { StopApplication(reopened); }
    }

    private static void AwaitRestoredWorkspace(AutomationElement window, string workspace, string expectedEmail = "",
        Action<Func<bool>>? awaitState = null)
    {
        WorkspaceRestoration.AssertRestored(() => ObserveWorkspaceRestoration(window),
            Path.GetFullPath(workspace), awaitState ?? Await, expectedEmail);
    }

    private static WorkspaceRestoration.Observation ObserveWorkspaceRestoration(AutomationElement window)
    {
        var recovery = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceStartupStatus"));
        var noticeSummary = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "NoticeSummary"));
        var viewRecoveryVisible = noticeSummary is not null && !noticeSummary.Current.IsOffscreen &&
            (noticeSummary.Current.Name.Contains("remembered", StringComparison.OrdinalIgnoreCase) ||
             noticeSummary.Current.Name.Contains("no replacement was opened", StringComparison.OrdinalIgnoreCase));
        return new(Find(window, "WorkspaceChrome").Current.HelpText, Activity(window),
            Freshness(window), CurrentPersonEmail(window),
            viewRecoveryVisible ? false : recovery?.Current.IsOffscreen);
    }

    private static WorkspaceSettings ReadSmokeWorkspacePreferences()
    {
        var directory = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("Remembered reopening requires the fixture's isolated app-settings directory.");
        return new(Path.Combine(directory, "workspace-settings.json"));
    }

    private static void AwaitRememberedWorkspace(AutomationElement window, string workspace,
        WorkspaceSettings preferences, Action<Func<bool>> awaitState)
    {
        WorkspaceRestoration.AssertRemembered(() => ObserveWorkspaceRestoration(window),
            Path.GetFullPath(workspace), preferences, awaitState);
    }

    private static void AwaitUnavailableView(AutomationElement window, string workspace, string expectedEmail,
        params string[] ancestors)
    {
        Await(() => Find(window, "WorkspaceChrome").Current.HelpText == Path.GetFullPath(workspace) &&
            Activity(window) == "Ready" &&
            Freshness(window) == "Current validated local Workspace." &&
            CurrentPersonEmail(window) == expectedEmail &&
            !IsVisible(window, "WorkspaceStart") &&
            IsVisible(window, "OperationalNotice") &&
            IsVisible(window, "DismissNotice") &&
            Find(window, "NoticeSummary").Current.Name.Contains("unavailable or archived"));
        AssertSelectedPeopleRow(window, expectedEmail, ancestors);
        var startup = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceStartupStatus"));
        if (startup?.Current.IsOffscreen == false)
            throw new InvalidOperationException("A valid Workspace with unavailable selection falsely reported Workspace reopen failure.");
    }

    private static void AssertUnavailableRememberedNote(AutomationElement window, string workspace,
        RememberedView remembered, string preferencesPath, byte[] preferences,
        Dictionary<string, byte[]> writing, params string[] ancestors)
    {
        AwaitUnavailableView(window, workspace, remembered.PersonEmail, ancestors);
        foreach (var scope in new[] { "Person", "Team" })
        {
            var heading = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, scope + "NoteHeading"));
            if (!string.IsNullOrEmpty(heading?.Current.HelpText) ||
                IsVisible(window, scope + "NoteHeading") || IsVisible(window, scope + "NoteMarkdown"))
                throw new InvalidOperationException("Remembered-note recovery silently opened substitute owned writing.");
            AssertNoEmptyInvitation(window, scope);
        }
        if (ReadSmokeWorkspacePreferences().GetLastView(workspace) != remembered ||
            !preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
            throw new InvalidOperationException("Automatic remembered-Person recovery replaced the saved destination or other preferences.");
        AssertWorkspaceBytes(workspace, writing);
    }

    private static void AssertAutomaticImportContext(AutomationElement window, string preferences)
    {
        Await(() => IsVisible(window, "ImportPath") && IsVisible(window, "BackToPeople") && !IsVisible(window, "People"));
        var settings = new WorkspaceSettings(preferences);
        if (settings.PreferenceError is { } error) throw new InvalidOperationException(error);
        if (settings.GetLastView(Find(window, "WorkspaceChrome").Current.HelpText) is not null)
            throw new InvalidOperationException("Automatic Import selection published a remembered destination.");
    }

    private static void AssertSelectedPeopleRow(AutomationElement window, string email, params string[] ancestors)
    {
        Await(() => CurrentPersonEmail(window) == email && IsVisible(window, "Email") && IsVisible(window, "EditProfile"));
        var openedOverlay = IsVisible(window, "OpenPeople") && !IsVisible(window, "PeopleNavigation");
        if (openedOverlay) Click(window, "OpenPeople");
        AutomationElement? observedTree = null;
        var lastObservation = "No row observation completed.";
        try
        {
            ControlReadiness.AwaitSelectedHeader(() =>
            {
                var tree = observedTree = Find(window, "People");
                var row = tree.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, email));
                var treeOffscreen = tree.Current.IsOffscreen;
                lastObservation = $"treeOffscreen={treeOffscreen}; rowFound={row is not null}";
                if (treeOffscreen || row is null) return null;
                var rowOffscreen = row.Current.IsOffscreen;
                var selected = ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;
                var header = selected ? row.FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)) : null;
                lastObservation += $"; rowOffscreen={rowOffscreen}; selected={selected}; headerFound={header is not null}";
                return new ControlReadiness.SelectedRowHeader<AutomationElement>(rowOffscreen, selected, header);
            }, text =>
            {
                var offscreen = text.Current.IsOffscreen;
                var name = offscreen ? null : text.Current.Name;
                lastObservation += $"; headerOffscreen={offscreen}; headerName={name}";
                if (offscreen || string.IsNullOrEmpty(name)) return false;
                var tree = observedTree!;
                var viewport = tree.Current.BoundingRectangle;
                var header = text.Current.BoundingRectangle;
                lastObservation += $"; viewport={viewport}; headerBounds={header}";
                if (header.IsEmpty || header.Left < viewport.Left || header.Left >= viewport.Right ||
                    header.Top < viewport.Top || header.Bottom > viewport.Bottom) return false;
                var clickable = text.TryGetClickablePoint(out var point);
                lastObservation += $"; clickable={clickable}; point={point}";
                return clickable && tree.Current.BoundingRectangle.Contains(point);
            }, Await);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Selected People header was not ready for {email}: {lastObservation}", error);
        }
        foreach (var emailOfAncestor in ancestors)
        {
            var ancestor = Find(window, "People").FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, emailOfAncestor));
            if (ancestor is null ||
                ((ExpandCollapsePattern)ancestor.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState != ExpandCollapseState.Expanded)
                throw new InvalidOperationException("Automatic selection did not expand its reporting ancestors.");
        }
        if (openedOverlay)
        {
            Click(window, "OpenPeople");
            Await(() => !IsVisible(window, "PeopleNavigation"));
        }
    }

    private static void AssertRestoredNote(AutomationElement window, string scope, string id, string title)
    {
        if (!Guid.TryParse(id, out _)) throw new InvalidOperationException("The selected note did not expose its stable GUID.");
        Await(() => Find(window, scope + "NoteHeading").Current.HelpText == id &&
            Find(window, scope + "NoteHeading").Current.Name == title &&
            Find(window, scope + "NoteKind").Current.Name == "Other " + scope + " note");
        AssertNoteView(window, scope, editing: false);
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

    private static void AwaitStartupRecovery(AutomationElement window, string workspace)
    {
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "WorkspaceStartupStatus", "WorkspaceChrome", "WorkspacePath");
            return !state["WorkspaceStartupStatus"].Cached.IsOffscreen &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains(workspace) &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains("could not be reopened") &&
                state["WorkspaceChrome"].Cached.HelpText == "" &&
                state["WorkspacePath"].Cached.Name == "No Workspace open" &&
                Activity(window) == "Ready";
        });
        var recovery = ControlObservation.Capture(window, "People", "RetryStartupWorkspace", "ChooseAnotherWorkspace");
        var people = recovery.Contains("People") ? recovery["People"] : null;
        if (!recovery["RetryStartupWorkspace"].Cached.IsEnabled ||
            !recovery["ChooseAnotherWorkspace"].Cached.IsEnabled ||
            HasObservedPersonIdentity(window) ||
            people?.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)) is not null)
            throw new InvalidOperationException("Failed startup did not remain empty with actionable recovery controls.");
    }

    private static void AssertOpeningFailureSettings(AutomationElement window, string workspace, string step)
    {
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "SettingsTitle", "WorkspaceStartupStatus",
                "RetryStartupWorkspace", "ChooseAnotherWorkspace");
            return state.IsVisible("SettingsTitle") && state.IsVisible("WorkspaceStartupStatus") &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains(workspace) &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains("Failed step: " + step) &&
                state.IsVisible("RetryStartupWorkspace") && state["RetryStartupWorkspace"].Cached.IsEnabled &&
                state["RetryStartupWorkspace"].Cached.HasKeyboardFocus &&
                state.IsVisible("ChooseAnotherWorkspace") && state["ChooseAnotherWorkspace"].Cached.IsEnabled;
        });
        if (HasObservedPersonIdentity(window) || IsVisible(window, "WorkspaceOpening"))
            throw new InvalidOperationException("Failed opening retained a Person or the loading gate instead of Settings recovery.");
        if (IsVisible(window, "OperationalNotice") ||
            Find(window, "WorkspaceSaveStatus").Current.ItemStatus != "Warning")
            throw new InvalidOperationException("Failed opening displayed in Settings must not duplicate OperationalNotice and must show Warning save status.");
        var disclosure = ControlReadiness.AwaitPattern(() => Find(window, "WorkspaceOpeningFailureDetails"),
            control => control.Current.IsEnabled && !control.Current.IsOffscreen,
            control => (ExpandCollapsePattern)control.GetCurrentPattern(ExpandCollapsePattern.Pattern), Await);
        disclosure.Expand();
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "WorkspaceOpeningFailureEvidence");
            return state.IsVisible("WorkspaceOpeningFailureEvidence") &&
                state["WorkspaceOpeningFailureEvidence"].Cached.Name.Contains("Outcome: Failed") &&
                state["WorkspaceOpeningFailureEvidence"].Cached.Name.Contains("Current step: " + step);
        });
        disclosure.Collapse();
    }

    private static void AssertNoFakeUpdater(AutomationElement window)
    {
        _ = Find(window, "CheckForUpdates");
        if (string.IsNullOrWhiteSpace(Find(window, "UpdateGuidance").Current.Name) ||
            Find(window, "UpdateGuidance").Current.Name.Contains("up to date", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Settings fabricated an up-to-date result without an available verified feed.");
    }

    private static void AssertWorkspaceBytes(string root, Dictionary<string, byte[]> expected)
    {
        var actual = WorkspaceFixtures.Bytes(root);
        if (!expected.Keys.Order().SequenceEqual(actual.Keys.Order()))
            throw new InvalidOperationException("Incompatible Workspace created or removed files.");
        foreach (var (path, bytes) in expected)
            if (!bytes.AsSpan().SequenceEqual(actual[path]))
                throw new InvalidOperationException("Incompatible Workspace wrote " + path);
    }
}
