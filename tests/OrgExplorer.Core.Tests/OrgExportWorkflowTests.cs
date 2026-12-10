using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed partial class OrgExportTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Atomic_start_enables_standing_recovery_before_the_first_failed_read(int workers)
    {
        var started = ExportSession.Start("Fictitious root", RootId, AccountId, workers, root);
        using var session = ExportSession.Open(started.RunPath);
        Assert.NotNull(session.SourceStatus().BestEffortEnrichment);
        FinishSource(session, session.ClaimSource("first", "profile", [RootId]), new JsonObject { ["statusCode"] = 503 });
        var retry = session.ClaimSource("retry", "profile", [RootId]);
        Assert.NotNull(retry.ClaimId);
        FinishSource(session, retry, new JsonObject { ["statusCode"] = 503 });
        Assert.Equal("unavailable", session.SourceStatus().Reads.Single().State);
        Assert.NotNull(session.ClaimSource("unrelated", "profile", [ChildId]).ClaimId);
        var state = JsonSerializer.Deserialize<ExportSession.Run>(
            File.ReadAllText(Path.Combine(started.RunPath, "state.json")), ExportSession.Json)!;
        Assert.Equal(workers, state.WorkerLimit);
        Assert.Equal(started.Collector, state.Collector);
        Assert.Equal(64, started.Collector.AssemblySha256.Length);
        Assert.Equal(64, started.Collector.ProtocolSha256.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_upgrade_preserves_unversioned_policy_attempts_and_original_bytes(bool bestEffort)
    {
        var path = bestEffort ? ExportSession.Start("Fictitious root", RootId, AccountId, importsRoot: root).RunPath : NewRun();
        using (var session = ExportSession.Open(path))
        {
            FinishSource(session, session.ClaimSource("first", "profile", [RootId]), new JsonObject { ["statusCode"] = 503 });
            if (!bestEffort) session.BeginSourceRecovery();
            FinishSource(session, session.ClaimSource("retry", "profile", [RootId]), new JsonObject { ["statusCode"] = 503 });
        }
        var originals = MakeUnversioned(path);
        var before = JsonNode.Parse(originals.Sources)!.AsObject();
        Assert.Contains("upgrade-run", Assert.Throws<InvalidOperationException>(() => ExportSession.Open(path)).Message);

        ExportSession.UpgradeRun(path, "Resume this stopped run with explicit versioned state.");

        Assert.Equal(originals.Run, File.ReadAllBytes(Path.Combine(path, "state-upgrade", "state.original.json")));
        Assert.Equal(originals.Sources, File.ReadAllBytes(Path.Combine(path, "state-upgrade", "sources.original.json")));
        var after = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "source-coordination.json")))!;
        Assert.True(JsonNode.DeepEquals(before["reads"], after["reads"]));
        Assert.True(JsonNode.DeepEquals(before["bestEffortEnrichment"], after["bestEffortEnrichment"]));
        Assert.True(JsonNode.DeepEquals(before["recoveryConsumed"], after["recoveryConsumed"]));
        using var resumed = ExportSession.Open(path);
        Assert.Equal(2, resumed.SourceStatus().Reads.Single().Attempts.Count);
        Assert.Null(resumed.ClaimSource("third-attempt", "profile", [RootId]).ClaimId);
        Assert.Equal(bestEffort, resumed.SourceStatus().BestEffortEnrichment is not null);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("legacy-extension")]
    [InlineData("active")]
    [InlineData("sealed")]
    public void Upgrade_refuses_unsafe_or_unknown_states_without_overwriting_them(string fault)
    {
        var path = NewRun();
        if (fault == "active")
            using (var session = ExportSession.Open(path))
                Assert.NotNull(session.ClaimSource("unfinished", "profile", [RootId]).ClaimId);
        MakeUnversioned(path);
        var stateFile = Path.Combine(path, "state.json");
        var sourcesFile = Path.Combine(path, "source-coordination.json");
        if (fault == "future")
        {
            var state = JsonNode.Parse(File.ReadAllText(stateFile))!;
            state["stateVersion"] = ExportSession.CollectorStateVersion + 1;
            state["futureProperty"] = true;
            Save(stateFile, state);
        }
        if (fault == "legacy-extension")
        {
            var sources = JsonNode.Parse(File.ReadAllText(sourcesFile))!;
            sources["profileDeferrals"] = new JsonArray();
            Save(sourcesFile, sources);
        }
        if (fault == "sealed") File.WriteAllText(Path.Combine(path, ".sealed"), "{}");
        var originalState = File.ReadAllBytes(stateFile);
        var originalSources = File.ReadAllBytes(sourcesFile);

        Assert.NotNull(Record.Exception(() => ExportSession.UpgradeRun(path, "Explicit upgrade.")));

        Assert.Equal(originalState, File.ReadAllBytes(stateFile));
        Assert.Equal(originalSources, File.ReadAllBytes(sourcesFile));
        Assert.False(Directory.Exists(Path.Combine(path, "state-upgrade")));
    }

    [Fact]
    public void Upgrade_resumes_an_interrupted_replacement_from_its_recorded_targets()
    {
        var path = NewRun();
        using (var session = ExportSession.Open(path))
            FinishSource(session, session.ClaimSource("completed", "profile", [RootId]), Ok(new JsonObject()));
        var originals = MakeUnversioned(path);
        ExportSession.UpgradeRun(path, "Original upgrade authorization.");
        var journalFile = Path.Combine(path, "state-upgrade", "upgrade.json");
        var journal = JsonNode.Parse(File.ReadAllText(journalFile))!;
        journal["completedAt"] = null;
        Save(journalFile, journal);
        File.WriteAllBytes(Path.Combine(path, "state.json"), originals.Run);

        ExportSession.UpgradeRun(path, "Resume the original journal without replacing its approval.");

        Assert.NotNull(JsonNode.Parse(File.ReadAllText(journalFile))!["completedAt"]);
        Assert.Equal("Original upgrade authorization.", JsonNode.Parse(File.ReadAllText(journalFile))!["reason"]!.GetValue<string>());
        using var sessionAfter = ExportSession.Open(path);
        Assert.Single(sessionAfter.SourceStatus().Reads.Single().Attempts);
        Assert.Null(sessionAfter.ClaimSource("replay", "profile", [RootId]).ClaimId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Persistent_job_leases_enforce_serial_or_two_worker_limits_without_duplicate_assignments(int workers)
    {
        var path = SeedWorkflow(33, workers);
        string[] planned;
        using (var planner = ExportSession.Open(path))
            planned = JsonSerializer.SerializeToNode(planner.Jobs())!["jobFiles"]!.AsArray()
                .Select(file => file!.GetValue<string>()).ToArray();
        var dispatched = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            using var session = ExportSession.Open(path);
            return session.NextJob("worker-" + index);
        })));
        var granted = dispatched.Where(result => result.Job is not null).Select(result => result.Job!).ToArray();
        Assert.Equal(workers, granted.Length);
        Assert.Equal(workers, granted.Select(job => job.JobId).Distinct().Count());
        using var resumed = ExportSession.Open(path);
        foreach (var lease in granted) Assert.Null(resumed.NextJob(lease.Worker).Job);
        Assert.Equal(workers, resumed.SourceStatus().CollectionJobs.Count(job => job.State == "assigned"));
        Assert.Equal(33, resumed.SourceStatus().CollectionJobs.Sum(job => job.DirectoryIds.Length));
        Assert.Equal(planned.Order(), resumed.SourceStatus().CollectionJobs.Select(job => Path.Combine(path, job.JobFile)).Order());
    }

    [Fact]
    public void Job_handoff_preserves_completed_source_work_and_rejects_active_or_late_owners()
    {
        var path = SeedWorkflow();
        using var session = ExportSession.Open(path);
        var original = session.NextJob("original").Job!;
        var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(original.JobFile), ExportSession.Json)![0];
        var active = session.ClaimSource("original", "profile", [person.Id]);
        Assert.Throws<InvalidOperationException>(() => session.ResumeJob(original.JobId, "replacement", "Original worker stopped."));
        FinishSource(session, active, Ok(new JsonObject()));
        var originalAttempts = JsonSerializer.Serialize(session.SourceStatus().Reads.Single(read => read.Kind == "profile"
            && read.Target == person.Id).Attempts, ExportSession.Json);

        var replacement = session.ResumeJob(original.JobId, "replacement", "Original worker confirmed stopped after retaining its source result.");

        Assert.Equal(original.JobFile, replacement.JobFile);
        Assert.Equal(originalAttempts, JsonSerializer.Serialize(session.SourceStatus().Reads.Single(read => read.Kind == "profile"
            && read.Target == person.Id).Attempts, ExportSession.Json));
        Assert.Throws<InvalidOperationException>(() => session.FinishJob("original", original.JobId));
        CompleteFixtureJob(session, replacement);
        session.FinishJob("replacement", replacement.JobId);
        Assert.Single(session.SourceStatus().CollectionJobs.Single(job => job.JobId == original.JobId).Handoffs);
    }

    [Fact]
    public void Preparation_builds_one_exact_claim_bound_request_and_observation_uses_original_lookup_time()
    {
        var path = SeedWorkflow();
        using var session = ExportSession.Open(path);
        var lease = session.NextJob("worker").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(lease.JobFile), ExportSession.Json)!;
        var targets = Path.Combine(root, "workflow-profile-targets.json");
        Save(targets, new[] { people[0].Id });
        var events = Path.Combine(root, "workflow-native.jsonl");
        File.WriteAllText(events, "");
        Assert.Throws<InvalidOperationException>(() => session.PrepareSource("worker", "profile", targets, "workiq-retrieve", events));
        Assert.DoesNotContain(session.SourceStatus().Reads, read => read.State == "active");
        var prepared = session.PrepareSource("worker", "profile", targets, "workiq-retrieve", events, "native-worker");
        var request = prepared.Request!;
        Assert.Equal(request.Arguments.ToJsonString(), JsonNode.Parse(File.ReadAllText(prepared.DescriptorFile!))!["arguments"]!.ToJsonString());
        Assert.Contains(people[0].Id, request.Arguments["query"]!.GetValue<string>());
        Assert.Contains(people[0].Email, request.Arguments["query"]!.GetValue<string>());
        Assert.Equal("grounding", request.Arguments["strategy"]!.GetValue<string>());
        Assert.Equal("People", request.Arguments["capabilities"]![0]!["name"]!.GetValue<string>());
        AppendEvent(events, "tool.execution_start", new { toolCallId = "profile", toolName = request.ToolName,
            arguments = request.Arguments }, "native-worker");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "profile", success = true,
            result = new { content = "{\"hits\":[]}" } }, "native-worker");
        var captured = session.Capture(prepared.TicketFile!);
        FinishSource(session, prepared.Claim, Ok(JsonNode.Parse(File.ReadAllText(captured.ResponseFile))!.AsObject()));
        var draft = Path.Combine(root, "workflow-fields.json");
        Save(draft, new ExportSession.ProfileDraft(UnknownFields()));

        session.RecordProfileDraft(people[0].Id, Path.Combine(Path.GetDirectoryName(prepared.TicketFile!)!, "capture.json"), draft, "worker");

        var observation = JsonSerializer.Deserialize<ExportSession.Observation>(
            File.ReadAllText(Path.Combine(path, "profiles", people[0].Id + ".json")), ExportSession.Json)!;
        Assert.Single(observation.EvidenceFiles);
        var actual = JsonNode.Parse(File.ReadAllText(captured.StartFile))!["timestamp"]!.GetValue<DateTimeOffset>();
        Assert.Equal(actual, observation.ObservedAt);
        Assert.Throws<InvalidOperationException>(() => session.RecordProfileDraft(people[1].Id,
            Path.Combine(Path.GetDirectoryName(prepared.TicketFile!)!, "capture.json"), draft, "worker"));
        Assert.Throws<InvalidOperationException>(() => session.FinishJob("worker", lease.JobId));
    }

    [Fact]
    public void Preparation_enforces_the_host_batch_limit_before_spending_a_source_attempt()
    {
        var started = ExportSession.Start("Fictitious root", RootId, AccountId, importsRoot: root);
        using var session = ExportSession.Open(started.RunPath);
        var targets = Path.Combine(root, "too-many-workflow-targets.json");
        Save(targets, Enumerable.Range(1, 26).Select(index =>
            ExportSession.UserPath($"40000000-0000-0000-0000-{index:000000000000}")).ToArray());
        var events = Path.Combine(root, "too-many-events.jsonl");
        File.WriteAllText(events, "");
        Assert.Throws<InvalidOperationException>(() => session.PrepareSource("coordinator", "structured", targets, "workiq-fetch", events));
        Assert.Empty(session.SourceStatus().Reads);
    }

    [Fact]
    public void End_to_end_workflow_finishes_degraded_without_extra_approval_and_reports_sample_based_estimates()
    {
        var path = SeedWorkflow(unavailableMetadata: true);
        var clock = new CollectionClock(DateTimeOffset.UtcNow);
        using (var session = ExportSession.Open(path, sourceClock: clock))
        {
            var first = session.NextJob("first").Job!;
            var second = session.NextJob("second").Job!;
            Assert.Null(session.NextJob("third").Job);
            Assert.Null(JsonSerializer.SerializeToNode(session.Status())!["estimatedRemainingMinutes"]);
            CompleteFixtureJob(session, first);
            clock.Now = clock.Now.AddMinutes(2);
            session.FinishJob("first", first.JobId);
            var status = JsonSerializer.SerializeToNode(session.Status())!;
            Assert.True(status["estimatedRemainingMinutes"]!.GetValue<double>() > 0);
            Assert.Equal(1, status["photos"]!["unavailable"]!.GetValue<int>());
            CompleteFixtureJob(session, second, unavailableProfile: true);
            clock.Now = clock.Now.AddMinutes(1);
            session.FinishJob("second", second.JobId);
            Assert.Equal("publish", JsonSerializer.SerializeToNode(session.Status())!["phase"]!.GetValue<string>());
        }
        using var publisher = ExportSession.Open(path, publishing: true);
        var result = JsonSerializer.SerializeToNode(publisher.Publish())!;
        Assert.Equal(17, result["people"]!.GetValue<int>());
        Assert.Equal("degraded", result["enrichmentStatus"]!.GetValue<string>());
        Assert.Equal(1, result["unavailableProfileLookups"]!.GetValue<int>());
        Assert.Equal(1, result["unavailablePhotoLookups"]!.GetValue<int>());
        var people = JsonNode.Parse(File.ReadAllText(result["importPath"]!.GetValue<string>()))!["people"]!.AsArray();
        Assert.Equal(17, people.Count);
        Assert.All(people, person => Assert.False(person!.AsObject().ContainsKey("photoPath")));
    }

    [Fact]
    public async Task Cli_workflow_dispatches_prepares_records_hands_off_and_finishes_without_private_scripts()
    {
        var path = SeedWorkflow(people: 1);
        var dispatched = await RunCli("next-job", path, "cli-worker");
        Assert.True(dispatched.ExitCode == 0, dispatched.Error);
        var lease = JsonSerializer.Deserialize<ExportSession.JobDispatch>(dispatched.Output, ExportSession.Json)!.Job!;
        var events = Path.Combine(root, "cli-workflow.jsonl");
        File.WriteAllText(events, "");
        var preparedResult = await RunCli("prepare-next", path, "cli-worker", "profile", "workiq-retrieve", events, "native-cli-worker");
        Assert.True(preparedResult.ExitCode == 0, preparedResult.Error);
        var prepared = JsonSerializer.Deserialize<ExportSession.PreparedSource>(preparedResult.Output, ExportSession.Json)!;
        AppendEvent(events, "tool.execution_start", new { toolCallId = "cli-profile", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments }, "native-cli-worker");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "cli-profile", success = true,
            result = new { content = "{\"hits\":[]}" } }, "native-cli-worker");
        using (var session = ExportSession.Open(path))
        {
            var captured = session.Capture(prepared.TicketFile!);
            FinishSource(session, prepared.Claim, Ok(JsonNode.Parse(File.ReadAllText(captured.ResponseFile))!.AsObject()));
        }
        var draft = Path.Combine(root, "cli-workflow-fields.json");
        Save(draft, new ExportSession.ProfileDraft(UnknownFields()));
        var recorded = await RunCli("record-profile", path, "cli-worker", RootId,
            Path.Combine(Path.GetDirectoryName(prepared.TicketFile!)!, "capture.json"), draft);
        Assert.True(recorded.ExitCode == 0, recorded.Error);
        var resumed = await RunCli("resume-job", path, lease.JobId, "coordinator", "The original worker confirmed stopped after persisting its observation.");
        Assert.True(resumed.ExitCode == 0, resumed.Error);
        var stale = await RunCli("finish-job", path, "cli-worker", lease.JobId);
        Assert.Equal(1, stale.ExitCode);
        var finished = await RunCli("finish-job", path, "coordinator", lease.JobId);
        Assert.True(finished.ExitCode == 0, finished.Error);
        var status = await RunCli("status", path);
        Assert.True(status.ExitCode == 0, status.Error);
        var summary = JsonNode.Parse(status.Output)!;
        Assert.Equal("publish", summary["phase"]!.GetValue<string>());
        Assert.Equal(1, summary["jobs"]!["completed"]!.GetValue<int>());
        Assert.False(summary.AsObject().ContainsKey("reads"));
        using var check = ExportSession.Open(path);
        Assert.Single(check.SourceStatus().Reads.Single(read => read.Kind == "profile").Attempts);
    }

    [Fact]
    public async Task Cli_finishes_captured_structured_batches_without_rebuilding_response_payloads()
    {
        var path = NewRun();
        var events = Path.Combine(root, "finish-capture.jsonl");
        File.WriteAllText(events, "");
        var targets = Path.Combine(root, "finish-capture-targets.json");
        Save(targets, new[] { ExportSession.UserPath(RootId), ExportSession.ReportsPath(RootId) });
        ExportSession.PreparedSource prepared;
        using (var session = ExportSession.Open(path))
            prepared = session.PrepareSource("coordinator", "structured", targets, "workiq-fetch", events);
        AppendEvent(events, "tool.execution_start", new { toolCallId = "batch", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments });
        var response = new JsonObject
        {
            ["results"] = new JsonArray(Ok(User(RootId)), new JsonObject { ["statusCode"] = 503 })
        }.ToJsonString();
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "batch", success = false,
            result = new { content = "Output too large to display.\nFull output saved to: unverified.json" },
            error = new { message = "MCP server 'workiq': " + response } });

        var result = await RunCli("finish-capture", path, prepared.TicketFile!);

        Assert.True(result.ExitCode == 0, result.Error);
        using var check = ExportSession.Open(path);
        Assert.Equal("completed", check.SourceStatus().Reads.Single(read => read.Target == ExportSession.UserPath(RootId)).State);
        Assert.Equal("failed", check.SourceStatus().Reads.Single(read => read.Target == ExportSession.ReportsPath(RootId)).State);
        Assert.Equal(503, check.Plan().Receipts[ExportSession.ReportsPath(RootId)].Response["statusCode"]!.GetValue<int>());
        Assert.All(check.SourceStatus().Reads, read => Assert.Single(read.Attempts));
    }

    [Fact]
    public void Directory_preparation_retains_the_eligible_failed_path_after_mixed_batch_ingestion()
    {
        var path = ExportSession.Start("Fictitious root", RootId, AccountId, importsRoot: root).RunPath;
        using var session = ExportSession.Open(path);
        var events = Path.Combine(root, "directory-retry.jsonl");
        File.WriteAllText(events, "");
        var targets = Path.Combine(root, "directory-retry-targets.json");
        Save(targets, new[] { ExportSession.UserPath(RootId), ExportSession.ReportsPath(RootId), ExportSession.ManagerPath(RootId) });
        var first = session.PrepareSource("coordinator", "structured", targets, "workiq-fetch", events);
        AppendEvent(events, "tool.execution_start", new { toolCallId = "directory", toolName = first.Request!.ToolName,
            arguments = first.Request.Arguments });
        var responses = new JsonObject
        {
            ["results"] = new JsonArray(Ok(User(RootId)), new JsonObject { ["statusCode"] = 503 }, Missing("Request_ResourceNotFound"))
        }.ToJsonString();
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "directory", success = false,
            result = new { content = responses } });
        session.FinishCapturedSource(first.TicketFile!);
        Assert.Empty(session.Plan().Pending);
        Assert.NotEmpty(session.Plan().Errors);
        var summary = JsonSerializer.SerializeToNode(session.Status())!;
        Assert.Contains(summary["directoryWork"]!.AsArray(), target => target!.GetValue<string>() == ExportSession.ReportsPath(RootId));

        var retry = session.PrepareNextSource("coordinator", "directory", "workiq-fetch", events);

        Assert.NotNull(retry.Claim.ClaimId);
        Assert.Equal([ExportSession.ReportsPath(RootId)], retry.Claim.Targets);
        Assert.Single(session.SourceStatus().Reads.Single(read => read.Target == ExportSession.UserPath(RootId)).Attempts);
        Assert.Equal(2, session.SourceStatus().Reads.Single(read => read.Target == ExportSession.ReportsPath(RootId)).Attempts.Count);
        var ledger = File.ReadAllBytes(Path.Combine(path, "source-coordination.json"));
        Assert.Throws<InvalidOperationException>(() => session.FinishCapturedSource(first.TicketFile!));
        Assert.Equal(ledger, File.ReadAllBytes(Path.Combine(path, "source-coordination.json")));
    }

    [Theory]
    [InlineData("profile", false)]
    [InlineData("profile", true)]
    [InlineData("photo", false)]
    [InlineData("photo", true)]
    public void Source_claims_reject_wrong_job_scope_and_stale_owners_without_spending_attempts(string kind, bool handedOff)
    {
        var path = SeedWorkflow(rootPhoto: true);
        using var session = ExportSession.Open(path);
        var original = session.NextJob("original").Job!;
        var other = session.NextJob("other").Job!;
        string Target(string id) => kind == "profile" ? id : $"/users/{id}/photo/$value";
        var originalTarget = Target(original.JobId);
        if (handedOff) session.ResumeJob(original.JobId, "replacement", "The original worker stopped before its source request.");
        var originalLedger = File.ReadAllBytes(Path.Combine(path, "source-coordination.json"));
        string[] targets = handedOff ? [originalTarget]
            : kind == "profile" ? [originalTarget, Target(other.JobId)] : [Target(other.JobId)];

        Assert.Throws<InvalidOperationException>(() => session.ClaimSource("original", kind, targets));
        Assert.Equal(originalLedger, File.ReadAllBytes(Path.Combine(path, "source-coordination.json")));
        var granted = session.ClaimSource(handedOff ? "replacement" : "original", kind, [originalTarget]);
        Assert.NotNull(granted.ClaimId);
        Assert.Single(session.SourceStatus().Reads.Single(read => read.Kind == kind && read.Target == originalTarget).Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Finish_capture_resumes_local_materialization_after_source_completion_without_another_attempt(bool photo)
    {
        var path = photo ? SeedWorkflow(people: 1, rootPhoto: true) : NewRun();
        var events = Path.Combine(root, "resume-materialization.jsonl");
        File.WriteAllText(events, "");
        var targets = Path.Combine(root, "resume-materialization-targets.json");
        Save(targets, new[] { photo ? $"/users/{RootId}/photo/$value" : ExportSession.UserPath(RootId) });
        var blocker = photo ? Path.Combine(path, "photos", RootId + ".png") : Path.Combine(path, "receipts");
        ExportSession.PreparedSource prepared;
        using (var session = ExportSession.Open(path))
        {
            if (photo) session.NextJob("coordinator");
            prepared = session.PrepareSource("coordinator", photo ? "photo" : "structured", targets, "workiq-fetch", events);
            AppendEvent(events, "tool.execution_start", new { toolCallId = "materialize", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments });
            var response = photo ? File.ReadAllText(Blob())
                : new JsonObject { ["results"] = new JsonArray(Ok(User(RootId))) }.ToJsonString();
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "materialize", success = true,
                result = new { content = response } });
            if (photo) Directory.CreateDirectory(blocker);
            else
            {
                Directory.Move(blocker, blocker + ".retained");
                File.WriteAllText(blocker, "Fictitious local materialization failure.");
            }
            if (photo) Assert.Throws<UnauthorizedAccessException>(() => session.FinishCapturedSource(prepared.TicketFile!));
            else Assert.ThrowsAny<IOException>(() => session.FinishCapturedSource(prepared.TicketFile!));
            Assert.All(session.SourceStatus().Reads.Where(read => read.Attempts[^1].ClaimId == prepared.Claim.ClaimId),
                read => Assert.Equal("completed", read.State));
        }
        if (photo) Directory.Delete(blocker);
        else
        {
            File.Delete(blocker);
            Directory.Move(blocker + ".retained", blocker);
        }
        using var resumed = ExportSession.Open(path);
        var before = JsonSerializer.Serialize(resumed.SourceStatus().Reads, ExportSession.Json);

        resumed.FinishCapturedSource(prepared.TicketFile!);

        Assert.Equal(before, JsonSerializer.Serialize(resumed.SourceStatus().Reads, ExportSession.Json));
        var files = Directory.GetFiles(Path.Combine(path, photo ? "photos" : "receipts")).Order().ToArray();
        var bytes = files.Select(File.ReadAllBytes).ToArray();
        if (photo) Assert.Equal(Png, File.ReadAllBytes(blocker));
        else Assert.Equal(RootId, resumed.Plan().Receipts[ExportSession.UserPath(RootId)].Response["data"]!["id"]!.GetValue<string>());
        resumed.FinishCapturedSource(prepared.TicketFile!);
        Assert.Equal(files, Directory.GetFiles(Path.Combine(path, photo ? "photos" : "receipts")).Order().ToArray());
        for (var index = 0; index < files.Length; index++) Assert.Equal(bytes[index], File.ReadAllBytes(files[index]));
        Assert.Equal(before, JsonSerializer.Serialize(resumed.SourceStatus().Reads, ExportSession.Json));
    }

    [Fact]
    public void Mixed_profile_capture_records_only_completed_identities_despite_aggregate_tool_failure()
    {
        var path = SeedWorkflow(people: 2);
        using var session = ExportSession.Open(path);
        var job = session.NextJob("coordinator").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
        var events = Path.Combine(root, "mixed-profile-workflow.jsonl");
        File.WriteAllText(events, "");
        var prepared = session.PrepareNextSource("coordinator", "profile", "workiq-retrieve", events);
        AppendEvent(events, "tool.execution_start", new { toolCallId = "mixed", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments });
        var success = Ok(new JsonObject { ["directoryId"] = people[0].Id, ["hits"] = new JsonArray() });
        var failure = new JsonObject { ["statusCode"] = 503 };
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "mixed", success = false,
            result = new { content = new JsonObject { ["results"] = new JsonArray(success.DeepClone(), failure.DeepClone()) }.ToJsonString() } });
        session.Capture(prepared.TicketFile!);
        var results = Path.Combine(root, "mixed-profile-outcomes.json");
        Save(results, new[] { new ExportSession.SourceResult(people[0].Id, success), new ExportSession.SourceResult(people[1].Id, failure) });
        session.FinishSource(prepared.Claim.ClaimId!.Value, results);
        var draft = Path.Combine(root, "mixed-profile-draft.json");
        Save(draft, new ExportSession.ProfileDraft(UnknownFields()));

        session.RecordProfileDraft(people[0].Id, prepared.CaptureFile!, draft, "coordinator");

        Assert.True(File.Exists(Path.Combine(path, "profiles", people[0].Id + ".json")));
        Assert.Throws<InvalidOperationException>(() => session.RecordProfileDraft(people[1].Id, prepared.CaptureFile!, draft, "coordinator"));
        FinishSource(session, session.ClaimSource("coordinator", "profile", [people[1].Id]), failure.DeepClone().AsObject());
        session.FinishJob("coordinator", job.JobId);
        Assert.Equal("complete", session.SourceStatus().CollectionJobs.Single().State);
    }

    [Fact]
    public void Directory_preparation_skips_exhausted_uncaptured_paths_but_retains_their_publication_blockers()
    {
        var path = ExportSession.Start("Fictitious root", RootId, AccountId, importsRoot: root).RunPath;
        using var session = ExportSession.Open(path);
        Ingest(session, (ExportSession.UserPath(RootId), Ok(User(RootId))),
            (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
            (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(User(ChildId), User(AltId)) })));
        var events = Path.Combine(root, "exhausted-directory.jsonl");
        File.WriteAllText(events, "");
        var targets = Path.Combine(root, "exhausted-directory-targets.json");
        Save(targets, new[] { ExportSession.ReportsPath(ChildId) });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var prepared = session.PrepareSource("coordinator", "structured", targets, "workiq-fetch", events);
            AppendEvent(events, "tool.execution_start", new { toolCallId = "uncaptured-" + attempt,
                toolName = prepared.Request!.ToolName, arguments = prepared.Request.Arguments });
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "uncaptured-" + attempt, success = false,
                result = new { content = "{\"results\":[]}" } });
            session.FailCapture(prepared.Claim.ClaimId!.Value, prepared.TicketFile!, "The original stopped call returned an incomplete batch.");
        }

        var unrelated = session.PrepareNextSource("coordinator", "directory", "workiq-fetch", events);

        Assert.NotNull(unrelated.Claim.ClaimId);
        Assert.Equal([ExportSession.ReportsPath(AltId)], unrelated.Claim.Targets);
        Assert.Contains(ExportSession.ReportsPath(ChildId), session.Plan().Pending);
        var exhausted = session.SourceStatus().Reads.Single(read => read.Target == ExportSession.ReportsPath(ChildId));
        Assert.Equal(2, exhausted.Attempts.Count);
        Assert.False(exhausted.RecoveryEligible);
        Assert.False(exhausted.AccountedFor);
        Assert.DoesNotContain(JsonSerializer.SerializeToNode(session.Status())!["directoryWork"]!.AsArray(),
            target => target!.GetValue<string>() == ExportSession.ReportsPath(ChildId));
    }

    [Fact]
    public void Photo_preparation_skips_future_cache_runs_but_explicit_open_and_upgrade_still_refuse_them()
    {
        var path = SeedWorkflow(people: 1, rootPhoto: true);
        var future = NewRun("20000000-0000-0000-0000-000000000002");
        var stateFile = Path.Combine(future, "state.json");
        var state = JsonNode.Parse(File.ReadAllText(stateFile))!;
        state["stateVersion"] = ExportSession.CollectorStateVersion + 1;
        state["futureProperty"] = true;
        Save(stateFile, state);
        var original = File.ReadAllBytes(stateFile);
        using var session = ExportSession.Open(path);
        session.NextJob("coordinator");
        var events = Path.Combine(root, "future-cache.jsonl");
        File.WriteAllText(events, "");

        var prepared = session.PrepareNextSource("coordinator", "photo", "workiq-fetch_blob", events);

        Assert.NotNull(prepared.Claim.ClaimId);
        Assert.Equal($"/users/{RootId}/photo/$value", prepared.Request!.Arguments["path"]!.GetValue<string>());
        Assert.Throws<NotSupportedException>(() => ExportSession.Open(future));
        Assert.Throws<NotSupportedException>(() => ExportSession.UpgradeRun(future, "Unsupported future version."));
        Assert.Equal(original, File.ReadAllBytes(stateFile));
    }

    [Fact]
    public async Task Cli_upgrade_requires_explicit_reason_and_preserves_a_legacy_strict_run()
    {
        var path = NewRun();
        MakeUnversioned(path);
        var rejected = await RunCli("upgrade-run", path, "");
        Assert.Equal(1, rejected.ExitCode);
        var upgraded = await RunCli("upgrade-run", path, "Explicitly upgrade the stopped legacy run.");
        Assert.True(upgraded.ExitCode == 0, upgraded.Error);
        using var session = ExportSession.Open(path);
        Assert.Null(session.SourceStatus().BestEffortEnrichment);
    }

    [Theory]
    [InlineData("record-profile")]
    [InlineData("profile")]
    [InlineData("profiles")]
    public void Observation_writes_without_current_ownership_cannot_overwrite_retained_interpretations_after_handoff(string command)
    {
        var path = SeedWorkflow(people: 1);
        using var session = ExportSession.Open(path);
        var person = session.Plan().People.Single();
        session.Profile(RootId, ProfileInput(session, person, sourceCompleted: false));
        var original = session.NextJob("original").Job!;
        var prepared = CompleteCapturedWorkflowProfile(session, "original", "ownerless-profile");
        session.ResumeJob(original.JobId, "replacement", "The original worker stopped after completing its lookup.");
        var prior = File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json"));
        var ledger = File.ReadAllBytes(Path.Combine(path, "source-coordination.json"));
        var input = ProfileInput(session, person, sourceCompleted: false);
        var late = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(input), ExportSession.Json)!;
        late.Fields["officeCountry"] = new("value", "Fictitious stale country", "Stale worker interpretation.");
        Save(input, late);
        var draft = Path.Combine(root, "ownerless-fields.json");
        Save(draft, new ExportSession.ProfileDraft(late.Fields));
        var batch = Path.Combine(root, "ownerless-batch.json");
        Save(batch, new[] { input });

        Assert.ThrowsAny<InvalidOperationException>(() =>
        {
            if (command == "record-profile") session.RecordProfileDraft(RootId, prepared.CaptureFile!, draft);
            else if (command == "profile") session.Profile(RootId, input);
            else session.Profiles(batch);
        });

        Assert.Equal(prior, File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json")));
        Assert.Equal(ledger, File.ReadAllBytes(Path.Combine(path, "source-coordination.json")));
        Assert.False(Directory.Exists(Path.Combine(path, "profile-errors")));
        Assert.False(File.Exists(Path.Combine(path, "workers", "observations", RootId + ".json")));
    }

    [Fact]
    public async Task Cli_observation_handoff_reuses_completed_evidence_and_rejects_all_late_owner_write_paths()
    {
        var path = SeedWorkflow(people: 1);
        using var session = ExportSession.Open(path);
        var original = session.NextJob("original").Job!;
        var prepared = CompleteCapturedWorkflowProfile(session, "original", "retained-owner-profile");
        session.ResumeJob(original.JobId, "replacement", "The original worker stopped after preserving complete evidence.");
        var draft = Path.Combine(root, "replacement-fields.json");
        Save(draft, new ExportSession.ProfileDraft(UnknownFields()));

        var recorded = await RunCli("record-profile", path, "replacement", RootId, prepared.CaptureFile!, draft);

        Assert.True(recorded.ExitCode == 0, recorded.Error);
        var observationFile = Path.Combine(path, "profiles", RootId + ".json");
        var inputFile = Path.Combine(path, "workers", "observations", RootId + ".json");
        var priorObservation = File.ReadAllBytes(observationFile);
        var priorInput = File.ReadAllBytes(inputFile);
        var priorLedger = File.ReadAllBytes(Path.Combine(path, "source-coordination.json"));
        var late = JsonSerializer.Deserialize<ExportSession.Observation>(
            File.ReadAllText(observationFile), ExportSession.Json)!;
        late.Fields["officeCountry"] = new("value", "Fictitious stale country", "Stale worker interpretation.");
        Save(draft, new ExportSession.ProfileDraft(late.Fields));
        var lateInput = Path.Combine(root, "late-owner-observation.json");
        Save(lateInput, late);
        var batch = Path.Combine(root, "late-owner-batch.json");
        Save(batch, new[] { lateInput });
        foreach (var arguments in new[]
        {
            new[] { "record-profile", path, "original", RootId, prepared.CaptureFile!, draft },
            new[] { "profile", path, RootId, lateInput, "original" },
            new[] { "profiles", path, batch, "original" }
        })
        {
            var stale = await RunCli(arguments);
            Assert.Equal(1, stale.ExitCode);
            Assert.Contains("current", stale.Error);
            Assert.Equal(priorObservation, File.ReadAllBytes(observationFile));
            Assert.Equal(priorInput, File.ReadAllBytes(inputFile));
            Assert.Equal(priorLedger, File.ReadAllBytes(Path.Combine(path, "source-coordination.json")));
            Assert.False(Directory.Exists(Path.Combine(path, "profile-errors")));
        }
        var observation = JsonSerializer.Deserialize<ExportSession.Observation>(
            File.ReadAllText(observationFile), ExportSession.Json)!;
        var capture = JsonSerializer.Deserialize<ExportSession.CapturedResult>(
            File.ReadAllText(prepared.CaptureFile!), ExportSession.Json)!;
        Assert.Equal(JsonNode.Parse(File.ReadAllText(capture.StartFile))!["timestamp"]!.GetValue<DateTimeOffset>(),
            observation.ObservedAt);
        Assert.Single(session.SourceStatus().Reads.Single(read => read.Kind == "profile").Attempts);
        session.FinishJob("replacement", original.JobId);
    }

    [Fact]
    public void Batch_observations_cannot_write_another_owners_person_or_failure_diagnostics()
    {
        var path = SeedWorkflow();
        using var session = ExportSession.Open(path);
        session.NextJob("first");
        var other = session.NextJob("other").Job!;
        var person = JsonSerializer.Deserialize<ExportSession.Person[]>(
            File.ReadAllText(other.JobFile), ExportSession.Json)!.Single();
        var input = ProfileInput(session, person, sourceCompleted: false);
        var batch = Path.Combine(root, "wrong-owner-batch.json");
        Save(batch, new[] { input });
        var priorLedger = File.ReadAllBytes(Path.Combine(path, "source-coordination.json"));

        Assert.ThrowsAny<InvalidOperationException>(() => session.Profiles(batch, "first"));

        Assert.Empty(Directory.GetFiles(Path.Combine(path, "profiles")));
        Assert.False(Directory.Exists(Path.Combine(path, "profile-errors")));
        Assert.Equal(priorLedger, File.ReadAllBytes(Path.Combine(path, "source-coordination.json")));
    }

    [Fact]
    public async Task Cli_capture_summary_extracts_bounded_hits_and_call_wide_error_outcomes()
    {
        var path = SeedWorkflow(people: 2);
        using var session = ExportSession.Open(path);
        var job = session.NextJob("w1").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
        var events = Path.Combine(root, "capture-summary.jsonl");
        File.WriteAllText(events, "");

        var prepared = session.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-1");
        var hugeMarkdown = "Office: Redmond, Washington, USA. " + new string('z', 5000);
        var payload = new JsonObject
        {
            ["results"] = new JsonArray(new JsonObject
            {
                ["id"] = people[0].Id,
                ["title"] = people[0].Name,
                ["email"] = people[0].Email,
                ["markdown"] = hugeMarkdown,
                ["metadata"] = new JsonObject { ["url"] = "https://example.test/people/0" }
            })
        }.ToJsonString();
        AppendEvent(events, "tool.execution_start", new { toolCallId = "sum-ok", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments }, "agent-1");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "sum-ok", success = true,
            result = new { content = payload } }, "agent-1");
        session.Capture(prepared.TicketFile!);

        var summaryRun = await RunCli("capture-summary", path, prepared.CaptureFile!);
        Assert.True(summaryRun.ExitCode == 0, summaryRun.Error);
        var summary = JsonNode.Parse(summaryRun.Output)!;
        Assert.Null(summary["callError"]);
        Assert.Equal(2, summary["targets"]!.AsArray().Count);
        var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
        Assert.True(hit["truncated"]!.GetValue<bool>());
        Assert.Equal(2400, hit["excerpt"]!.GetValue<string>().Length);
        Assert.Equal("https://example.test/people/0", hit["metadata"]!["url"]!.GetValue<string>());

        var errOutcomes = Path.Combine(root, "summary-ok-outcomes.json");
        Save(errOutcomes, people.Select(p => new ExportSession.SourceResult(p.Id, Ok(new JsonObject()))).ToArray());
        session.FinishSource(prepared.Claim.ClaimId!.Value, errOutcomes);

        // Now verify call-wide InternalError persists suggestedFailureOutcomesFile that settles under best-effort.
        var errPath = SeedWorkflow(people: 2);
        using var errSession = ExportSession.Open(errPath);
        errSession.NextJob("w1");
        var errEvents = Path.Combine(root, "capture-summary-err.jsonl");
        File.WriteAllText(errEvents, "");
        var errPrepared = errSession.PrepareNextSource("w1", "profile", "workiq-retrieve", errEvents, "agent-2");
        var internalErr = new JsonObject
        {
            ["errorCode"] = "InternalError",
            ["stoppedReason"] = "error",
            ["recoveryAction"] = "None"
        }.ToJsonString();
        AppendEvent(errEvents, "tool.execution_start", new { toolCallId = "sum-err", toolName = errPrepared.Request!.ToolName,
            arguments = errPrepared.Request.Arguments }, "agent-2");
        AppendEvent(errEvents, "tool.execution_complete", new { toolCallId = "sum-err", success = false,
            result = new { content = internalErr } }, "agent-2");
        errSession.Capture(errPrepared.TicketFile!);

        var errSummaryRun = await RunCli("capture-summary", errPath, errPrepared.CaptureFile!);
        Assert.True(errSummaryRun.ExitCode == 0, errSummaryRun.Error);
        var errSummary = JsonNode.Parse(errSummaryRun.Output)!;
        Assert.NotNull(errSummary["callError"]);
        Assert.False(errSummary.AsObject().ContainsKey("suggestedFailureOutcomes"));
        var suggestedFile = errSummary["suggestedFailureOutcomesFile"]!.GetValue<string>();
        Assert.True(File.Exists(suggestedFile));
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(suggestedFile))!.AsArray().Count);
        var finished = errSession.FinishSource(errPrepared.Claim.ClaimId!.Value, suggestedFile);
        Assert.All(finished.Reads, read => Assert.Equal("unavailable", read.State));
    }

    [Fact]
    public async Task Cli_capture_summary_surfaces_denials_preserves_mixed_results_and_projects_nested_office_location()
    {
        // 1. toolSucceeded=true with bare statusCode:403 must surface denial and call-wide failure outcomes.
        var denyPath = SeedWorkflow(people: 2);
        using (var denySession = ExportSession.Open(denyPath))
        {
            denySession.NextJob("w1");
            var events = Path.Combine(root, "summary-403.jsonl");
            File.WriteAllText(events, "");
            var prepared = denySession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-403");
            AppendEvent(events, "tool.execution_start", new { toolCallId = "deny-bare", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-403");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "deny-bare", success = true,
                result = new { content = "{\"statusCode\":403}" } }, "agent-403");
            denySession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", denyPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["denied"]!.GetValue<bool>());
            Assert.False(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.NotNull(summary["callError"]);
            var suggestedFile = summary["suggestedFailureOutcomesFile"]!.GetValue<string>();
            var completion = denySession.FinishSource(prepared.Claim.ClaimId!.Value, suggestedFile);
            Assert.NotNull(completion.StopReason);
        }

        // 1b. toolSucceeded=true with only a 403 nested under data.results surfaces call-wide denial.
        var nestedOnlyDenyPath = SeedWorkflow(people: 2);
        using (var nestedOnlySession = ExportSession.Open(nestedOnlyDenyPath))
        {
            nestedOnlySession.NextJob("w1");
            var events = Path.Combine(root, "summary-nested-only-403.jsonl");
            File.WriteAllText(events, "");
            var prepared = nestedOnlySession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-403b");
            AppendEvent(events, "tool.execution_start", new { toolCallId = "deny-nested-only", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-403b");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "deny-nested-only", success = true,
                result = new { content = "{\"data\":{\"results\":[{\"statusCode\":403}]}}" } }, "agent-403b");
            nestedOnlySession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", nestedOnlyDenyPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["denied"]!.GetValue<bool>());
            Assert.False(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.NotNull(summary["callError"]);
            var suggestedFile = summary["suggestedFailureOutcomesFile"]!.GetValue<string>();
            var completion = nestedOnlySession.FinishSource(prepared.Claim.ClaimId!.Value, suggestedFile);
            Assert.NotNull(completion.StopReason);
        }

        // 2. toolSucceeded=true with 403 nested under data.results alongside a 200 result keeps mixed outcomes distinct.
        var nestedDenyPath = SeedWorkflow(people: 2);
        using (var nestedSession = ExportSession.Open(nestedDenyPath))
        {
            var job = nestedSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-nested-403.jsonl");
            File.WriteAllText(events, "");
            var prepared = nestedSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-nested");
            var payload = new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["results"] = new JsonArray(
                        new JsonObject
                        {
                            ["statusCode"] = 200,
                            ["data"] = new JsonObject
                            {
                                ["directoryId"] = people[0].Id,
                                ["email"] = people[0].Email,
                                ["current_position"] = new JsonObject
                                {
                                    ["company"] = new JsonObject { ["office_location"] = "BLDG 42/1098" }
                                }
                            }
                        },
                        new JsonObject { ["statusCode"] = 403, ["target"] = people[1].Id })
                }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "nested-403", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-nested");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "nested-403", success = true,
                result = new { content = payload } }, "agent-nested");
            nestedSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", nestedDenyPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["denied"]!.GetValue<bool>());
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal("BLDG 42/1098", hit["officeLocation"]!.GetValue<string>());
            var resultError = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(403, resultError["statusCode"]!.GetValue<int>());
            Assert.True(resultError["denied"]!.GetValue<bool>());
            Assert.False(resultError.ContainsKey("response"));
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = nestedSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            Assert.Equal("failed", completion.Reads.Single(r => r.Target == people[1].Id).State);
            Assert.NotNull(completion.StopReason);
        }

        // 3. toolSucceeded=false with mixed HTTP 200 + HTTP 503 results must not copy failures onto the succeeded target.
        var mixedPath = SeedWorkflow(people: 2);
        using (var mixedSession = ExportSession.Open(mixedPath))
        {
            var job = mixedSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-mixed-503.jsonl");
            File.WriteAllText(events, "");
            var prepared = mixedSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-mixed");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["data"] = new JsonObject { ["directoryId"] = people[0].Id, ["hits"] = new JsonArray() }
                    },
                    new JsonObject { ["statusCode"] = 503, ["target"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "mixed-503", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-mixed");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "mixed-503", success = false,
                result = new { content = payload } }, "agent-mixed");
            mixedSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", mixedPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.False(summary["denied"]!.GetValue<bool>());
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var resultError = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(503, resultError["statusCode"]!.GetValue<int>());
            Assert.True(resultError["retryable"]!.GetValue<bool>());
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = mixedSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Null(completion.StopReason);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedRead = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedRead.State);
            Assert.True(failedRead.RecoveryEligible);
        }

        // 4. Flat hit containing only current_position.company.office_location (no markdown, address, or top-level officeLocation).
        var locPath = SeedWorkflow(people: 1);
        using (var locSession = ExportSession.Open(locPath))
        {
            var job = locSession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-nested-loc.jsonl");
            File.WriteAllText(events, "");
            var prepared = locSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-loc");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(new JsonObject
                {
                    ["id"] = person.Id,
                    ["email"] = person.Email,
                    ["current_position"] = new JsonObject
                    {
                        ["company"] = new JsonObject { ["office_location"] = "STUDIO B/214" }
                    }
                })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "nested-loc", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-loc");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "nested-loc", success = true,
                result = new { content = payload } }, "agent-loc");
            locSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", locPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var hit = Assert.Single(JsonNode.Parse(run.Output)!["hits"]!.AsArray())!.AsObject();
            Assert.Equal("STUDIO B/214", hit["officeLocation"]!.GetValue<string>());
        }

        // 5. Profile grounding must not positionally assign an unmatched identity (C) to claimed Person A.
        var unmatchedPath = SeedWorkflow(people: 2);
        using (var unmatchedSession = ExportSession.Open(unmatchedPath))
        {
            var job = unmatchedSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-unmatched-pos.jsonl");
            File.WriteAllText(events, "");
            var prepared = unmatchedSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-pos");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["data"] = new JsonObject { ["directoryId"] = AltId, ["email"] = "other@example.test" }
                    },
                    new JsonObject { ["statusCode"] = 503, ["target"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "unmatched-pos", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-pos");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "unmatched-pos", success = false,
                result = new { content = payload } }, "agent-pos");
            unmatchedSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", unmatchedPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["suggestedOutcomesFile"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal(AltId, hit["id"]!.GetValue<string>());
            var resultError = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(people[1].Id, resultError["target"]!.GetValue<string>());
        }

        // 6. Top-level JSON array response must be normalized into hits instead of silently dropped.
        var arrayPath = SeedWorkflow(people: 1);
        using (var arraySession = ExportSession.Open(arrayPath))
        {
            var job = arraySession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-top-array.jsonl");
            File.WriteAllText(events, "");
            var prepared = arraySession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-arr");
            var payload = new JsonArray(new JsonObject
            {
                ["id"] = person.Id,
                ["email"] = person.Email,
                ["current_position"] = new JsonObject
                {
                    ["company"] = new JsonObject { ["office_location"] = "ARRAY-BLDG/9" }
                }
            }).ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "top-array", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-arr");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "top-array", success = true,
                result = new { content = payload } }, "agent-arr");
            arraySession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", arrayPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.Null(summary["callError"]);
            Assert.Equal(1, summary["hitCount"]!.GetValue<int>());
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal(person.Id, hit["id"]!.GetValue<string>());
            Assert.Equal("ARRAY-BLDG/9", hit["officeLocation"]!.GetValue<string>());
        }

        // 7. Nested errorCode AccessDenied in results[] must normalize in suggestedFailureOutcomesFile so FinishSource sets StopReason and preserves retryAfterSeconds.
        var nestedCodePath = SeedWorkflow(people: 2);
        using (var nestedCodeSession = ExportSession.Open(nestedCodePath))
        {
            nestedCodeSession.NextJob("w1");
            var events = Path.Combine(root, "summary-nested-errorcode.jsonl");
            File.WriteAllText(events, "");
            var prepared = nestedCodeSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-code");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(new JsonObject
                {
                    ["errorCode"] = "AccessDenied",
                    ["retryAfterSeconds"] = 120
                })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "nested-code", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-code");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "nested-code", success = true,
                result = new { content = payload } }, "agent-code");
            nestedCodeSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", nestedCodePath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["denied"]!.GetValue<bool>());
            Assert.NotNull(summary["callError"]);
            var suggestedFile = summary["suggestedFailureOutcomesFile"]!.GetValue<string>();
            var suggested = JsonNode.Parse(File.ReadAllText(suggestedFile))!.AsArray();
            Assert.Equal(2, suggested.Count);
            Assert.Equal("AccessDenied", suggested[0]!["response"]!["results"]![0]!["errorCode"]!.GetValue<string>());
            Assert.Equal("AccessDenied", suggested[0]!["response"]!["results"]![0]!["error"]!["code"]!.GetValue<string>());
            Assert.Equal(120, suggested[0]!["response"]!["results"]![0]!["retryAfterSeconds"]!.GetValue<int>());
            var completion = nestedCodeSession.FinishSource(prepared.Claim.ClaimId!.Value, suggestedFile);
            Assert.NotNull(completion.StopReason);
            Assert.All(completion.Reads, read =>
            {
                Assert.Equal("failed", read.State);
                Assert.NotNull(read.Attempts[^1].RetryAt);
            });
        }

        // 8. Mixed HTTP 200 + HTTP 503 inside hits[] (and retrievalHits[]) preserves each target's own outcome.
        var mixedHitsPath = SeedWorkflow(people: 2);
        using (var mixedHitsSession = ExportSession.Open(mixedHitsPath))
        {
            var job = mixedHitsSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-mixed-hits.jsonl");
            File.WriteAllText(events, "");
            var prepared = mixedHitsSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-hits");
            var payload = new JsonObject
            {
                ["hits"] = new JsonArray(
                    new JsonObject { ["statusCode"] = 200, ["directoryId"] = people[0].Id, ["markdown"] = "Office: Bellevue, Washington, USA" },
                    new JsonObject { ["statusCode"] = 503, ["directoryId"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "mixed-hits", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-hits");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "mixed-hits", success = false,
                result = new { content = payload } }, "agent-hits");
            mixedHitsSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", mixedHitsPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal(people[0].Id, hit["target"]!.GetValue<string>());
            Assert.Contains("Bellevue", hit["excerpt"]!.GetValue<string>());
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = mixedHitsSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedRead = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedRead.State);
            Assert.True(failedRead.RecoveryEligible);
        }

        // 9. toolSucceeded=false with fully mapped explicit HTTP 200 results completes both targets and traverses nested hits/retrievalHits.
        var allOkOuterFalsePath = SeedWorkflow(people: 2);
        using (var allOkSession = ExportSession.Open(allOkOuterFalsePath))
        {
            var job = allOkSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-outer-false-all200.jsonl");
            File.WriteAllText(events, "");
            var prepared = allOkSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-all200");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["data"] = new JsonObject
                        {
                            ["directoryId"] = people[0].Id,
                            ["email"] = people[0].Email,
                            ["hits"] = new JsonArray(new JsonObject
                            {
                                ["markdown"] = "Office: Austin, Texas, USA",
                                ["url"] = "https://example.test/people/a"
                            })
                        }
                    },
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["data"] = new JsonObject
                        {
                            ["directoryId"] = people[1].Id,
                            ["email"] = people[1].Email,
                            ["retrievalHits"] = new JsonArray(new JsonObject
                            {
                                ["current_position"] = new JsonObject
                                {
                                    ["company"] = new JsonObject { ["office_location"] = "TOWER 3/512" }
                                },
                                ["metadata"] = new JsonObject { ["url"] = "https://example.test/people/b" }
                            })
                        }
                    })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "outer-false-200", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-all200");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "outer-false-200", success = false,
                result = new { content = payload } }, "agent-all200");
            allOkSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", allOkOuterFalsePath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            Assert.False(summary["hasMixedResults"]!.GetValue<bool>());
            var hits = summary["hits"]!.AsArray();
            Assert.Equal(2, hits.Count);
            Assert.Equal(people[0].Id, hits[0]!["target"]!.GetValue<string>());
            Assert.Equal(people[0].Id, hits[0]!["id"]!.GetValue<string>());
            Assert.Equal("https://example.test/people/a", hits[0]!["url"]!.GetValue<string>());
            Assert.Contains("Austin", hits[0]!["excerpt"]!.GetValue<string>());
            Assert.Equal(people[1].Id, hits[1]!["target"]!.GetValue<string>());
            Assert.Equal("TOWER 3/512", hits[1]!["officeLocation"]!.GetValue<string>());
            Assert.Equal("https://example.test/people/b", hits[1]!["url"]!.GetValue<string>());

            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = allOkSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.All(completion.Reads, read => Assert.Equal("completed", read.State));
        }

        // 10. toolSucceeded=false with incomplete 200 results (only 1 of 2 claimed targets present) still fails closed.
        var incompleteFalsePath = SeedWorkflow(people: 2);
        using (var incompleteSession = ExportSession.Open(incompleteFalsePath))
        {
            var job = incompleteSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-incomplete-false.jsonl");
            File.WriteAllText(events, "");
            var prepared = incompleteSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-inc");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(
                    new JsonObject { ["statusCode"] = 200, ["data"] = new JsonObject { ["directoryId"] = people[0].Id } })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "inc-false", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-inc");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "inc-false", success = false,
                result = new { content = payload } }, "agent-inc");
            incompleteSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", incompleteFalsePath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.NotNull(summary["callError"]);
            Assert.NotNull(summary["suggestedFailureOutcomesFile"]);
        }

        // 11. Nested mixed container inside results[0].data.hits (200 for A + 503 for B) preserves A's evidence and retries only B, while keeping stdout bounded.
        var nestedMixedPath = SeedWorkflow(people: 2);
        using (var nestedMixedSession = ExportSession.Open(nestedMixedPath))
        {
            var job = nestedMixedSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-nested-mixed-hits.jsonl");
            File.WriteAllText(events, "");
            var prepared = nestedMixedSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-nm");
            var giantHitMarkdown = "Office: Portland, Oregon, USA. " + new string('m', 25_000);
            var giantErrorDetail = "Backend transient failure: " + new string('e', 25_000);
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(new JsonObject
                {
                    ["statusCode"] = 200,
                    ["data"] = new JsonObject
                    {
                        ["hits"] = new JsonArray(
                            new JsonObject
                            {
                                ["statusCode"] = 200,
                                ["directoryId"] = people[0].Id,
                                ["markdown"] = giantHitMarkdown
                            },
                            new JsonObject
                            {
                                ["statusCode"] = 503,
                                ["directoryId"] = people[1].Id,
                                ["error"] = new JsonObject { ["code"] = "ServiceUnavailable", ["message"] = giantErrorDetail }
                            })
                    }
                })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "nested-mixed", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-nm");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "nested-mixed", success = false,
                result = new { content = payload } }, "agent-nm");
            nestedMixedSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", nestedMixedPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            // Stdout stays strictly bounded despite 50 KB of markdown + error payloads.
            Assert.True(run.Output.Length < 7000, $"Expected bounded stdout, got {run.Output.Length} chars.");
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal(people[0].Id, hit["target"]!.GetValue<string>());
            Assert.True(hit["truncated"]!.GetValue<bool>());
            Assert.Equal(2400, hit["excerpt"]!.GetValue<string>().Length);
            var errSummaryItem = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(people[1].Id, errSummaryItem["target"]!.GetValue<string>());
            Assert.True(errSummaryItem["errorTruncated"]!.GetValue<bool>());
            Assert.False(errSummaryItem.ContainsKey("response"));

            // Persisted files keep the full un-truncated outcomes/errors and feed FinishSource directly.
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var resultErrorsFile = summary["resultErrorsFile"]!.GetValue<string>();
            Assert.Contains(giantHitMarkdown, File.ReadAllText(outcomesFile), StringComparison.Ordinal);
            Assert.Contains(giantErrorDetail, File.ReadAllText(resultErrorsFile), StringComparison.Ordinal);
            var completion = nestedMixedSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedRead = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedRead.State);
            Assert.True(failedRead.RecoveryEligible);
        }

        // 12. Single-object root/data responses project location evidence and retain root identity/citations.
        var singleObjPath = SeedWorkflow(people: 1);
        using (var singleSession = ExportSession.Open(singleObjPath))
        {
            var job = singleSession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-single-obj.jsonl");
            File.WriteAllText(events, "");
            var prepared = singleSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-single");
            var payload = new JsonObject
            {
                ["statusCode"] = 200,
                ["data"] = new JsonObject
                {
                    ["directoryId"] = person.Id,
                    ["email"] = person.Email,
                    ["url"] = "https://example.test/people/single",
                    ["current_position"] = new JsonObject
                    {
                        ["company"] = new JsonObject { ["office_location"] = "BLDG 42/1098" }
                    }
                }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "single-obj", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-single");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "single-obj", success = true,
                result = new { content = payload } }, "agent-single");
            singleSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", singleObjPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.Null(summary["callError"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal("root", hit["source"]!.GetValue<string>());
            Assert.Equal(person.Id, hit["target"]!.GetValue<string>());
            Assert.Equal(person.Id, hit["id"]!.GetValue<string>());
            Assert.Equal(person.Email, hit["email"]!.GetValue<string>());
            Assert.Equal("https://example.test/people/single", hit["url"]!.GetValue<string>());
            Assert.Equal("BLDG 42/1098", hit["officeLocation"]!.GetValue<string>());
        }

        // 13. Root markdown object with identity/citations (no statusCode, no container arrays) projects through the same hit projector.
        var rootMdPath = SeedWorkflow(people: 1);
        using (var rootMdSession = ExportSession.Open(rootMdPath))
        {
            var job = rootMdSession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-root-md.jsonl");
            File.WriteAllText(events, "");
            var prepared = rootMdSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-md");
            var payload = new JsonObject
            {
                ["id"] = person.Id,
                ["email"] = person.Email,
                ["url"] = "https://example.test/people/md",
                ["markdown"] = "Office: Denver, Colorado, USA"
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "root-md", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-md");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "root-md", success = true,
                result = new { content = payload } }, "agent-md");
            rootMdSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", rootMdPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var hit = Assert.Single(JsonNode.Parse(run.Output)!["hits"]!.AsArray())!.AsObject();
            Assert.Equal("root", hit["source"]!.GetValue<string>());
            Assert.Equal(person.Id, hit["target"]!.GetValue<string>());
            Assert.Equal(person.Id, hit["id"]!.GetValue<string>());
            Assert.Equal("https://example.test/people/md", hit["url"]!.GetValue<string>());
            Assert.Contains("Denver", hit["excerpt"]!.GetValue<string>());
        }

        // 14. Large call-wide failure across multiple targets bounds stdout while persisting full outcomes locally.
        var bigFailPath = SeedWorkflow(people: 2);
        using (var bigFailSession = ExportSession.Open(bigFailPath))
        {
            bigFailSession.NextJob("w1");
            var events = Path.Combine(root, "summary-big-fail.jsonl");
            File.WriteAllText(events, "");
            var prepared = bigFailSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-bf");
            var bigMsg = "Upstream gateway failure: " + new string('x', 30_000);
            var payload = new JsonObject
            {
                ["statusCode"] = 500,
                ["error"] = new JsonObject { ["code"] = "InternalError", ["message"] = bigMsg }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "big-fail", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-bf");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "big-fail", success = false,
                result = new { content = payload } }, "agent-bf");
            bigFailSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", bigFailPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            Assert.True(run.Output.Length < 4000, $"Expected bounded stdout on call-wide failure, got {run.Output.Length} chars.");
            var summary = JsonNode.Parse(run.Output)!;
            Assert.Equal(600, summary["callError"]!.GetValue<string>().Length);
            var failureFile = summary["suggestedFailureOutcomesFile"]!.GetValue<string>();
            Assert.Contains(bigMsg, File.ReadAllText(failureFile), StringComparison.Ordinal);
            var completion = bigFailSession.FinishSource(prepared.Claim.ClaimId!.Value, failureFile);
            Assert.All(completion.Reads, read => Assert.Equal("failed", read.State));
        }

        // 15. Root/data profile with direct current_position.company.office_location AND nonempty hits projects both root and child hits.
        var rootAndHitsPath = SeedWorkflow(people: 1);
        using (var rootAndHitsSession = ExportSession.Open(rootAndHitsPath))
        {
            var job = rootAndHitsSession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-root-and-hits.jsonl");
            File.WriteAllText(events, "");
            var prepared = rootAndHitsSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-rh");
            var payload = new JsonObject
            {
                ["statusCode"] = 200,
                ["data"] = new JsonObject
                {
                    ["directoryId"] = person.Id,
                    ["email"] = person.Email,
                    ["current_position"] = new JsonObject
                    {
                        ["company"] = new JsonObject { ["office_location"] = "BLDG 88/3010" }
                    },
                    ["hits"] = new JsonArray(new JsonObject
                    {
                        ["markdown"] = "Supplemental work-profile citation.",
                        ["url"] = "https://example.test/people/rh"
                    })
                }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "root-and-hits", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-rh");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "root-and-hits", success = true,
                result = new { content = payload } }, "agent-rh");
            rootAndHitsSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", rootAndHitsPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.Null(summary["callError"]);
            var hits = summary["hits"]!.AsArray();
            Assert.Equal(2, hits.Count);
            Assert.Equal("root", hits[0]!["source"]!.GetValue<string>());
            Assert.Equal(person.Id, hits[0]!["target"]!.GetValue<string>());
            Assert.Equal("BLDG 88/3010", hits[0]!["officeLocation"]!.GetValue<string>());
            Assert.Equal("data.hits", hits[1]!["source"]!.GetValue<string>());
            Assert.Equal(person.Id, hits[1]!["target"]!.GetValue<string>());
            Assert.Equal("https://example.test/people/rh", hits[1]!["url"]!.GetValue<string>());
            Assert.Contains("Supplemental work-profile citation.", hits[1]!["excerpt"]!.GetValue<string>());
        }

        // 16. Mixed response with envelope-level retryAfterSeconds:120 preserves backoff on failed target B while completing A.
        var mixedRetryPath = SeedWorkflow(people: 2);
        using (var mixedRetrySession = ExportSession.Open(mixedRetryPath))
        {
            var job = mixedRetrySession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-mixed-retry.jsonl");
            File.WriteAllText(events, "");
            var prepared = mixedRetrySession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-mr");
            var payload = new JsonObject
            {
                ["retryAfterSeconds"] = 120,
                ["results"] = new JsonArray(
                    new JsonObject { ["statusCode"] = 200, ["data"] = new JsonObject { ["directoryId"] = people[0].Id } },
                    new JsonObject { ["statusCode"] = 429, ["target"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "mixed-retry", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-mr");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "mixed-retry", success = false,
                result = new { content = payload } }, "agent-mr");
            mixedRetrySession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", mixedRetryPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            var errItem = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(people[1].Id, errItem["target"]!.GetValue<string>());
            Assert.True(errItem["retryable"]!.GetValue<bool>());
            Assert.NotNull(errItem["retryAt"]);
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var beforeFinish = DateTimeOffset.UtcNow;
            var completion = mixedRetrySession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Null(completion.StopReason);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedB = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedB.State);
            Assert.True(failedB.RecoveryEligible);
            Assert.NotNull(failedB.Attempts[^1].RetryAt);
            Assert.True(failedB.Attempts[^1].RetryAt!.Value >= beforeFinish.AddSeconds(110));
            var blockedRetry = mixedRetrySession.ClaimSource("w1", "profile", [people[1].Id]);
            Assert.Null(blockedRetry.ClaimId);
            Assert.NotNull(blockedRetry.RetryAt);
        }

        // 17. Mixed response with invalid envelope-level retryAfterSeconds stops dispatch on FinishSource.
        var mixedInvalidRetryPath = SeedWorkflow(people: 2);
        using (var mixedInvalidSession = ExportSession.Open(mixedInvalidRetryPath))
        {
            var job = mixedInvalidSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-mixed-invalid-retry.jsonl");
            File.WriteAllText(events, "");
            var prepared = mixedInvalidSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-mir");
            var payload = new JsonObject
            {
                ["retryAfterSeconds"] = "not-a-number",
                ["results"] = new JsonArray(
                    new JsonObject { ["statusCode"] = 200, ["data"] = new JsonObject { ["directoryId"] = people[0].Id } },
                    new JsonObject { ["statusCode"] = 429, ["target"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "mixed-invalid-retry", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-mir");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "mixed-invalid-retry", success = false,
                result = new { content = payload } }, "agent-mir");
            mixedInvalidSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", mixedInvalidRetryPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            var errItem = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.False(errItem["retryable"]!.GetValue<bool>());
            Assert.Contains("Invalid returned retry delay", errItem["error"]!.GetValue<string>(), StringComparison.Ordinal);
            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = mixedInvalidSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.NotNull(completion.StopReason);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedB = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedB.State);
            Assert.False(failedB.RecoveryEligible);
        }

        // 18. Children and nested wrappers supplying their own unrelated email/ID must never inherit parent identity fields.
        var noLeakPath = SeedWorkflow(people: 1);
        using (var noLeakSession = ExportSession.Open(noLeakPath))
        {
            var job = noLeakSession.NextJob("w1").Job!;
            var person = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!.Single();
            var events = Path.Combine(root, "summary-no-id-leak.jsonl");
            File.WriteAllText(events, "");
            var prepared = noLeakSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-leak");
            var payload = new JsonObject
            {
                ["statusCode"] = 200,
                ["data"] = new JsonObject
                {
                    ["directoryId"] = person.Id,
                    ["email"] = person.Email,
                    ["displayName"] = person.Name,
                    ["hits"] = new JsonArray(
                        new JsonObject
                        {
                            ["email"] = "unrelated-c@example.test",
                            ["officeLocation"] = "UNRELATED-C/101"
                        },
                        new JsonObject
                        {
                            ["id"] = AltId,
                            ["officeLocation"] = "UNRELATED-ID/202"
                        },
                        new JsonObject
                        {
                            ["email"] = "wrapper-c@example.test",
                            ["officeLocation"] = "WRAPPER-C/303",
                            ["hits"] = new JsonArray(new JsonObject
                            {
                                ["markdown"] = "Nested note under unrelated wrapper C."
                            })
                        })
                }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "no-id-leak", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-leak");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "no-id-leak", success = true,
                result = new { content = payload } }, "agent-leak");
            noLeakSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", noLeakPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var hits = JsonNode.Parse(run.Output)!["hits"]!.AsArray();
            Assert.Equal(4, hits.Count);

            var wrapperHit = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "WRAPPER-C/303")!.AsObject();
            Assert.Null(wrapperHit["target"]);
            Assert.Null(wrapperHit["id"]);
            Assert.Null(wrapperHit["title"]);
            Assert.Equal("wrapper-c@example.test", wrapperHit["email"]!.GetValue<string>());

            var nestedUnderWrapper = hits.Single(h => h!["excerpt"]?.GetValue<string>()?.Contains("unrelated wrapper C") == true)!.AsObject();
            Assert.Null(nestedUnderWrapper["target"]);
            Assert.Null(nestedUnderWrapper["id"]);
            Assert.Null(nestedUnderWrapper["title"]);
            Assert.Equal("wrapper-c@example.test", nestedUnderWrapper["email"]!.GetValue<string>());

            var emailOnlyLeaf = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "UNRELATED-C/101")!.AsObject();
            Assert.Null(emailOnlyLeaf["target"]);
            Assert.Null(emailOnlyLeaf["id"]);
            Assert.Null(emailOnlyLeaf["title"]);
            Assert.Equal("unrelated-c@example.test", emailOnlyLeaf["email"]!.GetValue<string>());

            var idOnlyLeaf = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "UNRELATED-ID/202")!.AsObject();
            Assert.Null(idOnlyLeaf["target"]);
            Assert.Equal(AltId, idOnlyLeaf["id"]!.GetValue<string>());
            Assert.Null(idOnlyLeaf["title"]);
            Assert.Null(idOnlyLeaf["email"]);
        }

        // 19. Root/data 200 identifying A with direct location evidence + hits:[{statusCode:503, target:B}] completes A and retries only B.
        var rootDirectMixedPath = SeedWorkflow(people: 2);
        using (var rootDirectSession = ExportSession.Open(rootDirectMixedPath))
        {
            var job = rootDirectSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-root-direct-mixed.jsonl");
            File.WriteAllText(events, "");
            var prepared = rootDirectSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-rdm");
            var payload = new JsonObject
            {
                ["statusCode"] = 200,
                ["data"] = new JsonObject
                {
                    ["directoryId"] = people[0].Id,
                    ["email"] = people[0].Email,
                    ["current_position"] = new JsonObject
                    {
                        ["company"] = new JsonObject { ["office_location"] = "ROOT-A/101" }
                    },
                    ["hits"] = new JsonArray(new JsonObject
                    {
                        ["statusCode"] = 503,
                        ["target"] = people[1].Id
                    })
                }
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "root-direct-mixed", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-rdm");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "root-direct-mixed", success = false,
                result = new { content = payload } }, "agent-rdm");
            rootDirectSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", rootDirectMixedPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal("root", hit["source"]!.GetValue<string>());
            Assert.Equal(people[0].Id, hit["target"]!.GetValue<string>());
            Assert.Equal("ROOT-A/101", hit["officeLocation"]!.GetValue<string>());
            var errItem = Assert.Single(summary["resultErrors"]!.AsArray())!.AsObject();
            Assert.Equal(people[1].Id, errItem["target"]!.GetValue<string>());
            Assert.Equal(503, errItem["statusCode"]!.GetValue<int>());

            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = rootDirectSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Null(completion.StopReason);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedB = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedB.State);
            Assert.True(failedB.RecoveryEligible);
        }

        // 20. Wrapper 200 inside results[] identifying A with direct location evidence + hits:[{statusCode:503, target:B}] completes A and retries only B.
        var wrapperDirectMixedPath = SeedWorkflow(people: 2);
        using (var wrapperDirectSession = ExportSession.Open(wrapperDirectMixedPath))
        {
            var job = wrapperDirectSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-wrapper-direct-mixed.jsonl");
            File.WriteAllText(events, "");
            var prepared = wrapperDirectSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-wdm");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(new JsonObject
                {
                    ["statusCode"] = 200,
                    ["data"] = new JsonObject
                    {
                        ["directoryId"] = people[0].Id,
                        ["email"] = people[0].Email,
                        ["current_position"] = new JsonObject
                        {
                            ["company"] = new JsonObject { ["office_location"] = "WRAPPER-A/202" }
                        },
                        ["hits"] = new JsonArray(new JsonObject
                        {
                            ["statusCode"] = 503,
                            ["target"] = people[1].Id
                        })
                    }
                })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "wrapper-direct-mixed", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-wdm");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "wrapper-direct-mixed", success = false,
                result = new { content = payload } }, "agent-wdm");
            wrapperDirectSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", wrapperDirectMixedPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["callError"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hit = Assert.Single(summary["hits"]!.AsArray())!.AsObject();
            Assert.Equal("results", hit["source"]!.GetValue<string>());
            Assert.Equal(people[0].Id, hit["target"]!.GetValue<string>());
            Assert.Equal("WRAPPER-A/202", hit["officeLocation"]!.GetValue<string>());

            var outcomesFile = summary["suggestedOutcomesFile"]!.GetValue<string>();
            var completion = wrapperDirectSession.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);
            Assert.Null(completion.StopReason);
            Assert.Equal("completed", completion.Reads.Single(r => r.Target == people[0].Id).State);
            var failedB = completion.Reads.Single(r => r.Target == people[1].Id);
            Assert.Equal("failed", failedB.State);
            Assert.True(failedB.RecoveryEligible);
        }

        // 21. data envelopes whose payload supplies an unrelated or conflicting identity must not match or inherit the outer envelope's identity.
        var dataConflictPath = SeedWorkflow(people: 2);
        using (var dataConflictSession = ExportSession.Open(dataConflictPath))
        {
            var job = dataConflictSession.NextJob("w1").Job!;
            var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
            var events = Path.Combine(root, "summary-data-conflict.jsonl");
            File.WriteAllText(events, "");
            var prepared = dataConflictSession.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-dc");
            var payload = new JsonObject
            {
                ["results"] = new JsonArray(
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["directoryId"] = people[0].Id,
                        ["displayName"] = people[0].Name,
                        ["data"] = new JsonObject
                        {
                            ["email"] = "unrelated@example.test",
                            ["officeLocation"] = "OTHER/101"
                        }
                    },
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["email"] = people[0].Email,
                        ["displayName"] = people[0].Name,
                        ["data"] = new JsonObject
                        {
                            ["id"] = AltId,
                            ["officeLocation"] = "OTHER/202"
                        }
                    },
                    new JsonObject
                    {
                        ["statusCode"] = 200,
                        ["directoryId"] = people[0].Id,
                        ["data"] = new JsonObject
                        {
                            ["directoryId"] = people[1].Id,
                            ["email"] = people[1].Email,
                            ["officeLocation"] = "CONFLICT-B/303"
                        }
                    },
                    new JsonObject { ["statusCode"] = 503, ["target"] = people[1].Id })
            }.ToJsonString();
            AppendEvent(events, "tool.execution_start", new { toolCallId = "data-conflict", toolName = prepared.Request!.ToolName,
                arguments = prepared.Request.Arguments }, "agent-dc");
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "data-conflict", success = false,
                result = new { content = payload } }, "agent-dc");
            dataConflictSession.Capture(prepared.TicketFile!);

            var run = await RunCli("capture-summary", dataConflictPath, prepared.CaptureFile!);
            Assert.True(run.ExitCode == 0, run.Error);
            var summary = JsonNode.Parse(run.Output)!;
            Assert.True(summary["hasMixedResults"]!.GetValue<bool>());
            Assert.Null(summary["suggestedOutcomesFile"]);
            Assert.Null(summary["suggestedFailureOutcomesFile"]);
            var hits = summary["hits"]!.AsArray();
            Assert.Equal(3, hits.Count);

            var unrelatedEmailHit = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "OTHER/101")!.AsObject();
            Assert.Null(unrelatedEmailHit["target"]);
            Assert.Null(unrelatedEmailHit["id"]);
            Assert.Null(unrelatedEmailHit["title"]);
            Assert.Equal("unrelated@example.test", unrelatedEmailHit["email"]!.GetValue<string>());

            var unrelatedIdHit = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "OTHER/202")!.AsObject();
            Assert.Null(unrelatedIdHit["target"]);
            Assert.Equal(AltId, unrelatedIdHit["id"]!.GetValue<string>());
            Assert.Null(unrelatedIdHit["title"]);
            Assert.Null(unrelatedIdHit["email"]);

            var conflictingTargetHit = hits.Single(h => h!["officeLocation"]?.GetValue<string>() == "CONFLICT-B/303")!.AsObject();
            Assert.Null(conflictingTargetHit["target"]);
            Assert.Equal(people[1].Id, conflictingTargetHit["id"]!.GetValue<string>());
            Assert.Equal(people[1].Email, conflictingTargetHit["email"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Cli_record_profile_batch_retains_valid_items_and_resolves_fixed_failures()
    {
        var path = SeedWorkflow(people: 2);
        using var session = ExportSession.Open(path);
        var job = session.NextJob("w1").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
        var events = Path.Combine(root, "batch-draft.jsonl");
        File.WriteAllText(events, "");
        var prepared = session.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-1");
        AppendEvent(events, "tool.execution_start", new { toolCallId = "batch-p", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments }, "agent-1");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "batch-p", success = true,
            result = new { content = "{\"hits\":[]}" } }, "agent-1");
        session.Capture(prepared.TicketFile!);
        var outcomesFile = Path.Combine(root, "batch-draft-outcomes.json");
        Save(outcomesFile, people.Select(p => new ExportSession.SourceResult(p.Id, Ok(new JsonObject()))).ToArray());
        session.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);

        var mixedDrafts = Path.Combine(root, "mixed-batch-drafts.json");
        Save(mixedDrafts, new[]
        {
            new ExportSession.ProfileDraftBatchItem(people[0].Id, new Dictionary<string, ExportSession.Field>
            {
                ["officeState"] = new("value", "Washington", "Fictitious work profile evidence."),
                ["officeCountry"] = new("value", "United States", "Fictitious work profile evidence.")
            }),
            new ExportSession.ProfileDraftBatchItem("not-a-guid", new Dictionary<string, ExportSession.Field>
            {
                ["officeState"] = new("unknown", null, "No work state."),
                ["officeCountry"] = new("unknown", null, "No work country.")
            })
        });

        var firstRun = await RunCli("record-profile-batch", path, "w1", prepared.CaptureFile!, mixedDrafts);
        Assert.Equal(1, firstRun.ExitCode);
        var firstResult = JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(firstRun.Output, ExportSession.Json)!;
        Assert.Equal(1, firstResult.Succeeded);
        Assert.Equal(1, firstResult.Failed);
        Assert.True(firstResult.Items[0].Recorded);
        Assert.False(firstResult.Items[1].Recorded);
        Assert.EndsWith("#1", firstResult.Items[1].InputFile, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(path, "profiles", people[0].Id + ".json")));
        Assert.Single(Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json"));

        // Retry ONLY the corrected failed item at index 0 in a separate file using its stable repairId; unidentified error must clear.
        var retryDrafts = Path.Combine(root, "retry-only-failed-draft.json");
        Save(retryDrafts, new[]
        {
            new ExportSession.ProfileDraftBatchItem(people[1].Id, UnknownFields(), RepairId: firstResult.Items[1].InputFile)
        });
        var secondRun = await RunCli("record-profile-batch", path, "w1", prepared.CaptureFile!, retryDrafts);
        Assert.True(secondRun.ExitCode == 0, secondRun.Error);
        var secondResult = JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(secondRun.Output, ExportSession.Json)!;
        Assert.Equal(1, secondResult.Succeeded);
        Assert.Equal(0, secondResult.Failed);
        Assert.Empty(Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json"));
        session.FinishJob("w1", job.JobId);
        Assert.Equal("complete", session.SourceStatus().CollectionJobs.Single().State);
    }

    [Fact]
    public async Task Cli_record_profile_batch_isolates_malformed_json_items_and_retains_valid_siblings()
    {
        var path = SeedWorkflow(people: 3);
        using var session = ExportSession.Open(path);
        var job = session.NextJob("w1").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
        var events = Path.Combine(root, "batch-malformed.jsonl");
        File.WriteAllText(events, "");
        var prepared = session.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-mal");
        AppendEvent(events, "tool.execution_start", new { toolCallId = "batch-mal", toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments }, "agent-mal");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "batch-mal", success = true,
            result = new { content = "{\"hits\":[]}" } }, "agent-mal");
        session.Capture(prepared.TicketFile!);
        var outcomesFile = Path.Combine(root, "batch-malformed-outcomes.json");
        Save(outcomesFile, people.Select(p => new ExportSession.SourceResult(p.Id, Ok(new JsonObject()))).ToArray());
        session.FinishSource(prepared.Claim.ClaimId!.Value, outcomesFile);

        var rawBatch = new JsonArray(
            new JsonObject
            {
                ["directoryId"] = people[0].Id,
                ["fields"] = new JsonObject
                {
                    ["officeState"] = new JsonObject { ["state"] = "value", ["value"] = "Washington", ["reason"] = "Fictitious evidence." },
                    ["officeCountry"] = new JsonObject { ["state"] = "value", ["value"] = "USA", ["reason"] = "Fictitious evidence." }
                },
                ["warnings"] = new JsonArray()
            },
            new JsonObject
            {
                ["directoryId"] = people[1].Id,
                ["fields"] = new JsonObject
                {
                    ["officeState"] = new JsonObject { ["state"] = "value", ["value"] = "Oregon", ["reason"] = null },
                    ["officeCountry"] = new JsonObject { ["state"] = "unknown", ["value"] = null, ["reason"] = "No country." }
                }
            },
            new JsonObject
            {
                ["fields"] = new JsonObject
                {
                    ["officeState"] = new JsonObject { ["state"] = "unknown", ["value"] = null, ["reason"] = "No state." },
                    ["officeCountry"] = new JsonObject { ["state"] = "unknown", ["value"] = null, ["reason"] = "No country." }
                }
            });
        var batchFile = Path.Combine(root, "malformed-batch-drafts.json");
        File.WriteAllText(batchFile, rawBatch.ToJsonString());

        var firstRun = await RunCli("record-profile-batch", path, "w1", prepared.CaptureFile!, batchFile);
        Assert.Equal(1, firstRun.ExitCode);
        var firstResult = JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(firstRun.Output, ExportSession.Json)!;
        Assert.Equal(1, firstResult.Succeeded);
        Assert.Equal(2, firstResult.Failed);
        Assert.True(firstResult.Items[0].Recorded);
        Assert.False(firstResult.Items[1].Recorded);
        Assert.Equal(people[1].Id, firstResult.Items[1].DirectoryId);
        Assert.False(firstResult.Items[2].Recorded);
        Assert.Null(firstResult.Items[2].DirectoryId);
        Assert.EndsWith("#2", firstResult.Items[2].InputFile, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(path, "profiles", people[0].Id + ".json")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json").Length);

        // Retry only the two failed items in a new file: matched person clears by ID, missing-ID item clears by repairId.
        var retryFile = Path.Combine(root, "malformed-batch-retry.json");
        Save(retryFile, new[]
        {
            new ExportSession.ProfileDraftBatchItem(people[1].Id, UnknownFields()),
            new ExportSession.ProfileDraftBatchItem(people[2].Id, UnknownFields(), RepairId: firstResult.Items[2].InputFile)
        });
        var secondRun = await RunCli("record-profile-batch", path, "w1", prepared.CaptureFile!, retryFile);
        Assert.True(secondRun.ExitCode == 0, secondRun.Error);
        var secondResult = JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(secondRun.Output, ExportSession.Json)!;
        Assert.Equal(2, secondResult.Succeeded);
        Assert.Equal(0, secondResult.Failed);
        Assert.Empty(Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json"));
        session.FinishJob("w1", job.JobId);
        Assert.Equal("complete", session.SourceStatus().CollectionJobs.Single().State);
    }

    [Fact]
    public async Task Cli_record_profile_batch_wrong_capture_binding_does_not_poison_target_timestamp()
    {
        var path = SeedWorkflow(people: 2);
        using var session = ExportSession.Open(path);
        var job = session.NextJob("w1").Job!;
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(job.JobFile), ExportSession.Json)!;
        var events = Path.Combine(root, "batch-wrong-capture.jsonl");
        File.WriteAllText(events, "");

        var targetsA = Path.Combine(root, "targets-a.json");
        Save(targetsA, new[] { people[0].Id });
        var preparedA = session.PrepareSource("w1", "profile", targetsA, "workiq-retrieve", events, "agent-bind");
        var timeA = DateTimeOffset.UtcNow;
        File.AppendAllText(events, JsonSerializer.Serialize(new
        {
            type = "tool.execution_start",
            timestamp = timeA,
            agentId = "agent-bind",
            data = new { toolCallId = "call-a", toolName = preparedA.Request!.ToolName, arguments = preparedA.Request.Arguments }
        }) + "\n");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "call-a", success = true, result = new { content = "{\"hits\":[]}" } }, "agent-bind");
        session.Capture(preparedA.TicketFile!);
        FinishSource(session, preparedA.Claim, Ok(new JsonObject()));

        var targetsB = Path.Combine(root, "targets-b.json");
        Save(targetsB, new[] { people[1].Id });
        var preparedB = session.PrepareSource("w1", "profile", targetsB, "workiq-retrieve", events, "agent-bind");
        var timeB = timeA.AddMinutes(2);
        File.AppendAllText(events, JsonSerializer.Serialize(new
        {
            type = "tool.execution_start",
            timestamp = timeB,
            agentId = "agent-bind",
            data = new { toolCallId = "call-b", toolName = preparedB.Request!.ToolName, arguments = preparedB.Request.Arguments }
        }) + "\n");
        AppendEvent(events, "tool.execution_complete", new { toolCallId = "call-b", success = true, result = new { content = "{\"hits\":[]}" } }, "agent-bind");
        session.Capture(preparedB.TicketFile!);
        FinishSource(session, preparedB.Claim, Ok(new JsonObject()));

        // Submit A's draft against B's LATER capture; must fail binding without attaching timeB to A.
        var wrongDraft = Path.Combine(root, "wrong-capture-draft.json");
        Save(wrongDraft, new[] { new ExportSession.ProfileDraftBatchItem(people[0].Id, UnknownFields()) });
        var wrongRun = await RunCli("record-profile-batch", path, "w1", preparedB.CaptureFile!, wrongDraft);
        Assert.Equal(1, wrongRun.ExitCode);
        var wrongResult = JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(wrongRun.Output, ExportSession.Json)!;
        var errorFile = Assert.Single(Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json"));
        Assert.StartsWith("unidentified-", Path.GetFileName(errorFile), StringComparison.Ordinal);
        Assert.Null(JsonNode.Parse(File.ReadAllText(errorFile))!["observedAt"]);

        // Now submit A's draft against A's EARLIER capture using repairId, plus B's draft against B's capture.
        var retryA = Path.Combine(root, "correct-capture-a.json");
        Save(retryA, new[] { new ExportSession.ProfileDraftBatchItem(people[0].Id, UnknownFields(), RepairId: wrongResult.Items[0].InputFile) });
        var okA = await RunCli("record-profile-batch", path, "w1", preparedA.CaptureFile!, retryA);
        Assert.True(okA.ExitCode == 0, okA.Error);
        Assert.Empty(Directory.GetFiles(Path.Combine(path, "profile-errors"), "*.json"));

        var draftB = Path.Combine(root, "correct-capture-b.json");
        Save(draftB, new[] { new ExportSession.ProfileDraftBatchItem(people[1].Id, UnknownFields()) });
        var okB = await RunCli("record-profile-batch", path, "w1", preparedB.CaptureFile!, draftB);
        Assert.True(okB.ExitCode == 0, okB.Error);
        session.FinishJob("w1", job.JobId);
        Assert.Equal("complete", session.SourceStatus().CollectionJobs.Single().State);
    }

    private ExportSession.PreparedSource CompleteCapturedWorkflowProfile(ExportSession session, string worker, string name)
    {
        var events = Path.Combine(root, name + ".jsonl");
        File.WriteAllText(events, "");
        var agent = "native-" + worker;
        var prepared = session.PrepareNextSource(worker, "profile", "workiq-retrieve", events, agent);
        AppendEvent(events, "tool.execution_start", new { toolCallId = name, toolName = prepared.Request!.ToolName,
            arguments = prepared.Request.Arguments }, agent);
        AppendEvent(events, "tool.execution_complete", new { toolCallId = name, success = true,
            result = new { content = "{\"hits\":[]}" } }, agent);
        var captured = session.Capture(prepared.TicketFile!);
        FinishSource(session, prepared.Claim, Ok(JsonNode.Parse(File.ReadAllText(captured.ResponseFile))!.AsObject()));
        return prepared;
    }

    private string SeedWorkflow(int people = 17, int workers = 2, bool unavailableMetadata = false, bool rootPhoto = false)
    {
        var path = ExportSession.Start("Fictitious root", RootId, AccountId, workers, root).RunPath;
        using var session = ExportSession.Open(path);
        var users = Enumerable.Range(0, people).Select(index =>
        {
            var id = index == 0 ? RootId : $"40000000-0000-0000-0000-{index:000000000000}";
            var user = User(id, "Fictitious Person " + index);
            user["mail"] = "workflow" + index + "@example.test";
            return user;
        }).ToArray();
        var directory = new List<(string Path, JsonObject Response)>
        {
            (ExportSession.UserPath(RootId), Ok(users[0].DeepClone().AsObject())),
            (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
            (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(users.Skip(1)
                .Select(user => (JsonNode?)user.DeepClone()).ToArray()) }))
        };
        foreach (var user in users.Skip(1))
        {
            var id = user["id"]!.GetValue<string>();
            directory.Add((ExportSession.UserPath(id), Ok(user.DeepClone().AsObject())));
            directory.Add((ExportSession.ReportsPath(id), Empty()));
        }
        foreach (var batch in directory.Chunk(25)) Ingest(session, batch);
        foreach (var user in users)
        {
            var id = user["id"]!.GetValue<string>();
            Ingest(session, (ExportSession.PhotoPath(id), unavailableMetadata && id == RootId
                ? new JsonObject { ["statusCode"] = 503 } : rootPhoto && id == RootId ? Metadata("v1") : Missing("ImageNotFound")));
        }
        if (unavailableMetadata) Ingest(session, (ExportSession.PhotoPath(RootId), new JsonObject { ["statusCode"] = 503 }));
        return path;
    }

    private void CompleteFixtureJob(ExportSession session, ExportSession.JobLease lease, bool unavailableProfile = false)
    {
        var people = JsonSerializer.Deserialize<ExportSession.Person[]>(File.ReadAllText(lease.JobFile), ExportSession.Json)!;
        foreach (var person in people)
        {
            if (unavailableProfile && person.Id == people[^1].Id)
            {
                FinishSource(session, session.ClaimSource(lease.Worker, "profile", [person.Id]), new JsonObject { ["statusCode"] = 503 });
                FinishSource(session, session.ClaimSource(lease.Worker, "profile", [person.Id]), new JsonObject { ["statusCode"] = 503 });
            }
            else
            {
                if (!session.SourceStatus().Reads.Any(read => read.Kind == "profile" && read.Target == person.Id && read.State == "completed"))
                    FinishSource(session, session.ClaimSource(lease.Worker, "profile", [person.Id]), Ok(new JsonObject()));
                session.Profile(person.Id, ProfileInput(session, person, sourceCompleted: false), lease.Worker);
            }
        }
    }

    private sealed class CollectionClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (byte[] Run, byte[] Sources) MakeUnversioned(string path)
    {
        var stateFile = Path.Combine(path, "state.json");
        var sourcesFile = Path.Combine(path, "source-coordination.json");
        var state = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject();
        state.Remove("stateVersion");
        state.Remove("collector");
        state.Remove("workerLimit");
        var sources = JsonNode.Parse(File.ReadAllText(sourcesFile))!.AsObject();
        sources.Remove("stateVersion");
        Save(stateFile, state);
        Save(sourcesFile, sources);
        return (File.ReadAllBytes(stateFile), File.ReadAllBytes(sourcesFile));
    }
}
