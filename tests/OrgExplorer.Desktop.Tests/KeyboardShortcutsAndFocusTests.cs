using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class KeyboardShortcutsAndFocusTests(WpfStaFixture sta)
{
    [Fact]
    public Task Fresh_window_declares_shortcut_bindings_accessible_labels_tooltips_and_settings_escape() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("shortcuts-fresh");
        var window = host.CreateWindow();
        try
        {
            var bindings = window.InputBindings.OfType<KeyBinding>().ToArray();
            bool HasBinding(Key key, ModifierKeys modifiers, ICommand command) =>
                bindings.Any(b => b.Key == key && b.Modifiers == modifiers && ReferenceEquals(b.Command, command));

            Assert.True(HasBinding(Key.F, ModifierKeys.Control, MainWindow.FocusSearchCommand));
            Assert.True(HasBinding(Key.K, ModifierKeys.Control, MainWindow.FocusSearchCommand));
            Assert.True(HasBinding(Key.Left, ModifierKeys.Alt, MainWindow.NavigatePersonBackCommand));
            Assert.True(HasBinding(Key.Right, ModifierKeys.Alt, MainWindow.NavigatePersonForwardCommand));

            var commands = window.CommandBindings.OfType<CommandBinding>().Select(b => b.Command).ToArray();
            Assert.Contains(MainWindow.FocusSearchCommand, commands);
            Assert.Contains(MainWindow.NavigatePersonBackCommand, commands);
            Assert.Contains(MainWindow.NavigatePersonForwardCommand, commands);

            Assert.Equal("SearchQuery", AutomationProperties.GetAutomationId(window.SearchQuery));
            Assert.Equal("Local search", AutomationProperties.GetName(window.SearchQuery));
            Assert.Equal("ClearSearch", AutomationProperties.GetAutomationId(window.ClearSearchButton));
            Assert.Equal("Clear local search", AutomationProperties.GetName(window.ClearSearchButton));
            Assert.Equal("PersonBack", AutomationProperties.GetAutomationId(window.PersonBackButton));
            Assert.Equal("Back", AutomationProperties.GetName(window.PersonBackButton));
            Assert.Equal("PersonForward", AutomationProperties.GetAutomationId(window.PersonForwardButton));
            Assert.Equal("Forward", AutomationProperties.GetName(window.PersonForwardButton));

            Assert.Contains("Alt+Left", window.PersonBackButton.ToolTip as string ?? "", StringComparison.Ordinal);
            Assert.Contains("Alt+Right", window.PersonForwardButton.ToolTip as string ?? "", StringComparison.Ordinal);
            Assert.Contains("Ctrl+F", window.SearchQuery.ToolTip as string ?? "", StringComparison.Ordinal);
            Assert.Contains("Ctrl+K", window.SearchQuery.ToolTip as string ?? "", StringComparison.Ordinal);
            Assert.Contains("Esc", window.ClearSearchButton.ToolTip as string ?? "", StringComparison.Ordinal);

            Assert.False(window.SaveProfileButton.IsDefault);
            Assert.False(window.CancelProfileButton.IsCancel);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.False(MainWindow.FocusSearchCommand.CanExecute(null, window));

            var escape = WpfTestHost.RaiseKey(window, window.WorkspacePath, Key.Escape);
            Assert.True(escape.Handled);
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Same(window.OpenSettingsButton, FocusManager.GetFocusedElement(window));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Active_workspace_shortcuts_cover_search_focus_history_layered_escape_and_inline_guardrails() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("shortcuts-active");
        var folder = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(folder);
        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, folder);
            var model = WpfTestHost.ModelOf(window);

            WpfTestHost.Layout(window, 1100, 900);
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.Layout(window, 1100, 900);

            // Ctrl+F / Ctrl+K focuses and selects SearchQuery from note reading, note editor, Settings, and idle Import.
            window.SearchQuery.Text = "avery";
            FocusManager.SetFocusedElement(window, window.PersonNotes.Reading);
            Assert.True(MainWindow.FocusSearchCommand.CanExecute(null, window.PersonNotes.Reading));
            MainWindow.FocusSearchCommand.Execute(null, window.PersonNotes.Reading);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal("avery", window.SearchQuery.SelectedText);

            window.SearchQuery.Select(0, 0);
            FocusManager.SetFocusedElement(window, window.PersonNotes.MarkdownEditor);
            MainWindow.FocusSearchCommand.Execute(null, window.PersonNotes.MarkdownEditor);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal("avery", window.SearchQuery.SelectedText);

            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            window.SearchQuery.Select(0, 0);
            Assert.True(MainWindow.FocusSearchCommand.CanExecute(null, window.WorkspacePath));
            MainWindow.FocusSearchCommand.Execute(null, window.WorkspacePath);
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal("avery", window.SearchQuery.SelectedText);

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.True(model.IsImportOpen);
            window.SearchQuery.Select(0, 0);
            Assert.True(MainWindow.FocusSearchCommand.CanExecute(null, window.ImportPath));
            MainWindow.FocusSearchCommand.Execute(null, window.ImportPath);
            Assert.False(model.IsImportOpen);
            Assert.Equal(Visibility.Collapsed, window.ImportPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal("avery", window.SearchQuery.SelectedText);

            // Alt+Left / Alt+Right retain profile draft and stay quiet at endpoints.
            window.SearchQuery.Clear();
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "ShortcutDraft01";
            Assert.True(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.OfficeNumber));
            Assert.False(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window.OfficeNumber));
            MainWindow.NavigatePersonBackCommand.Execute(null, window.OfficeNumber);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "morgan@example.com");
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.PersonNotes.MarkdownEditor));
            Assert.True(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window.PersonNotes.MarkdownEditor));

            window.SearchQuery.Text = "endpoint-retained";
            MainWindow.NavigatePersonBackCommand.Execute(null, window.SearchQuery);
            Assert.Equal("morgan@example.com", window.Email.Text);
            Assert.Equal("endpoint-retained", window.SearchQuery.Text);

            MainWindow.NavigatePersonForwardCommand.Execute(null, window.PersonNotes.MarkdownEditor);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "avery@example.com");
            Assert.Equal("ShortcutDraft01", window.OfficeNumber.Text);
            Assert.NotNull(model.ProfileEdit);
            Assert.Equal("", window.SearchQuery.Text);

            // Suspended behind ExitDecision; Escape never dismisses ExitDecision.
            window.Close();
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);
            Assert.False(MainWindow.FocusSearchCommand.CanExecute(null, window.ExitDecision));
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.ExitDecision));
            Assert.False(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window.ExitDecision));
            var exitEscape = WpfTestHost.RaiseKey(window, window.ExitDecision, Key.Escape);
            Assert.False(exitEscape.Handled);
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);
            WpfTestHost.Click(window.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ExitDecision.Visibility == Visibility.Collapsed);
            WpfTestHost.Click(window.CancelProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.ProfileEdit is null);

            // Layered Escape: Settings over Import closes Settings first, then Import and focuses SearchQuery.
            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.WorkspacePath));
            var settingsEscape = WpfTestHost.RaiseKey(window, window.WorkspacePath, Key.Escape);
            Assert.True(settingsEscape.Handled);
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Same(window.OpenSettingsButton, FocusManager.GetFocusedElement(window));

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.ImportPath));
            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.True(model.IsImportOpen);
            Assert.True(WpfTestHost.RaiseKey(window, window.WorkspacePath, Key.Escape).Handled);
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.True(model.IsImportOpen);
            Assert.Equal(Visibility.Visible, window.ImportPanel.Visibility);
            Assert.True(WpfTestHost.RaiseKey(window, window.ImportPath, Key.Escape).Handled);
            Assert.False(model.IsImportOpen);
            Assert.Equal(Visibility.Collapsed, window.ImportPanel.Visibility);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            // Modal dialog suspends all window shortcuts.
            ComponentDispatcher.PushModal();
            try
            {
                Assert.False(MainWindow.FocusSearchCommand.CanExecute(null, window));
                Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window));
                Assert.False(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window));
            }
            finally { ComponentDispatcher.PopModal(); }

            // Wide search Escape clears from SearchQuery, SearchResults, and read-only profile; ignores empty SearchQuery.
            window.SearchQuery.Text = "avery";
            WpfTestHost.Layout(window, 1100, 900);
            Assert.True(WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Escape).Handled);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.BrowsingPanel.Visibility);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.False(WpfTestHost.RaiseKey(window, window.SearchQuery, Key.Escape).Handled);

            window.SearchQuery.Text = "avery";
            WpfTestHost.Layout(window, 1100, 900);
            Assert.True(WpfTestHost.RaiseKey(window, window.SearchResults, Key.Escape).Handled);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            window.SearchQuery.Text = "avery";
            WpfTestHost.Layout(window, 1100, 900);
            Assert.True(WpfTestHost.RaiseKey(window, window.Email, Key.Escape).Handled);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Equal("avery@example.com", window.Email.Text);

            // Compact search overlay: 1st Escape dismisses & retains query, FocusSearch reopens, 2nd Escape clears query.
            WpfTestHost.Layout(window, 700, 500);
            window.SearchQuery.Text = "avery";
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.True(WpfTestHost.RaiseKey(window, window, Key.Escape).Handled);
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(Visibility.Collapsed, window.PeoplePanel.Visibility);
            Assert.Equal("avery", window.SearchQuery.Text);
            Assert.Same(window.OpenPeopleButton, FocusManager.GetFocusedElement(window));

            window.SearchQuery.Select(0, 0);
            MainWindow.FocusSearchCommand.Execute(null, window.OpenPeopleButton);
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal(Visibility.Visible, window.PeoplePanel.Visibility);
            Assert.True(model.PeopleNavigation.OverlayOpen);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));
            Assert.Equal("avery", window.SearchQuery.SelectedText);

            Assert.True(WpfTestHost.RaiseKey(window, window, Key.Escape).Handled);
            WpfTestHost.Layout(window, 700, 500);
            Assert.True(WpfTestHost.RaiseKey(window, window, Key.Escape).Handled);
            WpfTestHost.Layout(window, 700, 500);
            Assert.Equal("", window.SearchQuery.Text);
            Assert.Equal(Visibility.Visible, window.BrowsingPanel.Visibility);
            Assert.Same(window.SearchQuery, FocusManager.GetFocusedElement(window));

            // Inline editing guardrails: Escape in ProfileForm or MarkdownEditor does NOT cancel edit or clear active search.
            WpfTestHost.Layout(window, 1100, 900);
            window.SearchQuery.Text = "avery";
            WpfTestHost.Click(window.EditProfileButton);
            FocusManager.SetFocusedElement(window, window.DirectoryNameEditor);
            Assert.False(WpfTestHost.RaiseKey(window, window.DirectoryNameEditor, Key.Escape).Handled);
            Assert.NotNull(model.ProfileEdit);
            Assert.Equal("avery", window.SearchQuery.Text);
            WpfTestHost.Click(window.CancelProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.ProfileEdit is null);

            WpfTestHost.Click(window.PersonNotes.NewButton);
            FocusManager.SetFocusedElement(window, window.PersonNotes.MarkdownEditor);
            Assert.False(WpfTestHost.RaiseKey(window, window.PersonNotes.MarkdownEditor, Key.Escape).Handled);
            Assert.Equal("avery", window.SearchQuery.Text);
            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);

            // PreferredNamePopup & PersonMoreMenu guardrails.
            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Must cancel only popup";
            Assert.False(MainWindow.FocusSearchCommand.CanExecute(null, window));
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window));
            Assert.False(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window));
            Assert.True(WpfTestHost.RaiseKey(window, window.PreferredName, Key.Escape).Handled);
            Assert.Equal(Visibility.Collapsed, window.PreferredNameEditorPanel.Visibility);
            Assert.Equal("avery", window.SearchQuery.Text);

            FocusManager.SetFocusedElement(window, window.PersonMoreMenu);
            Assert.False(MainWindow.FocusSearchCommand.CanExecute(null, window.PersonMoreMenu));
            Assert.False(MainWindow.NavigatePersonBackCommand.CanExecute(null, window.PersonMoreMenu));
            Assert.False(MainWindow.NavigatePersonForwardCommand.CanExecute(null, window.PersonMoreMenu));
            Assert.False(WpfTestHost.RaiseKey(window, window.PersonMoreMenu, Key.Escape).Handled);
            Assert.Equal("avery", window.SearchQuery.Text);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
