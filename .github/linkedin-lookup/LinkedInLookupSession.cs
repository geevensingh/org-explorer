using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrgExplorer.Workflow;

namespace OrgExplorer.LinkedInLookup;

public sealed record TargetPerson(
    string Email,
    string? DirectoryName,
    string? PreferredName,
    string? Alias,
    string? JobTitle,
    string? Department,
    string? OfficeState,
    string? OfficeCountry,
    string? ManagerEmail,
    bool Archived,
    string CategoryId,
    string? ExpectedEmployer,
    string SearchUrl,
    IReadOnlyList<string> FallbackSearchUrls);

public sealed record SkippedExistingPerson(
    string Email,
    string DisplayLabel,
    string ExistingLinkedInUrl);

public sealed record TargetMatchOption(
    string Email,
    string DisplayLabel,
    string? JobTitle,
    string? OfficeState,
    bool Archived);

public sealed record UnresolvedTarget(
    string Query,
    string Reason,
    IReadOnlyList<TargetMatchOption> Matches);

public sealed record StartRunResult(
    string? RunPath,
    Guid BatchId,
    Guid WorkspaceId,
    Guid SnapshotRevision,
    IReadOnlyList<TargetPerson> Targets,
    IReadOnlyList<SkippedExistingPerson> SkippedExisting,
    IReadOnlyList<UnresolvedTarget> UnresolvedTargets,
    int SkippedArchivedCount = 0,
    int SkippedVendorCount = 0,
    int SkippedCooldownCount = 0,
    int RemainingInSubtree = 0);

public sealed record ConfirmedMatch(string Email, string LinkedInProfileUrl, string Source);

public sealed record NextNavigationResult(
    bool Allowed,
    bool Stopped,
    string? StopReason,
    int WaitMilliseconds,
    DateTimeOffset? NextAllowedAt,
    TargetPerson? Target);

public sealed record HardStopResult(bool Stopped, string? Reason);

public sealed record PublishResult(
    string? ImportPath,
    Guid BatchId,
    int MatchedCount,
    int AmbiguousCount,
    int NoMatchCount,
    int DeclinedCount,
    int SkippedExistingCount,
    string CompletionReason,
    string? StopReason,
    IReadOnlyList<ConfirmedMatch> Matches,
    int SkippedArchivedCount = 0,
    int SkippedVendorCount = 0,
    int SkippedCooldownCount = 0,
    int RemainingInSubtree = 0,
    string? ReviewMarkdownPath = null,
    string? ReviewJsonPath = null,
    IReadOnlyList<string>? Warnings = null);

