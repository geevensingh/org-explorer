using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OrgExplorer.Workflow;

public sealed record PersonProfile(string Email, string? DirectoryName, string? PreferredName, string? ManagerEmail,
    bool Archived = false)
{
    public string? Alias { get; init; }
    public string? JobTitle { get; init; }
    public string? Department { get; init; }
    public string? OfficeBuilding { get; init; }
    public string? OfficeNumber { get; init; }
    public string? OfficeState { get; init; }
    public string? OfficeCountry { get; init; }
    public string? LinkedInProfileUrl { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string PrimaryNameKey => PreferredName ?? DirectoryName ?? Email;
    public string Heading => FormatHeading(Email, DirectoryName, PreferredName);
    public string? PhotoPath { get; init; }
    public bool IsFavorite { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamName { get; init; }

    private static string FormatHeading(string email, string? directoryName, string? preferredName)
    {
        if (preferredName is null) return directoryName ?? email;
        var cleaned = CleanDirectoryName(directoryName);
        if (cleaned.Length == 0 || string.Equals(cleaned, preferredName.Trim(), StringComparison.OrdinalIgnoreCase))
            return preferredName;
        return $"{preferredName} ({cleaned})";
    }

    private static string CleanDirectoryName(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName)) return "";
        var stripped = new StringBuilder(directoryName.Length);
        var openIndexes = new Stack<int>();
        foreach (var ch in directoryName)
        {
            if (ch == '(')
            {
                openIndexes.Push(stripped.Length);
                stripped.Append(ch);
            }
            else if (ch == ')' && openIndexes.TryPop(out var start))
            {
                stripped.Length = start;
            }
            else
            {
                stripped.Append(ch);
            }
        }
        var collapsed = new StringBuilder(stripped.Length);
        var pendingSpace = false;
        for (var i = 0; i < stripped.Length; i++)
        {
            var ch = stripped[i];
            if (char.IsWhiteSpace(ch))
            {
                if (collapsed.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                collapsed.Append(' ');
                pendingSpace = false;
            }
            collapsed.Append(ch);
        }
        return collapsed.ToString();
    }
}

public sealed record ImportPreview(Guid Id, bool CanApply, IReadOnlyList<string> Changes, IReadOnlyList<string> Errors)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<ImportPersonPreview> People { get; init; } = [];
    public IReadOnlyList<string> Messages { get; init; } = [];
    public bool IsReplay { get; init; }
    public bool IsFileReadError { get; init; }
    public ImportBatchImpact? Impact => !CanApply || IsReplay ? null : new(
        People.Count(p => p.IsNew),
        People.Count(p => !p.IsNew && p.Changes.Count > 0),
        People.Count(p => !p.IsNew && p.Changes.Count == 0),
        CountAction(ImportChangeKind.Archive), CountAction(ImportChangeKind.Reactivate),
        CountAction(ImportChangeKind.Manager), CountAction(ImportChangeKind.Photo), CountAction(ImportChangeKind.Favorite));

    private int CountAction(ImportChangeKind kind) =>
        People.Count(p => !p.IsNew && p.Changes.Any(c => c.Kind == kind));
}

public sealed record ImportBatchImpact(int PeopleAdded, int ExistingPeopleChanged, int NoPersonChanges,
    int Archived, int Reactivated, int ManagerChanged, int PhotoChanged, int FavoriteChanged);

public enum ImportChangeKind { Text, Manager, Photo, Archive, Reactivate, Favorite }
public sealed record ImportPersonChange(string Field, string Label, ImportChangeKind Kind, string? Before, string? After);
public sealed record ImportInitialValue(string Field, string Label, string? Value);
public sealed record ImportPersonPreview(string Email, bool IsNew, IReadOnlyList<ImportPersonChange> Changes,
    IReadOnlyList<ImportInitialValue> InitialValues);

public sealed record ReportingNode(PersonProfile Person, IReadOnlyList<ReportingNode> Reports);
public sealed record ReportingCategoryCount(PersonCategory Category, int Count);
public sealed record ReportingSummary(int Total, IReadOnlyList<ReportingCategoryCount> Categories);
public sealed record PersonRelationships(PersonProfile Person, PersonProfile? Manager, IReadOnlyList<PersonProfile> ImportedReports)
{
    public PersonCategory Category => PersonCategories.FromEmail(Person.Email);
    public ReportingSummary? ReportingSummary { get; init; }
}
public enum WorkspaceOpenMode { OpenOrCreate, ExistingOnly }

