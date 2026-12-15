using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Collection("RealOsProcessAndFilesystem")]
[Trait("Category", "Filesystem")]
public sealed class OrgExportScaleTests : OrgExportTestBase
{
    [Fact]
    public async Task Prepare_source_keeps_claim_and_ticket_atomic_and_waits_past_short_source_lock_contention()
    {
        var path = ExportSession.Start("Example Person", RootId, AccountId, 2, root).RunPath;
        using var session = ExportSession.Open(path);
        var user = User(RootId);
        Ingest(session, (ExportSession.UserPath(RootId), Ok(user)),
            (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
            (ExportSession.ReportsPath(RootId), Empty()),
            (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")));
        var job = session.NextJob("w1").Job!;
        var events = Path.Combine(root, "atomic-prepare.jsonl");
        File.WriteAllText(events, "{\"type\":\"session.start\"");
        Assert.Throws<InvalidOperationException>(() =>
            session.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-1"));
        Assert.DoesNotContain(session.SourceStatus().Reads, read => read.State == "active");

        File.WriteAllText(events, "{\"type\":\"session.start\"}\n");
        var lockFile = Path.Combine(path, ".source-lock");
        using var acquired = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var gate = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            acquired.Set();
#pragma warning disable RS0030 // Real-OS wait: holding OS FileShare.None .source-lock across real lock-contention retry window
            Thread.Sleep(TimeSpan.FromSeconds(5.5));
#pragma warning restore RS0030
        });
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(15)));
        var prepared = session.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-1");
        await holder;

        Assert.NotNull(prepared.Claim.ClaimId);
        Assert.NotNull(prepared.TicketFile);
        var attempt = session.SourceStatus().Reads.Single(read => read.Kind == "profile" && read.Target == RootId).Attempts.Single();
        Assert.Equal(prepared.Claim.ClaimId, attempt.ClaimId);
        Assert.Equal(Path.GetRelativePath(path, prepared.TicketFile!), attempt.CaptureTicket);
        Assert.False(string.IsNullOrWhiteSpace(attempt.CaptureTicketSha256));
        Assert.Equal(RootId, job.JobId);
    }

    [Fact]
    public void Receipt_index_invalidates_on_new_receipts_and_publish_verifies_disk_receipts_directly()
    {
        var path = Seed();
        using (var first = ExportSession.Open(path))
            Assert.Single(first.Plan().People);
        var indexFile = Path.Combine(path, ".receipt-index.json");
        Assert.True(File.Exists(indexFile));

        using (var second = ExportSession.Open(path))
        {
            Assert.Single(second.Plan().People);
            Ingest(second, (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")));
            Assert.True(second.Plan().Receipts.ContainsKey(ExportSession.PhotoPath(RootId)));
            RecordProfile(second);
        }

        var receiptFile = Directory.GetFiles(Path.Combine(path, "receipts"), "*.json").First();
        var originalBytes = File.ReadAllBytes(receiptFile);
        var originalLastWrite = File.GetLastWriteTimeUtc(receiptFile);
        var originalReceipt = JsonSerializer.Deserialize<ExportSession.Receipt>(originalBytes, ExportSession.Json)!;
        var staleBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            originalReceipt with { ObservedAt = originalReceipt.ObservedAt.AddDays(-2) }, ExportSession.Json) + "\n");
        File.WriteAllBytes(receiptFile, staleBytes);
        File.SetLastWriteTimeUtc(receiptFile, originalLastWrite);
        using (var tampered = ExportSession.Open(path, publishing: true))
            Assert.Contains("Old receipts", Assert.Throws<InvalidOperationException>(() => tampered.Publish()).Message);

        File.WriteAllBytes(receiptFile, originalBytes);
        File.SetLastWriteTimeUtc(receiptFile, originalLastWrite);
        using var publisher = ExportSession.Open(path, publishing: true);
        var published = JsonSerializer.SerializeToNode(publisher.Publish())!;
        var exportDir = Path.GetDirectoryName(published["importPath"]!.GetValue<string>())!;
        Assert.False(File.Exists(Path.Combine(exportDir, ".receipt-index.json")));
    }

    [Fact]
    public void Prefix_checkpoint_accelerates_ticket_creation_while_capture_still_rejects_prior_history_tampering()
    {
        var path = Seed();
        var events = Path.Combine(root, "chunked-history.jsonl");
        var padding = new string('x', 1100 * 1024);
        AppendEvent(events, "session.start", new { marker = "original", padding });
        var requestFile = Path.Combine(root, "chunked-req.json");
        var args1 = new { query = "first fictitious lookup" };
        Save(requestFile, new { toolName = "workiq-retrieve", arguments = args1 });

        using (var session = ExportSession.Open(path))
        {
            var ticket1 = session.BeginCapture(events, requestFile);
            Assert.True(File.Exists(Path.Combine(path, ".events-prefix-checkpoint.json")));
            AppendEvent(events, "tool.execution_start", new { toolCallId = "c1", toolName = "workiq-retrieve", arguments = args1 });
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "c1", success = true, result = new { content = "{\"hits\":[]}" } });
            Assert.Equal("{\"hits\":[]}", File.ReadAllText(session.Capture(ticket1).ResponseFile));