public sealed class LinkedInLookupSession : IDisposable
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> TwoPartPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "com.au", "net.au", "org.au",
        "co.nz", "co.jp", "co.in", "com.br", "com.mx", "com.sg", "com.cn", "co.za", "co.kr"
    };

    private sealed record RunState(
        Guid BatchId,
        string Mode,
        string Producer,
        Guid WorkspaceId,
        Guid SnapshotRevision,
        string SyncPath,
        string StateRoot,
        string ImportsRoot,
        DateTimeOffset StartedAt,
        TargetPerson[] Targets,
        SkippedExistingPerson[] SkippedExisting,
        UnresolvedTarget[] UnresolvedTargets,
        int SkippedArchivedCount,
        int SkippedVendorCount,
        int SkippedCooldownCount,
        int DeferredByLimitCount,
        Dictionary<string, string> ExistingSnapshotUrls,
        SnapshotBaselinePerson[] SnapshotBaseline,
        Dictionary<string, ConfirmedMatch> ConfirmedMatches,
        Dictionary<string, CandidateEvaluationResult> Evaluations,
        HashSet<string> AmbiguousEmails,
        HashSet<string> NoMatchEmails,
        HashSet<string> DeclinedEmails,
        Dictionary<string, DateTimeOffset> DecidedAt,
        bool Recheck,
        string? StopReason,
        DateTimeOffset? LastNavigationAt,
        DateTimeOffset? NextAllowedNavigationAt,
        Dictionary<string, int>? NoMatchSearches = null);

    internal sealed record SnapshotBaselinePerson(
        string Email,
        string DisplayName,
        string? ManagerEmail,
        bool Archived,
        string? LinkedInProfileUrl,
        string? PreferredName = null);

    private readonly string path;
    private readonly TimeProvider clock;
    private readonly FileStream lease;
    private RunState state;
    private bool finished;

    private LinkedInLookupSession(string path, RunState state, FileStream lease, TimeProvider clock) =>
        (this.path, this.state, this.lease, this.clock) = (path, state, lease, clock);

    public static string DefaultStateRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrgExplorer", "LinkedInLookup");

    public static string DefaultImportsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrgExplorer", "Imports");

    public static StartRunResult StartPersonRun(
        string syncPath,
        IReadOnlyList<string> targets,
        string? companyOverride = null,
        string? stateRoot = null,
        string? importsRoot = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(syncPath))
            throw new ArgumentException("An explicit --sync path is required.", nameof(syncPath));
        if (targets is null || targets.Count == 0 || targets.All(string.IsNullOrWhiteSpace))
            throw new ArgumentException("At least one target Person is required.", nameof(targets));
        var clock = timeProvider ?? TimeProvider.System;
        var snapshot = WorkspaceSnapshotReader.ReadPeople(syncPath);
        var resolvedStateRoot = Path.GetFullPath(stateRoot ?? DefaultStateRoot);
        var resolvedImportsRoot = Path.GetFullPath(importsRoot ?? DefaultImportsRoot);
        LoadAndReconcileLedger(resolvedStateRoot, snapshot);

        var eligible = new List<TargetPerson>();
        var skippedExisting = new List<SkippedExistingPerson>();
        var unresolved = new List<UnresolvedTarget>();
        var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawQuery in targets)
        {
            var query = rawQuery?.Trim() ?? "";
            if (query.Length == 0) continue;
            var matches = ResolveQuery(snapshot.People, query);
            if (matches.Count == 0)
            {
                unresolved.Add(new(query, "not-found", []));
                continue;
            }
            if (matches.Count > 1)
            {
                unresolved.Add(new(query, "ambiguous", matches.Select(person => new TargetMatchOption(
                    person.Email, FormatLabel(person), person.JobTitle, person.OfficeState, person.Archived)).ToArray()));
                continue;
            }
            var person = matches[0];
            if (!seenEmails.Add(person.Email)) continue;
            if (person.LinkedInProfileUrl is not null)
            {
                skippedExisting.Add(new(person.Email, FormatLabel(person), person.LinkedInProfileUrl));
                continue;
            }
            eligible.Add(BuildTargetPerson(person, companyOverride));
        }

        return CreateStagedRun(
            mode: "person",
            producer: "org-explorer-find-linkedin-person",
            snapshot: snapshot,
            syncPath: syncPath,
            stateRoot: resolvedStateRoot,
            importsRoot: resolvedImportsRoot,
            targets: eligible.ToArray(),
            skippedExisting: skippedExisting.ToArray(),
            unresolvedTargets: unresolved.ToArray(),
            skippedArchivedCount: 0,
            skippedVendorCount: 0,
            skippedCooldownCount: 0,
            deferredByLimitCount: 0,
            clock: clock,
            // An explicitly requested lookup supersedes an earlier decline, like --recheck.
            recheck: true);
    }

    public static StartRunResult StartOrgRun(
        string syncPath,
        string rootTarget,
        int limit = 25,
        string? companyOverride = null,
        bool includeVendors = false,
        bool recheck = false,
        string? stateRoot = null,
        string? importsRoot = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(syncPath))
            throw new ArgumentException("An explicit --sync path is required.", nameof(syncPath));
        if (string.IsNullOrWhiteSpace(rootTarget))
            throw new ArgumentException("An active Manager target is required for /find-linkedin-org.", nameof(rootTarget));
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), "The --limit cap must be at least 1.");

        var clock = timeProvider ?? TimeProvider.System;
        var snapshot = WorkspaceSnapshotReader.ReadPeople(syncPath);
        var resolvedStateRoot = Path.GetFullPath(stateRoot ?? DefaultStateRoot);
        var resolvedImportsRoot = Path.GetFullPath(importsRoot ?? DefaultImportsRoot);
        var ledger = LoadAndReconcileLedger(resolvedStateRoot, snapshot);
        var now = clock.GetUtcNow();

        var query = rootTarget.Trim();
        var rootMatches = ResolveQuery(snapshot.People, query);
        if (rootMatches.Count == 0)
        {
            return CreateStagedRun(
                "org", "org-explorer-find-linkedin-org", snapshot, syncPath, resolvedStateRoot, resolvedImportsRoot,
                [], [], [new(query, "not-found", [])], 0, 0, 0, 0, clock, recheck);
        }
        if (rootMatches.Count > 1)
        {
            var options = rootMatches.Select(person => new TargetMatchOption(
                person.Email, FormatLabel(person), person.JobTitle, person.OfficeState, person.Archived)).ToArray();
            return CreateStagedRun(
                "org", "org-explorer-find-linkedin-org", snapshot, syncPath, resolvedStateRoot, resolvedImportsRoot,
                [], [], [new(query, "ambiguous", options)], 0, 0, 0, 0, clock, recheck);
        }

        var root = rootMatches[0];
        if (root.Archived)
            throw new InvalidOperationException(
                $"'{FormatLabel(root)}' ({root.Email}) is an Archived person and cannot be a Reporting subtree root. " +
                "Use /find-linkedin-person to look up an Archived person individually.");

        var reportsByManager = new Dictionary<string, List<SnapshotPerson>>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in snapshot.People)
        {
            if (person.ManagerEmail is null) continue;
            if (!reportsByManager.TryGetValue(person.ManagerEmail, out var list))
            {
                list = [];
                reportsByManager[person.ManagerEmail] = list;
            }
            list.Add(person);
        }
        foreach (var list in reportsByManager.Values)
            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Email, b.Email));

        var queue = new Queue<SnapshotPerson>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.Email };
        queue.Enqueue(root);

        var allEligible = new List<TargetPerson>();
        var skippedExisting = new List<SkippedExistingPerson>();
        var skippedArchived = 0;
        var skippedVendor = 0;
        var skippedCooldown = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.Archived)
            {
                skippedArchived++;
                continue;
            }

            if (reportsByManager.TryGetValue(current.Email, out var directReports))
            {
                foreach (var report in directReports)
                {
                    if (visited.Add(report.Email))
                        queue.Enqueue(report);
                }
            }

            if (current.LinkedInProfileUrl is not null)
            {
                skippedExisting.Add(new(current.Email, FormatLabel(current), current.LinkedInProfileUrl));
                continue;
            }
            if (!includeVendors && current.Category == PersonCategories.Vendor)
            {
                skippedVendor++;
                continue;
            }
            if (!recheck && ledger.IsSuppressedForOrg(current.Email, now))
            {
                skippedCooldown++;
                continue;
            }

            allEligible.Add(BuildTargetPerson(current, companyOverride));
        }

        var selectedTargets = allEligible.Take(limit).ToArray();
        var deferredByLimit = Math.Max(0, allEligible.Count - selectedTargets.Length);

        return CreateStagedRun(
            mode: "org",
            producer: "org-explorer-find-linkedin-org",
            snapshot: snapshot,
            syncPath: syncPath,
            stateRoot: resolvedStateRoot,
            importsRoot: resolvedImportsRoot,
            targets: selectedTargets,
            skippedExisting: skippedExisting.ToArray(),
            unresolvedTargets: [],
            skippedArchivedCount: skippedArchived,
            skippedVendorCount: skippedVendor,
            skippedCooldownCount: skippedCooldown,
            deferredByLimitCount: deferredByLimit,
            clock: clock,
            recheck: recheck);
    }

    private static TargetPerson BuildTargetPerson(SnapshotPerson person, string? companyOverride)
    {
        var employer = string.IsNullOrWhiteSpace(companyOverride)
            ? InferEmployerFromEmail(person.Email)
            : companyOverride.Trim();
        var (searchUrl, fallbackSearchUrls) = BuildSearchUrls(person, employer);
        return new TargetPerson(
            person.Email,
            person.DirectoryName,
            person.PreferredName,
            person.Alias,
            person.JobTitle,
            person.Department,
            person.OfficeState,
            person.OfficeCountry,
            person.ManagerEmail,
            person.Archived,
            person.Category.Id,
            employer,
            searchUrl,
            Array.AsReadOnly(fallbackSearchUrls));
    }

    private static StartRunResult CreateStagedRun(
        string mode,
        string producer,
        SnapshotPeople snapshot,
        string syncPath,
        string stateRoot,
        string importsRoot,
        TargetPerson[] targets,
        SkippedExistingPerson[] skippedExisting,
        UnresolvedTarget[] unresolvedTargets,
        int skippedArchivedCount,
        int skippedVendorCount,
        int skippedCooldownCount,
        int deferredByLimitCount,
        TimeProvider clock,
        bool recheck)
    {
        ExpireOrphanedRuns(stateRoot, clock.GetUtcNow());
        // A run with nothing to search is reported but never persisted.
        if (targets.Length == 0)
            return new StartRunResult(
                null,
                Guid.Empty,
                snapshot.WorkspaceId,
                snapshot.Revision,
                [],
                Array.AsReadOnly(skippedExisting),
                Array.AsReadOnly(unresolvedTargets),
                skippedArchivedCount,
                skippedVendorCount,
                skippedCooldownCount,
                deferredByLimitCount);

        var (baseline, existingUrls) = BuildSnapshotBaseline(snapshot);

        var batchId = Guid.NewGuid();
        var runPath = Path.Combine(stateRoot, ".staging", batchId.ToString("D"));
        Directory.CreateDirectory(runPath);
        var initialState = new RunState(
            batchId,
            mode,
            producer,
            snapshot.WorkspaceId,
            snapshot.Revision,
            Path.GetFullPath(syncPath),
            stateRoot,
            importsRoot,
            clock.GetUtcNow(),
            targets,
            skippedExisting,
            unresolvedTargets,
            skippedArchivedCount,
            skippedVendorCount,
            skippedCooldownCount,
            deferredByLimitCount,
            existingUrls,
            baseline,
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase),
            recheck,
            null,
            null,
            null,
            new(StringComparer.OrdinalIgnoreCase));
        WriteJson(Path.Combine(runPath, "state.json"), initialState);
        using (new FileStream(Path.Combine(runPath, ".lease"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }

        return new StartRunResult(
            runPath,
            batchId,
            snapshot.WorkspaceId,
            snapshot.Revision,
            Array.AsReadOnly(initialState.Targets),
            Array.AsReadOnly(initialState.SkippedExisting),
            Array.AsReadOnly(initialState.UnresolvedTargets),
            skippedArchivedCount,
            skippedVendorCount,
            skippedCooldownCount,
            deferredByLimitCount);
    }

    public static LinkedInLookupSession Open(string? runPath, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(runPath))
            throw new ArgumentException("A staging run path is required.", nameof(runPath));
        var fullPath = Path.GetFullPath(runPath);
        var stateFile = Path.Combine(fullPath, "state.json");
        if (!File.Exists(stateFile))
            throw new FileNotFoundException(
                "LinkedIn lookup run state was not found; the run may have been published, abandoned, or expired.", stateFile);
        var lease = new FileStream(Path.Combine(fullPath, ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(Path.Combine(fullPath, ".sealed")))
                throw new InvalidOperationException("This LinkedIn lookup run has already been published or abandoned.");
            var loaded = JsonSerializer.Deserialize<RunState>(File.ReadAllBytes(stateFile), Json)
                ?? throw new FormatException("LinkedIn lookup run state is empty.");
            loaded = loaded with
            {
                ExistingSnapshotUrls = new(loaded.ExistingSnapshotUrls, StringComparer.OrdinalIgnoreCase),
                ConfirmedMatches = new(loaded.ConfirmedMatches, StringComparer.OrdinalIgnoreCase),
                Evaluations = new(loaded.Evaluations ?? [], StringComparer.OrdinalIgnoreCase),
                AmbiguousEmails = new(loaded.AmbiguousEmails, StringComparer.OrdinalIgnoreCase),
                NoMatchEmails = new(loaded.NoMatchEmails, StringComparer.OrdinalIgnoreCase),
                DeclinedEmails = new(loaded.DeclinedEmails, StringComparer.OrdinalIgnoreCase),
                DecidedAt = new(loaded.DecidedAt ?? [], StringComparer.OrdinalIgnoreCase),
                NoMatchSearches = new(loaded.NoMatchSearches ?? [], StringComparer.OrdinalIgnoreCase)
            };
            return new LinkedInLookupSession(fullPath, loaded, lease, timeProvider ?? TimeProvider.System);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public NextNavigationResult PrepareNextNavigation(string? email = null)
    {
        if (state.StopReason is not null)
            return new(false, true, state.StopReason, 0, null, null);
        var nextTarget = email is not null
            ? FindTarget(email)
            : state.Targets.FirstOrDefault(target => !IsEvaluated(target.Email));
        if (nextTarget is null)
            return new(false, false, null, 0, null, null);
        var now = clock.GetUtcNow();
        if (EffectiveNextAllowedAt(now) is { } nextAllowed && now < nextAllowed)
        {
            var waitMs = (int)Math.Ceiling((nextAllowed - now).TotalMilliseconds);
            return new(false, false, null, waitMs, nextAllowed, nextTarget);
        }
        return new(true, false, null, 0, now, nextTarget);
    }

    // Repeats the wait until navigation is allowed, the run stops, or no target remains;
    // another run of the same account can extend the shared deadline while this one waits.
    public async Task<NextNavigationResult> WaitForNextNavigationAsync(
        string? email = null, CancellationToken cancellationToken = default)
    {
        var next = PrepareNextNavigation(email);
        while (!next.Allowed && !next.Stopped && next.Target is not null && next.WaitMilliseconds > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(next.WaitMilliseconds), clock, cancellationToken).ConfigureAwait(false);
            next = PrepareNextNavigation(email);
        }
        return next;
    }

    public DateTimeOffset RecordNavigation(string? account = null)
    {
        EnsureNotSealed();
        if (state.StopReason is not null)
            throw new InvalidOperationException("LinkedIn lookup run is halted: " + state.StopReason);
        var accountKey = BindAccount(account);
        var now = clock.GetUtcNow();
        var delayMs = Random.Shared.Next(4_000, 10_001);
        var nextAllowed = now.AddMilliseconds(delayMs);
        if (accountKey is not null)
            nextAllowed = LinkedInNavigationPacing.Record(state.StateRoot, accountKey, nextAllowed, now);
        state = state with { LastNavigationAt = now, NextAllowedNavigationAt = nextAllowed };
        SaveState();
        return nextAllowed;
    }

    // The later of this run's own deadline and the one shared with other runs of its account.
    private DateTimeOffset? EffectiveNextAllowedAt(DateTimeOffset now)
    {
        var own = state.NextAllowedNavigationAt;
        var shared = PacingAccountKey() is { } accountKey
            ? LinkedInNavigationPacing.ReadNextAllowed(state.StateRoot, accountKey, now)
            : null;
        return own is null || shared > own ? shared : own;
    }

    private string? PacingAccountKey() => LinkedInNavigationPacing.ReadBoundAccountKey(path);

    private string? BindAccount(string? account)
    {
        var bound = PacingAccountKey();
        if (account is null) return bound;
        var accountKey = LinkedInNavigationPacing.AccountKey(account)
            ?? throw new ArgumentException("A signed-in LinkedIn account identity cannot be blank.", nameof(account));
        if (bound is not null && bound != accountKey)
            throw new InvalidOperationException("This LinkedIn lookup run is bound to a different signed-in LinkedIn account.");
        if (bound is null)
            LinkedInNavigationPacing.BindAccount(path, accountKey);
        return accountKey;
    }

    public HardStopResult CheckPageForHardStop(string? pageUrl, string? pageText, int? httpStatusCode = null)
    {
        var reason = LinkedInHardStopDetector.Detect(pageUrl, pageText, httpStatusCode);
        if (reason is null) return new(false, null);
        return RecordHardStop(reason);
    }

    private void EnsureNotSealed()
    {
        if (finished || File.Exists(Path.Combine(path, ".sealed")))
            throw new InvalidOperationException("This LinkedIn lookup run has already been published or abandoned.");
    }

    public HardStopResult RecordHardStop(string reason)
    {
        EnsureNotSealed();
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A non-empty hard-stop reason is required.", nameof(reason));
        state = state with { StopReason = reason.Trim() };
        SaveState();
        return new(true, state.StopReason);
    }

    public ConfirmedMatch ConfirmSelection(string email, string rawUrl)
    {
        EnsureNotSealed();
        var target = FindTarget(email);
        if (!LinkedInUrl.TryCanonicalize(rawUrl, out var canonical, out var error))
            throw new FormatException(error);
        var ownedUrls = BuildOwnedUrlMap();
        EnsureUrlAvailable(ownedUrls, canonical, target.Email);
        var confirmed = new ConfirmedMatch(target.Email, canonical, "user-confirmed");
        ClearOutcome(target.Email);
        state.ConfirmedMatches[target.Email] = confirmed;
        MarkDecided(target.Email);
        SaveState();
        return confirmed;
    }

    public void DeclinePerson(string email)
    {
        EnsureNotSealed();
        var target = FindTarget(email);
        ClearOutcome(target.Email);
        state.DeclinedEmails.Add(target.Email);
        MarkDecided(target.Email);
        SaveState();
    }

    public CandidateEvaluationResult EvaluateCandidates(string email, IReadOnlyList<LinkedInCandidate> candidates)
    {
        EnsureNotSealed();
        var target = FindTarget(email);
        var ownedUrls = BuildOwnedUrlMap();
        var workspaceNames = BuildWorkspaceColleagueNames(target.Email);
        var evaluation = LinkedInMatcher.Evaluate(target, candidates ?? [], ownedUrls, workspaceNames);

        // A first no-match is provisional until the primary search and every fallback search have been evaluated,
        // so an interrupted fallback leaves the Person unsearched instead of recording a cooldown.
        if (evaluation.Outcome == "no-match" && !IsEvaluated(target.Email))
        {
            var searches = state.NoMatchSearches!.GetValueOrDefault(target.Email) + 1;
            var remaining = 1 + target.FallbackSearchUrls.Count - searches;
            if (remaining > 0)
            {
                state.NoMatchSearches![target.Email] = searches;
                SaveState();
                return evaluation with { RemainingSearches = remaining };
            }
        }

        ClearOutcome(target.Email);
        state.Evaluations[target.Email] = evaluation;

        switch (evaluation.Outcome)
        {
            case "matched":
                state.ConfirmedMatches[target.Email] = new(target.Email, evaluation.CanonicalUrl!, "high-confidence");
                break;
            case "ambiguous":
                state.AmbiguousEmails.Add(target.Email);
                break;
            case "no-match":
                state.NoMatchEmails.Add(target.Email);
                break;
        }
        MarkDecided(target.Email);
        SaveState();
        return evaluation;
    }

    public PublishResult Publish()
    {
        EnsureNotSealed();
        var matches = state.ConfirmedMatches.Values
            .OrderBy(match => match.Email, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unsearchedTargets = state.Targets.Count(target => !IsEvaluated(target.Email));
        var remainingInSubtree = state.DeferredByLimitCount + unsearchedTargets;
        var completionReason = state.StopReason is not null
            ? "stopped-on-challenge"
            : state.DeferredByLimitCount > 0 ? "limit-reached" : "complete";
        var reviewItems = state.Mode == "org" ? BuildReviewItems() : [];

        var published = LinkedInOutcomeLedger.WithWorkspaceLock(state.StateRoot, state.WorkspaceId, ledger =>
        {
            EnsureNotSealed();
            // Duplicates are checked against the snapshot and this run only; a collision with another run's
            // unapplied export is caught at the user's Import preview.
            var ownedUrls = new Dictionary<string, string>(state.ExistingSnapshotUrls, StringComparer.OrdinalIgnoreCase);
            foreach (var match in matches)
            {
                EnsureUrlAvailable(ownedUrls, match.LinkedInProfileUrl, match.Email);
                ownedUrls[match.LinkedInProfileUrl] = match.Email;
            }

            var now = clock.GetUtcNow();
            string? stagingExport = null;
            if (matches.Length > 0 || reviewItems.Length > 0)
                stagingExport = StageOutputs(matches, reviewItems, completionReason, remainingInSubtree, now);

            string? importPath = null;
            string? reviewMarkdownPath = null;
            string? reviewJsonPath = null;
            if (stagingExport is not null)
            {
                // The export is moved first: a failed move throws before any outcome is recorded.
                var exportFolder = MoveToImmutableExportFolder(
                    stagingExport, state.ImportsRoot, state.Mode, state.BatchId, now);
                importPath = matches.Length > 0 ? Path.Combine(exportFolder, "updates.json") : null;
                reviewMarkdownPath = reviewItems.Length > 0 ? Path.Combine(exportFolder, "review.md") : null;
                reviewJsonPath = reviewItems.Length > 0 ? Path.Combine(exportFolder, "review.json") : null;
            }

            var warnings = new List<string>();
            try
            {
                UpdateOutcomeLedger(ledger, matches, now);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                warnings.Add(LedgerSaveWarning(error));
            }

            File.WriteAllText(Path.Combine(path, ".sealed"), now.ToString("O", CultureInfo.InvariantCulture));
            return new PublishResult(
                importPath,
                state.BatchId,
                matches.Length,
                state.AmbiguousEmails.Count,
                state.NoMatchEmails.Count,
                state.DeclinedEmails.Count,
                state.SkippedExisting.Length,
                completionReason,
                state.StopReason,
                Array.AsReadOnly(matches),
                state.SkippedArchivedCount,
                state.SkippedVendorCount,
                state.SkippedCooldownCount,
                remainingInSubtree,
                reviewMarkdownPath,
                reviewJsonPath,
                warnings.Count > 0 ? warnings.ToArray() : null);
        });
        Finish();
        return published;
    }

    // Discards the run without recording any outcome.
    public void Abandon() => Finish();

    // Releases the lease before deleting the run's state, which cannot be removed while the lease is held.
    private void Finish()
    {
        finished = true;
        lease.Dispose();
        DeleteRunState(path);
    }

    private static void DeleteRunState(string runPath)
    {
        try { Directory.Delete(runPath, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static string LedgerSaveWarning(Exception error) =>
        $"The local outcome ledger could not be saved ({error.Message}); these People may be searched again.";

    internal static readonly TimeSpan OrphanedRunLifetime = TimeSpan.FromDays(7);

    // Deletes abandoned run state (for example from a session that ended without publishing or abandoning).
    private static void ExpireOrphanedRuns(string stateRoot, DateTimeOffset now)
    {
        var staging = Path.Combine(stateRoot, ".staging");
        if (!Directory.Exists(staging)) return;
        foreach (var runDirectory in Directory.EnumerateDirectories(staging))
        {
            if (ReadRunStartedAt(runDirectory) is { } startedAt && now - startedAt > OrphanedRunLifetime && !IsRunOpen(runDirectory))
                DeleteRunState(runDirectory);
        }
    }

    private static DateTimeOffset? ReadRunStartedAt(string runDirectory)
    {
        var stateFile = Path.Combine(runDirectory, "state.json");
        if (!File.Exists(stateFile)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(stateFile));
            if (document.RootElement.TryGetProperty("startedAt", out var started) && started.TryGetDateTimeOffset(out var startedAt))
                return startedAt;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
        return new DateTimeOffset(Directory.GetLastWriteTimeUtc(runDirectory), TimeSpan.Zero);
    }

    private static bool IsRunOpen(string runDirectory)
    {
        try
        {
            using var held = new FileStream(
                Path.Combine(runDirectory, ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private ReviewItem[] BuildReviewItems()
    {
        var items = new List<ReviewItem>();
        foreach (var target in state.Targets.OrderBy(t => t.Email, StringComparer.OrdinalIgnoreCase))
        {
            var outcome = state.AmbiguousEmails.Contains(target.Email)
                ? "ambiguous"
                : state.NoMatchEmails.Contains(target.Email) ? "no-match" : null;
            if (outcome is null) continue;
            state.Evaluations.TryGetValue(target.Email, out var eval);
            items.Add(new ReviewItem(
                target.Email,
                FormatTargetLabel(target),
                target.DirectoryName,
                target.PreferredName,
                target.JobTitle,
                target.Department,
                target.OfficeState,
                target.OfficeCountry,
                target.ExpectedEmployer,
                outcome,
                eval?.Reason ?? (outcome == "ambiguous" ? "Ambiguous LinkedIn candidates." : "No LinkedIn match found."),
                eval?.Candidates ?? [],
                target.SearchUrl,
                target.FallbackSearchUrls,
                eval?.Warnings));
        }
        return items.ToArray();
    }

    private string StageOutputs(
        ConfirmedMatch[] matches,
        ReviewItem[] reviewItems,
        string completionReason,
        int remainingInSubtree,
        DateTimeOffset now)
    {
        var observedAt = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var stagingExport = Path.Combine(path, "export");
        if (Directory.Exists(stagingExport)) Directory.Delete(stagingExport, recursive: true);
        Directory.CreateDirectory(stagingExport);

        if (matches.Length > 0)
        {
            var candidateFile = Path.Combine(stagingExport, "updates.json");
            WriteAndValidateUpdatesJson(
                candidateFile, state.BatchId, observedAt, state.Producer, matches, state.SnapshotBaseline, clock);
        }

        if (reviewItems.Length > 0)
        {
            var summary = new ReviewSummary(
                matches.Length,
                state.AmbiguousEmails.Count,
                state.NoMatchEmails.Count,
                state.DeclinedEmails.Count,
                state.SkippedExisting.Length,
                state.SkippedArchivedCount,
                state.SkippedVendorCount,
                state.SkippedCooldownCount,
                remainingInSubtree);
            var reviewDoc = new ReviewDocument(
                1,
                state.BatchId,
                state.WorkspaceId,
                state.SnapshotRevision,
                state.SyncPath,
                now,
                completionReason,
                state.StopReason,
                summary,
                Array.AsReadOnly(reviewItems));
            WriteJson(Path.Combine(stagingExport, "review.json"), reviewDoc);
            File.WriteAllText(Path.Combine(stagingExport, "review.md"), LinkedInReviewReport.RenderMarkdown(reviewDoc), Encoding.UTF8);
        }

        return stagingExport;
    }

    internal static string ExportFolderPath(string importsRoot, string label, Guid batchId, DateTimeOffset now)
    {
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return Path.Combine(importsRoot, $"{stamp}-linkedin-{label}-{batchId.ToString("N")[..8]}");
    }

    internal static string MoveToImmutableExportFolder(
        string stagingDir, string importsRoot, string label, Guid batchId, DateTimeOffset now)
    {
        Directory.CreateDirectory(importsRoot);
        var exportFolder = ExportFolderPath(importsRoot, label, batchId, now);
        Directory.Move(stagingDir, exportFolder);
        return exportFolder;
    }

    internal static void EnsureUrlAvailable(
        IReadOnlyDictionary<string, string> ownedUrls, string canonicalUrl, string targetEmail)
    {
        if (ownedUrls.TryGetValue(canonicalUrl, out var existingOwner) &&
            !string.Equals(existingOwner, targetEmail, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Canonical LinkedIn URL {canonicalUrl} is already assigned to {existingOwner}.");
    }

    private static readonly JsonSerializerOptions ExplicitNullJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    internal static (SnapshotBaselinePerson[] Baseline, Dictionary<string, string> ExistingUrls) BuildSnapshotBaseline(
        SnapshotPeople snapshot)
    {
        var existingUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var baseline = new SnapshotBaselinePerson[snapshot.People.Count];
        for (var i = 0; i < snapshot.People.Count; i++)
        {
            var person = snapshot.People[i];
            baseline[i] = new(
                person.Email,
                person.DirectoryName ?? person.PreferredName ?? person.Email,
                person.ManagerEmail,
                person.Archived,
                person.LinkedInProfileUrl,
                person.PreferredName);
            if (person.LinkedInProfileUrl is not null)
            {
                var key = LinkedInUrl.TryCanonicalize(person.LinkedInProfileUrl, out var canonical, out _)
                    ? canonical
                    : person.LinkedInProfileUrl;
                existingUrls[key] = person.Email;
            }
        }
        return (baseline, existingUrls);
    }

    internal static void WriteAndValidateUpdatesJson(
        string candidateUpdatesPath,
        Guid batchId,
        string observedAt,
        string producer,
        IReadOnlyList<ConfirmedMatch> matches,
        IReadOnlyList<SnapshotBaselinePerson> baseline,
        TimeProvider clock)
    {
        var payload = new
        {
            schemaVersion = 1,
            batchId = batchId.ToString("D"),
            observedAt,
            producer,
            people = matches.Select(match => new
            {
                email = match.Email,
                linkedInProfileUrl = match.LinkedInProfileUrl
            }).ToArray()
        };
        WriteJson(candidateUpdatesPath, payload);
        ValidateThroughWorkflowPreview(candidateUpdatesPath, observedAt, baseline, clock);
    }

    internal static void ValidateThroughWorkflowPreview(
        string candidateUpdatesPath,
        string observedAt,
        IReadOnlyList<SnapshotBaselinePerson> baseline,
        TimeProvider clock)
    {
        using var app = ApplicationWorkflow.CreateInMemory(timeProvider: clock);
        if (!app.OpenWorkspace("linkedin-lookup-validation"))
            throw new InvalidOperationException("Failed to initialize in-memory validation Workspace: " + app.Status);
        var baselinePayload = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            batchId = Guid.NewGuid().ToString("D"),
            observedAt,
            producer = "linkedin-lookup-validation-baseline",
            people = baseline.Select(person => new
            {
                email = person.Email,
                displayName = person.DisplayName,
                managerEmail = person.ManagerEmail,
                archived = person.Archived,
                linkedInProfileUrl = person.LinkedInProfileUrl
            }).ToArray()
        }, ExplicitNullJson);
        var seedPreview = app.PreviewImport(baselinePayload);
        if (!seedPreview.CanApply || !app.ApplyImport(seedPreview.Id))
            throw new InvalidOperationException("Failed to seed validation preview baseline: " +
                string.Join("; ", seedPreview.Errors.Append(app.Status)));

        var preview = app.PreviewImportFile(candidateUpdatesPath);
        if (!preview.CanApply || preview.Errors.Count > 0)
            throw new InvalidOperationException("Published updates.json failed Org explorer Import preview validation: " +
                string.Join("; ", preview.Errors));
    }

    public void Dispose() => lease.Dispose();

    private TargetPerson FindTarget(string email) =>
        state.Targets.FirstOrDefault(target => string.Equals(target.Email, email, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"'{email}' is not an eligible target in this LinkedIn lookup run.", nameof(email));

    private HashSet<string> BuildWorkspaceColleagueNames(string excludeEmail)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var person in state.SnapshotBaseline)
        {
            if (string.Equals(person.Email, excludeEmail, StringComparison.OrdinalIgnoreCase)) continue;
            var cleaned = CleanDirectoryName(person.DisplayName);
            var normalizedDir = LinkedInMatcher.NormalizeText(cleaned);
            if (normalizedDir.Length > 0) names.Add(normalizedDir);
            if (!string.IsNullOrWhiteSpace(person.PreferredName))
            {
                var pref = CollapseWhitespace(person.PreferredName);
                var normalizedPref = LinkedInMatcher.NormalizeText(pref);
                if (normalizedPref.Contains(' '))
                    names.Add(normalizedPref);
                else if (cleaned.Length > 0)
                {
                    var dirTokens = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (dirTokens.Length >= 2)
                        names.Add(LinkedInMatcher.NormalizeText($"{pref} {dirTokens[^1]}"));
                }
            }
        }
        return names;
    }

    private Dictionary<string, string> BuildOwnedUrlMap()
    {
        var map = new Dictionary<string, string>(state.ExistingSnapshotUrls, StringComparer.OrdinalIgnoreCase);
        foreach (var match in state.ConfirmedMatches.Values)
            map.TryAdd(match.LinkedInProfileUrl, match.Email);
        return map;
    }

    internal static LinkedInOutcomeLedger LoadAndReconcileLedger(string stateRoot, SnapshotPeople snapshot) =>
        LinkedInOutcomeLedger.WithWorkspaceLock(stateRoot, snapshot.WorkspaceId, ledger =>
        {
            if (ledger.SupersedePopulated(snapshot.People))
                ledger.Save(stateRoot);
            return ledger;
        });

    private bool IsEvaluated(string email) =>
        state.ConfirmedMatches.ContainsKey(email) ||
        state.AmbiguousEmails.Contains(email) ||
        state.NoMatchEmails.Contains(email) ||
        state.DeclinedEmails.Contains(email);

    private void UpdateOutcomeLedger(LinkedInOutcomeLedger ledger, ConfirmedMatch[] matches, DateTimeOffset now)
    {
        var recordOrgOutcomes = state.Mode == "org";
        var changed = false;
        foreach (var match in matches)
            changed |= ledger.Record(
                match.Email, "staged", DecidedAt(match.Email, now),
                automatic: match.Source != "user-confirmed", state.Recheck,
                match.LinkedInProfileUrl, state.BatchId);
        if (recordOrgOutcomes)
        {
            foreach (var email in state.AmbiguousEmails)
                changed |= ledger.Record(email, "ambiguous", DecidedAt(email, now), automatic: true, state.Recheck);
            foreach (var email in state.NoMatchEmails)
                changed |= ledger.Record(email, "no-match", DecidedAt(email, now), automatic: true, state.Recheck);
        }
        foreach (var email in state.DeclinedEmails)
            changed |= ledger.Record(email, "declined", DecidedAt(email, now), automatic: false, state.Recheck);
        if (changed)
            ledger.Save(state.StateRoot);
    }

    private void MarkDecided(string email) => state.DecidedAt[email] = clock.GetUtcNow();

    private DateTimeOffset DecidedAt(string email, DateTimeOffset fallback) =>
        state.DecidedAt.TryGetValue(email, out var decidedAt) ? decidedAt : fallback;

    private void ClearOutcome(string email)
    {
        state.ConfirmedMatches.Remove(email);
        state.Evaluations.Remove(email);
        state.AmbiguousEmails.Remove(email);
        state.NoMatchEmails.Remove(email);
        state.DeclinedEmails.Remove(email);
        state.NoMatchSearches!.Remove(email);
    }

    private void SaveState() => WriteJson(Path.Combine(path, "state.json"), state);

    private static List<SnapshotPerson> ResolveQuery(IReadOnlyList<SnapshotPerson> people, string query)
    {
        var byEmail = people.Where(person => string.Equals(person.Email, query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byEmail.Count > 0) return byEmail;

        var normalizedQuery = CollapseWhitespace(query);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<SnapshotPerson>();
        foreach (var person in people)
        {
            var aliasMatch = person.Alias is not null &&
                string.Equals(person.Alias, query, StringComparison.OrdinalIgnoreCase);
            if ((aliasMatch || MatchesPersonName(person, normalizedQuery)) && seen.Add(person.Email))
                matches.Add(person);
        }
        return matches;
    }

    private static bool MatchesPersonName(SnapshotPerson person, string normalizedQuery)
    {
        if (person.PreferredName is not null &&
            string.Equals(CollapseWhitespace(person.PreferredName), normalizedQuery, StringComparison.OrdinalIgnoreCase))
            return true;
        if (person.DirectoryName is not null &&
            (string.Equals(CollapseWhitespace(person.DirectoryName), normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(CleanDirectoryName(person.DirectoryName), normalizedQuery, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (person.PreferredName is not null && person.DirectoryName is not null)
        {
            var cleaned = CleanDirectoryName(person.DirectoryName);
            var preferred = CollapseWhitespace(person.PreferredName);
            var combined = $"{preferred} ({cleaned})";
            if (string.Equals(combined, normalizedQuery, StringComparison.OrdinalIgnoreCase))
                return true;
            // Support "<PreferredName> <DirectoryLastName>" (e.g. "Priya Nair" for Preferred "Priya" + Directory "Priyanka Nair").
            var dirTokens = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!preferred.Contains(' ') && dirTokens.Length >= 2)
            {
                if (string.Equals($"{preferred} {dirTokens[^1]}", normalizedQuery, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (dirTokens.Length >= 3 &&
                    string.Equals($"{preferred} {string.Join(' ', dirTokens[1..])}", normalizedQuery, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal static string CleanDirectoryName(string? directoryName)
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
        return CollapseWhitespace(stripped.ToString());
    }

    private static string CollapseWhitespace(string text)
    {
        var result = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (result.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }
            result.Append(ch);
        }
        return result.ToString();
    }

    private static string FormatLabel(SnapshotPerson person) =>
        FormatNameLabel(person.Email, person.DirectoryName, person.PreferredName);

    private static string FormatTargetLabel(TargetPerson person) =>
        FormatNameLabel(person.Email, person.DirectoryName, person.PreferredName);

    private static string FormatNameLabel(string email, string? directoryName, string? preferredName)
    {
        if (preferredName is null) return directoryName ?? email;
        var cleaned = CleanDirectoryName(directoryName);
        if (cleaned.Length == 0 || string.Equals(cleaned, preferredName.Trim(), StringComparison.OrdinalIgnoreCase))
            return preferredName;
        return $"{preferredName} ({cleaned})";
    }

    internal static string? InferEmployerFromEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at < 0 || at == email.Length - 1) return null;
        var host = email[(at + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0) return null;
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2) return null;
        var lastTwo = $"{labels[^2]}.{labels[^1]}";
        var companyIndex = labels.Length >= 3 && TwoPartPublicSuffixes.Contains(lastTwo)
            ? labels.Length - 3
            : labels.Length - 2;
        var raw = labels[companyIndex].Replace('-', ' ').Replace('_', ' ');
        var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        return string.Join(' ', words.Select(word =>
            char.ToUpperInvariant(word[0]) + (word.Length > 1 ? word[1..] : "")));
    }

    private static (string Primary, string[] Fallbacks) BuildSearchUrls(SnapshotPerson person, string? employer)
    {
        var cleanedDirectory = CleanDirectoryName(person.DirectoryName);
        var primaryName = cleanedDirectory.Length > 0 ? cleanedDirectory : (person.PreferredName ?? person.Email);
        var employerTerm = FormatQueryTerm(employer, alwaysQuote: false);
        var primary = ToSearchUrl(FormatQueryTerm(primaryName, alwaysQuote: true) ?? person.Email, employerTerm);

        var fallbacks = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { primary };

        if (!string.IsNullOrWhiteSpace(person.PreferredName))
        {
            var preferred = CollapseWhitespace(person.PreferredName);
            string? preferredFullName = null;
            if (preferred.Contains(' '))
            {
                preferredFullName = preferred;
            }
            else if (cleanedDirectory.Length > 0)
            {
                var dirTokens = cleanedDirectory.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (dirTokens.Length >= 2)
                    preferredFullName = $"{preferred} {dirTokens[^1]}";
            }
            if (!string.IsNullOrWhiteSpace(preferredFullName) &&
                !string.Equals(preferredFullName, primaryName, StringComparison.OrdinalIgnoreCase) &&
                FormatQueryTerm(preferredFullName, alwaysQuote: true) is { } preferredTerm)
            {
                var preferredUrl = ToSearchUrl(preferredTerm, employerTerm);
                if (seen.Add(preferredUrl)) fallbacks.Add(preferredUrl);
            }
        }

        var unquotedUrl = ToSearchUrl(SanitizeQueryTerm(primaryName), employerTerm);
        if (seen.Add(unquotedUrl)) fallbacks.Add(unquotedUrl);

        return (primary, fallbacks.ToArray());
    }

    private static string ToSearchUrl(string nameTerm, string? employerTerm)
    {
        var keywords = string.IsNullOrWhiteSpace(employerTerm) ? nameTerm : $"{nameTerm} {employerTerm}";
        return "https://www.linkedin.com/search/results/people/?keywords=" + Uri.EscapeDataString(keywords);
    }

    private static string? FormatQueryTerm(string? value, bool alwaysQuote)
    {
        var clean = SanitizeQueryTerm(value);
        if (clean.Length == 0) return null;
        return alwaysQuote || clean.Contains(' ') ? $"\"{clean}\"" : clean;
    }

    private static string SanitizeQueryTerm(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : CollapseWhitespace(value.Replace("\"", ""));

    private static void WriteJson<T>(string filePath, T value) => WriteJsonAtomic(filePath, value);

    internal static void WriteJsonAtomic<T>(string filePath, T value)
    {
        var pending = filePath + "." + Guid.NewGuid().ToString("N") + ".pending";
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(true);
        }
        File.Move(pending, filePath, overwrite: true);
    }
}
