using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [StructLayout(LayoutKind.Sequential)]
    private struct ResizeRect
    {
        public int Left, Top, Right, Bottom;
        public override readonly string ToString() =>
            $"[{Left},{Top}..{Right},{Bottom}; {Right - Left}x{Bottom - Top} px]";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResizeMonitorInfo
    {
        public int Size;
        public ResizeRect Monitor, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr window, out ResizeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr window, out ResizeRect rect);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref ResizeMonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);

    private static double DpiScale(AutomationElement window) =>
        DpiScale(window, out _);

    private static double DpiScale(AutomationElement window, out IntPtr handle)
    {
        handle = (IntPtr)window.Current.NativeWindowHandle;
        return GetDpiForWindow(handle) / 96d;
    }

    private static void ResizeWindow(AutomationElement window, double width, double height)
    {
        var scale = DpiScale(window);
        var handle = (IntPtr)window.Current.NativeWindowHandle;
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        var transform = (TransformPattern)window.GetCurrentPattern(TransformPattern.Pattern);
        var observed = window.Current.BoundingRectangle;
        var before = observed;
        var observedState = state.Current.WindowVisualState;
        var canResize = transform.Current.CanResize;
        var request = $"requestedDip={width}x{height}; requestedPx={width * scale}x{height * scale}; initialDpi={scale * 96}";
        state.SetWindowVisualState(WindowVisualState.Normal);
        transform.Resize(width * scale, height * scale);
        try
        {
            Await(() =>
            {
                observed = window.Current.BoundingRectangle;
                observedState = state.Current.WindowVisualState;
                canResize = transform.Current.CanResize;
                return Math.Abs(observed.Width / scale - width) < 2 && Math.Abs(observed.Height / scale - height) < 2;
            });
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException(
                $"Responsive resize did not reach its requested size within 20 seconds. " +
                $"{request}; beforeUiaPx={before}; lastUiaPx={observed}; lastUiaDipAtInitialDpi={observed.Width / scale}x{observed.Height / scale}; " +
                $"lastState={observedState}; canResize={canResize}; {NativeResizeBounds(handle)}", error);
        }
    }

    private static string NativeResizeBounds(IntPtr handle)
    {
        var window = GetWindowRect(handle, out var bounds)
            ? bounds.ToString() : $"unavailable (GetWindowRect Win32={Marshal.GetLastWin32Error()})";
        var client = GetClientRect(handle, out var clientBounds)
            ? clientBounds.ToString() : $"unavailable (GetClientRect Win32={Marshal.GetLastWin32Error()})";
        var monitor = MonitorFromWindow(handle, 2);
        var info = new ResizeMonitorInfo { Size = Marshal.SizeOf<ResizeMonitorInfo>() };
        var screen = monitor == IntPtr.Zero ? "monitor unavailable (MonitorFromWindow returned NULL)" :
            GetMonitorInfo(monitor, ref info)
                ? $"monitorPx={info.Monitor}; workAreaPx={info.WorkArea}; monitorFlags={info.Flags}"
                : $"monitor unavailable (GetMonitorInfo Win32={Marshal.GetLastWin32Error()})";
        return $"nativeWindowPx={window}; nativeMaximized={IsZoomed(handle)}; clientLocalPx={client}; currentDpi={GetDpiForWindow(handle)}; {screen}; " +
            $"primaryDesktopPx={GetSystemMetrics(0)}x{GetSystemMetrics(1)}; " +
            $"virtualDesktopPx=[{GetSystemMetrics(76)},{GetSystemMetrics(77)}; {GetSystemMetrics(78)}x{GetSystemMetrics(79)}]; " +
            $"minimumTrackPx={GetSystemMetrics(34)}x{GetSystemMetrics(35)}; maximumTrackPx={GetSystemMetrics(59)}x{GetSystemMetrics(60)}";
    }

    private static double RenderedPeoplePercent(AutomationElement window)
    {
        var scale = DpiScale(window);
        var people = Find(window, "PeopleNavigation").Current.BoundingRectangle;
        var host = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle;
        return 100 * people.Width / (host.Width - 8 * scale);
    }

    private static void DragDivider(AutomationElement window, string id, double targetX)
    {
        var prepared = PrepareDividerDrag(() =>
        {
            var controls = ControlObservation.Capture(window, id, "ProfileScroll", "AdaptiveWorkspace");
            if (!controls.Contains(id) || !controls.Contains("ProfileScroll") || !controls.Contains("AdaptiveWorkspace"))
                return null;
            return new DividerDragObservation(controls.Bounds(id), controls.Bounds("ProfileScroll"),
                controls.Bounds("AdaptiveWorkspace"), controls[id].Cached.IsEnabled, controls[id].Cached.IsOffscreen);
        }, targetX, Await);
        var bounds = prepared.Divider;
        var viewport = prepared.Viewport;
        var x = (int)(bounds.Left + bounds.Width / 2);
        var y = (int)Math.Max(bounds.Top + 20, viewport.Top + 20);
        if (!SetCursorPos(x, y))
            throw new InvalidOperationException("The hosted interactive desktop could not position the divider pointer.");
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            Thread.Sleep(100);
            if (!SetCursorPos((int)targetX, y)) throw new InvalidOperationException("Hosted divider drag could not move.");
            Thread.Sleep(100);
        }
        finally { mouse_event(4, 0, 0, 0, 0); }
    }

    private sealed record DividerDragObservation(Rect Divider, Rect Viewport, Rect Host, bool Enabled, bool Offscreen);

    private static DividerDragObservation PrepareDividerDrag(Func<DividerDragObservation?> observe,
        double targetX, Action<Func<bool>> awaitState)
    {
        DividerDragObservation? current = null;
        try
        {
            awaitState(() =>
            {
                current = observe();
                if (current is null) return false;
                var bounds = current.Divider;
                var y = (int)Math.Max(bounds.Top + 20, current.Viewport.Top + 20);
                return current.Enabled && !current.Offscreen && !bounds.IsEmpty && bounds.Width > 0 &&
                    !current.Viewport.IsEmpty && !current.Host.IsEmpty &&
                    bounds.Left >= current.Host.Left - 1 && bounds.Right <= current.Host.Right + 1 &&
                    y >= bounds.Top && y < bounds.Bottom && targetX >= current.Host.Left && targetX < current.Host.Right;
            });
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException("Rendered People divider did not become reachable within 20 seconds: " +
                $"lastObservation={current?.ToString() ?? "missing actual UI controls"}; targetX={targetX}. No drag input was sent.", error);
        }
        return current!;
    }

    private static double AssertAdaptiveWorkspace(AutomationElement window)
    {
        Set(window, "SearchQuery", "");
        var scale = DpiScale(window);
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        var backdropHoverChecked = false;
        void Resize(double width, double height) => ResizeWindow(window, width, height);
        bool Visible(string id) => window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, id)) is { } element && !element.Current.IsOffscreen;
        Rect Bounds(string id) => Find(window, id).Current.BoundingRectangle;
        void PhotoAndInitials()
        {
            AssertPhotoVisible(window);
            var photo = AssertPhotoCircle(window);
            NavigateToManager(window, "morgan@example.com");
            AssertPersonCategory(window, null);
            AssertTeamNameReading(window, null);
            AssertReportingStructure(window, "1 employee");
            AssertInitialsCircle(window, "M", photo);
            SelectVisibleTreeReport(window, "morgan@example.com", "avery@example.com");
            AssertPhotoVisible(window);
            foreach (var id in new[] { "EditPreferredName", "ToggleFavorite", "EditProfile", "PersonMore" })
            {
                var observed = id + " not yet observed";
                AwaitPhoto(() =>
                {
                    if (!TryPhotoCircle(window, out var viewport, out observed)) return false;
                    var action = Find(window, id);
                    var bounds = action.Current.BoundingRectangle;
                    observed += $"; identity action {id}={bounds}";
                    return !action.Current.IsOffscreen && action.Current.IsEnabled && action.Current.IsKeyboardFocusable &&
                        !bounds.IsEmpty && bounds.Left >= viewport.Right &&
                        bounds.Right <= Bounds("ProfileScroll").Right + scale &&
                        bounds.Bottom <= Bounds("ProfileScroll").Top;
                }, () => observed);
            }
        }
        bool IsFocusWithin(string containerId)
        {
            try
            {
                var processId = window.Current.ProcessId;
                for (var current = AutomationElement.FocusedElement;
                    current is not null && current.Current.ProcessId == processId;
                    current = TreeWalker.ControlViewWalker.GetParent(current))
                    if (current.Current.AutomationId == containerId) return true;
                return false;
            }
            catch (ElementNotAvailableException) { return false; }
        }
        void AssertPeoplePaneHeaderless(string mode)
        {
            var pane = ControlObservation.Capture(window, "PeopleNavigation", "ClosePeople");
            var peopleNav = pane["PeopleNavigation"];
            if (peopleNav.Cached.Name != "People")
                throw new InvalidOperationException($"PeopleNavigation lost its accessible 'People' landmark name ({mode}): '{peopleNav.Cached.Name}'.");
            if (pane.Contains("ClosePeople"))
                throw new InvalidOperationException($"PeopleNavigation must omit ClosePeople ({mode}).");
            if (peopleNav.FindFirst(TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, "People"))) is not null)
                throw new InvalidOperationException($"PeopleNavigation still renders a visible 'People' heading ({mode}).");
        }
        void AtSize(bool wide, string stateName)
        {
            Await(() => Visible("OpenPeople") != wide);
            string[] toolbarIds = wide
                ? ["WorkspaceName", "SearchQuery", "WorkspaceSaveStatus", "WorkspaceSyncStatus", "OpenSettings", "AdaptiveWorkspace"]
                : ["WorkspaceName", "SearchQuery", "WorkspaceSaveStatus", "WorkspaceSyncStatus", "OpenSettings", "AdaptiveWorkspace", "OpenPeople"];
            var toolbar = ControlObservation.Capture(window, toolbarIds);
            if (toolbar.Contains("WorkspaceName"))
                throw new InvalidOperationException($"Everyday toolbar must omit WorkspaceName ({stateName}).");
            var saveBounds = toolbar.Bounds("WorkspaceSaveStatus");
            var syncIcon = toolbar["WorkspaceSyncStatus"].Cached;
            var syncBounds = toolbar.Bounds("WorkspaceSyncStatus");
            var searchBounds = toolbar.Bounds("SearchQuery");
            var settingsBounds = toolbar.Bounds("OpenSettings");
            if (syncIcon.IsKeyboardFocusable || string.IsNullOrWhiteSpace(syncIcon.Name) ||
                syncBounds.IsEmpty || syncBounds.Width <= 0 || syncBounds.Height <= 0)
                throw new InvalidOperationException($"WorkspaceSyncStatus must be a non-interactive, named fixed-footprint icon ({stateName}): name='{syncIcon.Name}', focusable={syncIcon.IsKeyboardFocusable}, bounds={syncBounds}.");
            if (saveBounds.Left < searchBounds.Right - scale ||
                syncBounds.Left < saveBounds.Right - scale ||
                syncBounds.Right > settingsBounds.Left + scale)
                throw new InvalidOperationException($"WorkspaceSaveStatus and WorkspaceSyncStatus must sit in order immediately left of Settings ({stateName}): search={searchBounds}, save={saveBounds}, sync={syncBounds}, settings={settingsBounds}.");
            AssertPersonHistoryChrome(window);
            var backBounds = Find(window, "PersonBack").Current.BoundingRectangle;
            if (wide && Math.Abs(backBounds.Left - toolbar.Bounds("AdaptiveWorkspace").Left) > 2 * scale)
                throw new InvalidOperationException($"Wide Person history must start flush left ({stateName}): back={backBounds}, host={toolbar.Bounds("AdaptiveWorkspace")}.");
            if (!wide)
            {
                var openPeopleBounds = toolbar.Bounds("OpenPeople");
                if (backBounds.Left < openPeopleBounds.Right - scale)
                    throw new InvalidOperationException($"Compact Person history/search must sit to the right of OpenPeople ({stateName}): openPeople={openPeopleBounds}, back={backBounds}.");
            }
            PhotoAndInitials();
            var scroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
            if (scroll.Current.HorizontallyScrollable)
                throw new InvalidOperationException("Ordinary adaptive profile reading requires horizontal scrolling.");
            if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            var controls = ControlObservation.Capture(window, "Email", "ProfileSummary", "NotesPane", "ProfileScroll",
                "DepartmentValue", "OfficeBuildingValue", "OfficeNumberValue", "OfficeStateValue", "OfficeCountryValue",
                "DirectoryName", "AliasValue", "LinkedInProfileUrlValue", "NavigateManager", "PeopleNavigation", "People");
            var identity = controls.Bounds("Email");
            var profile = controls.Bounds("ProfileSummary");
            var notes = controls.Bounds("NotesPane");
            var viewport = controls.Bounds("ProfileScroll");
            var photo = AssertPhotoCircle(window);
            if (profile.Left > notes.Left + 2 || profile.Bottom > notes.Top + 2 ||
                Math.Abs(profile.Width - notes.Width) > 2 || notes.Width / scale < 359 ||
                notes.Right > viewport.Right + 1 || identity.Top >= profile.Top)
                throw new InvalidOperationException($"Facts must precede full-width notes below anchored identity: identity={identity}, facts={profile}, notes={notes}.");
            foreach (var id in new[] { "DepartmentValue", "OfficeBuildingValue", "OfficeNumberValue", "OfficeStateValue",
                "OfficeCountryValue", "DirectoryName", "AliasValue", "LinkedInProfileUrlValue" })
                if (string.IsNullOrEmpty(controls[id].Cached.Name))
                    throw new InvalidOperationException($"Ordinary fact lost its populated or neutral-dash slot: {id}.");
            foreach (var id in new[] { "NavigateManager", "OfficeBuildingValue", "OfficeNumberValue" })
            {
                var context = controls.Bounds(id);
                if (!controls.IsVisible(id) || context.Left < photo.Right || context.Bottom > viewport.Top)
                    throw new InvalidOperationException($"Manager and Office must remain beside the photo above the scroll: {id}={context}.");
            }
            var officeOrder = window.FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "OfficeBuildingValue"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "OfficeNumberValue")))
                .Cast<AutomationElement>().Select(element => element.Current.AutomationId);
            if (!officeOrder.SequenceEqual(new[] { "OfficeBuildingValue", "OfficeNumberValue" }))
                throw new InvalidOperationException("Office accessibility traversal must match its visual building/room order.");
            if (controls.Bounds("DepartmentValue").Top < viewport.Top)
                throw new InvalidOperationException("Department must be a labelled fact, not unlabelled identity text.");
            AssertTeamNameReading(window, null);
            AssertPersonCategory(window, null);
            AssertReportingStructure(window, null);
            if (wide)
            {
                if (!Visible("People") || Bounds("PeopleNavigation").Width / scale < 239 ||
                    Math.Abs((Bounds("ProfileScroll").Left - Bounds("PeopleNavigation").Right) / scale - 20) > 1)
                    throw new InvalidOperationException($"Wide adaptive bounds are unusable: identity={identity}, profile={profile}, notes={notes}.");
                if (((ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern)).Current.HorizontallyScrollable)
                    throw new InvalidOperationException($"Reporting People has a horizontal range at {stateName}.");
                AssertPeoplePaneHeaderless(stateName);
            }
            else
            {
                if (Visible("People")) throw new InvalidOperationException("Compact reading retains persistent People columns.");
                var before = Bounds("ProfileScroll");
                var sample = new Rect(before.Left + before.Width * .6, before.Top + 8 * scale,
                    before.Width * .4 - 24 * scale, before.Height - 16 * scale);
                double? originalContrast = null;
                if (!backdropHoverChecked)
                {
                    originalContrast = ScreenContrast(sample);
                    if (originalContrast < 40)
                        throw new InvalidOperationException("The overlay fixture lacks readable Person content in its uncovered viewport.");
                }
                Click(window, "OpenPeople");
                Await(() => Visible("People"));
                if (((ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern)).Current.HorizontallyScrollable)
                    throw new InvalidOperationException($"Compact reporting People has a horizontal range at {stateName}.");
                AssertPeoplePaneHeaderless(stateName);
                var overlay = ControlObservation.Capture(window, "ProfileScroll", "PeopleNavigation", "OpenPeople");
                var after = overlay.Bounds("ProfileScroll");
                var peopleNavBounds = overlay.Bounds("PeopleNavigation");
                var openPeopleBounds = overlay.Bounds("OpenPeople");
                if (before != after || peopleNavBounds.Width / scale > 361)
                    throw new InvalidOperationException($"People overlay moved or narrowed the Person workspace: {before} -> {after}.");
                if (peopleNavBounds.Left > openPeopleBounds.Left + 2 * scale)
                    throw new InvalidOperationException("The compact People trigger and overlay do not share the left edge.");
                var hasFavorites = Find(window, "Favorites").FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)) is not null;
                var expectedFocusId = hasFavorites ? "Favorites" : "People";
                Await(() => IsFocusWithin(expectedFocusId));
                if (originalContrast is { } baselineContrast)
                {
                    if (sample.Left <= peopleNavBounds.Right)
                        throw new InvalidOperationException("The backdrop pixel check overlaps the People panel.");
                    if (!SetCursorPos((int)(sample.Left + sample.Width / 2), (int)(sample.Top + sample.Height / 2)))
                        throw new InvalidOperationException("The hosted desktop could not hover the People backdrop.");
                    var hover = System.Diagnostics.Stopwatch.StartNew();
                    Await(() => hover.ElapsedMilliseconds >= 100 && ScreenContrast(sample) >= baselineContrast / 2);
                    backdropHoverChecked = true;
                }
                CaptureVisualEvidence(window, stateName + "-left-overlay");
                if (stateName == "reading-minimum-700-500")
                {
                    DismissCompactPeopleOverlay(window, requireOpenPeopleFocus: true);
                    Click(window, "OpenPeople");
                    Await(() => Visible("People") && IsFocusWithin(expectedFocusId));
                    var reopenedNav = Bounds("PeopleNavigation");
                    var windowBounds = window.Current.BoundingRectangle;
                    if (sample.IsEmpty || sample.Width <= 0 || sample.Height <= 0 ||
                        sample.Left <= reopenedNav.Right || !windowBounds.Contains(sample))
                        throw new InvalidOperationException(
                            $"Backdrop click target must be non-empty, to the right of PeopleNavigation, and inside the window ({stateName}): sample={sample}, peopleNav={reopenedNav}, window={windowBounds}.");
                    if (!SetCursorPos((int)(sample.Left + sample.Width / 2), (int)(sample.Top + sample.Height / 2)))
                        throw new InvalidOperationException("The hosted desktop could not click the People backdrop.");
                    mouse_event(2, 0, 0, 0, 0);
                    mouse_event(4, 0, 0, 0, 0);
                    AwaitCompactPeopleOverlayDismissed(window, requireOpenPeopleFocus: true);
                    Click(window, "OpenPeople");
                    Await(() => Visible("People") && IsFocusWithin(expectedFocusId));
                }
                PressCopyKey(0x1B);
                AwaitCompactPeopleOverlayDismissed(window, requireOpenPeopleFocus: true);
            }
            if (!Visible("SearchQuery") || !Visible("OpenSettings"))
                throw new InvalidOperationException("Adaptive navigation concealed search or Settings.");
            CaptureVisualEvidence(window, stateName);
            Console.WriteLine($"Adaptive measured: window={window.Current.BoundingRectangle}, profile={profile}, notes={notes}, wide={wide}, dpi={scale * 96}.");
            QueryAndSelect(window, "longreading", "v-longread@example.com", "Current", "Profile:");
            AssertPersonCategory(window, "Vendor");
            AssertTeamNameReading(window, null);
            AssertReportingStructure(window, null);
            QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
            AssertPersonCategory(window, null);
            AssertReportingTreeMenu(window, "morgan@example.com", "avery@example.com", stateName);
        }
        Resize(700, 500);
        AtSize(false, "reading-minimum-700-500");
        Resize(1100, 900);
        AtSize(true, "reading-ordinary-1100-900");
        foreach (var hostWidth in new[] { 959d, 960d, 961d })
        {
            var chrome = window.Current.BoundingRectangle.Width / scale - Bounds("AdaptiveWorkspace").Width / scale;
            Resize(hostWidth + chrome, 900);
            AtSize(hostWidth >= 960, $"reading-boundary-{hostWidth:0}");
        }
        state.SetWindowVisualState(WindowVisualState.Maximized);
        Await(() => state.Current.WindowVisualState == WindowVisualState.Maximized);
        AtSize(true, "reading-maximized");
        var host = Bounds("AdaptiveWorkspace");
        DragDivider(window, "PeopleDivider", host.Left + 20);
        Await(() => Math.Abs(Bounds("PeopleNavigation").Width / scale - 240) < 2);
        var reading = Find(window, "PersonNoteReading");
        reading.SetFocus();
        Await(() => !reading.Current.IsOffscreen);
        var text = (TextPattern)reading.GetCurrentPattern(TextPattern.Pattern);
        var prose = text.DocumentRange.FindText("Private Person writing", false, false)
            ?? throw new InvalidOperationException("Actual note prose is missing.");
        prose.ScrollIntoView(true);
        if (!text.DocumentRange.GetText(-1).Contains("Private Person writing") ||
            reading.Current.BoundingRectangle.Width / scale > 601 || prose.GetBoundingRectangles().Length == 0)
            throw new InvalidOperationException("Wide note reading lost visible prose or exceeded the 600 DIP reading surface.");
        if (Bounds("NotesPane").Width / scale <= 650)
            throw new InvalidOperationException("The hosted maximized viewport is too narrow to prove the 600 DIP prose limit; a wider isolated desktop is required.");
        if (reading.Current.BoundingRectangle.Width / scale < 599)
            throw new InvalidOperationException("Wide note reading did not use its bounded 600 DIP surface.");
        var font = prose.GetAttributeValue(TextPattern.FontSizeAttribute);
        if (font is not double size || size < 10.5 ||
            !Equals(prose.GetAttributeValue(TextPattern.FontNameAttribute), "Segoe UI"))
            throw new InvalidOperationException("Actual rendered note prose lost readable Segoe UI typography.");
        var personScroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
        if (!personScroll.Current.VerticallyScrollable)
            throw new InvalidOperationException("Long reading did not exercise the main Person content scroll.");
        personScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
        var anchoredHeading = Bounds("ProfileHeading");
        var anchoredEmail = Bounds("Email");
        var anchoredPhoto = AssertPhotoCircle(window);
        var factsTop = Bounds("ProfileSummary").Top;
        personScroll.SetScrollPercent(ScrollPattern.NoScroll, 40);
        Await(() => personScroll.Current.VerticalScrollPercent > 39);
        if (Bounds("ProfileHeading") != anchoredHeading || Bounds("Email") != anchoredEmail ||
            AssertPhotoCircle(window) != anchoredPhoto ||
            Bounds("ProfileSummary").Top >= factsTop - 100 * scale || reading.Current.IsOffscreen)
            throw new InvalidOperationException("Identity moved or long note reading failed to share the facts scroll.");
        if (reading.TryGetCurrentPattern(ScrollPattern.Pattern, out var inner) &&
            ((ScrollPattern)inner).Current.VerticallyScrollable)
            throw new InvalidOperationException("Read-mode notes still have an independent scrolling box.");
        CaptureVisualEvidence(window, "reading-anchored-identity-long-scroll");
        personScroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
        var divider = Find(window, "PeopleDivider");
        divider.SetFocus();
        Await(() => divider.Current.HasKeyboardFocus);
        var previousPeople = Bounds("PeopleNavigation").Width;
        PressCopyKey(0x27);
        Await(() => Math.Abs(Bounds("PeopleNavigation").Width - previousPeople - 10 * scale) < scale);
        DragDivider(window, "PeopleDivider", Bounds("AdaptiveWorkspace").Right - 20);
        Await(() => Math.Abs(Bounds("ProfileScroll").Width / scale - 408) < 2);
        if (Bounds("NotesPane").Width / scale < 359 ||
            Bounds("NotesPane").Right > Bounds("ProfileScroll").Right + 1)
            throw new InvalidOperationException("Maximum People drag pushed full-width reading outside its viewport.");
        PhotoAndInitials();
        divider.SetFocus();
        Await(() => divider.Current.HasKeyboardFocus);
        previousPeople = Bounds("PeopleNavigation").Width;
        PressCopyKey(0x25);
        Await(() => Math.Abs(Bounds("PeopleNavigation").Width - previousPeople + 10 * scale) < scale);
        host = Bounds("AdaptiveWorkspace");
        DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * scale) * .27);
        Await(() => Math.Abs(RenderedPeoplePercent(window) - 27) < 1);
        var preferred = RenderedPeoplePercent(window);
        var widePeopleWidth = Bounds("PeopleNavigation").Width;
        Resize(1100, 900);
        AtSize(true, "reading-wide-balance-resized");
        var resized = RenderedPeoplePercent(window);
        if (Math.Abs(preferred - resized) > .5 ||
            Math.Abs(Bounds("PeopleNavigation").Width - widePeopleWidth) < 10 * scale)
            throw new InvalidOperationException("Wide resizing retained pixels instead of the user's percentage proportions.");
        Resize(700, 500);
        AtSize(false, "reading-compact-balance-retained");
        reading = Find(window, "PersonNoteReading");
        reading.SetFocus();
        prose = ((TextPattern)reading.GetCurrentPattern(TextPattern.Pattern)).DocumentRange
            .FindText("Private Person writing", false, false)!;
        prose.ScrollIntoView(true);
        if (!Equals(font, prose.GetAttributeValue(TextPattern.FontSizeAttribute)) || prose.GetBoundingRectangles().Length == 0)
            throw new InvalidOperationException("Compact note reading shrank typography or failed to expose actual prose.");
        state.SetWindowVisualState(WindowVisualState.Maximized);
        Await(() => state.Current.WindowVisualState == WindowVisualState.Maximized);
        AtSize(true, "reading-wide-balance-restored");
        var restored = RenderedPeoplePercent(window);
        if (Math.Abs(preferred - restored) > .5)
            throw new InvalidOperationException("Compact transition overwrote the user's wide percentage balance.");
        return preferred;
    }

    private static double ScreenContrast(Rect bounds)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.Pixels);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("The rendered backdrop sample is empty.");
        var left = (int)Math.Floor(bounds.Left);
        var top = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - left;
        var height = (int)Math.Ceiling(bounds.Bottom) - top;
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("Actual desktop pixels are unavailable.");
        var memory = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(dc);
            bitmap = CreateCompatibleBitmap(dc, width, height);
            if (memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("Actual contrast capture could not allocate its pixel buffer.");
            previous = SelectObject(memory, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1) ||
                !BitBlt(memory, 0, 0, width, height, dc, left, top, 0x40CC0020))
                throw new InvalidOperationException("Actual desktop contrast capture failed.");
            var minimum = 255d;
            var maximum = 0d;
            for (var y = (int)Math.Ceiling(bounds.Top); y < bounds.Bottom; y += 6)
                for (var x = (int)Math.Ceiling(bounds.Left); x < bounds.Right; x += 6)
                {
                    var color = GetPixel(memory, x - left, y - top);
                    if (color == uint.MaxValue)
                        throw new InvalidOperationException("Actual backdrop pixels are unavailable on this desktop.");
                    var luminance = ((color & 255) + ((color >> 8) & 255) + ((color >> 16) & 255)) / 3d;
                    minimum = Math.Min(minimum, luminance);
                    maximum = Math.Max(maximum, luminance);
                }
            return maximum - minimum;
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    private static void AssertLongAndMissingFacts(AutomationElement window, string workspace)
    {
        var ids = new[] { "DepartmentValue", "OfficeStateValue",
            "OfficeCountryValue", "DirectoryName", "AliasValue", "LinkedInProfileUrlValue" };
        var scroll = (ScrollPattern)Find(window, "ProfileScroll").GetCurrentPattern(ScrollPattern.Pattern);
        ControlReadiness.ScrollToTopIfScrollable(() => scroll.Current.VerticallyScrollable,
            () => scroll.SetScrollPercent(ScrollPattern.NoScroll, 0));
        var bytes = OrgExplorer.TestFixtures.WorkspaceFixtures.Bytes(workspace);
        foreach (var (id, expected) in new[] { ("Email", "avery@example.com"), ("JobTitleValue", "Scientist"),
            ("OfficeBuildingValue", "Juniper"), ("OfficeNumberValue", "007B"), ("DepartmentValue", "Research"),
            ("OfficeStateValue", "Ontario"), ("OfficeCountryValue", "Canada"), ("DirectoryName", "Avery Directory"),
            ("AliasValue", "avhandle"), ("LinkedInProfileUrlValue", "https://www.linkedin.com/in/fictitious-avery") })
            AssertPrimaryCopy(window, Find(window, id), expected, freshFeedback: id is "Email" or "DepartmentValue");
        foreach (var key in new byte[] { 0x0D, 0x20 })
            AssertFocusedCopy(window, Find(window, "Email"), "avery@example.com", key);
        AwaitCopyFeedbackGone(window);
        AssertWorkspaceBytes(workspace, bytes);
        var lefts = ids.Select(id => Find(window, id).Current.BoundingRectangle.Left).ToArray();
        QueryAndSelect(window, "longreading", "v-longread@example.com", "Current", "Profile:");
        Await(() => Value(window, "SearchQuery") == "" && IsVisible(window, "People") &&
            Find(window, "Email").Current.Name == "v-longread@example.com");
        AssertPersonCategory(window, "Vendor");
        ControlReadiness.ScrollToTopIfScrollable(() => scroll.Current.VerticallyScrollable,
            () => scroll.SetScrollPercent(ScrollPattern.NoScroll, 0));
        for (var index = 0; index < ids.Length; index++)
            if (Math.Abs(Find(window, ids[index]).Current.BoundingRectangle.Left - lefts[index]) > 2)
                throw new InvalidOperationException("Populated and missing facts repacked a width-stable labelled slot: " + ids[index]);
        foreach (var id in new[] { "DepartmentValue", "OfficeCountryValue", "LinkedInProfileUrlValue" })
            if (Find(window, id).Current.Name != "—")
                throw new InvalidOperationException("A missing ordinary fact lost its neutral-dash slot: " + id);
        const string building = "South campus research and collaboration building with a deliberately long descriptive location";
        AssertKeyboardCopy(window, "OfficeBuildingValue", building);
        AssertCopyHint(window, Find(window, "OfficeBuildingValue"), building);
        AssertPrimaryCopy(window, Find(window, "OfficeBuildingValue"), building);
        const string state = "A long state or province description that must wrap without shrinking the ordinary reading type";
        AssertCopyHint(window, Find(window, "OfficeStateValue"), state);
        AssertPrimaryCopy(window, Find(window, "OfficeStateValue"), state);
        if (Find(window, "OfficeStateValue").Current.BoundingRectangle.Height <= Find(window, "Email").Current.BoundingRectangle.Height * 1.5)
            throw new InvalidOperationException("The responsive copy fixture did not exercise actually wrapped state/province text.");
        foreach (var key in new byte[] { 0x0D, 0x20 })
            AssertFocusedCopy(window, Find(window, "OfficeStateValue"), state, key);
        AwaitCopyFeedbackGone(window);
        foreach (var id in new[] { "DepartmentValue", "OfficeCountryValue", "LinkedInProfileUrlValue" })
            AssertMissingCopy(window, Find(window, id));
        if (Find(window, "ProfileHeading").Current.Name !=
            "Alexandra Reference with a deliberately long Directory name for accessible Person reading" ||
            Find(window, "PhotoPlaceholder").Current.IsOffscreen || scroll.Current.HorizontallyScrollable)
            throw new InvalidOperationException("Long identity/facts lost full accessible text or initials, or require horizontal scrolling.");
        AssertInitialsCircle(window, "AR");
        CaptureVisualEvidence(window, "reading-long-and-missing-facts-initials");
        QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
    }

    private static void AssertSearchBrowsingRestoration(AutomationElement window, string workspace)
    {
        foreach (var compact in new[] { false, true })
        {
            if (compact) ResizeWindow(window, 700, 900);
            EnsurePeopleBrowsing(window);
            AssertConstrainedReportingNames(window, compact, workspace);
            var people = Find(window, "People");
            var preparationScroll = (ScrollPattern)people.GetCurrentPattern(ScrollPattern.Pattern);
            ControlReadiness.ScrollToTopIfScrollable(() => preparationScroll.Current.VerticallyScrollable,
                () => preparationScroll.SetScrollPercent(ScrollPattern.NoScroll, 0));
            AutomationElement? manager = null;
            Await(() =>
            {
                manager = people.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "morgan@example.com"),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
                if (manager is null) return false;
                try
                {
                    var bounds = manager.Current.BoundingRectangle;
                    var viewport = people.Current.BoundingRectangle;
                    return !manager.Current.IsOffscreen && bounds.Top >= viewport.Top && bounds.Top + 20 <= viewport.Bottom;
                }
                catch (ElementNotAvailableException) { return false; }
            });
            var branch = (ExpandCollapsePattern)manager!.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            TreeItemRealization.AwaitExpanded(initializeBranch: !compact,
                () => branch.Current.ExpandCollapseState == ExpandCollapseState.Expanded, branch.Expand, Await);
            var scroll = (ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern);
            if (!scroll.Current.VerticallyScrollable)
                throw new InvalidOperationException("The representative browse fixture did not exercise a real reporting-tree viewport.");
            var unmeasuredView = scroll.Current.VerticalViewSize;
            var focusBeforeMeasurement = AutomationElement.FocusedElement?.Current.AutomationId;
            var ownerBeforeMeasurement = Find(window, "Email").Current.Name;
            TreeItemRealization.PrepareMeasuredScrollPosition(70,
                percent => scroll.SetScrollPercent(ScrollPattern.NoScroll, percent),
                () => scroll.Current.VerticalScrollPercent, Await);
            var originalPosition = ReadBrowsingPosition(Find(window, "People"));
            var offset = originalPosition.Percent;
            var originalView = scroll.Current.VerticalViewSize;
            var originalBounds = Find(window, "People").Current.BoundingRectangle;
            var originalFocus = AutomationElement.FocusedElement?.Current.AutomationId;
            if (Find(window, "Email").Current.Name != ownerBeforeMeasurement)
                throw new InvalidOperationException("Measuring the browsing fixture changed its selected Person.");
            Console.WriteLine($"Browsing baseline measurement: compact={compact}; " +
                $"unmeasuredViewPercent={unmeasuredView}; measuredViewPercent={originalView}; targetPercent={offset}; " +
                $"focusBefore='{focusBeforeMeasurement}'; focusAfter='{originalFocus}'; owner='{ownerBeforeMeasurement}'; " +
                $"rows={DescribeBrowsingRows(originalPosition)}.");
            CaptureVisualEvidence(window, compact ? "search-browsing-before-compact" : "search-browsing-before-wide");
            Set(window, "SearchQuery", "orchid");
            Await(() => !IsVisible(window, "People") && !IsVisible(window, "Favorites"));
            if (Find(window, "SearchResults").Current.BoundingRectangle.Height <
                Find(window, "PeopleNavigation").Current.BoundingRectangle.Height - 150 * DpiScale(window))
                throw new InvalidOperationException("Search did not replace browsing with a full-height result list.");
            var beforeOwner = CurrentPersonEmail(window);
            var result = ControlReadiness.AwaitControl(
                () => Find(window, "SearchResults").FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "avery@example.com")),
                row => row is not null && row.Current.HelpText.Contains("Current") &&
                    row.Current.HelpText.Contains("Person note"), Await);
            ((SelectionItemPattern)result.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            if (CurrentPersonEmail(window) != beforeOwner)
                throw new InvalidOperationException("Highlighting grouped results changed the open Person.");
            Click(window, "ClearSearch");
            EnsurePeopleBrowsing(window);
            if (((ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern)).Current.HorizontallyScrollable)
                throw new InvalidOperationException("Search/clear restored a horizontal reporting-tree range.");
            var observedOffset = double.NaN;
            var favoritesVisible = false;
            TreeItemRealization.BrowsingPosition? observedPosition = null;
            try
            {
                Await(() =>
                {
                    observedPosition = ReadBrowsingPosition(Find(window, "People"));
                    observedOffset = observedPosition.Percent;
                    favoritesVisible = IsVisible(window, "Favorites");
                    return TreeItemRealization.IsBrowsingPositionRestored(originalPosition, observedPosition) && favoritesVisible;
                });
            }
            catch (TimeoutException error)
            {
                var currentTree = Find(window, "People");
                var currentScroll = (ScrollPattern)currentTree.GetCurrentPattern(ScrollPattern.Pattern);
                var focused = AutomationElement.FocusedElement?.Current;
                CaptureVisualEvidence(window, compact ? "search-browsing-restoration-failed-compact" : "search-browsing-restoration-failed-wide");
                throw new TimeoutException("Search/clear did not restore the original visible Person rows and pixel positions within 20 seconds. " +
                    $"compact={compact}; expectedPercent={offset}; lastPercent={observedOffset}; " +
                    $"freshPercent={currentScroll.Current.VerticalScrollPercent}; " +
                    $"originalViewPercent={originalView}; oldViewPercent={scroll.Current.VerticalViewSize}; freshViewPercent={currentScroll.Current.VerticalViewSize}; " +
                    $"favoritesVisible={favoritesVisible}; query='{Value(window, "SearchQuery")}'; " +
                    $"originalTreeBounds={originalBounds}; treeBounds={currentTree.Current.BoundingRectangle}; " +
                    $"peopleBounds={Find(window, "PeopleNavigation").Current.BoundingRectangle}; " +
                    $"originalFocusedId='{originalFocus}'; focusedId='{focused?.AutomationId}'; focusedName='{focused?.Name}'; " +
                    $"owner='{Find(window, "Email").Current.Name}'; " +
                    $"originalRows={DescribeBrowsingRows(originalPosition)}; " +
                    $"observedRows={(observedPosition is null ? "unavailable" : DescribeBrowsingRows(observedPosition))}. " +
                    "No corrective actions were attempted.", error);
            }
            Console.WriteLine($"PASS: browsing restored every original visible Person at its original position; compact={compact}; " +
                $"originalPercent={offset}; observedPercent={observedOffset}; originalViewPercent={originalView}; " +
                $"observedViewPercent={scroll.Current.VerticalViewSize}.");
            CaptureVisualEvidence(window, compact ? "search-browsing-restored-compact" : "search-browsing-restored-wide");
            scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            Await(() => ((ExpandCollapsePattern)Find(Find(window, "People"), "morgan@example.com")
                .GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState == ExpandCollapseState.Expanded);
        }
        ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
        Await(() => !IsVisible(window, "OpenPeople"));
    }

    private static void AssertConstrainedReportingNames(AutomationElement window, bool compact, string workspace)
    {
        var owner = CurrentPersonEmail(window);
        var tree = Find(window, "People");
        var scroll = (ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern);
        if (scroll.Current.HorizontallyScrollable)
            throw new InvalidOperationException("Reporting names must not require horizontal scrolling.");
        if (!compact)
        {
            scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
            var branch = ControlReadiness.AwaitControl(() => Find(tree, "depth00@example.com"),
                row => !row.Current.IsOffscreen && row.Current.BoundingRectangle.IntersectsWith(tree.Current.BoundingRectangle), Await);
            var host = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle;
            var originalPercent = RenderedPeoplePercent(window);
            DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * DpiScale(window)) * .45);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - 45) < 1);
            var quiet = Stopwatch.StartNew();
            Await(() => quiet.Elapsed >= TimeSpan.FromSeconds(2.1) &&
                Math.Abs(RenderedPeoplePercent(window) - 45) < 1);
            RightClickReportingRow(window, branch, "bounded-name-expansion", tree);
            AutomationElement? menu = null;
            Await(() => (menu = ReportingMenu(window)) is not null);
            ((InvokePattern)Find(menu ?? throw new InvalidOperationException("Reporting menu disappeared."),
                "ExpandSubtree").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            Await(() => !IsVisible(window, "CancelTreeExpansion") &&
                ((ExpandCollapsePattern)Find(tree, "depth00@example.com").GetCurrentPattern(ExpandCollapsePattern.Pattern))
                    .Current.ExpandCollapseState == ExpandCollapseState.Expanded);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - 50) < 1);
            var grown = Find(window, "PeopleNavigation").Current.BoundingRectangle.Width;
            if (Find(window, "ProfileScroll").Current.BoundingRectangle.Width / DpiScale(window) < 408 ||
                scroll.Current.HorizontallyScrollable || CurrentPersonEmail(window) != owner)
                throw new InvalidOperationException("Rendered automatic growth violated opposing minimums, browsing identity or no-horizontal-scroll.");
            CaptureVisualEvidence(window, "reporting-automatic-bulk-growth");
            scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
            Await(() => Math.Abs(Find(window, "PeopleNavigation").Current.BoundingRectangle.Width - grown) < 1);
            DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * DpiScale(window)) * .45);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - 45) < 1);
            var divider = Find(window, "PeopleDivider");
            divider.SetFocus();
            Await(() => divider.Current.HasKeyboardFocus);
            var beforeKey = Find(window, "PeopleNavigation").Current.BoundingRectangle.Width;
            PressCopyKey(0x25);
            Await(() => Math.Abs(Find(window, "PeopleNavigation").Current.BoundingRectangle.Width -
                beforeKey + 10 * DpiScale(window)) < 1);
            var manual = Find(window, "PeopleNavigation").Current.BoundingRectangle.Width;
            quiet.Restart();
            Await(() => quiet.Elapsed >= TimeSpan.FromSeconds(2.1) &&
                Math.Abs(Find(window, "PeopleNavigation").Current.BoundingRectangle.Width - manual) < 1);
            CaptureVisualEvidence(window, "reporting-manual-overflow-pause");
            var manualPercent = RenderedPeoplePercent(window);
            using (var peer = OpenSmokeWorkspace(workspace))
            {
                var original = peer.GetRelationships(owner)!.Person;
                var liveName = "Live tree " + new string('W', 200);
                var liveHeading = $"{liveName} ({original.DirectoryName})";
                var refreshedHeading = "Accepted refresh " + liveHeading;
                Click(window, "EditPreferredName");
                var entry = PreferredNameEntry(window);
                Set(entry, "PreferredName", liveName);
                Click(entry, "SavePreferredName");
                Await(() => Find(window, "ProfileHeading").Current.Name == liveHeading &&
                    FindPreferredNameEntry(window) is null);
                quiet.Restart();
                Await(() => quiet.Elapsed >= TimeSpan.FromSeconds(2.1) &&
                    Math.Abs(Find(window, "PeopleNavigation").Current.BoundingRectangle.Width - manual) < 1);
                PublishSmokePreferredName(workspace, owner, "Accepted refresh " + liveName,
                    () => PublishSmokeWorkspace(window, workspace, SmokeSnapshotFolder(workspace)));
                Await(() => Find(window, "ProfileHeading").Current.Name == refreshedHeading);
                foreach (var size in new[] { 700d, 1100d, 959d, 960d, 961d })
                {
                    var chrome = window.Current.BoundingRectangle.Width / DpiScale(window) -
                        Find(window, "AdaptiveWorkspace").Current.BoundingRectangle.Width / DpiScale(window);
                    ResizeWindow(window, size is 700 or 1100 ? size : size + chrome, 900);
                    var wide = size >= 960;
                    Await(() => IsVisible(window, "OpenPeople") != wide);
                    if (!wide) EnsurePeopleBrowsing(window);
                    quiet.Restart();
                    Await(() =>
                    {
                        var currentScale = DpiScale(window);
                        var usable = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle.Width / currentScale - 8;
                        var expected = Math.Clamp(usable * manualPercent / 100, 240, Math.Max(240, usable - 420));
                        return quiet.Elapsed >= TimeSpan.FromSeconds(2.1) &&
                            (!wide || Math.Abs(Find(window, "PeopleNavigation").Current.BoundingRectangle.Width / currentScale - expected) < 1);
                    });
                    if (CurrentPersonEmail(window) != owner ||
                        ((ScrollPattern)Find(window, "People").GetCurrentPattern(ScrollPattern.Pattern)).Current.HorizontallyScrollable ||
                        Find(window, "ProfileHeading").Current.Name != refreshedHeading)
                        throw new InvalidOperationException("Live edit/accepted refresh or geometry defeated manual precedence, full accessible identity or bounded tree browsing.");
                    CaptureVisualEvidence(window, $"reporting-live-manual-{size:0}");
                }
                ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Maximized);
                Await(() => !IsVisible(window, "OpenPeople") &&
                    Math.Abs(RenderedPeoplePercent(window) - manualPercent) < 1);
                CaptureVisualEvidence(window, "reporting-live-manual-maximized");
                PublishSmokePreferredName(workspace, owner, original.PreferredName,
                    () => PublishSmokeWorkspace(window, workspace, SmokeSnapshotFolder(workspace)));
                Await(() => Find(window, "ProfileHeading").Current.Name == original.Heading);
                Console.WriteLine($"PASS: real name Save and accepted file refresh preserve full accessible identity and manual pause at compact/ordinary/959/960/961/maximized geometry; observed DPI={GetDpiForWindow((IntPtr)window.Current.NativeWindowHandle)}. Dynamic monitor/DPI changes are not supplied by this fixed-DPI hosted harness.");
            }
            host = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle;
            CapturePeopleWidthBoundary(window, workspace, originalPercent, "people-width-before-manual-restoration");
            DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * DpiScale(window)) * originalPercent / 100);
            Await(() => Math.Abs(RenderedPeoplePercent(window) - originalPercent) < 1);
            CapturePeopleWidthBoundary(window, workspace, originalPercent, "people-width-after-manual-restoration");
            Console.WriteLine("PASS: rendered bulk growth reaches the 50% ceiling, scrolling stays stable, and physical/keyboard manual narrowing survives expanded overflow.");
        }
        scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
        var row = ControlReadiness.AwaitControl(() => Find(tree, "depth22@example.com"),
            value => !value.Current.IsOffscreen, Await);
        var header = row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        var disclosure = Find(row, "Expander");
        var viewport = tree.Current.BoundingRectangle;
        var scale = DpiScale(window);
        const string displayed = "ZZZ Nested Preferred with a deliberately long complete name that must remain discoverable at every reporting depth (ZZZ Nested Directory 22)";
        var accessible = $"{displayed} (depth22@example.com); Directory name: ZZZ Nested Directory 22";
        if (row.Current.Name != accessible || header is null || header.Current.Name != displayed ||
            header.Current.BoundingRectangle.Width / scale < 30 ||
            header.Current.BoundingRectangle.Width / scale >= 300 ||
            !viewport.Contains(header.Current.BoundingRectangle) ||
            !viewport.Contains(disclosure.Current.BoundingRectangle) || !disclosure.Current.IsEnabled ||
            disclosure.Current.IsOffscreen || scroll.Current.HorizontallyScrollable || CurrentPersonEmail(window) != owner)
            throw new InvalidOperationException($"Clipped deep reporting identity/disclosure is not accessible inside People: compact={compact}; " +
                $"name={row.Current.Name}; header={header?.Current.BoundingRectangle}; viewport={viewport}; arrow={disclosure.Current.BoundingRectangle}.");
        var bounds = header.Current.BoundingRectangle;
        CaptureVisualEvidence(window, compact ? "reporting-clipped-name-before-compact" : "reporting-clipped-name-before-wide");
        if (!SetCursorPos((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2)))
            throw new InvalidOperationException("Hosted reporting-name hover could not move the pointer.");
        Await(() => AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolTip))) is { } tooltip &&
            !tooltip.Current.IsOffscreen && tooltip.Current.Name == accessible);
        CaptureVisualEvidence(window, compact ? "reporting-clipped-name-hover-compact" : "reporting-clipped-name-hover-wide");
        var query = Find(window, "SearchQuery").Current.BoundingRectangle;
        if (!SetCursorPos((int)(query.Left + query.Width / 2), (int)(query.Top + query.Height / 2)))
            throw new InvalidOperationException("Hosted reporting-name hover could not leave the row.");
        Console.WriteLine($"PASS: bounded deep reporting header, full Preferred/Directory hover and accessible identity without horizontal scrolling; compact={compact}.");
    }

    private static TreeItemRealization.BrowsingPosition ReadBrowsingPosition(AutomationElement tree)
    {
        var viewport = tree.Current.BoundingRectangle;
        var rows = tree.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem))
            .Cast<AutomationElement>().Select(row => row.Current)
            .Where(row => !row.IsOffscreen && !row.BoundingRectangle.IsEmpty &&
                row.BoundingRectangle.IntersectsWith(viewport))
            .Select(row => new TreeItemRealization.BrowsingRow(row.AutomationId,
                row.BoundingRectangle.Left - viewport.Left, row.BoundingRectangle.Top - viewport.Top)).ToArray();
        if (rows.Length == 0 || rows.Any(row => string.IsNullOrEmpty(row.Email)))
            throw new InvalidOperationException("Browsing restoration requires actual visible Person identities and geometry.");
        return new(((ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern)).Current.VerticalScrollPercent, rows);
    }

    private static string DescribeBrowsingRows(TreeItemRealization.BrowsingPosition position) =>
        string.Join("; ", position.Rows.Select(row => $"{row.Email}:({row.Left:F1},{row.Top:F1})"));

    private static bool IsVisible(AutomationElement window, string id) =>
        window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)) is { } element &&
        !element.Current.IsOffscreen;

    private static void EnsurePeopleBrowsing(AutomationElement window) =>
        ControlReadiness.PreparePeopleBrowsing(
            () => Value(window, "SearchQuery"), () => Set(window, "SearchQuery", ""),
            () => IsVisible(window, "OpenPeople") && !IsVisible(window, "PeopleNavigation"),
            () => Click(window, "OpenPeople"), () => IsVisible(window, "People"), Await);

    private static void SelectVisibleTreeReport(AutomationElement window, string managerEmail, string reportEmail) =>
        PersonSelection.Request(PersonSelection.Mode.Ordinary, () => AwaitLocalWorkIdle(window), () =>
        {
            EnsurePeopleBrowsing(window);
            var tree = Find(window, "People");
            var scroll = (ScrollPattern)tree.GetCurrentPattern(ScrollPattern.Pattern);
            AutomationElement? FindRow(string email) => tree.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, email),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
            bool HeaderVisible(AutomationElement row)
            {
                try
                {
                    var header = row.FindFirst(TreeScope.Children,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                    if (header is null || header.Current.IsOffscreen || !row.Current.IsEnabled) return false;
                    var bounds = header.Current.BoundingRectangle;
                    var viewport = tree.Current.BoundingRectangle;
                    return !bounds.IsEmpty && bounds.Left >= viewport.Left && bounds.Left < viewport.Right &&
                        bounds.Top >= viewport.Top && bounds.Bottom <= viewport.Bottom &&
                        header.TryGetClickablePoint(out var point) && viewport.Contains(point);
                }
                catch (ElementNotAvailableException) { return false; }
            }
            AutomationElement? manager = null;
            var report = TreeItemRealization.PrepareVisibleReport(
                exposeManager: () =>
                {
                    if (scroll.Current.VerticallyScrollable)
                        scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
                    Await(() => (manager = FindRow(managerEmail)) is not null && HeaderVisible(manager));
                },
                expandManager: () =>
                {
                    var expansion = (ExpandCollapsePattern)manager!.GetCurrentPattern(ExpandCollapsePattern.Pattern);
                    TreeItemRealization.AwaitExpanded(true,
                        () => expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                        expansion.Expand, Await);
                },
                exposeReport: () =>
                {
                    AutomationElement? candidate = null;
                    Await(() => (candidate = FindRow(reportEmail)) is not null);
                    ((ScrollItemPattern)candidate!.GetCurrentPattern(ScrollItemPattern.Pattern)).ScrollIntoView();
                },
                findCurrentVisibleReport: () =>
                {
                    var current = FindRow(reportEmail);
                    return current is not null && HeaderVisible(current) ? current : null;
                },
                awaitState: Await);
            ((SelectionItemPattern)report.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }, () => Await(() => Find(window, "Email").Current.Name == reportEmail));

    private static void AssertReportingTreeMenu(AutomationElement window, string managerEmail, string reportEmail, string state)
    {
        HarnessRuntime.Run("native-reporting-tree-menu-" + state,
            () => AssertReportingTreeMenuCore(window, managerEmail, reportEmail, state));
        HarnessRuntime.Checkpoint("reporting-tree-menu-complete-" + state);
    }

    private static AutomationElement? ReportingMenu(AutomationElement window) =>
        AutomationElement.RootElement.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, window.Current.ProcessId),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
            new PropertyCondition(AutomationElement.ClassNameProperty, "ContextMenu")))
        .Cast<AutomationElement>().FirstOrDefault(menu => !menu.Current.IsOffscreen);

    private static void RightClickReportingRow(AutomationElement window, AutomationElement row, string state,
        AutomationElement? peopleTree = null)
    {
        var bounds = row.Current.BoundingRectangle;
        var viewport = (peopleTree ?? Find(window, "People")).Current.BoundingRectangle;
        var (x, y) = TreeItemRealization.ReportingHeaderPoint(
            (bounds.Left, bounds.Top, bounds.Width, bounds.Height),
            (viewport.Left, viewport.Top, viewport.Width, viewport.Height), DpiScale(window));
        if (!viewport.Contains(new Point(x, y)) || row.Current.IsOffscreen || !SetCursorPos((int)x, (int)y))
            throw new InvalidOperationException($"The reporting row header is not reachable at {state}: {row.Current.AutomationId}, {bounds}, {viewport}.");
        mouse_event(8, 0, 0, 0, 0);
        mouse_event(16, 0, 0, 0, 0);
    }

    private static void AssertReportingTreeMenuCore(AutomationElement window, string managerEmail, string reportEmail, string state)
    {
        var writingIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "Email", "DirectoryName", "ProfileEditingState", "DirectoryNameEditor", "Alias", "JobTitle",
            "Department", "OfficeBuilding", "OfficeNumber", "OfficeState", "OfficeCountry", "LinkedInProfileUrl",
            "PersonNoteHeading", "TeamNoteHeading", "PersonNoteTitle", "PersonNoteMarkdown", "TeamNoteTitle",
            "TeamNoteMarkdown", "PersonNoteStatus", "TeamNoteStatus"
        };
        var commandTargetEmail = managerEmail;
        AutomationElement[] CaptureRetention() => ControlReadiness.AwaitControl(CaptureRetentionCore,
            controls => controls.Any(control => control.Cached.AutomationId == "Email"), Await);
        AutomationElement[] CaptureRetentionCore()
        {
            var ids = writingIds.Concat(["People", "PeopleNavigation", "OpenPeople"]);
            var rows = new[] { managerEmail, reportEmail, "alex@example.com", "menu-outside@example.com" }
                .Distinct().Select(id => (System.Windows.Automation.Condition)new PropertyCondition(
                    AutomationElement.AutomationIdProperty, id)).ToArray();
            var conditions = ids.Select(id => (System.Windows.Automation.Condition)new PropertyCondition(AutomationElement.AutomationIdProperty, id))
                .Append(new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
                    new OrCondition(rows)))
                .ToArray();
            using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
            var cache = new CacheRequest { TreeScope = TreeScope.Element };
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.HelpTextProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.HasKeyboardFocusProperty);
            cache.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
            cache.Add(ValuePattern.ValueProperty);
            AutomationElementCollection controls;
            using (cache.Activate())
                controls = window.FindAll(TreeScope.Descendants, new OrCondition(conditions));
            return controls.Cast<AutomationElement>().ToArray();
        }
        string[] Writing(AutomationElement[] controls) =>
            controls.Where(element => writingIds.Contains(element.Cached.AutomationId))
                .OrderBy(element => element.Cached.AutomationId)
                .Select(element => $"{element.Cached.AutomationId}:{element.Cached.Name}:{element.Cached.HelpText}:" +
                    element.GetCachedPropertyValue(ValuePattern.ValueProperty)).ToArray();
        AutomationElement Captured(AutomationElement[] controls, string id) =>
            controls.FirstOrDefault(element => element.Cached.AutomationId == id) ??
                throw new InvalidOperationException("Missing actual UI control: " + id);
        bool Visible(AutomationElement[] controls, string id) =>
            controls.FirstOrDefault(element => element.Cached.AutomationId == id) is { } control && !control.Cached.IsOffscreen;
        var initial = CaptureRetention();
        var panelWasOpen = Visible(initial, "PeopleNavigation");
        var compact = Visible(initial, "OpenPeople");
        var owner = Captured(initial, "Email").Cached.Name;
        var before = Writing(initial);
        EnsurePeopleBrowsing(window);
        bool ArchivedListShown() => ((TogglePattern)Find(window, "ShowArchivedPeople")
            .GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;
        void ToggleArchivedList() => ((TogglePattern)Find(window, "ShowArchivedPeople")
            .GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        var archivedInitiallyShown = TreeItemRealization.PrepareArchivedListForMenu(ArchivedListShown, ToggleArchivedList, () =>
        {
            var tree = Find(window, "People");
            var bounds = tree.Current.BoundingRectangle;
            return !tree.Current.IsOffscreen && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;
        }, Await);
        var peopleTree = Find(window, "People");
        var treeScroll = (ScrollPattern)peopleTree.GetCurrentPattern(ScrollPattern.Pattern);
        ControlReadiness.ScrollToTopIfScrollable(() => treeScroll.Current.VerticallyScrollable,
            () => treeScroll.SetScrollPercent(ScrollPattern.NoScroll, 0));
        var rowIdentity = new CacheRequest { TreeScope = TreeScope.Element };
        rowIdentity.Add(AutomationElement.AutomationIdProperty);
        rowIdentity.Add(AutomationElement.ControlTypeProperty);
        bool CurrentRow(AutomationElement row, string email)
        {
            try
            {
                using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.Observation);
                var current = row.GetUpdatedCache(rowIdentity);
                return current.Cached.AutomationId == email && current.Cached.ControlType == ControlType.TreeItem;
            }
            catch (ElementNotAvailableException) { return false; }
        }
        // Retain only live providers; identity and all asserted state are freshly observed.
        var Row = TreeItemRealization.ReportingRows(email => Find(peopleTree, email), CurrentRow);
        ExpandCollapsePattern Expansion(string email) => (ExpandCollapsePattern)Row(email).GetCurrentPattern(ExpandCollapsePattern.Pattern);
        AutomationElement? Menu() => ReportingMenu(window);
        void RightClickRow(string email)
        {
            commandTargetEmail = email;
            RightClickReportingRow(window, Row(email), state, peopleTree);
        }
        void AssertRetained(TreeItemRealization.MenuRetentionBoundary boundary = TreeItemRealization.MenuRetentionBoundary.Command,
            Action<AutomationElement[]>? assertScope = null)
        {
            TreeItemRealization.AssertMenuRetention(boundary, CaptureRetention, controls =>
            {
                if (Captured(controls, "Email").Cached.Name != owner || !before.SequenceEqual(Writing(controls)) ||
                    !Visible(controls, "People") || compact && !Visible(controls, "PeopleNavigation"))
                    throw new InvalidOperationException($"A tree presentation action changed the profile/writing or dismissed compact People at {state}.");
                assertScope?.Invoke(controls);
            }, controls =>
            {
                var viewport = Captured(controls, "People").Cached.BoundingRectangle;
                foreach (var email in new[] { managerEmail, commandTargetEmail }.Distinct())
                {
                    var row = Captured(controls, email);
                    var bounds = row.Cached.BoundingRectangle;
                    if (row.Cached.IsOffscreen || bounds.Top < viewport.Top || bounds.Top + 20 > viewport.Bottom)
                        throw new InvalidOperationException($"Tree collapse lost its target row at {state}: {email}.");
                }
            });
        }
        void AssertNoMenu()
        {
            var observation = System.Diagnostics.Stopwatch.StartNew();
            Await(() => observation.ElapsedMilliseconds >= 200);
            if (Menu() is not null)
                throw new InvalidOperationException($"A leaf or fully reset branch opened an empty/no-op tree menu at {state}.");
            AssertRetained();
        }
        void ActFromMenu(string action, bool keyboard, string[]? expected = null,
            Action<AutomationElement[]>? assertScope = null)
        {
            AutomationElement? menu = null;
            Await(() => (menu = Menu()) is not null);
            var actions = menu!.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)).Cast<AutomationElement>()
                .Where(item => !item.Current.IsOffscreen).ToArray();
            expected ??= [action];
            if (!actions.Select(item => item.Current.Name).SequenceEqual(expected) || actions.Any(item => !item.Current.IsEnabled))
                throw new InvalidOperationException($"The tree menu contains a no-op, duplicate or unimplemented action at {state}.");
            var opening = CaptureRetention();
            if (Captured(opening, "Email").Cached.Name != owner || !before.SequenceEqual(Writing(opening)))
                throw new InvalidOperationException($"Opening the tree menu navigated or submitted retained writing at {state}.");
            var actionIndex = Array.FindIndex(actions, item => item.Current.Name == action);
            if (actionIndex < 0)
                throw new InvalidOperationException($"The tree menu omitted its requested supported action at {state}: {action}.");
            if (keyboard)
            {
                for (var index = 0; index <= actionIndex; index++)
                    PressCopyKey(0x28);
                PressCopyKey(0x0D);
            }
            else PrimaryClick(() => actions.Single(item => item.Current.Name == action));
            var expectedState = action == "Expand subtree" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            Await(() => Menu() is null && (action == "Collapse other branches" ||
                Expansion(managerEmail).Current.ExpandCollapseState == expectedState));
            if (action == "Expand subtree")
                Await(() => peopleTree.Current.ItemStatus.StartsWith("Expanded all available reporting levels:", StringComparison.Ordinal));
            AssertRetained(assertScope: assertScope);
        }
        void ToggleDisclosure(string email)
        {
            var arrow = Row(email).FindFirst(TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "Expander"),
                new PropertyCondition(AutomationElement.NameProperty, "Expand or collapse reporting subtree")));
            if (arrow is null || !arrow.Current.IsEnabled || arrow.Current.IsOffscreen ||
                !arrow.TryGetCurrentPattern(TogglePattern.Pattern, out var provider))
                throw new InvalidOperationException($"The reporting disclosure Toggle provider is unavailable at {state}: {email}.");
            ((TogglePattern)provider).Toggle();
        }
        void PrepareOutsideBranch()
        {
            TreeItemRealization.PrepareMenuBranches(["alex@example.com", "menu-outside@example.com"],
                email => Expansion(email).Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                (email, input) =>
                {
                    if (input != TreeItemRealization.MenuBranchInput.DisclosureToggle)
                        throw new InvalidOperationException("Outside fixture preparation must use identity-bound disclosure Toggle.");
                    ToggleDisclosure(email);
                }, Await);
        }
        void PrepareInitialMenuTarget()
        {
            commandTargetEmail = reportEmail;
            bool ContextVisible()
            {
                var controls = CaptureRetention();
                var viewport = Captured(controls, "People").Cached.BoundingRectangle;
                return new[] { managerEmail, reportEmail }.All(email =>
                {
                    var row = Captured(controls, email);
                    var bounds = row.Cached.BoundingRectangle;
                    return !row.Cached.IsOffscreen && bounds.Top >= viewport.Top && bounds.Top + 20 <= viewport.Bottom;
                });
            }
            TreeItemRealization.AwaitVisible(() => Row(reportEmail), row =>
            {
                if (ContextVisible()) return;
                if (!row.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var provider))
                    throw new InvalidOperationException($"The initial menu target cannot be realized at {state}: {reportEmail}.");
                ((ScrollItemPattern)provider).ScrollIntoView();
            }, _ => ContextVisible(), Await);
            AssertRetained();
        }
        bool Expanded(AutomationElement[] controls, string email) =>
            Captured(controls, email).GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty)
                .Equals(ExpandCollapseState.Expanded);
        void OutsideReset(AutomationElement[] controls)
        {
            if (!Expanded(controls, managerEmail) || Expanded(controls, "alex@example.com"))
                throw new InvalidOperationException($"Leaf outside collapse lost its ancestor or retained outside expansion at {state}.");
        }
        void CollapseFromMenu(bool keyboard, string action = "Collapse subtree", string[]? expected = null,
            Action<AutomationElement[]>? assertScope = null) => ActFromMenu(action, keyboard, expected, assertScope);
        void ExpandFromMenu(bool keyboard) => ActFromMenu("Expand subtree", keyboard);
        var branch = Expansion(managerEmail);
        void ObserveExpansion(string phase, string boundary, string? input = null)
        {
            try
            {
                var cache = new CacheRequest { TreeScope = TreeScope.Element };
                foreach (var property in new[] { AutomationElement.AutomationIdProperty, AutomationElement.NameProperty,
                    AutomationElement.IsOffscreenProperty, AutomationElement.BoundingRectangleProperty,
                    AutomationElement.HasKeyboardFocusProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
                    ExpandCollapsePattern.ExpandCollapseStateProperty })
                    cache.Add(property);
                var detailedControlsCaptured = boundary == "failed-observation";
                AutomationElement[] controls = [];
                if (detailedControlsCaptured)
                {
                    using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.UiaDiscovery);
                    using (cache.Activate())
                        controls = window.FindAll(TreeScope.Descendants, new OrCondition(
                            new[] { "Email", "People", "PeopleNavigation", "OpenPeople", "ProfileEditingState", managerEmail, reportEmail }
                                .Select(id => new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray()))
                            .Cast<AutomationElement>().ToArray();
                }
                var focus = AutomationElement.FocusedElement;
                Console.WriteLine("TREE-MENU-EXPANSION " + JsonSerializer.Serialize(new
                {
                    state, phase, boundary, input, managerEmail, reportEmail,
                    revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    monotonicTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                    monotonicFrequency = System.Diagnostics.Stopwatch.Frequency,
                    retainedProviderState = branch.Current.ExpandCollapseState.ToString(),
                    focusedId = focus?.Current.ProcessId == window.Current.ProcessId ? focus.Current.AutomationId : null,
                    detailedControlsCaptured,
                    controls = controls.Select(control => new
                    {
                        id = control.Cached.AutomationId, name = control.Cached.Name,
                        offscreen = control.Cached.IsOffscreen, focused = control.Cached.HasKeyboardFocus,
                        bounds = control.Cached.BoundingRectangle.ToString(),
                        expansion = (bool)control.GetCachedPropertyValue(AutomationElement.IsExpandCollapsePatternAvailableProperty)
                            ? control.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty).ToString() : null
                    }).ToArray(),
                    interpretation = "Non-atomic native observations, not readiness or a confirmed cause. Detailed window controls are captured only on failure; the separate fresh retention snapshots remain required. No actions are replayed."
                }));
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                Console.Error.WriteLine($"TREE-MENU-EXPANSION-DIAGNOSTIC-FAULT state={state}; phase={phase}; boundary={boundary}; {error}");
            }
        }
        void ReexpandForMenu(string phase,
            TreeItemRealization.MenuRetentionBoundary retentionBoundary = TreeItemRealization.MenuRetentionBoundary.Command)
        {
            ObserveExpansion(phase, "before-request");
            try
            {
                TreeItemRealization.MenuBranchInput? requestedInput = null;
                TreeItemRealization.PrepareMenuBranch(
                    () => Expansion(managerEmail).Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                    input =>
                    {
                        requestedInput = input;
                        if (input == TreeItemRealization.MenuBranchInput.ExpandCollapseProvider)
                        {
                            branch.Expand();
                        }
                        else if (input == TreeItemRealization.MenuBranchInput.DisclosureArrow)
                        {
                            var row = Row(managerEmail);
                            var bounds = row.Current.BoundingRectangle;
                            var viewport = peopleTree.Current.BoundingRectangle;
                            var scale = DpiScale(window);
                            var point = new Point(bounds.Left + 9 * scale, bounds.Top + 14 * scale);
                            if (row.Current.IsOffscreen || !viewport.Contains(point) ||
                                !SetCursorPos((int)point.X, (int)point.Y))
                                throw new InvalidOperationException($"The reporting disclosure arrow is not reachable at {state}: {managerEmail}, {bounds}, {viewport}.");
                            mouse_event(2, 0, 0, 0, 0);
                            mouse_event(4, 0, 0, 0, 0);
                        }
                        else
                        {
                            var arrow = Row(managerEmail).FindFirst(TreeScope.Children, new AndCondition(
                                new PropertyCondition(AutomationElement.AutomationIdProperty, "Expander"),
                                new PropertyCondition(AutomationElement.NameProperty, "Expand or collapse reporting subtree")));
                            if (arrow is null || !arrow.Current.IsEnabled || arrow.Current.IsOffscreen ||
                                !arrow.TryGetCurrentPattern(TogglePattern.Pattern, out var provider))
                                throw new InvalidOperationException($"The reporting disclosure Toggle provider is unavailable at {state}: {managerEmail}.");
                            var toggle = (TogglePattern)provider;
                            if (toggle.Current.ToggleState == ToggleState.Off) toggle.Toggle();
                            else if (toggle.Current.ToggleState != ToggleState.On)
                                throw new InvalidOperationException($"The reporting disclosure Toggle state is unavailable at {state}: {managerEmail}.");
                        }
                        ObserveExpansion(phase, "returned-request", input.ToString());
                    }, Await);
                ObserveExpansion(phase, requestedInput.HasValue ? "prepared-state" : "already-expanded", requestedInput?.ToString());
                AssertRetained(retentionBoundary);
            }
            catch (Exception error) when (error is TimeoutException or ElementNotAvailableException or InvalidOperationException or COMException)
            {
                ObserveExpansion(phase, "failed-observation");
                CaptureFailureEvidence(window, state + "-" + phase + "-expansion-failure");
                throw;
            }
        }
        ReexpandForMenu("initial");
        PrepareOutsideBranch();
        Find(window, "SearchQuery").SetFocus();
        Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
        // Fixture expansion may displace this leaf. Never realize a failed command-retention target.
        PrepareInitialMenuTarget();
        RightClickRow(reportEmail);
        CollapseFromMenu(keyboard: false, "Collapse other branches", ["Collapse other branches"], OutsideReset);
        Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
        RightClickRow(reportEmail);
        AssertNoMenu();
        RightClickRow(managerEmail);
        CollapseFromMenu(keyboard: false);
        Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
        RightClickRow(managerEmail);
        ExpandFromMenu(keyboard: false);
        Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
        if (owner == reportEmail)
        {
            ReexpandForMenu("report-focus");
            Row(reportEmail).SetFocus();
            Await(() => Row(reportEmail).Current.HasKeyboardFocus);
            RightClickRow("alex@example.com");
            CollapseFromMenu(keyboard: false, "Collapse other branches", ["Expand subtree", "Collapse other branches"], controls =>
            {
                if (Expanded(controls, managerEmail) || Expanded(controls, "alex@example.com"))
                    throw new InvalidOperationException($"Outside collapse failed to hide the focused branch or automatically expanded its target at {state}.");
            });
            Await(() => Row("alex@example.com").Current.HasKeyboardFocus);
            ReexpandForMenu("report-focus-after-outside");
            Row(reportEmail).SetFocus();
            Await(() => Row(reportEmail).Current.HasKeyboardFocus);
            RightClickRow(managerEmail);
            CollapseFromMenu(keyboard: false);
            Await(() => Row(managerEmail).Current.HasKeyboardFocus);
            foreach (var appsKey in new[] { true, false })
            {
                ReexpandForMenu(appsKey ? "apps-menu" : "shift-f10-menu");
                commandTargetEmail = managerEmail;
                if (appsKey)
                {
                    TreeItemRealization.PrepareMenuBranch(
                        () => Expansion("alex@example.com").Current.ExpandCollapseState == ExpandCollapseState.Expanded,
                        input =>
                        {
                            if (input != TreeItemRealization.MenuBranchInput.DisclosureToggle)
                                throw new InvalidOperationException("Keyboard outside fixture requires identity-bound disclosure Toggle.");
                            ToggleDisclosure("alex@example.com");
                        }, Await);
                    PressCopyKey(0x5D);
                    CollapseFromMenu(keyboard: true, "Collapse other branches",
                        ["Collapse subtree", "Collapse other branches"], OutsideReset);
                    Await(() => Row(managerEmail).Current.HasKeyboardFocus);
                }
                if (appsKey) PressCopyKey(0x5D);
                else
                {
                    keybd_event(0x10, 0, 0, 0);
                    try { PressCopyKey(0x79); }
                    finally { keybd_event(0x10, 0, 2, 0); }
                }
                CollapseFromMenu(keyboard: true);
                Await(() => Row(managerEmail).Current.HasKeyboardFocus);
                if (appsKey) PressCopyKey(0x5D);
                else
                {
                    keybd_event(0x10, 0, 0, 0);
                    try { PressCopyKey(0x79); }
                    finally { keybd_event(0x10, 0, 2, 0); }
                }
                ExpandFromMenu(keyboard: true);
                Await(() => Row(managerEmail).Current.HasKeyboardFocus);
            }
        }
        RightClickRow(managerEmail);
        CollapseFromMenu(keyboard: false);
        CaptureVisualEvidence(window, state + "-tree-collapse-retained");
        Set(window, "SearchQuery", "tree action unmatched query");
        Await(() => !IsVisible(window, "People"));
        Click(window, "ClearSearch");
        Await(() => IsVisible(window, "People"));
        if (Expansion(managerEmail).Current.ExpandCollapseState != ExpandCollapseState.Collapsed)
            throw new InvalidOperationException($"Search-clear resurrected recursively reset tree expansion at {state}.");
        AssertRetained();
        TreeItemRealization.PrepareMenuBranch(
            () => Expansion("alex@example.com").Current.ExpandCollapseState == ExpandCollapseState.Expanded,
            input =>
            {
                if (input != TreeItemRealization.MenuBranchInput.DisclosureToggle)
                    throw new InvalidOperationException("Outside restoration probe requires identity-bound disclosure Toggle.");
                ToggleDisclosure("alex@example.com");
            }, Await);
        AssertRetained(assertScope: controls =>
        {
            if (Expanded(controls, managerEmail) || Expanded(controls, "menu-outside@example.com"))
                throw new InvalidOperationException($"Search-clear or reopening outside expansion resurrected recursively reset state at {state}.");
        });
        ToggleDisclosure("alex@example.com");
        Await(() => Expansion("alex@example.com").Current.ExpandCollapseState == ExpandCollapseState.Collapsed);
        ReexpandForMenu("restore-fixture", TreeItemRealization.MenuRetentionBoundary.OrdinaryFixtureRestoration);
        TreeItemRealization.RestoreArchivedListAfterMenu(archivedInitiallyShown, ArchivedListShown, ToggleArchivedList, Await);
        var restored = CaptureRetention();
        if (Captured(restored, "Email").Cached.Name != owner || !before.SequenceEqual(Writing(restored)) ||
            !Visible(restored, "PeopleNavigation"))
            throw new InvalidOperationException($"Archived-list fixture restoration changed the profile/writing or closed People at {state}.");
        if (compact && !panelWasOpen)
            DismissCompactPeopleOverlay(window);
    }

    private static void AssertResponsiveProfileForm(AutomationElement window)
    {
        var scale = DpiScale(window);
        Rect Bounds(string id) => Find(window, id).Current.BoundingRectangle;
        static string? ExpectedResponsiveFormBadge(string email)
        {
            if (email == "avery@example.com") return null;
            foreach (var identity in CompactIdentityStateCases)
                if (identity.Email == email) return identity.ExpectedBadge;
            throw new InvalidOperationException("Unexpected Person open in responsive inline profile form: " + email);
        }
        void AtSize(string state)
        {
            string? email = null;
            var scroll = ControlReadiness.AwaitPattern(
                () => ControlObservation.Capture(window, "ProfileScroll", "Email"),
                observed =>
                {
                    var control = observed["ProfileScroll"].Cached;
                    return control.IsEnabled && !control.IsOffscreen && !control.BoundingRectangle.IsEmpty &&
                        control.BoundingRectangle.Width > 0 && control.BoundingRectangle.Height > 0 &&
                        observed.IsVisible("Email") && !string.IsNullOrEmpty(email = observed["Email"].Cached.Name);
                }, observed => observed["ProfileScroll"].TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern)
                    ? (ScrollPattern)pattern : null, Await);
            AssertPersonCategory(window, ExpectedResponsiveFormBadge(email!));
            if (scroll.Current.HorizontallyScrollable)
                throw new InvalidOperationException("Inline profile editing requires horizontal page scrolling.");
            if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
            var controls = ControlObservation.Capture(window, "Email", "SaveProfile", "CancelProfile",
                "ProfileEditingState", "ProfileScroll", "ChoosePhoto", "ClearPhoto");
            var identity = controls.Bounds("Email");
            var save = controls.Bounds("SaveProfile");
            var cancel = controls.Bounds("CancelProfile");
            if (!controls.IsVisible("ProfileEditingState") || !controls.IsVisible("SaveProfile") ||
                !controls.IsVisible("CancelProfile") || identity.Bottom > save.Top ||
                Math.Max(save.Bottom, cancel.Bottom) > controls.Bounds("ProfileScroll").Top + scale)
                throw new InvalidOperationException("The contextual profile lost its anchored identity or explicit actions.");
            foreach (var id in new[] { "ChoosePhoto", "ClearPhoto" })
            {
                var action = controls[id].Cached;
                var bounds = action.BoundingRectangle;
                if (action.IsOffscreen || !action.IsEnabled || bounds.IsEmpty ||
                    bounds.Bottom > controls.Bounds("ProfileScroll").Top + scale)
                    throw new InvalidOperationException($"Photo editing action is inaccessible above the shared scroll: {id}={bounds}.");
            }
            var actionOrder = window.FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ChoosePhoto"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ClearPhoto"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "CancelProfile"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SaveProfile")))
                .Cast<AutomationElement>().Select(element => element.Current.AutomationId);
            if (!actionOrder.SequenceEqual(new[] { "ChoosePhoto", "ClearPhoto", "CancelProfile", "SaveProfile" }))
                throw new InvalidOperationException("Profile action accessibility traversal must match its visual order.");
            CaptureVisualEvidence(window, state + "-top");
            Find(window, "DirectoryNameEditor").SetFocus();
            Await(() => Find(window, "DirectoryNameEditor").Current.HasKeyboardFocus);
            foreach (var id in new[] { "DirectoryNameEditor", "Alias", "JobTitle", "Department",
                "OfficeBuilding", "OfficeNumber", "OfficeState", "OfficeCountry", "LinkedInProfileUrl", "ManagerChoice" })
            {
                var editor = Find(window, id);
                Await(() => editor.Current.HasKeyboardFocus && !editor.Current.IsOffscreen);
                var field = ControlObservation.Capture(window, id, "ProfileScroll", "Email", "SaveProfile");
                var bounds = field.Bounds(id);
                var viewport = field.Bounds("ProfileScroll");
                if (!field[id].Cached.IsKeyboardFocusable || bounds.Width / scale < 180 ||
                    bounds.Left < viewport.Left - scale || bounds.Right > viewport.Right + scale ||
                    bounds.Top < viewport.Top - scale || bounds.Bottom > viewport.Bottom + scale ||
                    field.Bounds("Email") != identity || field.Bounds("SaveProfile") != save)
                    throw new InvalidOperationException($"Inline profile field {id} is clipped or moves identity/actions at {state}: {bounds}, viewport={viewport}.");
                if (id is not "ManagerChoice") PressCopyKey(0x09);
            }
            if (Bounds("ProfileSummary").Bottom > Bounds("NotesPane").Top + scale ||
                Find(window, "Email").Current.ControlType != ControlType.Text)
                throw new InvalidOperationException("Notes joined the profile draft or stable email became editable.");
            CaptureVisualEvidence(window, state + "-manager");
            AssertReportingTreeMenu(window, "casey@example.com", "avery@example.com", state);
        }
        ResizeWindow(window, 700, 500);
        AtSize("profile-inline-minimum-700-500");
        var compactToolbarBeforeDirty = CaptureToolbarGeometry(window);
        var savedOffice = Value(window, "OfficeNumber");
        Set(window, "OfficeNumber", "Unsaved minimum-window office");
        try
        {
            Await(() => Activity(window).StartsWith("Pending local edits", StringComparison.Ordinal) &&
                Find(window, "WorkspaceSaveStatus").Current.ItemStatus == "Blank");
            if (IsVisible(window, "OperationalNotice") || IsVisible(window, "RetryProfileSave") || IsVisible(window, "DiscardProfileDraft"))
                throw new InvalidOperationException("Dirty healthy Edit profile at 700x500 must not open OperationalNotice or profile Retry/Discard buttons.");
            AssertToolbarGeometryUnchanged(window, compactToolbarBeforeDirty, "compact-700-500-profile-dirty");
            AtSize("profile-inline-minimum-700-500-dirty");
        }
        finally { Set(window, "OfficeNumber", savedOffice); }
        CancelProfileEditing(window);
        foreach (var identityState in CompactIdentityStateCases)
        {
            QueryAndSelect(window, identityState.Email, identityState.Email,
                identityState.Archived ? "Archived" : "Current", "Profile:");
            AssertPersonCategory(window, identityState.ExpectedBadge);
            if (identityState.Archived)
            {
                ResizeWindow(window, 1100, 900);
                var archivedHost = Bounds("AdaptiveWorkspace");
                var archivedPeoplePercent = RenderedPeoplePercent(window);
                DragDivider(window, "PeopleDivider", archivedHost.Right - 20);
                Await(() => Math.Abs(Bounds("ProfileScroll").Width / scale - 408) < 2);
                AssertPersonCategory(window, identityState.ExpectedBadge);
                var photo = Find(window, "Photo").Current.BoundingRectangle;
                var marker = Find(window, "PersonArchivalStatus");
                if (marker.Current.IsOffscreen || marker.Current.Name != "Archived Person" ||
                    Bounds("ProfileScroll").Top - photo.Bottom > 17 * scale ||
                    marker.Current.BoundingRectangle.Right > Bounds("ProfileScroll").Right + scale)
                    throw new InvalidOperationException("Archived reading wraps or loses its visible marker at minimum Person allocation.");
                foreach (var id in new[] { "EditPreferredName", "ToggleFavorite", "EditProfile", "PersonMore" })
                {
                    var action = Find(window, id);
                    if (action.Current.IsOffscreen || !action.Current.IsEnabled || !action.Current.IsKeyboardFocusable ||
                        action.Current.BoundingRectangle.Bottom > photo.Bottom + scale)
                        throw new InvalidOperationException("Narrow archived reading displaced an identity action: " + id);
                }
                CaptureVisualEvidence(window, PersonCaptureState("profile-reading-narrow", identityState.Email));
                if (identityState.Email is "header-archived@example.com" or "v-header-archived@example.com")
                    AssertProfileHeadingTabOrder(window, expectCategoryBadge: identityState.ExpectedBadge is not null);
                DragDivider(window, "PeopleDivider", archivedHost.Left + (archivedHost.Width - 8 * scale) * archivedPeoplePercent / 100);
                ResizeWindow(window, 700, 500);
            }
            BeginProfileEditing(window);
            Find(window, "OfficeNumber").SetFocus();
            Await(() => Find(window, "OfficeNumber").Current.HasKeyboardFocus);
            var compactIdentityToolbar = CaptureToolbarGeometry(window);
            Set(window, "OfficeNumber", "Unsaved compact-state office");
            try
            {
                Await(() => Activity(window).StartsWith("Pending local edits", StringComparison.Ordinal) &&
                    Find(window, "WorkspaceSaveStatus").Current.ItemStatus == "Blank");
                if (IsVisible(window, "OperationalNotice") || IsVisible(window, "RetryProfileSave") || IsVisible(window, "DiscardProfileDraft"))
                    throw new InvalidOperationException("Dirty compact Edit profile must stay quiet without opening OperationalNotice or profile Retry/Discard.");
                AssertToolbarGeometryUnchanged(window, compactIdentityToolbar, "compact-identity-profile-dirty");
                var heading = Find(window, "ProfileHeading");
                if (heading.Current.BoundingRectangle.Height / scale > 33 ||
                    heading.Current.Name != identityState.ExpectedHeading ||
                    IsVisible(window, "PersonArchivalStatus") != identityState.Archived)
                    throw new InvalidOperationException("Compact saved-name or archived identity is not bounded and accessible.");
                AtSize(PersonCaptureState("profile-inline-minimum-700-500", identityState.Email));
            }
            finally { CancelProfileEditing(window); }
        }
        QueryAndSelect(window, "avery@example.com", "avery@example.com", "Current", "Profile:");
        BeginProfileEditing(window);
        ResizeWindow(window, 1100, 900);
        AtSize("profile-inline-ordinary-1100-900");
        foreach (var hostWidth in new[] { 959d, 960d, 961d })
        {
            var chrome = window.Current.BoundingRectangle.Width / scale - Bounds("AdaptiveWorkspace").Width / scale;
            ResizeWindow(window, hostWidth + chrome, 900);
            AtSize($"profile-inline-boundary-{hostWidth:0}");
        }
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        state.SetWindowVisualState(WindowVisualState.Maximized);
        Await(() => state.Current.WindowVisualState == WindowVisualState.Maximized);
        AtSize("profile-inline-maximized");
        var host = Bounds("AdaptiveWorkspace");
        var peoplePercent = RenderedPeoplePercent(window);
        DragDivider(window, "PeopleDivider", host.Right - 20);
        Await(() => Math.Abs(Bounds("ProfileScroll").Width / scale - 408) < 2);
        AtSize("profile-inline-narrow-person");
        DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * scale) * peoplePercent / 100);
        Await(() => Math.Abs(RenderedPeoplePercent(window) - peoplePercent) < 1);
    }

    private static void AssertResponsiveOwnedTeamName(AutomationElement window, string import)
    {
        NavigateToManager(window, "morgan@example.com");
        const string name = "Platform engineering and developer experience across the current reporting subtree";
        BeginProfileEditing(window);
        Set(window, "TeamNameEditor", name);
        SaveProfileEditing(window);
        File.WriteAllText(import, SearchImport("""
            {"email":"morgan@example.com","managerEmail":"alex@example.com"}
            """, 2));
        ApplyReviewedHistoryImport(window);
        NavigateToManager(window, "alex@example.com");
        BeginProfileEditing(window);
        Set(window, "TeamNameEditor", name);
        SaveProfileEditing(window);
        AssertTeamNameReading(window, name);
        SelectTreePerson(window, "morgan@example.com");
        var scale = DpiScale(window);
        void AtSize(string stateName)
        {
            AssertTeamNamePath(window, name, name);
            AssertPrimaryCopy(window, FindTeamNameSegment(window, 0), name,
                freshFeedback: stateName == "team-name-ordinary-1100-900");
            AssertPrimaryCopy(window, FindTeamNameSegment(window, 1), name,
                freshFeedback: stateName == "team-name-ordinary-1100-900");
            CaptureVisualEvidence(window, stateName + "-reading");
            BeginProfileEditing(window);
            var editor = Find(window, "TeamNameEditor");
            editor.SetFocus();
            Await(() => editor.Current.HasKeyboardFocus && !editor.Current.IsOffscreen);
            AssertValue(window, "TeamNameEditor", name);
            var bounds = editor.Current.BoundingRectangle;
            var viewport = Find(window, "ProfileScroll").Current.BoundingRectangle;
            if (!editor.Current.IsEnabled || bounds.Width / scale < 180 ||
                bounds.Left < viewport.Left - scale || bounds.Right > viewport.Right + scale ||
                bounds.Top < viewport.Top - scale || bounds.Bottom > viewport.Bottom + scale ||
                !IsVisible(window, "SaveProfile") || !IsVisible(window, "CancelProfile"))
                throw new InvalidOperationException($"Owned Team-name editing is clipped at {stateName}: {bounds}, viewport={viewport}.");
            CaptureVisualEvidence(window, stateName + "-editor");
            CancelProfileEditing(window);
        }
        ResizeWindow(window, 700, 500);
        AtSize("team-name-minimum-700-500");
        ResizeWindow(window, 1100, 900);
        AtSize("team-name-ordinary-1100-900");
        AssertTeamNamePath(window, name, name);
        AssertTeamNameOwnerAttribution(window, "Morgan", "morgan@example.com");
        AssertTeamNameOwnerAttribution(window, "Alex", "alex@example.com", 1);
        AssertMouseCopy(window, FindTeamNameSegment(window, 0), name);
        AssertKeyboardCopy(window, FindTeamNameSegment(window, 1), name);
        foreach (var index in new[] { 0, 1 })
            foreach (var key in new byte[] { 0x0D, 0x20 })
                AssertFocusedCopy(window, FindTeamNameSegment(window, index), name, key);
        AwaitCopyFeedbackGone(window);
        foreach (var width in new[] { 959d, 960d, 961d })
        {
            var chrome = window.Current.BoundingRectangle.Width / scale -
                Find(window, "AdaptiveWorkspace").Current.BoundingRectangle.Width / scale;
            ResizeWindow(window, width + chrome, 900);
            AtSize($"team-name-boundary-{width:0}");
        }
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        state.SetWindowVisualState(WindowVisualState.Maximized);
        Await(() => state.Current.WindowVisualState == WindowVisualState.Maximized);
        AtSize("team-name-maximized");
        var host = Find(window, "AdaptiveWorkspace").Current.BoundingRectangle;
        var percent = RenderedPeoplePercent(window);
        DragDivider(window, "PeopleDivider", host.Right - 20);
        Await(() => Math.Abs(Find(window, "ProfileScroll").Current.BoundingRectangle.Width / scale - 408) < 2);
        AtSize("team-name-narrow-person");
        DragDivider(window, "PeopleDivider", host.Left + (host.Width - 8 * scale) * percent / 100);
        Await(() => Math.Abs(RenderedPeoplePercent(window) - percent) < 1);
        ResizeWindow(window, 1100, 900);
        QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
        AssertTeamNamePath(window, name, name);
        BeginProfileEditing(window);
        if (IsVisible(window, "TeamNameEditor"))
            throw new InvalidOperationException("Responsive inherited context exposed an owned-name editor on the report.");
        CancelProfileEditing(window);
        NavigateToManager(window, "morgan@example.com");
        BeginProfileEditing(window);
        Set(window, "TeamNameEditor", "");
        SaveProfileEditing(window);
        AssertTeamNameReading(window, name);
        NavigateToManager(window, "alex@example.com");
        BeginProfileEditing(window);
        Set(window, "TeamNameEditor", "");
        SaveProfileEditing(window);
        AssertTeamNameReading(window, null);
        File.WriteAllText(import, SearchImport("""{"email":"morgan@example.com","managerEmail":null}""", 89));
        ApplyReviewedHistoryImport(window);
        QueryAndSelect(window, "007b", "avery@example.com", "Current", "Profile:");
        AssertTeamNameReading(window, null);
    }

    private static void AssertProtectedPeopleOverlay(AutomationElement window)
    {
        ResizeWindow(window, 700, 900);
        var before = Find(window, "ProfileScroll").Current.BoundingRectangle;
        string Metrics(string phase) => $"{phase}: viewport={Find(window, "ProfileScroll").Current.BoundingRectangle}; " +
            $"owner={Find(window, "Email").Current.Name}; title='{Value(window, "PersonNoteTitle")}'; " +
            $"editor={Find(window, "PersonNoteMarkdown").Current.BoundingRectangle}; panel={IsVisible(window, "PeopleNavigation")}; " +
            $"note={Find(window, "PersonNoteHeading").Current.HelpText}; markdown='{Value(window, "PersonNoteMarkdown")}'; " +
            $"editing={((SelectionItemPattern)Find(window, "PersonNoteEditTab").GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected}; " +
            $"notice={Find(window, "OperationalNotice").Current.BoundingRectangle}; " +
            $"summary={Find(window, "NoticeSummary").Current.Name}";
        var initialMetrics = Metrics("immediately-after-resize");
        var note = Find(window, "PersonNoteHeading").Current.HelpText;
        var draft = Value(window, "PersonNoteMarkdown");
        void AssertRestored(string phase)
        {
            Await(() => Find(window, "Email").Current.Name == "avery@example.com" &&
                Find(window, "PersonNoteHeading").Current.HelpText == note &&
                Value(window, "PersonNoteTitle") == "" && Value(window, "PersonNoteMarkdown") == draft);
            AssertNoteView(window, "Person", editing: true);
            AssertSelectionMatchesProfile(window);
            if (before != Find(window, "ProfileScroll").Current.BoundingRectangle ||
                !Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved", StringComparison.Ordinal))
            {
                CaptureFailureEvidence(window, phase + "-retained-overlay-failure");
                throw new InvalidOperationException("People browsing changed the viewport or lost the exact failed editor/owner. " +
                    $"{initialMetrics}; {Metrics(phase)}");
            }
        }
        if (Find(window, "Email").Current.Name != "avery@example.com" ||
            Value(window, "PersonNoteTitle") != "" ||
            !Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved", StringComparison.Ordinal))
            throw new InvalidOperationException("Retained overlay coverage requires Avery's exact failed Person-note editor.");
        EnsurePeopleBrowsing(window);
        var openedMetrics = Metrics("overlay-open");
        AssertRestored("overlay-open");
        SelectTreePerson(window, "casey@example.com", PersonSelection.Mode.Recovery);
        AssertSelectionMatchesProfile(window);
        if (IsVisible(window, "PeopleNavigation") || Find(window, "ProfileHeading").Current.IsOffscreen)
            throw new InvalidOperationException("Successful tree browsing did not dismiss the overlay and expose Casey's actual profile.");
        SelectTreePerson(window, "avery@example.com", PersonSelection.Mode.Recovery);
        AssertRestored("tree-owner-restored");
        EnsurePeopleBrowsing(window);
        if (!IsVisible(window, "PeopleNavigation"))
        {
            CaptureFailureEvidence(window, "reading-retained-overlay-failure");
            throw new InvalidOperationException("The retained Person-note editor lost its usable People overlay after returning to its owner. " +
                $"{initialMetrics}; {openedMetrics}; {Metrics("tree-owner-restored")}");
        }
        AssertRestored("tree-owner-overlay-restored");
        Console.WriteLine($"OVERLAY-OBSERVATION retained-tree: {initialMetrics}; {openedMetrics}; {Metrics("tree-owner-restored")}");
        CaptureVisualEvidence(window, "reading-overlay-exact-draft-retained");
        QueryAndSelect(window, "casey@example", "casey@example.com", "Current", "Profile:", allowPendingLocalWork: true);
        AssertSelectionMatchesProfile(window);
        if (Value(window, "SearchQuery") != "" || IsVisible(window, "PeopleNavigation") ||
            Find(window, "ProfileHeading").Current.IsOffscreen)
            throw new InvalidOperationException("Accepted grouped search did not clear the query and expose Casey's profile.");
        QueryAndSelect(window, "avery@example", "avery@example.com", "Current", "Profile:", allowPendingLocalWork: true,
            retainedScope: OrgExplorer.Workflow.NoteScope.Person);
        AssertRestored("search-owner-restored");
        ClickPersonHistory(window, forward: false, "casey@example.com");
        ClickPersonHistory(window, forward: true, "avery@example.com");
        AssertRestored("history-owner-restored");
        CaptureVisualEvidence(window, "reading-history-exact-draft-retained");
        Find(window, "PersonNoteMarkdown").SetFocus();
        MousePersonHistory(window, () => Find(window, "PersonNoteMarkdown"), forward: false, "casey@example.com");
        MousePersonHistory(window, () => Find(window, "ProfileHeading"), forward: true, "avery@example.com");
        AssertRestored("mouse-history-owner-restored");
        CaptureVisualEvidence(window, "reading-mouse-history-exact-draft-retained");
        Click(window, "OpenPeople");
        TypeSearchQuery(window, "avery@example");
        Await(() => IsVisible(window, "PeopleNavigation") && IsVisible(window, "SearchResults"));
        if (Value(window, "SearchQuery") != "avery@example")
        {
            CaptureFailureEvidence(window, "search-retained-overlay-failure");
            throw new InvalidOperationException("The unaccepted grouped query changed while retaining its owner editor. " +
                $"{initialMetrics}; {openedMetrics}; {Metrics("search-owner-restored")}");
        }
        AssertRestored("search-owner-overlay-restored");
        Console.WriteLine($"OVERLAY-OBSERVATION retained-search: {Metrics("search-owner-overlay-restored")}");
        CaptureVisualEvidence(window, "search-overlay-exact-draft-retained");
        Click(window, "ClearSearch");
        Await(() => IsVisible(window, "People") && Value(window, "SearchQuery") == "");
        AssertRestored("query-cleared");
        DismissCompactPeopleOverlay(window, requireOpenPeopleFocus: true);
        AssertRestored("overlay-dismissed");
        var state = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        state.SetWindowVisualState(WindowVisualState.Maximized);
        try { Await(() => !IsVisible(window, "OpenPeople")); }
        catch (TimeoutException error)
        {
            throw new TimeoutException("Returning to wide reading after retained-draft tree/search browsing " +
                "did not hide the compact People entry within 20 seconds. " +
                $"requestedState=Maximized; actualState={state.Current.WindowVisualState}; canMaximize={state.Current.CanMaximize}; " +
                $"windowPx={window.Current.BoundingRectangle}; hostPx={Find(window, "AdaptiveWorkspace").Current.BoundingRectangle}; " +
                $"viewportPx={Find(window, "ProfileScroll").Current.BoundingRectangle}; " +
                $"owner={Find(window, "Email").Current.Name}; title={Value(window, "PersonNoteTitle")}; " +
                $"status={Status(window)}; {NativeResizeBounds((IntPtr)window.Current.NativeWindowHandle)}", error);
        }
        AssertNoteView(window, "Person", editing: true);
        AssertSelectionMatchesProfile(window);
        if (Find(window, "Email").Current.Name != "avery@example.com" ||
            Find(window, "PersonNoteHeading").Current.HelpText != note ||
            Value(window, "PersonNoteTitle") != "" || Value(window, "PersonNoteMarkdown") != draft)
            throw new InvalidOperationException("Maximizing after retained-draft browsing lost the exact owner/editor/writing.");
    }
}
