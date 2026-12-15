using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class ControlReadinessTests
{
    [Fact]
    [Trait("Category", "Runner")]
    public void History_endpoint_reacquires_both_controls_after_transient_discovery_without_input()
    {
        var observations = 0;
        ControlReadiness.AssertPersonHistoryState(() => ++observations switch
        {
            1 => (false, null),
            2 => (null, false),
            _ => (false, false)
        }, false, false, AwaitReady);
        Assert.Equal(3, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void History_endpoint_does_not_wait_away_an_observed_wrong_state_or_provider_failure()
    {
        var observations = 0;
        Assert.Throws<InvalidOperationException>(() => ControlReadiness.AssertPersonHistoryState(
            () => { observations++; return (false, true); }, false, false, AwaitReady));
        Assert.Equal(1, observations);
        Assert.Throws<TimeoutException>(() => ControlReadiness.AssertPersonHistoryState(
            () => (false, null), false, false, AwaitReady));
        var failure = new InvalidOperationException("External provider refused observation.");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => ControlReadiness.AssertPersonHistoryState(
            () => throw failure, false, false, AwaitReady)));
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("Person")]
    [InlineData("history")]
    public void Excluded_mouse_history_detects_hidden_navigation_before_the_opposite_input_can_conceal_it(string changed)
    {
        var email = "alex@example.com";
        var back = true;
        var forward = false;
        var peopleVisible = false;
        var inputs = new List<bool>();

        Assert.Throws<TimeoutException>(() => ControlReadiness.AssertExcludedMousePersonHistory(
            direction =>
            {
                peopleVisible = false;
                inputs.Add(direction);
                if (changed == "Person") email = direction ? "alex@example.com" : "avery@example.com";
                else (back, forward) = direction ? (true, false) : (false, true);
            },
            () => peopleVisible = true,
            () =>
            {
                Assert.True(peopleVisible);
                AwaitReady(() => email == "alex@example.com" && back && !forward);
            }));
        Assert.Equal(new[] { false }, inputs);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Excluded_mouse_history_observes_retained_Person_and_history_between_each_separate_input()
    {
        var actions = new List<string>();
        ControlReadiness.AssertExcludedMousePersonHistory(
            direction => actions.Add(direction ? "Forward" : "Back"),
            () => actions.Add("People"),
            () => actions.Add("Observe Person and history"));
        Assert.Equal(new[] { "Back", "People", "Observe Person and history",
            "Forward", "People", "Observe Person and history" }, actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Mouse_history_exclusion_observes_the_active_surface_without_waiting_for_hidden_Person_controls()
    {
        var observations = 0;
        ControlReadiness.AwaitMousePersonHistory(false, "alex@example.com",
            () => throw new InvalidOperationException("Settings does not expose the retained Person provider."),
            () => throw new InvalidOperationException("Exclusion must not require a browsing query."),
            () => ++observations == 2, AwaitReady);
        Assert.Equal(2, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Mouse_history_browsing_requires_the_exact_destination_and_cleared_query_without_nested_waits()
    {
        var observations = 0;
        ControlReadiness.AwaitMousePersonHistory(true, "avery@example.com",
            () => ++observations switch
            {
                1 => new(null, null),
                2 => new("alex@example.com", null),
                _ => new("avery@example.com", null)
            },
            () => observations < 4 ? "unaccepted query" : "",
            () => throw new InvalidOperationException("Browsing must observe the Person, not an excluded surface."),
            AwaitReady);
        Assert.Equal(4, observations);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("missing-Person")]
    [InlineData("wrong-Person")]
    [InlineData("uncleared-query")]
    [InlineData("missing-excluded-surface")]
    public void Mouse_history_keeps_wrong_missing_or_unfinished_observations_as_bounded_failures(string failure)
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitMousePersonHistory(
            failure != "missing-excluded-surface", "avery@example.com",
            () => new(failure == "missing-Person" ? null :
                failure == "wrong-Person" ? "alex@example.com" : "avery@example.com", null),
            () => failure == "uncleared-query" ? "unaccepted query" : "",
            () => false, AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Applied_Import_requires_both_finished_UI_application_and_independently_durable_changes()
    {
        var observations = 0;
        var reopens = 0;
        ControlReadiness.AwaitAppliedImport(() => new(++observations <= 1, true),
            () => ++reopens > 1, AwaitReady);
        Assert.Equal(3, observations);
        Assert.Equal(2, reopens);
        Assert.Throws<TimeoutException>(() =>
            ControlReadiness.AwaitAppliedImport(() => new(false, true), () => false, AwaitReady));
        Assert.Throws<TimeoutException>(() =>
            ControlReadiness.AwaitAppliedImport(() => new(true, true), () => true, AwaitReady));
        Assert.Throws<TimeoutException>(() =>
            ControlReadiness.AwaitAppliedImport(() => new(false, false), () => true, AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Explicit_profile_submission_retains_a_complete_snapshot_after_transient_field_absence_without_replaying_input()
    {
        var ui = new ProfileSubmissionUi();
        ui.BeginAndSetTitle();
        ui.Missing = (poll, id) => poll == 1 && id == "DirectoryNameEditor";

        try
        {
            var submitted = ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation);
            Assert.Equal("morgan@example.com", submitted.Owner);
            Assert.Equal(@"C:\isolated\profile workspace", submitted.Workspace);
            Assert.True(submitted.Editing);
            Assert.Equal(new string?[] { "Morgan Example", "morgan", "Changed title", "Research", "North",
                "007B", null, "Canada", "https://example.test/morgan" }, submitted.Text);
            Assert.True(submitted.HasTeamName);
            Assert.Equal("Platform", submitted.TeamName);
            Assert.Equal(2, ui.Observations);
            Assert.Equal(["EditProfile", "Set:JobTitle", "SaveProfile"], ui.Actions);
        }
        finally
        {
            Console.WriteLine($"PROFILE-SUBMISSION observations={ui.Observations}; " +
                $"Edit={ui.Actions.Count(action => action == "EditProfile")}; " +
                $"Set={ui.Actions.Count(action => action == "Set:JobTitle")}; " +
                $"Save={ui.Actions.Count(action => action == "SaveProfile")}");
        }
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("Email")]
    [InlineData("WorkspaceChrome")]
    [InlineData("ProfileEditingState")]
    [InlineData("DirectoryNameEditor")]
    [InlineData("Alias")]
    [InlineData("JobTitle")]
    [InlineData("Department")]
    [InlineData("OfficeBuilding")]
    [InlineData("OfficeNumber")]
    [InlineData("OfficeState")]
    [InlineData("OfficeCountry")]
    [InlineData("LinkedInProfileUrl")]
    [InlineData("SaveProfile")]
    public void Explicit_profile_submission_keeps_permanently_missing_required_controls_as_bounded_failures(string missing)
    {
        var ui = new ProfileSubmissionUi { Missing = (_, id) => id == missing };
        ui.BeginAndSetTitle();

        Assert.Throws<TimeoutException>(() => ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation));
        Assert.Equal(4, ui.Observations);
        Assert.False(ui.Accepted);
        Assert.Equal(["EditProfile", "Set:JobTitle"], ui.Actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("DirectoryNameEditor")]
    [InlineData("TeamNameEditor")]
    [InlineData("SaveProfile")]
    public void Explicit_profile_submission_propagates_supported_pattern_refusal_without_retry_or_Save(string refused)
    {
        var failure = new InvalidOperationException("The supported UI Automation pattern refused the request.");
        var ui = new ProfileSubmissionUi { PatternFailure = id => id == refused ? failure : null };
        ui.BeginAndSetTitle();

        var error = Assert.Throws<InvalidOperationException>(() =>
            ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation));
        Assert.Same(failure, error);
        Assert.Equal(1, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle"], ui.Actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Explicit_profile_submission_refuses_changed_owner_after_an_incomplete_observation()
    {
        var ui = new ProfileSubmissionUi
        {
            Missing = (poll, id) => poll == 1 && id == "DirectoryNameEditor",
            Owner = poll => poll == 1 ? "morgan@example.com" : "avery@example.com"
        };
        ui.BeginAndSetTitle();

        var error = Assert.Throws<InvalidOperationException>(() =>
            ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation));
        Assert.Equal("The explicit profile Save owner changed during preparation.", error.Message);
        Assert.Equal(2, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle"], ui.Actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(true)]
    [InlineData(false)]
    public void Explicit_profile_submission_refuses_wrong_expectation_or_not_editing_before_Save(bool wrongExpectation)
    {
        var ui = new ProfileSubmissionUi { Editing = _ => wrongExpectation };
        ui.BeginAndSetTitle();
        var error = Assert.Throws<InvalidOperationException>(() => ProfileSubmission.Save(
            ui.Observe, ui.AwaitPreparation, wrongExpectation ? "avery@example.com" : null));
        Assert.Equal(wrongExpectation
            ? "The explicit profile Save expectation belongs to a different owner."
            : "The explicit profile Save owner is not editing.", error.Message);
        Assert.Equal(1, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle"], ui.Actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("blank-path")]
    [InlineData("disabled-Save")]
    public void Explicit_profile_submission_cannot_accept_blank_path_or_disabled_Save(string failure)
    {
        var ui = new ProfileSubmissionUi
        {
            Workspace = _ => failure == "blank-path" ? " " : @"C:\isolated\profile workspace",
            SaveEnabled = _ => failure != "disabled-Save"
        };
        ui.BeginAndSetTitle();
        Assert.Throws<TimeoutException>(() => ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation));
        Assert.Equal(4, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle"], ui.Actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("missing-path")]
    [InlineData("blank-path")]
    [InlineData("disabled-Save")]
    [InlineData("missing-edit-state")]
    public void Explicit_profile_submission_retains_only_the_complete_preparation_poll(string transition)
    {
        var ui = new ProfileSubmissionUi
        {
            Missing = (poll, id) => poll == 1 && (transition == "missing-path" && id == "WorkspaceChrome" ||
                transition == "missing-edit-state" && id == "ProfileEditingState"),
            Workspace = poll => poll == 1 && transition == "blank-path" ? "" : @"C:\isolated\profile workspace",
            SaveEnabled = poll => poll != 1 || transition != "disabled-Save"
        };
        ui.BeginAndSetTitle();
        var submitted = ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation);
        Assert.Equal(@"C:\isolated\profile workspace", submitted.Workspace);
        Assert.Equal("Changed title", submitted.Text[2]);
        Assert.Equal(2, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle", "SaveProfile"], ui.Actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false, false, "Platform", false, null)]
    [InlineData(true, true, "Platform", false, null)]
    [InlineData(true, false, "", true, null)]
    [InlineData(true, false, "  Platform  ", true, "  Platform  ")]
    public void Explicit_profile_submission_preserves_optional_Team_and_exact_text_semantics(
        bool present, bool offscreen, string teamName, bool expectedPresent, string? expectedName)
    {
        var ui = new ProfileSubmissionUi
        {
            Missing = (_, id) => !present && id == "TeamNameEditor",
            TeamOffscreen = offscreen
        };
        ui.BeginAndSetTitle();
        ui.SetObservedValue("TeamNameEditor", teamName);
        ui.SetObservedValue("Department", "  Research\r\nand systems  ");
        var submitted = ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation);
        Assert.Equal(expectedPresent, submitted.HasTeamName);
        Assert.Equal(expectedName, submitted.TeamName);
        Assert.Equal("  Research\r\nand systems  ", submitted.Text[3]);
        Assert.Equal("007B", submitted.Text[5]);
        Assert.Null(submitted.Text[6]);
        Assert.Equal(1, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle", "SaveProfile"], ui.Actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Explicit_profile_submission_never_retries_an_invocation_refusal_after_accepted_preparation()
    {
        var failure = new InvalidOperationException("The provider refused the single Save invocation.");
        var ui = new ProfileSubmissionUi { InvokeFailure = failure };
        ui.BeginAndSetTitle();
        var error = Assert.Throws<InvalidOperationException>(() =>
            ProfileSubmission.Save(ui.Observe, ui.AwaitPreparation));
        Assert.Same(failure, error);
        Assert.True(ui.Accepted);
        Assert.Equal(1, ui.Observations);
        Assert.Equal(["EditProfile", "Set:JobTitle", "SaveProfile"], ui.Actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Person_identity_waits_for_the_actual_reading_provider_and_reuses_its_successful_observation()
    {
        var observations = 0;
        var email = ControlReadiness.AwaitPersonIdentity(() => ++observations switch
        {
            1 => new(null, null),
            2 => new("alex@example.com", null),
            _ => throw new InvalidOperationException("The successful identity was rediscovered.")
        }, AwaitReady);
        Assert.Equal("alex@example.com", email);
        Assert.Equal(2, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void A_visible_purposeful_starting_view_is_the_only_identity_free_success()
    {
        Assert.Equal("", ControlReadiness.AwaitPersonIdentity(() => new(null, false), AwaitReady));
        Assert.Throws<TimeoutException>(() =>
            ControlReadiness.AwaitPersonIdentity(() => new(null, null), AwaitReady));
        Assert.Throws<TimeoutException>(() =>
            ControlReadiness.AwaitPersonIdentity(() => new(null, true), AwaitReady));
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void Intentional_Person_absence_observes_the_provider_without_waiting_for_a_starting_view(bool? startingViewOffscreen)
    {
        var observations = 0;
        Assert.False(ControlReadiness.HasObservedPersonIdentity(() =>
        {
            observations++;
            return new(null, startingViewOffscreen);
        }, AwaitReady));
        Assert.Equal(1, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Negative_Person_checks_reobserve_and_reject_retained_identity_even_without_a_starting_view()
    {
        var observations = new Queue<ControlReadiness.PersonIdentity>(
            [new(null, null), new("casey@example.com", true), new(null, null)]);
        Assert.False(ControlReadiness.HasObservedPersonIdentity(observations.Dequeue, AwaitReady));
        Assert.True(ControlReadiness.HasObservedPersonIdentity(observations.Dequeue, AwaitReady));
        Assert.False(ControlReadiness.HasObservedPersonIdentity(observations.Dequeue, AwaitReady));
        Assert.Empty(observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Negative_Person_observation_never_converts_provider_failure_to_absence()
    {
        var failure = new InvalidOperationException("The identity provider refused observation.");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
            ControlReadiness.HasObservedPersonIdentity(() => throw failure, AwaitReady)));
        Assert.Throws<TimeoutException>(() => ControlReadiness.HasObservedPersonIdentity(
            () => throw new InvalidOperationException("Missing actual UI control: WorkspaceStartupStatus"), AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Capture_evidence_waits_for_discovery_after_one_expansion_request()
    {
        var expansions = 0;
        var observations = 0;
        var evidence = new object();

        var result = ControlReadiness.AwaitExpandedPattern(
            () => expansions++,
            () => ++observations < 3
                ? throw new InvalidOperationException("Missing actual UI control: HistoricalCaptureEvidence-test")
                : evidence,
            AwaitReady);

        Assert.Same(evidence, result);
        Assert.Equal(1, expansions);
        Assert.Equal(3, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Inherited_section_waits_for_discovery_before_requesting_expansion_once()
    {
        var observations = 0;
        var expansions = 0;
        var section = new Section();

        ControlReadiness.AwaitSectionExpansion(
            () => ++observations == 1
                ? throw new InvalidOperationException("Missing actual UI control: CurrentTeamContext")
                : section,
            current => current.Expanded,
            current => { current.Expanded = true; expansions++; }, AwaitReady);

        Assert.Equal(1, expansions);
        Assert.Equal(3, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Section_expansion_reacquires_replaced_providers_within_one_wait_without_replaying_the_request()
    {
        var observations = 0;
        var expansions = 0;
        var waits = 0;
        var original = new Section();
        ControlReadiness.AwaitSectionExpansion(
            () => ++observations switch
            {
                1 => original,
                2 => throw new InvalidOperationException("Missing actual UI control: CurrentTeamContext"),
                3 => new Section(),
                _ => new Section { Expanded = true }
            },
            section => section.Expanded,
            section => { Assert.Same(original, section); expansions++; },
            condition => { waits++; AwaitReady(condition); });

        Assert.False(original.Expanded);
        Assert.Equal(1, expansions);
        Assert.Equal(4, observations);
        Assert.Equal(1, waits);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void An_expanded_section_needs_no_request_and_does_not_supply_readiness_for_the_next_owner()
    {
        var expansions = 0;
        foreach (var section in new[] { new Section { Expanded = true }, new Section() })
        {
            ControlReadiness.AwaitSectionExpansion(() => section, current => current.Expanded,
                current => { current.Expanded = true; expansions++; }, AwaitReady);
            Assert.True(section.Expanded);
        }
        Assert.Equal(1, expansions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(true)]
    [InlineData(false)]
    public void A_missing_or_never_expanded_section_exhausts_one_bound_without_input_retry(bool missing)
    {
        var expansions = 0;
        var waits = 0;
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitSectionExpansion(
            () => missing
                ? throw new InvalidOperationException("Missing actual UI control: CurrentTeamContext")
                : new Section(),
            section => section.Expanded,
            _ => expansions++,
            condition => { waits++; AwaitReady(condition); }));

        Assert.Equal(missing ? 0 : 1, expansions);
        Assert.Equal(1, waits);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("discovery")]
    [InlineData("state")]
    [InlineData("expansion")]
    public void A_section_provider_refusal_propagates_without_repeating_the_request(string phase)
    {
        var expansions = 0;
        var refusal = new InvalidOperationException("The section provider refused " + phase);
        var observed = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitSectionExpansion(
            () => phase == "discovery" ? throw refusal : new Section(),
            _ => phase == "state" ? throw refusal : false,
            _ => { expansions++; throw refusal; }, AwaitReady));

        Assert.Same(refusal, observed);
        Assert.Equal(phase == "expansion" ? 1 : 0, expansions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Selected_visible_header_is_observed_even_when_the_logical_row_reports_offscreen()
    {
        var header = new Reading("Morgan Example", false);
        var row = new ControlReadiness.SelectedRowHeader<Reading>(true, true, header);
        var observed = ControlReadiness.AwaitSelectedHeader(() => row,
            current => !current.Offscreen && current.Name == "Morgan Example", AwaitReady);
        Assert.Same(header, observed);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void Unselected_offscreen_or_missing_header_still_fails_bounded_row_observation(
        bool selected, bool headerOffscreen, bool headerPresent)
    {
        var row = new ControlReadiness.SelectedRowHeader<Reading>(false, selected,
            headerPresent ? new Reading("Morgan Example", headerOffscreen) : null);
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitSelectedHeader(() => row,
            current => !current.Offscreen, AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Permanently_missing_capture_evidence_fails_without_reexpanding()
    {
        var expansions = 0;
        var observations = 0;
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitExpandedPattern<object>(
            () => expansions++,
            () =>
            {
                observations++;
                throw new InvalidOperationException("Missing actual UI control: HistoricalCaptureEvidence-test");
            }, AwaitReady));
        Assert.Equal(1, expansions);
        Assert.True(observations > 1);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Missing_row_and_rejected_header_geometry_or_click_point_remain_bounded_failures()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitSelectedHeader<Reading>(
            () => null, _ => true, AwaitReady));
        var row = new ControlReadiness.SelectedRowHeader<Reading>(true, true, new Reading("Morgan Example", false));
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitSelectedHeader(
            () => row, _ => false, AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Historical_reading_retains_the_successful_text_observation_without_an_unguarded_second_lookup()
    {
        var observations = 0;
        var text = ControlReadiness.AwaitReading(
            () => ++observations switch
            {
                1 => throw new InvalidOperationException("Missing actual UI control: HistoricalTeamReading"),
                2 => "Original direct - preserved frozen writing",
                _ => throw new InvalidOperationException("Missing actual UI control: HistoricalTeamReading")
            }, "Original direct", AwaitReady);
        Assert.Equal("Original direct - preserved frozen writing", text);
        Assert.DoesNotContain("Later writing", text);
        Assert.Equal(2, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Capture_expansion_failure_propagates_before_any_evidence_read()
    {
        var reads = 0;
        var failure = new InvalidOperationException("The disclosure provider refused expansion.");
        var observed = Assert.Throws<InvalidOperationException>(() =>
            ControlReadiness.AwaitExpandedPattern(
                () => throw failure, () => { reads++; return new object(); }, AwaitReady));

        Assert.Same(failure, observed);
        Assert.Equal(0, reads);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Wrong_or_permanently_missing_Historical_reading_still_fails_the_existing_bounded_observation()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitReading(
            () => throw new InvalidOperationException("Missing actual UI control: HistoricalTeamReading"),
            "Original direct", AwaitReady));
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitReading(
            () => "Later writing", "Original direct", AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Failed_Team_designation_observes_feedback_and_exact_secondary_kind_within_one_wait()
    {
        var feedbackReads = 0;
        var kindReads = 0;
        var kind = ControlReadiness.AwaitFailedTeamDesignation(
            () => ++feedbackReads == 1 ? "Saving preference" : "Preference was NOT saved",
            () => ++kindReads switch
            {
                1 => throw new InvalidOperationException("Missing actual UI control: TeamNoteKind"),
                2 => "Other Team note",
                _ => throw new InvalidOperationException("No unguarded second kind lookup is allowed")
            }, AwaitReady);

        Assert.Equal("Other Team note", kind);
        Assert.Equal(3, feedbackReads);
        Assert.Equal(2, kindReads);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("missing-kind")]
    [InlineData("wrong-kind")]
    [InlineData("wrong-feedback")]
    public void Failed_Team_designation_keeps_missing_or_wrong_controls_as_bounded_failures(string failure)
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitFailedTeamDesignation(
            () => failure == "wrong-feedback" ? "Preference saved" : "Preference was NOT saved",
            () => failure == "missing-kind"
                ? throw new InvalidOperationException("Missing actual UI control: TeamNoteKind")
                : failure == "wrong-kind" ? "Ongoing Team note" : "Other Team note", AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Search_result_discovery_waits_for_the_queried_note_instead_of_missing_or_stale_profile_rows()
    {
        var observations = 0;
        var published = new Reading("Current Person note", false);
        var result = ControlReadiness.AwaitControl<Reading>(
            () => ++observations switch
            {
                1 => null!,
                2 => new Reading("Current Profile:", false),
                _ => published
            },
            row => row is not null && row.Name.Contains("Current") && row.Name.Contains("Person note"), AwaitReady);

        Assert.Same(published, result);
        Assert.Equal(3, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Permanently_missing_search_result_fails_the_existing_bounded_observation()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitControl<Reading>(
            () => null!, row => row is not null && row.Name.Contains("Current") &&
                row.Name.Contains("Person note"), AwaitReady));
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("", false, "")]
    [InlineData("", true, "open")]
    [InlineData("orchid", true, "clear,open")]
    public void Browsing_preparation_waits_for_query_discovery_without_repeating_clear_or_open(
        string query, bool needsOverlay, string expectedActions)
    {
        var queryReads = 0;
        var treeReads = 0;
        var actions = new List<string>();

        ControlReadiness.PreparePeopleBrowsing(
            () => ++queryReads == 1
                ? throw new InvalidOperationException("Missing actual UI control: SearchQuery")
                : query,
            () => actions.Add("clear"),
            () => needsOverlay,
            () => actions.Add("open"),
            () => ++treeReads > 1, AwaitReady);

        Assert.Equal(2, queryReads);
        Assert.Equal(expectedActions, string.Join(",", actions));
        Assert.Equal(2, treeReads);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Permanently_missing_query_fails_bounded_preparation_before_any_clear_or_open()
    {
        var actions = 0;
        Assert.Throws<TimeoutException>(() => ControlReadiness.PreparePeopleBrowsing(
            () => throw new InvalidOperationException("Missing actual UI control: SearchQuery"),
            () => actions++,
            () => { actions++; return true; },
            () => actions++,
            () => { actions++; return true; }, AwaitReady));
        Assert.Equal(0, actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Accepted_search_reobserves_layout_with_browsing_readiness_in_the_same_bounded_wait(
        bool initialCompact, bool settledCompact)
    {
        var layoutReads = 0;
        var observedModes = new List<bool>();

        ControlReadiness.AwaitSearchBrowsing(
            () => ++layoutReads == 1 ? initialCompact : settledCompact,
            compact =>
            {
                observedModes.Add(compact);
                return compact == settledCompact;
            }, AwaitReady);

        Assert.Equal(2, layoutReads);
        Assert.Equal([initialCompact, settledCompact], observedModes);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(true)]
    [InlineData(false)]
    public void Team_name_reading_waits_for_post_cancel_resize_discovery_without_repeating_an_action(bool initiallyMissing)
    {
        var observations = 0;
        var pending = new Reading("Previous label", true);
        var displayed = new Reading("Platform", false);
        var observed = ControlReadiness.AwaitControl(
            () => ++observations == 1
                ? initiallyMissing ? throw new InvalidOperationException("Missing actual UI control: TeamNameSegment") : pending
                : displayed,
            control => !control.Offscreen && control.Name == "Platform", AwaitReady);

        Assert.Same(displayed, observed);
        Assert.Equal(2, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Missing_or_wrong_Team_name_reading_still_fails_the_same_bounded_observation()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitControl<Reading>(
            () => throw new InvalidOperationException("Missing actual UI control: TeamNameSegment"),
            _ => true, AwaitReady));
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitControl(
            () => new Reading("Wrong owner label", false), control => control.Name == "Platform", AwaitReady));
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Fully_visible_reading_needs_no_scroll_action_but_a_scrollable_axis_is_requested_once(bool scrollable, int expected)
    {
        var actions = 0;
        ControlReadiness.ScrollToTopIfScrollable(() => scrollable, () => actions++);
        Assert.Equal(expected, actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void A_scrollable_provider_failure_propagates_without_repeating_the_action()
    {
        var actions = 0;
        var original = new InvalidOperationException("Could not open the process token");
        var observed = Assert.Throws<InvalidOperationException>(() =>
            ControlReadiness.ScrollToTopIfScrollable(() => true, () => { actions++; throw original; }));
        Assert.Same(original, observed);
        Assert.Equal(1, actions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(true, 100, 100)]
    [InlineData(false, 0, 100)]
    [InlineData(false, 100, 0)]
    public void Viewport_preparation_is_read_only_until_a_visible_positive_provider_is_available(bool offscreen, double width, double height)
    {
        var lookups = 0;
        var patterns = 0;
        var actions = 0;
        Action action = () => actions++;
        var ready = ControlReadiness.AwaitPattern(
            () => ++lookups switch
            {
                1 => throw MissingControl(),
                2 => new Viewport(offscreen, width, height),
                _ => new Viewport(false, 100, 100)
            },
            viewport => !viewport.Offscreen && viewport.Width > 0 && viewport.Height > 0,
            _ => { patterns++; return action; }, AwaitReady);

        Assert.Equal(3, lookups);
        Assert.Equal(1, patterns);
        Assert.Equal(0, actions);
        ready();
        Assert.Equal(1, actions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Enabled_control_supplies_its_pattern_without_an_unguarded_second_lookup()
    {
        var lookups = 0;
        var pattern = new object();
        var control = new Control(true, pattern);

        var ready = ControlReadiness.AwaitPattern(
            () => ++lookups == 1 ? control : throw MissingControl(),
            candidate => candidate.Enabled, candidate => candidate.Pattern, AwaitReady);

        Assert.Same(pattern, ready);
        Assert.Equal(1, lookups);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Missing_disabled_and_temporarily_unavailable_patterns_share_the_bounded_preparation_wait()
    {
        var lookups = 0;
        var patternReads = 0;
        var pattern = new object();

        var ready = ControlReadiness.AwaitPattern(
            () => ++lookups switch
            {
                1 => throw MissingControl(),
                2 => new Control(false, pattern),
                _ => new Control(true, pattern)
            },
            candidate => candidate.Enabled,
            candidate => ++patternReads == 1 ? null : candidate.Pattern,
            AwaitReady);

        Assert.Same(pattern, ready);
        Assert.Equal(4, lookups);
        Assert.Equal(2, patternReads);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Team_name_viewport_discovery_retains_the_ready_provider_and_scrolls_once_after_a_missing_transition()
    {
        var observations = 0;
        var actions = 0;
        var topReads = 0;
        Control? viewport = null;
        var current = new Control(true, (Action)(() => actions++));
        var scroll = ControlReadiness.AwaitPattern(
            () => viewport = ++observations switch
            {
                1 => throw new InvalidOperationException("Missing actual UI control: ProfileScroll"),
                2 => new Control(false, new object()),
                _ => current
            },
            control => control.Enabled,
            control =>
            {
                if (actions == 0) ControlReadiness.ScrollToTopIfScrollable(() => true, () => actions++);
                return ++topReads == 1 ? null : control.Pattern as Action;
            }, AwaitReady);
        Assert.Same(current, viewport);
        Assert.Equal(1, actions);
        Assert.Equal(4, observations);
        Assert.Same(current.Pattern, scroll);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void A_permanently_unavailable_pattern_fails_the_existing_bounded_preparation()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitPattern<Control, object>(
            () => new Control(true, new object()), candidate => candidate.Enabled, _ => null, AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Collapsed_secondary_context_waits_for_post_resize_discovery_without_changing_expansion()
    {
        var observations = new List<string>();
        ControlReadiness.AssertCollapsed(["CurrentTeamContext", "HistoryAccess"], section =>
        {
            observations.Add(section);
            if (observations.Count == 1)
                throw new InvalidOperationException("Missing actual UI control: CurrentTeamContext");
            return true;
        }, AwaitReady);

        Assert.Equal(["CurrentTeamContext", "CurrentTeamContext", "HistoryAccess"], observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Expanded_secondary_context_fails_without_waiting_for_or_repairing_later_collapse()
    {
        var observations = 0;
        var error = Assert.Throws<InvalidOperationException>(() =>
            ControlReadiness.AssertCollapsed(["CurrentTeamContext"], _ => ++observations > 1, AwaitReady));

        Assert.Contains("CurrentTeamContext must not precede everyday Person writing", error.Message);
        Assert.Equal(1, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Maximized_window_needs_no_maximize_request()
    {
        var observations = 0;
        var requests = 0;
        var pattern = new object();

        ControlReadiness.AwaitMaximizedWindow<object>(
            () =>
            {
                observations++;
                return new(pattern, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: true, NativeMaximized: true);
            },
            _ => requests++, AwaitReady);

        Assert.Equal(1, observations);
        Assert.Equal(0, requests);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("missing-pattern")]
    [InlineData("not-ready")]
    [InlineData("cannot-maximize")]
    [InlineData("modal")]
    public void Window_maximize_waits_for_readiness_before_requesting_once_and_verifying_both_states(string unreadyState)
    {
        var observations = 0;
        var requests = 0;
        var waits = 0;
        var pattern = new object();

        ControlReadiness.AwaitMaximizedWindow<object>(
            () => ++observations switch
            {
                1 => unreadyState == "missing-pattern"
                    ? null
                    : new(pattern,
                        ReadyForUserInteraction: unreadyState != "not-ready",
                        CanMaximize: unreadyState != "cannot-maximize",
                        IsModal: unreadyState == "modal",
                        VisualStateMaximized: false, NativeMaximized: false),
                2 => new(pattern, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: false, NativeMaximized: false),
                3 => new(pattern, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: true, NativeMaximized: false),
                _ => new(pattern, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: true, NativeMaximized: true)
            },
            requested =>
            {
                Assert.Same(pattern, requested);
                requests++;
            },
            condition => { waits++; AwaitReady(condition); });

        Assert.Equal(1, requests);
        Assert.Equal(1, waits);
        Assert.Equal(4, observations);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Synchronous_window_maximize_completes_on_its_immediate_post_request_verification()
    {
        var observations = 0;
        var requests = 0;
        var polls = 0;
        var pattern = new object();

        ControlReadiness.AwaitMaximizedWindow<object>(
            () =>
            {
                observations++;
                return new(pattern, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: requests > 0, NativeMaximized: requests > 0);
            },
            _ => requests++,
            condition =>
            {
                polls++;
                Assert.True(condition());
            });

        Assert.Equal(2, observations);
        Assert.Equal(1, requests);
        Assert.Equal(1, polls);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Window_maximize_does_not_repeat_the_request_after_post_request_unavailability()
    {
        var observations = 0;
        var requests = 0;
        var original = new object();
        var replacement = new object();

        ControlReadiness.AwaitMaximizedWindow<object>(
            () => ++observations switch
            {
                1 => new(original, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: false, NativeMaximized: false),
                2 => null,
                3 => new(replacement, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: false, NativeMaximized: true),
                _ => new(replacement, ReadyForUserInteraction: true, CanMaximize: true, IsModal: false,
                    VisualStateMaximized: true, NativeMaximized: true)
            },
            requested =>
            {
                Assert.Same(original, requested);
                requests++;
            }, AwaitReady);

        Assert.Equal(1, requests);
        Assert.Equal(4, observations);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("missing-pattern", 0)]
    [InlineData("not-ready", 0)]
    [InlineData("cannot-maximize", 0)]
    [InlineData("modal", 0)]
    [InlineData("stays-normal", 1)]
    [InlineData("visual-only", 1)]
    [InlineData("native-only", 1)]
    public void Unready_or_unmaximized_window_exhausts_one_bound_without_repeating_maximize(
        string failure, int expectedRequests)
    {
        var requests = 0;
        var waits = 0;
        var pattern = new object();

        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitMaximizedWindow<object>(
            () => failure switch
            {
                "missing-pattern" => null,
                "not-ready" => new(pattern, false, true, false, false, false),
                "cannot-maximize" => new(pattern, true, false, false, false, false),
                "modal" => new(pattern, true, true, true, false, false),
                "visual-only" => new(pattern, true, true, false, requests > 0, false),
                "native-only" => new(pattern, true, true, false, false, requests > 0),
                _ => new(pattern, true, true, false, false, false)
            },
            _ => requests++,
            condition => { waits++; AwaitReady(condition); }));

        Assert.Equal(expectedRequests, requests);
        Assert.Equal(1, waits);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("observe")]
    [InlineData("maximize")]
    public void Window_maximize_provider_refusal_propagates_without_retry(string phase)
    {
        var requests = 0;
        var pattern = new object();
        var refusal = new InvalidOperationException("The window provider refused " + phase);

        var observed = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitMaximizedWindow<object>(
            () => phase == "observe"
                ? throw refusal
                : new(pattern, true, true, false, false, false),
            _ =>
            {
                requests++;
                if (phase == "maximize") throw refusal;
            }, AwaitReady));

        Assert.Same(refusal, observed);
        Assert.Equal(phase == "maximize" ? 1 : 0, requests);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Permanently_missing_secondary_context_still_fails_the_existing_bounded_wait()
    {
        Assert.Throws<TimeoutException>(() => ControlReadiness.AssertCollapsed(["CurrentTeamContext"],
            _ => throw new InvalidOperationException("Missing actual UI control: CurrentTeamContext"), AwaitReady));
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Scale_opening_waits_for_steady_loading_gate_expands_details_once_and_verifies_pending_diagnostics()
    {
        var location = Path.GetFullPath(Path.Combine("fixtures", "scale-workspace"));
        var poll = 0;
        var expansions = 0;
        ControlReadiness.AwaitPendingScaleOpening(
            () => ++poll switch
            {
                1 => new("Ready", "Ready", false, null, null, false, false, false, false, null, true),
                2 => new("Ready", "Opening Workspace...", true, location, "Checking location and format", true, true, false, false, null, true),
                3 => new("Opening Workspace...", "Opening Workspace...", true, location, "Reading and validating saved data", true, true, false, false, null, false),
                _ => new("Opening Workspace...", "Opening Workspace...", true, location, "Reading and validating saved data", true, true, true, true,
                    $"Workspace: {location}\nOutcome: Opening\nCurrent step: Reading and validating saved data", false)
            },
            () => expansions++,
            location,
            AwaitReady);

        Assert.Equal(4, poll);
        Assert.Equal(1, expansions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("Opening Workspace...", "Ready", false)]
    [InlineData("Ready", "Ready", true)]
    public void Scale_opening_fails_fast_if_opening_completes_before_details_respond(
        string afterExpansionBefore, string afterExpansionAfter, bool finishOnNextPoll)
    {
        var location = Path.GetFullPath(Path.Combine("fixtures", "scale-workspace"));
        var poll = 0;
        var expansions = 0;
        var error = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitPendingScaleOpening(
            () => ++poll switch
            {
                1 => new("Opening Workspace...", "Opening Workspace...", true, location, "Reading and validating saved data", true, true, false, false, null, false),
                _ => new(afterExpansionBefore, afterExpansionAfter, false, null, null, false, false, false, false, null, finishOnNextPoll)
            },
            () => expansions++,
            location,
            AwaitReady));

        Assert.Contains("Opening details were not responsive while the real scale open was pending.", error.Message);
        Assert.Equal(1, expansions);
        Assert.Equal(2, poll);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Scale_opening_rejects_available_explorer_or_settings_controls_during_steady_opening()
    {
        var location = Path.GetFullPath(Path.Combine("fixtures", "scale-workspace"));
        var expansions = 0;
        var error = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitPendingScaleOpening(
            () => new("Opening Workspace...", "Opening Workspace...", true, location, "Reading and validating saved data", true, true, false, false, null, true),
            () => expansions++,
            location,
            AwaitReady));

        Assert.Contains("Explorer or Settings controls remained available", error.Message);
        Assert.Equal(0, expansions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Scale_opening_rejects_pre_expanded_details_before_native_expansion()
    {
        var location = Path.GetFullPath(Path.Combine("fixtures", "scale-workspace"));
        var expansions = 0;
        var error = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitPendingScaleOpening(
            () => new("Opening Workspace...", "Opening Workspace...", true, location, "Reading and validating saved data", true, true, true, true,
                $"Workspace: {location}\nOutcome: Opening", false),
            () => expansions++,
            location,
            AwaitReady));

        Assert.Contains("Opening details must start collapsed", error.Message);
        Assert.Equal(0, expansions);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Scale_opening_does_not_expand_or_pass_when_location_or_step_is_not_visible(
        bool locationVisible, bool stepVisible)
    {
        var location = Path.GetFullPath(Path.Combine("fixtures", "scale-workspace"));
        var expansions = 0;
        Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitPendingScaleOpening(
            () => new("Opening Workspace...", "Opening Workspace...", true,
                locationVisible ? location : null,
                stepVisible ? "Reading and validating saved data" : null,
                true, true, false, false, null, false),
            () => expansions++,
            location,
            AwaitReady));

        Assert.Equal(0, expansions);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Application_window_discovery_scans_all_top_level_windows_past_auxiliary_windows()
    {
        var auxiliary = new WindowCandidate("auxiliary", []);
        var main = new WindowCandidate("main", ["OpenSettings"]);
        var fallbackCalls = 0;

        var discovered = ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            _ => { },
            () => [auxiliary, main],
            _ => { fallbackCalls++; return null; },
            (window, id) => window.Controls.Contains(id),
            _ => false,
            AwaitReady);

        Assert.Same(main, discovered);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Application_window_discovery_tolerates_transient_candidate_error_and_checks_remaining_windows_in_same_poll()
    {
        var vanishing = new WindowCandidate("vanishing", [], ThrowTransient: true);
        var main = new WindowCandidate("main", ["OpenSettings"]);
        var polls = 0;

        var discovered = ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            poll => polls = poll,
            () => [vanishing, main],
            _ => null,
            (window, id) => window.ThrowTransient
                ? throw new TransientCandidateException("Window vanished.")
                : window.Controls.Contains(id),
            error => error is TransientCandidateException,
            AwaitReady);

        Assert.Same(main, discovered);
        Assert.Equal(1, polls);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Application_window_discovery_falls_back_to_main_window_handle_when_top_level_enumeration_omits_it()
    {
        var auxiliary = new WindowCandidate("auxiliary", []);
        var main = new WindowCandidate("main-handle", ["OpenSettings"]);
        var poll = 0;
        var fallbackCalls = 0;

        var discovered = ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            current => poll = current,
            () => poll == 1
                ? throw new TransientCandidateException("Desktop tree busy.")
                : [auxiliary],
            candidates =>
            {
                fallbackCalls++;
                return poll == 1 ? null : main;
            },
            (window, id) => window.Controls.Contains(id),
            error => error is TransientCandidateException,
            AwaitReady);

        Assert.Same(main, discovered);
        Assert.Equal(2, poll);
        Assert.Equal(2, fallbackCalls);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Application_window_discovery_honors_allowOpening_and_propagates_non_transient_or_exit_errors()
    {
        var opening = new WindowCandidate("opening", ["WorkspaceOpening"]);

        var matched = ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            _ => { },
            () => [opening],
            _ => null,
            (window, id) => window.Controls.Contains(id),
            _ => false,
            AwaitReady,
            allowOpening: true);
        Assert.Same(opening, matched);

        ControlReadiness.WindowDiscoverySummary? captured = null;
        var timeout = Assert.Throws<TimeoutException>(() => ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            _ => { },
            () => [opening],
            _ => new WindowCandidate("fallback-no-controls", []),
            (window, id) => window.Controls.Contains(id),
            _ => false,
            AwaitReady,
            allowOpening: false,
            onTimeout: (summary, inner) =>
            {
                captured = summary;
                return new TimeoutException("Discovery timed out with summary.", inner);
            }));
        Assert.Equal("Discovery timed out with summary.", timeout.Message);
        Assert.NotNull(timeout.InnerException);
        Assert.NotNull(captured);
        Assert.Equal(4, captured!.Polls);
        Assert.True(captured.EverSawCandidateWindow);
        Assert.Equal(2, captured.MaxCandidateCount);
        Assert.Equal(2, captured.LastCandidateCount);
        Assert.Equal(0, captured.TransientCandidateErrors);
        Assert.Equal(4, captured.FallbackCandidatesTried);

        var exitPolls = 0;
        var exited = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            poll =>
            {
                exitPolls = poll;
                if (poll == 2) throw new InvalidOperationException("App exited with -1.");
            },
            () => Array.Empty<WindowCandidate>(),
            _ => null,
            (_, _) => false,
            _ => false,
            AwaitReady));
        Assert.Equal(2, exitPolls);
        Assert.Contains("App exited with -1.", exited.Message);

        var providerFault = new InvalidOperationException("Non-transient UIA refusal.");
        var observedFault = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitApplicationWindow<WindowCandidate>(
            _ => { },
            () => [new WindowCandidate("broken", [])],
            _ => null,
            (_, _) => throw providerFault,
            error => error is TransientCandidateException,
            AwaitReady));
        Assert.Same(providerFault, observedFault);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Enabled_invoke_waits_through_disabled_control_and_recovers_from_transient_disabled_race()
    {
        var polls = 0;
        var invokeAttempts = 0;
        var completedInvokes = 0;
        var pattern = new object();

        ControlReadiness.AwaitAndInvokeEnabled(
            () => new Control(Enabled: ++polls >= 2, Pattern: pattern),
            control => control.Enabled,
            control => control.Pattern,
            _ =>
            {
                invokeAttempts++;
                if (invokeAttempts == 1) throw new TransientCandidateException("Periodic sync disabled SyncNow before invoke.");
                completedInvokes++;
            },
            error => error is TransientCandidateException,
            AwaitReady);

        Assert.Equal(3, polls);
        Assert.Equal(2, invokeAttempts);
        Assert.Equal(1, completedInvokes);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Enabled_invoke_propagates_non_race_failure_without_retry()
    {
        var invokeAttempts = 0;
        var refusal = new InvalidOperationException("Non-race provider failure.");

        var observed = Assert.Throws<InvalidOperationException>(() => ControlReadiness.AwaitAndInvokeEnabled(
            () => new Control(Enabled: true, Pattern: new object()),
            control => control.Enabled,
            control => control.Pattern,
            _ =>
            {
                invokeAttempts++;
                throw refusal;
            },
            error => error is TransientCandidateException,
            AwaitReady));

        Assert.Same(refusal, observed);
        Assert.Equal(1, invokeAttempts);
    }

    private sealed class TransientCandidateException(string message) : Exception(message);

    private sealed record WindowCandidate(string Name, IReadOnlyList<string> Controls, bool ThrowTransient = false);

    private static InvalidOperationException MissingControl() => new("Missing actual UI control: CheckForUpdates");

    private static void AwaitReady(Func<bool> condition)
    {
        for (var poll = 0; poll < 4; poll++)
        {
            try { if (condition()) return; }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Missing actual UI control:", StringComparison.Ordinal)) { }
        }
        throw new TimeoutException("The scripted UI provider did not supply an enabled control and pattern.");
    }

    private sealed record Control(bool Enabled, object Pattern);
    private sealed class Section
    {
        internal bool Expanded { get; set; }
    }
    private sealed record Viewport(bool Offscreen, double Width, double Height);
    private sealed record Reading(string Name, bool Offscreen);

    private sealed class ProfileSubmissionUi
    {
        internal int Observations { get; private set; }
        internal List<string> Actions { get; } = [];
        internal Func<int, string, bool> Missing { get; set; } = (_, _) => false;
        internal Func<int, string> Owner { get; set; } = _ => "morgan@example.com";
        internal Func<int, string> Workspace { get; set; } = _ => @"C:\isolated\profile workspace";
        internal Func<int, bool> Editing { get; set; } = _ => true;
        internal Func<int, bool> SaveEnabled { get; set; } = _ => true;
        internal Func<string, Exception?> PatternFailure { get; set; } = _ => null;
        internal Exception? InvokeFailure { get; set; }
        internal bool TeamOffscreen { get; set; }
        internal bool Accepted { get; private set; }
        private readonly Dictionary<string, string> values = new(StringComparer.Ordinal)
        {
            ["DirectoryNameEditor"] = "Morgan Example", ["Alias"] = "morgan", ["JobTitle"] = "Original title",
            ["Department"] = "Research", ["OfficeBuilding"] = "North", ["OfficeNumber"] = "007B",
            ["OfficeState"] = "", ["OfficeCountry"] = "Canada", ["LinkedInProfileUrl"] = "https://example.test/morgan",
            ["TeamNameEditor"] = "Platform"
        };

        internal void BeginAndSetTitle()
        {
            var edit = ControlReadiness.AwaitPattern(() => new Control(true, (Action)(() => Actions.Add("EditProfile"))),
                control => control.Enabled, control => (Action)control.Pattern, AwaitReady);
            edit();
            var set = ControlReadiness.AwaitPattern(() => new Control(true, (Action)(() =>
            {
                Actions.Add("Set:JobTitle");
                values["JobTitle"] = "Changed title";
            })), control => control.Enabled, control => (Action)control.Pattern, AwaitReady);
            set();
        }

        internal ProfileSubmission.Controls Observe()
        {
            RequirePreparation();
            var poll = ++Observations;
            return new(id =>
            {
                RequirePreparation();
                if (Missing(poll, id)) return null;
                return new(id == "Email" ? Owner(poll) : "",
                    id == "WorkspaceChrome" ? Workspace(poll) : "", id != "SaveProfile" || SaveEnabled(poll),
                    id == "ProfileEditingState" ? !Editing(poll) : id == "TeamNameEditor" && TeamOffscreen,
                    () =>
                    {
                        RequirePreparation();
                        if (PatternFailure(id) is { } error) throw error;
                        return values[id];
                    },
                    () =>
                    {
                        RequirePreparation();
                        if (PatternFailure(id) is { } error) throw error;
                        return () =>
                        {
                            Actions.Add(id);
                            if (InvokeFailure is not null) throw InvokeFailure;
                        };
                    });
            });
        }

        internal void SetObservedValue(string id, string value) => values[id] = value;

        internal void AwaitPreparation(Func<bool> condition)
        {
            if (Accepted) throw new InvalidOperationException("No extra wait is allowed after accepted preparation.");
            AwaitReady(condition);
            Accepted = true;
            values["JobTitle"] = "A later provider value must not replace the retained submission.";
        }

        private void RequirePreparation()
        {
            if (Accepted || Actions.Contains("SaveProfile"))
                throw new InvalidOperationException("No observation is allowed after accepted preparation.");
        }
    }
}
