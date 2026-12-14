using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Trait("Category", "Filesystem")]
public sealed class OrgExportSourceCliTests : OrgExportTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cli_source_finish_reports_only_its_claim_while_status_retains_all_reads(bool recovery)
    {
        var path = NewRun();
        using var session = ExportSession.Open(path);
        foreach (var id in new[] { RootId, ChildId })
        {
            var previous = session.ClaimSource("photo-worker", "photo", [$"/users/{id}/photo/$value"]);
            FinishSource(session, previous, Ok(new JsonObject()));
        }
        var target = $"/users/{AltId}/photo/$value";
        var claim = session.ClaimSource("photo-worker", "photo", [target]);
        if (recovery)
        {
            FinishSource(session, claim, new JsonObject
            {
                ["statusCode"] = 503, ["error"] = new JsonObject { ["code"] = "CircuitOpen" }
            });
            session.BeginSourceRecovery();
            claim = session.ClaimSource("replacement", "photo", [target]);
        }
        var results = Path.Combine(root, "finish-results.json");
        Save(results, new[] { new ExportSession.SourceResult(target, Ok(new JsonObject())) });

        var result = await RunCli("source-finish", path, claim.ClaimId!.Value.ToString(), results);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        var output = JsonNode.Parse(result.Output)!;
        var read = Assert.Single(output["reads"]!.AsArray());
        Assert.Equal(target, read!["target"]!.GetValue<string>());
        Assert.Equal("completed", read["state"]!.GetValue<string>());
        Assert.Equal(claim.ClaimId.Value, output["claimId"]!.GetValue<Guid>());
        Assert.Equal(recovery, output["recoveryConsumed"]!.GetValue<bool>());
        Assert.Null(output["stopReason"]);
        var ledger = session.SourceStatus();
        Assert.Equal(3, ledger.Reads.Count);
        Assert.All(ledger.Reads, item => Assert.Equal("completed", item.State));
    }

    [Fact]
    public async Task Cli_per_read_recovery_authorization_preserves_prior_attempts_and_recovers_a_later_failure()
    {
        var path = NewRun();
        using var session = ExportSession.Open(path);
        var unavailable = new JsonObject
        {
            ["statusCode"] = 503, ["error"] = new JsonObject { ["code"] = "ServiceUnavailable" }
        };
        var firstTarget = $"/users/{RootId}/photo/$value";
        var first = session.ClaimSource("first", "photo", [firstTarget]);
        FinishSource(session, first, unavailable);
        session.BeginSourceRecovery();
        FinishSource(session, session.ClaimSource("first-retry", "photo", [firstTarget]), Ok(new JsonObject()));
        var laterTarget = $"/users/{ChildId}/photo/$value";
        FinishSource(session, session.ClaimSource("later", "photo", [laterTarget]), unavailable);
        Assert.Throws<InvalidOperationException>(() => session.BeginSourceRecovery());

        const string reason = "User explicitly authorized one retry per transiently failed read for this run.";
        var beforeAuthorization = DateTimeOffset.UtcNow;
        var result = await RunCli("source-authorize-per-read-recovery", path, reason);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        var authorization = JsonNode.Parse(result.Output)!["perReadRecovery"]!;
        Assert.Equal(reason, authorization["reason"]!.GetValue<string>());
        Assert.True(authorization["authorizedAt"]!.GetValue<DateTimeOffset>() >= beforeAuthorization);
        session.BeginSourceRecovery();
        var retry = session.ClaimSource("later-retry", "photo", [laterTarget]);
        Assert.Equal([laterTarget], retry.Targets);
        FinishSource(session, retry, Ok(new JsonObject()));
        var ledger = session.SourceStatus();
        Assert.True(ledger.RecoveryConsumed);
        Assert.All(ledger.Reads, read =>
        {
            Assert.Equal("completed", read.State);
            Assert.Equal(2, read.Attempts.Count);
            Assert.All(read.Attempts, attempt => Assert.NotNull(attempt.ResultFile));
        });
        Assert.Null(session.ClaimSource("replay", "photo", [firstTarget]).ClaimId);
    }

    [Fact]
    public async Task Cli_unclassified_recovery_authorizes_only_the_approved_read_without_rewriting_its_failure()
    {
        var path = NewRun();
        using var session = ExportSession.Open(path);
        FinishSource(session, session.ClaimSource("success", "profile", [RootId]), Ok(new JsonObject()));
        var failed = session.ClaimSource("failed", "profile", [ChildId]);
        const string otherId = "30000000-0000-0000-0000-000000000099";
        var other = session.ClaimSource("other", "profile", [otherId]);
        var unclassified = new JsonObject
        {
            ["statusCode"] = 200, ["data"] = new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = "Fictitious indexed profile could not be opened." }
            }
        };
        FinishSource(session, failed, unclassified);
        FinishSource(session, other, unclassified);
        Assert.Throws<InvalidOperationException>(() => session.BeginSourceRecovery());
        var before = session.SourceStatus();
        var originalAttempt = before.Reads.Single(read => read.Target == ChildId).Attempts.Single();
        var originalReceipt = File.ReadAllBytes(Path.Combine(path, originalAttempt.ResultFile!));

        const string reason = "User explicitly approved one retry of this unclassified profile read.";
        var result = await RunCli("source-authorize-unclassified-recovery", path, "profile", ChildId, reason);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal(reason, JsonNode.Parse(result.Output)!["unclassifiedRecovery"]!["reason"]!.GetValue<string>());
        var approved = session.SourceStatus();
        Assert.True(approved.RecoveryConsumed);
        Assert.Null(approved.PerReadRecovery);
        Assert.True(approved.Reads.Single(read => read.Target == ChildId).RecoveryEligible);
        Assert.False(approved.Reads.Single(read => read.Target == otherId).RecoveryEligible);
        Assert.Equal(originalAttempt, approved.Reads.Single(read => read.Target == ChildId).Attempts.Single());
        Assert.Equal(originalReceipt, File.ReadAllBytes(Path.Combine(path, originalAttempt.ResultFile!)));
        var retry = session.ClaimSource("retry", "profile", [RootId, ChildId]);
        Assert.Equal([ChildId], retry.Targets);
        FinishSource(session, retry, Ok(new JsonObject()));
        var after = session.SourceStatus();
        Assert.Single(after.Reads.Single(read => read.Target == RootId).Attempts);
        Assert.Equal(2, after.Reads.Single(read => read.Target == ChildId).Attempts.Count);
        Assert.Equal("failed", after.Reads.Single(read => read.Target == otherId).State);
        Assert.Null(session.ClaimSource("unapproved-retry", "profile", [otherId]).ClaimId);
    }

    [Fact]
    public async Task Cli_matching_error_recovery_records_the_exact_saved_error_and_retains_other_failures()
    {
        var path = NewRun();
        using var session = ExportSession.Open(path);
        var matching = session.ClaimSource("matching", "profile", [RootId]);
        var different = session.ClaimSource("different", "profile", [ChildId]);
        FinishSource(session, matching, new JsonObject
        {
            ["statusCode"] = 200, ["error"] = new JsonObject { ["message"] = "Fictitious indexed evidence could not be opened." }
        });
        FinishSource(session, different, new JsonObject
        {
            ["statusCode"] = 200, ["error"] = new JsonObject { ["message"] = "A different fictitious failure." }
        });
        var original = session.SourceStatus().Reads.Single(read => read.Target == RootId).Attempts.Single();

        const string reason = "User approved one retry per occurrence of this exact error for this run.";
        var result = await RunCli("source-authorize-matching-error-recovery", path, "profile", RootId, reason);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        var authorization = JsonNode.Parse(result.Output)!["matchingErrorRecovery"]!;
        Assert.Equal("profile", authorization["kind"]!.GetValue<string>());
        Assert.Equal(original.Error, authorization["error"]!.GetValue<string>());
        Assert.Equal(reason, authorization["reason"]!.GetValue<string>());
        session.BeginSourceRecovery();
        var ledger = session.SourceStatus();
        Assert.True(ledger.Reads.Single(read => read.Target == RootId).RecoveryEligible);
        Assert.False(ledger.Reads.Single(read => read.Target == ChildId).RecoveryEligible);
        Assert.Equal(original, ledger.Reads.Single(read => read.Target == RootId).Attempts.Single());
        FinishSource(session, session.ClaimSource("retry", "profile", [RootId]), Ok(new JsonObject()));
        Assert.Null(session.ClaimSource("unapproved-retry", "profile", [ChildId]).ClaimId);
    }

    [Fact]
    public async Task Cli_not_found_recovery_grants_one_approved_download_retry_without_reclassifying_absence()
    {
        var path = NewRun();
        using var session = ExportSession.Open(path);
        var target = $"/users/{ChildId}/photo/$value";
        FinishSource(session, session.ClaimSource("photo", "photo", [target]), new JsonObject
        {
            ["statusCode"] = 404, ["error"] = new JsonObject { ["code"] = "ErrorNonExistentStorage" }
        });
        var original = session.SourceStatus().Reads.Single().Attempts.Single();
        Assert.False(original.Retryable);
        Assert.Equal("failed", session.SourceStatus().Reads.Single().State);
        Assert.Throws<InvalidOperationException>(() => session.BeginSourceRecovery());

        const string reason = "User explicitly approved one retry of this not-found photo download.";
        var result = await RunCli("source-authorize-not-found-recovery", path, "photo", target, reason);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal(reason, JsonNode.Parse(result.Output)!["notFoundRecovery"]!["reason"]!.GetValue<string>());
        Assert.Equal(original, session.SourceStatus().Reads.Single().Attempts.Single());
        Assert.Equal("failed", session.SourceStatus().Reads.Single().State);
        Assert.True(session.SourceStatus().Reads.Single().RecoveryEligible);
        FinishSource(session, session.ClaimSource("retry", "photo", [target]), Ok(new JsonObject()));
        Assert.Equal("completed", session.SourceStatus().Reads.Single().State);
        Assert.Equal(2, session.SourceStatus().Reads.Single().Attempts.Count);
        Assert.Null(session.ClaimSource("replay", "photo", [target]).ClaimId);
    }

    [Fact]
    public async Task Cli_photo_omission_preserves_failed_receipts_and_existing_photo_without_waiving_profiles()
    {
        var path = Seed();
        using var session = ExportSession.Open(path);
        var child = User(ChildId, "Example Child");
        Ingest(session, (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(child) })),
            (ExportSession.UserPath(ChildId), Ok(User(ChildId, "Example Child"))),
            (ExportSession.ManagerPath(ChildId), Ok(User(RootId))),
            (ExportSession.ReportsPath(ChildId), Empty()),
            (ExportSession.PhotoPath(RootId), Metadata("v1")),
            (ExportSession.PhotoPath(ChildId), Missing("ImageNotFound")));
        var rootPerson = session.Plan().People.Single(person => person.Id == RootId);
        session.Profile(RootId, ProfileInput(session, rootPerson));
        var target = $"/users/{RootId}/photo/$value";
        var failure = Missing("ErrorNonExistentStorage");
        FinishSource(session, session.ClaimSource("photo", "photo", [target]), failure);
        session.AuthorizeNotFoundSourceRecovery("photo", target, "Explicit approval for the fictitious retry.");
        FinishSource(session, session.ClaimSource("photo-retry", "photo", [target]), failure);
        var attempts = session.SourceStatus().Reads.Single(read => read.Target == target).Attempts.ToArray();
        var receipts = attempts.Select(attempt => attempt.ResultFile!).Distinct().ToDictionary(file => file,
            file => File.ReadAllBytes(Path.Combine(path, file)));
        Assert.Throws<InvalidOperationException>(() => session.Publish());

        const string reason = "User approved omitting only this exhausted photo while preserving the saved app photo.";
        var omitted = await RunCli("source-omit-photo", path, RootId, reason);

        Assert.Equal(0, omitted.ExitCode);
        Assert.Empty(omitted.Error);
        Assert.Equal(reason, JsonNode.Parse(omitted.Output)!["photoOmission"]!["reason"]!.GetValue<string>());
        var read = session.SourceStatus().Reads.Single(read => read.Target == target);
        Assert.Equal("failed", read.State);
        Assert.Equal(attempts, read.Attempts);
        Assert.Null(session.ClaimSource("no-third-download", "photo", [target]).ClaimId);
        Assert.True(JsonSerializer.SerializeToNode(session.ReusePhoto(RootId))!["omitted"]!.GetValue<bool>());
        Assert.Contains("Source read is not completed", Assert.Throws<InvalidOperationException>(() => session.Publish()).Message);
        var childPerson = session.Plan().People.Single(person => person.Id == ChildId);
        session.Profile(ChildId, ProfileInput(session, childPerson));
        var published = JsonSerializer.SerializeToNode(session.Publish())!;
        var import = published["importPath"]!.GetValue<string>();
        var destination = Path.GetDirectoryName(import)!;
        var batch = JsonNode.Parse(File.ReadAllText(import))!;
        Assert.Equal(2, batch["people"]!.AsArray().Count);
        Assert.All(batch["people"]!.AsArray(), person => Assert.False(person!.AsObject().ContainsKey("photoPath")));
        Assert.Equal(1, published["omittedPhotos"]!.GetValue<int>());
        Assert.Equal(1, published["unavailablePhotos"]!.GetValue<int>());
        var coverage = JsonNode.Parse(File.ReadAllText(Path.Combine(destination, "coverage.json")))!;
        Assert.Equal(1, coverage["omittedPhotos"]!.GetValue<int>());
        Assert.Equal(1, coverage["unavailablePhotos"]!.GetValue<int>());
        Assert.Contains(reason, File.ReadAllText(Path.Combine(destination, "review-required.json")));
        foreach (var (receipt, bytes) in receipts)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(destination, receipt)));
        var retained = JsonSerializer.Deserialize<ExportSession.SourceLedger>(
            File.ReadAllText(Path.Combine(destination, "source-coordination.json")), ExportSession.Json)!;
        Assert.Equal("failed", retained.Reads.Single(item => item.Target == target).State);
        Assert.Equal(attempts, retained.Reads.Single(item => item.Target == target).Attempts);

        using var app = ApplicationWorkflow.CreateInMemory();
        Assert.True(app.OpenWorkspace("fictitious-photo-omission"));
        File.WriteAllBytes(Path.Combine(root, "saved.png"), Png);
        var prior = Path.Combine(root, "prior-photo.json");
        Save(prior, new
        {
            schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-01-01T00:00:00Z",
            people = new[] { new { email = "person1@example.test", displayName = "Example Person",
                managerEmail = (string?)null, photoPath = "saved.png" } }
        });
        var priorPreview = app.PreviewImportFile(prior);
        Assert.True(priorPreview.CanApply, string.Join("; ", priorPreview.Errors));
        Assert.True(app.ApplyImport(priorPreview.Id), app.Status);
        Assert.Equal(Png, app.GetPhoto("person1@example.test")!.Bytes.ToArray());
        Assert.True(app.ApplyImport(app.PreviewImportFile(import).Id), app.Status);
        Assert.Equal(Png, app.GetPhoto("person1@example.test")!.Bytes.ToArray());
        Assert.Null(app.GetPhoto("person2@example.test"));
    }
}
