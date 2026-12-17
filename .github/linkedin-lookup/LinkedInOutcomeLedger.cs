using System.Diagnostics;
using System.Text.Json;
using OrgExplorer.Workflow;

namespace OrgExplorer.LinkedInLookup;

public sealed record LedgerEntry(
    string Email,
    string State,
    DateTimeOffset RecordedAt,
    string? LinkedInProfileUrl = null,
    Guid? BatchId = null);

internal sealed class LinkedInOutcomeLedger
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromDays(30);
    private static readonly TimeSpan LeaseAcquireTimeout = TimeSpan.FromSeconds(10);

    private sealed record LedgerDocument(
        int SchemaVersion,
        Guid WorkspaceId,
        Dictionary<string, LedgerEntry> Entries,
        Dictionary<string, string>? PublishedUrlReservations = null);

    public Guid WorkspaceId { get; }
    private readonly Dictionary<string, LedgerEntry> entries;
    private readonly Dictionary<string, string> publishedUrlReservations;

    private LinkedInOutcomeLedger(
        Guid workspaceId,
        Dictionary<string, LedgerEntry> entries,
        Dictionary<string, string>? publishedUrlReservations = null)
    {
        WorkspaceId = workspaceId;
        this.entries = new Dictionary<string, LedgerEntry>(entries, StringComparer.OrdinalIgnoreCase);
        this.publishedUrlReservations = new Dictionary<string, string>(
            publishedUrlReservations ?? [], StringComparer.OrdinalIgnoreCase);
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
        return new LinkedInOutcomeLedger(workspaceId, doc.Entries, doc.PublishedUrlReservations);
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
            var canonicalSnapshotUrl = LinkedInUrl.TryCanonicalize(person.LinkedInProfileUrl, out var canonical, out _)
                ? canonical
                : person.LinkedInProfileUrl;
            if (publishedUrlReservations.TryGetValue(canonicalSnapshotUrl, out var reservedOwner) &&
                string.Equals(reservedOwner, person.Email, StringComparison.OrdinalIgnoreCase))
            {
                publishedUrlReservations.Remove(canonicalSnapshotUrl);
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

    public Dictionary<string, string> CollectActiveStagedUrls()
    {
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in publishedUrlReservations)
            urls[pair.Key] = pair.Value;
        foreach (var entry in entries.Values)
        {
            if (!string.Equals(entry.State, "staged", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(entry.LinkedInProfileUrl))
                continue;
            var key = LinkedInUrl.TryCanonicalize(entry.LinkedInProfileUrl, out var canonical, out _)
                ? canonical
                : entry.LinkedInProfileUrl;
            urls.TryAdd(key, entry.Email);
        }
        return urls;
    }

    public void Record(
        string email,
        string state,
        DateTimeOffset recordedAt,
        string? linkedInProfileUrl = null,
        Guid? batchId = null)
    {
        entries[email] = new LedgerEntry(email, state, recordedAt, linkedInProfileUrl, batchId);
        if (string.Equals(state, "staged", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(linkedInProfileUrl))
        {
            var key = LinkedInUrl.TryCanonicalize(linkedInProfileUrl, out var canonical, out _)
                ? canonical
                : linkedInProfileUrl;
            publishedUrlReservations[key] = email;
        }
    }

    public void Save(string stateRoot)
    {
        var file = LedgerPath(stateRoot, WorkspaceId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var orderedEntries = entries.Values
            .OrderBy(entry => entry.Email, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => entry.Email, entry => entry, StringComparer.OrdinalIgnoreCase);
        var orderedReservations = publishedUrlReservations.Count > 0
            ? publishedUrlReservations
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            : null;
        LinkedInLookupSession.WriteJsonAtomic(file, new LedgerDocument(1, WorkspaceId, orderedEntries, orderedReservations));
    }
}
