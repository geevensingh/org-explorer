using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OrgExplorer.Workflow;

namespace OrgExplorer.OrgExport;

public sealed partial class ExportSession : IDisposable
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private static readonly JsonSerializerOptions CompactJson = new(Json) { WriteIndented = false };
    private sealed record ReceiptIndex(Guid BatchId, string ManifestSha256, Dictionary<string, Receipt> Latest);
    private const string Fields = "id,displayName,mail,userPrincipalName,jobTitle,department,officeLocation,city,state,country";
    private static readonly HashSet<string> EnrichedFields = new(StringComparer.Ordinal)
        { "jobTitle", "department", "officeBuilding", "officeNumber", "officeState", "officeCountry" };
    private readonly string path;
    private readonly Run run;
    private readonly TimeProvider sourceClock;
    private FileStream? lease;
    private Collection? complete;

    public sealed record Run(Guid BatchId, string Label, string RootId, string AccountId, DateTimeOffset StartedAt)
    {
        public int StateVersion { get; init; }
        public CollectorIdentity? Collector { get; init; }
        public int WorkerLimit { get; init; } = 2;
    }
    public sealed record Receipt(string Path, DateTimeOffset ObservedAt, JsonObject Response);
    public sealed record Field(string State, string? Value, string Reason);
    public sealed record Observation(string DirectoryId, string Email, Dictionary<string, Field> Fields,
        string[] EvidenceFiles, string[] Warnings, string? Error, DateTimeOffset ObservedAt);
    public sealed record PhotoEvidence(string DirectoryId, string Etag, string ContentType, int SizeBytes,
        string Sha256, string PhotoPath, DateTimeOffset DownloadedAt, bool Reused);
    public sealed record Person(string Id, string Email, string Name, string? ManagerId, JsonObject Directory);
    public sealed record ManagerRefreshRequest(string DirectoryId, string Target, DateTimeOffset RequiredAfter);
    public sealed record Collection(Person[] People, string[] Pending, string[] Errors, string[] Excluded,
        int SubtreeCount, Dictionary<string, Receipt> Receipts, string[] ReviewFlags, ManagerRefreshRequest[] ManagerRefreshes);
    public sealed record ProfileOutcome(int Index, string InputFile, string? DirectoryId, bool Recorded, string? Error);
    public sealed record ProfileBatchResult(int Succeeded, int Failed, ProfileOutcome[] Items);
    private sealed record ProfileFailure(string InputFile, string? DirectoryId, DateTimeOffset? ObservedAt, string Error);

    private ExportSession(string path, Run run, FileStream lease, TimeProvider sourceClock)
        => (this.path, this.run, this.lease, this.sourceClock) = (path, run, lease, sourceClock);

    public static string Create(string label, string rootId, string accountId, string? importsRoot = null)
        => CreateRun(label, rootId, accountId, importsRoot, bestEffort: false, workerLimit: 2);

    public static ExportSession Open(string path, bool publishing = false, TimeProvider? sourceClock = null)
    {
        path = System.IO.Path.GetFullPath(path);
        Local(path);
        var state = ReadRunState(System.IO.Path.Combine(path, "state.json"));
        var upgradeFile = System.IO.Path.Combine(path, "state-upgrade", "upgrade.json");
        Require(!File.Exists(upgradeFile) || Read<StateUpgrade>(upgradeFile).CompletedAt is not null,
            "Finish the recorded upgrade with upgrade-run RUN REASON before resuming.");
        Require(Guid.TryParse(state.RootId, out _) && Guid.TryParse(state.AccountId, out _),
            "The staging source identities are invalid.");
        Require(state.WorkerLimit is 1 or 2, "The recorded worker limit is invalid.");
        Require(System.IO.Path.GetFileName(path) == state.BatchId.ToString()
            && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) == ".staging",
            "Only an unfinished staging run can be modified. Completed exports are immutable.");
        var lease = new FileStream(System.IO.Path.Combine(path, ".lease"), FileMode.Open,
            publishing ? FileAccess.ReadWrite : FileAccess.Read, publishing ? FileShare.None : FileShare.Read);
        if (File.Exists(System.IO.Path.Combine(path, ".sealed")))
        {
            lease.Dispose();
            throw new InvalidOperationException("Publication was sealed. Start a fresh run; verified photo bytes remain reusable.");
        }
        return new ExportSession(path, state, lease, sourceClock ?? TimeProvider.System);
    }

    public object Ingest(string requestsFile, string responseFile)
        => Ingest(requestsFile, responseFile, null);

    private object Ingest(string requestsFile, string responseFile, (Guid ClaimId, DateTimeOffset ObservedAt)? capture)
    {
        complete = null;
        FreshPayload(responseFile);
        var requests = Read<string[]>(requestsFile);
        var body = Read<JsonObject>(responseFile);
        var results = body["results"] as JsonArray
            ?? throw new InvalidOperationException("Expected a complete WorkIQ fetch results envelope.");
        Require(requests.Length is > 0 and <= 50 && requests.Length == results.Count,
            "Requests and individual results must match; at most 50 paths per batch.");
        for (var index = 0; index < requests.Length; index++)
        {
            var request = Normalize(requests[index]);
            Require(request.StartsWith("/users/", StringComparison.Ordinal), "Only directory receipts belong here.");
            var response = results[index] as JsonObject
                ?? throw new InvalidOperationException("A result is missing its structured response.");
            var receipt = new Receipt(request, capture?.ObservedAt ?? DateTimeOffset.UtcNow, response.DeepClone().AsObject());
            var name = capture is { } source ? source.ClaimId + "-" + index : Guid.NewGuid().ToString();
            var file = System.IO.Path.Combine(path, "receipts", name + ".json");
            if (capture is null) Save(file, receipt);
            else Immutable(file, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt, Json) + "\n"));
        }
        return new { saved = requests.Length };
    }

    public Collection Plan() => Plan(bypassCache: false);

    private Collection Plan(bool bypassCache)
    {
        var latest = LoadLatestReceipts(bypassCache);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();
        var users = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var managers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var reportingParents = new Dictionary<string, Dictionary<string, DateTimeOffset>>(StringComparer.OrdinalIgnoreCase);
        var reconciled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var managerRefreshes = new List<ManagerRefreshRequest>();
        var subtree = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        JsonObject? Get(string request, bool missingManager = false)
        {
            if (!latest.TryGetValue(request, out var receipt))
            {
                pending.Add(request);
                return null;
            }
            var status = receipt.Response["statusCode"]?.GetValue<int>();
            if (missingManager && status == 404 && ErrorCode(receipt.Response) == "Request_ResourceNotFound")
                return new JsonObject();
            if (status != 200 || receipt.Response["error"] is not null)
            {
                errors.Add($"{request}: {Diagnostic(receipt.Response)}");
                return null;
            }
            return receipt.Response["data"] as JsonObject
                ?? throw new InvalidOperationException($"Missing data for {request}.");
        }

        void User(JsonObject user)
        {
            var id = Text(user, "id");
            Require(Guid.TryParse(id, out _), "A directory user is missing its authoritative ID.");
            var type = Text(user, "@odata.type");
            Require(type.Length == 0 || type is "#microsoft.graph.user" or "#microsoft.graph.agentUser",
                "Unsupported directory object type: " + type);
            users[id] = user;
        }

        var root = Get(UserPath(run.RootId));
        if (root is not null)
        {
            Require(Text(root, "id") == run.RootId, "Root lookup returned a different directory identity.");
            User(root);
        }
        var queue = new Queue<string>();
        queue.Enqueue(run.RootId);
        while (queue.TryDequeue(out var id))
        {
            if (!subtree.Add(id)) continue;
            var request = ReportsPath(id);
            var pages = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Require(pages.Add(request), "Cyclic reporting pagination.");
                var page = Get(request);
                if (page is null) break;
                var values = page["value"] as JsonArray
                    ?? throw new InvalidOperationException("Reporting collection has no value array.");
                foreach (var node in values)
                {
                    var child = node as JsonObject ?? throw new InvalidOperationException("Invalid report object.");
                    User(child);
                    var childId = Text(child, "id");
                    if (!reportingParents.TryGetValue(childId, out var parents))
                        reportingParents[childId] = parents = new(StringComparer.OrdinalIgnoreCase);
                    var observedAt = latest[request].ObservedAt;
                    if (!parents.TryGetValue(id, out var previousObservation) || observedAt > previousObservation)
                        parents[id] = observedAt;
                    managers[childId] = id;
                    queue.Enqueue(childId);
                }
                var next = Text(page, "@odata.nextLink");
                if (next.Length == 0) break;
                request = Normalize(next);
                Require(request.Split('?')[0] == $"/users/{id}/directReports",
                    "Reporting continuation changed its source or relationship.");
            }
        }

        foreach (var (id, parents) in reportingParents.Where(pair => pair.Value.Count > 1))
        {
            managers.Remove(id);
            var request = ManagerPath(id);
            var requiredAfter = parents.Values.Max();
            if (latest.TryGetValue(request, out var previous) && previous.ObservedAt < requiredAfter)
            {
                pending.Add(request);
                managerRefreshes.Add(new(id, request, requiredAfter));
                continue;
            }
            var manager = Get(request);
            if (manager is null) continue;
            var managerId = Text(manager, "id");
            if (!parents.ContainsKey(managerId))
            {
                errors.Add("Conflicting reporting parents require an exact Manager matching a sourced parent for " + id);
                continue;
            }
            User(manager);
            managers[id] = managerId;
            reconciled.Add(id);
        }

        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = run.RootId;
        while (true)
        {
            Require(ancestors.Add(current), "Cyclic manager chain.");
            var manager = Get(ManagerPath(current), missingManager: true);
            if (manager is null) break;
            if (manager.Count == 0)
            {
                if (latest[ManagerPath(current)].Response["statusCode"]?.GetValue<int>() != 404)
                {
                    errors.Add("An empty manager payload does not establish a missing relationship: " + current);
                    break;
                }
                if (managers.TryGetValue(current, out var existing) && existing is not null)
                    errors.Add("Manager absence conflicts with reporting evidence for " + current);
                managers[current] = null;
                break;
            }
            User(manager);
            var id = Text(manager, "id");
            if (managers.TryGetValue(current, out var previous) && previous != id)
                errors.Add("Conflicting manager evidence for " + current);
            managers[current] = id;
            current = id;
        }

        var excluded = users.Where(pair => Alternate(Text(pair.Value, "displayName")))
            .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Require(!excluded.Contains(run.RootId), "Select the primary account, not an alternate account, as the root.");
        var people = new List<Person>();
        foreach (var (id, user) in users)
        {
            if (excluded.Contains(id)) continue;
            if (!managers.TryGetValue(id, out var managerId)) continue;
            if (managerId is not null && excluded.Contains(managerId))
                errors.Add("A retained person reports to an excluded alternate account: " + id);
            var email = Text(user, "mail");
            if (email.Length == 0) email = Text(user, "userPrincipalName");
            Require(email.Length > 0 && Text(user, "displayName").Length > 0, "Directory identity is incomplete: " + id);
            people.Add(new Person(id, email, Text(user, "displayName"), managerId, user));
        }
        Require(people.Select(p => p.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() == people.Count,
            "Different directory IDs resolve to the same email. Resolve this without merging by name.");
        return new Collection(people.ToArray(), pending.ToArray(), errors.ToArray(), excluded.ToArray(),
            people.Count(p => subtree.Contains(p.Id)), latest, people.Where(p => reconciled.Contains(p.Id))
                .Select(p => p.Email + ": conflicting reporting parents reconciled using the fresh exact Manager relationship; source receipts retained.")
                .ToArray(), managerRefreshes.ToArray());
    }

    public object Jobs()
    {
        var collection = Plan();
        var sources = SourceStatus();
        var jobs = new List<string>();
        if (collection.Pending.Length == 0 && collection.Errors.Length == 0
            && sources.StopReason is null && (sources.BestEffortEnrichment is not null
                || sources.Reads.All(read => read.State != "failed" || read.AccountedFor)))
            jobs.AddRange((sources.CollectionJobs.Count > 0 ? sources.CollectionJobs.ToArray() : CreateJobFiles(collection))
                .Select(job => Within(job.JobFile)));
        return new { people = collection.People.Length, collection.SubtreeCount, collection.Pending,
            collection.Errors, collection.ReviewFlags, collection.ManagerRefreshes, sources, jobFiles = jobs,
            photoMetadataPaths = jobs.Count == 0 ? [] : collection.People.Select(p => PhotoPath(p.Id)).ToArray() };
    }

    public ProfileBatchResult Profiles(string inputsFile, string? worker = null)
    {
        WarmComplete();
        return WithSources(sources =>
        {
            RequireObservationOwner(sources, worker, []);
            var inputs = Read<string[]>(inputsFile);
            Require(inputs.All(file => !string.IsNullOrWhiteSpace(file)),
                "Expected an array of nonempty observation file paths.");
            var items = inputs.Select((file, index) => RecordProfile(index, null, file, sources, worker)).ToArray();
            var succeeded = items.Count(item => item.Recorded);
            return new ProfileBatchResult(succeeded, items.Length - succeeded, items);
        });
    }

    public object CachedPhotos(string idsFile)
    {
        var ids = Read<string[]>(idsFile);
        var sources = SourceStatus();
        return ids.Select(id => ReusePhoto(id, sources)).ToArray();
    }

    public sealed record PhotoInput(string DirectoryId, string ResponseFile);
    public object Photos(string inputsFile) => Read<PhotoInput[]>(inputsFile)
        .Select(input => Photo(input.DirectoryId, input.ResponseFile)).ToArray();

    public object Profile(string id, string input, string? worker = null)
    {
        WarmComplete();
        return WithSources(sources =>
        {
            RequireObservationOwner(sources, worker, [id]);
            return Profile(id, input, sources, worker);
        });
    }

    private object Profile(string id, string input, SourceLedger sources, string? worker)
    {
        var outcome = RecordProfile(0, id, input, sources, worker);
        Require(outcome.Recorded, outcome.Error!);
        return new { directoryId = id, recorded = true };
    }

    private ProfileOutcome RecordProfile(int index, string? id, string input, SourceLedger sources, string? worker)
    {
        var errors = System.IO.Path.Combine(path, "profile-errors");
        var inputKey = Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input)));
        var failureFile = System.IO.Path.Combine(errors, "input-" + inputKey + ".json");
        string? matchedId = null;
        DateTimeOffset? observedAt = null;
        try
        {
            if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("An observation file path is required.");
            inputKey = Hash(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(input).ToUpperInvariant()));
            failureFile = System.IO.Path.Combine(errors, "input-" + inputKey + ".json");
            var observation = Read<Observation>(input);
            id ??= observation.DirectoryId;
            RequireObservationOwner(sources, worker, [id]);
            var person = Complete().People.SingleOrDefault(p => p.Id == id)
                ?? throw new InvalidOperationException("Profile is outside the retained population: " + id);
            if (MatchesPerson(observation, person))
            {
                matchedId = person.Id;
                failureFile = System.IO.Path.Combine(errors, person.Id + "-" + inputKey + ".json");
                if (observation.ObservedAt >= run.StartedAt && observation.ObservedAt <= DateTimeOffset.UtcNow.AddMinutes(5))
                    observedAt = observation.ObservedAt;
            }
            CheckObservation(observation, person);
            Require(observation.Error is null, person.Email + ": " + observation.Error);
            var resolved = new List<string>();
            if (Directory.Exists(errors))
            {
                var related = Directory.GetFiles(errors, person.Id + "-*.json")
                    .Concat(Directory.GetFiles(errors, "*-" + inputKey + ".json")).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var file in related)
                {
                    var previous = Read<ProfileFailure>(file);
                    if (previous.DirectoryId is not null && previous.DirectoryId != person.Id) continue;
                    var sameInput = file.EndsWith("-" + inputKey + ".json", StringComparison.OrdinalIgnoreCase);
                    // A replacement cannot resolve a failure with no verified lookup time.
                    if (!sameInput && previous.ObservedAt is null) continue;
                    Require(previous.ObservedAt is null || observation.ObservedAt >= previous.ObservedAt,
                        "An earlier successful observation cannot resolve a newer profile failure.");
                    resolved.Add(file);
                }
            }
            var evidence = observation.EvidenceFiles.Select(source =>
            {
                var full = System.IO.Path.GetFullPath(source);
                Require(full.StartsWith(path + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase),
                    "Evidence must be a staged source or a host-saved temporary tool result.");
                FreshPayload(full);
                var bytes = File.ReadAllBytes(full);
                var relative = "sources\\" + Hash(bytes) + ".json";
                Immutable(System.IO.Path.Combine(path, relative), bytes);
                return relative;
            }).ToArray();
            Save(System.IO.Path.Combine(path, "profiles", person.Id + ".json"), observation with { EvidenceFiles = evidence });
            foreach (var file in resolved) File.Delete(file);
            return new ProfileOutcome(index, input, id, true, null);
        }
        catch (Exception error) when (error is not ObservationOwnershipException && error is (ArgumentException or InvalidOperationException
            or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or FormatException))
        {
            Local(errors);
            Directory.CreateDirectory(errors);
            // Rejected replays must not lower the failed lookup time.
            if (File.Exists(failureFile) && Read<ProfileFailure>(failureFile).ObservedAt is { } previous
                && (observedAt is null || previous > observedAt)) observedAt = previous;
            Save(failureFile, new ProfileFailure(input, matchedId, observedAt, error.Message));
            return new ProfileOutcome(index, input, id, false, error.Message);
        }
    }

    private void CheckObservation(Observation observation, Person person)
    {
        Require(MatchesPerson(observation, person),
            "Work-profile evidence does not match the assigned directory identity.");
        Require(observation.ObservedAt >= run.StartedAt && observation.ObservedAt <= DateTimeOffset.UtcNow.AddMinutes(5),
            "Work-profile evidence must be freshly queried in this run.");
        Require(observation.EvidenceFiles.Length > 0, "Retain the complete successful lookup evidence.");
        Require(observation.Fields.ContainsKey("officeState") && observation.Fields.ContainsKey("officeCountry"),
            "Account for both state and country, including explicit unknown observations.");
        foreach (var (name, field) in observation.Fields)
        {
            Require(EnrichedFields.Contains(name), "Not a producer-managed field: " + name);
            if (field is null) throw new InvalidOperationException("A field observation cannot be null: " + name);
            Require(field.State is "value" or "clear" or "unknown", "Invalid field observation state.");
            Require(!string.IsNullOrWhiteSpace(field.Reason), "A field needs source attribution or an uncertainty reason.");
            Require(field.State == "value" ? !string.IsNullOrWhiteSpace(field.Value) : field.Value is null,
                "Only a value observation may carry text.");
            if (field.State == "value")
                Require(!Placeholder(field.Value!), "Placeholder geography is unknown, not a value.");
        }
    }

    private static bool MatchesPerson(Observation observation, Person person)
        => observation.DirectoryId == person.Id && observation.Email.Equals(person.Email, StringComparison.OrdinalIgnoreCase);

    public object ReusePhoto(string id) => ReusePhoto(id, SourceStatus());

    private object ReusePhoto(string id, SourceLedger sources)
    {
        var unavailable = sources.Reads.FirstOrDefault(read => IsEnrichmentUnavailable(read)
            && (read.Kind == "photo" && read.Target == $"/users/{id}/photo/$value"
                || read.Kind == "structured" && read.Target == PhotoPath(id)));
        if (unavailable is not null)
            return new { reused = false, lookupUnavailable = true, directoryId = id, reason = unavailable.Unavailable!.Reason };
        var metadata = PhotoMetadata(id);
        if (sources.Reads.Any(read => read.Target == $"/users/{id}/photo/$value" && IsPhotoOmitted(read)))
        {
            Success(metadata, "Fresh photo metadata");
            return new { reused = false, omitted = true, directoryId = id };
        }
        if (NoPhoto(metadata)) return new { reused = false, unavailable = true };
        Success(metadata, "Photo metadata");
        var etag = Text(metadata["data"]!.AsObject(), "@odata.mediaEtag");
        if (etag.Length == 0) return new { reused = false };
        var cache = CachePath(id, etag);
        PhotoEvidence? saved = null;
        string? bytesPath = null;
        if (File.Exists(cache))
        {
            Local(cache);
            saved = Read<PhotoEvidence>(cache);
            bytesPath = System.IO.Path.Combine(CacheRoot(), saved.Sha256 + Extension(saved.ContentType));
        }
        else
            foreach (var staging in Directory.GetDirectories(System.IO.Path.Combine(ImportsRoot(), ".staging")))
            {
                if (staging == path) continue;
                Local(staging);
                var previousFile = System.IO.Path.Combine(staging, "state.json");
                if (!File.Exists(previousFile)) continue;
                var previousState = Read<JsonObject>(previousFile);
                if (StoredVersion(previousState) > CollectorStateVersion) continue;
                var previous = ReadRunState(previousState, allowLegacy: true);
                var record = System.IO.Path.Combine(staging, "photos", id + ".json");
                if (previous.AccountId != run.AccountId || !File.Exists(record)) continue;
                var candidate = Read<PhotoEvidence>(record);
                if (candidate.DirectoryId != id || candidate.Etag != etag) continue;
                saved = candidate;
                bytesPath = System.IO.Path.Combine(staging, "photos", id + Extension(candidate.ContentType));
                break;
            }
        if (saved is null || bytesPath is null) return new { reused = false };
        Require(saved.DirectoryId == id && saved.Etag == etag, "Photo cache identity mismatch.");
        Require(saved.Sha256.Length == 64 && saved.Sha256.All(char.IsAsciiHexDigit),
            "Invalid content-addressed photo cache key.");
        Local(bytesPath);
        var bytes = File.ReadAllBytes(bytesPath);
        Require(bytes.Length == saved.SizeBytes && Hash(bytes) == saved.Sha256, "Photo cache bytes changed.");
        WritePhoto(saved with { PhotoPath = "photos\\" + id + Extension(saved.ContentType), Reused = true }, bytes);
        return new { reused = true, directoryId = id };
    }

    public object Photo(string id, string input)
        => Photo(id, input, DateTimeOffset.UtcNow);

    private object Photo(string id, string input, DateTimeOffset observedAt)
    {
        FreshPayload(input);
        var metadata = PhotoMetadata(id);
        Success(metadata, "Photo metadata");
        var body = Read<JsonObject>(input);
        Success(body, "Photo binary download");
        Require(body["sizeBytes"]?.GetValue<int>() is > 0 and <= 4 * 1024 * 1024,
            "Photo size is missing or exceeds the supported download limit.");
        var bytes = Convert.FromBase64String(Text(body, "base64Content"));
        Require(bytes.Length == body["sizeBytes"]!.GetValue<int>(), "Decoded photo length differs from source metadata.");
        var contentType = Text(body, "contentType");
        var extension = Extension(contentType);
        Require(contentType == "image/jpeg" ? bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 })
            : bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Photo MIME/magic mismatch.");
        var evidence = new PhotoEvidence(id, Text(metadata["data"]!.AsObject(), "@odata.mediaEtag"),
            contentType, bytes.Length, Hash(bytes), "photos\\" + id + extension, observedAt, false);
        WritePhoto(evidence, bytes);
        return new { directoryId = id, evidence.SizeBytes, evidence.Sha256 };
    }

    public object Publish()
    {
        var sources = RequireSourcesComplete();
        var collection = Complete(bypassCache: true);
        foreach (var receipt in collection.Receipts.Values)
            if (!sources.Reads.Any(read => read.Kind == "structured" && read.Target == receipt.Path && IsEnrichmentUnavailable(read)))
                RequireCompletedSource(sources, "structured", receipt.Path);
        var errors = System.IO.Path.Combine(path, "profile-errors");
        var failures = Directory.Exists(errors) ? Directory.GetFiles(errors, "*.json").Select(Read<ProfileFailure>).ToArray() : [];
        Require(failures.Length == 0, "Unresolved profile inputs: " + JsonSerializer.Serialize(failures, Json));
        var byId = collection.People.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var people = new List<Dictionary<string, object?>>();
        var warnings = new List<string>(collection.ReviewFlags);
        var photos = new List<PhotoEvidence>();
        var omitted = sources.Reads.Where(IsPhotoOmitted).ToDictionary(read => read.Target);
        var unavailable = sources.Reads.Where(IsEnrichmentUnavailable).ToArray();
        var unavailableProfiles = unavailable.Where(read => read.Kind == "profile").ToDictionary(read => read.Target);
        var unavailableMetadata = unavailable.Where(read => read.Kind == "structured").ToDictionary(read => read.Target);
        var unavailablePhotoIds = unavailable.Where(read => read.Kind != "profile")
            .Select(read => read.Target.Split('/')[2]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var confirmedAbsentPhotos = 0;
        foreach (var person in collection.People)
        {
            if (Text(person.Directory, "@odata.type") == "#microsoft.graph.agentUser")
                warnings.Add(person.Email + ": directory agentUser account retained; review this non-human reporting identity.");
            var item = new Dictionary<string, object?>
            {
                ["email"] = person.Email, ["displayName"] = person.Name,
                ["managerEmail"] = person.ManagerId is null ? null : byId[person.ManagerId].Email
            };
            foreach (var field in new[] { "jobTitle", "department" })
                if (Text(person.Directory, field) is { Length: > 0 } value && !Placeholder(value)) item[field] = value;
                else warnings.Add(person.Email + ": directory " + field + " unknown; omitted unless work-profile evidence resolves it.");
            if (unavailableProfiles.TryGetValue(person.Id, out var unavailableProfile))
                warnings.Add(person.Email + ": indexed profile enrichment unavailable; unsourced fields omitted to preserve "
                    + "existing Workspace values. " + unavailableProfile.Unavailable!.Reason);
            else
            {
                RequireCompletedSource(sources, "profile", person.Id);
                var observation = Read<Observation>(System.IO.Path.Combine(path, "profiles", person.Id + ".json"));
                CheckObservation(observation, person);
                Require(observation.Error is null, person.Email + ": " + observation.Error);
                Require(MatchesPerson(observation, person), "Profile receipt identity changed.");
                foreach (var source in observation.EvidenceFiles) Require(File.Exists(Within(source)), "Profile evidence is missing.");
                foreach (var (field, value) in observation.Fields)
                {
                    if (value.State == "unknown") warnings.Add($"{person.Email}: {field}: {value.Reason}");
                    else if (value.State == "clear") item[field] = null;
                    else item[field] = field == "officeCountry"
                        && new[] { "US", "USA", "United States", "United States of America" }
                            .Contains(value.Value, StringComparer.OrdinalIgnoreCase) ? "USA" : value.Value;
                }
                warnings.AddRange(observation.Warnings.Select(w => person.Email + ": " + w));
            }
            ApplyOffice(item, Text(person.Directory, "officeLocation"), warnings, person.Email);
            JsonObject? metadata = null;
            if (!unavailableMetadata.ContainsKey(PhotoPath(person.Id)))
            {
                RequireCompletedSource(sources, "structured", PhotoPath(person.Id));
                metadata = PhotoMetadata(person.Id);
            }
            if (unavailablePhotoIds.Contains(person.Id))
                warnings.Add(person.Email + ": photo lookup unavailable; photoPath omitted to preserve any existing Workspace photo.");
            else
            {
                if (metadata is null) throw new InvalidOperationException("Photo metadata coverage is not accounted for: " + person.Id);
                if (omitted.TryGetValue($"/users/{person.Id}/photo/$value", out var omittedPhoto))
                {
                    Success(metadata, "Fresh photo metadata");
                    warnings.Add(person.Email + ": photoPath omitted by explicit user authorization after failed downloads; "
                        + "preserves any existing Workspace photo. " + omittedPhoto.PhotoOmission!.Reason);
                }
                else if (NoPhoto(metadata))
                {
                    confirmedAbsentPhotos++;
                    warnings.Add(person.Email + ": directory photo unavailable; photoPath omitted.");
                }
                else
                {
                    Success(metadata, "Photo metadata");
                    var photo = Read<PhotoEvidence>(System.IO.Path.Combine(path, "photos", person.Id + ".json"));
                    if (!photo.Reused) RequireCompletedSource(sources, "photo", $"/users/{person.Id}/photo/$value");
                    Require(photo.DirectoryId == person.Id
                        && photo.Etag == Text(metadata["data"]!.AsObject(), "@odata.mediaEtag"), "Photo metadata changed.");
                    var bytes = File.ReadAllBytes(Within(photo.PhotoPath));
                    Require(bytes.Length == photo.SizeBytes && Hash(bytes) == photo.Sha256, "Photo changed after collection.");
                    item["photoPath"] = photo.PhotoPath;
                    photos.Add(photo);
                }
            }
            people.Add(item);
        }
        var candidate = System.IO.Path.Combine(path, "updates.candidate.json");
        Save(candidate, new { schemaVersion = 1, batchId = run.BatchId,
            observedAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            producer = "update-org local WorkIQ producer", people });
        using (var app = ApplicationWorkflow.CreateInMemory())
        {
            Require(app.OpenWorkspace("org-export-preview-" + run.BatchId), app.Status);
            var preview = app.PreviewImportFile(candidate);
            Require(preview.CanApply, string.Join(Environment.NewLine, preview.Errors));
            warnings.AddRange(preview.Warnings);
        }
        var hash = Hash(File.ReadAllBytes(candidate));
        var enrichmentStatus = unavailable.Length > 0 || omitted.Count > 0 ? "degraded" : "complete";
        Save(System.IO.Path.Combine(path, "coverage.json"), new
        {
            run.RootId, run.AccountId, run.StartedAt, completedAt = DateTimeOffset.UtcNow,
            people = people.Count, collection.SubtreeCount, ancestorCount = people.Count - collection.SubtreeCount,
            excludedAlternateIds = collection.Excluded, photos = photos.Count,
            unavailablePhotos = confirmedAbsentPhotos, omittedPhotos = omitted.Count,
            enrichmentStatus, unavailableProfileLookups = unavailableProfiles.Count,
            unavailablePhotoLookups = unavailablePhotoIds.Count, updatesSha256 = hash,
            directoryUserIds = collection.People.ToDictionary(p => p.Email, p => p.Id),
            policy = "Verified identity/reporting required; unavailable enrichment and photos explicitly reported and omitted; no archival or Workspace apply."
        });
        Save(System.IO.Path.Combine(path, "unavailable-enrichment.json"), unavailable);
        Save(System.IO.Path.Combine(path, "review-required.json"), warnings);
        Save(System.IO.Path.Combine(path, "photo-source.json"), photos);
        Save(System.IO.Path.Combine(path, "validation.json"), new
        {
            status = "passed", importSha256 = hash, checkedAt = DateTimeOffset.UtcNow,
            checks = new[] { "Complete reporting receipts and ancestor chain", "All profile and photo lookups accounted for",
                "Real app in-memory file preview, graph validation and image decoding", "Photo byte hashes" }
        });
        foreach (var photo in photos.Where(p => p.Etag.Length > 0))
        {
            Local(CacheRoot());
            Directory.CreateDirectory(CacheRoot());
            Immutable(System.IO.Path.Combine(CacheRoot(), photo.Sha256 + Extension(photo.ContentType)),
                File.ReadAllBytes(Within(photo.PhotoPath)));
            Save(CachePath(photo.DirectoryId, photo.Etag), photo);
        }
        var rootName = collection.People.Single(p => p.Id == run.RootId).Name;
        var slug = new string(rootName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(48).ToArray());
        var destination = System.IO.Path.Combine(ImportsRoot(), $"Org-{slug}-{run.StartedAt:yyyyMMdd-HHmmss}-{run.BatchId:N}");
        foreach (var transient in new[] { ".receipt-index.json", ".events-prefix-checkpoint.json" })
        {
            var cacheFile = System.IO.Path.Combine(path, transient);
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
        }
        Save(System.IO.Path.Combine(path, ".sealed"), new { importSha256 = hash });
        File.Move(candidate, System.IO.Path.Combine(path, "updates.json"));
        Dispose();
        Directory.Move(path, destination);
        return new { importPath = System.IO.Path.Combine(destination, "updates.json"), people = people.Count,
            photos = photos.Count, unavailablePhotos = confirmedAbsentPhotos,
            omittedPhotos = omitted.Count, enrichmentStatus, unavailableProfileLookups = unavailableProfiles.Count,
            unavailablePhotoLookups = unavailablePhotoIds.Count, warningCount = warnings.Count };
    }

    public static string UserPath(string id) => $"/users/{id}?$select={Fields}";
    public static string ReportsPath(string id) => $"/users/{id}/directReports?$select={Fields}&$top=100";
    public static string ManagerPath(string id) => $"/users/{id}/manager?$select={Fields}";
    public static string PhotoPath(string id) => $"/users/{id}/photo?$select=id,width,height";
    public static bool Alternate(string name) => name.Contains("(NON EA SC ALT)", StringComparison.OrdinalIgnoreCase);

    private void WarmComplete()
    {
        if (complete is not null) return;
        var plan = Plan();
        if (plan.Pending.Length == 0 && plan.Errors.Length == 0) complete = plan;
    }

    private Collection Complete(bool bypassCache = false)
    {
        var collection = !bypassCache && complete is not null ? complete : Plan(bypassCache);
        Require(collection.Pending.Length == 0 && collection.Errors.Length == 0,
            "Directory collection is incomplete: " + JsonSerializer.Serialize(new { collection.Pending, collection.Errors }));
        return complete = collection;
    }

    private Dictionary<string, Receipt> LoadLatestReceipts(bool bypassCache)
    {
        var receiptsDirectory = System.IO.Path.Combine(path, "receipts");
        var files = new DirectoryInfo(receiptsDirectory).GetFiles("*.json");
        Array.Sort(files, static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        var indexFile = System.IO.Path.Combine(path, ".receipt-index.json");
        string? manifest = null;
        if (!bypassCache && files.Length > 0)
        {
            var builder = new StringBuilder(files.Length * 48);
            foreach (var file in files)
                builder.Append(file.Name).Append('\t').Append(file.Length).Append('\t').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
            manifest = Hash(Encoding.UTF8.GetBytes(builder.ToString()));
            if (File.Exists(indexFile))
            {
                try
                {
                    Local(indexFile);
                    var cached = JsonSerializer.Deserialize<ReceiptIndex>(File.ReadAllText(indexFile), CompactJson);
                    if (cached is not null && cached.BatchId == run.BatchId
                        && string.Equals(cached.ManifestSha256, manifest, StringComparison.Ordinal)
                        && cached.Latest.Values.All(r => r.ObservedAt >= run.StartedAt))
                        return new Dictionary<string, Receipt>(cached.Latest, StringComparer.Ordinal);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
                {
                }
            }
        }
        var receipts = files.Select(file => Read<Receipt>(file.FullName)).OrderBy(r => r.ObservedAt).ToArray();
        Require(receipts.All(r => r.ObservedAt >= run.StartedAt), "Old receipts cannot establish fresh collection.");
        var latest = receipts.GroupBy(r => r.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last());
        if (!bypassCache && manifest is not null)
        {
            var temp = System.IO.Path.Combine(path, ".receipt-index." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Local(temp);
                File.WriteAllText(temp, JsonSerializer.Serialize(new ReceiptIndex(run.BatchId, manifest, latest), CompactJson), Encoding.UTF8);
                File.Move(temp, indexFile, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
            }
        }
        return latest;
    }

    private JsonObject PhotoMetadata(string id)
    {
        var collection = Complete();
        Require(Guid.TryParse(id, out _) && collection.People.Any(p => p.Id == id), "Photo is outside the retained population.");
        var receipts = collection.Receipts;
        Require(receipts.TryGetValue(PhotoPath(id), out _), "Fresh photo metadata is missing: " + id);
        return receipts[PhotoPath(id)].Response;
    }

    private void WritePhoto(PhotoEvidence evidence, byte[] bytes)
    {
        SaveBytes(Within(evidence.PhotoPath), bytes);
        Save(System.IO.Path.Combine(path, "photos", evidence.DirectoryId + ".json"), evidence);
    }

    private string ImportsRoot() => System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path))!;
    private string CacheRoot() => System.IO.Path.Combine(ImportsRoot(), ".photo-cache", run.AccountId);
    private string CachePath(string id, string etag) => System.IO.Path.Combine(CacheRoot(), Hash(Encoding.UTF8.GetBytes(id + "\n" + etag)) + ".json");
    private string Within(string relative)
    {
        Require(!System.IO.Path.IsPathRooted(relative), "A local artifact reference must be relative.");
        var result = System.IO.Path.GetFullPath(System.IO.Path.Combine(path, relative));
        Require(result.StartsWith(path + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Artifact escaped the staging folder.");
        Local(result);
        return result;
    }

    public static void ApplyOffice(Dictionary<string, object?> fields, string location, List<string> warnings, string email)
    {
        if (location.Equals("HOME OFFICE", StringComparison.OrdinalIgnoreCase)
            || location.Equals("NO WORKSPACE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var field in new[] { "officeBuilding", "officeNumber" })
                if (!fields.TryAdd(field, null) && fields[field] is not null)
                    warnings.Add($"{email}: directory {location} conflicts with sourced {field}; retained work-profile observation.");
        }
        else if (!Placeholder(location))
        {
            var parts = location.Split('/');
            if (parts.Length > 2 || parts[0].Trim().Length == 0)
            {
                warnings.Add(email + ": ambiguous office location: " + location);
                return;
            }
            fields.TryAdd("officeBuilding", parts[0].Trim());
            if (parts.Length == 2 && parts[1].Trim() is { Length: > 0 } suffix
                && !suffix.Equals("Mobile", StringComparison.OrdinalIgnoreCase)
                && !suffix.Equals("REDMND", StringComparison.OrdinalIgnoreCase))
                fields.TryAdd("officeNumber", suffix);
            else if (!fields.ContainsKey("officeNumber")) warnings.Add(email + ": office number unknown: " + location);
        }
        else if (!fields.ContainsKey("officeBuilding")) warnings.Add(email + ": physical office unknown.");
    }

    private static bool NoPhoto(JsonObject body)
        => body["statusCode"]?.GetValue<int>() == 404 && ErrorCode(body) == "ImageNotFound";
    private static string ErrorCode(JsonObject body)
    {
        for (var error = body["error"] as JsonObject; error is not null; error = error["error"] as JsonObject)
            if (Text(error, "code") is { Length: > 0 } code) return code;
        return "";
    }
    private static void Success(JsonObject body, string operation)
        => Require(body["statusCode"]?.GetValue<int>() == 200 && body["error"] is null, operation + " failed: " + Diagnostic(body));
    private static string Diagnostic(JsonObject body)
        => $"HTTP {body["statusCode"]}: {body["error"]?.ToJsonString() ?? "missing structured data"}";
    private static bool Placeholder(string value) => string.IsNullOrWhiteSpace(value)
        || new[] { "Unassigned", "N/a", "Unknown", "Not available" }.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);
    private static string Text(JsonObject obj, string name) => obj[name]?.GetValue<string>()?.Trim() ?? "";
    private static string Extension(string contentType) => contentType switch
    {
        "image/jpeg" => ".jpg", "image/png" => ".png",
        _ => throw new InvalidOperationException("Only JPEG and PNG photos are supported.")
    };
    public static string Normalize(string value)
    {
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(value);
            Require(uri.Host.Equals("graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
                && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
                && uri.AbsolutePath.StartsWith("/v1.0/users/", StringComparison.Ordinal), "Unexpected continuation source.");
            value = value[value.IndexOf('/', "https://".Length)..]["/v1.0".Length..];
        }
        Require(value.StartsWith("/users/", StringComparison.Ordinal) && !value.Contains('\\')
            && !value.Contains('#'), "Expected a supported server-relative directory path.");
        return value;
    }
    private static void Local(string file)
    {
        var full = System.IO.Path.GetFullPath(file);
        Require(!full.StartsWith(@"\\", StringComparison.Ordinal), "Use local, non-network storage.");
        foreach (var name in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } cloud)
                Require(!full.Equals(System.IO.Path.GetFullPath(cloud), StringComparison.OrdinalIgnoreCase)
                    && !full.StartsWith(System.IO.Path.GetFullPath(cloud).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase),
                    "Employee data must remain outside cloud-synced folders.");
        for (var current = full; current is not null; current = System.IO.Path.GetDirectoryName(current))
            if (File.Exists(current) || Directory.Exists(current))
                Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "Use paths without junctions or symbolic links.");
    }
    private static T Read<T>(string file)
    {
        Local(file);
        return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json)
            ?? throw new InvalidOperationException("Missing JSON value: " + file);
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Save(string file, object value) => SaveBytes(file, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json) + "\n"));
    private static void SaveBytes(string file, byte[] bytes)
    {
        Local(file);
        var temp = file + "." + Guid.NewGuid();
        File.WriteAllBytes(temp, bytes);
        try { File.Move(temp, file, overwrite: true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void Immutable(string file, byte[] bytes)
    {
        Local(file);
        if (File.Exists(file))
        {
            Require(File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes), "Existing evidence changed: " + file);
            return;
        }
        var temp = file + "." + Guid.NewGuid();
        File.WriteAllBytes(temp, bytes);
        try { File.Move(temp, file); }
        catch (IOException) when (File.Exists(file))
        {
            Require(File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes), "Concurrent evidence differs: " + file);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose()
    {
        lease?.Dispose();
        lease = null;
    }
    private void FreshPayload(string file)
    {
        Local(file);
        Require(File.Exists(file) && File.GetLastWriteTimeUtc(file) >= run.StartedAt.UtcDateTime,
            "Use the newly returned full tool payload, not a previous run's response.");
    }
}