public partial interface IApplicationWorkflow : IDisposable
{
    event EventHandler? WorkspaceOpeningChanged;
    WorkspaceOpening? Opening { get; }
    event EventHandler? WorkspaceChanged;
    bool IsWorkspaceCurrent { get; }
    bool CanSafelyClose { get; }
    bool CanNavigatePeople { get; }
    bool CanEnterImport { get; }
    bool HasFailedImport { get; }
    Guid? PendingImportPreviewId { get; }
    string? LocalSaveError { get; }
    string? OperationError { get; }
    long OperationErrorGeneration { get; }
    void DiscardUnsavedChanges(Guid? noteId = null);
    void DiscardImportChanges();
    bool RefreshWorkspace();
    IReadOnlyList<PersonProfile> People { get; }
    IReadOnlyList<ReportingNode> ReportingRoots { get; }
    PersonRelationships? GetRelationships(string email);
    ProfileTimeline? GetProfileTimeline(string email);
    string Status { get; }
    bool OpenWorkspace(string path);
    bool OpenWorkspace(string path, WorkspaceOpenMode mode);
    bool CancelWorkspaceOpening(Guid attemptId);
    ImportPreview PreviewImport(string json);
    ImportPreview PreviewImportFile(string path);
    bool ApplyImport(Guid previewId);
    bool EditPreferredName(string email, string? preferredName);
    PersonPhoto? GetPhoto(string email);
    bool EditPhoto(string email, string? localPath);
    bool EditPersonText(string email, PersonTextField field, string? value);
    bool OpenLinkedInProfile(string email);
}

public sealed partial class ApplicationWorkflow : IApplicationWorkflow
{
    private readonly bool memory;
    private readonly IWorkspaceFilePublisher filePublisher;
    private readonly IWorkspaceFileObserver? fileObserver;
    private Dictionary<string, PersonProfile> people = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, AcceptedBatch> batches = [];
    private string? workspace;
    private string? revision;
    private volatile Pending? pending;
    private string? importPath;
    private string? importHash;
    public Guid? PendingImportPreviewId => pending?.Preview.Id;
    private sealed record Pending(ImportPreview Preview, Dictionary<string, PersonProfile> People,
        string BatchId, string Fingerprint, JsonElement Source, Dictionary<string, byte[]> Photos,
        IReadOnlyList<PhotoResource> Resources);
    private sealed record AcceptedBatch(string Fingerprint, JsonElement Source, DateTimeOffset AppliedAt);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private ApplicationWorkflow(bool memory, IProfileLinkOpener? profileLinkOpener, TimeProvider? timeProvider,
        IWorkspaceFilePublisher? filePublisher = null, IWorkspaceFileObserver? fileObserver = null)
    {
        this.memory = memory;
        this.profileLinkOpener = profileLinkOpener;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.filePublisher = filePublisher ?? new WorkspaceFilePublisher();
        this.fileObserver = fileObserver;
        localRequests = new(this.timeProvider, () => WorkspaceChanged?.Invoke(this, EventArgs.Empty));
    }
    public static IApplicationWorkflow CreateInMemory(IProfileLinkOpener? profileLinkOpener = null, TimeProvider? timeProvider = null) =>
        new ApplicationWorkflow(true, profileLinkOpener, timeProvider);
    public static IApplicationWorkflow CreateFileBacked(IProfileLinkOpener? profileLinkOpener = null, TimeProvider? timeProvider = null,
        IWorkspaceFilePublisher? filePublisher = null, IWorkspaceFileObserver? fileObserver = null) =>
        new ApplicationWorkflow(false, profileLinkOpener, timeProvider, filePublisher, fileObserver);
    public IReadOnlyList<PersonProfile> People
    { get { if (queryView is { } view) return view.People; lock (workspaceGate) return OrderedPeople(); } }
    public IReadOnlyList<ReportingNode> ReportingRoots
    {
        get
        {
            if (queryView is { } view) return view.ReportingRoots;
            lock (workspaceGate)
            {
            if (reportingRoots is not null) return reportingRoots;
            var children = new Dictionary<string, List<ReportingNode>>(StringComparer.OrdinalIgnoreCase);
            var nodes = new Dictionary<string, ReportingNode>(StringComparer.OrdinalIgnoreCase);
            foreach (var person in People.Where(p => !p.Archived))
            {
                var reports = new List<ReportingNode>();
                children.Add(person.Email, reports);
                nodes.Add(person.Email, new ReportingNode(person, reports.AsReadOnly()));
            }
            var roots = new List<ReportingNode>();
            foreach (var node in nodes.Values)
                if (node.Person.ManagerEmail is { } manager) children[manager].Add(node);
                else roots.Add(node);
            return reportingRoots = roots.AsReadOnly();
            }
        }
    }
    public PersonRelationships? GetRelationships(string email)
    { if (queryView is { } view) return view.GetRelationships(email);
      lock (workspaceGate) return people.TryGetValue(email, out var person)
        ? new PersonRelationships(person, person.ManagerEmail is { } manager ? people.GetValueOrDefault(manager) : null,
            ReportsOf(person.Email)) { ReportingSummary = ReportingSummaryOf(person.Email) }
        : null; }
    private static long nextOperationErrorGeneration;
    internal static long NextOperationErrorGeneration() => Interlocked.Increment(ref nextOperationErrorGeneration);
    private string statusSnapshot = "Choose a Workspace.";
    private string? operationErrorSnapshot;
    private long operationErrorGeneration;
    public string? OperationError => Volatile.Read(ref operationErrorSnapshot);
    public long OperationErrorGeneration => OperationError is null ? 0 : Volatile.Read(ref operationErrorGeneration);
    public string Status
    {
        get => Volatile.Read(ref statusSnapshot);
        private set
        {
            Volatile.Write(ref operationErrorSnapshot, null);
            Volatile.Write(ref operationErrorGeneration, 0);
            var entries = failedSaves.ToArray();
            var error = entries.Length == 0 ? null : string.Join("\n", entries.Select(entry => entry.Value).Distinct());
            Volatile.Write(ref failedImportSnapshot, entries.Any(entry => entry.Key == "import"));
            Volatile.Write(ref failedSaveSnapshot, entries.Length == 0 ? LocalSaveErrorSnapshot.Empty : new(error, entries));
            Volatile.Write(ref statusSnapshot, error is not null && !value.Contains(error, StringComparison.Ordinal)
                ? value + "\n" + error : value);
        }
    }

