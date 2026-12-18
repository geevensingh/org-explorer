using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrgExplorer.Workflow;

namespace OrgExplorer.LinkedInLookup;

public sealed record LoadedReviewItem(
    ReviewItem Item,
    string Status,
    string? CurrentLinkedInUrl = null);

public sealed record LoadedReviewResult(
    string ReviewJsonPath,
    string? ReviewMarkdownPath,
    string SyncPath,
    ReviewDocument Review,
    IReadOnlyList<LoadedReviewItem> Items);

public sealed record ReviewDecision(
    string Email,
    string Action,
    int? CandidateIndex = null,
    string? Url = null);

public sealed record ResolveReviewResult(
    string? ImportPath,
    Guid BatchId,
    Guid SourceRunId,
    Guid WorkspaceId,
    string ReviewJsonPath,
    int AcceptedCount,
    int DeclinedCount,
    int UnresolvedCount,
    IReadOnlyList<ConfirmedMatch> Matches,
    IReadOnlyList<string> DeclinedEmails,
    IReadOnlyList<string> UnresolvedEmails,
    string? FullImportPath = null,
    Guid? FullBatchId = null,
    int FullMatchCount = 0,
    IReadOnlyList<string>? Warnings = null);

public static class LinkedInReviewResolver
{
    public const string Producer = "org-explorer-find-linkedin-org-resolve";
    public const string FullProducer = "org-explorer-find-linkedin-org-resolve-full";

    private sealed record RunResolutionHistory(
        int SchemaVersion,
        Guid RunId,
        Guid WorkspaceId,
        Dictionary<string, ConfirmedMatch> AcceptedMatches,
        string? LastFullImportPath,
        Guid? LastFullBatchId,
        ConfirmedMatch[] LastFullMatches);

    public static LoadedReviewResult Load(
        string runIdOrReviewPath,
        string? syncPath = null,
        string? stateRoot = null,
        string? importsRoot = null)
    {
        var context = LoadReviewAndSnapshot(runIdOrReviewPath, syncPath, stateRoot, importsRoot);
        var ledger = LinkedInLookupSession.LoadAndReconcileLedger(context.StateRoot, context.Snapshot);
        var peopleByEmail = context.Snapshot.People.ToDictionary(p => p.Email, StringComparer.OrdinalIgnoreCase);

        var loadedItems = context.Review.Items
            .Select(item => ClassifyItem(item, peopleByEmail, ledger))
            .ToArray();

        return new LoadedReviewResult(
            context.ReviewJsonPath,
            context.ReviewMarkdownPath,
            context.SyncPath,
            context.Review,
            Array.AsReadOnly(loadedItems));
    }

    private static LoadedReviewItem ClassifyItem(
        ReviewItem item,
        IReadOnlyDictionary<string, SnapshotPerson> peopleByEmail,
        LinkedInOutcomeLedger ledger)
    {
        if (peopleByEmail.TryGetValue(item.Email, out var person) && person.LinkedInProfileUrl is not null)
            return new LoadedReviewItem(item, "already-in-snapshot", person.LinkedInProfileUrl);
        var (ledgerStatus, stagedUrl) = ledger.ClassifyReviewStatus(item.Email);
        return new LoadedReviewItem(item, ledgerStatus ?? "pending", stagedUrl);
    }

