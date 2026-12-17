using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private const string ProfileSmokeInitialImport = """
        {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000001",
         "observedAt":"2026-11-01T17:00:00Z","people":[
         {"email":"avery@example.com","displayName":"Avery Example","alias":"avery","officeNumber":"007B",
          "department":"Research","jobTitle":"Research engineer","officeCountry":"Canada",
          "managerEmail":"morgan@example.com","photoPath":"avery.png"},
         {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
         {"email":"V-reference@example.com","displayName":"Vendor reference","managerEmail":"morgan@example.com"}]}
        """;

    private static void RunSmokeProfileAndPixels(string executable, string root)
    {
        var producer = Path.Combine(root, "producer");
        Directory.CreateDirectory(producer);
        CreatePhotoFixture(Path.Combine(producer, "avery.png"));
        var import = Path.Combine(producer, "import.json");
        File.WriteAllText(import, ProfileSmokeInitialImport);
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var link = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/profile";

        Process? process = null;
        try
        {
            process = Launch(executable);
            var window = Window(process);
            CaptureWindowIconEvidence(window, executable, "profile");
            if (!IsVisible(window, "SettingsTitle"))
                throw new InvalidOperationException("First launch did not present Settings.");

            // Settings keyboard focus
            SetSettingsVisible(window, false);
            var settings = Find(window, "OpenSettings");
            if (settings.Current.Name != "Settings" || !settings.Current.IsKeyboardFocusable)
                throw new InvalidOperationException("Settings lacks a meaningful, keyboard-accessible action.");
            settings.SetFocus();
            PressCopyKey(0x20);
            Await(() => Find(window, "OpenWorkspace").Current.HasKeyboardFocus);

            // Win32 Open Workspace folder picker: cancel then accept
            var preferencePath = Path.Combine(root, "app-settings", "workspace-settings.json");
            var beforePickerPref = File.Exists(preferencePath) ? File.ReadAllBytes(preferencePath) : null;
            PickWorkspaceFolder(window, null);
            Await(() => Find(window, "OpenWorkspace").Current.HasKeyboardFocus);
            if (File.Exists(preferencePath) != (beforePickerPref is not null) ||
                beforePickerPref is not null && !File.ReadAllBytes(preferencePath).SequenceEqual(beforePickerPref) ||
                Directory.GetFileSystemEntries(workspace).Length != 0)
                throw new InvalidOperationException("Cancelling the native picker changed preferences or initialized a Workspace.");
            PickWorkspaceFolder(window, workspace);
            AwaitRestoredWorkspace(window, workspace);
            AssertEverydayChrome(window);
            AssertImportHidden(window);

            // Import preview & apply
            OpenImportView(window);
            Set(window, "ImportPath", import);
            Click(window, "PreviewImport");
            Await(() => Find(window, "ApplyImport").Current.IsEnabled);
            if (!Find(window, "Preview").Current.Name.Contains("avery@example.com"))
                throw new InvalidOperationException("The real import preview omitted the new Person.");
            Click(window, "ApplyImport");
            Await(() => Status(window).Contains("Import applied"));
            ReturnToPeople(window);

            // Tree expand + Manager navigation
            OpenPerson(window, "morgan@example.com");
            AssertPhotoVisible(window);
            AssertProfileValue(window, "OfficeNumber", "007B");
            NavigateToManager(window, "morgan@example.com");
            SelectTreePerson(window, "avery@example.com");

            // OS clipboard copy + GetCursorInfo hand cursor + hover ToolTip + Win32 OpenClipboard lock rejection & retry
            var emailControl = Find(window, "Email");
            AssertCopyHint(window, emailControl, "avery@example.com");
            AssertPrimaryCopy(window, emailControl, "avery@example.com");
            AssertFocusedCopy(window, Find(window, "DepartmentValue"), "Research", 0x0D);
            AssertFocusedCopy(window, Find(window, "DepartmentValue"), "Research", 0x20);
            AssertKeyboardCopy(window, Find(window, "OfficeNumberValue"), "007B");
            AssertMouseCopy(window, Find(window, "OfficeNumberValue"), "007B");
            AwaitCopyFeedbackGone(window);

            BeginProfileEditing(window);
            Set(window, "OfficeNumber", "Retained clipboard-failure draft");
            System.Windows.Clipboard.SetText("Copy has not been invoked.");
            if (!OpenClipboard(IntPtr.Zero))
                throw new InvalidOperationException("The hosted clipboard-lock prerequisite failed: Win32 " + Marshal.GetLastWin32Error());
            try
            {
                PrimaryClick(() => Find(window, "Email"));
                Await(() =>
                {
                    var state = ControlObservation.Capture(window, "OperationalNotice", "NoticeSummary", "DismissNotice", "ProfileCopyFeedback", "ProfileEditingState");
                    return state.IsVisible("OperationalNotice") &&
                        state["NoticeSummary"].Cached.Name.Contains("Copy failed", StringComparison.Ordinal) &&
                        state.IsVisible("DismissNotice") && !state.IsVisible("ProfileCopyFeedback") &&
                        state.IsVisible("ProfileEditingState");
                });
                AssertValue(window, "OfficeNumber", "Retained clipboard-failure draft");
                Click(window, "DismissNotice");
                Await(() => !IsVisible(window, "OperationalNotice"));
                PrimaryClick(() => Find(window, "Email"));
                Await(() => IsVisible(window, "OperationalNotice") &&
                    Find(window, "NoticeSummary").Current.Name.Contains("Copy failed", StringComparison.Ordinal));
            }
            finally
            {
                if (!CloseClipboard())
                    throw new InvalidOperationException("The hosted clipboard lock could not be released.");
            }
            if (System.Windows.Clipboard.GetText() != "Copy has not been invoked.")
                throw new InvalidOperationException("Rejected clipboard copying replaced the sentinel.");
            CancelProfileEditing(window);
            AssertPrimaryCopy(window, Find(window, "Email"), "avery@example.com");
            Await(() => !IsVisible(window, "OperationalNotice"));

            // JPEG import + 3 representative marked photo PNGs via Win32 Choose photo picker + clear -> 144-DIP initials pixels
            CreateJpegFixture(Path.Combine(producer, "avery.jpg"));
            var photoImport = Path.Combine(producer, "photo-update.json");
            File.WriteAllText(photoImport, """
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000025",
                 "observedAt":"2026-11-02T17:00:00Z","people":[{"email":"avery@example.com","photoPath":"avery.jpg"}]}
                """);
            OpenImportView(window);
            Set(window, "ImportPath", photoImport);
            Click(window, "PreviewImport");
            Await(() => Find(window, "ApplyImport").Current.IsEnabled);
            Click(window, "ApplyImport");
            Await(() => Status(window).Contains("Import applied"));
            ReturnToPeople(window);
            AssertPhotoVisible(window);
            if (!Find(window, "PersonPhoto").Current.Name.Contains("image/jpeg"))
                throw new InvalidOperationException("Actual JPEG did not display on the profile.");

            PhotoCase[] fixtures =
            [
                new("landscape", 300, 150, 288, 144, MagentaPixel, MagentaPixel, YellowPixel, GreenPixel),
                new("portrait", 150, 300, 144, 288, RedPixel, BluePixel, MagentaPixel, MagentaPixel),
                new("small-landscape", 72, 36, 288, 144, MagentaPixel, MagentaPixel, YellowPixel, GreenPixel)
            ];
            foreach (var fixture in fixtures)
                CreateMarkedPhoto(Path.Combine(producer, fixture.Name + ".png"), fixture);

            var photoBounds = AssertPhotoCircle(window);
            foreach (var fixture in fixtures)
            {
                BeginProfileEditing(window);
                ChooseProfilePhoto(window, Path.Combine(producer, fixture.Name + ".png"));
                SaveProfileEditing(window);
                AssertMarkedPhoto(window, fixture);
            }
            BeginProfileEditing(window);
            StageProfilePhotoClear(window);
            SaveProfileEditing(window);
            AssertInitialsCircle(window, "AE", photoBounds);

            // Preferred-name popup: Escape dismissal + Save
            Click(window, "EditPreferredName");
            var entry = PreferredNameEntry(window);
            AssertValue(entry, "PreferredName", "Avery Example");
            Set(entry, "PreferredName", "Must not save");
            Find(entry, "PreferredName").SetFocus();
            Await(() => Find(entry, "PreferredName").Current.HasKeyboardFocus);
            PressCopyKey(0x1B);
            AssertPreferredNameReading(window, "", "Add preferred name");
            Click(window, "EditPreferredName");
            entry = PreferredNameEntry(window);
            Set(entry, "PreferredName", "Ave");
            PrimaryClick(() => Find(entry, "SavePreferredName"));
            AssertPreferredNameReading(window, "Ave (Avery Example)", "Edit");
            AssertInitialsCircle(window, "A", photoBounds);

            // Inline edit Save + close + reopen
            BeginProfileEditing(window);
            Set(window, "OfficeNumber", "0009C");
            Set(window, "JobTitle", "Principal engineer");
            Set(window, "LinkedInProfileUrl", link);
            SaveProfileEditing(window);
            AssertProfileValue(window, "OfficeNumber", "0009C");
            AssertProfileValue(window, "JobTitle", "Principal engineer");
            CloseLocalOnlyWorkspace(process);
            process.Dispose();
            process = null;
            Directory.Delete(producer, true);

            process = Launch(executable);
            window = Window(process);
            AwaitRestoredWorkspace(window, workspace, "avery@example.com");
            AssertPreferredNameReading(window, "Ave (Avery Example)", "Edit");
            AssertProfileValue(window, "OfficeNumber", "0009C");
            AssertProfileValue(window, "JobTitle", "Principal engineer");
            AssertProfileValue(window, "LinkedInProfileUrl", link);
            if (window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "OpenLinkedIn")) is not null)
                throw new InvalidOperationException("Separate OpenLinkedIn control must not exist.");
            AssertInitialsCircle(window, "A");
            if (listener.Pending()) throw new InvalidOperationException("Profile presentation fetched a remote link.");
            CloseLocalOnlyWorkspace(process);
            Console.WriteLine("PASS: smoke-profile-and-pixels (HICON + monitor capture, Win32 pickers, JPEG + 3 marked PNGs + initials pixels, clipboard/cursor/tooltip/OpenClipboard lock, Preferred name, inline edit + reopen).");
        }
        finally { if (process is not null) StopApplication(process); }
    }

    private static void OpenImportView(AutomationElement window)
    {
        var path = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "ImportPath"));
        if (path is not null && !path.Current.IsOffscreen) return;
        AwaitLocalWorkIdle(window);
        SetSettingsVisible(window, true);
        Click(window, "OpenImport");
        Await(() => !Find(window, "ImportPath").Current.IsOffscreen);
    }

    private static void ReturnToPeople(AutomationElement window)
    {
        Click(window, "BackToPeople");
        Await(() => !IsVisible(window, "ImportPath"));
        AssertImportHidden(window);
    }

    private static void AssertImportHidden(AutomationElement window)
    {
        var state = ControlObservation.Capture(window, "ImportPath", "ChooseImportFile", "PreviewImport", "Preview", "ApplyImport", "BackToPeople");
        foreach (var id in new[] { "ImportPath", "ChooseImportFile", "PreviewImport", "Preview", "ApplyImport", "BackToPeople" })
            if (state.IsVisible(id))
                throw new InvalidOperationException($"People view still displays Import control {id}.");
    }

    private static void ApplyReviewedHistoryImport(AutomationElement window)
    {
        OpenImportView(window);
        Click(window, "PreviewImport");
        Await(() => Find(window, "ApplyImport").Current.IsEnabled);
        Click(window, "ApplyImport");
        Await(() => Status(window).Contains("applied") || Status(window).Contains("no changes"));
        ReturnToPeople(window);
    }

    private static void BeginProfileEditing(AutomationElement window)
    {
        var request = new CacheRequest { TreeScope = TreeScope.Element };
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(AutomationElement.HasKeyboardFocusProperty);
        Click(window, "EditProfile");
        Await(() =>
        {
            var editor = Find(window, "DirectoryNameEditor").GetUpdatedCache(request).Cached;
            return editor.IsEnabled && !editor.IsOffscreen && editor.HasKeyboardFocus;
        });
    }

    private static void SaveProfileEditing(AutomationElement window)
    {
        var owner = CurrentPersonEmail(window);
        Click(window, "SaveProfile");
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "Email", "ProfileEditingState", "EditProfile");
            return state.Contains("Email") && state["Email"].Cached.Name == owner &&
                !state.IsVisible("ProfileEditingState") &&
                state.Contains("EditProfile") && state["EditProfile"].Cached.IsEnabled;
        });
        AwaitLocalWorkIdle(window);
    }

    private static void CancelProfileEditing(AutomationElement window)
    {
        Click(window, "CancelProfile");
        Await(() =>
        {
            var edit = Find(window, "EditProfile").Current;
            return edit.IsEnabled && edit.HasKeyboardFocus;
        });
    }

    private static void AssertProfileValue(AutomationElement window, string field, string expected)
    {
        Await(() =>
        {
            var value = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, field + "Value"));
            if (expected.Length == 0)
                return field is "JobTitle" ? value is null :
                    value is not null && value.Current.ControlType == ControlType.Text && value.Current.Name == "—";
            var expectedType = field is "LinkedInProfileUrl" ? ControlType.Hyperlink : ControlType.Text;
            return value is not null && value.Current.ControlType == expectedType && value.Current.Name == expected;
        });
    }

    private static void AssertPreferredNameReading(AutomationElement window, string expectedHeading, string action)
    {
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "DirectoryName", "ProfileHeading", "EditPreferredName");
            var heading = expectedHeading.Length == 0 ? state["DirectoryName"].Cached.Name : expectedHeading;
            return state["ProfileHeading"].Cached.Name == heading &&
                state["EditPreferredName"].Cached.Name == (action == "Edit" ? "Edit preferred name" : action) &&
                FindPreferredNameEntry(window) is null;
        });
    }

    private static AutomationElement? FindPreferredNameEntry(AutomationElement window)
    {
        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, "PreferredNameEntry");
        var entry = window.FindFirst(TreeScope.Descendants, condition);
        if (entry is not null && !entry.Current.IsOffscreen) return entry;
        foreach (AutomationElement root in AutomationElement.RootElement.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId)))
        {
            entry = root.FindFirst(TreeScope.Descendants, condition);
            if (entry is not null && !entry.Current.IsOffscreen) return entry;
        }
        return null;
    }

    private static AutomationElement PreferredNameEntry(AutomationElement window)
    {
        AutomationElement? entry = null;
        Await(() => (entry = FindPreferredNameEntry(window)) is not null);
        return entry!;
    }

    private static void AssertEverydayChrome(AutomationElement window)
    {
        Await(() =>
        {
            var ready = ControlObservation.Capture(window, "SearchQuery", "OpenSettings", "WorkspaceSaveStatus", "WorkspaceSyncStatus");
            return ready.IsVisible("SearchQuery") && ready.IsVisible("OpenSettings") &&
                ready.IsVisible("WorkspaceSaveStatus") && ready["WorkspaceSaveStatus"].Cached.ItemStatus == "Saved" &&
                ready.IsVisible("WorkspaceSyncStatus") && !string.IsNullOrWhiteSpace(ready["WorkspaceSyncStatus"].Cached.ItemStatus);
        });
        var toolbar = ControlObservation.Capture(window, "WorkspaceName", "SearchQuery", "WorkspaceSaveStatus", "WorkspaceSyncStatus",
            "OpenSettings", "WorkspacePath", "OpenWorkspace", "OpenImport");
        if (toolbar.Contains("WorkspaceName"))
            throw new InvalidOperationException("Everyday chrome must not display WorkspaceName.");
        var scale = DpiScale(window);
        var saveIcon = toolbar["WorkspaceSaveStatus"].Cached;
        var syncIcon = toolbar["WorkspaceSyncStatus"].Cached;
        if (saveIcon.IsKeyboardFocusable || syncIcon.IsKeyboardFocusable ||
            saveIcon.BoundingRectangle.Left < toolbar.Bounds("SearchQuery").Right - scale ||
            syncIcon.BoundingRectangle.Left < saveIcon.BoundingRectangle.Right - scale ||
            syncIcon.BoundingRectangle.Right > toolbar.Bounds("OpenSettings").Left + scale)
            throw new InvalidOperationException("WorkspaceSaveStatus and WorkspaceSyncStatus are out of order beside Settings.");
        foreach (var id in new[] { "WorkspacePath", "OpenWorkspace", "OpenImport" })
            if (toolbar.IsVisible(id))
                throw new InvalidOperationException($"Infrequent management still occupies everyday chrome: {id}.");
    }

    private static void AssertCopyHint(AutomationElement window, AutomationElement value, string expected)
    {
        HoverCopyValue(value);
        Await(() =>
        {
            var tooltip = FindCopyTooltip(window);
            return tooltip is not null && !tooltip.Current.IsOffscreen &&
                (tooltip.Current.Name == "Click to copy\n" + expected ||
                    tooltip.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty,
                        "Click to copy\n" + expected)) is not null);
        });
        AssertCopyCursor(true);
    }

    private static void AssertCopyFeedback(AutomationElement window, AutomationElement value)
    {
        var expected = value.Current.AutomationId switch
        {
            "Email" => "Email copied.",
            "DepartmentValue" => "Department copied.",
            "OfficeNumberValue" => "Office number copied.",
            _ => "copied."
        };
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "ProfileCopyFeedback");
            if (!state.IsVisible("ProfileCopyFeedback")) return false;
            var feedback = state["ProfileCopyFeedback"].Cached;
            var bounds = feedback.BoundingRectangle;
            return feedback.Name.Contains(expected, StringComparison.Ordinal) &&
                !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 && ScreenContrast(bounds) > 20;
        });
    }

    private static void AwaitCopyFeedbackGone(AutomationElement window)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.FeedbackExpiry);
        var lifetime = Stopwatch.StartNew();
        Await(() => !IsVisible(window, "ProfileCopyFeedback"));
        if (lifetime.Elapsed > TimeSpan.FromSeconds(3))
            throw new InvalidOperationException("Rendered copy confirmation did not disappear within three seconds.");
    }

    private static void AssertPrimaryCopy(AutomationElement window, AutomationElement value, string expected)
    {
        System.Windows.Clipboard.SetText("Copy has not been invoked.");
        PrimaryClick(() => value);
        AwaitCopiedText(expected);
        AssertCopyFeedback(window, value);
    }

    private static void AssertFocusedCopy(AutomationElement window, AutomationElement value, string expected, byte key)
    {
        value.SetFocus();
        Await(() => value.Current.HasKeyboardFocus);
        System.Windows.Clipboard.SetText("Copy has not been invoked.");
        PressCopyKey(key);
        AwaitCopiedText(expected);
        AssertCopyFeedback(window, value);
    }

    private static void AssertKeyboardCopy(AutomationElement window, AutomationElement value, string expected, string copyAction = "Copy value")
    {
        if (!value.Current.IsKeyboardFocusable)
            throw new InvalidOperationException($"{value.Current.AutomationId} does not accept keyboard focus.");
        value.SetFocus();
        Await(() => value.Current.HasKeyboardFocus);
        System.Windows.Clipboard.SetText("Copy has not been invoked.");
        PressCopyKey(0x5D);
        Await(() => AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.NameProperty, copyAction))) is not null);
        PressCopyKey(0x28);
        PressCopyKey(0x0D);
        AwaitCopiedText(expected);
        AssertCopyFeedback(window, value);
    }

    private static void AssertMouseCopy(AutomationElement window, AutomationElement value, string expected)
    {
        System.Windows.Clipboard.SetText("Copy has not been invoked.");
        var point = AwaitClickablePoint(() => value);
        if (!SetCursorPos((int)point.X, (int)point.Y))
            throw new InvalidOperationException("The hosted desktop could not right-click the profile value.");
        mouse_event(8, 0, 0, 0, 0);
        mouse_event(16, 0, 0, 0, 0);
        AutomationElement? copy = null;
        Await(() => (copy = AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.NameProperty, "Copy value")))) is not null);
        PrimaryClick(() => copy!);
        AwaitCopiedText(expected);
        AssertCopyFeedback(window, value);
    }
}
