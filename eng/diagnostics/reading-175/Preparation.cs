using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reading175;

internal static class Preparation
{
    internal const string Baseline = "ce4c17c1926e6b2218e4be92a035bbbab71091a3";

    internal static void Apply(string root, string tools)
    {
        var runnerPath = Path.Combine(root, "eng", "Run-CiLane.ps1");
        var runner = File.ReadAllText(runnerPath);
        var binding = """
                $executionRevision = git rev-parse HEAD
                if ($LASTEXITCODE -ne 0 -or ($env:GITHUB_SHA -and $executionRevision -cne $env:GITHUB_SHA)) {
                    throw 'Desktop execution does not match the dispatched candidate.'
                }
            """.Replace("\r\n", "\n");
        var normalizedRunner = runner.Replace("\r\n", "\n");
        if (!normalizedRunner.Contains(binding, StringComparison.Ordinal))
            throw new InvalidDataException("Unrecognized immutable runner binding.");
        var commandStart = normalizedRunner.IndexOf("function Invoke-BudgetedDotnet", StringComparison.Ordinal);
        if (commandStart < 0) throw new InvalidDataException("Missing original watchdog function.");
        var commandEnd = normalizedRunner.IndexOf("\ntry {", commandStart, StringComparison.Ordinal);
        if (commandEnd < 0) throw new InvalidDataException("Missing original watchdog function.");
        var watchdog = normalizedRunner[commandStart..commandEnd];
        var sourceFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        if (sourceFiles.Length > 5000) throw new InvalidDataException("Source manifest bound exceeded.");
        var original = sourceFiles.Order(StringComparer.Ordinal).Select(path => new
        {
            path = Path.GetRelativePath(root, path), sha256 = Hash(path)
        }).ToArray();
        var edits = new Dictionary<string, string>();
        var sites = new List<Overlay.Site>();
        var unobserved = new List<string>();
        var nativeRoot = Path.Combine(root, "tests", "OrgExplorer.Desktop.Smoke");
        foreach (var path in Directory.GetFiles(nativeRoot, "*.cs").Order(StringComparer.Ordinal))
        {
            var source = File.ReadAllText(path);
            if (!CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Any(c => c.Identifier.ValueText == "Program"))
                continue;
            // Compiled-only probes are not selected by the original complete reading command.
            if (Path.GetFileName(path).StartsWith("Compiled", StringComparison.Ordinal))
            {
                unobserved.Add(Path.GetRelativePath(root, path) + ":compiled-only file");
                continue;
            }
            var overlay = new Overlay(Path.GetRelativePath(root, path), sites.Count + 1);
            var rewritten = overlay.Apply(source);
            edits.Add(path, rewritten);
            sites.AddRange(overlay.Sites);
            unobserved.AddRange(overlay.Unobserved);
        }
        if (sites.Count is < 1 or > 20000) throw new InvalidDataException("Source site bound exceeded.");
        var project = Path.Combine(nativeRoot, "OrgExplorer.Desktop.Smoke.csproj");
        var projectText = File.ReadAllText(project);
        if (!projectText.Contains("<UseWPF>true</UseWPF>")) throw new InvalidDataException("Missing original native harness project.");
        edits.Add(project, projectText.Replace("<UseWPF>true</UseWPF>",
            "<UseWPF>true</UseWPF>\n    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>"));
        var diagnosticRunner = normalizedRunner.Replace(binding, """
                # Diagnostic workflow identity is real; product/source identity is separately bound.
                $executionRevision = $env:GITHUB_SHA
                if (!$executionRevision) { throw 'Diagnostic dispatch identity is unavailable.' }
            """, StringComparison.Ordinal);
        if (!diagnosticRunner.Contains(watchdog.Replace("\r\n", "\n"), StringComparison.Ordinal))
            throw new InvalidDataException("The original watchdog was changed.");
        edits.Add(runnerPath, diagnosticRunner);
        foreach (var (path, text) in edits) File.WriteAllText(path, text, new UTF8Encoding(false));
        foreach (var name in new[] { "PrimitiveCollector.cs", "ReadingProbe.cs" })
            File.Copy(Path.Combine(tools, name), Path.Combine(nativeRoot, "Reading175." + name), false);
        var changed = edits.Keys.Concat(new[] {
            Path.Combine(nativeRoot, "Reading175.PrimitiveCollector.cs"), Path.Combine(nativeRoot, "Reading175.ReadingProbe.cs")
        }).Order(StringComparer.Ordinal).Select(path => new { path = Path.GetRelativePath(root, path), sha256 = Hash(path) }).ToArray();
        using var manifest = new FileStream(Path.Combine(root, "reading175-overlay.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(manifest, new
        {
            schema = 1, observedSourceRevision = Baseline, originalFiles = original, changedFiles = changed,
            sites, unobserved, watchdogSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(watchdog))),
            policy = "Original high-resolution/reading selection, full fixtures/matrices, 900 seconds including setup, original kill. Nonaccepting diagnostic only.",
            sourcePreservation = "Original C# token stream is recovered exactly when wrappers are removed. Product/src bytes remain unchanged. This is not bitwise assembly or environment equivalence.",
            requestCoverage = "Existing explicitly named managed request and Current/Cached property getter boundaries only. Native APIs/RPCs, standalone Current/Cached property patterns, ref/out and nullable-flow exclusions are not comprehensively observed. First false records identify the unchanged whole Await predicate, not a guessed subguard.",
            probeCost = "Producer recording ticks/calls/max include record publication and scope creation, not delegate creation/JIT/GC, scheduler, mapping, or total causal perturbation. All actual wall time stays charged."
        });
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Source file bound exceeded.");
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
