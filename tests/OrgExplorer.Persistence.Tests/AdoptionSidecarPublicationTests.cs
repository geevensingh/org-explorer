using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OrgExplorer.Desktop.Smoke;
using OrgExplorer.Storage.ProcessFixture;
using Xunit;

namespace OrgExplorer.Persistence.Tests;

public sealed class AdoptionSidecarPublicationTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
        ".test-workspaces", "adoption-publication-" + Guid.NewGuid().ToString("N")));
    private static readonly byte[] Complete = Encoding.UTF8.GetBytes(
        """{"diagnosticsComplete":true,"report":{"recordedEvidenceComplete":true}}""");

    public AdoptionSidecarPublicationTests() => Directory.CreateDirectory(root);

    [Fact]
    public void Readable_complete_bytes_followed_by_real_durable_flush_failure_cannot_publish_or_replace_the_original_failure()
    {
        var path = Path.Combine(root, "component-costs-after-held-driver.json");
        var originalPath = Path.Combine(root, "original-held-observation.json");
        var originalBytes = Encoding.UTF8.GetBytes("""{"outcome":"Failed","error":"Original held failure"}""");
        File.WriteAllBytes(originalPath, originalBytes);
        using var costs = new AdoptionCosts();
        costs.Dispose();
        var binding = new AdoptionCostBinding(new('a', 40), new('a', 40), "123", "1", Environment.ProcessId);
        var original = new IOException("Original functional failure");
        string? staged = null;
        byte[]? readableBytes = null;
        Assert.Same(original, Assert.Throws<IOException>((Action)(() =>
        {
            try { throw original; }
            finally
            {
                costs.TryReport(binding, _ => AdoptionCosts.PublishComponentSidecar(path, Complete, stream =>
                {
                    stream.Flush();
                    staged = stream.Name;
                    readableBytes = ReadVisibleBytes(staged);
                    using var readable = JsonDocument.Parse(readableBytes);
                    Assert.True(readable.RootElement.GetProperty("diagnosticsComplete").GetBoolean());
                    Assert.True(readable.RootElement.GetProperty("report").GetProperty("recordedEvidenceComplete").GetBoolean());
                    stream.Dispose();
                }));
            }
        })));
        Assert.NotNull(staged);
        Assert.Equal(root, Path.GetDirectoryName(staged));
        Assert.EndsWith(".stage", staged);
        Assert.Equal(Complete, readableBytes);
        Assert.Equal(Complete, ReadVisibleBytes(staged));
        Assert.False(File.Exists(path));
        Assert.Equal(new[] { originalPath }, Directory.GetFiles(root, "*.json"));
        Assert.Equal(originalBytes, File.ReadAllBytes(originalPath));
        var report = costs.Report(binding);
        Assert.Equal(1, report.ReportFailures);
        Assert.Equal(new ObjectDisposedException("stream").HResult, report.LastReportHResult);
        Assert.False(report.RecordedEvidenceComplete);
    }

    private static byte[] ReadVisibleBytes(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        input.CopyTo(bytes);
        return bytes.ToArray();
    }

    [Fact]
    public void Distinct_boundary_reports_publish_exact_bytes_and_no_overwrite_rename_preserves_existing_evidence()
    {
        var first = Path.Combine(root, "component-costs-after-held-driver.json");
        var second = Path.Combine(root, "component-costs-after-existing-completion-read.json");
        var later = Encoding.UTF8.GetBytes("{\"boundary\":\"later \\u03a9\",\"diagnosticsComplete\":true}");
        AdoptionCosts.PublishComponentSidecar(first, Complete);
        AdoptionCosts.PublishComponentSidecar(second, later);
        Assert.Equal(Complete, File.ReadAllBytes(first));
        Assert.Equal(later, File.ReadAllBytes(second));
        Assert.Empty(Directory.GetFiles(root, "*.stage"));
        Assert.Throws<IOException>(() => AdoptionCosts.PublishComponentSidecar(first, later));
        Assert.Equal(Complete, File.ReadAllBytes(first));
        Assert.Equal(later, File.ReadAllBytes(second));
        var staged = Assert.Single(Directory.GetFiles(root, "*.stage"));
        Assert.Equal(later, File.ReadAllBytes(staged));
        Assert.Equal(2, Directory.GetFiles(root, "*.json").Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owned_process_cannot_publish_readable_bytes_before_its_actual_durable_flush_and_close(bool releaseNormally)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The owned publication control uses Windows events.");
        var path = Path.Combine(root, "component-costs-after-held-driver.json");
        var token = @"Local\OrgExplorer-adoption-publication-" + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, token);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, token + "-release");
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "exec", "--runtimeconfig",
            Path.ChangeExtension(typeof(AdoptionSidecarPublicationTests).Assembly.Location, ".runtimeconfig.json"),
            typeof(StorageCrash).Assembly.Location, "adoption-sidecar", path, token, token + "-release" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The owned publication process did not start.");
        var output = process.StandardOutput.ReadLineAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            Assert.True(ready.WaitOne(TimeSpan.FromSeconds(10)), "The owned writer never reached its real pre-durable-flush boundary.");
            var staged = await output.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(staged);
            Assert.Equal(root, Path.GetDirectoryName(staged));
            Assert.EndsWith(".stage", staged);
            Assert.Equal(Complete, ReadVisibleBytes(staged));
            Assert.False(process.HasExited);
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(root, "*.json"));
            if (releaseNormally) release.Set();
            else process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (releaseNormally)
            {
                Assert.Equal(0, process.ExitCode);
                Assert.Equal(Complete, File.ReadAllBytes(path));
                Assert.False(File.Exists(staged));
            }
            else
            {
                Assert.False(File.Exists(path));
                Assert.Equal(Complete, File.ReadAllBytes(staged));
                Assert.Empty(Directory.GetFiles(root, "*.json"));
            }
            Assert.Equal("", await errors);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
