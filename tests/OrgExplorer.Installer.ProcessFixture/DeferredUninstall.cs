using System.Diagnostics;

namespace OrgExplorer.Installer.ProcessFixture;

public static class DeferredUninstall
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 3;
        if (args.Length >= 2 && args[0] == "stream-flood")
            return RunStreamFloodFixture(args);
        if (args.Length == 4 && args[0] == "stream-partial-stall")
            return RunStreamPartialStallFixture(args);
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

    private static int RunStreamFloodFixture(string[] args)
    {
        if (!int.TryParse(args[1], out var totalChars) || totalChars <= 0) return 15;
        static void Flood(TextWriter writer, string prefix, char fill, int total)
        {
            var chunkSize = 8192;
            var remaining = total;
            var first = true;
            while (remaining > 0)
            {
                var length = Math.Min(chunkSize, remaining);
                var text = first && length >= prefix.Length
                    ? prefix + new string(fill, length - prefix.Length)
                    : new string(fill, length);
                first = false;
                writer.Write(text);
                writer.Flush();
                remaining -= length;
            }
        }

        // Write concurrently to both stdout and stderr without newlines so both pipes exceed OS capacity
        // and require fixed-size concurrent draining past truncation to avoid deadlock.
        var stdoutTask = Task.Run(() => Flood(Console.Out, "OUT:", 'o', totalChars));
        var stderrTask = Task.Run(() => Flood(Console.Error, "ERR:", 'e', totalChars));
        Task.WaitAll(stdoutTask, stderrTask);
        return 0;
    }

    private static int RunStreamPartialStallFixture(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 3;
        using var flushed = EventWaitHandle.OpenExisting(args[1]);
        using var release = EventWaitHandle.OpenExisting(args[2]);
        Console.Error.Write(args[3]);
        Console.Error.Flush();
        flushed.Set();
        return release.WaitOne(TimeSpan.FromSeconds(15)) ? 0 : 16;
    }
}
