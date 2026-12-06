using System.IO;
using System.Text.Json;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunUpdateSettingsFlow(string executable, string root)
    {
        var fixtureDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_UPDATE_FIXTURE")
            ?? throw new InvalidOperationException("Prepare an ephemeral embedded trust build using eng\\Run-CiLane.ps1 desktop. This scenario never bypasses production signature verification.");
        using var configuration = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "trust.json")));
        var endpoint = new Uri(configuration.RootElement.GetProperty("manifestUrl").GetString()!);
        using var fixture = new SignedReleaseFixture();
        fixture.Key.ImportFromPem(File.ReadAllText(Path.Combine(fixtureDirectory, "ephemeral-private.pem")));
        File.WriteAllBytes(Path.Combine(fixtureDirectory, "package.nupkg"), fixture.Package);
        using var server = new LocalReleaseServer(() => fixture.Sign(fixture.Manifest("9999.0.0")), endpoint.Port);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldResponse = held.Task;
        var workspace = Path.Combine(root, "workspace");
        WorkspaceFixtures.CopyCurrent(workspace);
        using (var process = Launch(executable))
        {
            try
            {
                var window = Window(process);
                ShowTechnicalSettings(window);
                Await(() => server.RequestArrived.Task.IsCompleted && Find(window, "UpdateGuidance").Current.Name.Contains("Checking"));
                if (IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("Routine startup update checking must stay inside Settings without opening OperationalNotice.");
                var startup = (TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern);
                if (startup.Current.ToggleState != ToggleState.On)
                    throw new InvalidOperationException("Startup update checks were not enabled by default.");
                if (Find(window, "CheckForUpdates").Current.IsEnabled)
                    throw new InvalidOperationException("A duplicate manual check was enabled during the in-flight startup request.");
                PickWorkspaceFolder(window, workspace);
                AwaitRestoredWorkspace(window, workspace, "casey@example.com");
                OpenPerson(window, "casey@example.com", "alex@example.com");
                Click(window, "EditPreferredName");
                var entry = PreferredNameEntry(window);
                AssertValue(entry, "PreferredName", "Ave");
                Await(() => Find(entry, "PreferredName").Current.HasKeyboardFocus);
                Set(entry, "PreferredName", "Editable during update check");
                Click(entry, "SavePreferredName");
                Await(() => Status(window) == "Saved locally.");
                AssertPreferredNameReading(window, "Editable during update check (Avery Example)", "Edit");
                SetSettingsVisible(window, true);
                if (!Find(window, "UpdateGuidance").Current.Name.Contains("Checking"))
                    throw new InvalidOperationException("The controlled pending feed did not remain pending during the local save.");
                if (IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("In-flight routine update checking must not open OperationalNotice.");
                held.SetResult();
                AwaitPackageVerificationFailure(window);
                startup.Toggle();
                AwaitStartupPreference(window, ToggleState.Off);
                SetSettingsVisible(window, false);
                ClosePublishedWorkspace(process, workspace);
            }
            finally { held.TrySetResult(); StopApplication(process); }
        }

        server.HoldResponse = null;
        var beforeReopen = server.Requests;
        using var reopened = Launch(executable);
        try
        {
            var window = Window(reopened);
            ShowTechnicalSettings(window);
            AwaitStartupPreference(window, ToggleState.Off);
            Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("No update availability has been checked"));
            if (((TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState != ToggleState.Off ||
                server.Requests != beforeReopen)
                throw new InvalidOperationException("The disabled startup preference did not survive the actual WPF reopen.");
            Click(window, "CheckForUpdates");
            AwaitPackageVerificationFailure(window);
            AssertSafeUpdateDrafts(window, workspace, fixtureDirectory, fixture, server);

            using var unknown = new SignedReleaseFixture();
            server.Response = () => unknown.Sign(unknown.Manifest("9999.0.0"), "unknown-downloaded-key");
            SetSettingsVisible(window, true);
            Click(window, "CheckForUpdates");
            AwaitUpdateFailure(window, "not an embedded trusted project key");
            server.Response = () => unknown.Sign(unknown.Manifest("9999.0.0"));
            Click(window, "CheckForUpdates");
            AwaitUpdateFailure(window, "project signature is invalid");
            server.Response = () =>
            {
                var manifest = fixture.Manifest("9999.0.0");
                manifest["channel"] = "beta";
                return fixture.Sign(manifest);
            };
            Click(window, "CheckForUpdates");
            AwaitUpdateFailure(window, "Unsupported update protocol");
            server.StatusCode = 429;
            Click(window, "CheckForUpdates");
            AwaitUpdateFailure(window, "rate limited", expectInfobar: false);
            server.Dispose();
            Click(window, "CheckForUpdates");
            AwaitUpdateFailure(window, "offline", expectInfobar: false);
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace, "avery@example.com");
            OpenPerson(window, "casey@example.com", "alex@example.com");
            AssertPreferredNameReading(window, "Editable during update check (Avery Example)", "Edit");
            Click(window, "EditPreferredName");
            var entry = PreferredNameEntry(window);
            AssertValue(entry, "PreferredName", "Editable during update check");
            Set(entry, "PreferredName", "Editable after update failure");
            Click(entry, "SavePreferredName");
            Await(() => Activity(window) == "Ready" &&
                Status(window) == "Saved locally.");
            AssertPreferredNameReading(window, "Editable after update failure (Avery Example)", "Edit");
            using (var saved = ApplicationWorkflow.CreateFileBacked())
            {
                if (!saved.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly) ||
                    saved.GetRelationships("avery@example.com")!.Person.PreferredName != "Editable after update failure" ||
                    !saved.CanSafelyClose)
                    throw new InvalidOperationException("The post-update-failure edit was not durably saved: " + saved.Status);
            }
            SetSettingsVisible(window, true);
            var startup = (TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern);
            startup.Toggle();
            AwaitStartupPreference(window, ToggleState.On);
            SetSettingsVisible(window, false);
            ClosePublishedWorkspace(reopened, workspace);
        }
        finally { StopApplication(reopened); }

        using (var rateLimitedFeed = new LocalReleaseServer(() => fixture.Sign(fixture.Manifest("9999.0.0")), endpoint.Port) { StatusCode = 429 })
        using (var rateLimitedStartup = Launch(executable))
        {
            try
            {
                var window = Window(rateLimitedStartup);
                Await(() => rateLimitedFeed.RequestArrived.Task.IsCompleted);
                ShowTechnicalSettings(window);
                AwaitUpdateFailure(window, "rate limited", expectInfobar: false);
                SetSettingsVisible(window, false);
                if (IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("Automatic startup RateLimited must keep OperationalNotice absent with Settings closed.");
                ClosePublishedWorkspace(rateLimitedStartup, workspace);
            }
            finally { StopApplication(rateLimitedStartup); }
        }

        using (var offlineStartup = Launch(executable))
        {
            try
            {
                var window = Window(offlineStartup);
                ShowTechnicalSettings(window);
                AwaitUpdateFailure(window, "offline", expectInfobar: false);
                SetSettingsVisible(window, false);
                if (IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("Automatic startup Offline must keep OperationalNotice absent with Settings closed.");
                ClosePublishedWorkspace(offlineStartup, workspace);
            }
            finally { StopApplication(offlineStartup); }
        }

        using var attacker = new SignedReleaseFixture();
        using var startupFeed = new LocalReleaseServer(() => attacker.Sign(attacker.Manifest("9999.0.0")), endpoint.Port);
        using var rejectedStartup = Launch(executable);
        try
        {
            var window = Window(rejectedStartup);
            Await(() => IsVisible(window, "OperationalNotice") &&
                IsVisible(window, "DismissNotice") &&
                Find(window, "NoticeSummary").Current.Name.Contains("project signature is invalid"));
            ShowTechnicalSettings(window);
            AwaitUpdateFailure(window, "project signature is invalid");
            if (((TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState != ToggleState.On)
                throw new InvalidOperationException("Re-enabled startup checks did not survive reopen.");
            SetSettingsVisible(window, false);
            ClosePublishedWorkspace(rejectedStartup, workspace);
        }
        finally { StopApplication(rejectedStartup); }
    }

    private static void AwaitStartupPreference(AutomationElement window, ToggleState expected)
    {
        var guidance = expected == ToggleState.On ? "Startup update checks are enabled." : "Startup update checks are disabled.";
        Await(() => ((TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == expected &&
            Find(window, "StartupUpdateStatus").Current.Name == guidance);
    }

    private static void AwaitPackageVerificationFailure(AutomationElement window)
    {
        Await(() => Find(window, "CheckForUpdates").Current.IsEnabled &&
            Find(window, "UpdateGuidance").Current.Name.Contains("VerificationFailed"));
        var message = Find(window, "UpdateGuidance").Current.Name;
        if (!message.Contains("No update is confirmed installed"))
            throw new InvalidOperationException("Automatic package consumption claimed an installation after invalid Velopack bytes.");
        Await(() => IsVisible(window, "OperationalNotice") &&
            IsVisible(window, "DismissNotice") &&
            Find(window, "NoticeSummary").Current.Name.Contains("VerificationFailed"));
    }

    private static void AssertSafeUpdateDrafts(AutomationElement window, string workspace, string fixtureDirectory,
        SignedReleaseFixture fixture, LocalReleaseServer server)
    {
        SetSettingsVisible(window, true);
        PickWorkspaceFolder(window, workspace);
        AwaitRestoredWorkspace(window, workspace, "avery@example.com");
        OpenPerson(window, "casey@example.com", "alex@example.com");
        Click(window, "NewPersonNote");
        Set(window, "PersonNoteTitle", "Automatic update writing");
        Set(window, "PersonNoteMarkdown", "Durable draft before update");
        AwaitLocalWorkIdle(window);
        var noteId = SmokeNoteId(workspace, "avery@example.com", "Automatic update writing");
        var noteFile = Path.Combine(workspace, "workspace.sqlite");
        var handoff = Path.Combine(fixtureDirectory, "handoff.json");
        File.Delete(handoff);
        fixture.Package = ControlledFullPackage("9999.0.0");
        File.WriteAllBytes(Path.Combine(fixtureDirectory, "package.nupkg"), fixture.Package);
        using (OrgExplorer.TestFixtures.WorkspaceFixtures.LockLocalStore(workspace))
        {
            Set(window, "PersonNoteMarkdown", "Retained failing update draft");
            Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
            SetSettingsVisible(window, true);
            Click(window, "CheckForUpdates");
            Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("Automatic update paused"));
            SetSettingsVisible(window, false);
            Await(() => IsVisible(window, "OperationalNotice") &&
                Find(window, "NoticeSummary").Current.Name.Contains("Automatic update paused"));
            AssertValue(window, "PersonNoteMarkdown", "Retained failing update draft");
            if (File.Exists(handoff))
                throw new InvalidOperationException("An unsaved real WPF draft reached the installer boundary.");
        }
        ReconcileSmokeLocalSaves(window);
        Click(window, "RetryPersonNoteSave");
        AwaitLocalWorkIdle(window);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldResponse = held.Task;
        SetSettingsVisible(window, true);
        Click(window, "CheckForUpdates");
        Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("Checking"));
        SetSettingsVisible(window, false);
        Set(window, "PersonNoteMarkdown", "Final private writing flushed before update");
        SetSettingsVisible(window, true);
        held.TrySetResult();
        server.HoldResponse = null;
        try { Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("Controlled installer process boundary")); }
        catch (TimeoutException error)
        {
            string State(string id) => window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, id))?.Current.Name ?? "<not exposed>";
            string durable;
            try
            {
                durable = ReadSmokePersonNote(workspace, noteId).Markdown == "Final private writing flushed before update"
                    ? "final writing saved" : "final writing absent";
            }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException)
            {
                durable = "note could not be read: " + readError.Message;
            }
            throw new TimeoutException("The update did not reach its controlled installer boundary. " +
                $"Update: {State("UpdateGuidance")}; activity: {State("WorkflowActivity")}; status: {State("Status")}; " +
                $"Person note: {State("PersonNoteStatus")}; selected note: {State("PersonNoteKind")}; " +
                $"durable note: {durable}; handoff present: {File.Exists(handoff)}.", error);
        }
        SetSettingsVisible(window, false);
        Await(() => IsVisible(window, "OperationalNotice") &&
            IsVisible(window, "DismissNotice") &&
            Find(window, "NoticeSummary").Current.Name.Contains("Controlled installer process boundary"));
        AssertValue(window, "PersonNoteMarkdown", "Final private writing flushed before update");
        using var request = JsonDocument.Parse(File.ReadAllText(handoff));
        if (request.RootElement.GetProperty("workspace").GetString() != workspace ||
            request.RootElement.GetProperty("version").GetString() != "9999.0.0")
            throw new InvalidOperationException("The update handoff lost the active Workspace or exact authorized version.");
        var expectedHash = request.RootElement.GetProperty("workspaceFiles")
            .GetProperty(Path.GetRelativePath(workspace, noteFile)).GetString();
        if (ReadSmokePersonNote(workspace, noteId).Markdown != "Final private writing flushed before update" ||
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(noteFile))) != expectedHash)
            throw new InvalidOperationException("The actual installer handoff preceded durable WPF draft publication.");
    }

    private static byte[] ControlledFullPackage(string version)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("geevensingh.OrgExplorer.nuspec").Open(), Encoding.UTF8))
                writer.Write($"""
                    <?xml version="1.0"?>
                    <package><metadata><id>geevensingh.OrgExplorer</id><version>{version}</version>
                    <authors>Fixture</authors><description>Never installed in desktop smoke</description></metadata></package>
                    """);
            using var executable = zip.CreateEntry("lib/net45/OrgExplorer.Desktop.exe").Open();
            executable.Write("Never executed."u8);
        }
        return output.ToArray();
    }

    private static void AwaitUpdateFailure(AutomationElement window, string expected, bool expectInfobar = true)
    {
        Await(() => Find(window, "UpdateGuidance").Current.Name.Contains(expected, StringComparison.OrdinalIgnoreCase));
        var status = Find(window, "UpdateGuidance").Current.Name;
        if (!status.Contains("unknown", StringComparison.OrdinalIgnoreCase) || status.Contains("up to date", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("is available", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A failed update check fabricated availability: " + status);
        if (expectInfobar)
        {
            Await(() => IsVisible(window, "OperationalNotice") &&
                IsVisible(window, "DismissNotice") &&
                Find(window, "NoticeSummary").Current.Name.Contains(expected, StringComparison.OrdinalIgnoreCase));
        }
        else if (IsVisible(window, "OperationalNotice"))
        {
            throw new InvalidOperationException("Offline or rate-limited update check unexpectedly opened OperationalNotice: " +
                Find(window, "NoticeSummary").Current.Name);
        }
    }
}
