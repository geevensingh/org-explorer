using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private sealed record FavoriteRow(PersonProfile Person, string Label);
    private sealed record FavoriteDrag(string Email, string? WorkspacePath, Guid? WorkspaceId);
    private Thumb? favoriteDragHandle;
    private Point favoriteDragStart;
    private FavoriteDrag? activeFavoriteDrag;
    private Point? favoriteDropPoint;
    private FavoriteInsertionAdorner? favoriteInsertion;
    private readonly DispatcherTimer favoriteScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private sealed class FavoriteInsertionAdorner(UIElement owner, Brush brush) : Adorner(owner)
    {
        public double Position { get; set; }
        protected override void OnRender(DrawingContext drawingContext) =>
            drawingContext.DrawLine(new Pen(brush, 2), new Point(0, Position),
                new Point(AdornedElement.RenderSize.Width, Position));
    }

    private bool CanDragFavorites => !workPending && CanEditCurrentWorkspace && workflow.PeopleNavigation.IsBrowsing;

    private void BeginFavoriteHandle(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not Thumb handle || handle.DataContext is not FavoriteRow || !CanDragFavorites) return;
        favoriteDragHandle = handle;
        favoriteDragStart = e.GetPosition(FavoritesList);
        handle.CaptureMouse();
    }

    private void ReleaseFavoriteHandle(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        favoriteDragHandle?.ReleaseMouseCapture();
        favoriteDragHandle = null;
    }

    private void MoveFavoriteHandle(object sender, MouseEventArgs e)
    {
        if (favoriteDragHandle is not { IsMouseCaptured: true, DataContext: FavoriteRow row } handle ||
            e.LeftButton != MouseButtonState.Pressed || !CanDragFavorites) return;
        e.Handled = true;
        var point = e.GetPosition(FavoritesList);
        if (Math.Abs(point.X - favoriteDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - favoriteDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        handle.ReleaseMouseCapture();
        favoriteDragHandle = null;
        var drag = activeFavoriteDrag = new(row.Person.Email, workflow.Compatibility.WorkspacePath,
            workflow.Synchronization.WorkspaceId);
        favoriteScrollTimer.Tick += ScrollFavoriteDrag;
        favoriteScrollTimer.Start();
        try { DragDrop.DoDragDrop(handle, drag, DragDropEffects.Move); }
        finally
        {
            favoriteScrollTimer.Stop();
            favoriteScrollTimer.Tick -= ScrollFavoriteDrag;
            activeFavoriteDrag = null;
            ClearFavoriteDrop();
        }
    }

    private bool IsCurrentFavoriteDrag(DragEventArgs e) => CanDragFavorites &&
        activeFavoriteDrag is { } drag && drag.WorkspacePath == workflow.Compatibility.WorkspacePath &&
        drag.WorkspaceId == workflow.Synchronization.WorkspaceId &&
        e.Data.GetDataPresent(typeof(FavoriteDrag)) && ReferenceEquals(e.Data.GetData(typeof(FavoriteDrag)), drag);

    private void ShowFavoriteDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!IsCurrentFavoriteDrag(e)) { ClearFavoriteDrop(); return; }
        favoriteDropPoint = e.GetPosition(FavoritesList);
        if (TryFavoriteDestination(favoriteDropPoint.Value, out _, out var marker))
        {
            e.Effects = DragDropEffects.Move;
            ShowFavoriteInsertion(marker);
        }
        else ClearFavoriteInsertion();
    }

    private void LeaveFavoriteDrop(object sender, DragEventArgs e) => ClearFavoriteDrop();

    private void ScrollFavoriteDrag(object? sender, EventArgs e)
    {
        if (!CanDragFavorites || favoriteDropPoint is not { } point || FindScrollViewer(FavoritesList) is not { } scroll) return;
        if (point.Y < 16) scroll.LineUp();
        else if (point.Y > FavoritesList.ActualHeight - 16) scroll.LineDown();
        else return;
        if (TryFavoriteDestination(point, out _, out var marker)) ShowFavoriteInsertion(marker);
        else ClearFavoriteInsertion();
    }

    private bool TryFavoriteDestination(Point point, out string? beforeEmail, out double marker)
    {
        beforeEmail = null;
        marker = 0;
        if (point.X < 0 || point.Y < 0 || point.X >= FavoritesList.ActualWidth || point.Y >= FavoritesList.ActualHeight)
            return false;
        for (var hit = FavoritesList.InputHitTest(point) as DependencyObject;
            hit is not null && hit != FavoritesList; hit = VisualTreeHelper.GetParent(hit))
            if (hit is ScrollBar) return false;
        var last = -1;
        for (var index = 0; index < FavoritesList.Items.Count; index++)
        {
            if (FavoritesList.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem container ||
                container.DataContext is not FavoriteRow row) continue;
            var top = container.TranslatePoint(new Point(), FavoritesList).Y;
            var bottom = top + container.ActualHeight;
            if (bottom < 0 || top > FavoritesList.ActualHeight) continue;
            last = index;
            if (point.Y < (top + bottom) / 2)
            {
                beforeEmail = row.Person.Email;
                marker = Math.Max(1, top);
                return true;
            }
            marker = Math.Min(FavoritesList.ActualHeight - 1, bottom);
        }
        return last >= 0 && last == FavoritesList.Items.Count - 1;
    }

    private void ShowFavoriteInsertion(double position)
    {
        if (favoriteInsertion is null && AdornerLayer.GetAdornerLayer(FavoritesList) is { } layer)
        {
            favoriteInsertion = new(FavoritesList, (Brush)FindResource("AccentBrush")) { IsHitTestVisible = false };
            layer.Add(favoriteInsertion);
        }
        if (favoriteInsertion is null) return;
        favoriteInsertion.Position = position;
        favoriteInsertion.InvalidateVisual();
    }

    private void ClearFavoriteInsertion()
    {
        if (favoriteInsertion is not null)
            AdornerLayer.GetAdornerLayer(FavoritesList)?.Remove(favoriteInsertion);
        favoriteInsertion = null;
    }

    private void ClearFavoriteDrop()
    {
        favoriteDropPoint = null;
        ClearFavoriteInsertion();
    }

    private async void CompleteFavoriteDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (activeFavoriteDrag is not { } drag || !IsCurrentFavoriteDrag(e) ||
            !TryFavoriteDestination(e.GetPosition(FavoritesList), out var before, out _)) return;
        var moving = drag.Email;
        e.Effects = DragDropEffects.Move;
        ClearFavoriteDrop();
        if (await RunWorkflowAsync(() => workflow.ReorderFavorite(moving, before),
            "Saving local Favorite arrangement...", ordinarySave: true)) RefreshPeople();
        ShowStatus();
    }

    private bool refreshingQueries;
    private readonly Dictionary<string, bool> unsavedFavorites = new(StringComparer.OrdinalIgnoreCase);
    private bool? unsavedFavorite
    {
        get => selectedEmail is { } owner && unsavedFavorites.TryGetValue(owner, out var value) ? value : null;
        set
        {
            if (selectedEmail is not { } owner) return;
            if (value is { } favorite) unsavedFavorites[owner] = favorite;
            else unsavedFavorites.Remove(owner);
        }
    }
    private SearchResult? selectedMatch => workflow.PeopleNavigation.SelectedResult;
    private bool queryDirty = true;
    private string? lastQuery;
    private int queryRequest;
    private int queryIntent;
    private Task searchRefresh = Task.CompletedTask;
    private bool PeopleSearchWorkBlocked => workPending && !workAllowsBrowsing;
    private bool activatingSearch;
    private FrameworkElement? matchedProfileValue;
    private string? matchedProfileHelp;
    private Paragraph? matchedFormerFact;

    private async void ConfirmSearchQuery(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || workflow.PeopleNavigation.IsBrowsing) return;
        if (e.Key is not (Key.Up or Key.Down or Key.Enter)) return;
        e.Handled = true;
        if (!await AwaitSearchResults()) return;
        if (e.Key is Key.Up or Key.Down)
        {
            workflow.MoveSearchHighlight(e.Key == Key.Down ? 1 : -1);
            ShowSearchHighlight();
        }
        else if (e.Key == Key.Enter)
        {
            if (workflow.PeopleNavigation.HighlightedResult is { } result) await ActivateSearchResult(result);
        }
    }

    private async Task<bool> AwaitSearchResults()
    {
        var query = SearchQuery.Text;
        var request = queryRequest;
        await searchRefresh;
        return request == queryRequest && query == SearchQuery.Text &&
            !PeopleSearchWorkBlocked && !queryDirty;
    }

    private void HighlightSearchResult(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingQueries) workflow.HighlightSearchResult(SearchResults.SelectedItem as PersonSearchResult);
    }

    private void ShowSearchHighlight()
    {
        var wasRefreshing = refreshingQueries;
        refreshingQueries = true;
        try
        {
            SearchResults.SelectedItem = SearchResults.Items.Cast<PersonSearchResult>().FirstOrDefault(r =>
                workflow.PeopleNavigation.HighlightedResult is { } highlighted && SameSearchPerson(r, highlighted));
            if (SearchResults.SelectedItem is { } selected) SearchResults.ScrollIntoView(selected);
        }
        finally { refreshingQueries = wasRefreshing; }
    }

    private async void ActivateSearchWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (SearchResults.SelectedItem is PersonSearchResult selected)
        {
            await ActivateSearchResult(selected);
            return;
        }
        if (!await AwaitSearchResults()) return;
        if (SearchResults.SelectedItem is PersonSearchResult result) await ActivateSearchResult(result);
    }

    private async void ActivateSearchWithMouse(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(SearchResults, source) is not ListBoxItem { DataContext: PersonSearchResult result }) return;
        e.Handled = true;
        await ActivateSearchResult(result);
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        SearchQuery.Clear();
        FocusSearchQuery(selectAll: false);
    }

    private void ChangeSearchQuery(object sender, TextChangedEventArgs e)
    {
        queryIntent++;
        if (SearchResults is null || loading) return;
        var wasBrowsing = workflow.PeopleNavigation.IsBrowsing;
        if (wasBrowsing && !string.IsNullOrWhiteSpace(SearchQuery.Text) && PeoplePanel.Visibility == Visibility.Visible)
            RememberPeopleBrowsing();
        workflow.BeginPeopleSearch(SearchQuery.Text);
        if (!wideWorkspace && !workflow.PeopleNavigation.IsBrowsing) workflow.ShowPeopleOverlay(true);
        UpdatePeopleNavigation();
        if (!wasBrowsing && workflow.PeopleNavigation.IsBrowsing)
        {
            if (pendingPeopleReveal is not null) RevealSelectedPerson();
            else RestorePeopleBrowsing();
        }
        if (workflow.PeopleNavigation.IsBrowsing)
        {
            refreshingQueries = true;
            SearchResults.SelectedItem = null;
            refreshingQueries = false;
            ClearSearchContext(preserveRememberedNote: true);
        }
        RefreshSearchAndFavorites();
    }

    private async void RefreshSearchAndFavorites()
    {
        if (SearchResults is null || refreshingQueries || PeopleSearchWorkBlocked) return;
        var query = SearchQuery.Text;
        if (query != workflow.PeopleNavigation.Query) return;
        if (!queryDirty && lastQuery == query)
        {
            refreshingQueries = true;
            FavoritesList.SelectedItem = FavoritesList.Items.Cast<FavoriteRow>().FirstOrDefault(r =>
                string.Equals(r.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase));
            refreshingQueries = false;
            return;
        }
        queryDirty = false;
        lastQuery = query;
        var request = ++queryRequest;
        var searchRequest = workflow.BeginPeopleSearch(query);
        searchRefresh = RefreshSearchSnapshot(query, request, searchRequest);
        await searchRefresh;
    }

    private async Task RefreshSearchSnapshot(string query, int request, long searchRequest)
    {
        var snapshot = await Task.Run(() => (Results: workflow.SearchPeople(query),
            Favorites: workflow.FavoritePeople, Current: workflow.IsWorkspaceCurrent));
        if (request != queryRequest || PeopleSearchWorkBlocked || query != SearchQuery.Text) return;
        if (!workflow.PublishPeopleSearchResults(searchRequest, snapshot.Results))
        {
            queryDirty = true;
            return;
        }
        refreshingQueries = true;
        try
        {
            var results = snapshot.Results;
            SearchResults.ItemsSource = results;
            ShowSearchHighlight();
            SearchCount.Text = string.IsNullOrWhiteSpace(SearchQuery.Text) ? "Enter text to search local information." :
                $"People found: {results.Count} — local profiles and notes";
            if (selectedMatch is not null)
            {
                var match = results.FirstOrDefault(r => r.Matches.Any(m => SameSearchDestination(m, selectedMatch)));
                if (match is null) ClearSearchContext(preserveRememberedNote: true);
            }
            var favorites = snapshot.Favorites.Select(p => new FavoriteRow(p,
                (snapshot.Current ? "" : "STALE retained — ") +
                $"{p.Heading} ({p.Email})" + (p.Archived ? " — Archived, retained profile" : ""))).ToArray();
            if (!favorites.SequenceEqual(FavoritesList.Items.Cast<FavoriteRow>())) FavoritesList.ItemsSource = favorites;
            FavoritesList.SelectedItem = favorites.FirstOrDefault(p =>
                string.Equals(p.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase));
            FavoriteCount.Text = $"Favorites: {favorites.Length}";
        }
        finally { refreshingQueries = false; }
    }

    private static bool SameSearchDestination(SearchResult left, SearchResult right) =>
        WorkspaceViewModel.SameSearchDestination(left, right);

    private static bool SameSearchPerson(PersonSearchResult left, PersonSearchResult right) =>
        string.Equals(left.Person.Email, right.Person.Email, StringComparison.OrdinalIgnoreCase);

    private bool PersonHistoryViewActive =>
        !openingViewPending &&
        ExplorerPanel.Visibility == Visibility.Visible && SettingsPanel.Visibility != Visibility.Visible &&
        !workflow.IsImportOpen && ExitDecision.Visibility != Visibility.Visible &&
        !ComponentDispatcher.IsThreadModal &&
        !OwnedWindows.Cast<Window>().Any(window => window.IsVisible);

    private bool CanUsePersonHistory => !openingViewPending && !PeopleSearchWorkBlocked && PersonHistoryViewActive;

    private void NavigatePersonMouse(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2) ||
            !PersonHistoryViewActive) return;
        e.Handled = true;
        if (e.RoutedEvent == Mouse.PreviewMouseDownEvent)
            NavigatePersonHistory(forward: e.ChangedButton == MouseButton.XButton2);
    }

    private void NavigatePersonBack(object sender, RoutedEventArgs e) => NavigatePersonHistory(forward: false);
    private void NavigatePersonForward(object sender, RoutedEventArgs e) => NavigatePersonHistory(forward: true);

    private bool NavigatePersonHistory(bool forward)
    {
        if (!CanUsePersonHistory || !(forward ? workflow.CanNavigateForward : workflow.CanNavigateBack)) return false;
        if (!TryLeaveLocalEdits(browsing: true)) return false;
        var focusGuard = CaptureHistoryFocusGuard();
        if (!(forward ? workflow.NavigateForward() : workflow.NavigateBack()))
        {
            ShowNavigationBlocked(workflow.Status);
            return false;
        }
        var email = workflow.PeopleNavigation.SelectedEmail!;
        return PresentAcceptedPersonNavigation(email, PeopleRevealFocus.Preserve, historyFocusGuard: focusGuard);
    }

    private bool PresentAcceptedPersonNavigation(string email, PeopleRevealFocus revealFocus,
        HistoryFocusGuard? historyFocusGuard = null)
    {
        var samePerson = string.Equals(selectedEmail, email, StringComparison.OrdinalIgnoreCase);
        if (!NavigateTo(email, searchNavigation: true)) return false;
        if (!samePerson)
        {
            PersonNotes.RefreshExternalWorkspace();
            TeamNotes.RefreshExternalWorkspace();
        }
        ClearSearchContext();
        SearchQuery.Clear();
        ShowArchivedPeople.IsChecked = workflow.PeopleNavigation.ArchivedPeopleVisible;
        expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
        SchedulePeopleReveal(email, revealFocus, historyFocusGuard);
        UpdatePeopleNavigation();
        ShowStatus();
        if (revealFocus == PeopleRevealFocus.FocusRevealedRow)
        {
            if (wideWorkspace) RevealSelectedPerson();
            else FocusPeopleEntry();
        }
        else
        {
            if (EnsureHistoryFocusFallback(historyFocusGuard) && pendingPeopleReveal is not null)
                pendingPeopleReveal = pendingPeopleReveal with { HistoryFocusGuard = null };
            if (wideWorkspace) RevealSelectedPerson();
        }
        return true;
    }

    private async Task ActivateSearchResult(PersonSearchResult result)
    {
        if (refreshingQueries || activatingSearch) return;
        activatingSearch = true;
        try
        {
            var query = SearchQuery.Text;
            var intent = queryIntent;
            var browsing = peopleBrowseRequest;
            var workspace = workflow.Compatibility.WorkspacePath;
            var identity = workflow.Synchronization.WorkspaceId;
            var current = await Task.Run(() => workflow.SearchPeople(query).FirstOrDefault(r => SameSearchPerson(r, result)));
            if (query != SearchQuery.Text || intent != queryIntent || browsing != peopleBrowseRequest ||
                workspace != workflow.Compatibility.WorkspacePath || identity != workflow.Synchronization.WorkspaceId) return;
            if (PeopleSearchWorkBlocked)
            {
                TryLeaveLocalEdits();
                return;
            }
            if (current is null)
            {
                RefreshSearchAndFavorites();
                ShowActionNotice("That search match is no longer available in the validated Workspace.",
                    OperationalNoticeCategory.NavigationOrTarget);
                return;
            }
            result = current;
            if (!TryLeaveLocalEdits(browsing: true))
            {
                return;
            }
            if (!workflow.NavigateSearchResult(result))
            {
                ShowNavigationBlocked(workflow.Status);
                return;
            }
            PresentAcceptedPersonNavigation(result.Person.Email, PeopleRevealFocus.FocusRevealedRow);
        }
        finally { activatingSearch = false; }
    }

    private SearchResult? pendingPreparedContext;

    private bool CanRevealPreparedContext => ExplorerPanel.Visibility == Visibility.Visible &&
        !workflow.IsImportOpen && workflow.PeopleNavigation.IsBrowsing && !workflow.PeopleNavigation.OverlayOpen;

    private void RevealPreparedContext()
    {
        if (!CanRevealPreparedContext || pendingPreparedContext is not { } result) return;
        pendingPreparedContext = null;
        if (selectedMatch is not null && SameSearchDestination(result, selectedMatch))
            ShowSearchContext(result, deferUntilBrowsing: true);
    }

    private void ShowSearchContext(SearchResult result, bool deferUntilBrowsing = false)
    {
        var target = SearchDestinationSurface(result);
        Block? readingBlock = null;
        switch (result.Source)
        {
            case SearchSource.Profile:
                matchedProfileValue = target;
                matchedProfileHelp = System.Windows.Automation.AutomationProperties.GetHelpText(target);
                System.Windows.Automation.AutomationProperties.SetHelpText(target, result.Label);
                if (target is TextBlock value) value.Background = (Brush)FindResource("SearchMatchBrush");
                else if (target is Control control) control.Background = (Brush)FindResource("SearchMatchBrush");
                if (result.Field == "archived" && !result.Person.Archived)
                {
                    PersonArchivalStatus.Text = "Not archived";
                    PersonArchivalStatus.ToolTip = "This Person is not archived. This is not employment or presence information.";
                    PersonArchivalStatus.Visibility = Visibility.Visible;
                }
                break;
            case SearchSource.InheritedTeamNote:
                readingBlock = TeamNotes.RevealInheritedNote(result.NoteId!.Value);
                break;
            case SearchSource.ProfileHistory:
                HistoryAccess.IsExpanded = true;
                break;
            case SearchSource.HistoricalTeamNote:
            case SearchSource.FormerReportingChain:
                HistoryAccess.IsExpanded = true;
                var capture = HistoricalTeamReading.Document.Blocks.OfType<Section>()
                    .Single(section => Equals(section.Tag, result.HistoricalContextId));
                readingBlock = result.NoteId is { } id
                    ? capture.Blocks.OfType<Section>().Single(section => Equals(section.Tag, id)) : capture;
                if (result.Source == SearchSource.FormerReportingChain)
                {
                    matchedFormerFact = new Paragraph(new Run(result.SourceLabel + "\n" + result.MatchText))
                        { Background = (Brush)FindResource("SearchMatchBrush") };
                    capture.Blocks.InsertBefore(capture.Blocks.FirstBlock, matchedFormerFact);
                }
                System.Windows.Automation.AutomationProperties.SetHelpText(HistoricalTeamReading,
                    $"{result.Label}; capture {result.HistoricalContextId}; note {result.NoteId}");
                break;
        }
        if (deferUntilBrowsing && !CanRevealPreparedContext)
        {
            pendingPreparedContext = result;
            return;
        }
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ExplorerPanel.Visibility != Visibility.Visible || workflow.PeopleNavigation.OverlayOpen ||
                selectedMatch is null || !SameSearchDestination(result, selectedMatch)) return;
            if (deferUntilBrowsing && !CanRevealPreparedContext)
            {
                pendingPreparedContext = result;
                return;
            }
            FocusManager.SetFocusedElement(this, target);
            if (IsVisible) target.Focus();
            if (readingBlock is not null) readingBlock.BringIntoView();
            else target.BringIntoView(new Rect(0, 0, target.ActualWidth, Math.Min(40, target.ActualHeight)));
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private FrameworkElement SearchDestinationSurface(SearchResult result) => result.Source switch
    {
        SearchSource.PersonNote => PersonNotes.NoteReading,
        SearchSource.OwnedTeamNote => TeamNotes.NoteReading,
        SearchSource.InheritedTeamNote => TeamNotes.InheritedNoteReading,
        SearchSource.HistoricalTeamNote or SearchSource.FormerReportingChain => HistoricalTeamReading,
        SearchSource.ProfileHistory => ProfileTimelineText,
        _ => result.Field switch
        {
            "displayName" => DirectoryName, "preferredName" => ProfileHeading, "email" => Email,
            "alias" => AliasValue, "jobTitle" => JobTitleValue, "department" => DepartmentValue,
            "officeBuilding" => OfficeBuildingValue, "officeNumber" => OfficeNumberValue,
            "officeState" => OfficeStateValue, "officeCountry" => OfficeCountryValue,
            "linkedInProfileUrl" => LinkedInProfileUrlValue, "managerEmail" => Manager,
            "isFavorite" => FavoriteButton, "archived" => PersonArchivalStatus, "photoPath" => Photo,
            _ => ProfileHeading
        }
    };

    private bool HasRememberedNoteContext =>
        selectedMatch is { Source: SearchSource.InheritedTeamNote or SearchSource.HistoricalTeamNote } result &&
        workflow.PeopleNavigation.LastValidView is { } remembered &&
        remembered.PersonEmail.Equals(result.Person.Email, StringComparison.OrdinalIgnoreCase) &&
        remembered.Source == result.Source && remembered.NoteId == result.NoteId &&
        remembered.HistoricalContextId == result.HistoricalContextId &&
        string.Equals(remembered.NoteOwnerEmail, result.NoteOwner?.Email, StringComparison.OrdinalIgnoreCase) &&
        (result.Source == SearchSource.InheritedTeamNote
            ? workflow.GetInheritedTeamNotes(result.Person.Email).Any(note => note.Note.Id == result.NoteId &&
                note.Owner.Email.Equals(remembered.NoteOwnerEmail, StringComparison.OrdinalIgnoreCase))
            : workflow.GetHistoricalTeamContexts(result.Person.Email).Any(capture => capture.Id == result.HistoricalContextId &&
                capture.TeamNotes.Any(note => note.Id == result.NoteId &&
                    note.OwnerEmail.Equals(remembered.NoteOwnerEmail, StringComparison.OrdinalIgnoreCase))));

    private void ClearSearchContext(bool clearSelection = true, bool preserveRememberedNote = false)
    {
        var retained = preserveRememberedNote && HasRememberedNoteContext;
        if (!retained)
        {
            pendingPreparedContext = null;
            if (clearSelection) workflow.CloseSearchContext();
        }
        if (matchedProfileValue == PersonArchivalStatus && selectedEmail is { } email &&
            workflow.GetRelationships(email)?.Person is { Archived: false })
        {
            PersonArchivalStatus.Text = "";
            PersonArchivalStatus.Visibility = Visibility.Collapsed;
        }
        if (matchedProfileValue is TextBlock value) value.ClearValue(TextBlock.BackgroundProperty);
        else if (matchedProfileValue is Control control) control.ClearValue(Control.BackgroundProperty);
        if (matchedProfileValue is not null)
            System.Windows.Automation.AutomationProperties.SetHelpText(matchedProfileValue, matchedProfileHelp ?? "");
        matchedProfileValue = null;
        matchedProfileHelp = null;
        if (matchedFormerFact?.Parent is Section section) section.Blocks.Remove(matchedFormerFact);
        matchedFormerFact = null;
        if (!retained) System.Windows.Automation.AutomationProperties.SetHelpText(HistoricalTeamReading, "");
    }

    private static bool IsFavoriteDragHandle(DependencyObject? source)
    {
        for (var current = source; current is not null; current = GetParentObject(current))
        {
            if (current is Thumb) return true;
            if (current is ListBoxItem or ListBox) return false;
        }
        return false;
    }

    private void SelectFavoritePerson(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingQueries || FavoritesList.SelectedItem is not FavoriteRow row) return;
        ActivateFavorite(row);
    }

    private void ReactivateFavoriteWithMouse(object sender, MouseButtonEventArgs e)
    {
        if (refreshingQueries || e.OriginalSource is not DependencyObject source ||
            IsFavoriteDragHandle(source) ||
            ItemsControl.ContainerFromElement(FavoritesList, source) is not ListBoxItem { DataContext: FavoriteRow row })
            return;
        // SelectionChanged handles selecting a different Favorite; only handle re-clicking the already-selected Favorite here.
        if (!Equals(FavoritesList.SelectedItem, row)) return;
        var overlay = workflow.PeopleNavigation.OverlayOpen;
        if (ActivateFavorite(row) && overlay) e.Handled = true;
    }

    private void ActivateFavoriteWithKeyboard(object sender, KeyEventArgs e)
    {
        if (refreshingQueries || Keyboard.Modifiers != ModifierKeys.None ||
            e.Key is not (Key.Enter or Key.Space) || e.IsRepeat) return;
        var row = e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(FavoritesList, source) is ListBoxItem { DataContext: FavoriteRow itemRow }
            ? itemRow
            : FavoritesList.SelectedItem as FavoriteRow;
        if (row is null) return;
        e.Handled = true;
        ActivateFavorite(row);
    }

    private bool ActivateFavorite(FavoriteRow row)
    {
        var overlay = workflow.PeopleNavigation.OverlayOpen;
        var accepted = NavigateIndirectPerson(row.Person.Email);
        if (accepted)
        {
            ClearSearchContext();
            if (overlay) FocusPersonAfterOverlay();
        }
        else
        {
            var wasRefreshing = refreshingQueries;
            refreshingQueries = true;
            try
            {
                FavoritesList.SelectedItem = FavoritesList.Items.Cast<FavoriteRow>().FirstOrDefault(r =>
                    string.Equals(r.Person.Email, selectedEmail, StringComparison.OrdinalIgnoreCase));
            }
            finally { refreshingQueries = wasRefreshing; }
        }
        RefreshSearchAndFavorites();
        return accepted;
    }

    private void ShowFavorite(PersonProfile person)
    {
        var action = person.IsFavorite ? "Unmark favorite" : "Mark favorite";
        FavoriteButton.Content = person.IsFavorite ? "\uE735" : "\uE734";
        System.Windows.Automation.AutomationProperties.SetName(FavoriteButton, action);
        FavoriteButton.ToolTip = action;
        FavoriteButton.IsEnabled = CanEditCurrentWorkspace && !workPending;
        FavoriteStatus.Text = (person.IsFavorite ? "Marked favorite" : "Not marked favorite") +
            (unsavedFavorite.HasValue ? " — pending action NOT saved" : "");
        FavoriteStatus.Visibility = unsavedFavorite.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ChangeFavorite(object sender, RoutedEventArgs e)
    {
        if (selectedEmail is null || workPending) return;
        var person = workflow.GetRelationships(selectedEmail)!.Person;
        var favorite = !person.IsFavorite;
        if (await RunWorkflowAsync(() => workflow.EditFavorite(person.Email, favorite), "Saving local favorite…", ordinarySave: true))
        {
            unsavedFavorites.Remove(person.Email);
            RefreshPeople();
        }
        else if (!workflow.CanSafelyClose) unsavedFavorites[person.Email] = favorite;
        if (selectedEmail == person.Email) ShowFavorite(workflow.GetRelationships(person.Email)!.Person);
        InvalidateRelationshipPreview();
    }
}