    public static ResolveReviewResult Resolve(
        string runIdOrReviewPath,
        IReadOnlyList<ReviewDecision> decisions,
        string? syncPath = null,
        string? stateRoot = null,
        string? importsRoot = null,
        TimeProvider? timeProvider = null)
    {
        if (decisions is null || decisions.Count == 0)
            throw new ArgumentException("At least one review decision (accept or decline) is required.", nameof(decisions));

        var clock = timeProvider ?? TimeProvider.System;
        var context = LoadReviewAndSnapshot(runIdOrReviewPath, syncPath, stateRoot, importsRoot);
        var (baseline, existingSnapshotUrls) = LinkedInLookupSession.BuildSnapshotBaseline(context.Snapshot);
        var peopleByEmail = context.Snapshot.People.ToDictionary(p => p.Email, StringComparer.OrdinalIgnoreCase);
        var reviewItemsByEmail = context.Review.Items.ToDictionary(i => i.Email, StringComparer.OrdinalIgnoreCase);

        // Serialize the entire load -> validate -> publish -> history/ledger save transaction under the Workspace lease.
        return LinkedInOutcomeLedger.WithWorkspaceLock(context.StateRoot, context.Review.WorkspaceId, ledger =>
        {
            var reconciled = ledger.SupersedePopulated(context.Snapshot.People);

            var ownedUrls = new Dictionary<string, string>(existingSnapshotUrls, StringComparer.OrdinalIgnoreCase);

            var seenDecisionEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var accepted = new List<ConfirmedMatch>();
            var declined = new List<string>();

            // Validate every decision upfront so any error fails closed without writing outputs or mutating state.
            foreach (var decision in decisions)
            {
                if (decision is null || string.IsNullOrWhiteSpace(decision.Email))
                    throw new ArgumentException("Every review decision must specify an email.");

                var rawEmail = decision.Email.Trim();
                if (!reviewItemsByEmail.TryGetValue(rawEmail, out var item))
                    throw new ArgumentException($"'{rawEmail}' is not an item in review '{context.Review.RunId:D}'.");
                if (!seenDecisionEmails.Add(item.Email))
                    throw new ArgumentException($"Duplicate review decision supplied for '{item.Email}'.");

                var action = (decision.Action ?? "").Trim().ToLowerInvariant();
                switch (action)
                {
                    case "accept":
                        var hasIndex = decision.CandidateIndex.HasValue;
                        var hasUrl = !string.IsNullOrWhiteSpace(decision.Url);
                        if (hasIndex == hasUrl)
                            throw new ArgumentException(
                                $"Accept decision for '{item.Email}' must specify either candidateIndex or url (not both or neither).");

                        string rawUrl;
                        if (hasIndex)
                        {
                            var candidate = item.Candidates.FirstOrDefault(c => c.Index == decision.CandidateIndex!.Value)
                                ?? throw new ArgumentException(
                                    $"Candidate #{decision.CandidateIndex!.Value} does not exist for '{item.Email}'.");
                            rawUrl = candidate.CanonicalUrl;
                        }
                        else
                        {
                            rawUrl = decision.Url!;
                        }

                        if (!LinkedInUrl.TryCanonicalize(rawUrl, out var canonical, out var urlError))
                            throw new FormatException($"Invalid LinkedIn URL for '{item.Email}': {urlError}");

                        if (!peopleByEmail.TryGetValue(item.Email, out var snapshotPerson))
                            throw new InvalidOperationException(
                                $"'{item.Email}' is no longer present in the Workspace snapshot.");
                        if (snapshotPerson.LinkedInProfileUrl is not null)
                            throw new InvalidOperationException(
                                $"'{item.Email}' already has LinkedIn URL '{snapshotPerson.LinkedInProfileUrl}' in the Workspace snapshot and will not be overwritten.");

                        LinkedInLookupSession.EnsureUrlAvailable(ownedUrls, canonical, item.Email);

                        ownedUrls[canonical] = item.Email;
                        accepted.Add(new ConfirmedMatch(item.Email, canonical, "review-resolved"));
                        break;

                    case "decline":
                        if (decision.CandidateIndex.HasValue || !string.IsNullOrWhiteSpace(decision.Url))
                            throw new ArgumentException(
                                $"Decline decision for '{item.Email}' must not specify candidateIndex or url.");
                        declined.Add(item.Email);
                        break;

                    default:
                        throw new ArgumentException(
                            $"Invalid decision action '{decision.Action}' for '{item.Email}'; expected 'accept' or 'decline'.");
                }
            }

            var orderedMatches = accepted
                .OrderBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var orderedDeclined = declined
                .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var history = LoadResolutionHistory(context.StateRoot, context.Review.RunId, context.Review.WorkspaceId);
            var (sourceUpdatesPath, sourceBatchId, sourceMatches) = ReadSourceRunUpdates(context);
            var fullMatches = BuildFullRunMatches(
                context, ledger, history, peopleByEmail, ownedUrls, sourceMatches, seenDecisionEmails, orderedMatches, orderedDeclined);

            var batchId = Guid.NewGuid();
            var now = clock.GetUtcNow();
            var observedAt = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            string? importPath = null;
            string? fullImportPath = null;
            Guid? fullBatchId = null;
            string? stagedDirToMove = null;
            Guid stagedFolderBatchId = batchId;
            var warnings = new List<string>();

            try
            {
                if (orderedMatches.Length > 0)
                {
                    stagedDirToMove = Path.Combine(context.StateRoot, ".staging", $"resolve-{batchId:D}");
                    Directory.CreateDirectory(stagedDirToMove);
                    var candidateFile = Path.Combine(stagedDirToMove, "updates.json");
                    LinkedInLookupSession.WriteAndValidateUpdatesJson(
                        candidateFile, batchId, observedAt, Producer, orderedMatches, baseline, clock);

                    var writeCombinedFile = !MatchesEqual(fullMatches, orderedMatches);
                    if (writeCombinedFile)
                    {
                        fullBatchId = Guid.NewGuid();
                        var fullCandidateFile = Path.Combine(stagedDirToMove, "full-updates.json");
                        LinkedInLookupSession.WriteAndValidateUpdatesJson(
                            fullCandidateFile, fullBatchId.Value, observedAt, FullProducer, fullMatches, baseline, clock);
                    }

                    var targetFolder = LinkedInLookupSession.ExportFolderPath(context.ImportsRoot, "resolve", batchId, now);
                    importPath = Path.Combine(targetFolder, "updates.json");
                    if (writeCombinedFile)
                    {
                        fullImportPath = Path.Combine(targetFolder, "full-updates.json");
                    }
                    else
                    {
                        fullImportPath = importPath;
                        fullBatchId = batchId;
                    }
                }
                else if (fullMatches.Length > 0)
                {
                    if (sourceUpdatesPath is not null && MatchesEqual(fullMatches, sourceMatches) &&
                        IsReusableImport(sourceUpdatesPath, sourceBatchId!.Value, fullMatches, baseline, clock))
                    {
                        fullImportPath = sourceUpdatesPath;
                        fullBatchId = sourceBatchId;
                    }
                    else if (history.LastFullImportPath is not null &&
                        history.LastFullBatchId is not null &&
                        MatchesEqual(fullMatches, history.LastFullMatches) &&
                        IsReusableImport(history.LastFullImportPath, history.LastFullBatchId.Value, fullMatches, baseline, clock))
                    {
                        fullImportPath = history.LastFullImportPath;
                        fullBatchId = history.LastFullBatchId;
                    }
                    else
                    {
                        // Prior aggregate is missing, no longer validates, or the combined set changed after a decline; stage a full-only batch while keeping follow-up importPath null.
                        fullBatchId = Guid.NewGuid();
                        stagedFolderBatchId = fullBatchId.Value;
                        stagedDirToMove = Path.Combine(context.StateRoot, ".staging", $"resolve-full-{fullBatchId.Value:D}");
                        Directory.CreateDirectory(stagedDirToMove);
                        var fullCandidateFile = Path.Combine(stagedDirToMove, "full-updates.json");
                        LinkedInLookupSession.WriteAndValidateUpdatesJson(
                            fullCandidateFile, fullBatchId.Value, observedAt, FullProducer, fullMatches, baseline, clock);
                        var targetFolder = LinkedInLookupSession.ExportFolderPath(context.ImportsRoot, "resolve", fullBatchId.Value, now);
                        fullImportPath = Path.Combine(targetFolder, "full-updates.json");
                    }
                }

                // The export is moved before any outcome is recorded: a failed move throws and records nothing.
                if (stagedDirToMove is not null)
                {
                    LinkedInLookupSession.MoveToImmutableExportFolder(
                        stagedDirToMove, context.ImportsRoot, "resolve", stagedFolderBatchId, now);
                    stagedDirToMove = null;
                }

                try
                {
                    var ledgerChanged = reconciled;
                    foreach (var match in orderedMatches)
                        ledgerChanged |= ledger.Record(
                            match.Email, "staged", now, automatic: false, recheck: false, match.LinkedInProfileUrl, batchId);
                    foreach (var email in orderedDeclined)
                        ledgerChanged |= ledger.Record(email, "declined", now, automatic: false, recheck: false);
                    if (ledgerChanged)
                        ledger.Save(context.StateRoot);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    warnings.Add(LinkedInLookupSession.LedgerSaveWarning(error));
                }

                // Persist run-specific resolution history so prior confirmed picks remain available across passes even after snapshot sync.
                var updatedHistoryMatches = new Dictionary<string, ConfirmedMatch>(history.AcceptedMatches, StringComparer.OrdinalIgnoreCase);
                foreach (var email in orderedDeclined)
                    updatedHistoryMatches.Remove(email);
                foreach (var match in orderedMatches)
                    updatedHistoryMatches[match.Email] = match;
                if (updatedHistoryMatches.Count > 0 || history.AcceptedMatches.Count > 0 || fullImportPath is not null)
                {
                    try
                    {
                        SaveResolutionHistory(context.StateRoot, new RunResolutionHistory(
                            1,
                            context.Review.RunId,
                            context.Review.WorkspaceId,
                            updatedHistoryMatches,
                            fullImportPath,
                            fullBatchId,
                            fullMatches));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add(
                            $"The resolution history could not be saved ({error.Message}); a later pass may leave these picks out of its combined batch.");
                    }
                }
            }
            finally
            {
                if (stagedDirToMove is not null && Directory.Exists(stagedDirToMove))
                    try { Directory.Delete(stagedDirToMove, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            // Count only items still pending against the snapshot + updated ledger (excluding already-resolved items).
            var unresolvedEmails = context.Review.Items
                .Where(item => ClassifyItem(item, peopleByEmail, ledger).Status == "pending")
                .Select(item => item.Email)
                .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return new ResolveReviewResult(
                importPath,
                batchId,
                context.Review.RunId,
                context.Review.WorkspaceId,
                context.ReviewJsonPath,
                orderedMatches.Length,
                orderedDeclined.Length,
                unresolvedEmails.Length,
                Array.AsReadOnly(orderedMatches),
                Array.AsReadOnly(orderedDeclined),
                Array.AsReadOnly(unresolvedEmails),
                fullImportPath,
                fullBatchId,
                fullMatches.Length,
                warnings.Count > 0 ? warnings.ToArray() : null);
        });
    }

    private static string ResolutionHistoryPath(string stateRoot, Guid runId) =>
        Path.Combine(stateRoot, "resolutions", $"{runId:D}.json");

    private static RunResolutionHistory LoadResolutionHistory(string stateRoot, Guid runId, Guid workspaceId)
    {
        var file = ResolutionHistoryPath(stateRoot, runId);
        if (!File.Exists(file))
            return new RunResolutionHistory(1, runId, workspaceId, new(StringComparer.OrdinalIgnoreCase), null, null, []);

        var doc = JsonSerializer.Deserialize<RunResolutionHistory>(File.ReadAllBytes(file), LinkedInLookupSession.Json)
            ?? throw new FormatException($"LinkedIn resolution history is empty: '{file}'.");
        if (doc.SchemaVersion != 1 || doc.RunId != runId || doc.WorkspaceId != workspaceId || doc.AcceptedMatches is null)
            throw new FormatException($"LinkedIn resolution history has an invalid schema or run identity: '{file}'.");
        return doc with
        {
            AcceptedMatches = new(doc.AcceptedMatches, StringComparer.OrdinalIgnoreCase),
            LastFullMatches = doc.LastFullMatches ?? []
        };
    }

    private static void SaveResolutionHistory(string stateRoot, RunResolutionHistory history)
    {
        var file = ResolutionHistoryPath(stateRoot, history.RunId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var ordered = history.AcceptedMatches.Values
            .OrderBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(m => m.Email, m => m, StringComparer.OrdinalIgnoreCase);
        LinkedInLookupSession.WriteJsonAtomic(file, history with { AcceptedMatches = ordered });
    }

    private static (string? Path, Guid? BatchId, ConfirmedMatch[] Matches) ReadSourceRunUpdates(
        ReviewSnapshotContext context)
    {
        var sourceUpdatesPath = Path.Combine(Path.GetDirectoryName(context.ReviewJsonPath)!, "updates.json");
        if (!File.Exists(sourceUpdatesPath))
        {
            if (context.Review.Summary.Matched > 0)
                throw new FileNotFoundException(
                    $"Original run updates.json was not found alongside review.json: '{sourceUpdatesPath}'.",
                    sourceUpdatesPath);
            return (null, null, []);
        }

        var (sourceBatchId, ordered) = ParseUpdatesFile(sourceUpdatesPath, "Source run updates.json", "source-run");
        if (sourceBatchId != context.Review.RunId)
            throw new FormatException(
                $"Source run updates.json batchId '{sourceBatchId:D}' does not match review runId '{context.Review.RunId:D}': '{sourceUpdatesPath}'.");
        if (ordered.Length != context.Review.Summary.Matched)
            throw new FormatException(
                $"Source run updates.json contains {ordered.Length} person(s), which disagrees with review summary matched count {context.Review.Summary.Matched}: '{sourceUpdatesPath}'.");
        return (sourceUpdatesPath, sourceBatchId, ordered);
    }

    // Reads an Import batch written by this helper: version, batch identity, a real UTC observedAt, and exactly
    // email plus linkedInProfileUrl for each Person. Anything else is rejected rather than interpreted.
    private static (Guid BatchId, ConfirmedMatch[] Matches) ParseUpdatesFile(string file, string description, string source)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var versionEl) ||
            versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out var version) || version != 1 ||
            !root.TryGetProperty("batchId", out var batchEl) || !Guid.TryParse(batchEl.GetString(), out var batchId) ||
            !root.TryGetProperty("people", out var peopleEl) || peopleEl.ValueKind != JsonValueKind.Array)
            throw new FormatException($"{description} is invalid: '{file}'.");
        if (!root.TryGetProperty("observedAt", out var observedEl) ||
            observedEl.ValueKind != JsonValueKind.String || !IsUtcTimestamp(observedEl.GetString()!))
            throw new FormatException($"{description} has a missing or invalid observedAt: '{file}'.");

        var list = new List<ConfirmedMatch>();
        foreach (var entry in peopleEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("email", out var emailEl) ||
                !entry.TryGetProperty("linkedInProfileUrl", out var urlEl) ||
                entry.EnumerateObject().Any(p => p.Name is not ("email" or "linkedInProfileUrl")))
                throw new FormatException($"{description} contains an invalid person entry: '{file}'.");
            var email = emailEl.GetString()?.Trim();
            var rawUrl = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(rawUrl))
                throw new FormatException($"{description} contains an empty email or LinkedIn URL: '{file}'.");
            if (!LinkedInUrl.TryCanonicalize(rawUrl, out var canonical, out var urlError))
                throw new FormatException($"{description} contains an invalid LinkedIn URL ({urlError}): '{file}'.");
            list.Add(new ConfirmedMatch(email, canonical, source));
        }

        var ordered = list.OrderBy(m => m.Email, StringComparer.OrdinalIgnoreCase).ToArray();
        if (ordered.Select(m => m.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ordered.Length)
            throw new FormatException($"{description} contains duplicate emails: '{file}'.");
        if (ordered.Length == 0)
            throw new FormatException($"{description} contains no people entries: '{file}'.");
        return (batchId, ordered);
    }

    private static bool IsUtcTimestamp(string value) =>
        Regex.IsMatch(value, @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z$") &&
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _);

    // An existing batch is returned from resolve only if it still is exactly the batch it should be and the
    // real workflow import preview accepts it; the caller regenerates it otherwise.
    private static bool IsReusableImport(
        string file,
        Guid expectedBatchId,
        ConfirmedMatch[] expectedMatches,
        IReadOnlyList<LinkedInLookupSession.SnapshotBaselinePerson> baseline,
        TimeProvider clock)
    {
        try
        {
            var (batchId, matches) = ParseUpdatesFile(file, "Cached import", "cached");
            if (batchId != expectedBatchId || !MatchesEqual(matches, expectedMatches)) return false;
            LinkedInLookupSession.ValidateThroughWorkflowPreview(file, "2000-01-01T00:00:00Z", baseline, clock);
            return true;
        }
        catch (Exception error) when (error is FormatException or JsonException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ConfirmedMatch[] BuildFullRunMatches(
        ReviewSnapshotContext context,
        LinkedInOutcomeLedger ledger,
        RunResolutionHistory history,
        IReadOnlyDictionary<string, SnapshotPerson> peopleByEmail,
        IReadOnlyDictionary<string, string> ownedUrls,
        ConfirmedMatch[] sourceMatches,
        HashSet<string> seenDecisionEmails,
        ConfirmedMatch[] newlyAccepted,
        string[] newlyDeclined)
    {
        var combined = new Dictionary<string, ConfirmedMatch>(StringComparer.OrdinalIgnoreCase);

        foreach (var match in sourceMatches)
        {
            var url = ApplyLedgerDecision(ledger, match.Email, match.LinkedInProfileUrl);
            if (url is not null && CanIncludeInFullBatch(match.Email, url, peopleByEmail))
                combined[match.Email] = string.Equals(url, match.LinkedInProfileUrl, StringComparison.OrdinalIgnoreCase)
                    ? match
                    : new ConfirmedMatch(match.Email, url, "review-resolved");
        }

        // Include prior resolution picks persisted for this run (survives ledger superseding after snapshot sync).
        foreach (var prior in history.AcceptedMatches.Values)
        {
            if (seenDecisionEmails.Contains(prior.Email)) continue;
            if (!LinkedInUrl.TryCanonicalize(prior.LinkedInProfileUrl, out var canonicalPrior, out _)) continue;
            var url = ApplyLedgerDecision(ledger, prior.Email, canonicalPrior);
            if (url is not null && CanIncludeInFullBatch(prior.Email, url, peopleByEmail))
                combined[prior.Email] = new ConfirmedMatch(prior.Email, url, "review-resolved");
        }

        foreach (var item in context.Review.Items)
        {
            if (seenDecisionEmails.Contains(item.Email) || combined.ContainsKey(item.Email)) continue;
            var (status, stagedUrl) = ledger.ClassifyReviewStatus(item.Email);
            if (status == "already-staged" &&
                !string.IsNullOrWhiteSpace(stagedUrl) &&
                LinkedInUrl.TryCanonicalize(stagedUrl, out var canonicalStaged, out _) &&
                CanIncludeInFullBatch(item.Email, canonicalStaged, peopleByEmail))
            {
                combined[item.Email] = new ConfirmedMatch(item.Email, canonicalStaged, "review-resolved");
            }
        }

        foreach (var email in newlyDeclined)
            combined.Remove(email);
        foreach (var match in newlyAccepted)
            combined[match.Email] = match;

        var combinedUrls = new Dictionary<string, string>(ownedUrls, StringComparer.OrdinalIgnoreCase);
        var ordered = combined.Values
            .OrderBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var match in ordered)
        {
            LinkedInLookupSession.EnsureUrlAvailable(combinedUrls, match.LinkedInProfileUrl, match.Email);
            combinedUrls[match.LinkedInProfileUrl] = match.Email;
        }
        return ordered;
    }

    // The source run's batch and the per-run resolution history never override the shared ledger: a decline or a
    // staged URL recorded since (for example through /find-linkedin-person) is newer. Returns null when the Person
    // was declined, otherwise the URL to use.
    private static string? ApplyLedgerDecision(LinkedInOutcomeLedger ledger, string email, string canonicalUrl)
    {
        var (status, stagedUrl) = ledger.ClassifyReviewStatus(email);
        if (status == "already-declined") return null;
        if (status == "already-staged" &&
            !string.IsNullOrWhiteSpace(stagedUrl) &&
            LinkedInUrl.TryCanonicalize(stagedUrl, out var canonicalStaged, out _))
            return canonicalStaged;
        return canonicalUrl;
    }

    private static bool CanIncludeInFullBatch(
        string email,
        string canonicalUrl,
        IReadOnlyDictionary<string, SnapshotPerson> peopleByEmail)
    {
        if (!peopleByEmail.TryGetValue(email, out var person))
            return false;
        if (person.LinkedInProfileUrl is null)
            return true;
        return LinkedInUrl.TryCanonicalize(person.LinkedInProfileUrl, out var existingCanonical, out _) &&
            string.Equals(existingCanonical, canonicalUrl, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesEqual(ConfirmedMatch[] left, ConfirmedMatch[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            if (!string.Equals(left[i].Email, right[i].Email, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(left[i].LinkedInProfileUrl, right[i].LinkedInProfileUrl, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal sealed record ReviewSnapshotContext(
        string ReviewJsonPath,
        string? ReviewMarkdownPath,
        string SyncPath,
        string StateRoot,
        string ImportsRoot,
        ReviewDocument Review,
        SnapshotPeople Snapshot);

    internal static ReviewSnapshotContext LoadReviewAndSnapshot(
        string runIdOrReviewPath,
        string? syncPath,
        string? stateRoot,
        string? importsRoot)
    {
        if (string.IsNullOrWhiteSpace(runIdOrReviewPath))
            throw new ArgumentException("A run ID or review.json path is required.", nameof(runIdOrReviewPath));

        var resolvedStateRoot = Path.GetFullPath(stateRoot ?? LinkedInLookupSession.DefaultStateRoot);
        var resolvedImportsRoot = Path.GetFullPath(importsRoot ?? LinkedInLookupSession.DefaultImportsRoot);

        var (reviewJsonPath, review) = LocateAndReadReview(runIdOrReviewPath.Trim(), resolvedImportsRoot);
        var markdownCandidate = Path.Combine(Path.GetDirectoryName(reviewJsonPath)!, "review.md");
        var reviewMarkdownPath = File.Exists(markdownCandidate) ? markdownCandidate : null;

        var effectiveSyncPath = string.IsNullOrWhiteSpace(syncPath) ? review.SyncPath : syncPath.Trim();
        if (string.IsNullOrWhiteSpace(effectiveSyncPath))
            throw new InvalidOperationException("Review file does not record a synchronization path; pass --sync <path>.");

        var snapshot = WorkspaceSnapshotReader.ReadPeople(effectiveSyncPath);
        if (snapshot.WorkspaceId != review.WorkspaceId)
            throw new InvalidOperationException(
                $"Snapshot Workspace '{snapshot.WorkspaceId:D}' does not match review Workspace '{review.WorkspaceId:D}'.");

        return new ReviewSnapshotContext(
            reviewJsonPath,
            reviewMarkdownPath,
            Path.GetFullPath(effectiveSyncPath),
            resolvedStateRoot,
            resolvedImportsRoot,
            review,
            snapshot);
    }

    private static (string Path, ReviewDocument Document) LocateAndReadReview(string query, string importsRoot)
    {
        var looksLikePath = query.Contains(Path.DirectorySeparatorChar) ||
            query.Contains(Path.AltDirectorySeparatorChar) ||
            query.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(query) ||
            Directory.Exists(query);

        if (looksLikePath)
        {
            var fullPath = Path.GetFullPath(query);
            var reviewFile = Directory.Exists(fullPath)
                ? Path.Combine(fullPath, "review.json")
                : fullPath;
            if (!File.Exists(reviewFile))
                throw new FileNotFoundException($"LinkedIn review file was not found: '{reviewFile}'.", reviewFile);
            return (reviewFile, ReadAndValidateReviewFile(reviewFile));
        }

        if (!Directory.Exists(importsRoot))
            throw new FileNotFoundException($"No LinkedIn review was found for run '{query}' (imports folder does not exist).");

        var isFullGuid = Guid.TryParse(query, out var parsedGuid);
        var normalizedPrefix = query.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (!isFullGuid && (normalizedPrefix.Length < 4 || !normalizedPrefix.All(Uri.IsHexDigit)))
            throw new FileNotFoundException($"No LinkedIn review was found for '{query}'.");

        var matches = new List<(string Path, ReviewDocument Document)>();
        foreach (var dir in Directory.EnumerateDirectories(importsRoot))
        {
            var candidate = Path.Combine(dir, "review.json");
            if (!File.Exists(candidate)) continue;

            var dirName = Path.GetFileName(dir);
            var folderMatchesPrefix = isFullGuid
                ? dirName.EndsWith("-" + parsedGuid.ToString("N")[..8], StringComparison.OrdinalIgnoreCase)
                : normalizedPrefix.Length <= 8
                    ? dirName.Contains("-" + normalizedPrefix, StringComparison.OrdinalIgnoreCase)
                    : dirName.EndsWith("-" + normalizedPrefix[..8], StringComparison.OrdinalIgnoreCase);

            ReviewDocument doc;
            try
            {
                doc = ReadAndValidateReviewFile(candidate);
            }
            catch (Exception) when (!folderMatchesPrefix)
            {
                // Ignore unrelated corrupt folders unless they match the requested run ID.
                continue;
            }

            var idMatches = isFullGuid
                ? doc.RunId == parsedGuid
                : doc.RunId.ToString("N").StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase);
            if (idMatches)
                matches.Add((candidate, doc));
        }

        if (matches.Count == 0)
            throw new FileNotFoundException($"No LinkedIn review was found for run '{query}'.");
        if (matches.Count > 1)
            throw new InvalidOperationException(
                $"Run identifier '{query}' matched {matches.Count} reviews; pass the full run ID or exact review.json path.");
        return matches[0];
    }

    private static ReviewDocument ReadAndValidateReviewFile(string reviewFile)
    {
        var doc = JsonSerializer.Deserialize<ReviewDocument>(File.ReadAllBytes(reviewFile), LinkedInLookupSession.Json)
            ?? throw new FormatException("LinkedIn review file is empty.");
        if (doc.SchemaVersion != 1)
            throw new FormatException($"Unsupported LinkedIn review schema version '{doc.SchemaVersion}'; expected 1.");
        if (doc.RunId == Guid.Empty || doc.WorkspaceId == Guid.Empty || doc.SnapshotRevision == Guid.Empty)
            throw new FormatException("LinkedIn review file is missing a valid runId, workspaceId, or snapshotRevision.");
        if (string.IsNullOrWhiteSpace(doc.SyncPath))
            throw new FormatException("LinkedIn review file is missing syncPath.");
        if (doc.Summary is null)
            throw new FormatException("LinkedIn review file is missing summary.");
        if (doc.Items is null || doc.Items.Count == 0)
            throw new FormatException("LinkedIn review file contains no review items.");

        var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in doc.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Email))
                throw new FormatException("LinkedIn review file contains an item without an email.");
            if (!seenEmails.Add(item.Email))
                throw new FormatException($"LinkedIn review file contains duplicate entries for '{item.Email}'.");
            if (item.Outcome is not ("ambiguous" or "no-match"))
                throw new FormatException($"LinkedIn review item '{item.Email}' has invalid outcome '{item.Outcome}'.");
            if (item.Candidates is null)
                throw new FormatException($"LinkedIn review item '{item.Email}' is missing candidates.");
            var seenIndices = new HashSet<int>();
            foreach (var candidate in item.Candidates)
            {
                if (candidate is null || candidate.Index < 1 || !seenIndices.Add(candidate.Index))
                    throw new FormatException($"LinkedIn review item '{item.Email}' has an invalid or duplicate candidate index.");
                if (!LinkedInUrl.TryCanonicalize(candidate.CanonicalUrl, out _, out var urlError))
                    throw new FormatException($"LinkedIn review item '{item.Email}' candidate #{candidate.Index} has an invalid URL: {urlError}");
            }
        }
        return doc;
    }
}
