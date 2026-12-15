using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using Xunit;

namespace OrgExplorer.Core.Tests;

public abstract class OrgExportTestBase : IDisposable
{
    protected const string RootId = "10000000-0000-0000-0000-000000000001";
    protected const string ChildId = "10000000-0000-0000-0000-000000000002";
    protected const string AltId = "10000000-0000-0000-0000-000000000003";
    protected const string AccountId = "20000000-0000-0000-0000-000000000001";
    protected readonly string root = Path.Combine(Path.GetTempPath(), "OrgExportTests-" + Guid.NewGuid());
    protected static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    protected string NewRun(string account = AccountId)
        => ExportSession.Create("Example Person", RootId, account, root);

    protected string Seed(string office = "NORTH/001.2", string account = AccountId)
    {
        var path = NewRun(account);
        using var session = ExportSession.Open(path);
        var user = User(RootId);
        user["officeLocation"] = office;
        Ingest(session, (ExportSession.UserPath(RootId), Ok(user)),
            (ExportSession.ManagerPath(RootId), Missing("Request_ResourceNotFound")),
            (ExportSession.ReportsPath(RootId), Empty()));
        return path;
    }

    protected void Ingest(ExportSession session, params (string Path, JsonObject Response)[] values)
    {
        Directory.CreateDirectory(root);
        var requests = Path.Combine(root, Guid.NewGuid() + ".json");
        var response = Path.Combine(root, Guid.NewGuid() + ".json");
        Save(requests, values.Select(v => v.Path).ToArray());
        var results = new JsonArray(values.Select(v => (JsonNode?)v.Response).ToArray());
        Save(response, new JsonObject { ["results"] = results });
        session.Ingest(requests, response);
        foreach (var value in values)
            CompleteSource(session, "structured", value.Path, value.Response);
    }

    protected void RecordProfile(ExportSession session, bool sourceCompleted = true)
    {
        var person = session.Plan().People.Single();
        session.Profile(person.Id, ProfileInput(session, person, sourceCompleted));
    }

    protected string ProfileInput(ExportSession session, ExportSession.Person person, bool sourceCompleted = true)
    {
        var evidence = Path.Combine(root, Guid.NewGuid() + ".json");
        Save(evidence, new { directoryId = person.Id, workPosition = new { city = "Fictitious city" } });
        var input = Path.Combine(root, Guid.NewGuid() + ".json");
        Save(input, new ExportSession.Observation(person.Id, person.Email, UnknownFields(), [evidence], [], null, DateTimeOffset.UtcNow));
        if (sourceCompleted) CompleteSource(session, "profile", person.Id, Ok(new JsonObject()));
        return input;
    }

    protected void CompleteSource(ExportSession session, string kind, string target, JsonObject response)
    {
        // Existing payload fixtures may deliberately re-ingest a changed result without making another source call.
        if (session.SourceStatus().Reads.Any(read => read.Kind == kind && read.Target == target && read.State == "completed")) return;
        var claim = session.ClaimSource("fixture", kind, [target]);
        if (claim.ClaimId is not null) FinishSource(session, claim, response);
    }

    protected void FinishSource(ExportSession session, ExportSession.SourceClaim claim, JsonObject response)
    {
        var results = Path.Combine(root, Guid.NewGuid() + ".json");
        Save(results, new[] { new ExportSession.SourceResult(claim.Targets.Single(), response) });
        session.FinishSource(claim.ClaimId!.Value, results);
    }

    protected static async Task<(int ExitCode, string Output, string Error)> RunCli(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "exec", "--runtimeconfig",
            Path.ChangeExtension(typeof(OrgExportTestBase).Assembly.Location, ".runtimeconfig.json"),
            typeof(ExportSession).Assembly.Location }.Concat(arguments))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (!process.WaitForExit(30_000))
                throw new TimeoutException($"The OrgExport CLI process {process.Id} did not signal exit within thirty seconds.");
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.WaitForExit(0))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(15000);
            }
        }
    }

    protected static async Task<ExportSession.ProfileBatchResult> ProfilesAtSeam(
        bool cli, string path, string batch, int expectedExitCode)
    {
        if (!cli)
        {
            using var session = ExportSession.Open(path);
            return session.Profiles(batch);
        }
        var result = await RunCli("profiles", path, batch);
        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Empty(result.Error);
        return JsonSerializer.Deserialize<ExportSession.ProfileBatchResult>(result.Output, ExportSession.Json)!;
    }

    protected static Dictionary<string, ExportSession.Field> UnknownFields() => new()
    {
        ["officeState"] = new("unknown", null, "Source does not establish work state."),
        ["officeCountry"] = new("unknown", null, "Source does not establish work country.")
    };

    protected string Blob()
    {
        var file = Path.Combine(root, Guid.NewGuid() + ".json");
        Save(file, new { statusCode = 200, contentType = "image/png", sizeBytes = Png.Length,
            base64Content = Convert.ToBase64String(Png) });
        return file;
    }

    protected static JsonObject User(string id, string name = "Example Person") => new()
    {
        ["id"] = id, ["mail"] = id == RootId ? "person1@example.test" : id == ChildId ? "person2@example.test" : "alternate@example.test",
        ["displayName"] = name, ["jobTitle"] = "Example Engineer", ["department"] = "Example Department"
    };

    protected static JsonObject Ok(JsonObject data) => new() { ["statusCode"] = 200, ["data"] = data };
    protected static JsonObject Empty() => Ok(new JsonObject { ["value"] = new JsonArray() });
    protected static JsonObject Missing(string code) => new()
        { ["statusCode"] = 404, ["error"] = new JsonObject { ["error"] = new JsonObject { ["code"] = code } } };
    protected static JsonObject Metadata(string etag) => Ok(new JsonObject
        { ["id"] = "default", ["width"] = 1, ["height"] = 1, ["@odata.mediaEtag"] = etag });

    protected static void Save(string file, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(value, ExportSession.Json));
    }

    protected static void AppendEvent(string file, string type, object data, string? agentId = null)
        => File.AppendAllText(file, JsonSerializer.Serialize(new { type, data, agentId, timestamp = DateTimeOffset.UtcNow }) + "\n");

    protected ExportSession.PreparedSource CompleteCapturedWorkflowProfile(ExportSession session, string worker, string name)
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

    protected string SeedWorkflow(int people = 17, int workers = 2, bool unavailableMetadata = false, bool rootPhoto = false)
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

    protected void CompleteFixtureJob(ExportSession session, ExportSession.JobLease lease, bool unavailableProfile = false)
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

    protected sealed class CollectionClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    protected static (byte[] Run, byte[] Sources) MakeUnversioned(string path)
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

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