            var args2 = new { query = "second fictitious lookup" };
            Save(requestFile, new { toolName = "workiq-retrieve", arguments = args2 });
            var ticket2 = session.BeginCapture(events, requestFile);
            AppendEvent(events, "tool.execution_start", new { toolCallId = "c2", toolName = "workiq-retrieve", arguments = args2 });
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "c2", success = true, result = new { content = "{\"hits\":[]}" } });
            Assert.Equal("{\"hits\":[]}", File.ReadAllText(session.Capture(ticket2).ResponseFile));

            var args3 = new { query = "tampered fictitious lookup" };
            Save(requestFile, new { toolName = "workiq-retrieve", arguments = args3 });
            var ticket3 = session.BeginCapture(events, requestFile);
            // Mutate bytes inside the already-checkpointed first 1 MiB chunk; Capture must still detect it directly from disk.
            using (var tamper = new FileStream(events, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var head = new byte[512];
                var read = tamper.Read(head, 0, head.Length);
                var mutated = System.Text.Encoding.UTF8.GetString(head, 0, read).Replace("original", "modified", StringComparison.Ordinal);
                tamper.Position = 0;
                tamper.Write(System.Text.Encoding.UTF8.GetBytes(mutated));
            }
            AppendEvent(events, "tool.execution_start", new { toolCallId = "c3", toolName = "workiq-retrieve", arguments = args3 });
            AppendEvent(events, "tool.execution_complete", new { toolCallId = "c3", success = true, result = new { content = "{\"hits\":[]}" } });
            Assert.Contains("original session event stream changed",
                Assert.Throws<InvalidOperationException>(() => session.Capture(ticket3)).Message);

            RecordProfile(session);
            Ingest(session, (ExportSession.PhotoPath(RootId), Missing("ImageNotFound")));
        }

        using var publisher = ExportSession.Open(path, publishing: true);
        var published = JsonSerializer.SerializeToNode(publisher.Publish())!;
        var exportDir = Path.GetDirectoryName(published["importPath"]!.GetValue<string>())!;
        Assert.False(File.Exists(Path.Combine(exportDir, ".events-prefix-checkpoint.json")));
    }

    [Fact]
    public async Task Large_receipt_set_concurrent_prepare_and_batch_record_avoid_source_lock_contention()
    {
        var path = ExportSession.Start("Fictitious scale root", RootId, AccountId, 2, root).RunPath;
        var peopleIds = Enumerable.Range(1, 505)
            .Select(index => index == 1 ? RootId : $"50000000-0000-0000-0000-{index:000000000000}").ToArray();
        var reports = new JsonArray(peopleIds.Skip(1).Select((id, index) =>
        {
            var user = User(id, $"Fictitious Person {index + 2}");
            user["mail"] = $"scale{index + 2}@example.test";
            return (JsonNode?)user;
        }).ToArray());
        using (var seed = ExportSession.Open(path))
        {
            var rootUser = User(RootId, "Fictitious Scale Root");
            rootUser["mail"] = "scale1@example.test";
            var directory = new List<(string Path, JsonObject Response)>
            {
                (ExportSession.UserPath(RootId), Ok(rootUser)),
                (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
                (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = reports }))
            };
            directory.AddRange(peopleIds.Skip(1).Select(id => (ExportSession.ReportsPath(id), Empty())));
            directory.AddRange(peopleIds.Select(id => (ExportSession.PhotoPath(id), Missing("ImageNotFound"))));
            foreach (var batch in directory.Chunk(50))
            {
                var reqs = Path.Combine(root, Guid.NewGuid() + ".json");
                var resp = Path.Combine(root, Guid.NewGuid() + ".json");
                Save(reqs, batch.Select(v => v.Path).ToArray());
                Save(resp, new JsonObject { ["results"] = new JsonArray(batch.Select(v => (JsonNode?)v.Response.DeepClone()).ToArray()) });
                seed.Ingest(reqs, resp);
                var claim = seed.ClaimSource("fixture", "structured", batch.Select(v => v.Path).ToArray());
                var resultsFile = Path.Combine(root, Guid.NewGuid() + ".json");
                Save(resultsFile, batch.Select(v => new ExportSession.SourceResult(v.Path, v.Response)).ToArray());
                seed.FinishSource(claim.ClaimId!.Value, resultsFile);
            }
            Assert.Equal(505, seed.Plan().People.Length);
        }
        Assert.Equal(16, ExportSession.JobBatchSize(499));
        Assert.Equal(32, ExportSession.JobBatchSize(500));
        Assert.Equal(48, ExportSession.JobBatchSize(1000));

        var events = Path.Combine(root, "scale-concurrent.jsonl");
        File.WriteAllText(events, "{\"type\":\"session.start\"}\n");
        ExportSession.JobLease job1, job2;
        using (var dispatcher = ExportSession.Open(path))
        {
            job1 = dispatcher.NextJob("w1").Job!;
            job2 = dispatcher.NextJob("w2").Job!;
            Assert.Equal(32, job1.People);
            Assert.Equal(32, job2.People);
            Assert.Equal(16, dispatcher.SourceStatus().CollectionJobs.Count);
        }

        var prepared = await Task.WhenAll(
            Task.Run(() => { using var s = ExportSession.Open(path); return s.PrepareNextSource("w1", "profile", "workiq-retrieve", events, "agent-1"); }),
            Task.Run(() => { using var s = ExportSession.Open(path); return s.PrepareNextSource("w2", "profile", "workiq-retrieve", events, "agent-2"); }));
        Assert.All(prepared, item => Assert.NotNull(item.Claim.ClaimId));
        Assert.True(File.Exists(Path.Combine(path, ".receipt-index.json")));
    }

    [Fact]
    public void Legacy_on_disk_16_person_job_files_are_validated_and_adopted_before_first_dispatch()
    {
        var path = ExportSession.Start("Fictitious legacy scale root", RootId, AccountId, 2, root).RunPath;
        var peopleIds = Enumerable.Range(1, 505)
            .Select(index => index == 1 ? RootId : $"60000000-0000-0000-0000-{index:000000000000}").ToArray();
        var reports = new JsonArray(peopleIds.Skip(1).Select((id, index) =>
        {
            var user = User(id, $"Fictitious Legacy Person {index + 2}");
            user["mail"] = $"legacy{index + 2}@example.test";
            return (JsonNode?)user;
        }).ToArray());
        ExportSession.Person[] orderedPeople;
        using (var seed = ExportSession.Open(path))
        {
            var rootUser = User(RootId, "Fictitious Legacy Scale Root");
            rootUser["mail"] = "legacy1@example.test";
            var directory = new List<(string Path, JsonObject Response)>
            {
                (ExportSession.UserPath(RootId), Ok(rootUser)),
                (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
                (ExportSession.ReportsPath(RootId), Ok(new JsonObject { ["value"] = reports }))
            };
            directory.AddRange(peopleIds.Skip(1).Select(id => (ExportSession.ReportsPath(id), Empty())));
            directory.AddRange(peopleIds.Select(id => (ExportSession.PhotoPath(id), Missing("ImageNotFound"))));
            foreach (var batch in directory.Chunk(50))
            {
                var reqs = Path.Combine(root, Guid.NewGuid() + ".json");
                var resp = Path.Combine(root, Guid.NewGuid() + ".json");
                Save(reqs, batch.Select(v => v.Path).ToArray());
                Save(resp, new JsonObject { ["results"] = new JsonArray(batch.Select(v => (JsonNode?)v.Response.DeepClone()).ToArray()) });
                seed.Ingest(reqs, resp);
                var claim = seed.ClaimSource("fixture", "structured", batch.Select(v => v.Path).ToArray());
                var resultsFile = Path.Combine(root, Guid.NewGuid() + ".json");
                Save(resultsFile, batch.Select(v => new ExportSession.SourceResult(v.Path, v.Response)).ToArray());
                seed.FinishSource(claim.ClaimId!.Value, resultsFile);
            }
            orderedPeople = seed.Plan().People;
        }
        // Simulate an older helper's `plan` run that created immutable 16-person job files while CollectionJobs is still empty.
        foreach (var group in orderedPeople.Chunk(16))
        {
            var file = Path.Combine(path, "workers", group[0].Id + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(group, ExportSession.Json) + "\n");
        }

        using (var session = ExportSession.Open(path))
        {
            Assert.Empty(session.SourceStatus().CollectionJobs);
            var planned = JsonSerializer.SerializeToNode(session.Jobs())!["jobFiles"]!.AsArray();
            Assert.Equal(32, planned.Count);
            var first = session.NextJob("w1").Job!;
            Assert.Equal(16, first.People);
            Assert.Equal(32, session.SourceStatus().CollectionJobs.Count);
        }
    }
}
