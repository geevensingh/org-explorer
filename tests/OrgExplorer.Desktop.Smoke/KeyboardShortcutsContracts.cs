using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyKeyboardShortcutsContracts(Type windowType, string root)
    {
        var shortcutSettings = Path.Combine(root, "settings");
        SmokeScenarioRunner.DisableStartupUpdates(shortcutSettings);
        var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", shortcutSettings);
        try
        {
        var focusSearch = (RoutedUICommand)windowType.GetProperty("FocusSearchCommand",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var navigateBack = (RoutedUICommand)windowType.GetProperty("NavigatePersonBackCommand",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var navigateForward = (RoutedUICommand)windowType.GetProperty("NavigatePersonForwardCommand",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        // 1. Fresh no-workspace window: verify InputBindings, CommandBindings, AutomationIds, tooltips, and Settings Escape.
        var emptyWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => null)], null)!;
        try
        {
            var bindings = emptyWindow.InputBindings.OfType<KeyBinding>().ToArray();
            bool HasBinding(Key key, ModifierKeys modifiers, ICommand command) =>
                bindings.Any(binding => binding.Key == key && binding.Modifiers == modifiers && ReferenceEquals(binding.Command, command));
            if (!HasBinding(Key.F, ModifierKeys.Control, focusSearch) ||
                !HasBinding(Key.K, ModifierKeys.Control, focusSearch) ||
                !HasBinding(Key.Left, ModifierKeys.Alt, navigateBack) ||
                !HasBinding(Key.Right, ModifierKeys.Alt, navigateForward))
                throw new InvalidOperationException("MainWindow must declare Ctrl+F, Ctrl+K, Alt+Left, and Alt+Right KeyBindings.");

            var commands = emptyWindow.CommandBindings.OfType<CommandBinding>().Select(binding => binding.Command).ToArray();
            if (!commands.Contains(focusSearch) || !commands.Contains(navigateBack) || !commands.Contains(navigateForward))
                throw new InvalidOperationException("MainWindow must declare CommandBindings for search and Person history shortcuts.");

            var searchBox = (TextBox)emptyWindow.FindName("SearchQuery");
            var clearSearch = (Button)emptyWindow.FindName("ClearSearchButton");
            var backButton = (Button)emptyWindow.FindName("PersonBackButton");
            var forwardButton = (Button)emptyWindow.FindName("PersonForwardButton");
            var saveProfile = (Button)emptyWindow.FindName("SaveProfileButton");
            var cancelProfile = (Button)emptyWindow.FindName("CancelProfileButton");
            if (AutomationProperties.GetAutomationId(searchBox) != "SearchQuery" ||
                AutomationProperties.GetName(searchBox) != "Local search" ||
                AutomationProperties.GetAutomationId(clearSearch) != "ClearSearch" ||
                AutomationProperties.GetName(clearSearch) != "Clear local search" ||
                AutomationProperties.GetAutomationId(backButton) != "PersonBack" ||
                AutomationProperties.GetName(backButton) != "Back" ||
                AutomationProperties.GetAutomationId(forwardButton) != "PersonForward" ||
                AutomationProperties.GetName(forwardButton) != "Forward")
                throw new InvalidOperationException("Keyboard shortcut additions must preserve all AutomationIds and accessible names.");
            if (!(backButton.ToolTip as string ?? "").Contains("Alt+Left", StringComparison.Ordinal) ||
                !(forwardButton.ToolTip as string ?? "").Contains("Alt+Right", StringComparison.Ordinal) ||
                !(searchBox.ToolTip as string ?? "").Contains("Ctrl+F", StringComparison.Ordinal) ||
                !(searchBox.ToolTip as string ?? "").Contains("Ctrl+K", StringComparison.Ordinal) ||
                !(clearSearch.ToolTip as string ?? "").Contains("Esc", StringComparison.Ordinal))
                throw new InvalidOperationException("Toolbar tooltips must hint the keyboard shortcuts.");
            if (saveProfile.IsDefault || cancelProfile.IsCancel)
                throw new InvalidOperationException("Inline profile Save/Cancel must remain explicit without window-wide Enter/Escape.");

            if (((FrameworkElement)emptyWindow.FindName("SettingsPanel")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("Fresh no-workspace window should start in Settings.");
            if (focusSearch.CanExecute(null, emptyWindow))
                throw new InvalidOperationException("FocusSearchCommand must stay disabled in Settings when no Workspace is open.");

            var closeEmptySettings = RaiseEscape(emptyWindow, (FrameworkElement)emptyWindow.FindName("WorkspacePath"));
            if (!closeEmptySettings.Handled ||
                ((FrameworkElement)emptyWindow.FindName("SettingsPanel")).Visibility != Visibility.Collapsed ||
                !ReferenceEquals(FocusManager.GetFocusedElement(emptyWindow), emptyWindow.FindName("OpenSettingsButton")))
                throw new InvalidOperationException("Escape in Settings must close Settings and return focus to OpenSettingsButton.");
            AssertInvisibleWindow(emptyWindow);
        }
        finally { ClosePublishedCompiledWindow(emptyWindow); }

        // 2. Active workspace: Ctrl+F/Ctrl+K, Alt+Left/Alt+Right, and layered Escape behavior.
        using var fixture = new OrdinaryFixtureWindow(windowType, Path.Combine(root, "keyboard-shortcuts"));
        var window = fixture.Window;
        var rootVisual = (FrameworkElement)window.Content;
        void Layout(double width = 1100, double height = 900)
        {
            rootVisual.Measure(new Size(width, height));
            rootVisual.Arrange(new Rect(0, 0, width, height));
            rootVisual.UpdateLayout();
            AssertInvisibleWindow(window);
        }

        Layout(1100, 900);
        fixture.Select("morgan@example.com");
        fixture.Select("avery@example.com");
        Layout(1100, 900);

        var query = fixture.Control<TextBox>("SearchQuery");
        var searchResults = fixture.Control<ListBox>("SearchResults");
        var settingsPanel = fixture.Control<FrameworkElement>("SettingsPanel");
        var importPanel = fixture.Control<FrameworkElement>("ImportPanel");
        var explorerPanel = fixture.Control<FrameworkElement>("ExplorerPanel");
        var peoplePanel = fixture.Control<FrameworkElement>("PeoplePanel");
        var browsingPanel = fixture.Control<FrameworkElement>("BrowsingPanel");
        var openPeople = fixture.Control<Button>("OpenPeopleButton");
        var openSettings = fixture.Control<Button>("OpenSettingsButton");
        var noteReading = fixture.Note<FlowDocumentScrollViewer>(NoteScope.Person, "Reading");
        var noteEditor = fixture.Note<TextBox>(NoteScope.Person, "MarkdownEditor");

        // Ctrl+F / Ctrl+K focuses SearchQuery and selects existing text from FlowDocumentScrollViewer and note editor.
        query.Text = "avery";
        FocusManager.SetFocusedElement(window, noteReading);
        if (!focusSearch.CanExecute(null, noteReading))
            throw new InvalidOperationException("FocusSearchCommand must be enabled while reading notes in FlowDocumentScrollViewer.");
        focusSearch.Execute(null, noteReading);
        if (!ReferenceEquals(FocusManager.GetFocusedElement(window), query) || query.SelectedText != "avery")
            throw new InvalidOperationException($"FocusSearchCommand from note reading did not focus and select SearchQuery: focused={(FocusManager.GetFocusedElement(window) as FrameworkElement)?.Name}, selected='{query.SelectedText}'.");

        query.Select(0, 0);
        FocusManager.SetFocusedElement(window, noteEditor);
        focusSearch.Execute(null, noteEditor);
        if (!ReferenceEquals(FocusManager.GetFocusedElement(window), query) || query.SelectedText != "avery")
            throw new InvalidOperationException("FocusSearchCommand from MarkdownEditor did not focus and select SearchQuery.");

        // Ctrl+F / Ctrl+K switches back from Settings when a Workspace is current.
        fixture.Click("OpenSettingsButton");
        if (settingsPanel.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Expected SettingsPanel visible before FocusSearchCommand.");
        query.Select(0, 0);
        if (!focusSearch.CanExecute(null, fixture.Control<FrameworkElement>("WorkspacePath")))
            throw new InvalidOperationException("FocusSearchCommand must be enabled from Settings when a Workspace is current.");
        focusSearch.Execute(null, fixture.Control<FrameworkElement>("WorkspacePath"));
        if (settingsPanel.Visibility != Visibility.Collapsed || explorerPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query) || query.SelectedText != "avery")
            throw new InvalidOperationException("FocusSearchCommand from Settings must return to Explorer and select SearchQuery.");

        // Ctrl+F / Ctrl+K switches back from Import when idle.
        fixture.Click("OpenSettingsButton");
        fixture.Click("OpenImportButton");
        if (!fixture.Model.IsImportOpen || importPanel.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Expected ImportPanel visible before FocusSearchCommand.");
        query.Select(0, 0);
        if (!focusSearch.CanExecute(null, fixture.Control<TextBox>("ImportPath")))
            throw new InvalidOperationException("FocusSearchCommand must be enabled from idle ImportPanel.");
        focusSearch.Execute(null, fixture.Control<TextBox>("ImportPath"));
        if (fixture.Model.IsImportOpen || importPanel.Visibility != Visibility.Collapsed ||
            explorerPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query) || query.SelectedText != "avery")
            throw new InvalidOperationException("FocusSearchCommand from idle ImportPanel must return to People and select SearchQuery.");

        // Clear query and test Alt+Left / Alt+Right (NavigatePersonBackCommand / NavigatePersonForwardCommand) with retained profile draft.
        query.Clear();
        fixture.Click("EditProfileButton");
        var officeNumber = fixture.Control<TextBox>("OfficeNumber");
        officeNumber.Text = "ShortcutDraft01";
        if (!navigateBack.CanExecute(null, officeNumber) || navigateForward.CanExecute(null, officeNumber))
            throw new InvalidOperationException("History shortcut commands must mirror Back/Forward availability on the second visit.");
        navigateBack.Execute(null, officeNumber);
        PumpUntil(() => fixture.Control<TextBlock>("Email").Text == "morgan@example.com");
        if (navigateBack.CanExecute(null, noteEditor) || !navigateForward.CanExecute(null, noteEditor))
            throw new InvalidOperationException("Alt+Left to the first visit must disable Back and enable Forward.");
        query.Text = "endpoint-retained";
        navigateBack.Execute(null, query);
        if (fixture.Control<TextBlock>("Email").Text != "morgan@example.com" || query.Text != "endpoint-retained")
            throw new InvalidOperationException("Unavailable Back command at endpoint must retain Person and active query.");
        navigateForward.Execute(null, noteEditor);
        PumpUntil(() => fixture.Control<TextBlock>("Email").Text == "avery@example.com");
        if (fixture.Control<TextBox>("OfficeNumber").Text != "ShortcutDraft01" ||
            fixture.Model.ProfileEdit is null || query.Text != "")
            throw new InvalidOperationException("Alt+Right back to the edited Person must restore the retained profile draft and clear query.");

        // History commands and FocusSearchCommand are suspended behind ExitDecision (dirty draft triggers local-loss decision).
        window.Close();
        var exitDecision = fixture.Control<FrameworkElement>("ExitDecision");
        if (exitDecision.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Dirty profile draft did not show ExitDecision for shortcut exclusion check.");
        if (focusSearch.CanExecute(null, exitDecision) ||
            navigateBack.CanExecute(null, exitDecision) ||
            navigateForward.CanExecute(null, exitDecision))
            throw new InvalidOperationException("Shortcuts must stay disabled while ExitDecision is visible.");
        var exitEscape = RaiseEscape(window, exitDecision);
        if (exitEscape.Handled || exitDecision.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Escape must not dismiss ExitDecision.");
        fixture.Click("CancelExitButton");
        PumpUntil(() => exitDecision.Visibility == Visibility.Collapsed);
        fixture.Click("CancelProfileButton");
        PumpUntil(() => fixture.Model.ProfileEdit is null);

        // History commands suspended behind Settings, Import, modal dialog, PreferredNamePopup, and open PersonMoreMenu.
        fixture.Click("OpenSettingsButton");
        if (navigateBack.CanExecute(null, fixture.Control<FrameworkElement>("WorkspacePath")) ||
            navigateForward.CanExecute(null, fixture.Control<FrameworkElement>("WorkspacePath")))
            throw new InvalidOperationException("History shortcuts must be disabled while Settings is open.");
        var settingsEscape = RaiseEscape(window, fixture.Control<FrameworkElement>("WorkspacePath"));
        if (!settingsEscape.Handled || settingsPanel.Visibility != Visibility.Collapsed ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), openSettings))
            throw new InvalidOperationException("Escape must close SettingsPanel and focus OpenSettingsButton.");

        fixture.Click("OpenSettingsButton");
        fixture.Click("OpenImportButton");
        if (navigateBack.CanExecute(null, fixture.Control<TextBox>("ImportPath")) ||
            navigateForward.CanExecute(null, fixture.Control<TextBox>("ImportPath")))
            throw new InvalidOperationException("History shortcuts must be disabled while Import is open.");
        // Opening Settings on top of Import: first Escape closes Settings, second Escape closes Import.
        fixture.Click("OpenSettingsButton");
        if (settingsPanel.Visibility != Visibility.Visible || !fixture.Model.IsImportOpen)
            throw new InvalidOperationException("Expected Settings over Import before layered Escape check.");
        var firstEscape = RaiseEscape(window, fixture.Control<FrameworkElement>("WorkspacePath"));
        if (!firstEscape.Handled || settingsPanel.Visibility != Visibility.Collapsed ||
            !fixture.Model.IsImportOpen || importPanel.Visibility != Visibility.Visible)
            throw new InvalidOperationException("First Escape with Settings over Import must close only SettingsPanel.");
        var secondEscape = RaiseEscape(window, fixture.Control<TextBox>("ImportPath"));
        if (!secondEscape.Handled || fixture.Model.IsImportOpen || importPanel.Visibility != Visibility.Collapsed ||
            explorerPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query))
            throw new InvalidOperationException("Second Escape in idle ImportPanel must return to People and focus SearchQuery.");

        ComponentDispatcher.PushModal();
        try
        {
            if (focusSearch.CanExecute(null, window) || navigateBack.CanExecute(null, window) ||
                navigateForward.CanExecute(null, window))
                throw new InvalidOperationException("Window shortcuts must be disabled while a modal dialog is active.");
        }
        finally { ComponentDispatcher.PopModal(); }

        // Wide search Escape: clears from SearchQuery, SearchResults, and read-only profile; ignores empty SearchQuery.
        query.Text = "avery";
        Layout(1100, 900);
        var clearFromQuery = RaiseEscape(window, query);
        if (!clearFromQuery.Handled || query.Text != "" || browsingPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query))
            throw new InvalidOperationException("Escape in SearchQuery must clear active query and keep focus on SearchQuery.");
        var emptyQueryEscape = RaiseEscape(window, query);
        if (emptyQueryEscape.Handled)
            throw new InvalidOperationException("Escape in an empty SearchQuery must remain unhandled.");

        query.Text = "avery";
        Layout(1100, 900);
        var clearFromResults = RaiseEscape(window, searchResults);
        if (!clearFromResults.Handled || query.Text != "" || browsingPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query))
            throw new InvalidOperationException("Escape in SearchResults must clear active query and focus SearchQuery.");

        query.Text = "avery";
        Layout(1100, 900);
        var clearFromProfile = RaiseEscape(window, fixture.Control<FrameworkElement>("Email"));
        if (!clearFromProfile.Handled || query.Text != "" || browsingPanel.Visibility != Visibility.Visible ||
            fixture.Control<TextBlock>("Email").Text != "avery@example.com")
            throw new InvalidOperationException("Escape from read-only profile with active search must clear query without replacing the selected Person.");

        // Compact search overlay: 1st Escape dismisses overlay & retains query; Ctrl+F reopens overlay & selects query; 2nd Escape clears query.
        Layout(700, 500);
        query.Text = "avery";
        Layout(700, 500);
        if (peoplePanel.Visibility != Visibility.Visible || !fixture.Model.PeopleNavigation.OverlayOpen)
            throw new InvalidOperationException("Typing in compact SearchQuery must open the compact People search overlay.");
        var compactFirstEscape = RaiseEscape(window, window);
        Layout(700, 500);
        if (!compactFirstEscape.Handled || peoplePanel.Visibility != Visibility.Collapsed ||
            query.Text != "avery" || !ReferenceEquals(FocusManager.GetFocusedElement(window), openPeople))
            throw new InvalidOperationException("First Escape in compact search overlay must dismiss overlay, retain query, and focus OpenPeopleButton.");
        query.Select(0, 0);
        focusSearch.Execute(null, openPeople);
        Layout(700, 500);
        if (peoplePanel.Visibility != Visibility.Visible || !fixture.Model.PeopleNavigation.OverlayOpen ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query) || query.SelectedText != "avery")
            throw new InvalidOperationException("FocusSearchCommand in compact mode with a retained query must reopen People search overlay and select SearchQuery.");
        RaiseEscape(window, window);
        Layout(700, 500);
        var compactSecondEscape = RaiseEscape(window, window);
        Layout(700, 500);
        if (!compactSecondEscape.Handled || query.Text != "" || browsingPanel.Visibility != Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(window), query))
            throw new InvalidOperationException("Second Escape after dismissing compact search overlay must clear the retained query.");

        // Inline editing guardrails: Escape in ProfileForm or note MarkdownEditor must NOT cancel profile edit or clear active search.
        Layout(1100, 900);
        query.Text = "avery";
        fixture.Click("EditProfileButton");
        var dirEditor = fixture.Control<TextBox>("DirectoryNameEditor");
        FocusManager.SetFocusedElement(window, dirEditor);
        var inlineProfileEscape = RaiseEscape(window, dirEditor);
        if (inlineProfileEscape.Handled || fixture.Model.ProfileEdit is null ||
            fixture.Control<FrameworkElement>("ProfileForm").Visibility != Visibility.Visible ||
            query.Text != "avery")
            throw new InvalidOperationException("Escape inside ProfileForm must not cancel inline profile editing or clear active search.");
        fixture.Click("CancelProfileButton");
        PumpUntil(() => fixture.Model.ProfileEdit is null);

        fixture.NoteButton(NoteScope.Person, "NewButton");
        FocusManager.SetFocusedElement(window, noteEditor);
        var noteEscape = RaiseEscape(window, noteEditor);
        if (noteEscape.Handled || query.Text != "avery")
            throw new InvalidOperationException("Escape inside note MarkdownEditor must not clear active search.");
        fixture.NoteButton(NoteScope.Person, "DiscardButton");
        PumpUntil(() => fixture.Model.CanSafelyClose);

        // PreferredNamePopup guardrail: Escape cancels PreferredName without clearing active search; window shortcuts stay disabled while editing.
        fixture.Click("EditPreferredNameButton");
        fixture.Control<TextBox>("PreferredName").Text = "Must cancel only popup";
        if (focusSearch.CanExecute(null, window) || navigateBack.CanExecute(null, window) ||
            navigateForward.CanExecute(null, window))
            throw new InvalidOperationException("Window shortcuts must stay disabled while PreferredNamePopup is open.");
        var preferredEscape = RaiseEscape(window, fixture.Control<TextBox>("PreferredName"));
        if (!preferredEscape.Handled ||
            fixture.Control<FrameworkElement>("PreferredNameEditorPanel").Visibility != Visibility.Collapsed ||
            query.Text != "avery")
            throw new InvalidOperationException("Escape in PreferredNamePopup must cancel PreferredName entry without clearing active search.");

        // PersonMoreMenu open guardrail: shortcuts defer to the open menu.
        var moreMenu = fixture.Control<MenuItem>("PersonMoreMenu");
        FocusManager.SetFocusedElement(window, moreMenu);
        if (focusSearch.CanExecute(null, moreMenu) || navigateBack.CanExecute(null, moreMenu) ||
            navigateForward.CanExecute(null, moreMenu))
            throw new InvalidOperationException("Window shortcuts must defer while focus is in PersonMoreMenu.");
        var menuEscape = RaiseEscape(window, moreMenu);
        if (menuEscape.Handled || query.Text != "avery")
            throw new InvalidOperationException("Window Escape must defer while focus is in PersonMoreMenu.");

        AssertInvisibleWindow(window);
        Console.WriteLine("PASS: compiled MainWindow keyboard shortcuts (Ctrl+F/Ctrl+K, Alt+Left/Alt+Right, layered Escape) and popup/inline-edit guardrails verified without a native window.");
        }
        finally { Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings); }
    }

    private static KeyEventArgs RaiseEscape(Window window, UIElement target)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice,
            new UnshownInputSource { RootVisual = (Visual)window.Content }, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(input);
        return input;
    }

    private static void AssertInvisibleWindow(Window window)
    {
        if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException("Keyboard shortcut compiled checks must never show a window or create a native handle.");
    }
}
