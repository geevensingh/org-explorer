using System.Collections.Concurrent;

namespace OrgExplorer.Workflow;

public enum NoteScope { Person, Team }

public sealed class NoteDraft
{
    internal NoteDraft(object workflow, string workspace, NoteScope scope, PersonNote? person, TeamNote? team,
        Guid confirmation, bool isNew = false)
    {
        Workflow = workflow;
        Workspace = workspace;
        Scope = scope;
        Person = person;
        Team = team;
        Confirmation = confirmation;
        IsNew = isNew;
        AcceptedWritingFingerprint = isNew ? null : WritingFingerprint(Scope, Id, OwnerEmail, Title, Markdown);
    }

    public NoteScope Scope { get; }
    public Guid Id => Person?.Id ?? Team!.Id;
    public string OwnerEmail => Person?.OwnerEmail ?? Team!.OwnerEmail;
    public string Title => Person?.Title ?? Team!.Title;
    public string Markdown => Person?.Markdown ?? Team!.Markdown;
    public string? AcceptedWritingFingerprint { get; }
    public static string WritingFingerprint(NoteScope scope, Guid id, string ownerEmail, string title, string markdown) =>
        "note-writing-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
            { scope.ToString(), id.ToString(), ownerEmail.ToUpperInvariant(), title, markdown })));
    internal object Workflow { get; }
    internal string Workspace { get; }
    internal PersonNote? Person { get; }
    internal TeamNote? Team { get; }
    internal Guid Confirmation { get; }
    internal bool IsNew { get; }
}

public sealed record LocalSaveErrorSnapshot(string? Summary, IReadOnlyList<KeyValuePair<string, string>> Entries)
{
    public static LocalSaveErrorSnapshot Empty { get; } = new(null, []);

    public bool IsSoleBlankTitleNoteError(NoteScope scope, Guid noteId, string errorLine)
    {
        if (string.IsNullOrEmpty(errorLine) ||
            !errorLine.Contains("must be nonblank", StringComparison.OrdinalIgnoreCase))
            return false;
        var targetKey = scope == NoteScope.Person ? $"note:{noteId}" : $"team-note:{noteId}";
        var matchedTarget = false;
        foreach (var entry in Entries)
        {
            if (!string.Equals(entry.Value, errorLine, StringComparison.Ordinal)) continue;
            if (string.Equals(entry.Key, targetKey, StringComparison.Ordinal)) matchedTarget = true;
            else return false;
        }
        return matchedTarget;
    }
}

public partial interface IApplicationWorkflow
{
    NoteDraft? BeginNoteDraft(NoteScope scope, string ownerEmail, Guid? noteId = null);
    void RetainNoteDraft(NoteDraft draft);
    bool HasUnsavedNoteDraft(NoteScope scope, Guid noteId);
    NoteDraft? SaveNoteDraft(NoteDraft draft, string title, string markdown);
    LocalSaveErrorSnapshot CaptureLocalSaveErrors();
    bool IsSoleBlankTitleNoteError(NoteScope scope, Guid noteId, string errorLine);
}

public sealed partial class ApplicationWorkflow
{
    private sealed class StaleNoteDraftException(string message) : FormatException(message);
    private readonly ConcurrentDictionary<(NoteScope Scope, Guid Id), NoteDraft> unsavedNoteBases = new();

    // Typing must not wait behind the workspace lock held by an in-flight save.
    public void RetainNoteDraft(NoteDraft draft)
    {
        lock (profileDraftGate) unsavedNoteBases.TryAdd((draft.Scope, draft.Id), draft);
    }
    public bool HasUnsavedNoteDraft(NoteScope scope, Guid noteId) => unsavedNoteBases.ContainsKey((scope, noteId));

    public bool IsSoleBlankTitleNoteError(NoteScope scope, Guid noteId, string errorLine) =>
        CaptureLocalSaveErrors().IsSoleBlankTitleNoteError(scope, noteId, errorLine);

    public NoteDraft? BeginNoteDraft(NoteScope scope, string ownerEmail, Guid? noteId = null)
    {
        if (localSqlite && queryView is { } view)
            return CaptureNoteDraft(scope, ownerEmail, noteId, view);
        lock (workspaceGate)
        {
            return CaptureNoteDraft(scope, ownerEmail, noteId, this);
        }
    }

    private NoteDraft? CaptureNoteDraft(NoteScope scope, string ownerEmail, Guid? noteId, ApplicationWorkflow source)
    {
        if (workspace is null || !source.people.TryGetValue(ownerEmail, out var owner)) return null;
        if (noteId is null)
        {
            var now = timeProvider.GetUtcNow();
            var newId = Guid.NewGuid();
            return scope switch
            {
                NoteScope.Person => new(this, workspace, scope,
                    new(newId, owner.Email, "", "", false, now, now), null, Guid.Empty, isNew: true),
                NoteScope.Team => new(this, workspace, scope, null,
                    new(newId, owner.Email, "", "", false, now, now),
                    source.teamContextRevisions.GetValueOrDefault(owner.Email), isNew: true),
                _ => null
            };
        }
        var id = noteId.Value;
        if (scope == NoteScope.Person && source.personNotes.TryGetValue(id, out var person) &&
            person.OwnerEmail.Equals(ownerEmail, StringComparison.OrdinalIgnoreCase))
            return new(this, workspace, scope, person, null, Guid.Empty);
        if (scope == NoteScope.Team && source.teamNotes.TryGetValue(id, out var team) &&
            team.OwnerEmail.Equals(ownerEmail, StringComparison.OrdinalIgnoreCase))
            return new(this, workspace, scope, null, team, source.teamNoteConfirmations[id]);
        return null;
    }

