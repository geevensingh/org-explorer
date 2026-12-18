using System.Diagnostics;
using System.Text.Json;
using OrgExplorer.Workflow;

namespace OrgExplorer.LinkedInLookup;

public sealed record LedgerEntry(
    string Email,
    string State,
    DateTimeOffset RecordedAt,
    string? LinkedInProfileUrl = null,
    Guid? BatchId = null,
    bool? UserDecision = null);

internal sealed class LinkedInOutcomeLedger
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromDays(30);
    private static readonly TimeSpan LeaseAcquireTimeout = TimeSpan.FromSeconds(10);

    // PublishedUrlReservations is read only so ledger files written by earlier versions still load; it is never used or written.
    private sealed record LedgerDocument(
        int SchemaVersion,
        Guid WorkspaceId,
        Dictionary<string, LedgerEntry> Entries,
        Dictionary<string, string>? PublishedUrlReservations = null);

    public Guid WorkspaceId { get; }
    private readonly Dictionary<string, LedgerEntry> entries;

    private LinkedInOutcomeLedger(Guid workspaceId, Dictionary<string, LedgerEntry> entries)
    {
        WorkspaceId = workspaceId;
        this.entries = new Dictionary<string, LedgerEntry>(entries, StringComparer.OrdinalIgnoreCase);
    }

    public static string LedgerPath(string stateRoot, Guid workspaceId) =>
        Path.Combine(stateRoot, "ledgers", $"{workspaceId:D}.json");

    public static string WorkspaceLeasePath(string stateRoot, Guid workspaceId) =>
        Path.Combine(stateRoot, "ledgers", $"{workspaceId:D}.lease");

    public static FileStream AcquireWorkspaceLease(string stateRoot, Guid workspaceId)
    {
        var leaseFile = WorkspaceLeasePath(stateRoot, workspaceId);
        Directory.CreateDirectory(Path.GetDirectoryName(leaseFile)!);
        var stopwatch = Stopwatch.StartNew();
        using var backoff = new ManualResetEventSlim(false);
        while (true)
        {
            try
            {
                return new FileStream(leaseFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (stopwatch.Elapsed < LeaseAcquireTimeout)
            {
                backoff.Wait(25);
            }
        }
    }

    public static T WithWorkspaceLock<T>(string stateRoot, Guid workspaceId, Func<LinkedInOutcomeLedger, T> action)
    {
        using var workspaceLease = AcquireWorkspaceLease(stateRoot, workspaceId);
        var ledger = Load(stateRoot, workspaceId);
        return action(ledger);
    }

    public static LinkedInOutcomeLedger Load(string stateRoot, Guid workspaceId)
    {
        var file = LedgerPath(stateRoot, workspaceId);
        if (!File.Exists(file))
            return new LinkedInOutcomeLedger(workspaceId, new(StringComparer.OrdinalIgnoreCase));

        var doc = JsonSerializer.Deserialize<LedgerDocument>(File.ReadAllBytes(file), LinkedInLookupSession.Json)
            ?? throw new FormatException("LinkedIn outcome ledger is empty.");
        if (doc.SchemaVersion != 1 || doc.WorkspaceId != workspaceId || doc.Entries is null)
            throw new FormatException("LinkedIn outcome ledger has an invalid schema version or Workspace identity.");
        return new LinkedInOutcomeLedger(workspaceId, doc.Entries);
    }

    public bool SupersedePopulated(IReadOnlyList<SnapshotPerson> people)
    {
        var changed = false;
        foreach (var person in people)
        {
            if (person.LinkedInProfileUrl is null) continue;
            if (entries.TryGetValue(person.Email, out var existing) &&
                string.Equals(existing.State, "staged", StringComparison.OrdinalIgnoreCase))
            {
                entries.Remove(person.Email);
                changed = true;
            }
        }
        return changed;
    }

    public (string? Status, string? LinkedInProfileUrl) ClassifyReviewStatus(string email)
    {
        if (!entries.TryGetValue(email, out var entry)) return (null, null);
        if (string.Equals(entry.State, "staged", StringComparison.OrdinalIgnoreCase))
            return ("already-staged", entry.LinkedInProfileUrl);
        if (string.Equals(entry.State, "declined", StringComparison.OrdinalIgnoreCase))
            return ("already-declined", null);
        return (null, null);
    }

    public bool IsSuppressedForOrg(string email, DateTimeOffset now)
    {
        if (!entries.TryGetValue(email, out var entry)) return false;
        var state = entry.State.ToLowerInvariant();
        if (state == "declined")
            return true;
        if (state is "staged" or "no-match" or "ambiguous")
            return (now - entry.RecordedAt) < DefaultCooldown;
        return false;
    }

    // An explicit user decision outranks an automatic outcome whichever was published first; within a class the
    // later decision time wins. An automatic outcome replaces a decline only in a recheck run, and replaces a
    // user-confirmed staged decision only in a recheck run or once its cooldown has lapsed (a run that began
    // before the decision cannot have decided after the cooldown).
    public bool Record(
        string email,
        string state,
        DateTimeOffset decidedAt,
        bool automatic,
        bool recheck,
        string? linkedInProfileUrl = null,
        Guid? batchId = null)
    {
        if (entries.TryGetValue(email, out var existing))
        {
            var existingIsUserDecision = IsUserDecision(existing);
            if ((automatic || existingIsUserDecision) && decidedAt < existing.RecordedAt) return false;
            if (automatic && existingIsUserDecision && !recheck && !IsLapsedStagedDecision(existing, decidedAt))
                return false;
        }
        entries[email] = new LedgerEntry(
            email, state, decidedAt, linkedInProfileUrl, batchId, automatic ? null : true);
        return true;
    }

    private static bool IsUserDecision(LedgerEntry entry) =>
        entry.UserDecision == true || string.Equals(entry.State, "declined", StringComparison.OrdinalIgnoreCase);

    private static bool IsLapsedStagedDecision(LedgerEntry entry, DateTimeOffset decidedAt) =>
        string.Equals(entry.State, "staged", StringComparison.OrdinalIgnoreCase) &&
        decidedAt - entry.RecordedAt >= DefaultCooldown;

    public void Save(string stateRoot)
    {
        var file = LedgerPath(stateRoot, WorkspaceId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var orderedEntries = entries.Values
            .OrderBy(entry => entry.Email, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => entry.Email, entry => entry, StringComparer.OrdinalIgnoreCase);
        LinkedInLookupSession.WriteJsonAtomic(file, new LedgerDocument(1, WorkspaceId, orderedEntries));
    }
}
