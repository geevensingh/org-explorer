using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class LocalWorkObservationTests
{
    [Fact]
    public void Held_profile_navigation_keeps_slow_raw_time_diagnostic_without_inventing_a_per_case_budget()
    {
        var held = new LocalWorkObservation.ProfileSaveHold("avery@example.com", "Saving complete profile\u2026", true);
        var result = LocalWorkObservation.HeldProfileNavigationEvidence([154.1758], held, held, held.OwnerEmail, true, true, true);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result);
        Assert.Equal(154.1758, json.GetProperty("samplesMs")[0].GetDouble());
        Assert.Equal("diagnostic", json.GetProperty("timingUse").GetString());
        Assert.False(json.TryGetProperty("budgetMs", out _));
        Assert.False(json.TryGetProperty("p95Ms", out _));
    }

    [Theory]
    [InlineData(false, true, true, true, true)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, true, true, false)]
    public void Held_profile_navigation_rejects_released_writers_wrong_destinations_and_incomplete_storage_transitions(
        bool heldBefore, bool heldAfter, bool exactDestinationReady, bool originalStateDuringHold, bool committedStateAfterRelease)
    {
        var before = new LocalWorkObservation.ProfileSaveHold("avery@example.com", "Saving complete profile\u2026", heldBefore);
        var after = before with { WriterHeld = heldAfter };
        Assert.Throws<InvalidOperationException>(() =>
            LocalWorkObservation.HeldProfileNavigationEvidence([10], before, after, before.OwnerEmail,
                exactDestinationReady, originalStateDuringHold, committedStateAfterRelease));
    }

    [Fact]
    public void Held_profile_navigation_rejects_a_different_save_owner()
    {
        var held = new LocalWorkObservation.ProfileSaveHold("avery@example.com", "Saving complete profile\u2026", true);
        Assert.Throws<InvalidOperationException>(() => LocalWorkObservation.HeldProfileNavigationEvidence(
            [10], held, held with { OwnerEmail = "morgan@example.com" }, held.OwnerEmail, true, true, true));
    }

    [Fact]
    public void Held_profile_navigation_uses_real_storage_transition_not_mutable_UI_feedback_as_save_identity()
    {
        var before = new LocalWorkObservation.ProfileSaveHold("avery@example.com", "Ready", true);
        var after = before with { Activity = "Saving locally - changes are not yet confirmed saved." };
        var result = LocalWorkObservation.HeldProfileNavigationEvidence(
            [154.1758], before, after, before.OwnerEmail, true, true, true);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result);
        Assert.True(json.GetProperty("originalStateDuringHold").GetBoolean());
        Assert.True(json.GetProperty("committedStateAfterRelease").GetBoolean());
    }

    [Fact]
    public void One_fresh_snapshot_serves_each_poll_without_reusing_another_owners_feedback()
    {
        IReadOnlyList<LocalWorkObservation.Control> controls =
            [new("Email", "first@example.com"), new("PersonNotesSurface"), new("TeamNotesSurface")];
        var queries = 0;
        bool Poll() => LocalWorkObservation.Observe(() => "Ready", () => "", () => { queries++; return controls; });
        Assert.True(Poll());
        Assert.Equal(1, queries);
        controls = [new("Email", "second@example.com"),
            new("PersonNotesSurface", Feedback: "Pending private note edits"), new("TeamNotesSurface")];
        Assert.False(Poll());
        Assert.Equal(2, queries);
        controls = [new("Email", "first@example.com"), new("PersonNotesSurface"),
            new("TeamNotesSurface", Feedback: "Pending Team writing")];
        Assert.False(Poll());
        Assert.Equal(3, queries);
    }

    [Theory]
    [InlineData("Saving locally", "Pending private edits", "activity", false)]
    [InlineData("Local save stalled after 3 seconds", "NOT confirmed saved", "activity", false)]
    [InlineData("Failed", "NOT saved", "activity", false)]
    [InlineData("Indeterminate", "Unknown outcome", "activity", false)]
    [InlineData("Ready", "Pending private edits", "activity,status", false)]
    [InlineData("Ready", "Saved locally.", "activity,status,Email,PersonNotesSurface,TeamNotesSurface", true)]
    public void Original_root_guards_short_circuit_before_optional_identity_or_note_discovery(
        string activity, string status, string expectedReads, bool expectedIdle)
    {
        var reads = new List<string>();
        Assert.Equal(expectedIdle, LocalWorkObservation.IsIdle(
            () => { reads.Add("activity"); return activity; },
            () => { reads.Add("status"); return status; },
            id => { reads.Add(id); return new(id, "owner@example.com"); }));
        Assert.Equal(expectedReads, string.Join(",", reads));
    }

    [Fact]
    public void Absent_identity_requires_the_actual_visible_start_view_but_empty_identity_keeps_original_optional_notes()
    {
        Assert.True(LocalWorkObservation.IsIdle(() => "Ready", () => "", id =>
            id == "WorkspaceStart" ? new(id) : null));
        var hidden = Assert.Throws<InvalidOperationException>(() => LocalWorkObservation.IsIdle(
            () => "Ready", () => "", id => id == "WorkspaceStart" ? new(id, Offscreen: true) : null));
        Assert.Equal("Startup has neither a Person identity nor a purposeful starting view.", hidden.Message);
        var missing = Assert.Throws<InvalidOperationException>(() =>
            LocalWorkObservation.IsIdle(() => "Ready", () => "", _ => null));
        Assert.Equal("Missing actual UI control: WorkspaceStart", missing.Message);
        Assert.True(LocalWorkObservation.IsIdle(() => "Ready", () => "", id =>
            id == "Email" ? new(id) : throw new InvalidOperationException("Must not query notes or startup.")));
    }

    [Fact]
    public void Settled_failed_manual_selection_with_actual_unavailable_notice_and_recovery_actions_can_close()
    {
        var snapshots = 0;
        Assert.True(LocalWorkObservation.Observe(() => "Ready",
            () => "Workspace could not be opened: Readable-file Workspaces are no longer supported.",
            () => { snapshots++; return RecoveryControls(); }));
        Assert.Equal(1, snapshots);
    }

    [Fact]
    public void Settled_Settings_opening_recovery_panel_can_close_without_duplicating_the_top_notice()
    {
        var snapshots = 0;
        Assert.True(LocalWorkObservation.Observe(() => "Ready",
            () => "Workspace could not be opened: missing store.",
            () => { snapshots++; return SettingsOpeningRecoveryControls(); }));
        Assert.Equal(1, snapshots);
    }

    [Theory]
    [InlineData("Ready", "Locally saved and published.", "Workspace save status: All local changes saved", true)]
    [InlineData("Saving locally", "Locally saved and published.", "Workspace save status: All local changes saved", false)]
    [InlineData("Ready", "Pending private edits", "Workspace save status: All local changes saved", false)]
    [InlineData("Ready", "Locally saved and published.", "Workspace save status: Saving locally", false)]
    [InlineData("Ready", "Locally saved and published.", "Workspace save status: Warning - local save failed", false)]
    [InlineData("Ready", "Locally saved and published.", "Workspace save status: Unsubmitted edits waiting to be saved", false)]
    public void Normal_Settings_requires_current_root_readiness_and_explicit_saved_local_chrome(
        string activity, string status, string saved, bool expected)
    {
        Assert.Equal(expected, LocalWorkObservation.Observe(() => activity, () => status, () =>
            [new("SettingsTitle", "Settings"), new("WorkspaceSaveStatus", saved)]));
    }

    [Theory]
    [InlineData("SettingsTitle")]
    [InlineData("WorkspaceSaveStatus")]
    public void Normal_Settings_requires_both_visible_observations(string hidden)
    {
        bool Observe() => LocalWorkObservation.Observe(() => "Ready", () => "Locally saved and published.", () =>
        [
            new("WorkspaceStart", Offscreen: true),
            new("SettingsTitle", "Settings", Offscreen: hidden == "SettingsTitle"),
            new("WorkspaceSaveStatus", "Workspace save status: All local changes saved", Offscreen: hidden == "WorkspaceSaveStatus")
        ]);
        if (hidden == "SettingsTitle")
            Assert.Throws<InvalidOperationException>(() => Observe());
        else
            Assert.False(Observe());
    }

    [Fact]
    public void Normal_Settings_does_not_invent_a_missing_saved_observation_or_bypass_selected_pending_notes()
    {
        Assert.Equal("Missing actual UI control: WorkspaceSaveStatus", Assert.Throws<InvalidOperationException>(() =>
            LocalWorkObservation.Observe(() => "Ready", () => "", () => [new("SettingsTitle", "Settings")])).Message);
        Assert.False(LocalWorkObservation.Observe(() => "Ready", () => "", () =>
        [
            new("SettingsTitle", "Settings"), new("WorkspaceSaveStatus", "Workspace save status: All local changes saved"),
            new("Email", "avery@example.com"), new("PersonNotesSurface", Feedback: "Pending private writing"),
            new("TeamNotesSurface")
        ]));
    }

    [Theory]
    [InlineData("SettingsTitle", "missing")]
    [InlineData("SettingsTitle", "offscreen")]
    [InlineData("RetryStartupWorkspace", "missing")]
    [InlineData("RetryStartupWorkspace", "offscreen")]
    [InlineData("RetryStartupWorkspace", "disabled")]
    [InlineData("ChooseAnotherWorkspace", "missing")]
    [InlineData("ChooseAnotherWorkspace", "offscreen")]
    [InlineData("ChooseAnotherWorkspace", "disabled")]
    public void Settings_opening_recovery_requires_visible_Settings_and_usable_startup_actions(string id, string fault)
    {
        var controls = SettingsOpeningRecoveryControls().Where(control => control.Id != id || fault != "missing")
            .Select(control => control.Id == id
                ? control with { Offscreen = fault == "offscreen", Enabled = fault != "disabled" }
                : control).ToArray();
        if (fault == "missing")
            Assert.Equal("Missing actual UI control: " + id, Assert.Throws<InvalidOperationException>(() =>
                LocalWorkObservation.Observe(() => "Ready", () => "", () => controls)).Message);
        else
            Assert.False(LocalWorkObservation.Observe(() => "Ready", () => "", () => controls));
    }

    private static IReadOnlyList<LocalWorkObservation.Control> SettingsOpeningRecoveryControls() =>
    [
        new("SettingsTitle", "Settings"),
        new("WorkspaceStartupStatus", "Workspace could not be opened: invalid\nFailed step: Reading and validating saved data"),
        new("RetryStartupWorkspace", "Retry", Enabled: true),
        new("ChooseAnotherWorkspace", "Choose another workspace...", Enabled: true)
    ];

    [Theory]
    [InlineData("SettingsTitle", "missing")]
    [InlineData("SettingsTitle", "offscreen")]
    [InlineData("NoticeChooseWorkspace", "missing")]
    [InlineData("NoticeChooseWorkspace", "offscreen")]
    [InlineData("NoticeChooseWorkspace", "disabled")]
    [InlineData("NoticeRetry", "missing")]
    [InlineData("NoticeRetry", "offscreen")]
    [InlineData("NoticeRetry", "disabled")]
    public void Empty_recovery_requires_its_visible_Settings_and_usable_actual_actions(string id, string fault)
    {
        var controls = RecoveryControls().Where(control => control.Id != id || fault != "missing")
            .Select(control => control.Id == id
                ? control with { Offscreen = fault == "offscreen", Enabled = fault != "disabled" }
                : control).ToArray();
        if (fault == "missing")
            Assert.Equal("Missing actual UI control: " + id, Assert.Throws<InvalidOperationException>(() =>
                LocalWorkObservation.Observe(() => "Ready", () => "", () => controls)).Message);
        else
            Assert.False(LocalWorkObservation.Observe(() => "Ready", () => "", () => controls));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("A previous Workspace could not be reopened.", false)]
    [InlineData("Pending workspace operation", false)]
    [InlineData("Workspace unavailable. Showing last validated information, if any.", true)]
    public void Settings_and_old_startup_feedback_alone_are_not_a_purposeful_idle_recovery(string summary, bool offscreen)
    {
        var controls = RecoveryControls().Select(control => control.Id == "NoticeSummary"
            ? control with { Name = summary, Offscreen = offscreen } : control).ToArray();
        Assert.Throws<InvalidOperationException>(() =>
            LocalWorkObservation.Observe(() => "Ready", () => "", () => controls));
    }

    [Fact]
    public void Recovery_is_reobserved_and_cannot_bypass_a_current_Persons_pending_or_missing_note_surfaces()
    {
        IReadOnlyList<LocalWorkObservation.Control> controls = RecoveryControls();
        var snapshots = 0;
        bool Poll() => LocalWorkObservation.Observe(() => "Ready", () => "",
            () => { snapshots++; return controls; });
        Assert.True(Poll());
        controls = [.. RecoveryControls(), new("Email", "owner@example.com"),
            new("PersonNotesSurface", Feedback: "Pending private writing"), new("TeamNotesSurface")];
        Assert.False(Poll());
        controls = [.. RecoveryControls(), new("Email", "owner@example.com"), new("PersonNotesSurface")];
        Assert.Throws<InvalidOperationException>(() => Poll());
        Assert.Equal(3, snapshots);
    }

    private static IReadOnlyList<LocalWorkObservation.Control> RecoveryControls() =>
    [
        new("SettingsTitle", "Settings"),
        new("NoticeSummary", "Workspace unavailable. Showing last validated information, if any.\n" +
            "Workspace could not be opened: Readable-file Workspaces are no longer supported."),
        new("NoticeChooseWorkspace", "Choose another folder\u2026", Enabled: true),
        new("NoticeRetry", "Retry", Enabled: true)
    ];

    [Theory]
    [InlineData("Person", "PersonNotesSurface")]
    [InlineData("Team", "PersonNotesSurface,TeamNotesSurface")]
    public void Either_pending_note_refuses_idle_in_original_scope_order(string pendingScope, string expectedNotes)
    {
        var reads = new List<string>();
        Assert.False(LocalWorkObservation.IsIdle(() => "Ready", () => "Saved locally.", id =>
        {
            if (id == "Email") return new(id, "current@example.com");
            reads.Add(id);
            return new(id, Feedback: id == pendingScope + "NotesSurface" ? "Pending unrelated-owner writing" : "");
        }));
        Assert.Equal(expectedNotes, string.Join(",", reads));
    }

    [Theory]
    [InlineData("PersonNotesSurface")]
    [InlineData("TeamNotesSurface")]
    public void Selected_person_still_requires_both_note_surfaces_even_when_their_reading_is_offscreen(string absent)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LocalWorkObservation.IsIdle(
            () => "Ready", () => "", id => id == absent ? null : new(id, "owner@example.com", Offscreen: true)));
        Assert.Equal("Missing actual UI control: " + absent, error.Message);
    }

    [Fact]
    public void Provider_failures_are_not_reclassified_as_missing_identity_or_ready()
    {
        var unavailable = new IOException("Detached or unavailable provider.");
        Assert.Same(unavailable, Assert.Throws<IOException>(() =>
            LocalWorkObservation.IsIdle(() => "Ready", () => "", _ => throw unavailable)));
        Assert.Same(unavailable, Assert.Throws<IOException>(() =>
            LocalWorkObservation.IsIdle(() => throw unavailable, () => "", _ => null)));
    }

    [Fact]
    public void Paused_root_states_do_not_query_a_missing_disabled_or_detached_note_provider()
    {
        foreach (var activity in new[] { "Pending", "Stalled", "Failed", "Indeterminate" })
            Assert.False(LocalWorkObservation.Observe(() => activity, () => throw new Exception("Must short-circuit."),
                () => throw new IOException("Provider is unavailable.")));
        Assert.False(LocalWorkObservation.Observe(() => "Ready", () => "Pending local edits",
            () => throw new IOException("Provider is unavailable.")));
    }

    [Fact]
    public void An_unavailable_snapshot_propagates_and_the_next_poll_must_query_its_new_live_view()
    {
        var unavailable = new IOException("Detached provider.");
        var calls = 0;
        IReadOnlyList<LocalWorkObservation.Control> Snapshot() => ++calls switch
        {
            1 => throw unavailable,
            2 => [new("WorkspaceStart")],
            _ => [new("Email", "owner@example.com"), new("PersonNotesSurface")]
        };
        Assert.Same(unavailable, Assert.Throws<IOException>(() =>
            LocalWorkObservation.Observe(() => "Ready", () => "", Snapshot)));
        Assert.True(LocalWorkObservation.Observe(() => "Ready", () => "", Snapshot));
        var missing = Assert.Throws<InvalidOperationException>(() =>
            LocalWorkObservation.Observe(() => "Ready", () => "", Snapshot));
        Assert.Equal("Missing actual UI control: TeamNotesSurface", missing.Message);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Duplicate_person_labels_do_not_replace_the_identity_control_or_the_first_pending_surface()
    {
        Assert.False(LocalWorkObservation.Observe(() => "Ready", () => "", () =>
        [
            new("first@example.com", "Duplicate owner"),
            new("Email", "second@example.com"),
            new("second@example.com", "Duplicate owner"),
            new("PersonNotesSurface", Feedback: "Pending private writing"),
            new("PersonNotesSurface"),
            new("TeamNotesSurface")
        ]));
        Assert.True(LocalWorkObservation.Observe(() => "Ready", () => "pending is not the ordinal Pending prefix", () =>
        [
            new("Email", "owner@example.com"), new("PersonNotesSurface"),
            new("TeamNotesSurface", Feedback: "pending is not the ordinal Pending prefix")
        ]));
    }
}