    public bool OpenWorkspace(string path) => OpenWorkspace(path, WorkspaceOpenMode.OpenOrCreate);

    public bool OpenWorkspace(string path, WorkspaceOpenMode mode)
    {
        if (Interlocked.CompareExchange(ref openingActive, 1, 0) != 0)
        {
            const string error = "Workspace opening is already in progress. Wait for the current attempt to finish.";
            Volatile.Write(ref operationErrorGeneration, NextOperationErrorGeneration());
            Volatile.Write(ref operationErrorSnapshot, error);
            Volatile.Write(ref statusSnapshot, error);
            return false;
        }
        try { lock (workspaceGate) return OpenWorkspaceCore(path, mode); }
        finally { Volatile.Write(ref openingActive, 0); }
    }

    private int openingActive;
    private readonly object openingGate = new();
    private CancellationTokenSource? openingCancellation;
    public bool CancelWorkspaceOpening(Guid attemptId)
    {
        lock (openingGate)
        {
            if (Opening is not { Outcome: WorkspaceOpeningOutcome.Opening, CanCancel: true } current ||
                current.AttemptId != attemptId || openingCancellation is null) return false;
            openingCancellation.Cancel();
            PublishOpening(current with { CanCancel = false, CancellationRequested = true });
            return true;
        }
    }
    private WorkspaceOpening? opening;
    public WorkspaceOpening? Opening => Volatile.Read(ref opening);
    public event EventHandler? WorkspaceOpeningChanged;

