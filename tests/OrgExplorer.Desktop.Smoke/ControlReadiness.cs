using System.IO;
using System.Runtime.ExceptionServices;

namespace OrgExplorer.Desktop.Smoke;

internal static class ControlReadiness
{
    internal readonly record struct UiWaitDeadlines(TimeSpan Await, TimeSpan CloseExit);

    internal static readonly UiWaitDeadlines OrdinaryUiDeadlines = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30));
    internal static readonly UiWaitDeadlines ScaleUiDeadlines = new(TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(60));
    internal static readonly TimeSpan ScaleTreeUiAwaitDeadline = TimeSpan.FromSeconds(360);

    internal static UiWaitDeadlines UiDeadlinesForScenario(string scenarioName, IReadOnlyCollection<string> scaleScenarios) =>
        scaleScenarios.Contains(scenarioName) ? ScaleUiDeadlines : OrdinaryUiDeadlines;

    internal static void AwaitCondition(
        Func<bool> condition,
        TimeSpan timeout,
        Func<Exception, bool> isTransientError,
        TimeProvider timeProvider,
        Action<TimeSpan> delay,
        Func<int, TimeSpan> backoff,
        string timeoutMessage)
    {
        var started = timeProvider.GetTimestamp();
        var poll = 0;
        while (timeProvider.GetElapsedTime(started) < timeout)
        {
            try
            {
                if (condition()) return;
            }
            catch (Exception error) when (isTransientError(error)) { }
            poll++;
            delay(backoff(poll));
        }
        throw new TimeoutException(timeoutMessage);
    }

    internal static bool IsApplicationWindow(Func<string, bool> containsControl, bool allowOpening = false) =>
        containsControl("OpenSettings") || allowOpening && containsControl("WorkspaceOpening");

    internal sealed record WindowDiscoverySummary(
        int Polls,
        bool EverSawCandidateWindow,
        int MaxCandidateCount,
        int LastCandidateCount,
        int TransientCandidateErrors,
        int FallbackCandidatesTried);

    internal static TWindow AwaitApplicationWindow<TWindow>(
        Action<int> ensureRunning,
        Func<IReadOnlyList<TWindow>> findTopLevelWindows,
        Func<IReadOnlyList<TWindow>, TWindow?> findFallbackWindow,
        Func<TWindow, string, bool> containsControl,
        Func<Exception, bool> isTransientCandidateError,
        Action<Func<bool>> awaitState,
        bool allowOpening = false,
        Func<WindowDiscoverySummary, TimeoutException, TimeoutException>? onTimeout = null) where TWindow : class
    {
        TWindow? matched = null;
        var polls = 0;
        var everSawCandidate = false;
        var maxCandidates = 0;
        var lastCandidates = 0;
        var transientErrors = 0;
        var fallbackTried = 0;

        bool Matches(TWindow candidate)
        {
            try
            {
                return IsApplicationWindow(id => containsControl(candidate, id), allowOpening);
            }
            catch (Exception error) when (isTransientCandidateError(error))
            {
                transientErrors++;
                return false;
            }
        }

        try
        {
            awaitState(() =>
            {
                polls++;
                ensureRunning(polls);
                IReadOnlyList<TWindow> candidates;
                try
                {
                    candidates = findTopLevelWindows();
                }
                catch (Exception error) when (isTransientCandidateError(error))
                {
                    transientErrors++;
                    candidates = Array.Empty<TWindow>();
                }
                var count = candidates.Count;
                foreach (var candidate in candidates)
                {
                    if (!Matches(candidate)) continue;
                    matched = candidate;
                    lastCandidates = count;
                    if (count > 0) everSawCandidate = true;
                    if (count > maxCandidates) maxCandidates = count;
                    return true;
                }
                TWindow? fallback = null;
                try
                {
                    fallback = findFallbackWindow(candidates);
                }
                catch (Exception error) when (isTransientCandidateError(error))
                {
                    transientErrors++;
                }
                if (fallback is not null)
                {
                    fallbackTried++;
                    count++;
                    if (Matches(fallback))
                    {
                        matched = fallback;
                        lastCandidates = count;
                        everSawCandidate = true;
                        if (count > maxCandidates) maxCandidates = count;
                        return true;
                    }
                }
                lastCandidates = count;
                if (count > 0) everSawCandidate = true;
                if (count > maxCandidates) maxCandidates = count;
                return false;
            });
            return matched!;
        }
        catch (TimeoutException error) when (onTimeout is not null)
        {
            var summary = new WindowDiscoverySummary(
                polls, everSawCandidate, maxCandidates, lastCandidates, transientErrors, fallbackTried);
            throw onTimeout(summary, error);
        }
    }

    internal sealed record WindowMaximizeObservation<TPattern>(
        TPattern Pattern,
        bool ReadyForUserInteraction,
        bool CanMaximize,
        bool IsModal,
        bool VisualStateMaximized,
        bool NativeMaximized) where TPattern : class;

    internal static void AwaitMaximizedWindow<TPattern>(
        Func<WindowMaximizeObservation<TPattern>?> observe,
        Action<TPattern> maximize,
        Action<Func<bool>> awaitState) where TPattern : class
    {
        var requested = false;
        awaitState(() =>
        {
            var state = observe();
            if (state is null) return false;
            if (state.VisualStateMaximized && state.NativeMaximized) return true;
            if (requested || !state.ReadyForUserInteraction || !state.CanMaximize || state.IsModal) return false;
            requested = true;
            maximize(state.Pattern);
            var after = observe();
            return after is not null && after.VisualStateMaximized && after.NativeMaximized;
        });
    }

    internal sealed record ImportApplication(bool ApplyEnabled, bool PreviewEnabled);

    internal static void AwaitAppliedImport(Func<ImportApplication> observe, Func<bool> durableChange,
        Action<Func<bool>> awaitState) =>
        awaitState(() =>
        {
            var controls = observe();
            return !controls.ApplyEnabled && controls.PreviewEnabled && durableChange();
        });

    internal sealed record PersonIdentity(string? Email, bool? StartingViewOffscreen);

    internal sealed record LocalWorkControl(string Name, bool Visible, bool Enabled, string ItemStatus);

    internal static bool IsLocalWorkIdle(string activity, string status, Func<string, LocalWorkControl?> observe)
    {
        if (activity != "Ready" || status.StartsWith("Pending", StringComparison.Ordinal)) return false;
        bool Visible(string id) => observe(id)?.Visible == true;
        LocalWorkControl Required(string id) => observe(id) ??
            throw new InvalidOperationException("Missing actual UI control: " + id);
        if (observe("Email") is null)
        {
            if (Visible("WorkspaceStart")) return true;
            if (Visible("WorkspaceStartupStatus") && Required("WorkspaceStartupStatus").Name.Length > 0)
                return Visible("SettingsTitle") &&
                    Visible("RetryStartupWorkspace") && Required("RetryStartupWorkspace").Enabled &&
                    Visible("ChooseAnotherWorkspace") && Required("ChooseAnotherWorkspace").Enabled;
            if (Visible("NoticeSummary") &&
                Required("NoticeSummary").Name.StartsWith("Workspace unavailable.", StringComparison.Ordinal))
                return Visible("SettingsTitle") &&
                    Visible("NoticeChooseWorkspace") && Required("NoticeChooseWorkspace").Enabled &&
                    Visible("NoticeRetry") && Required("NoticeRetry").Enabled;
            if (Visible("SettingsTitle"))
                return Visible("WorkspaceSaveStatus") &&
                    (Required("WorkspaceSaveStatus").Name == "Workspace save status: All local changes saved" ||
                     status == "Choose a Workspace." &&
                     Required("WorkspaceSaveStatus").Name == "Workspace save status: No Workspace open");
            if (observe("WorkspaceStart") is null)
                throw new InvalidOperationException("Missing actual UI control: WorkspaceStart");
            throw new InvalidOperationException("Startup has neither a Person identity nor a purposeful starting view.");
        }
        return Required("Email").Name.Length == 0 ||
            !Required("PersonNotesSurface").ItemStatus.StartsWith("Pending", StringComparison.Ordinal) &&
            !Required("TeamNotesSurface").ItemStatus.StartsWith("Pending", StringComparison.Ordinal);
    }

    internal static void AssertPersonHistoryState(Func<(bool? Back, bool? Forward)> observe,
        bool back, bool forward, Action<Func<bool>> awaitState)
    {
        (bool? Back, bool? Forward) current = default;
        awaitState(() =>
        {
            current = observe();
            return current.Back is not null && current.Forward is not null;
        });
        if (current.Back != back || current.Forward != forward)
            throw new InvalidOperationException($"Person history endpoint changed: Back={current.Back}; Forward={current.Forward}; expected={back}/{forward}.");
    }

    internal static string AwaitPersonIdentity(Func<PersonIdentity> observe, Action<Func<bool>> awaitState)
    {
        var identity = AwaitControl(observe,
            current => current.Email is not null || current.StartingViewOffscreen == false, awaitState);
        return identity.Email ?? "";
    }

    internal static bool HasObservedPersonIdentity(Func<PersonIdentity> observe, Action<Func<bool>> awaitState) =>
        !string.IsNullOrEmpty(AwaitControl(observe, _ => true, awaitState).Email);

    internal static void AwaitMousePersonHistory(bool browsing, string email, Func<PersonIdentity> observePerson,
        Func<string> readQuery, Func<bool> excludedSurfaceVisible, Action<Func<bool>> awaitState) =>
        awaitState(() => browsing
            ? observePerson().Email == email && readQuery() == ""
            : excludedSurfaceVisible());

    internal static void AssertExcludedMousePersonHistory(Action<bool> inputOnExcludedSurface,
        Action returnToPeople, Action assertRetainedHistory)
    {
        foreach (var forward in new[] { false, true })
        {
            inputOnExcludedSurface(forward);
            returnToPeople();
            assertRetainedHistory();
        }
    }

    internal static TPattern AwaitExpandedPattern<TPattern>(Action expand, Func<TPattern> find,
        Action<Func<bool>> awaitState) where TPattern : class
    {
        expand();
        return AwaitControl(find, pattern => pattern is not null, awaitState);
    }

    internal static void AwaitSectionExpansion<TPattern>(Func<TPattern> find, Func<TPattern, bool> isExpanded,
        Action<TPattern> expand, Action<Func<bool>> awaitState)
    {
        var requested = false;
        awaitState(() =>
        {
            var pattern = find();
            var expanded = isExpanded(pattern);
            if (requested || expanded) return expanded;
            requested = true;
            expand(pattern);
            return false;
        });
    }

    internal static TControl AwaitControl<TControl>(Func<TControl> find, Func<TControl, bool> isReady,
        Action<Func<bool>> awaitState) where TControl : class
    {
        TControl? control = null;
        awaitState(() =>
        {
            control = find();
            return isReady(control);
        });
        return control!;
    }

    internal static void ScrollToTopIfScrollable(Func<bool> isScrollable, Action scrollToTop)
    {
        if (isScrollable()) scrollToTop();
    }

    internal static void PreparePeopleBrowsing(Func<string> readQuery, Action clearQuery,
        Func<bool> needsOverlay, Action openOverlay, Func<bool> peopleVisible, Action<Func<bool>> awaitState)
    {
        var query = AwaitControl(readQuery, _ => true, awaitState);
        if (query.Length > 0) clearQuery();
        if (needsOverlay()) openOverlay();
        awaitState(peopleVisible);
    }

    internal static void AwaitSearchBrowsing(Func<bool> isCompact, Func<bool, bool> isReady,
        Action<Func<bool>> awaitState)
    {
        awaitState(() => isReady(isCompact()));
    }

    internal static string AwaitReading(Func<string> read, string expected, Action<Func<bool>> awaitState) =>
        AwaitControl(read, text => text.Contains(expected), awaitState);

    internal static string AwaitFailedTeamDesignation(Func<string> readFeedback, Func<string> readKind,
        Action<Func<bool>> awaitState)
    {
        string? kind = null;
        awaitState(() =>
        {
            if (!readFeedback().Contains("NOT saved")) return false;
            kind = readKind();
            return kind.Contains("Other Team note");
        });
        return kind!;
    }

    internal sealed record SelectedRowHeader<THeader>(bool RowOffscreen, bool Selected, THeader? Header) where THeader : class;

    internal static THeader AwaitSelectedHeader<THeader>(Func<SelectedRowHeader<THeader>?> observe,
        Func<THeader, bool> headerReady, Action<Func<bool>> awaitState) where THeader : class
    {
        THeader? header = null;
        awaitState(() =>
        {
            var row = observe();
            // Logical row metadata does not establish the rendered header's visibility.
            if (row is null || !row.Selected || row.Header is null) return false;
            header = row.Header;
            return headerReady(header);
        });
        return header!;
    }

    internal static void AssertCollapsed(IEnumerable<string> sections, Func<string, bool> isCollapsed,
        Action<Func<bool>> awaitState)
    {
        foreach (var section in sections)
        {
            var collapsed = false;
            awaitState(() =>
            {
                collapsed = isCollapsed(section);
                return true;
            });
            if (!collapsed)
                throw new InvalidOperationException($"{section} must not precede everyday Person writing.");
        }
    }

    internal sealed record PendingScaleOpening(
        string ActivityBefore,
        string ActivityAfter,
        bool OpeningVisible,
        string? OpeningLocation,
        string? OpeningStep,
        bool DetailsVisible,
        bool DetailsEnabled,
        bool DetailsExpanded,
        bool DiagnosticsVisible,
        string? DiagnosticsText,
        bool ExcludedChromeAvailable);

    internal static void AwaitPendingScaleOpening(
        Func<PendingScaleOpening> observe,
        Action expandDetails,
        string expectedLocation,
        Action<Func<bool>> awaitState)
    {
        var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedLocation));
        var openingObserved = false;
        var detailsExpanded = false;
        awaitState(() =>
        {
            var state = observe();
            var openingBefore = state.ActivityBefore.Contains("Opening", StringComparison.Ordinal);
            var openingAfter = state.ActivityAfter.Contains("Opening", StringComparison.Ordinal);
            if (!openingAfter)
            {
                if (openingObserved || openingBefore)
                    throw new InvalidOperationException(
                        "Opening details were not responsive while the real scale open was pending.");
                return false;
            }
            openingObserved = true;
            if (!openingBefore) return false;
            if (state.ExcludedChromeAvailable)
                throw new InvalidOperationException(
                    "Explorer or Settings controls remained available while the real scale open was pending.");
            if (!state.OpeningVisible ||
                state.OpeningLocation is null ||
                !string.Equals(Path.TrimEndingDirectorySeparator(state.OpeningLocation), location, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(state.OpeningStep))
                return false;
            if (!detailsExpanded)
            {
                if (!state.DetailsVisible || !state.DetailsEnabled) return false;
                if (state.DetailsExpanded)
                    throw new InvalidOperationException("Opening details must start collapsed before native expansion.");
                expandDetails();
                detailsExpanded = true;
                return false;
            }
            return state.DetailsExpanded &&
                state.DiagnosticsVisible &&
                state.DiagnosticsText is { } diagnostics &&
                diagnostics.Contains($"Workspace: {location}", StringComparison.OrdinalIgnoreCase) &&
                diagnostics.Contains("Outcome: Opening", StringComparison.Ordinal);
        });
    }

    internal static TPattern AwaitPattern<TControl, TPattern>(Func<TControl> find, Func<TControl, bool> isEnabled,
        Func<TControl, TPattern?> getPattern, Action<Func<bool>> awaitState) where TPattern : class
    {
        TPattern? pattern = null;
        awaitState(() =>
        {
            var control = find();
            if (!isEnabled(control)) return false;
            pattern = getPattern(control);
            return pattern is not null;
        });
        return pattern!;
    }

    internal static void AwaitAndInvokeEnabled<TControl, TPattern>(
        Func<TControl> find,
        Func<TControl, bool> isEnabled,
        Func<TControl, TPattern?> getPattern,
        Action<TPattern> invoke,
        Func<Exception, bool> isDisabledRaceError,
        Action<Func<bool>> awaitState) where TPattern : class
    {
        ExceptionDispatchInfo? terminalFailure = null;
        awaitState(() =>
        {
            var control = find();
            if (!isEnabled(control)) return false;
            var pattern = getPattern(control);
            if (pattern is null) return false;
            try
            {
                invoke(pattern);
                return true;
            }
            catch (Exception error) when (isDisabledRaceError(error))
            {
                return false;
            }
            catch (Exception error)
            {
                terminalFailure = ExceptionDispatchInfo.Capture(error);
                return true;
            }
        });
        terminalFailure?.Throw();
    }
}
