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

    private sealed record LedgerDocument(
        int SchemaVersion,
        Guid WorkspaceId,
        Dictionary<string, LedgerEntry> Entries);

    public Guid WorkspaceId { get; }
    private readonly Dictionary<string, LedgerEntry> entries;

    private LinkedInOutcomeLedger(Guid workspaceId, Dictionary<string, LedgerEntry> entries)
    {
        WorkspaceId = workspaceId;
        this.entries = new Dictionary<string, LedgerEntry>(entries, StringComparer.OrdinalIgnoreCase);
    }

    public static string LedgerPath(string stateRoot, Guid workspaceId) =>
        Path.Combine(stateRoot, "ledgers", $"{workspaceId:D}.json");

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

    public Dictionary<string, string> CollectActiveStagedUrls()
    {
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Values)
        {
            if (!string.Equals(entry.State, "staged", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(entry.LinkedInProfileUrl))
                continue;
            var key = LinkedInUrl.TryCanonicalize(entry.LinkedInProfileUrl, out var canonical, out _)
                ? canonical
                : entry.LinkedInProfileUrl;
            urls[key] = entry.Email;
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
    }

    public void Save(string stateRoot)
    {
        var file = LedgerPath(stateRoot, WorkspaceId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var ordered = entries.Values
            .OrderBy(entry => entry.Email, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => entry.Email, entry => entry, StringComparer.OrdinalIgnoreCase);
        LinkedInLookupSession.WriteJsonAtomic(file, new LedgerDocument(1, WorkspaceId, ordered));
    }
}