    private void PublishOpening(WorkspaceOpening value)
    {
        Volatile.Write(ref opening, value);
        WorkspaceOpeningChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AdvanceOpening(WorkspaceOpeningStep next)
    {
        lock (openingGate)
        {
            if (Opening is not { Outcome: WorkspaceOpeningOutcome.Opening } current) return;
            PublishOpening(current with { Step = next,
                CompletedSteps = Array.AsReadOnly(current.CompletedSteps.Append(current.Step).ToArray()) });
        }
    }

    private void FinishOpening(WorkspaceOpeningOutcome outcome, string? error = null,
        string? failureReason = null, string? technicalDetails = null)
    {
        lock (openingGate)
        {
            if (Opening is not { Outcome: WorkspaceOpeningOutcome.Opening } current) return;
            PublishOpening(current with { Outcome = outcome, Error = error, CanCancel = false,
                FailureReason = failureReason, TechnicalDetails = technicalDetails,
                CompletedSteps = outcome == WorkspaceOpeningOutcome.Ready
                    ? Array.AsReadOnly(current.CompletedSteps.Append(current.Step).ToArray()) : current.CompletedSteps });
        }
    }

    private bool OpenWorkspaceCore(string path, WorkspaceOpenMode mode)
    {
        if (disposed) return Fail("The Workspace workflow is closed.");
        if (HasUnsavedProfiles)
            return Fail("Unsaved profile: Save, Discard or Stay before switching Workspaces.");
        using var cancellation = new CancellationTokenSource();
        lock (openingGate)
        {
            openingCancellation = cancellation;
            PublishOpening(new(Guid.NewGuid(), path, mode, WorkspaceOpeningStep.Checking, [])
                { CanCancel = !memory });
        }
        CancelProfileEdit();
        lock (profileDraftGate) localProfileEdits.Clear();
        workspaceCurrent = false;
        pending = null;
        workspace = null;
        localSqlite = false;
        localWalFault = null;
        localSaveFault = null;
        localSavingRecovered = false;
        synchronization = new(false);
        localAncestry = [];
        localResolvedRevisions = [];
        joiningWorkspace = false;
        compatibility = new(WorkspaceCompatibilityState.NotOpened,
            "Choose a Workspace. Settings and upgrade guidance are available without opening one.");
        try
        {
            if (!Enum.IsDefined(mode)) throw new ArgumentException("Choose a supported Workspace opening mode.");
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new IOException("Choose an ordinary local Workspace, not a network share.");
            if (!memory && fullPath.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a Workspace outside the application installation.");
            localSqlite = !memory;
            if (localSqlite) RequireLocalSqliteLocation(fullPath);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!memory)
            {
                if (mode == WorkspaceOpenMode.ExistingOnly)
                {
                    if ((File.GetAttributes(fullPath) & FileAttributes.Directory) == 0)
                        throw new IOException("The remembered Workspace location is not a folder.");
                }
                else Directory.CreateDirectory(fullPath);
            }
            workspace = fullPath;
            if (localSqlite)
            {
                var create = mode == WorkspaceOpenMode.OpenOrCreate && !Directory.EnumerateFileSystemEntries(fullPath).Any();
                ObserveStoragePhase("local-sqlite-open", () =>
                    OpenLocalSqlite(create, openingAttempt: true, cancellationToken: cancellation.Token));
                Status = localWalFault?.Message ?? (create
                    ? "SQLite Workspace created and saved locally."
                    : "Local SQLite Workspace opened.");
                FinishOpening(WorkspaceOpeningOutcome.Ready);
                return true;
            }
            AdvanceOpening(WorkspaceOpeningStep.Reading);
            OpenInMemoryWorkspace();
            AdvanceOpening(WorkspaceOpeningStep.Preparing);
            Status = "Workspace opened.";
            FinishOpening(WorkspaceOpeningOutcome.Ready);
            return true;
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token &&
            cancellation.IsCancellationRequested)
        {
            ClearUnopenedWorkspace();
            workspace = null;
            revision = null;
            localSqlite = false;
            synchronization = new(false);
            localAncestry = [];
            localResolvedRevisions = [];
            joiningWorkspace = false;
            compatibility = new(WorkspaceCompatibilityState.NotOpened, "Opening cancelled. Open this Workspace again from Settings.");
            Status = "Opening cancelled.";
            FinishOpening(WorkspaceOpeningOutcome.Cancelled);
            return false;
        }
        catch (Exception ex) when (StorageError(ex))
        {
            MarkCompatibilityFailure(ex);
            ClearUnopenedWorkspace();
            var failed = Fail("Workspace could not be opened: " + ex.Message);
            // Storage messages may contain private record values. Diagnostics retain the type/code only.
            FinishOpening(WorkspaceOpeningOutcome.Failed, $"{ex.GetType().Name} (0x{ex.HResult:X8})",
                OperationError, ex.ToString());
            return failed;
        }
        finally
        {
            FinishOpening(WorkspaceOpeningOutcome.Failed, "Opening did not complete.");
            lock (openingGate) openingCancellation = null;
        }
    }

    private void ClearUnopenedWorkspace()
    {
        workspaceCurrent = false;
        localWalFault = null;
        localSaveFault = null;
        localSavingRecovered = false;
        people.Clear();
        favoriteOrder = [];
        batches.Clear();
        profileHistory.Clear();
        historicalTeamContexts.Clear();
        personNotes.Clear();
        teamNotes.Clear();
        teamNoteConfirmations.Clear();
        teamContextRevisions.Clear();
        photos.Clear();
        InvalidateProjections();
    }

    public ImportPreview PreviewImport(string json)
    { lock (workspaceGate) return PreviewImport(json, null); }

    private ImportPreview PreviewImport(string json, string? importDirectory)
    {
        importPath = null;
        importHash = null;
        pending = null;
        var errors = new List<string>();
        var changes = new List<string>();
        var warnings = new List<string>();
        var personPreviews = new List<ImportPersonPreview>();
        var messages = new List<string>();
        var id = Guid.NewGuid();
        if (workspace is null) errors.Add("Open a Workspace first.");
        else if (!workspaceCurrent) errors.Add("Workspace unavailable; retained information is STALE. Wait for valid local delivery before importing.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var (batchId, observedAt, records) = ValidateImportEnvelope(root, "batch");
            var observed = root.GetProperty("observedAt").GetString()!;
            root.TryGetProperty("producer", out var producer);
            var previouslyAccepted = batches.ContainsKey(batchId);
            var proposed = new Dictionary<string, PersonProfile>(people, StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var canonical = new List<string>();
            var recordIndex = 0;
            var proposedPhotos = new Dictionary<string, byte[]>(photos);
            var resources = new List<PhotoResource>();
            var resourcesByPath = new Dictionary<string, PhotoResource>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records.EnumerateArray())
            {
                var scope = $"people[{recordIndex++}]";
                var email = ValidateImportRecord(record, scope);
                var priorChanges = changes.Count;
                if (!keys.Add(email)) throw new FormatException($"{email}: duplicate Person identity.");
                var existing = proposed.GetValueOrDefault(email);
                var personChanges = new List<ImportPersonChange>();
                var directoryName = record.TryGetProperty("displayName", out var name) ? Text(name, $"{email}.displayName") : existing?.DirectoryName;
                var preferredName = record.TryGetProperty("preferredName", out var preferred) ? Text(preferred, $"{email}.preferredName") : existing?.PreferredName;
                var manager = record.TryGetProperty("managerEmail", out var managerValue)
                    ? managerValue.ValueKind == JsonValueKind.Null ? null : Email(managerValue, $"{email}.managerEmail")
                    : existing?.ManagerEmail;
                if (existing is null && (directoryName is null || !record.TryGetProperty("managerEmail", out _)))
                    throw new FormatException($"{email}: creation requires displayName and explicit managerEmail (null means no Manager).");
                var archived = record.TryGetProperty("archived", out var archival)
                    ? Boolean(archival, $"{email}.archived") : existing?.Archived ?? false;
                var favorite = record.TryGetProperty("isFavorite", out var favoriteValue)
                    ? Boolean(favoriteValue, $"{email}.isFavorite") : existing?.IsFavorite ?? false;
                var photoPath = existing?.PhotoPath;
                string? photoHash = null;
                if (record.TryGetProperty("photoPath", out var photo))
                {
                    if (photo.ValueKind == JsonValueKind.Null) photoPath = null;
                    else
                    {
                        var relativePath = Text(photo, $"{email}.photoPath", false)!;
                        if (importDirectory is null)
                            throw new FormatException($"{email}.photoPath: select an import JSON file so local photos have a containing directory.");
                        if (!resourcesByPath.TryGetValue(relativePath, out var resource))
                        {
                            resource = ReadPhotoResource(importDirectory, relativePath, $"{email}.photoPath");
                            resourcesByPath.Add(relativePath, resource);
                            resources.Add(resource);
                        }
                        photoHash = resource.Hash;
                        photoPath = photoHash.ToLowerInvariant() + resource.Extension;
                        proposedPhotos[photoPath] = resource.Bytes;
                    }
                    if (photoPath != existing?.PhotoPath)
                    {
                        changes.Add($"{email}: Photo {(photoPath is null ? "→ (clear)" : "→ supplied local image")}");
                        personChanges.Add(new("photoPath", "Photo", ImportChangeKind.Photo, null,
                            photoPath is null ? null : "supplied local image"));
                    }
                }
                var next = (existing ?? new PersonProfile(email, directoryName, preferredName, manager)) with
                { DirectoryName = directoryName, PreferredName = preferredName, ManagerEmail = manager, Archived = archived,
                    IsFavorite = favorite, PhotoPath = photoPath };
                foreach (var (field, property, _) in TextFields)
                    if (record.TryGetProperty(property, out var value))
                        next = WithText(next, field, ValidateText(value, field, $"{email}.{property}"));
                proposed[email] = next;
                if (!previouslyAccepted) AddOlderEvidenceWarnings(email, record, observedAt, warnings);
                if (existing is null) changes.Add($"Add {email}: Manager = {manager ?? "(none)"}");
                foreach (var (field, property, label) in TextFields)
                {
                    var previous = existing is null ? null : ReadText(existing, field);
                    var current = ReadText(next, field);
                    if (previous != current)
                    {
                        changes.Add($"{email}: {label} {previous ?? "(none)"} → {current ?? "(clear)"}");
                        personChanges.Add(new(property, label, ImportChangeKind.Text, previous, current));
                    }
                }
                if (existing is not null && !string.Equals(existing.ManagerEmail, manager, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add($"{email}: Manager {existing.ManagerEmail ?? "(none)"} → {manager ?? "(clear)"}");
                    personChanges.Add(new("managerEmail", "Manager", ImportChangeKind.Manager, existing.ManagerEmail, manager));
                }
                if (existing?.Archived != archived && archived)
                {
                    changes.Add($"Archive {email}: retain profile and local context.");
                    personChanges.Add(new("archived", "Archive", ImportChangeKind.Archive, "Current", "Archived; retain profile and local context"));
                }
                if (existing?.Archived == true && !archived)
                {
                    changes.Add($"Reactivate {email} in the current reporting tree.");
                    personChanges.Add(new("archived", "Reactivate", ImportChangeKind.Reactivate, "Archived", "Current reporting tree"));
                }
                if ((existing?.IsFavorite ?? false) != favorite)
                {
                    changes.Add($"{email}: Favorite {(favorite ? "→ marked" : "→ unmarked")}");
                    personChanges.Add(new("isFavorite", "Favorite", ImportChangeKind.Favorite,
                        existing?.IsFavorite == true ? "Marked" : "Unmarked", favorite ? "Marked" : "Unmarked"));
                }
                var initialValues = new List<ImportInitialValue>();
                if (existing is null)
                {
                    if (record.TryGetProperty("photoPath", out _))
                        initialValues.Add(new("photoPath", "Photo", photoPath is null ? "No photo" : "Supplied local image"));
                    foreach (var (field, property, label) in TextFields)
                        if (record.TryGetProperty(property, out _))
                            initialValues.Add(new(property, label, ReadText(next, field)));
                    initialValues.Add(new("managerEmail", "Manager", manager));
                    if (record.TryGetProperty("archived", out _))
                        initialValues.Add(new("archived", "Status", archived ? "Archived" : "Current"));
                    if (record.TryGetProperty("isFavorite", out _))
                        initialValues.Add(new("isFavorite", "Favorite", favorite ? "Marked" : "Unmarked"));
                    personChanges.Clear();
                }
                personPreviews.Add(new(email, existing is null, personChanges.ToArray(), initialValues.ToArray()));
                if (changes.Count == priorChanges)
                {
                    var supplied = record.EnumerateObject().Where(p => p.Name != "email")
                        .Select(p => ProfileFieldLabel(p.Name)).ToArray();
                    changes.Add($"{email}: No explicit field changes; omitted values and people stay unchanged." +
                        (supplied.Length == 0 ? "" : $" Record explicit evidence for {string.Join(", ", supplied)} without a Profile change."));
                }
                canonical.Add(string.Join("|", record.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => JsonSerializer.Serialize(p.Name) + ":" + (p.Name is "email" or "managerEmail" && p.Value.ValueKind == JsonValueKind.String
                        ? JsonSerializer.Serialize(p.Value.GetString()!.ToLowerInvariant())
                        : p.Value.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(p.Value.GetString()) : p.Value.GetRawText())))
                    + (photoHash is null ? "" : "|photoBytes:" + photoHash));
            }
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                observed + "|" + (root.TryGetProperty("producer", out producer) ? producer.GetString() : "") + "|" + string.Join("\n", canonical.Order(StringComparer.Ordinal)))));
            if (batches.TryGetValue(batchId, out var accepted))
            {
                if (accepted.Fingerprint != fingerprint) throw new FormatException("batchId: already accepted with different logical data.");
                changes.Clear();
                warnings.Clear();
                changes.Add("Already applied: exact replay is a no-op.");
                personPreviews.Clear();
                messages.Add("Already applied: exact replay is a no-op.");
            }
            else
            {
                ValidateGraph(proposed);
                PreviewTeamNoteReview(proposed, messages);
                changes.AddRange(messages);
            }
            var preview = new ImportPreview(id, errors.Count == 0, changes, errors)
            { Warnings = warnings, People = personPreviews.ToArray(), Messages = messages.ToArray(), IsReplay = previouslyAccepted };
            if (preview.CanApply) pending = new Pending(preview, proposed, batchId, fingerprint, root.Clone(), proposedPhotos, resources);
            if (preview.CanApply) Status = "Preview ready. Review changes before Apply.";
            else Fail(string.Join("\n", errors));
            return preview;
        }
        catch (Exception ex) when (StorageError(ex) || ex is InvalidOperationException or KeyNotFoundException)
        {
            errors.Add(ex.Message);
            Fail("Import rejected: " + string.Join("\n", errors));
            return new ImportPreview(id, false, changes, errors)
            { Warnings = warnings, People = personPreviews.ToArray(), Messages = messages.ToArray() };
        }
    }

    public bool ApplyImport(Guid previewId)
    { lock (workspaceGate) return ApplyImportCore(previewId); }

    private bool ApplyImportCore(Guid previewId)
    {
        try
        {
            EnsureWorkspaceWritable();
            if (pending is null || pending.Preview.Id != previewId) return Fail("Preview is missing or stale. Preview again.");
            if ((importPath is not null && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(importPath))) != importHash) ||
                (!memory && LocalSqliteRevision() != revision) || !PhotoResourcesUnchanged(pending.Resources))
            {
                pending = null;
                return Fail("Workspace or import file changed. Reopen and preview again before applying.");
            }
        }
        catch (Exception ex) when (StorageError(ex))
        {
            pending = null;
            return Fail("Preview could not be revalidated: " + ex.Message);
        }
        if (batches.ContainsKey(pending.BatchId))
        {
            pending = null;
            Status = "Already applied: no changes.";
            return true;
        }
        var appliedAt = timeProvider.GetUtcNow();
        var history = CaptureImportHistory(pending.Source, pending.People, appliedAt);
        var accepted = new Dictionary<string, AcceptedBatch>(batches)
        { [pending.BatchId] = new AcceptedBatch(pending.Fingerprint, pending.Source, appliedAt) };
        var favorites = NextFavoriteOrder(pending.People, pending.Source.GetProperty("people").EnumerateArray()
            .Select(record => pending.People[record.GetProperty("email").GetString()!]));
        if (!Save(pending.People, accepted, pending.Photos, history, resources: pending.Resources,
            orderedFavorites: favorites)) { pending = null; return false; }
        photos = pending.Photos;
        people = pending.People;
        batches = accepted;
        profileHistory = history;
        InvalidateProjections();
        pending = null;
        Status = "Import applied and saved locally.";
        return true;
    }

    public bool EditPreferredName(string email, string? preferredName) =>
        EditPersonText(email, PersonTextField.PreferredName, preferredName);

    private bool Fail(string message)
    {
        Status = message;
        Volatile.Write(ref operationErrorGeneration, NextOperationErrorGeneration());
        Volatile.Write(ref operationErrorSnapshot, message);
        return false;
    }
    public ImportPreview PreviewImportFile(string path)
    { lock (workspaceGate) return PreviewImportFileCore(path); }

    private ImportPreview PreviewImportFileCore(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            var preview = PreviewImport(new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset),
                Path.GetDirectoryName(Path.GetFullPath(path)));
            importPath = Path.GetFullPath(path);
            importHash = Convert.ToHexString(SHA256.HashData(bytes));
            return preview;
        }
        catch (Exception ex) when (StorageError(ex))
        {
            pending = null;
            Fail("Import file could not be read: " + ex.Message);
            return new ImportPreview(Guid.NewGuid(), false, [], [Status]) { IsFileReadError = true };
        }
    }
    private static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException or Microsoft.Data.Sqlite.SqliteException;
    private static void ValidateGraph(Dictionary<string, PersonProfile> proposed, CancellationToken cancellationToken = default)
    {
        foreach (var person in proposed.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (person.ManagerEmail is { } manager)
            {
                if (!proposed.TryGetValue(manager, out var ancestor))
                    throw new FormatException($"{person.Email}.managerEmail: unknown Manager {manager}.");
                if (!person.Archived && ancestor.Archived)
                    throw new FormatException($"{person.Email}.managerEmail: active reports require an active Manager; {manager} is Archived. " +
                        "Explicitly reassign, clear the Manager relationship, or archive each affected active report. No cascade or reassignment is inferred.");
            }
        }
        var complete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in proposed.Values.Where(p => !p.Archived))
        {
            var path = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = person;
            while (!complete.Contains(current.Email))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!path.Add(current.Email))
                    throw new FormatException($"{person.Email}.managerEmail: active reporting cycle or self-reporting.");
                if (current.ManagerEmail is null) break;
                current = proposed[current.ManagerEmail];
            }
            complete.UnionWith(path);
        }
    }
    private bool Save(Dictionary<string, PersonProfile> proposed, Dictionary<string, AcceptedBatch> accepted,
        Dictionary<string, byte[]>? proposedPhotos = null, Dictionary<string, PersonHistory>? history = null,
        string operation = "import", IReadOnlyList<PhotoResource>? resources = null,
        IReadOnlyList<string>? orderedFavorites = null)
    {
        var nextFavorites = orderedFavorites ?? NextFavoriteOrder(proposed);
        ValidateFavoriteOrder(nextFavorites, proposed);
        var nextTeamContexts = NextTeamContextRevisions(proposed);
        var nextHistoricalContexts = CaptureReportingHistory(proposed, history ?? profileHistory);
        if (localSqlite)
        {
            if (!SaveLocalSqlite(proposed, accepted, proposedPhotos ?? photos, history ?? profileHistory,
                nextTeamContexts, nextHistoricalContexts, operation, resources, nextFavorites)) return false;
            favoriteOrder = nextFavorites;
            return true;
        }
        if (memory)
        {
            favoriteOrder = nextFavorites;
            teamContextRevisions = nextTeamContexts;
            historicalTeamContexts = nextHistoricalContexts;
            failedSaves.TryRemove(operation, out _);
            return true;
        }
        throw new InvalidOperationException("No local Workspace authority is open.");
    }
    private void WriteDurablyBytes(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        fileObserver?.Observe(new(WorkspaceFileEffectKind.Write, path, bytes.LongLength));
        file.Flush(true);
        fileObserver?.Observe(new(WorkspaceFileEffectKind.Flush, path));
    }
    private void DeleteWorkspaceFile(string path)
    {
        File.Delete(path);
        fileObserver?.Observe(new(WorkspaceFileEffectKind.Delete, path));
    }
    private static string? Text(JsonElement value, string field, bool nullable = true)
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new FormatException($"{field}: expected nonblank text{(nullable ? " or null" : "")}.");
        return value.GetString();
    }
    private static string Email(JsonElement value, string field)
    {
        var email = Text(value, field, false)!;
        if (!IsPlainEmail(email))
            throw new FormatException($"{field}: expected a plain email mailbox.");
        return email;
    }
    internal static bool IsPlainEmail(string email) =>
        Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+$") && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email &&
        email[(email.LastIndexOf('@') + 1)..].Split('.').All(label =>
            Regex.IsMatch(label, @"^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$"));
    private static bool Boolean(JsonElement value, string field) =>
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean()
            : throw new FormatException($"{field}: expected Boolean true or false; omission preserves the value.");
    private static void CheckProperties(JsonElement value, string[] allowed, string scope)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new FormatException($"{scope}: expected an object.");
        var seen = new HashSet<string>();
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new FormatException($"{scope}.{property.Name}: duplicate property.");
            if (!allowed.Contains(property.Name))
                throw new FormatException($"{scope}.{property.Name}: unsupported field in this app slice; nothing will be discarded or applied.");
        }
    }
    private static JsonElement Required(JsonElement value, string property, string scope) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) ? result
            : throw new FormatException($"{scope}.{property}: required field is missing or its record is not an object.");
}
