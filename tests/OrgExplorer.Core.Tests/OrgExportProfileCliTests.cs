using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Trait("Category", "Filesystem")]
public sealed class OrgExportProfileCliTests : OrgExportTestBase
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task Cli_reports_mixed_results_and_retains_failures_over_earlier_success_until_corrected(
        int failedIndex, bool malformed)
    {
        var path = Seed();
        string failedInput;
        string successfulInput;
        byte[] earlier;
        using (var session = ExportSession.Open(path))
        {
            Ingest(session,
                (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(User(ChildId)) })),
                (ExportSession.ReportsPath(ChildId), Empty()),
                (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")),
                (ExportSession.PhotoPath(ChildId), Missing("ImageNotFound")));
            var people = session.Plan().People;
            failedInput = ProfileInput(session, people.Single(person => person.Id == RootId));
            successfulInput = ProfileInput(session, people.Single(person => person.Id == ChildId));
            session.Profile(RootId, failedInput);
            earlier = File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json"));
        }
        var original = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(failedInput), ExportSession.Json)!;
        if (malformed) File.WriteAllText(failedInput, "{invalid");
        else Save(failedInput, original with { Email = "wrong-person@example.test" });
        var batch = Path.Combine(root, "cli-batch.json");
        var inputs = failedIndex == 0 ? new[] { failedInput, successfulInput } : new[] { successfulInput, failedInput, successfulInput };
        Save(batch, inputs);

        var result = await RunCli("profiles", path, batch);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Error);
        var json = JsonNode.Parse(result.Output)!;
        Assert.Equal(inputs.Length - 1, json["succeeded"]!.GetValue<int>());
        Assert.Equal(1, json["failed"]!.GetValue<int>());
        Assert.Equal(inputs.Length, json["items"]!.AsArray().Count);
        for (var index = 0; index < inputs.Length; index++)
        {
            Assert.Equal(index, json["items"]![index]!["index"]!.GetValue<int>());
            Assert.Equal(inputs[index], json["items"]![index]!["inputFile"]!.GetValue<string>());
            Assert.Equal(index != failedIndex, json["items"]![index]!["recorded"]!.GetValue<bool>());
        }
        Assert.False(string.IsNullOrWhiteSpace(json["items"]![failedIndex]!["error"]!.GetValue<string>()));
        if (malformed) Assert.Null(json["items"]![failedIndex]!["directoryId"]);
        else Assert.Contains("identity", json["items"]![failedIndex]!["error"]!.GetValue<string>());
        Assert.Equal(earlier, File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json")));
        var successful = File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json"));
        var sources = Directory.GetFiles(Path.Combine(path, "sources")).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);
        var rejected = await RunCli("publish", path);
        Assert.Equal(1, rejected.ExitCode);
        Assert.Empty(rejected.Output);
        Assert.Contains("Unresolved profile inputs", JsonNode.Parse(rejected.Error)!["error"]!.GetValue<string>());

        Save(failedInput, original);
        Save(batch, new[] { failedInput });
        var corrected = await RunCli("profiles", path, batch);
        Assert.Equal(0, corrected.ExitCode);
        Assert.Empty(corrected.Error);
        Assert.Single(JsonNode.Parse(corrected.Output)!["items"]!.AsArray());
        Assert.Equal(successful, File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json")));
        var published = await RunCli("publish", path);
        Assert.Equal(0, published.ExitCode);
        Assert.Empty(published.Error);
        var import = JsonNode.Parse(published.Output)!["importPath"]!.GetValue<string>();
        var destination = Path.GetDirectoryName(import)!;
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(import))!["people"]!.AsArray().Count);
        Assert.Equal(successful, File.ReadAllBytes(Path.Combine(destination, "profiles", ChildId + ".json")));
        foreach (var (file, bytes) in sources)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(destination, "sources", file)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cli_profile_arrays_have_stable_counts_and_item_arrays(int count)
    {
        var path = Seed();
        string input;
        using (var session = ExportSession.Open(path)) input = ProfileInput(session, session.Plan().People.Single());
        var batch = Path.Combine(root, "cardinality.json");
        Save(batch, Enumerable.Repeat(input, count).ToArray());

        var result = await RunCli("profiles", path, batch);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        var json = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(count, json["succeeded"]!.GetValue<int>());
        Assert.Equal(0, json["failed"]!.GetValue<int>());
        var items = json["items"]!.AsArray();
        Assert.Equal(count, items.Count);
        for (var index = 0; index < count; index++)
        {
            Assert.Equal(index, items[index]!["index"]!.GetValue<int>());
            Assert.Equal(input, items[index]!["inputFile"]!.GetValue<string>());
            Assert.Equal(RootId, items[index]!["directoryId"]!.GetValue<string>());
            Assert.True(items[index]!["recorded"]!.GetValue<bool>());
            Assert.Null(items[index]!["error"]);
        }
        Assert.Equal(count == 0 ? 0 : 1, Directory.GetFiles(Path.Combine(path, "profiles")).Length);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"not-an-array\"")]
    [InlineData("[null]")]
    [InlineData("[42]")]
    [InlineData("[\"\"]")]
    public async Task Cli_rejects_invalid_batch_shapes_before_processing_members(string content)
    {
        var path = Seed();
        var batch = Path.Combine(root, "invalid-batch.json");
        if (JsonNode.Parse(content) is JsonArray array)
        {
            using var session = ExportSession.Open(path);
            array.Insert(0, JsonValue.Create(ProfileInput(session, session.Plan().People.Single())));
            content = array.ToJsonString();
        }
        File.WriteAllText(batch, content);

        var result = await RunCli("profiles", path, batch);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.False(string.IsNullOrWhiteSpace(JsonNode.Parse(result.Error)!["error"]!.GetValue<string>()));
        Assert.Empty(Directory.GetFiles(Path.Combine(path, "profiles")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Earlier_success_cannot_resolve_a_newer_failed_observation_even_at_the_failed_input_path(bool cli)
    {
        var path = Seed();
        string earlierInput;
        using (var session = ExportSession.Open(path))
        {
            Ingest(session, (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")));
            earlierInput = ProfileInput(session, session.Plan().People.Single());
            session.Profile(RootId, earlierInput);
        }
        var earlier = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(earlierInput), ExportSession.Json)!;
        var saved = File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json"));
        var newer = earlier with { ObservedAt = earlier.ObservedAt.AddSeconds(1), Error = "Newer source lookup failed." };
        var failedInput = Path.Combine(root, "newer-failure.json");
        Save(failedInput, newer);
        var batch = Path.Combine(root, "ordered-profiles.json");
        Save(batch, new[] { failedInput, earlierInput });

        var failed = await ProfilesAtSeam(cli, path, batch, 1);

        Assert.Equal(0, failed.Succeeded);
        Assert.Equal(2, failed.Failed);
        Assert.Contains("earlier", failed.Items[1].Error);
        Assert.Equal(saved, File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json")));
        using (var session = ExportSession.Open(path, publishing: true))
            Assert.Throws<InvalidOperationException>(() => session.Publish());

        Save(failedInput, earlier);
        Save(batch, new[] { failedInput });
        var replayed = await ProfilesAtSeam(cli, path, batch, 1);
        Assert.Equal(1, replayed.Failed);
        Assert.Contains("earlier", replayed.Items.Single().Error);
        using (var session = ExportSession.Open(path, publishing: true))
            Assert.Throws<InvalidOperationException>(() => session.Publish());

        var correctedInput = Path.Combine(root, "corrected-replacement.json");
        Save(correctedInput, newer with { Error = null });
        Save(batch, new[] { correctedInput });
        var corrected = await ProfilesAtSeam(cli, path, batch, 0);
        Assert.Equal(1, corrected.Succeeded);
        Assert.Equal(0, corrected.Failed);
        using var reopened = ExportSession.Open(path, publishing: true);
        Assert.NotNull(JsonSerializer.SerializeToNode(reopened.Publish())!["importPath"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Correcting_an_identity_mismatch_resolves_its_input_without_replaying_other_successes(bool cli)
    {
        var path = Seed();
        string rootInput;
        using (var session = ExportSession.Open(path))
        {
            Ingest(session,
                (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(User(ChildId)) })),
                (ExportSession.ReportsPath(ChildId), Empty()),
                (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")),
                (ExportSession.PhotoPath(ChildId), Missing("ImageNotFound")));
            var people = session.Plan().People;
            rootInput = ProfileInput(session, people.Single(person => person.Id == RootId));
            session.Profile(RootId, rootInput);
            session.Profile(ChildId, ProfileInput(session, people.Single(person => person.Id == ChildId)));
        }
        var other = File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json"));
        var sources = Directory.GetFiles(Path.Combine(path, "sources")).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);
        var correct = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(rootInput), ExportSession.Json)!;
        var failedInput = Path.Combine(root, "mismatched-identity.json");
        Save(failedInput, correct with { DirectoryId = ChildId });
        var batch = Path.Combine(root, "identity-correction.json");
        Save(batch, new[] { failedInput });

        var failed = await ProfilesAtSeam(cli, path, batch, 1);

        Assert.Equal(1, failed.Failed);
        Assert.Contains("identity", failed.Items.Single().Error);
        using (var session = ExportSession.Open(path, publishing: true))
            Assert.Throws<InvalidOperationException>(() => session.Publish());
        Save(failedInput, correct);
        var corrected = await ProfilesAtSeam(cli, path, batch, 0);
        Assert.Equal(1, corrected.Succeeded);
        Assert.Equal(0, corrected.Failed);
        Assert.Equal(other, File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json")));
        using var reopened = ExportSession.Open(path, publishing: true);
        var import = JsonSerializer.SerializeToNode(reopened.Publish())!["importPath"]!.GetValue<string>();
        foreach (var (file, bytes) in sources)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(import)!, "sources", file)));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task Reusing_a_failed_input_for_another_person_preserves_the_verified_failure(bool cli, int laterSeconds)
    {
        var path = Seed();
        string rootInput;
        string childInput;
        using (var session = ExportSession.Open(path))
        {
            Ingest(session,
                (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = new JsonArray(User(ChildId)) })),
                (ExportSession.ReportsPath(ChildId), Empty()),
                (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")),
                (ExportSession.PhotoPath(ChildId), Missing("ImageNotFound")));
            var people = session.Plan().People;
            rootInput = ProfileInput(session, people.Single(person => person.Id == RootId));
            childInput = ProfileInput(session, people.Single(person => person.Id == ChildId));
            session.Profile(RootId, rootInput);
            session.Profile(ChildId, childInput);
        }
        var original = File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json"));
        var rootObservation = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(rootInput), ExportSession.Json)!;
        var childObservation = JsonSerializer.Deserialize<ExportSession.Observation>(File.ReadAllText(childInput), ExportSession.Json)!;
        var failedObservation = rootObservation with
        {
            ObservedAt = childObservation.ObservedAt.AddSeconds(1),
            Error = "Newer lookup for the root Person failed."
        };
        var reusedInput = Path.Combine(root, "reused-input.json");
        var batch = Path.Combine(root, "reused-input-batch.json");
        Save(reusedInput, failedObservation);
        Save(batch, new[] { reusedInput });
        var failed = await ProfilesAtSeam(cli, path, batch, 1);
        Assert.Equal(1, failed.Failed);

        Save(reusedInput, childObservation with { ObservedAt = failedObservation.ObservedAt.AddSeconds(laterSeconds) });
        var unrelatedSuccess = await ProfilesAtSeam(cli, path, batch, 0);

        Assert.Equal(1, unrelatedSuccess.Succeeded);
        Assert.Equal(0, unrelatedSuccess.Failed);
        Assert.Equal(ChildId, unrelatedSuccess.Items.Single().DirectoryId);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(path, "profiles", RootId + ".json")));
        var savedChild = File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json"));
        using (var session = ExportSession.Open(path, publishing: true))
        {
            var rejection = Assert.Throws<InvalidOperationException>(() => session.Publish());
            Assert.Contains("Unresolved profile inputs", rejection.Message);
        }

        var correctedInput = Path.Combine(root, "corrected-root.json");
        Save(correctedInput, failedObservation with { Error = null });
        Save(batch, new[] { correctedInput });
        var corrected = await ProfilesAtSeam(cli, path, batch, 0);
        Assert.Equal(1, corrected.Succeeded);
        Assert.Equal(0, corrected.Failed);
        Assert.Equal(savedChild, File.ReadAllBytes(Path.Combine(path, "profiles", ChildId + ".json")));
        using var reopened = ExportSession.Open(path, publishing: true);
        var import = JsonSerializer.SerializeToNode(reopened.Publish())!["importPath"]!.GetValue<string>();
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(import))!["people"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("NORTH/001.2", "NORTH", "001.2")]
    [InlineData("NORTH/Mobile", "NORTH", null)]
    [InlineData("2/REDMND", "2", null)]
    public void Office_components_preserve_source_room_text_and_flag_unknown_suffixes(
        string location, string building, string? office)
    {
        var fields = new Dictionary<string, object?>();
        var warnings = new List<string>();
        ExportSession.ApplyOffice(fields, location, warnings, "person@example.test");
        Assert.Equal(building, fields["officeBuilding"]);
        if (office is null)
        {
            Assert.False(fields.ContainsKey("officeNumber"));
            Assert.NotEmpty(warnings);
        }
        else Assert.Equal(office, fields["officeNumber"]);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("metadata")]
    [InlineData("photo")]
    public async Task Cli_best_effort_unavailable_lookups_publish_verified_directory_fields_and_preserve_saved_values(string kind)
    {
        var path = Seed();
        var enabled = await RunCli("source-authorize-best-effort", path, "Owner-approved best-effort collection.");
        Assert.Equal(0, enabled.ExitCode);
        Assert.Empty(enabled.Error);
        using var session = ExportSession.Open(path);
        var failure = new JsonObject { ["statusCode"] = 503, ["error"] = new JsonObject { ["code"] = "CircuitOpen" } };
        if (kind == "metadata")
        {
            Ingest(session, (ExportSession.PhotoPath(RootId), (JsonObject)failure.DeepClone()));
            Ingest(session, (ExportSession.PhotoPath(RootId), (JsonObject)failure.DeepClone()));
        }
        else Ingest(session, (ExportSession.PhotoPath(RootId), kind == "photo" ? Metadata("v2") : Missing("ImageNotFound")));
        if (kind == "profile")
        {
            FinishSource(session, session.ClaimSource("profile", "profile", [RootId]), failure);
            Assert.Single(JsonSerializer.SerializeToNode(session.Jobs())!["jobFiles"]!.AsArray());
            FinishSource(session, session.ClaimSource("profile-retry", "profile", [RootId]), failure);
        }
        else RecordProfile(session);
        if (kind == "photo")
        {
            var target = $"/users/{RootId}/photo/$value";
            FinishSource(session, session.ClaimSource("photo", "photo", [target]), Missing("ImageNotFound"));
            FinishSource(session, session.ClaimSource("photo-retry", "photo", [target]), Missing("ImageNotFound"));
        }
        if (kind != "profile")
            Assert.True(JsonSerializer.SerializeToNode(session.ReusePhoto(RootId))!["lookupUnavailable"]!.GetValue<bool>());

        var published = JsonSerializer.SerializeToNode(session.Publish())!;
        var import = published["importPath"]!.GetValue<string>();
        var person = JsonNode.Parse(File.ReadAllText(import))!["people"]!.AsArray().Single()!.AsObject();
        Assert.Equal("Example Engineer", person["jobTitle"]!.GetValue<string>());
        Assert.False(person.ContainsKey("officeState"));
        Assert.False(person.ContainsKey("officeCountry"));
        Assert.False(person.ContainsKey("photoPath"));
        Assert.Equal(kind == "profile" ? 1 : 0, published["unavailableProfileLookups"]!.GetValue<int>());
        Assert.Equal(kind == "profile" ? 0 : 1, published["unavailablePhotoLookups"]!.GetValue<int>());
        Assert.Equal(kind == "profile" ? 1 : 0, published["unavailablePhotos"]!.GetValue<int>());
        var folder = Path.GetDirectoryName(import)!;
        var coverage = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "coverage.json")))!;
        Assert.Equal("degraded", coverage["enrichmentStatus"]!.GetValue<string>());
        Assert.Contains(kind == "photo" ? "ImageNotFound" : "CircuitOpen",
            File.ReadAllText(Path.Combine(folder, "unavailable-enrichment.json")));

        using var app = ApplicationWorkflow.CreateInMemory();
        Assert.True(app.OpenWorkspace("best-effort-preservation"));
        File.WriteAllBytes(Path.Combine(root, "prior.png"), Png);
        var prior = Path.Combine(root, "prior.json");
        Save(prior, new
        {
            schemaVersion = 1, batchId = Guid.NewGuid(), observedAt = "2026-01-01T00:00:00Z",
            people = new[] { new { email = "person1@example.test", displayName = "Prior name",
                managerEmail = (string?)null, officeState = "Prior state", officeCountry = "Prior country", photoPath = "prior.png" } }
        });
        Assert.True(app.ApplyImport(app.PreviewImportFile(prior).Id), app.Status);
        Assert.True(app.ApplyImport(app.PreviewImportFile(import).Id), app.Status);
        var saved = app.People.Single(person => person.Email == "person1@example.test");
        Assert.Equal("Prior state", saved.OfficeState);
        Assert.Equal("Prior country", saved.OfficeCountry);
        Assert.Equal(Png, app.GetPhoto("person1@example.test")!.Bytes.ToArray());
    }
}
