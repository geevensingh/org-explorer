using System.Diagnostics;
using OrgExplorer.Desktop.Smoke;

namespace OrgExplorer.Installer.ProcessFixture;

public static class DeferredUninstall
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 3;
        if (args.Length >= 2 && args[0] == "admission")
            return RunAdmissionFixture(args);
        var installation = Path.GetFullPath(args[2]);
        if (!installation.Contains(Path.DirectorySeparatorChar + ".test-workspaces" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.GetFileName(installation) != "Application")
            return 3;
        if (args[0] == "parent")
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "exec", "--runtimeconfig", args[1], typeof(DeferredUninstall).Assembly.Location, "child" }.Concat(args.Skip(1)))
                start.ArgumentList.Add(argument);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Cleanup fixture did not start.");
            return 0;
        }
        File.WriteAllText(args[5], Environment.ProcessId.ToString());
        File.Delete(Path.Combine(installation, "current", "app.txt"));
        using var started = EventWaitHandle.OpenExisting(args[3]);
        using var release = EventWaitHandle.OpenExisting(args[4]);
        started.Set();
        if (!release.WaitOne(TimeSpan.FromSeconds(10))) return 2;
        Directory.Delete(installation, true);
        return 0;
    }

    private static int RunAdmissionFixture(string[] args)
    {
        if (args[1] == "descendant-check")
        {
            var inherited = Environment.GetEnvironmentVariable(BoundedProcessRunner.AdmissionGateVariable);
            Console.WriteLine("DESCENDANT-GATE=" + (inherited is null ? "cleared" : "present"));
            return inherited is null ? 0 : 14;
        }
        var before = Environment.GetEnvironmentVariable(BoundedProcessRunner.AdmissionGateVariable);
        if (string.IsNullOrEmpty(before)) return 11;
        BoundedProcessRunner.WaitForAdmissionGateIfPresent(TimeSpan.FromSeconds(10));
        var after = Environment.GetEnvironmentVariable(BoundedProcessRunner.AdmissionGateVariable);
        if (after is not null) return 12;
        Console.WriteLine("ADMISSION-OK gateBefore=present;gateAfter=cleared");
        if (args[1] == "spawn-descendant")
        {
            var runtimeConfig = args[2];
            var start = new ProcessStartInfo("dotnet")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "exec", "--runtimeconfig", runtimeConfig,
                typeof(DeferredUninstall).Assembly.Location, "admission", "descendant-check" })
                start.ArgumentList.Add(argument);
            using var descendant = Process.Start(start) ?? throw new InvalidOperationException("Descendant fixture did not start.");
            var output = descendant.StandardOutput.ReadToEnd();
            if (!descendant.WaitForExit(10000) || descendant.ExitCode != 0) return 13;
            Console.Write(output);
        }
        else if (args[1] == "spawn-held-descendant")
        {
            var runtimeConfig = args[2];
            var installation = args[3];
            var startedName = args[4];
            var releaseName = args[5];
            var childPid = args[6];
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "exec", "--runtimeconfig", runtimeConfig,
                typeof(DeferredUninstall).Assembly.Location, "child",
                runtimeConfig, installation, startedName, releaseName, childPid })
                start.ArgumentList.Add(argument);
            using var descendant = Process.Start(start) ?? throw new InvalidOperationException("Held descendant did not start.");
            descendant.WaitForExit();
            return descendant.ExitCode;
        }
        return 0;
    }
}