    public NoteDraft? SaveNoteDraft(NoteDraft draft, string title, string markdown)
        => CanBeginLocalSave() ? TrackLocalSave(() => SaveNoteDraftCore(draft, title, markdown)) : null;

    private NoteDraft? SaveNoteDraftCore(NoteDraft draft, string title, string markdown)
    {
        lock (workspaceGate)
        {
            RetainNoteDraft(draft);
            try { ValidateNoteDraft(draft.Scope, draft.Id); }
            catch (StaleNoteDraftException error)
            {
                SaveFailed(NoteSaveKey(draft.Scope, draft.Id),
                    $"{draft.Scope} note save failed; changes are NOT saved locally: " + error.Message);
                return null;
            }
            var saved = draft.IsNew ? SaveNewNoteDraft(draft, title, markdown) :
                draft.Scope == NoteScope.Person
                    ? EditPersonNote(draft.Id, title, markdown) : EditTeamNote(draft.Id, title, markdown);
            return saved ? BeginNoteDraft(draft.Scope, draft.OwnerEmail, draft.Id) : null;
        }
    }

    private bool SaveNewNoteDraft(NoteDraft draft, string title, string markdown)
    {
        if (string.IsNullOrWhiteSpace(title))
            return SaveFailed(NoteSaveKey(draft.Scope, draft.Id),
                $"{draft.Scope} note title must be nonblank; changes are NOT saved locally.");
        var now = timeProvider.GetUtcNow();
        if (draft.Scope == NoteScope.Person)
        {
            var note = draft.Person! with { Title = title, Markdown = markdown, UpdatedAt = now };
            if (!SavePersonNote(note)) return false;
            personNotes.Add(note.Id, note);
        }
        else
        {
            var note = draft.Team! with { Title = title, Markdown = markdown, UpdatedAt = now };
            var confirmation = teamContextRevisions.GetValueOrDefault(note.OwnerEmail);
            if (!SaveTeamNote(note, confirmation)) return false;
            teamNotes.Add(note.Id, note);
            teamNoteConfirmations.Add(note.Id, confirmation);
        }
        InvalidateProjections();
        pending = null;
        Status = $"{draft.Scope} note saved locally.";
        return true;
    }

    private static string NoteSaveKey(NoteScope scope, Guid id) =>
        scope == NoteScope.Person ? $"note:{id}" : $"team-note:{id}";

    private void RetainNoteBase(NoteScope scope, Guid id)
    {
        var owner = scope == NoteScope.Person
            ? personNotes.GetValueOrDefault(id)?.OwnerEmail : teamNotes.GetValueOrDefault(id)?.OwnerEmail;
        if (owner is not null && BeginNoteDraft(scope, owner, id) is { } draft)
            unsavedNoteBases.TryAdd((scope, id), draft);
    }

    private void ValidateNoteDraft(NoteScope scope, Guid id)
    {
        if (!unsavedNoteBases.TryGetValue((scope, id), out var draft)) return;
        var matches = scope switch
        {
            NoteScope.Person => draft.IsNew ? !personNotes.ContainsKey(id) : personNotes.GetValueOrDefault(id) == draft.Person,
            NoteScope.Team => draft.IsNew ? !teamNotes.ContainsKey(id) :
                teamNotes.GetValueOrDefault(id) == draft.Team && teamNoteConfirmations.GetValueOrDefault(id) == draft.Confirmation,
            _ => false
        };
        if (!ReferenceEquals(draft.Workflow, this) ||
            !string.Equals(draft.Workspace, workspace, StringComparison.OrdinalIgnoreCase) ||
            !people.ContainsKey(draft.OwnerEmail) || !matches)
            throw new StaleNoteDraftException($"{scope} note changed externally while a draft was unsaved. Discard the draft before editing the delivered version.");
    }

    private void AcceptNoteSave(NoteScope scope, Guid id)
    {
        failedSaves.TryRemove(NoteSaveKey(scope, id), out _);
        unsavedNoteBases.TryRemove((scope, id), out _);
        ClearLocalSavingRecoveredIfClean();
    }

    private void ClearLocalSavingRecoveredIfClean()
    {
        if (localSavingRecovered && localSaveFault is null && localWalFault is null &&
            unsavedNoteBases.IsEmpty && !HasUnsavedProfiles && !HasRetainedPersonTextDrafts &&
            failedSaves.IsEmpty)
            localSavingRecovered = false;
    }
}
