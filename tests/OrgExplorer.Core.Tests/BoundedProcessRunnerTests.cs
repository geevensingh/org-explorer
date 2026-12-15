using System.Diagnostics;
using System.Text.Json;
using OrgExplorer.Desktop.Smoke;
using OrgExplorer.Installer.ProcessFixture;
using Xunit;

namespace OrgExplorer.Core.Tests;

[Collection("RealOsProcessAndFilesystem")]
public sealed class BoundedProcessRunnerTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(8, 4)]
    [InlineData(16, 4)]
    public void ResolveParallelism_clamps_to_one_through_four(int requested, int expected) =>
        Assert.Equal(expected, BoundedProcessRunner.ResolveParallelism(requested));

    [Fact]
    public void ProfileRefreshShards_manifest_is_nonempty_and_unique()
    {
        Assert.NotEmpty(BoundedProcessRunner.ProfileRefreshShards);
        Assert.All(BoundedProcessRunner.ProfileRefreshShards, shard => Assert.False(string.IsNullOrWhiteSpace(shard)));
        Assert.Equal(BoundedProcessRunner.ProfileRefreshShards.Length,
            BoundedProcessRunner.ProfileRefreshShards.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Run_preserves_input_order_and_respects_parallelism_limit()
    {
        var items = new[]
        {
            new BoundedProcessRunner.WorkItem("first",
                () => Cmd("echo first-output"), TimeSpan.FromSeconds(10)),
            new BoundedProcessRunner.WorkItem("second",
                () => Cmd("echo second-output"), TimeSpan.FromSeconds(10)),
            new BoundedProcessRunner.WorkItem("third",
                () => Cmd("echo third-output"), TimeSpan.FromSeconds(10))
        };

        var results = BoundedProcessRunner.Run(items, maxParallelism: 2, useAdmissionGate: false);

        Assert.Equal(["first", "second", "third"], results.Select(result => result.Name).ToArray());
        Assert.All(results, result =>
        {
            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.Null(result.Failure);
            Assert.Contains(result.Name + "-output", result.StandardOutput, StringComparison.Ordinal);
        });
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Run_allows_up_to_parallelism_limit_concurrently_and_blocks_excess_workers_until_slot_releases()
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "bounded-barrier-" + Guid.NewGuid().ToString("N")));
        var token = Guid.NewGuid().ToString("N");
        var names = new[] { "first", "second", "third" };
        var installations = new string[3];
        var pids = new string[3];
        var startedNames = new string[3];
        var releaseNames = new string[3];
        var started = new EventWaitHandle[3];
        var release = new EventWaitHandle[3];
        for (var i = 0; i < 3; i++)
        {
            installations[i] = Path.Combine(root, names[i], "Application");
            pids[i] = Path.Combine(root, names[i] + ".pid");
            startedNames[i] = $@"Local\OrgExplorer-bounded-bar-started-{i}-{token}";
            releaseNames[i] = $@"Local\OrgExplorer-bounded-bar-release-{i}-{token}";
            started[i] = new EventWaitHandle(false, EventResetMode.ManualReset, startedNames[i]);
            release[i] = new EventWaitHandle(false, EventResetMode.ManualReset, releaseNames[i]);
            Directory.CreateDirectory(Path.Combine(installations[i], "current"));
            File.WriteAllText(Path.Combine(installations[i], "current", "app.txt"), "Fictitious file");
        }

        Task<IReadOnlyList<BoundedProcessRunner.WorkResult>>? run = null;
        try
        {
            var items = Enumerable.Range(0, 3).Select(i => new BoundedProcessRunner.WorkItem(
                names[i],
                () => DeferredUninstallStart(root, installations[i], startedNames[i], releaseNames[i], pids[i]),
                TimeSpan.FromSeconds(15))).ToArray();

            run = Task.Factory.StartNew(
                () => BoundedProcessRunner.Run(items, maxParallelism: 2, useAdmissionGate: false),
                TaskCreationOptions.LongRunning);

            // Lower bound: two workers must become simultaneously active before either is released (fails if serial).
            Assert.True(WaitHandle.WaitAll([started[0], started[1]], TimeSpan.FromSeconds(10)),
                "Expected two workers to become simultaneously active under maxParallelism=2.");
            // Upper bound: the third worker must not start while both slots are occupied (fails if unbounded).
            Assert.False(started[2].WaitOne(TimeSpan.FromMilliseconds(400)),
                "Third worker started while two workers were still occupying both slots.");

            // Releasing one slot must allow the third worker to start while the second remains held.
            release[0].Set();
            Assert.True(started[2].WaitOne(TimeSpan.FromSeconds(10)),
                "Third worker did not start after the first worker released its slot.");

            release[1].Set();
            release[2].Set();
            var results = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(names, results.Select(result => result.Name).ToArray());
            Assert.All(results, result =>
            {
                Assert.Equal(0, result.ExitCode);
                Assert.False(result.TimedOut);
                Assert.Null(result.Failure);
            });
        }
        finally
        {
            foreach (var handle in release) handle.Set();
            if (run is not null)
            {
                try { await run.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) { /* Primary assertion failure already captured. */ }
            }
            foreach (var handle in started) handle.Dispose();
            foreach (var handle in release) handle.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Run_stops_remaining_workers_on_failure_and_preserves_root_failure()
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "bounded-failfast-" + Guid.NewGuid().ToString("N")));
        var installation = Path.Combine(root, "Application");
        var childPid = Path.Combine(root, "cleanup.pid");
        var token = Guid.NewGuid().ToString("N");
        var startedName = @"Local\OrgExplorer-bounded-ff-started-" + token;
        var releaseName = @"Local\OrgExplorer-bounded-ff-release-" + token;
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, startedName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        Directory.CreateDirectory(Path.Combine(installation, "current"));
        File.WriteAllText(Path.Combine(installation, "current", "app.txt"), "Fictitious file");

        try
        {
            var items = new[]
            {
                new BoundedProcessRunner.WorkItem("held-sibling",
                    () => DeferredUninstallStart(root, installation, startedName, releaseName, childPid),
                    TimeSpan.FromSeconds(15)),
                new BoundedProcessRunner.WorkItem("failing-worker",
                    () => Cmd("echo failing-detail 1>&2 && exit /b 17"),
                    TimeSpan.FromSeconds(10)),
                new BoundedProcessRunner.WorkItem("unstarted-worker",
                    () => Cmd("echo should-not-run"),
                    TimeSpan.FromSeconds(10))
            };

            var results = BoundedProcessRunner.Run(items, maxParallelism: 2, failFast: true, useAdmissionGate: false);

            var rootFailure = Assert.Single(results, result => result.Name == "failing-worker");
            Assert.Equal(17, rootFailure.ExitCode);
            Assert.Contains("failing-detail", rootFailure.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain(results, result => result.Name == "unstarted-worker");
            var sibling = Assert.Single(results, result => result.Name == "held-sibling");
            Assert.IsType<OperationCanceledException>(sibling.Failure);

            if (File.Exists(childPid))
            {
                try
                {
                    using var grandchild = Process.GetProcessById(int.Parse(File.ReadAllText(childPid)));
                    Assert.True(grandchild.WaitForExit(15000), "Job-object cancellation left a descendant process running.");
                }
                catch (ArgumentException) { /* Grandchild already exited. */ }
            }
        }
        finally
        {
            release.Set();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Run_terminates_owned_descendant_processes_via_job_object_on_timeout()
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "bounded-timeout-" + Guid.NewGuid().ToString("N")));
        var installation = Path.Combine(root, "Application");
        var childPid = Path.Combine(root, "cleanup.pid");
        var token = Guid.NewGuid().ToString("N");
        var startedName = @"Local\OrgExplorer-bounded-to-started-" + token;
        var releaseName = @"Local\OrgExplorer-bounded-to-release-" + token;
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, startedName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        Directory.CreateDirectory(Path.Combine(installation, "current"));
        File.WriteAllText(Path.Combine(installation, "current", "app.txt"), "Fictitious file");

        Process? grandchild = null;
        try
        {
            var items = new[]
            {
                new BoundedProcessRunner.WorkItem("timed-out-tree",
                    () => DeferredUninstallStart(root, installation, startedName, releaseName, childPid),
                    TimeSpan.FromSeconds(2))
            };

            var run = Task.Factory.StartNew(
                () => BoundedProcessRunner.Run(items, maxParallelism: 1, useAdmissionGate: false),
                TaskCreationOptions.LongRunning);

            Assert.True(started.WaitOne(TimeSpan.FromSeconds(15)), "Owned descendant process did not start.");
            grandchild = Process.GetProcessById(int.Parse(File.ReadAllText(childPid)));
            _ = grandchild.Handle;

            var results = await run.WaitAsync(TimeSpan.FromSeconds(10));
            var timedOut = Assert.Single(results);
            Assert.True(timedOut.TimedOut);
            Assert.IsType<TimeoutException>(timedOut.Failure);
            Assert.True(grandchild.WaitForExit(15000), "Timed-out job object left its owned descendant running.");
        }
        finally
        {
            release.Set();
            if (grandchild is not null)
            {
                using (grandchild)
                {
                    if (!grandchild.WaitForExit(15000)) { grandchild.Kill(true); grandchild.WaitForExit(15000); }
                }
            }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void Run_default_admission_gate_admits_child_and_clears_gate_variable_before_spawning_descendants()
    {
        var runtimeConfig = Path.ChangeExtension(typeof(BoundedProcessRunnerTests).Assembly.Location, ".runtimeconfig.json");
        var items = new[]
        {
            new BoundedProcessRunner.WorkItem(
                "gated-child",
                () => AdmissionFixtureStart("spawn-descendant", runtimeConfig),
                TimeSpan.FromSeconds(15))
        };

        var results = BoundedProcessRunner.Run(items, maxParallelism: 1);

        var result = Assert.Single(results);
        Assert.True(result.ExitCode == 0,
            $"exit={result.ExitCode}; timedOut={result.TimedOut}; stdout={result.StandardOutput}; stderr={result.StandardError}");
        Assert.False(result.TimedOut);
        Assert.Null(result.Failure);
        Assert.Contains("ADMISSION-OK gateBefore=present;gateAfter=cleared", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("DESCENDANT-GATE=cleared", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Runner")]
    public void WaitForAdmissionGateIfPresent_blocks_child_until_gate_is_signaled()
    {
        var runtimeConfig = Path.ChangeExtension(typeof(BoundedProcessRunnerTests).Assembly.Location, ".runtimeconfig.json");
        var gateName = @"Local\OrgExplorer-admission-block-" + Guid.NewGuid().ToString("N");
        using var gate = new EventWaitHandle(false, EventResetMode.AutoReset, gateName);
        var start = AdmissionFixtureStart("wait-only", runtimeConfig);
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment[BoundedProcessRunner.AdmissionGateVariable] = gateName;

        using var process = Process.Start(start)!;
        try
        {
            Assert.False(process.WaitForExit(350), "Child process did not block on the unsignaled admission gate.");
            gate.Set();
            Assert.True(process.WaitForExit(10000), "Child process did not resume after signaling the admission gate.");
            Assert.Equal(0, process.ExitCode);
            Assert.Contains("ADMISSION-OK gateBefore=present;gateAfter=cleared",
                process.StandardOutput.ReadToEnd(), StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); process.WaitForExit(15000); }
        }
    }

    [Fact]
    [Trait("Category", "Runner")]
    public async Task Run_default_admission_gate_terminates_admitted_descendants_on_timeout()
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "bounded-gated-timeout-" + Guid.NewGuid().ToString("N")));
        var installation = Path.Combine(root, "Application");
        var childPid = Path.Combine(root, "cleanup.pid");
        var token = Guid.NewGuid().ToString("N");
        var startedName = @"Local\OrgExplorer-gated-to-started-" + token;
        var releaseName = @"Local\OrgExplorer-gated-to-release-" + token;
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, startedName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        Directory.CreateDirectory(Path.Combine(installation, "current"));
        File.WriteAllText(Path.Combine(installation, "current", "app.txt"), "Fictitious file");
        var runtimeConfig = Path.ChangeExtension(typeof(BoundedProcessRunnerTests).Assembly.Location, ".runtimeconfig.json");

        Process? grandchild = null;
        try
        {
            var items = new[]
            {
                new BoundedProcessRunner.WorkItem(
                    "gated-timed-out-tree",
                    () => AdmissionFixtureStart("spawn-held-descendant", runtimeConfig,
                        installation, startedName, releaseName, childPid),
                    TimeSpan.FromSeconds(2))
            };

            var run = Task.Factory.StartNew(
                () => BoundedProcessRunner.Run(items, maxParallelism: 1),
                TaskCreationOptions.LongRunning);

            Assert.True(started.WaitOne(TimeSpan.FromSeconds(15)), "Admitted descendant process did not start.");
            grandchild = Process.GetProcessById(int.Parse(File.ReadAllText(childPid)));
            _ = grandchild.Handle;

            var results = await run.WaitAsync(TimeSpan.FromSeconds(10));
            var timedOut = Assert.Single(results);
            Assert.True(timedOut.TimedOut);
            Assert.IsType<TimeoutException>(timedOut.Failure);
            Assert.True(grandchild.WaitForExit(15000), "Timed-out gated job left its admitted descendant running.");
        }
        finally
        {
            release.Set();
            if (grandchild is not null)
            {
                using (grandchild)
                {
                    if (!grandchild.WaitForExit(15000)) { grandchild.Kill(true); grandchild.WaitForExit(15000); }
                }
            }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DrainOutput_and_ResolveWorkerFailure_fail_on_capture_errors_while_preserving_process_failures()
    {
        var (_, faultError) = BoundedProcessRunner.DrainOutput(
            Task.FromException<string>(new IOException("broken pipe")), "shard-a", "stdout");
        Assert.IsType<IOException>(faultError);

        var neverCompletes = new TaskCompletionSource<string>();
        var (_, timeoutError) = BoundedProcessRunner.DrainOutput(
            neverCompletes.Task, "shard-a", "stderr", TimeSpan.FromMilliseconds(25));
        Assert.IsType<TimeoutException>(timeoutError);

        // Zero exit code with stdout/stderr capture error must surface as a failure.
        Assert.Same(faultError, BoundedProcessRunner.ResolveWorkerFailure(
            "shard-a", TimeSpan.FromSeconds(10), timedOut: false, exitCode: 0, faultError, null));
        Assert.Same(timeoutError, BoundedProcessRunner.ResolveWorkerFailure(
            "shard-a", TimeSpan.FromSeconds(10), timedOut: false, exitCode: 0, null, timeoutError));

        // Process timeout or nonzero exit failure takes precedence over capture errors.
        var processTimeout = BoundedProcessRunner.ResolveWorkerFailure(
            "shard-a", TimeSpan.FromSeconds(10), timedOut: true, exitCode: -1, faultError, timeoutError);
        Assert.IsType<TimeoutException>(processTimeout);
        Assert.Contains("exceeded its", processTimeout!.Message, StringComparison.Ordinal);

        var nonzeroExit = BoundedProcessRunner.ResolveWorkerFailure(
            "shard-a", TimeSpan.FromSeconds(10), timedOut: false, exitCode: 7, faultError, timeoutError);
        Assert.IsType<InvalidOperationException>(nonzeroExit);
        Assert.Contains("exited with code 7", nonzeroExit!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HarnessRuntime_preserves_explicit_parent_context_for_child_shards()
    {
        var records = new List<string>();
        HarnessRuntime.Run("compiled-profile-refresh-shard-profile-core", () =>
        {
            HarnessRuntime.Run("compiled-copy", () => true);
            return 0;
        }, new("candidate", "run", "attempt"), records.Add,
            parentContext: "compiled-profile-refresh", parentPhase: "compiled-profile-refresh");

        Assert.Equal(4, records.Count);
        using var shardEnd = JsonDocument.Parse(records[3]["DIAGNOSTIC: harness-runtime ".Length..]);
        Assert.Equal("compiled-profile-refresh", shardEnd.RootElement.GetProperty("context").GetString());
        Assert.Equal("compiled-profile-refresh", shardEnd.RootElement.GetProperty("parent").GetString());
        Assert.Equal("compiled-profile-refresh-shard-profile-core", shardEnd.RootElement.GetProperty("phase").GetString());
        using var childEnd = JsonDocument.Parse(records[2]["DIAGNOSTIC: harness-runtime ".Length..]);
        Assert.Equal("compiled-profile-refresh", childEnd.RootElement.GetProperty("context").GetString());
        Assert.Equal("compiled-profile-refresh-shard-profile-core", childEnd.RootElement.GetProperty("parent").GetString());
    }

    private static ProcessStartInfo AdmissionFixtureStart(string mode, string runtimeConfig, params string[] extraArgs)
    {
        var start = new ProcessStartInfo("dotnet");
        foreach (var argument in new[] { "exec", "--runtimeconfig", runtimeConfig,
            typeof(DeferredUninstall).Assembly.Location, "admission", mode, runtimeConfig }.Concat(extraArgs))
            start.ArgumentList.Add(argument);
        return start;
    }

    private static ProcessStartInfo Cmd(string command)
    {
        var start = new ProcessStartInfo("cmd.exe");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add(command);
        return start;
    }

    private static ProcessStartInfo DeferredUninstallStart(string root, string installation,
        string startedName, string releaseName, string childPid)
    {
        var runtimeConfig = Path.ChangeExtension(typeof(BoundedProcessRunnerTests).Assembly.Location, ".runtimeconfig.json");
        var start = new ProcessStartInfo("cmd.exe") { WorkingDirectory = root };
        foreach (var argument in new[]
        {
            "/c", "dotnet", "exec", "--runtimeconfig", runtimeConfig,
            typeof(DeferredUninstall).Assembly.Location, "child",
            runtimeConfig, installation, startedName, releaseName, childPid
        })
            start.ArgumentList.Add(argument);
        return start;
    }
}
