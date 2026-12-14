using System.Text.Json;
using System.Text.Json.Nodes;
using OrgExplorer.OrgExport;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Trait("Category", "Filesystem")]
public sealed class OrgExportCaptureSummaryCliTests : OrgExportTestBase
{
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
}
