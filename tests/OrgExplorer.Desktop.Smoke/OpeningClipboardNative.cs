using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;

namespace OrgExplorer.Desktop.Smoke;

internal static class OpeningClipboardNative
{
    internal sealed record Binding(string Revision, string Baseline, string RunId, string RunAttempt,
        string WorkflowRef, string WorkflowSha, string SourceRoot, string ProductTree, string HarnessTree,
        string RunnerBlob);
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static OpeningClipboardDiagnostic.Failure? LastOutputFailure { get; private set; }

    internal static OpeningClipboardDiagnostic? Create(string executable, Process fixture)
    {
        var bindingText = Environment.GetEnvironmentVariable("ORG_EXPLORER_OPENING_CLIPBOARD_BINDING");
        if (bindingText is null) return null;
        try
        {
            var binding = JsonSerializer.Deserialize<Binding>(bindingText, Json)
                ?? throw new InvalidDataException("Missing diagnostic binding.");
            var root = Path.GetFullPath(Environment.CurrentDirectory);
            var results = Path.Combine(root, ".ci-results", "desktop-workspace");
            if (new[] { binding.Revision, binding.WorkflowSha, binding.ProductTree, binding.HarnessTree, binding.RunnerBlob }
                    .Any(value => value is null || value.Length != 40 || value.Any(character => !Uri.IsHexDigit(character))) ||
                string.IsNullOrEmpty(binding.RunId) ||
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/geevensingh-opening-clipboard-diagnostic" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "geevensingh/org-explorer" ||
                binding.Revision != Environment.GetEnvironmentVariable("GITHUB_SHA") ||
                binding.WorkflowRef != Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_REF") ||
                binding.WorkflowSha != Environment.GetEnvironmentVariable("GITHUB_WORKFLOW_SHA") ||
                binding.RunId != Environment.GetEnvironmentVariable("GITHUB_RUN_ID") ||
                binding.RunAttempt != "1" || binding.RunAttempt != Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") ||
                binding.Baseline != "f5e11b44232ba985fc2f30423741d6d3582114e2" ||
                binding.SourceRoot != root || Environment.GetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY") != results)
                throw new InvalidDataException("Unbound opening diagnostic.");
            return new(Environment.ProcessId, fixture.Id, () => Owner(Environment.ProcessId, fixture.Id),
                () => { using var harness = Process.GetCurrentProcess(); return Liveness(harness); },
                () => Liveness(fixture),
                () => new(Hash(executable), Hash(typeof(OpeningClipboardNative).Assembly.Location),
                    $"{RuntimeInformation.FrameworkDescription}; CLR={Environment.Version}; " +
                    $"WPF={typeof(Clipboard).Assembly.GetName().Version}; WPF-SHA256={Hash(typeof(Clipboard).Assembly.Location)}; " +
                    $"{RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}"),
                evidence => OpeningDiagnosticFile.Publish(Path.Combine(results, "opening-clipboard-read.json"),
                    JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, binding, fixtureCase = "opening-native/read", evidence }, Json)));
        }
        catch (Exception error)
        {
            Report(error.GetType().FullName!, error.HResult);
            return null;
        }
    }

    internal static void ReportOutputFailure(OpeningClipboardDiagnostic? diagnostic)
    {
        if (diagnostic?.OutputFailure is { } failure) Report(failure.Type, failure.HResult);
    }

    private static void Report(string type, int hResult)
    {
        LastOutputFailure = new(type, hResult);
        try { Console.Error.WriteLine($"DIAGNOSTIC: opening-clipboard-output-failure incomplete=true type={type} hResult={hResult}"); }
        catch (Exception error) { LastOutputFailure = new(error.GetType().FullName!, error.HResult); }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static OpeningClipboardDiagnostic.Life Liveness(Process process)
    {
        var pid = process.Id;
        var created = new DateTimeOffset(process.StartTime.ToUniversalTime());
        var exited = process.HasExited;
        return new(pid, created, exited, exited ? process.ExitCode : null);
    }

    private static OpeningClipboardDiagnostic.OwnerState Owner(int harnessPid, int fixturePid)
    {
        var hwnd = GetClipboardOwner();
        if (hwnd == IntPtr.Zero) return new(0, null, "UnknownNullOwner", null);
        var thread = GetWindowThreadProcessId(hwnd, out var pid);
        if (thread == 0 || pid == 0)
            return new(hwnd.ToInt64(), null, "UnknownRacyOwner", Marshal.GetLastPInvokeError());
        return new(hwnd.ToInt64(), checked((int)pid),
            pid == harnessPid ? "OwnedHarness" : pid == fixturePid ? "OwnedFixture" : "Other", null);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
