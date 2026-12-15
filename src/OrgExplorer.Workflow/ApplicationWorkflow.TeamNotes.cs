namespace OrgExplorer.Workflow;

public sealed record TeamNote(Guid Id, string OwnerEmail, string Title, string Markdown,
    bool Archived, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public bool NeedsReview { get; init; }
    public string ReviewStatus => NeedsReview ? "Needs review — role or reporting context changed; writing retained." : "Confirmed current context";
}
public sealed record InheritedTeamNote(TeamNote Note, PersonProfile Owner);

public partial interface IApplicationWorkflow
{
    IReadOnlyList<TeamNote> GetTeamNotes(string email, bool includeArchived = false);
    IReadOnlyList<InheritedTeamNote> GetInheritedTeamNotes(string email);
    TeamNote? CreateTeamNote(string email, string title, string markdown);
    bool EditTeamNote(Guid noteId, string title, string markdown);
    bool ConfirmTeamNote(Guid noteId);
    bool ArchiveTeamNote(Guid noteId, bool archived = true);
    bool RefreshTeamNotes();
}

public sealed partial class ApplicationWorkflow
{
    private Dictionary<Guid, TeamNote> teamNotes = [];
    private Dictionary<Guid, Guid> teamNoteConfirmations = [];
    private Dictionary<string, Guid> teamContextRevisions = new(StringComparer.OrdinalIgnoreCase);
    public bool RefreshTeamNotes() => RefreshPersonNotes();

    public IReadOnlyList<TeamNote> GetTeamNotes(string email, bool includeArchived = false)
    { if (queryView is { } view) return view.GetTeamNotes(email, includeArchived);
      lock (workspaceGate) return
        Array.AsReadOnly(TeamNotesOf(email).Where(n => includeArchived || !n.Archived).ToArray()); }

    public IReadOnlyList<InheritedTeamNote> GetInheritedTeamNotes(string email)
    { if (queryView is { } view) return view.GetInheritedTeamNotes(email);
      lock (workspaceGate) return GetInheritedTeamNotesCore(email); }

    private IReadOnlyList<InheritedTeamNote> GetInheritedTeamNotesCore(string email)
    {
        var result = new List<InheritedTeamNote>();
        if (!people.TryGetValue(email, out var person) || person.Archived) return result;
        foreach (var managerEmail in ReportingChain(person, people))
        {
            var manager = people[managerEmail];
            result.AddRange(GetTeamNotes(managerEmail).Select(n => new InheritedTeamNote(n, manager)));
        }
        return result;
    }

    public TeamNote? CreateTeamNote(string email, string title, string markdown)
        => CanBeginLocalSave() ? TrackLocalSave(() => CreateTeamNoteLocked(email, title, markdown)) : null;

    private TeamNote? CreateTeamNoteLocked(string email, string title, string markdown)
    { lock (workspaceGate) return CreateTeamNoteCore(email, title, markdown); }

