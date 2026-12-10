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
        string[]? Warnings = null, string[]? EvidenceFiles = null, string? RepairId = null);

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

    private int ResolveJobBatchSize(Collection collection)
    {
        if (collection.People.Length > 0)
        {
            var firstFile = Within("workers\\" + collection.People[0].Id + ".json");
            if (File.Exists(firstFile))
            {
                var existing = Read<Person[]>(firstFile);
                if (existing.Length > 0 && existing.Length <= collection.People.Length
                    && (existing.Length is 16 or 32 or 48 || existing.Length == collection.People.Length)
                    && existing.Select(person => person.Id)
                        .SequenceEqual(collection.People.Take(existing.Length).Select(person => person.Id)))
                    return existing.Length;
            }
        }
        return JobBatchSize(collection.People.Length);
    }

    private CollectionJob[] CreateJobFiles(Collection collection)
        => collection.People.Chunk(ResolveJobBatchSize(collection)).Select(group =>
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
        var draftNodes = Read<JsonArray>(batchDraftFile);
        if (draftNodes.Count == 0) return new ProfileBatchResult(0, 0, []);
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
            var items = new ProfileOutcome[draftNodes.Count];
            for (var index = 0; index < draftNodes.Count; index++)
            {
                var rawObj = draftNodes[index] as JsonObject;
                var rawRepairId = rawObj is null ? null : OptionalJsonText(rawObj, "repairId");
                var rawDirectoryId = rawObj is null ? null : OptionalJsonText(rawObj, "directoryId");
                string? matchedId = null;
                var bindingVerified = false;
                var repairId = !string.IsNullOrWhiteSpace(rawRepairId)
                    ? rawRepairId.Trim()
                    : System.IO.Path.GetFullPath(batchDraftFile) + "#" + index;
                var key = Hash(Encoding.UTF8.GetBytes(repairId.ToUpperInvariant()));
                var unidentifiedError = System.IO.Path.Combine(errors, "unidentified-" + key + ".json");
                try
                {
                    if (rawObj is null) throw new InvalidOperationException("A batch draft item must be a JSON object.");
                    if (!string.IsNullOrWhiteSpace(rawDirectoryId) && Guid.TryParse(rawDirectoryId, out var parsedId))
                    {
                        var candidateId = parsedId.ToString();
                        RequireObservationOwner(sources, worker, [candidateId]);
                        if (people.TryGetValue(candidateId, out var ownedPerson))
                        {
                            matchedId = ownedPerson.Id;
                            var candidateSource = sources.Reads.SingleOrDefault(read => read.Kind == "profile" && read.Target == candidateId);
                            if (candidateSource is not null && candidateSource.State == "completed"
                                && candidateSource.Attempts[^1].ClaimId == ticket.Request.ClaimId)
                                bindingVerified = true;
                        }
                    }
                    var draft = rawObj.Deserialize<ProfileDraftBatchItem>(Json)
                        ?? throw new InvalidOperationException("A batch draft item cannot be null.");
                    var normalizedId = SourceTarget("profile", draft.DirectoryId);
                    RequireObservationOwner(sources, worker, [normalizedId]);
                    Require(people.TryGetValue(normalizedId, out var person), "Assigned directory identity was not found.");
                    matchedId = person!.Id;
                    var source = sources.Reads.SingleOrDefault(read => read.Kind == "profile" && read.Target == normalizedId);
                    Require(source is not null && source.State == "completed" && source.Attempts[^1].ClaimId == ticket.Request.ClaimId,
                        "Record an observation only from that identity's latest completed profile lookup.");
                    bindingVerified = true;
                    var repairFailureFiles = new[] { unidentifiedError, System.IO.Path.Combine(errors, normalizedId + "-" + key + ".json") };
                    foreach (var repairFile in repairFailureFiles)
                    {
                        if (!File.Exists(repairFile)) continue;
                        var previous = Read<ProfileFailure>(repairFile);
                        Require(previous.ObservedAt is null || observedAt >= previous.ObservedAt,
                            "An earlier successful observation cannot resolve a newer profile failure.");
                    }
                    var observation = new Observation(normalizedId, person.Email, draft.Fields,
                        [captured.ResponseFile, .. draft.EvidenceFiles ?? []], draft.Warnings ?? [], null, observedAt);
                    var input = System.IO.Path.Combine(directory, normalizedId + ".json");
                    Save(input, observation);
                    var outcome = RecordProfile(index, normalizedId, input, sources, worker);
                    if (outcome.Recorded)
                    {
                        foreach (var repairFile in repairFailureFiles)
                            if (File.Exists(repairFile)) File.Delete(repairFile);
                    }
                    items[index] = !outcome.Recorded && File.Exists(unidentifiedError)
                        ? outcome with { InputFile = repairId }
                        : outcome;
                }
                catch (Exception error) when (error is not ObservationOwnershipException && error is (ArgumentException or InvalidOperationException
                    or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or FormatException))
                {
                    Local(errors);
                    Directory.CreateDirectory(errors);
                    var failureId = bindingVerified ? matchedId : null;
                    var failureFile = System.IO.Path.Combine(errors, (failureId ?? "unidentified") + "-" + key + ".json");
                    DateTimeOffset? failureObservedAt = bindingVerified ? observedAt : null;
                    if (bindingVerified)
                    {
                        foreach (var existing in new[] { failureFile, unidentifiedError }.Distinct(StringComparer.OrdinalIgnoreCase))
                            if (File.Exists(existing) && Read<ProfileFailure>(existing).ObservedAt is { } previous
                                && (failureObservedAt is null || previous > failureObservedAt)) failureObservedAt = previous;
                    }
                    else if (File.Exists(failureFile) && Read<ProfileFailure>(failureFile).ObservedAt is { } previous)
                    {
                        failureObservedAt = previous;
                    }
                    Save(failureFile, new ProfileFailure(repairId, failureId, failureObservedAt, error.Message));
                    if (bindingVerified && failureId is not null && File.Exists(unidentifiedError)) File.Delete(unidentifiedError);
                    items[index] = new ProfileOutcome(index, repairId, matchedId ?? rawDirectoryId, false, error.Message);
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
        var responseObj = responseNode switch
        {
            JsonObject obj => obj,
            JsonArray array => new JsonObject { ["results"] = array.DeepClone() },
            _ => null
        };
        var probeTarget = claimedReads.FirstOrDefault()?.Target ?? "";
        string? callError = null;
        var denied = false;
        var hasMixedResults = false;
        SourceResult[]? suggestedFailureOutcomes = null;
        SourceResult[]? suggestedOutcomes = null;
        var resultErrors = new List<object>();
        var fullResultErrors = new List<object>();
        var wrapperDirectHits = new List<(string Source, JsonObject Entry, string? Target, string? Id, string? Title, string? Email)>();
        (string Source, JsonObject Entry, string? Target, string? Id, string? Title, string? Email, int? Status)? rootDirectHit = null;

        const int maxExcerptChars = 2400;
        const int maxErrorChars = 600;
        const int maxStructuredFieldChars = 1000;
        const int maxStdoutHits = 25;
        const int maxStdoutErrors = 25;

        var evaluatedResults = new List<(string Source, int Index, JsonObject Entry, bool IsEnvelope,
            int? ExplicitStatus, string? Target, string? FallbackId, string? FallbackTitle, string? FallbackEmail,
            (string? Error, bool Retryable, DateTimeOffset? RetryAt, bool Denied, bool Unclassified, bool NotFound, bool InvalidDelay) Outcome)>();
        var containerNames = new[] { "results", "retrievalHits", "hits" };
        var hasAnyContainer = false;
        var singleRootTarget = (string?)null;
        var claimedTargets = claimedReads.Select(read => read.Target).ToArray();
        var emailToTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (byId is not null)
        {
            foreach (var target in claimedTargets)
            {
                if (!byId.TryGetValue(target, out var person)) continue;
                if (!string.IsNullOrWhiteSpace(person.Email)) emailToTarget[person.Email] = target;
                var mail = Text(person.Directory, "mail");
                if (mail.Length > 0) emailToTarget[mail] = target;
                var upn = Text(person.Directory, "userPrincipalName");
                if (upn.Length > 0) emailToTarget[upn] = target;
            }
        }

        if (responseObj is not null)
        {
            var resultContainers = GetChildContainers(responseObj, "", containerNames);
            hasAnyContainer = resultContainers.Count > 0;

            var topWithoutContainers = StripChildContainers(responseObj, containerNames);
            var topOutcome = SourceOutcome(kind, probeTarget, NormalizeForSourceClassification(topWithoutContainers, allowImplicit200: true));
            var wholeOutcome = SourceOutcome(kind, probeTarget, NormalizeForSourceClassification(responseObj, allowImplicit200: captured.ToolSucceeded));

            var rootTarget = MatchClaimedTarget(topWithoutContainers, claimedTargets, emailToTarget);
            singleRootTarget = rootTarget;
            var rootUnwrapped = UnwrapHitObject(topWithoutContainers);
            var (rootId, rootTitle, rootEmail) = ExtractEffectiveIdentity(topWithoutContainers, null, null, null);
            var rootStatus = SourceStatusCode(responseObj["statusCode"]);
            var rootRetryMetadata = ExtractRetryMetadata(topWithoutContainers);

            if (hasAnyContainer && topOutcome.Error is null && HasDirectHitEvidence(rootUnwrapped))
            {
                if (rootTarget is not null)
                {
                    evaluatedResults.Add(("root", 0, topWithoutContainers, rootStatus is not null, rootStatus,
                        rootTarget, null, null, null, topOutcome));
                }
                else
                {
                    rootDirectHit = ("root", topWithoutContainers, rootTarget, rootId, rootTitle, rootEmail, rootStatus);
                }
            }

            foreach (var (source, array) in resultContainers)
            {
                CollectEvaluatedResults(kind, probeTarget, source, array, claimedTargets, emailToTarget, containerNames,
                    fallbackTarget: rootTarget, fallbackId: rootId, fallbackTitle: rootTitle, fallbackEmail: rootEmail,
                    fallbackExplicitStatus: topOutcome.Error is null ? rootStatus : null,
                    inheritedRetryMetadata: rootRetryMetadata,
                    evaluatedResults, wrapperDirectHits, depth: 0);
            }

            // Single-object explicit HTTP 200 response with no container arrays (e.g. { statusCode: 200, data: { directoryId, ... } }).
            if (!hasAnyContainer && topOutcome.Error is null && rootStatus == 200)
            {
                evaluatedResults.Add(("root", 0, responseObj, true, 200, rootTarget, rootId, rootTitle, rootEmail, topOutcome));
            }

            // Positional fallback only applies to flat ordered structured batches; grounding profile queries require exact ID/email matches.
            if (kind == "structured"
                && resultContainers.Count == 1
                && resultContainers[0].Source == "results"
                && evaluatedResults.Count == claimedTargets.Length
                && evaluatedResults.All(item => item.Source == "results" && item.IsEnvelope))
            {
                var positionalMatched = new HashSet<string>(
                    evaluatedResults.Where(item => item.Target is not null).Select(item => item.Target!),
                    StringComparer.OrdinalIgnoreCase);
                for (var index = 0; index < evaluatedResults.Count; index++)
                {
                    var item = evaluatedResults[index];
                    if (item.Target is not null) continue;
                    var positionalTarget = claimedTargets[index];
                    if (positionalMatched.Add(positionalTarget))
                        evaluatedResults[index] = item with { Target = positionalTarget };
                }
            }

            foreach (var item in evaluatedResults.Where(item => item.Outcome.Error is not null))
            {
                var normalizedFailure = NormalizeFailureOutcomeResponse(kind, item.Target ?? probeTarget, item.Entry, item.Outcome.Error!);
                fullResultErrors.Add(new
                {
                    index = item.Index,
                    source = item.Source,
                    target = item.Target,
                    statusCode = item.ExplicitStatus,
                    denied = item.Outcome.Denied,
                    retryable = item.Outcome.Retryable,
                    retryAt = item.Outcome.RetryAt,
                    error = item.Outcome.Error,
                    response = normalizedFailure
                });
                if (resultErrors.Count < maxStdoutErrors)
                {
                    var (boundedError, errorTruncated) = TruncateText(item.Outcome.Error, maxErrorChars);
                    resultErrors.Add(new
                    {
                        index = item.Index,
                        source = item.Source,
                        target = item.Target,
                        statusCode = item.ExplicitStatus,
                        denied = item.Outcome.Denied,
                        retryable = item.Outcome.Retryable,
                        retryAt = item.Outcome.RetryAt,
                        error = boundedError,
                        errorTruncated
                    });
                }
            }

            var hasTopLevelError = topOutcome.Error is not null;
            var succeededItems = evaluatedResults.Where(item => item.Outcome.Error is null).ToArray();
            var failedItems = evaluatedResults.Where(item => item.Outcome.Error is not null).ToArray();
            var unmatchedErrors = failedItems.Where(item => item.Target is null).ToArray();
            var byTarget = evaluatedResults
                .Where(item => item.Target is not null)
                .GroupBy(item => item.Target!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            var allTargetsConsistent = claimedTargets.Length > 0
                && unmatchedErrors.Length == 0
                && claimedTargets.All(target =>
                {
                    if (!byTarget.TryGetValue(target, out var entries) || entries.Length == 0) return false;
                    var hasSuccess = entries.Any(entry => entry.Outcome.Error is null);
                    var hasFailure = entries.Any(entry => entry.Outcome.Error is not null);
                    return !(hasSuccess && hasFailure) && (!hasFailure || entries.Length == 1);
                });
            var allTargetsExplicitSuccess = !hasTopLevelError
                && failedItems.Length == 0
                && allTargetsConsistent
                && claimedTargets.All(target => byTarget[target].All(item => item.ExplicitStatus == 200));

            hasMixedResults = !hasTopLevelError && succeededItems.Length > 0 && failedItems.Length > 0;
            denied = topOutcome.Denied || wholeOutcome.Denied || failedItems.Any(item => item.Outcome.Denied);
            var isCallWideFailure = !hasMixedResults && !allTargetsExplicitSuccess
                && (hasTopLevelError || wholeOutcome.Error is not null || failedItems.Length > 0 || !captured.ToolSucceeded);

            if (allTargetsConsistent && (hasMixedResults || (!hasTopLevelError && failedItems.Length > 0)
                || (!captured.ToolSucceeded && allTargetsExplicitSuccess)))
            {
                suggestedOutcomes = claimedTargets.Select(target =>
                {
                    var entries = byTarget[target];
                    JsonObject itemResponse;
                    if (entries[0].Outcome.Error is null)
                    {
                        if (entries.Length == 1)
                            itemResponse = entries[0].Entry["statusCode"] is not null
                                ? entries[0].Entry.DeepClone().AsObject()
                                : new JsonObject { ["statusCode"] = 200, ["data"] = entries[0].Entry.DeepClone() };
                        else
                            itemResponse = new JsonObject
                            {
                                ["statusCode"] = 200,
                                ["data"] = new JsonObject
                                {
                                    ["hits"] = new JsonArray(entries.Select(entry => (JsonNode?)entry.Entry.DeepClone()).ToArray())
                                }
                            };
                    }
                    else
                    {
                        itemResponse = NormalizeFailureOutcomeResponse(kind, target, entries[0].Entry, entries[0].Outcome.Error!);
                    }
                    return new SourceResult(target, itemResponse);
                }).ToArray();
            }

            if (isCallWideFailure)
            {
                var fullCallError = topOutcome.Error ?? wholeOutcome.Error
                    ?? failedItems.FirstOrDefault().Outcome.Error
                    ?? OptionalJsonText(responseObj, "errorCode")
                    ?? OptionalJsonText(responseObj, "message")
                    ?? "Source tool returned an error.";
                callError = TruncateText(fullCallError, maxErrorChars).Text;
                if (claimedTargets.Length > 0)
                {
                    if (suggestedOutcomes is not null && !hasTopLevelError)
                        suggestedFailureOutcomes = suggestedOutcomes;
                    else
                    {
                        var normalizedError = NormalizeFailureOutcomeResponse(kind, probeTarget, responseObj, fullCallError);
                        suggestedFailureOutcomes = claimedTargets
                            .Select(target => new SourceResult(target, normalizedError.DeepClone().AsObject())).ToArray();
                    }
                }
            }
        }
        else if (!captured.ToolSucceeded)
        {
            callError = "Source tool returned an error.";
        }

        var captureDir = System.IO.Path.GetDirectoryName(captureFile)!;
        string? suggestedOutcomesFile = null;
        string? suggestedFailureOutcomesFile = null;
        string? resultErrorsFile = null;
        if (suggestedOutcomes is not null)
        {
            suggestedOutcomesFile = System.IO.Path.Combine(captureDir, "suggested-outcomes.json");
            Save(suggestedOutcomesFile, suggestedOutcomes);
        }
        if (suggestedFailureOutcomes is not null)
        {
            suggestedFailureOutcomesFile = System.IO.Path.Combine(captureDir, "suggested-failure-outcomes.json");
            Save(suggestedFailureOutcomesFile, suggestedFailureOutcomes);
        }
        if (fullResultErrors.Count > 0)
        {
            resultErrorsFile = System.IO.Path.Combine(captureDir, "result-errors.json");
            Save(resultErrorsFile, fullResultErrors);
        }

        var allProjectedHits = new List<object>();
        if (responseObj is not null)
        {
            if (rootDirectHit is { } rootHit && (callError is null || rootHit.Status == 200))
            {
                var projected = ProjectSingleHit(rootHit.Source, rootHit.Entry, rootHit.Target,
                    rootHit.Id, rootHit.Title, rootHit.Email, maxExcerptChars, maxStructuredFieldChars, requireDirectEvidence: true);
                if (projected is not null) allProjectedHits.Add(projected);
            }
            foreach (var wrapper in wrapperDirectHits)
            {
                var projected = ProjectSingleHit(wrapper.Source, wrapper.Entry, wrapper.Target,
                    wrapper.Id, wrapper.Title, wrapper.Email, maxExcerptChars, maxStructuredFieldChars, requireDirectEvidence: true);
                if (projected is not null) allProjectedHits.Add(projected);
            }
            foreach (var item in evaluatedResults.Where(item => item.Outcome.Error is null))
            {
                var hasNestedEmpty = GetChildContainers(item.Entry, "", containerNames).Count > 0;
                var projected = ProjectSingleHit(item.Source, item.Entry, item.Target,
                    item.FallbackId, item.FallbackTitle, item.FallbackEmail, maxExcerptChars, maxStructuredFieldChars,
                    requireDirectEvidence: hasNestedEmpty || item.Source == "root");
                if (projected is not null) allProjectedHits.Add(projected);
            }
            if (allProjectedHits.Count == 0 && callError is null && evaluatedResults.Count == 0)
            {
                var projectedRoot = ProjectSingleHit("root", responseObj, singleRootTarget,
                    fallbackId: null, fallbackTitle: null, fallbackEmail: null,
                    maxExcerptChars, maxStructuredFieldChars, requireDirectEvidence: true);
                if (projectedRoot is not null) allProjectedHits.Add(projectedRoot);
            }
        }

        var hits = allProjectedHits.Take(maxStdoutHits).ToArray();
        return new
        {
            claimId = ticket.Request.ClaimId,
            captured.ToolCallId,
            captured.ToolSucceeded,
            captureFile,
            captured.ResponseFile,
            denied,
            hasMixedResults,
            callError,
            resultErrorCount = fullResultErrors.Count,
            resultErrorsTruncated = fullResultErrors.Count > resultErrors.Count,
            resultErrorsFile,
            resultErrors,
            suggestedOutcomesFile,
            suggestedFailureOutcomesFile,
            targets,
            hitCount = allProjectedHits.Count,
            hitsTruncated = allProjectedHits.Count > hits.Length,
            hits
        };
    }

    private void CollectEvaluatedResults(
        string kind, string probeTarget, string source, JsonArray array, string[] claimedTargets,
        Dictionary<string, string> emailToTarget, string[] containerNames,
        string? fallbackTarget, string? fallbackId, string? fallbackTitle, string? fallbackEmail, int? fallbackExplicitStatus,
        (string Name, JsonNode? Value)[] inheritedRetryMetadata,
        List<(string Source, int Index, JsonObject Entry, bool IsEnvelope, int? ExplicitStatus, string? Target,
            string? FallbackId, string? FallbackTitle, string? FallbackEmail,
            (string? Error, bool Retryable, DateTimeOffset? RetryAt, bool Denied, bool Unclassified, bool NotFound, bool InvalidDelay) Outcome)> evaluatedResults,
        List<(string Source, JsonObject Entry, string? Target, string? Id, string? Title, string? Email)> wrapperDirectHits,
        int depth)
    {
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JsonObject entry) continue;
            var nestedContainers = depth < 6 ? GetChildContainers(entry, source + ".", containerNames) : [];
            var hasNestedObjects = nestedContainers.Any(container => container.Array.OfType<JsonObject>().Any());
            var ownStatus = SourceStatusCode(entry["statusCode"]);
            var stripped = hasNestedObjects ? StripChildContainers(entry, containerNames) : entry;
            var ownOutcome = SourceOutcome(kind, probeTarget, NormalizeForSourceClassification(stripped, allowImplicit200: true));
            var hasOwnIdentity = HasIdentityFields(stripped);
            var inheritIdentity = !hasOwnIdentity;
            var inheritedId = inheritIdentity ? fallbackId : null;
            var inheritedTitle = inheritIdentity ? fallbackTitle : null;
            var inheritedEmail = inheritIdentity ? fallbackEmail : null;
            var matchedTarget = MatchClaimedTarget(stripped, claimedTargets, emailToTarget)
                ?? (inheritIdentity ? fallbackTarget : null);
            var unwrapped = UnwrapHitObject(stripped);
            var (entryId, entryTitle, entryEmail) = ExtractEffectiveIdentity(stripped, inheritedId, inheritedTitle, inheritedEmail);

            if (hasNestedObjects && ownOutcome.Error is null)
            {
                var inheritedStatus = ownStatus ?? fallbackExplicitStatus;
                if (HasDirectHitEvidence(unwrapped))
                {
                    if (matchedTarget is not null)
                    {
                        evaluatedResults.Add((source, index, stripped, ownStatus is not null, inheritedStatus, matchedTarget,
                            inheritedId, inheritedTitle, inheritedEmail, ownOutcome));
                    }
                    else
                    {
                        wrapperDirectHits.Add((source, stripped, matchedTarget, entryId, entryTitle, entryEmail));
                    }
                }
                var wrapperRetryMetadata = ExtractRetryMetadata(stripped);
                var childRetryMetadata = wrapperRetryMetadata.Length == 0
                    ? inheritedRetryMetadata
                    : [.. inheritedRetryMetadata, .. wrapperRetryMetadata];
                foreach (var (nestedSource, nestedArray) in nestedContainers)
                {
                    CollectEvaluatedResults(kind, probeTarget, nestedSource, nestedArray, claimedTargets, emailToTarget,
                        containerNames, matchedTarget, entryId, entryTitle, entryEmail, inheritedStatus,
                        childRetryMetadata, evaluatedResults, wrapperDirectHits, depth + 1);
                }
                continue;
            }

            if (ownOutcome.Error is not null && inheritedRetryMetadata.Length > 0)
            {
                entry = AttachInheritedRetryMetadata(entry, inheritedRetryMetadata);
                ownOutcome = SourceOutcome(kind, probeTarget, NormalizeForSourceClassification(entry, allowImplicit200: true));
            }

            var isEnvelope = ownStatus is not null || entry["error"] is not null
                || entry["errorCode"] is not null
                || string.Equals(OptionalJsonText(entry, "stoppedReason"), "error", StringComparison.OrdinalIgnoreCase);
            var explicitStatus = ownStatus ?? (ownOutcome.Error is null ? fallbackExplicitStatus : null);
            evaluatedResults.Add((source, index, entry, isEnvelope, explicitStatus, matchedTarget,
                inheritedId, inheritedTitle, inheritedEmail, ownOutcome));
        }
    }

    private static bool IsRetryDelayProperty(string name)
        => name.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)
            || name.Equals("retryAfterMilliseconds", StringComparison.OrdinalIgnoreCase)
            || name.Equals("x-ms-retry-after-ms", StringComparison.OrdinalIgnoreCase)
            || name.Equals("retryAfterSeconds", StringComparison.OrdinalIgnoreCase)
            || name.Equals("retryAfter", StringComparison.OrdinalIgnoreCase);

    private static (string Name, JsonNode? Value)[] ExtractRetryMetadata(JsonObject node)
    {
        var items = new List<(string Name, JsonNode? Value)>();
        foreach (var obj in SourceObjects(node))
            foreach (var (name, value) in obj)
                if (IsRetryDelayProperty(name))
                    items.Add((name, value?.DeepClone()));
        return items.ToArray();
    }

    private static JsonObject AttachInheritedRetryMetadata(JsonObject entry, (string Name, JsonNode? Value)[] inheritedRetryMetadata)
    {
        var clone = entry.DeepClone().AsObject();
        var inherited = clone["inheritedRetryMetadata"] as JsonArray ?? new JsonArray();
        foreach (var (name, value) in inheritedRetryMetadata)
            inherited.Add(new JsonObject { [name] = value?.DeepClone() });
        clone["inheritedRetryMetadata"] = inherited;
        return clone;
    }

    private static List<(string Source, JsonArray Array)> GetChildContainers(JsonObject obj, string prefix, string[] containerNames)
    {
        var containers = new List<(string Source, JsonArray Array)>();
        foreach (var arrayName in containerNames)
            if (obj[arrayName] is JsonArray direct)
                containers.Add((prefix + arrayName, direct));
        if (obj["data"] is JsonObject dataObj)
            foreach (var arrayName in containerNames)
                if (dataObj[arrayName] is JsonArray nested)
                    containers.Add((prefix + (prefix.Length == 0 ? "data." : "") + arrayName, nested));
        return containers;
    }

    private static JsonObject StripChildContainers(JsonObject obj, string[] containerNames)
    {
        var clone = obj.DeepClone().AsObject();
        foreach (var arrayName in containerNames) clone.Remove(arrayName);
        if (clone["data"] is JsonObject dataObj)
            foreach (var arrayName in containerNames) dataObj.Remove(arrayName);
        return clone;
    }

    private static JsonObject UnwrapHitObject(JsonObject entry)
        => entry["data"] is JsonObject wrapped && (entry["statusCode"] is not null || !HasDirectHitEvidence(entry))
            ? wrapped : entry;

    private static bool HasDirectIdentityFields(JsonObject obj)
    {
        foreach (var key in new[] { "target", "directoryId", "id", "email", "mail", "userPrincipalName" })
            if (!string.IsNullOrWhiteSpace(OptionalJsonText(obj, key))) return true;
        return false;
    }

    private static bool HasIdentityFields(JsonObject entry)
        => HasDirectIdentityFields(entry)
            || entry["data"] is JsonObject data && HasDirectIdentityFields(data);

    private static (string? Id, string? Title, string? Email) ExtractEffectiveIdentity(
        JsonObject entry, string? fallbackId, string? fallbackTitle, string? fallbackEmail)
    {
        var hitObj = UnwrapHitObject(entry);
        if (!ReferenceEquals(hitObj, entry))
        {
            if (HasDirectIdentityFields(hitObj))
            {
                var id = OptionalJsonText(hitObj, "id") ?? OptionalJsonText(hitObj, "directoryId");
                var title = OptionalJsonText(hitObj, "title") ?? OptionalJsonText(hitObj, "displayName");
                var email = OptionalJsonText(hitObj, "email") ?? OptionalJsonText(hitObj, "mail") ?? OptionalJsonText(hitObj, "userPrincipalName");
                return (id, title, email);
            }
            if (HasDirectIdentityFields(entry))
            {
                var id = OptionalJsonText(entry, "id") ?? OptionalJsonText(entry, "directoryId");
                var title = OptionalJsonText(hitObj, "title") ?? OptionalJsonText(hitObj, "displayName")
                    ?? OptionalJsonText(entry, "title") ?? OptionalJsonText(entry, "displayName");
                var email = OptionalJsonText(entry, "email") ?? OptionalJsonText(entry, "mail") ?? OptionalJsonText(entry, "userPrincipalName");
                return (id, title, email);
            }
            var inheritedTitle = OptionalJsonText(hitObj, "title") ?? OptionalJsonText(hitObj, "displayName")
                ?? OptionalJsonText(entry, "title") ?? OptionalJsonText(entry, "displayName") ?? fallbackTitle;
            return (fallbackId, inheritedTitle, fallbackEmail);
        }

        if (HasDirectIdentityFields(entry))
        {
            var id = OptionalJsonText(entry, "id") ?? OptionalJsonText(entry, "directoryId");
            var title = OptionalJsonText(entry, "title") ?? OptionalJsonText(entry, "displayName");
            var email = OptionalJsonText(entry, "email") ?? OptionalJsonText(entry, "mail") ?? OptionalJsonText(entry, "userPrincipalName");
            return (id, title, email);
        }

        var ownTitle = OptionalJsonText(entry, "title") ?? OptionalJsonText(entry, "displayName") ?? fallbackTitle;
        return (fallbackId, ownTitle, fallbackEmail);
    }

    private static bool HasDirectHitEvidence(JsonObject hitObj)
        => !string.IsNullOrWhiteSpace(OptionalJsonText(hitObj, "markdown")
                ?? OptionalJsonText(hitObj, "extract")
                ?? OptionalJsonText(hitObj, "summary")
                ?? OptionalJsonText(hitObj, "content"))
            || !string.IsNullOrWhiteSpace(ExtractOfficeLocation(hitObj))
            || ExtractAddressNode(hitObj) is not null
            || !string.IsNullOrWhiteSpace(OptionalJsonText(hitObj, "url") ?? OptionalJsonText(hitObj, "webUrl")
                ?? OptionalNestedText(hitObj, "metadata", "url") ?? OptionalNestedText(hitObj, "metadata", "webUrl"))
            || hitObj["metadata"] is not null;

    private static string? ExtractOfficeLocation(JsonObject hitObj)
        => OptionalJsonText(hitObj, "officeLocation")
            ?? OptionalJsonText(hitObj, "office_location")
            ?? OptionalNestedText(hitObj, "current_position", "company", "office_location")
            ?? OptionalNestedText(hitObj, "current_position", "company", "officeLocation")
            ?? OptionalNestedText(hitObj, "currentPosition", "company", "officeLocation")
            ?? OptionalNestedText(hitObj, "currentPosition", "company", "office_location");

    private static JsonNode? ExtractAddressNode(JsonObject hitObj)
        => hitObj["address"]
            ?? OptionalNestedNode(hitObj, "current_position", "company", "address")
            ?? OptionalNestedNode(hitObj, "currentPosition", "company", "address");

    private static object? ProjectSingleHit(string source, JsonObject entry, string? target,
        string? fallbackId, string? fallbackTitle, string? fallbackEmail,
        int maxExcerptChars, int maxStructuredFieldChars, bool requireDirectEvidence)
    {
        var hitObj = UnwrapHitObject(entry);
        var (id, title, email) = ExtractEffectiveIdentity(entry, fallbackId, fallbackTitle, fallbackEmail);

        var text = OptionalJsonText(hitObj, "markdown")
            ?? OptionalJsonText(hitObj, "extract")
            ?? OptionalJsonText(hitObj, "summary")
            ?? OptionalJsonText(hitObj, "content");
        var officeLocation = ExtractOfficeLocation(hitObj);
        var addressNode = ExtractAddressNode(hitObj);
        var url = OptionalJsonText(hitObj, "url") ?? OptionalJsonText(hitObj, "webUrl")
            ?? OptionalNestedText(hitObj, "metadata", "url") ?? OptionalNestedText(hitObj, "metadata", "webUrl");
        var metadataNode = hitObj["metadata"];

        var hasDirectEvidence = !string.IsNullOrWhiteSpace(text) || !string.IsNullOrWhiteSpace(officeLocation)
            || addressNode is not null || !string.IsNullOrWhiteSpace(url) || metadataNode is not null;
        if (requireDirectEvidence && !hasDirectEvidence) return null;

        var (excerpt, excerptTruncated) = TruncateText(text, maxExcerptChars);
        var (boundedAddress, addressTruncated) = BoundStructuredNode(addressNode, maxStructuredFieldChars);
        var (boundedMetadata, metadataTruncated) = BoundStructuredNode(metadataNode, maxStructuredFieldChars);
        return new
        {
            source,
            target,
            id = TruncateText(id, 256).Text,
            title = TruncateText(title, 256).Text,
            email = TruncateText(email, 256).Text,
            url = TruncateText(url, 512).Text,
            officeLocation = TruncateText(officeLocation, 512).Text,
            address = boundedAddress,
            metadata = boundedMetadata,
            excerpt,
            truncated = excerptTruncated || addressTruncated || metadataTruncated
        };
    }

    private static (string? Text, bool Truncated) TruncateText(string? value, int maxChars)
    {
        if (value is null || value.Length <= maxChars) return (value, false);
        return (value[..maxChars], true);
    }

    private static (JsonNode? Node, bool Truncated) BoundStructuredNode(JsonNode? node, int maxChars)
    {
        if (node is null) return (null, false);
        var compact = node.ToJsonString();
        if (compact.Length <= maxChars) return (node.DeepClone(), false);
        return (new JsonObject { ["truncated"] = true, ["preview"] = compact[..maxChars] }, true);
    }

    private static JsonObject NormalizeForSourceClassification(JsonObject obj, bool allowImplicit200)
    {
        var clone = obj.DeepClone().AsObject();
        var normalizedAny = NormalizeNestedErrorsInPlace(clone, fallbackMessage: null);
        var hasExplicitStatus = SourceStatusCode(clone["statusCode"]) is not null;
        var hasExplicitError = normalizedAny || clone["error"] is not null;
        if (allowImplicit200 && !hasExplicitStatus && !hasExplicitError)
            return new JsonObject { ["statusCode"] = 200, ["data"] = clone };
        return clone;
    }

    private JsonObject NormalizeFailureOutcomeResponse(string kind, string target, JsonObject response, string fallbackError)
    {
        var clone = response.DeepClone().AsObject();
        NormalizeNestedErrorsInPlace(clone, fallbackMessage: null);
        if (clone["error"] is null && SourceOutcome(kind, target, clone).Error is null)
        {
            clone["error"] = new JsonObject
            {
                ["code"] = OptionalJsonText(clone, "errorCode") ?? "SourceError",
                ["message"] = OptionalJsonText(clone, "message") ?? fallbackError
            };
        }
        return clone;
    }

    private static bool NormalizeNestedErrorsInPlace(JsonNode? node, string? fallbackMessage, int depth = 0)
    {
        if (node is null || depth >= 16) return false;
        var changed = false;
        if (node is JsonArray array)
        {
            foreach (var item in array) changed |= NormalizeNestedErrorsInPlace(item, fallbackMessage, depth + 1);
            return changed;
        }
        if (node is not JsonObject obj) return false;
        foreach (var pair in obj.ToArray())
            changed |= NormalizeNestedErrorsInPlace(pair.Value, fallbackMessage, depth + 1);
        var stoppedError = string.Equals(OptionalJsonText(obj, "stoppedReason"), "error", StringComparison.OrdinalIgnoreCase);
        var errorCode = OptionalJsonText(obj, "errorCode");
        if (errorCode is not null || stoppedError)
        {
            var code = errorCode ?? "SourceError";
            if (obj["error"] is null)
            {
                obj["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = OptionalJsonText(obj, "message") ?? fallbackMessage ?? code
                };
                changed = true;
            }
            else if (obj["error"] is JsonObject existingError && existingError["code"] is null && errorCode is not null)
            {
                existingError["code"] = errorCode;
                changed = true;
            }
            else if (obj["code"] is null && errorCode is not null)
            {
                obj["code"] = errorCode;
                changed = true;
            }
        }
        return changed;
    }

    private static string? MatchClaimedTarget(JsonObject entry, string[] claimedTargets,
        Dictionary<string, string> emailToTarget)
    {
        var unwrapped = UnwrapHitObject(entry);
        if (!ReferenceEquals(unwrapped, entry))
        {
            var payloadHasIdentity = HasDirectIdentityFields(unwrapped);
            var envelopeHasIdentity = HasDirectIdentityFields(entry);
            if (payloadHasIdentity)
            {
                var payloadMatch = MatchObjectTarget(unwrapped, claimedTargets, emailToTarget);
                if (envelopeHasIdentity)
                {
                    var envelopeMatch = MatchObjectTarget(entry, claimedTargets, emailToTarget);
                    if (payloadMatch is null || envelopeMatch is null
                        || !payloadMatch.Equals(envelopeMatch, StringComparison.OrdinalIgnoreCase))
                        return null;
                }
                return payloadMatch;
            }
            return envelopeHasIdentity ? MatchObjectTarget(entry, claimedTargets, emailToTarget) : null;
        }
        return MatchObjectTarget(entry, claimedTargets, emailToTarget);
    }

    private static string? MatchObjectTarget(JsonObject obj, string[] claimedTargets,
        Dictionary<string, string> emailToTarget)
    {
        string? idMatch = null;
        foreach (var key in new[] { "target", "directoryId", "id" })
        {
            var value = OptionalJsonText(obj, key);
            if (string.IsNullOrWhiteSpace(value)) continue;
            var match = claimedTargets.FirstOrDefault(target => target.Equals(value, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                if (idMatch is not null && !idMatch.Equals(match, StringComparison.OrdinalIgnoreCase)) return null;
                idMatch = match;
            }
            else if (key is "target" or "directoryId" || Guid.TryParse(value, out _))
            {
                return null;
            }
        }

        string? emailMatch = null;
        var hasEmailField = false;
        foreach (var key in new[] { "email", "mail", "userPrincipalName" })
        {
            var value = OptionalJsonText(obj, key);
            if (string.IsNullOrWhiteSpace(value)) continue;
            hasEmailField = true;
            if (emailToTarget.TryGetValue(value, out var match))
            {
                if (emailMatch is not null && !emailMatch.Equals(match, StringComparison.OrdinalIgnoreCase)) return null;
                emailMatch = match;
            }
        }

        if (idMatch is not null && emailMatch is not null && !idMatch.Equals(emailMatch, StringComparison.OrdinalIgnoreCase))
            return null;
        if (idMatch is not null && hasEmailField && emailMatch is null)
            return null;
        return idMatch ?? emailMatch;
    }

    private static string? OptionalJsonText(JsonObject obj, string name)
        => obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonNode? OptionalNestedNode(JsonNode? node, params string[] segments)
    {
        var current = node;
        foreach (var segment in segments)
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(segment, out current))
                return null;
        }
        return current;
    }

    private static string? OptionalNestedText(JsonNode? node, params string[] segments)
        => OptionalNestedNode(node, segments) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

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
