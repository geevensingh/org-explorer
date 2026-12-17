using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using OrgExplorer.Desktop;
using OrgExplorer.Desktop.Smoke;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class WindowPlacementTests(WpfStaFixture sta)
{
    [Fact]
    public Task Default_restore_failure_is_a_dismissible_preference_notice() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-default-read");
        var path = Path.Combine(host.SettingsDirectory, "window-placement.json");
        File.WriteAllText(path, "invalid placement");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(1100, window.Width);
        Assert.Equal(900, window.Height);
        Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
        Assert.Contains("NOT restored", window.NoticeSummary.Text, StringComparison.Ordinal);
        Assert.Equal(Visibility.Visible, window.DismissNoticeButton.Visibility);
        WpfTestHost.Click(window.DismissNoticeButton);
        Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
        await WpfTestHost.SettleAsync();
        Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
        WpfTestHost.AssertInvisible(window);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Default_close_failure_is_retained_locally_and_visible_on_fresh_launch(bool nativeFailure) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-default-close");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 100;
        first.Top = 80;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var path = Path.Combine(host.SettingsDirectory, "window-placement.json");
        var previous = File.ReadAllBytes(path);
        var failed = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailCapture = nativeFailure });
        failed.Left = 200;
        if (nativeFailure)
            await WpfTestHost.CloseWindowCleanlyAsync(failed);
        else
        {
            using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await WpfTestHost.CloseWindowCleanlyAsync(failed);
        }
        Assert.True(failed.IsClosedForTest);
        Assert.Equal(previous, File.ReadAllBytes(path));
        var evidencePath = Path.Combine(host.SettingsDirectory, "window-placement-failure.txt");
        var evidence = File.ReadAllText(evidencePath);
        var expected = nativeFailure ? "NOT captured" : "NOT saved";
        Assert.Contains(expected, evidence, StringComparison.Ordinal);
        Assert.Contains(nativeFailure ? "(Win32Exception, 0x00000005)" : "(UnauthorizedAccessException, 0x80070005)",
            evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Root, evidence, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GetWindowPlacement failed.", evidence, StringComparison.Ordinal);
        Assert.True(new FileInfo(evidencePath).Length < 2048);
        Assert.Empty(Directory.EnumerateFiles(host.SettingsDirectory, "*.pending"));

        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(100, reopened.Left);
        Assert.Contains(expected, reopened.NoticeSummary.Text, StringComparison.Ordinal);
        Assert.Equal(Visibility.Visible, reopened.OperationalNotice.Visibility);
        WpfTestHost.Click(reopened.DismissNoticeButton);
        Assert.Equal(Visibility.Collapsed, reopened.OperationalNotice.Visibility);
        Assert.Equal(evidence, File.ReadAllText(evidencePath));
        await WpfTestHost.CloseWindowCleanlyAsync(reopened);
        Assert.False(File.Exists(evidencePath));
        var healthy = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(Visibility.Collapsed, healthy.OperationalNotice.Visibility);
        WpfTestHost.AssertInvisible(healthy);
    });

    [Fact]
    public Task Fresh_launch_preserves_retained_close_notice_alongside_current_restore_failure() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-combined-failures");
        var failed = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailCapture = true });
        await WpfTestHost.CloseWindowCleanlyAsync(failed);
        var evidencePath = Path.Combine(host.SettingsDirectory, "window-placement-failure.txt");
        var evidence = File.ReadAllBytes(evidencePath);
        File.WriteAllText(Path.Combine(host.SettingsDirectory, "window-placement.json"), "invalid placement");

        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(1100, reopened.Width);
        Assert.Equal(900, reopened.Height);
        Assert.Equal(Visibility.Visible, reopened.OperationalNotice.Visibility);
        Assert.Contains("Previous close: Window placement was NOT captured", reopened.NoticeSummary.Text, StringComparison.Ordinal);
        Assert.Contains("Window placement was NOT restored", reopened.NoticeSummary.Text, StringComparison.Ordinal);
        Assert.Equal(Visibility.Visible, reopened.DismissNoticeButton.Visibility);
        WpfTestHost.Click(reopened.DismissNoticeButton);
        Assert.Equal(Visibility.Collapsed, reopened.OperationalNotice.Visibility);
        await WpfTestHost.SettleAsync();
        Assert.Equal(Visibility.Collapsed, reopened.OperationalNotice.Visibility);
        Assert.Equal(evidence, File.ReadAllBytes(evidencePath));
        WpfTestHost.AssertInvisible(reopened);
    });

    [Fact]
    public Task Default_native_restore_failure_uses_notice_and_keeps_startup_defaults() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-default-native");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 100;
        first.Top = 80;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailRestore = true });
        Assert.Equal(1100, reopened.Width);
        Assert.Equal(900, reopened.Height);
        Assert.Equal(WindowState.Normal, reopened.WindowState);
        Assert.Equal(Visibility.Visible, reopened.OperationalNotice.Visibility);
        Assert.Contains("NOT restored", reopened.NoticeSummary.Text, StringComparison.Ordinal);
        WpfTestHost.Click(reopened.DismissNoticeButton);
        Assert.Equal(Visibility.Collapsed, reopened.OperationalNotice.Visibility);
        WpfTestHost.AssertInvisible(reopened);
    });

    [Fact]
    public Task Failure_evidence_write_failure_is_explicit_and_does_not_block_completed_close() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-default-sink");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailCapture = true });
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var evidencePath = Path.Combine(host.SettingsDirectory, "window-placement-failure.txt");
        var previous = File.ReadAllBytes(evidencePath);
        var failed = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailCapture = true });
        var previousError = Console.Error;
        using var errors = new StringWriter();
        try
        {
            Console.SetError(errors);
            using var locked = new FileStream(evidencePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await WpfTestHost.CloseWindowCleanlyAsync(failed);
            Assert.True(failed.IsClosedForTest);
            Assert.Contains("evidence was NOT retained", failed.NoticeSummary.Text, StringComparison.Ordinal);
            Assert.Contains("evidence was NOT retained", errors.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(host.Root, errors.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally { Console.SetError(previousError); }
        Assert.Equal(previous, File.ReadAllBytes(evidencePath));
        Assert.Empty(Directory.EnumerateFiles(host.SettingsDirectory, "*.pending"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void First_display_assertion_rejects_default_geometry_even_with_correct_saved_normal_bounds(bool maximized)
    {
        var normal = new Rect(40, 40, 820, 620);
        var expected = new WindowPlacementFrame(normal,
            maximized ? new Rect(-8, -8, 1040, 784) : normal, maximized, false);
        var first = expected with { DisplayBounds = new Rect(0, 0, 1100, 900) };
        Assert.Throws<InvalidOperationException>(() => first.AssertMatches(expected));
    }

    [Theory]
    [InlineData(1100, 900)]
    [InlineData(820, 620)]
    public Task First_run_compiled_Settings_allows_smoke_close_and_real_placement_reopen(double width, double height) =>
        sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-first-run-readiness");
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        await WpfTestHost.SettleAsync();
        window.Left = 40;
        window.Top = 40;
        window.Width = width;
        window.Height = height;
        WpfTestHost.Layout(window, width, height);

        bool InVisibleContent(FrameworkElement control)
        {
            for (DependencyObject? current = control; current is not null && current != window;
                current = LogicalTreeHelper.GetParent(current))
                if (current is UIElement element && element.Visibility != Visibility.Visible) return false;
            return control.ActualWidth > 0 && control.ActualHeight > 0;
        }
        var controls = WpfTestHost.LogicalDescendants(window).OfType<FrameworkElement>()
            .Where(InVisibleContent)
            .Select(UIElementAutomationPeer.CreatePeerForElement)
            .OfType<AutomationPeer>()
            .Where(peer => peer.GetAutomationId().Length > 0)
            .GroupBy(peer => peer.GetAutomationId())
            .ToDictionary(group => group.Key, group =>
            {
                var peer = group.First();
                return new ControlReadiness.LocalWorkControl(peer.GetName(), true, peer.IsEnabled(), peer.GetItemStatus());
            });
        Assert.Equal("Settings", controls["SettingsTitle"].Name);
        Assert.Equal("Workspace save status: No Workspace open", controls["WorkspaceSaveStatus"].Name);
        Assert.False(controls.ContainsKey("Email"));
        Assert.False(controls.ContainsKey("WorkspaceStart"));
        Assert.True(ControlReadiness.IsLocalWorkIdle(AutomationProperties.GetItemStatus(window),
            AutomationProperties.GetHelpText(window), id => controls.GetValueOrDefault(id)),
            "Ordinary placement close must accept the actual first-run Settings controls.");
        await WpfTestHost.CloseWindowCleanlyAsync(window);

        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(40, reopened.Left);
        Assert.Equal(40, reopened.Top);
        Assert.Equal(width, reopened.Width);
        Assert.Equal(height, reopened.Height);
        WpfTestHost.AssertInvisible(reopened);
    });

    [Fact]
    public Task Completed_close_restores_normal_bounds_from_real_user_local_file() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement");
        var native = new InvisiblePlacementNative();
        var window = host.CreateWindow(placementNative: native);
        Assert.Equal(1100, window.Width);
        Assert.Equal(900, window.Height);
        window.Left = 120;
        window.Top = 80;
        window.Width = 820;
        window.Height = 620;
        await WpfTestHost.CloseWindowCleanlyAsync(window);

        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(120, reopened.Left);
        Assert.Equal(80, reopened.Top);
        Assert.Equal(820, reopened.Width);
        Assert.Equal(620, reopened.Height);
        Assert.Equal(WindowState.Normal, reopened.WindowState);
        Assert.True(File.Exists(Path.Combine(host.SettingsDirectory, "window-placement.json")));
        Assert.False(reopened.IsVisible);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Reopen_retains_normal_bounds_and_last_nonminimized_state(bool maximized, bool minimized) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-state");
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        window.Left = 180;
        window.Top = 100;
        window.Width = 900;
        window.Height = 700;
        if (maximized) window.WindowState = WindowState.Maximized;
        if (minimized) window.WindowState = WindowState.Minimized;
        await WpfTestHost.CloseWindowCleanlyAsync(window);

        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(maximized ? WindowState.Maximized : WindowState.Normal, reopened.WindowState);
        reopened.WindowState = WindowState.Normal;
        Assert.Equal(180, reopened.Left);
        Assert.Equal(100, reopened.Top);
        Assert.Equal(900, reopened.Width);
        Assert.Equal(700, reopened.Height);
    });

    [Fact]
    public Task Removed_monitor_and_changed_DPI_recover_reachable_bounds_with_current_minimums() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-display");
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        window.Left = 2500;
        window.Top = 200;
        window.Width = 800;
        window.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(window);

        var native = new InvisiblePlacementNative
        {
            Displays = [new(new Rect(40, 30, 1200, 900), 144)]
        };
        var reopened = host.CreateWindow(placementNative: native);
        Assert.Equal(40, reopened.Left);
        Assert.Equal(30, reopened.Top);
        Assert.Equal(1200, reopened.Width);
        Assert.Equal(900, reopened.Height);
        Assert.Equal(WindowState.Normal, reopened.WindowState);
    });

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":2,"left":1,"top":2,"width":800,"height":600,"dpi":96,"maximized":false}""")]
    [InlineData("""{"schemaVersion":1,"left":1,"top":2,"width":0,"height":600,"dpi":96,"maximized":false}""")]
    [InlineData("""{"schemaVersion":1,"left":1,"top":2,"width":800,"height":600,"dpi":0,"maximized":false}""")]
    public Task Invalid_preference_retains_defaults_with_nonblocking_diagnostics(string content) => sta.RunAsync(() =>
    {
        using var host = new WpfTestHost("placement-invalid");
        File.WriteAllText(Path.Combine(host.SettingsDirectory, "window-placement.json"), content);
        var diagnostics = new List<string>();
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative(), placementDiagnostic: diagnostics.Add);
        Assert.Equal(1100, window.Width);
        Assert.Equal(900, window.Height);
        Assert.Equal(700, window.MinWidth);
        Assert.Equal(500, window.MinHeight);
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.Contains(diagnostics, message => message.Contains("NOT restored", StringComparison.Ordinal));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Native_restore_failure_rolls_back_partial_placement_and_diagnoses_failure() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-native");
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        window.Left = 120;
        window.Top = 80;
        window.Width = 820;
        window.Height = 620;
        await WpfTestHost.CloseWindowCleanlyAsync(window);
        var diagnostics = new List<string>();
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailRestore = true },
            placementDiagnostic: diagnostics.Add);
        Assert.Equal(1100, reopened.Width);
        Assert.Equal(900, reopened.Height);
        Assert.Equal(WindowState.Normal, reopened.WindowState);
        Assert.Contains(diagnostics, message => message.Contains("NOT restored", StringComparison.Ordinal));
    });

    [Fact]
    public Task Genuine_read_and_write_failures_do_not_block_close_or_replace_durable_preference() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-io");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 100;
        first.Top = 90;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var path = Path.Combine(host.SettingsDirectory, "window-placement.json");
        var before = File.ReadAllBytes(path);
        var diagnostics = new List<string>();
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var window = host.CreateWindow(placementNative: new InvisiblePlacementNative(), placementDiagnostic: diagnostics.Add);
            Assert.Equal(1100, window.Width);
            window.Left = 200;
            window.Top = 100;
            await WpfTestHost.CloseWindowCleanlyAsync(window);
            Assert.True(window.IsClosedForTest);
            Assert.Contains(diagnostics, message => message.Contains("NOT restored", StringComparison.Ordinal));
            Assert.Contains(diagnostics, message => message.Contains("NOT saved", StringComparison.Ordinal));
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(host.SettingsDirectory, "*.pending"));
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(100, reopened.Left);
        Assert.Equal(800, reopened.Width);
    });

    [Fact]
    public Task Pending_and_cancelled_guarded_close_preserve_writing_and_previous_placement() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-guard");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 100;
        first.Top = 80;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var preference = Path.Combine(host.SettingsDirectory, "window-placement.json");
        var previous = File.ReadAllBytes(preference);
        var path = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(path);
        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), placementNative: new InvisiblePlacementNative());
        await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
        WpfTestHost.SelectTreePerson(window, "morgan@example.com");
        WpfTestHost.Click(window.EditProfileButton);
        window.Department.Text = "Retain this writing";
        window.Left = 220;
        window.Top = 140;
        window.Width = 900;
        window.Height = 700;
        window.Close();
        await WpfTestHost.SettleAsync();
        Assert.False(window.IsClosedForTest);
        Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);
        Assert.Equal(previous, File.ReadAllBytes(preference));
        WpfTestHost.Click(window.CancelExitButton);
        await WpfTestHost.SettleAsync();
        Assert.Equal("Retain this writing", window.Department.Text);
        Assert.Equal(previous, File.ReadAllBytes(preference));
        WpfTestHost.Click(window.CancelProfileButton);
        window.Close();
        await WpfTestHost.WaitUntilAsync(window, () => window.IsClosedForTest);
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(220, reopened.Left);
        Assert.Equal(140, reopened.Top);
        Assert.Equal(900, reopened.Width);
        using var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
        Assert.Null(workflow.GetRelationships("morgan@example.com")!.Person.Department);
        Assert.DoesNotContain(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories),
            file => Path.GetFileName(file).StartsWith("window-placement", StringComparison.Ordinal));
    });

    [Fact]
    public Task Preference_is_per_local_settings_owner_and_preserves_unrelated_settings() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-owner");
        var firstOwner = host.SettingsDirectory;
        var workspacePreference = Path.Combine(firstOwner, "workspace-settings.json");
        File.WriteAllText(workspacePreference, """{"schemaVersion":1,"lastWorkspacePath":"C:\\unused-workspace"}""");
        var workspaceBytes = File.ReadAllBytes(workspacePreference);
        var updatePreference = Path.Combine(firstOwner, "update-settings.json");
        var updateBytes = File.ReadAllBytes(updatePreference);
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 100;
        first.Top = 80;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        Assert.Equal(workspaceBytes, File.ReadAllBytes(workspacePreference));
        Assert.Equal(updateBytes, File.ReadAllBytes(updatePreference));

        host.UseSettingsDirectory(Path.Combine(host.Root, "other-user-local-settings"));
        var other = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(1100, other.Width);
        other.Left = 300;
        other.Top = 200;
        other.Width = 1000;
        other.Height = 700;
        await WpfTestHost.CloseWindowCleanlyAsync(other);
        host.UseSettingsDirectory(firstOwner);
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(100, reopened.Left);
        Assert.Equal(800, reopened.Width);
    });

    [Theory]
    [InlineData(100, 100, 3000, 700, 100, 100, 3000, 700)]
    [InlineData(100, 20, 3000, 700, 0, 40, 1920, 700)]
    [InlineData(2100, 100, 800, 600, 2100, 100, 800, 600)]
    [InlineData(-100, -100, 200, 100, 0, 40, 700, 500)]
    [InlineData(1700, 900, 800, 600, 1920, 440, 800, 600)]
    public Task Current_work_areas_preserve_secondary_placement_or_recover_clipped_bounds(
        double left, double top, double width, double height,
        double expectedLeft, double expectedTop, double expectedWidth, double expectedHeight) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-areas");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = left;
        first.Top = top;
        first.Width = width;
        first.Height = height;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var native = new InvisiblePlacementNative
        {
            Displays = [new(new Rect(0, 40, 1920, 1040), 96), new(new Rect(1920, 0, 1920, 1040), 96)]
        };
        var reopened = host.CreateWindow(placementNative: native);
        Assert.Equal(expectedLeft, reopened.Left);
        Assert.Equal(expectedTop, reopened.Top);
        Assert.Equal(expectedWidth, reopened.Width);
        Assert.Equal(expectedHeight, reopened.Height);
    });

    [Fact]
    public Task Failed_native_capture_does_not_save_or_block_close() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-capture");
        var diagnostics = new List<string>();
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative { FailCapture = true },
            placementDiagnostic: diagnostics.Add);
        await WpfTestHost.CloseWindowCleanlyAsync(window);
        Assert.True(window.IsClosedForTest);
        Assert.False(File.Exists(Path.Combine(host.SettingsDirectory, "window-placement.json")));
        Assert.Contains(diagnostics, message => message.Contains("NOT captured", StringComparison.Ordinal));
    });

    [Fact]
    public Task Unusable_display_information_falls_back_and_forced_close_preserves_previous_preference() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("placement-no-display");
        var first = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        first.Left = 120;
        first.Top = 80;
        first.Width = 800;
        first.Height = 600;
        await WpfTestHost.CloseWindowCleanlyAsync(first);
        var path = Path.Combine(host.SettingsDirectory, "window-placement.json");
        var before = File.ReadAllBytes(path);
        var diagnostics = new List<string>();
        var window = host.CreateWindow(placementNative: new InvisiblePlacementNative { Displays = [] },
            placementDiagnostic: diagnostics.Add);
        Assert.Equal(1100, window.Width);
        Assert.Equal(900, window.Height);
        Assert.Contains(diagnostics, message => message.Contains("NOT restored", StringComparison.Ordinal));
        window.ForceCloseForTest();
        Assert.Equal(before, File.ReadAllBytes(path));
        var reopened = host.CreateWindow(placementNative: new InvisiblePlacementNative());
        Assert.Equal(120, reopened.Left);
        Assert.Equal(800, reopened.Width);
    });

    private sealed class InvisiblePlacementNative : IWindowPlacementNative
    {
        public bool FailCapture { get; init; }
        public bool FailRestore { get; init; }
        public IReadOnlyList<PlacementDisplay> Displays { get; init; } =
            [new(new Rect(0, 0, 1920, 1040), 96)];
        public bool IsReady(Window window) => true;
        public IReadOnlyList<PlacementDisplay> GetDisplays() => Displays;
        public WindowPlacement Capture(Window window, bool maximized) => FailCapture
            ? throw new Win32Exception(5, "GetWindowPlacement failed.")
            : new(new Rect(window.Left, window.Top, window.Width, window.Height), 96, maximized);
        public void Restore(Window window, WindowPlacement placement)
        {
            window.Left = placement.NormalBounds.Left;
            window.Top = placement.NormalBounds.Top;
            window.Width = placement.NormalBounds.Width;
            window.Height = placement.NormalBounds.Height;
            window.WindowState = placement.Maximized ? WindowState.Maximized : WindowState.Normal;
            if (FailRestore) throw new Win32Exception(5, "SetWindowPlacement failed.");
        }
    }
}