    private TeamNote? CreateTeamNoteCore(string email, string title, string markdown)
    {
        if (workspace is null || !people.TryGetValue(email, out var person))
        {
            Fail("Open a Person before creating a Team note.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            Fail("Team note title must be nonblank.");
            return null;
        }
        var draft = BeginNoteDraft(NoteScope.Team, person.Email);
        return draft is not null && SaveNoteDraft(draft, title, markdown) is { } saved ? teamNotes[saved.Id] : null;
    }

    public bool EditTeamNote(Guid noteId, string title, string markdown)
        => CanBeginLocalSave() && TrackLocalSave(() => EditTeamNoteLocked(noteId, title, markdown));

    private bool EditTeamNoteLocked(Guid noteId, string title, string markdown)
    { lock (workspaceGate) return EditTeamNoteCore(noteId, title, markdown); }

    private bool EditTeamNoteCore(Guid noteId, string title, string markdown)
    {
        if (workspace is null || !teamNotes.TryGetValue(noteId, out var note))
            return Fail("Open an existing Team note before editing.");
        if (string.IsNullOrWhiteSpace(title))
        {
            RetainNoteBase(NoteScope.Team, note.Id);
            return SaveFailed($"team-note:{note.Id}", "Team note title must be nonblank; changes are NOT saved locally.");
        }
        var proposed = note with { Title = title, Markdown = markdown, UpdatedAt = timeProvider.GetUtcNow() };
        var confirmation = teamContextRevisions.GetValueOrDefault(note.OwnerEmail);
        if (!SaveTeamNote(proposed, confirmation)) return false;
        teamNotes[noteId] = proposed;
        teamNoteConfirmations[noteId] = confirmation;
        InvalidateProjections();
        pending = null;
        Status = "Team note saved locally and confirmed for current context.";
        return true;
    }

    public bool ConfirmTeamNote(Guid noteId)
        => CanBeginLocalSave() && TrackLocalSave(() => ConfirmTeamNoteLocked(noteId));

    private bool ConfirmTeamNoteLocked(Guid noteId)
    { lock (workspaceGate) return ConfirmTeamNoteCore(noteId); }

    private bool ConfirmTeamNoteCore(Guid noteId)
    {
        if (workspace is null || !teamNotes.TryGetValue(noteId, out var note))
            return Fail("Open an existing Team note before confirmation.");
        return EditTeamNote(noteId, note.Title, note.Markdown);
    }

    public bool ArchiveTeamNote(Guid noteId, bool archived = true)
        => CanBeginLocalSave() && TrackLocalSave(() => ArchiveTeamNoteLocked(noteId, archived));

    private bool ArchiveTeamNoteLocked(Guid noteId, bool archived)
    { lock (workspaceGate) return ArchiveTeamNoteCore(noteId, archived); }

    private bool ArchiveTeamNoteCore(Guid noteId, bool archived)
    {
        if (workspace is null || !teamNotes.TryGetValue(noteId, out var note))
            return Fail("Open an existing Team note before archival.");
        var proposed = note with { Archived = archived, UpdatedAt = timeProvider.GetUtcNow() };
        if (!SaveTeamNote(proposed, teamNoteConfirmations[noteId])) return false;
        teamNotes[noteId] = proposed;
        InvalidateProjections();
        pending = null;
        Status = archived ? "Team note archived locally; writing retained." : "Team note restored locally.";
        return true;
    }

    private IEnumerable<string> ChangedTeamContexts(Dictionary<string, PersonProfile> proposed)
    {
        if (!people.Values.Any(before => proposed.TryGetValue(before.Email, out var after) &&
            (before.JobTitle != after.JobTitle || before.Department != after.Department || before.Archived != after.Archived ||
             !string.Equals(before.ManagerEmail, after.ManagerEmail, StringComparison.OrdinalIgnoreCase))))
            yield break;
        foreach (var before in people.Values)
            if (proposed.TryGetValue(before.Email, out var after) &&
                (before.JobTitle != after.JobTitle || before.Department != after.Department || before.Archived != after.Archived ||
                 !ReportingChain(before, people).SequenceEqual(ReportingChain(after, proposed), StringComparer.OrdinalIgnoreCase)))
                yield return before.Email;
    }

    private Dictionary<string, Guid> NextTeamContextRevisions(Dictionary<string, PersonProfile> proposed)
    {
        var next = new Dictionary<string, Guid>(teamContextRevisions, StringComparer.OrdinalIgnoreCase);
        foreach (var email in ChangedTeamContexts(proposed)) next[email] = Guid.NewGuid();
        return next;
    }

    private void PreviewTeamNoteReview(Dictionary<string, PersonProfile> proposed, List<string> changes)
    {
        var affected = ChangedTeamContexts(proposed).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var note in teamNotes.Values.Where(n => !n.Archived))
            if (affected.Contains(note.OwnerEmail) || teamNoteConfirmations[note.Id] != teamContextRevisions.GetValueOrDefault(note.OwnerEmail))
                changes.Add($"Team note '{note.Title}' owned by {note.OwnerEmail}: needs review after role or reporting-context changes; writing stays visible. Confirm, edit, or archive on its owner's profile.");
    }

    private static IReadOnlyList<string> ReportingChain(PersonProfile person, Dictionary<string, PersonProfile> population)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { person.Email };
        while (person.ManagerEmail is { } email && visited.Add(email) && population.TryGetValue(email, out person!))
            chain.Add(person.Email);
        return chain;
    }
}
