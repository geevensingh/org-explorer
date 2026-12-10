using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrgExplorer.OrgExport;

public sealed partial class ExportSession
{
    public sealed record CollectionJob(string JobId, string JobFile, string JobSha256, string[] DirectoryIds,
        string State, string? Worker = null, DateTimeOffset? AssignedAt = null, DateTimeOffset? CompletedAt = null)
    {
        public JobHandoff[] Handoffs { get; init; } = [];
    }
    public sealed record JobHandoff(DateTimeOffset RecordedAt, string PreviousWorker, string Worker, string Reason);
    public sealed record JobLease(string JobId, string JobFile, string WorkerFolder, int People,
        string Worker, DateTimeOffset AssignedAt);
    public sealed record JobDispatch(JobLease? Job, string? Blocker, DateTimeOffset? RetryAt = null);
    public sealed record PreparedSource(SourceClaim Claim, CaptureRequest? Request, string? DescriptorFile, string? TicketFile)
    {
        public string? CaptureFile => TicketFile is null ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(TicketFile)!, "capture.json");
    }
    public sealed record ProfileDraft(Dictionary<string, Field> Fields, string[]? Warnings = null, string[]? EvidenceFiles = null);
    public sealed record ProfileDraftBatchItem(string DirectoryId, Dictionary<string, Field> Fields,
        string[]? Warnings = null, string[]? EvidenceFiles = null);

    public static int JobBatchSize(int peopleCount)
        => peopleCount >= 1000 ? 48 : peopleCount >= 500 ? 32 : 16;

    public JobDispatch NextJob(string worker)
    {
        Require(!string.IsNullOrWhiteSpace(worker), "A fresh worker name is required.");
        var collection = Complete();
        return WithSources<JobDispatch>(ledger =>
        {
            var retryAt = ledger.Reads.SelectMany(SourceAttempts).Max(attempt => attempt.RetryAt);
            if (ledger.StopReason is not null) return new(null, ledger.StopReason, retryAt);
            if (retryAt > sourceClock.GetUtcNow()) return new(null, "Wait for the recorded source-wide retry deadline.", retryAt);
            Require(collection.People.All(person => ledger.Reads.Any(read => read.Kind == "structured"
                && read.Target == PhotoPath(person.Id) && read.AccountedFor)),
                "Finish or account for every retained Person's photo metadata before dispatching enrichment jobs.");
            EnsureCollectionJobs(ledger, collection);
            if (ledger.CollectionJobs.Any(job => job.State == "assigned" && job.Worker == worker))
                return new(null, "This worker already owns a job; resume it rather than launching a duplicate.");
            if (ledger.CollectionJobs.Count(job => job.State == "assigned") >= run.WorkerLimit)
                return new(null, "The configured worker slots are occupied; await a completion or an explicit stopped-worker handoff.");
            var pending = ledger.CollectionJobs.FirstOrDefault(job => job.State == "pending");
            if (pending is null) return new(null, "No undispatched jobs remain; settle assigned jobs, then publish.");
            var assigned = pending with { State = "assigned", Worker = worker, AssignedAt = sourceClock.GetUtcNow() };
            ledger.CollectionJobs[ledger.CollectionJobs.IndexOf(pending)] = assigned;
            return new(Lease(assigned), null);
        });
    }

    private CollectionJob[] CreateJobFiles(Collection collection)
        => collection.People.Chunk(JobBatchSize(collection.People.Length)).Select(group =>
        {
            var relative = "workers\\" + group[0].Id + ".json";
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(group, Json) + "\n");
            Immutable(Within(relative), bytes);
            return new CollectionJob(group[0].Id, relative, Hash(bytes), group.Select(person => person.Id).ToArray(), "pending");
        }).ToArray();

    private void EnsureCollectionJobs(SourceLedger ledger, Collection collection)
    {
        if (ledger.CollectionJobs.Count == 0)
        {
            ledger.CollectionJobs.AddRange(CreateJobFiles(collection));
            return;
        }
        var expectedIds = collection.People.Select(person => person.Id).ToArray();
        var recordedIds = ledger.CollectionJobs.SelectMany(job => job.DirectoryIds).ToArray();
        Require(recordedIds.SequenceEqual(expectedIds)
            && ledger.CollectionJobs.All(job => File.Exists(Within(job.JobFile))
                && Hash(File.ReadAllBytes(Within(job.JobFile))) == job.JobSha256),
            "The verified population changed after dispatch; preserve original assignments rather than retargeting them.");
    }

    private JobLease Lease(CollectionJob job)
    {
        Require(Hash(File.ReadAllBytes(Within(job.JobFile))) == job.JobSha256, "The assigned job file changed.");
        var folder = Within("workers\\job-" + job.JobId);
        Directory.CreateDirectory(folder);
        return new(job.JobId, Within(job.JobFile), folder, job.DirectoryIds.Length,
            job.Worker ?? throw new InvalidOperationException("The job has no owner."),
            job.AssignedAt ?? throw new InvalidOperationException("The assignment time is missing."));
    }

    public JobLease ResumeJob(string jobId, string worker, string reason)
    {
        Require(!string.IsNullOrWhiteSpace(worker) && !string.IsNullOrWhiteSpace(reason),
            "Record the replacement worker and proof that the original worker stopped.");
        return WithSources(ledger =>
        {
            var job = ledger.CollectionJobs.SingleOrDefault(job => job.JobId == jobId)
                ?? throw new InvalidOperationException("The assigned job is not in this run.");
            Require(job.State == "assigned" && job.Worker is not null && job.Worker != worker,
                "Reassign only an unfinished job to a distinct fresh worker.");
            Require(!ledger.CollectionJobs.Any(other => other.State == "assigned" && other.Worker == worker),
                "The replacement worker already owns a job.");
            Require(!ledger.Reads.Any(read => read.State == "active" && AffectsJob(read, job)),
                "Capture/finish or explicitly interrupt stopped source work before reassigning its job.");
            var resumed = job with
            {
                Worker = worker,
                Handoffs = [.. job.Handoffs, new(sourceClock.GetUtcNow(), job.Worker!, worker, reason)]
            };
            ledger.CollectionJobs[ledger.CollectionJobs.IndexOf(job)] = resumed;
            return Lease(resumed);
        });
    }

    private static bool AffectsJob(SourceRead read, CollectionJob job)
        => read.Kind == "profile" ? job.DirectoryIds.Contains(read.Target)
            : job.DirectoryIds.Any(id => read.Target.StartsWith("/users/" + id + "/", StringComparison.Ordinal)
                || read.Target.StartsWith("/users/" + id + "?", StringComparison.Ordinal));

    private static void RequireJobSource(SourceLedger sources, string worker, string kind, string[] targets)
    {
        var assigned = sources.CollectionJobs.SingleOrDefault(job => job.State == "assigned" && job.Worker == worker);
        if (kind is "profile" or "photo")
        {
            Require(assigned is not null, "Obtain this worker's current disjoint job before claiming enrichment reads.");
            Require(targets.All(target => assigned!.DirectoryIds.Contains(kind == "profile" ? target : target.Split('/')[2])),
                "Enrichment requests must stay within the worker's assigned job.");
        }
        else Require(assigned is null, "Only the coordinator collects structured directory and metadata reads.");
    }

    private sealed class ObservationOwnershipException(string message, Exception inner) : InvalidOperationException(message, inner);

    private static void RequireObservationOwner(SourceLedger sources, string? worker, string[] ids)
    {
        if (sources.CollectionJobs.Count == 0) return;
        try { RequireJobSource(sources, worker ?? "", "profile", ids); }
        catch (InvalidOperationException error) { throw new ObservationOwnershipException(error.Message, error); }
    }

    public object FinishJob(string worker, string jobId)
    {
        var collection = Complete();
        return WithSources(ledger =>
        {
            var job = ledger.CollectionJobs.SingleOrDefault(job => job.JobId == jobId)
                ?? throw new InvalidOperationException("The assigned job is not in this run.");
            Require(job.State == "assigned" && job.Worker == worker, "Only the current job owner can finish it; stale handoffs cannot complete.");
            Require(!ledger.Reads.Any(read => read.State == "active" && AffectsJob(read, job)), "Settle all source calls affecting this job first.");
            Require(Hash(File.ReadAllBytes(Within(job.JobFile))) == job.JobSha256, "The assigned job file changed.");
            foreach (var id in job.DirectoryIds)
            {
                var person = collection.People.Single(person => person.Id == id);
                var profile = ledger.Reads.SingleOrDefault(read => read.Kind == "profile" && read.Target == id);
                Require(profile is not null && profile.AccountedFor, "Profile lookup is not accounted for: " + id);
                if (profile!.State == "completed")
                {
                    var observation = Read<Observation>(Within("profiles\\" + id + ".json"));
                    CheckObservation(observation, person);
                    Require(observation.Error is null, "A failed observation cannot complete this job.");
                    foreach (var evidence in observation.EvidenceFiles) Require(File.Exists(Within(evidence)), "Profile evidence is missing.");
                }
                RequireJobPhoto(ledger, id);
            }
            var errors = Within("profile-errors");
            if (Directory.Exists(errors))
                Require(!Directory.GetFiles(errors, "*.json").Select(Read<ProfileFailure>)
                    .Any(failure => failure.DirectoryId is null || job.DirectoryIds.Contains(failure.DirectoryId)),
                    "Correct unresolved observation inputs before completing this job.");
            ledger.CollectionJobs[ledger.CollectionJobs.IndexOf(job)] = job with { State = "complete", CompletedAt = sourceClock.GetUtcNow() };
            return new { jobId, people = job.DirectoryIds.Length, completedJobs = ledger.CollectionJobs.Count(job => job.State == "complete") };
        });
    }

    private void RequireJobPhoto(SourceLedger ledger, string id)
    {
        var metadata = ledger.Reads.SingleOrDefault(read => read.Kind == "structured" && read.Target == PhotoPath(id));
        Require(metadata is not null && metadata.AccountedFor, "Photo metadata is not accounted for: " + id);
        if (metadata is not null && IsEnrichmentUnavailable(metadata)) return;
        var response = PhotoMetadata(id);
        if (NoPhoto(response)) return;
        Success(response, "Photo metadata");
        var binary = ledger.Reads.SingleOrDefault(read => read.Kind == "photo" && read.Target == $"/users/{id}/photo/$value");
        if (binary is not null && (IsEnrichmentUnavailable(binary) || IsPhotoOmitted(binary))) return;
        var photo = Read<PhotoEvidence>(Within("photos\\" + id + ".json"));
        Require(photo.DirectoryId == id && photo.Etag == Text(response["data"]!.AsObject(), "@odata.mediaEtag"), "Photo metadata changed.");
        if (!photo.Reused) RequireCompletedSource(ledger, "photo", $"/users/{id}/photo/$value");
        var bytes = File.ReadAllBytes(Within(photo.PhotoPath));
        Require(bytes.Length == photo.SizeBytes && Hash(bytes) == photo.Sha256, "Photo changed after collection.");
    }

    public PreparedSource PrepareSource(string worker, string kind, string targetsFile, string toolName,
        string eventsFile, string? agentId = null)
    {
        Require(!string.IsNullOrWhiteSpace(worker), "A source worker identity is required.");
        Require(!string.IsNullOrWhiteSpace(toolName), "Supply the exact tool name from the current configured WorkIQ definitions.");
        Require(agentId is null || !string.IsNullOrWhiteSpace(agentId), "Use the actual native worker identity, not an empty scope.");
        var requested = Read<string[]>(targetsFile);
        Require(requested.All(target => !string.IsNullOrWhiteSpace(target)), "Supply an array of nonempty source targets.");
        var targets = requested.Select(target => SourceTarget(kind, target)).ToArray();
        var maximum = kind switch { "structured" => StructuredBatchLimit, "profile" => 4, "photo" => 1,
            _ => throw new ArgumentException("Expected structured, profile or photo source reads.") };
        Require(targets.Length is > 0 && targets.Length <= maximum, $"This host uses at most {maximum} {kind} targets per request.");
        Require(targets.Distinct(StringComparer.Ordinal).Count() == targets.Length, "Duplicate source targets.");
        eventsFile = System.IO.Path.GetFullPath(eventsFile);
        Local(eventsFile);
        using (var stream = OpenEvents(eventsFile))
        {
            if (stream.Length > 0)
            {
                stream.Position = stream.Length - 1;
                Require(stream.ReadByte() == '\n', "Wait for the final event record before preparing a source request.");
            }
        }
        if (kind is "profile" or "photo")
        {
            Require(agentId is not null || run.WorkerLimit == 1 || worker == "coordinator",
                "Supply the native worker's runtime agentId; a missing descriptor scope is not proof worker capture is unavailable.");
        }
        if (kind == "profile") WarmComplete();
        return WithSources(ledger =>
        {
            RequireJobSource(ledger, worker, kind, targets);
            var claim = ClaimSourceInLedger(ledger, worker, kind, targets);
            if (claim.ClaimId is null) return new PreparedSource(claim, null, null, null);
            JsonObject arguments;
            if (kind == "structured") arguments = new() { ["entityUrls"] = JsonSerializer.SerializeToNode(claim.Targets, Json) };
            else if (kind == "photo") arguments = new() { ["path"] = claim.Targets.Single() };
            else
            {
                var people = Complete().People.ToDictionary(person => person.Id);
                var identities = string.Join("\n", claim.Targets.Select(id => $"directoryId={id}; email={people[id].Email}"));
                arguments = new()
                {
                    ["query"] = "Find indexed M365 People work-profile evidence for these exact identities:\n" + identities
                        + "\nReturn each identity's current_position.company.office_location and company.address state/country, actual citations and uncertainty. Do not infer geography from a Manager or remote status.",
                    ["strategy"] = "grounding", ["capabilities"] = new JsonArray(new JsonObject { ["name"] = "People" })
                };
            }
            var request = new CaptureRequest(toolName, arguments, agentId, ClaimId: claim.ClaimId);
            var ticket = CreateCaptureTicket(eventsFile, request);
            BindCaptureTicketInLedger(ledger, claim.ClaimId.Value, request, ticket);
            var directory = Within("requests");
            Directory.CreateDirectory(directory);
            var descriptor = System.IO.Path.Combine(directory, claim.ClaimId + ".json");
            Immutable(descriptor, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n"));
            return new PreparedSource(claim, request, descriptor, ticket);
        });
    }

    public PreparedSource PrepareNextSource(string worker, string phase, string toolName, string eventsFile, string? agentId = null)
    {
        Require(!string.IsNullOrWhiteSpace(worker), "A coordinator or worker name is required.");
        Require(!string.IsNullOrWhiteSpace(toolName), "Supply the exact currently configured WorkIQ tool name.");
        var sources = SourceStatus();
        var collection = phase == "directory" ? Plan() : Complete();
        var kind = phase switch
        {
            "directory" or "metadata" => "structured", "profile" => "profile", "photo" => "photo",
            _ => throw new ArgumentException("Expected directory, metadata, profile or photo phase.")
        };
        bool Pending(string target) => !sources.Reads.Any(read => read.Kind == kind && read.Target == target
            && (read.AccountedFor || read.State == "active"));
        string[] targets;
        if (phase == "directory") targets = DirectoryWork(collection, sources).Where(Pending).Take(StructuredBatchLimit).ToArray();
        else if (phase == "metadata") targets = collection.People.Select(person => PhotoPath(person.Id))
            .Where(Pending).Take(StructuredBatchLimit).ToArray();
        else
        {
            var job = sources.CollectionJobs.SingleOrDefault(job => job.State == "assigned" && job.Worker == worker)
                ?? throw new InvalidOperationException("Obtain this worker's disjoint job before preparing enrichment.");
            if (phase == "profile") targets = job.DirectoryIds.Where(Pending).Take(4).ToArray();
            else
            {
                foreach (var id in job.DirectoryIds) ReusePhoto(id, sources);
                targets = job.DirectoryIds.Where(id =>
                    !File.Exists(Within("photos\\" + id + ".json"))
                    && !sources.Reads.Any(read => read.Kind == "structured" && read.Target == PhotoPath(id)
                        && IsEnrichmentUnavailable(read))
                    && !NoPhoto(PhotoMetadata(id)))
                    .Select(id => $"/users/{id}/photo/$value").Where(Pending).Take(1).ToArray();
            }
        }
        if (targets.Length == 0)
            return new(new(null, kind, worker, [], sources.StopReason
                ?? "No lookup remains in this phase; materialize retained results and finish the job rather than repeating source reads."),
                null, null, null);
        var directory = Within("requests");
        Directory.CreateDirectory(directory);
        var file = System.IO.Path.Combine(directory, Hash(Encoding.UTF8.GetBytes(worker + "\n" + phase)) + ".targets.json");
        Save(file, targets);
        return PrepareSource(worker, kind, file, toolName, eventsFile, agentId);
    }

    public object FinishCapturedSource(string ticketFile)
    {
        var captured = Capture(ticketFile);
        var ticket = Read<CaptureTicket>(ticketFile);
        var claimId = ticket.Request.ClaimId
            ?? throw new InvalidOperationException("Use a prepared claim-bound capture for automatic source completion.");
        var sources = SourceStatus();
        var reads = sources.Reads.Where(read => read.Attempts.LastOrDefault()?.ClaimId == claimId).ToArray();
        Require(reads.Length > 0, "The original source claim is missing or superseded; preserve newer source work.");
        Require(reads[0].Kind is "structured" or "photo",
            "Profile retrieval needs explicit per-identity outcomes; use capture and source-finish for that semantic association.");
        var response = Read<JsonObject>(captured.ResponseFile);
        SourceResult[] results;
        if (reads[0].Kind == "structured")
        {
            var targets = Read<string[]>(captured.RequestsFile!);
            var responses = response["results"]!.AsArray();
            results = targets.Select((target, index) => new SourceResult(target, responses[index]!.DeepClone().AsObject())).ToArray();
        }
        else results = [new(ticket.Request.Arguments["path"]!.GetValue<string>(), response)];
        Require(reads.Select(read => read.Target).SequenceEqual(results.Select(result => result.Target)),
            "Materialize only the complete original claim; superseded source attempts cannot replace newer results.");
        var resultFile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ticketFile)!, "source-results.json");
        Immutable(resultFile, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(results, Json) + "\n"));
        SourceCompletion completion;
        if (reads.All(read => read.State == "active")) completion = FinishSource(claimId, resultFile);
        else
        {
            Require(reads.All(read => read.Attempts[^1].FinishedAt is not null && read.Attempts[^1].ResultFile is not null
                && JsonNode.DeepEquals(SavedSourceResponse(read, read.Attempts[^1]),
                    results.Single(result => result.Target == read.Target).Response)),
                "Resume materialization only from the claim's unchanged completed source outcomes.");
            completion = new(sources.BatchId, claimId, reads, sources.RecoveryConsumed, sources.StopReason);
        }
        var observedAt = Read<JsonObject>(captured.StartFile)["timestamp"]!.GetValue<DateTimeOffset>();
        object? materialized = null;
        if (reads[0].Kind == "structured") Ingest(captured.RequestsFile!, captured.ResponseFile, (claimId, observedAt));
        else if (completion.Reads.Single().State == "completed")
            materialized = Photo(reads.Single().Target.Split('/')[2], captured.ResponseFile, observedAt);
        return new { capture = captured, source = completion, materialized };
    }

    public object RecordProfileDraft(string id, string captureFile, string draftFile, string? worker = null)
    {
        id = SourceTarget("profile", id);
        captureFile = System.IO.Path.GetFullPath(captureFile);
        Require(captureFile.StartsWith(path + "\\captures\\", StringComparison.OrdinalIgnoreCase)
            && System.IO.Path.GetFileName(captureFile) == "capture.json", "Use this run's completed capture.json.");
        var captured = Read<CapturedResult>(captureFile);
        var ticketFile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(captureFile)!, "ticket.json");
        var ticket = Read<CaptureTicket>(ticketFile);
        RequireCaptureBinding(ticketFile, ticket, active: false);
        WarmComplete();
        return WithSources(sources =>
        {
            RequireObservationOwner(sources, worker, [id]);
            var source = sources.Reads.SingleOrDefault(read => read.Kind == "profile" && read.Target == id);
            Require(source is not null && source.State == "completed" && source.Attempts[^1].ClaimId == ticket.Request.ClaimId,
                "Record an observation only from that identity's latest completed profile lookup.");
            Require(ticket.Request.Arguments["strategy"]?.GetValue<string>() == "grounding",
                "A profile observation requires a grounding request.");
            var person = Complete().People.Single(person => person.Id == id);
            var started = Read<JsonObject>(captured.StartFile);
            var observedAt = DateTimeOffset.Parse(Text(started, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.None);
            var draft = Read<ProfileDraft>(draftFile);
            var observation = new Observation(id, person.Email, draft.Fields,
                [captured.ResponseFile, .. draft.EvidenceFiles ?? []], draft.Warnings ?? [], null, observedAt);
            var directory = Within("workers\\observations");
            Directory.CreateDirectory(directory);
            var input = System.IO.Path.Combine(directory, id + ".json");
            Save(input, observation);
            return Profile(id, input, sources, worker);
        });
    }

    public ProfileBatchResult RecordProfileDraftBatch(string captureFile, string batchDraftFile, string? worker = null)
    {
        captureFile = System.IO.Path.GetFullPath(captureFile);
        Require(captureFile.StartsWith(path + "\\captures\\", StringComparison.OrdinalIgnoreCase)
            && System.IO.Path.GetFileName(captureFile) == "capture.json", "Use this run's completed capture.json.");
        var captured = Read<CapturedResult>(captureFile);
        var ticketFile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(captureFile)!, "ticket.json");
        var ticket = Read<CaptureTicket>(ticketFile);
        RequireCaptureBinding(ticketFile, ticket, active: false);
        Require(ticket.Request.Arguments["strategy"]?.GetValue<string>() == "grounding",
            "A profile observation requires a grounding request.");
        var drafts = Read<ProfileDraftBatchItem[]>(batchDraftFile);
        if (drafts.Length == 0) return new ProfileBatchResult(0, 0, []);
        var started = Read<JsonObject>(captured.StartFile);
        var observedAt = DateTimeOffset.Parse(Text(started, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.None);
        WarmComplete();
        return WithSources(sources =>
        {
            RequireObservationOwner(sources, worker, []);
            var people = Complete().People.ToDictionary(person => person.Id, StringComparer.OrdinalIgnoreCase);
            var directory = Within("workers\\observations");
            Directory.CreateDirectory(directory);
            var errors = System.IO.Path.Combine(path, "profile-errors");
            var items = new ProfileOutcome[drafts.Length];
            for (var index = 0; index < drafts.Length; index++)
            {
                var draft = drafts[index];
                string? normalizedId = null;
                var key = Hash(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(batchDraftFile).ToUpperInvariant() + "#" + index));
                var unidentifiedError = System.IO.Path.Combine(errors, "unidentified-" + key + ".json");
                var input = System.IO.Path.Combine(directory, "batch-" + index + ".json");
                try
                {
                    if (draft is null) throw new InvalidOperationException("A batch draft item cannot be null.");
                    normalizedId = SourceTarget("profile", draft.DirectoryId);
                    RequireObservationOwner(sources, worker, [normalizedId]);
                    var source = sources.Reads.SingleOrDefault(read => read.Kind == "profile" && read.Target == normalizedId);
                    Require(source is not null && source.State == "completed" && source.Attempts[^1].ClaimId == ticket.Request.ClaimId,
                        "Record an observation only from that identity's latest completed profile lookup.");
                    Require(people.TryGetValue(normalizedId, out var person), "Assigned directory identity was not found.");
                    var observation = new Observation(normalizedId, person!.Email, draft.Fields,
                        [captured.ResponseFile, .. draft.EvidenceFiles ?? []], draft.Warnings ?? [], null, observedAt);
                    input = System.IO.Path.Combine(directory, normalizedId + ".json");
                    Save(input, observation);
                    items[index] = RecordProfile(index, normalizedId, input, sources, worker);
                    if (items[index].Recorded && File.Exists(unidentifiedError)) File.Delete(unidentifiedError);
                }
                catch (Exception error) when (error is not ObservationOwnershipException && error is (ArgumentException or InvalidOperationException
                    or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or FormatException))
                {
                    Local(errors);
                    Directory.CreateDirectory(errors);
                    var failureFile = System.IO.Path.Combine(errors, (normalizedId ?? "unidentified") + "-" + key + ".json");
                    Save(failureFile, new ProfileFailure(batchDraftFile, normalizedId, observedAt, error.Message));
                    items[index] = new ProfileOutcome(index, batchDraftFile, normalizedId ?? draft?.DirectoryId, false, error.Message);
                }
            }
            var succeeded = items.Count(item => item.Recorded);
            return new ProfileBatchResult(succeeded, items.Length - succeeded, items);
        });
    }

    public object CaptureSummary(string captureFile)
    {
        captureFile = System.IO.Path.GetFullPath(captureFile);
        Require(captureFile.StartsWith(path + "\\captures\\", StringComparison.OrdinalIgnoreCase)
            && System.IO.Path.GetFileName(captureFile) == "capture.json", "Use this run's completed capture.json.");
        var captured = Read<CapturedResult>(captureFile);
        var ticketFile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(captureFile)!, "ticket.json");
        var ticket = Read<CaptureTicket>(ticketFile);
        RequireCaptureBinding(ticketFile, ticket, active: false);
        var sources = SourceStatus();
        var claimedReads = ticket.Request.ClaimId is { } claimId
            ? sources.Reads.Where(read => read.Attempts.Any(attempt => attempt.ClaimId == claimId)).ToArray()
            : [];
        var kind = claimedReads.Length > 0 ? claimedReads[0].Kind
            : ticket.Request.Arguments["strategy"]?.GetValue<string>() == "grounding" ? "profile" : "unknown";
        var byId = kind == "profile" ? Complete().People.ToDictionary(person => person.Id, StringComparer.OrdinalIgnoreCase) : null;
        var targets = claimedReads.Select(read =>
        {
            if (byId is not null && byId.TryGetValue(read.Target, out var person))
                return (object)new
                {
                    directoryId = person.Id, email = person.Email, displayName = person.Name,
                    officeLocation = Text(person.Directory, "officeLocation"),
                    city = Text(person.Directory, "city"), state = Text(person.Directory, "state"),
                    country = Text(person.Directory, "country")
                };
            return new { target = read.Target };
        }).ToArray();

        var responseNode = Read<JsonNode>(captured.ResponseFile);
        var responseObj = responseNode as JsonObject;
        string? callError = null;
        SourceResult[]? suggestedFailureOutcomes = null;
        if (responseObj is not null)
        {
            var stoppedReason = responseObj["stoppedReason"]?.GetValue<string>();
            var hasError = !captured.ToolSucceeded
                || responseObj["error"] is not null
                || responseObj["errorCode"] is not null
                || string.Equals(stoppedReason, "error", StringComparison.OrdinalIgnoreCase);
            if (hasError)
            {
                var outcome = SourceOutcome(kind, claimedReads.FirstOrDefault()?.Target ?? "", responseObj);
                callError = outcome.Error ?? responseObj["errorCode"]?.GetValue<string>()
                    ?? responseObj["message"]?.GetValue<string>() ?? "Source tool returned an error.";
                if (claimedReads.Length > 0)
                {
                    var normalizedError = responseObj.DeepClone().AsObject();
                    if (normalizedError["error"] is null)
                        normalizedError["error"] = new JsonObject
                        {
                            ["code"] = normalizedError["errorCode"]?.DeepClone() ?? JsonValue.Create("SourceError"),
                            ["message"] = JsonValue.Create(callError)
                        };
                    suggestedFailureOutcomes = claimedReads
                        .Select(read => new SourceResult(read.Target, normalizedError.DeepClone().AsObject())).ToArray();
                }
            }
        }

        const int maxExcerptChars = 2400;
        var hits = new List<object>();
        if (responseObj is not null)
        {
            var topMarkdown = OptionalJsonText(responseObj, "markdown");
            var arrays = new[] { "results", "retrievalHits", "hits" };
            foreach (var arrayName in arrays)
            {
                if (responseObj[arrayName] is not JsonArray array) continue;
                foreach (var entry in array.OfType<JsonObject>())
                {
                    var text = OptionalJsonText(entry, "markdown")
                        ?? OptionalJsonText(entry, "extract")
                        ?? OptionalJsonText(entry, "summary")
                        ?? OptionalJsonText(entry, "content");
                    var truncated = text is not null && text.Length > maxExcerptChars;
                    var excerpt = truncated ? text![..maxExcerptChars] : text;
                    hits.Add(new
                    {
                        source = arrayName,
                        id = OptionalJsonText(entry, "id") ?? OptionalJsonText(entry, "directoryId"),
                        title = OptionalJsonText(entry, "title") ?? OptionalJsonText(entry, "displayName"),
                        email = OptionalJsonText(entry, "email") ?? OptionalJsonText(entry, "mail") ?? OptionalJsonText(entry, "userPrincipalName"),
                        url = OptionalJsonText(entry, "url") ?? OptionalJsonText(entry, "webUrl"),
                        officeLocation = OptionalJsonText(entry, "officeLocation"),
                        address = entry["address"] ?? entry["current_position"]?["company"]?["address"],
                        metadata = entry["metadata"],
                        excerpt,
                        truncated
                    });
                }
            }
            if (hits.Count == 0 && !string.IsNullOrWhiteSpace(topMarkdown))
            {
                var truncated = topMarkdown.Length > maxExcerptChars;
                hits.Add(new
                {
                    source = "markdown",
                    excerpt = truncated ? topMarkdown[..maxExcerptChars] : topMarkdown,
                    truncated
                });
            }
        }

        return new
        {
            claimId = ticket.Request.ClaimId,
            captured.ToolCallId,
            captured.ToolSucceeded,
            captureFile,
            captured.ResponseFile,
            callError,
            suggestedFailureOutcomes,
            targets,
            hitCount = hits.Count,
            hits
        };
    }

    private static string? OptionalJsonText(JsonObject obj, string name)
        => obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public object Status()
    {
        var collection = Plan();
        var sources = SourceStatus();
        var now = sourceClock.GetUtcNow();
        var retryAt = sources.Reads.SelectMany(SourceAttempts).Max(attempt => attempt.RetryAt);
        var active = sources.Reads.Where(read => read.State == "active").ToArray();
        var completed = sources.CollectionJobs.Where(job => job.State == "complete").ToArray();
        var sample = completed.OrderByDescending(job => job.CompletedAt).Take(8).ToArray();
        var elapsed = sample.Length == 0 ? 0 : (sample.Max(job => job.CompletedAt)!.Value - sample.Min(job => job.AssignedAt)!.Value).TotalHours;
        var rate = elapsed > 0 ? sample.Sum(job => job.DirectoryIds.Length) / elapsed : (double?)null;
        var pendingMetadata = collection.People.Where(person => !sources.Reads.Any(read => read.Kind == "structured"
            && read.Target == PhotoPath(person.Id) && read.AccountedFor)).Select(person => PhotoPath(person.Id)).ToArray();
        var failures = sources.Reads.Where(read => !read.AccountedFor && read.State == "failed").ToArray();
        var inputErrors = Directory.Exists(Within("profile-errors")) ? Directory.GetFiles(Within("profile-errors"), "*.json").Length : 0;
        var phase = sources.StopReason is not null ? "stopped" : retryAt > now ? "wait"
            : collection.Pending.Length > 0 || collection.Errors.Length > 0 ? "directory"
            : pendingMetadata.Length > 0 ? "photo-metadata"
            : sources.CollectionJobs.Count == 0 || completed.Length != sources.CollectionJobs.Count ? "enrichment"
            : active.Length > 0 ? "settle" : failures.Length > 0 || inputErrors > 0 ? "blocked" : "publish";
        return new
        {
            stateVersion = CollectorStateVersion, runPath = path,
            policy = sources.BestEffortEnrichment is null ? "strict" : "best-effort", phase,
            people = collection.People.Length, workerLimit = run.WorkerLimit,
            jobs = new { total = sources.CollectionJobs.Count, completed = completed.Length,
                assigned = sources.CollectionJobs.Count(job => job.State == "assigned"),
                pending = sources.CollectionJobs.Count(job => job.State == "pending") },
            profiles = new
            {
                completed = sources.Reads.Count(read => read.Kind == "profile" && read.State == "completed"),
                unavailable = sources.Reads.Count(read => read.Kind == "profile" && IsEnrichmentUnavailable(read)),
                observations = Directory.GetFiles(Within("profiles"), "*.json").Length, inputErrors
            },
            photos = new
            {
                materialized = Directory.GetFiles(Within("photos"), "*.json").Length,
                confirmedAbsent = collection.Receipts.Values.Count(receipt => receipt.Path.Split('?')[0].EndsWith("/photo", StringComparison.Ordinal)
                    && NoPhoto(receipt.Response)),
                unavailable = sources.Reads.Where(read => read.Kind != "profile" && IsEnrichmentUnavailable(read))
                    .Select(read => read.Target.Split('/')[2]).Distinct().Count(), pendingMetadata = pendingMetadata.Length
            },
            directory = new { pending = collection.Pending.Length, errors = collection.Errors.Length },
            activeClaims = active.Select(read => read.Attempts[^1].ClaimId).Distinct().Count(),
            retryAt = retryAt > now ? retryAt : null, sourceFailures = failures.Length, sources.StopReason,
            directoryWork = DirectoryWork(collection, sources).Take(StructuredBatchLimit).ToArray(),
            metadataWork = pendingMetadata.Take(StructuredBatchLimit).ToArray(),
            observedPeoplePerHour = rate,
            estimatedRemainingMinutes = rate is > 0 ? (collection.People.Length - completed.Sum(job => job.DirectoryIds.Length)) / rate * 60 : null,
            estimateBasis = sample.Length == 0 ? "Await the first completed sample; no completion-time promise."
                : "Approximation from recent assigned-to-completed job windows; assumes the observed rate continues.",
            createdWith = run.Collector, currentCollector = CurrentCollector()
        };
    }

    private static IEnumerable<string> DirectoryWork(Collection collection, SourceLedger sources)
        => collection.Pending.Concat(sources.Reads.Where(read => read.Kind == "structured"
                && !IsOptionalSource(read) && read.State == "failed" && read.RecoveryEligible)
            .Select(read => read.Target)).Distinct(StringComparer.Ordinal)
            .Where(target => !sources.Reads.Any(read => read.Kind == "structured" && read.Target == target
                && (read.AccountedFor || read.State == "active"
                    || read.State == "failed" && (!read.RecoveryEligible || read.Attempts.Count >= 2))));
}
