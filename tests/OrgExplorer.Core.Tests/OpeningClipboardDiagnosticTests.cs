using System.Runtime.InteropServices;
using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class OpeningClipboardDiagnosticTests
{
    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("Write")]
    [InlineData("Flush")]
    [InlineData("Dispose")]
    [InlineData("None")]
    public void Authoritative_JSON_is_published_only_after_real_write_durable_flush_and_close(string fault)
    {
        var directory = Path.Combine(Path.GetTempPath(), "opening-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "fault.json");
        var bytes = System.Text.Encoding.UTF8.GetBytes("""{"complete":false,"diagnosticOnly":true}""");
        try
        {
            if (fault == "None")
            {
                OpeningDiagnosticFile.Publish(path, bytes);
                Assert.Equal(bytes, File.ReadAllBytes(path));
                Assert.Throws<IOException>(() => OpeningDiagnosticFile.Publish(path, [1, 2, 3]));
                Assert.Equal(bytes, File.ReadAllBytes(path));
            }
            else
            {
                Assert.Throws<IOException>(() => OpeningDiagnosticFile.Publish(path, bytes,
                    stage => new RefusingFile(stage, fault)));
                Assert.False(File.Exists(path));
                var stage = Assert.Single(Directory.GetFiles(directory));
                Assert.Contains(".stage-", stage);
                Assert.Equal(bytes, File.ReadAllBytes(stage));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class RefusingFile(string path, string fault)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            if (fault == "Write") { base.Flush(true); throw new IOException("write refused after complete JSON"); }
        }
        public override void Flush(bool flushToDisk)
        {
            base.Flush(flushToDisk);
            if (fault == "Flush") throw new IOException("durable flush refused");
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && fault == "Dispose") throw new IOException("close refused");
        }
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("observed")]
    [InlineData("owner-fault")]
    [InlineData("owner-race")]
    [InlineData("fixture-mismatch")]
    [InlineData("binary-loss")]
    [InlineData("output-fault")]
    public void Unexpected_read_preserves_original_fault_and_collects_once_before_real_finally_release(string mode)
    {
        var original = new ExternalException("Do not retain this private message", unchecked((int)0x80040201));
        var released = false;
        var reads = 0;
        var queries = 0;
        var writes = 0;
        OpeningClipboardDiagnostic.Evidence? saved = null;
        var diagnostic = new OpeningClipboardDiagnostic(10, 20, () =>
        {
            Assert.False(released);
            queries++;
            if (mode == "owner-fault") throw new InvalidOperationException("private owner failure");
            return mode == "owner-race" ? new(99, null, "Unknown", 1400) : new(99, 20, "OwnedFixture", null);
        }, () => new(10, DateTimeOffset.UnixEpoch, false, null),
        () => new(mode == "fixture-mismatch" ? 21 : 20, DateTimeOffset.UnixEpoch, false, null),
        () => mode == "binary-loss" ? new("", "", "") : new("product", "harness", "runtime"), record =>
        {
            Assert.False(released);
            writes++;
            saved = record;
            if (mode == "output-fault") throw new IOException("private output path");
        });
        var actual = Assert.Throws<ExternalException>(() =>
        {
            try
            {
                ClipboardObservation.AwaitText(_ => throw new InvalidOperationException("Predicate must not run"),
                    () => { reads++; throw original; }, condition => condition(), diagnostic);
            }
            finally
            {
                diagnostic.BeforeCleanup();
                released = true;
                diagnostic.AfterCleanup();
            }
        });

        Assert.Same(original, actual);
        Assert.Contains(nameof(Unexpected_read_preserves_original_fault_and_collects_once_before_real_finally_release),
            actual.StackTrace);
        Assert.Equal(1, reads);
        Assert.Equal(1, queries);
        Assert.Equal(1, writes);
        Assert.NotNull(saved);
        Assert.Equal("BeforeCleanup", saved.Boundary);
        Assert.Equal("FaultObserved", saved.Observation);
        Assert.Equal(original.HResult, saved.Fault!.Error!.HResult);
        Assert.Equal(typeof(ExternalException).FullName, saved.Fault.Error.Type);
        Assert.Equal(1, saved.Fault.Ordinal);
        Assert.True(saved.Fault.Start.Ticks <= saved.Fault.End.Ticks);
        Assert.Equal(saved.Fault.Start.Thread, saved.Fault.End.Thread);
        Assert.True(saved.Fault.End.Ticks <= saved.Owner!.Start.Ticks);
        Assert.True(saved.Owner.End.Ticks <= saved.Harness!.Start.Ticks);
        Assert.True(saved.Harness.End.Ticks <= saved.Fixture!.Start.Ticks);
        Assert.Equal(mode is "observed" or "output-fault", saved.RequiredFieldsAvailable);
        Assert.Equal(mode == "output-fault", diagnostic.OutputFailure is not null);
        Assert.False(saved.Complete);
        Assert.Contains("Unavailable/translated", saved.RawNativeError);
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(saved));
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData("unreached")]
    [InlineData("lost-boundary")]
    [InlineData("nested")]
    public void Missing_boundary_absent_target_and_nested_reads_stay_explicitly_incomplete(string mode)
    {
        var queries = 0;
        OpeningClipboardDiagnostic.Evidence? saved = null;
        var diagnostic = new OpeningClipboardDiagnostic(10, 20,
            () => { queries++; return new(1, 10, "OwnedHarness", null); },
            () => new(10, DateTimeOffset.UnixEpoch, false, null),
            () => new(20, DateTimeOffset.UnixEpoch, false, null),
            () => new("product", "harness", "runtime"), record => saved = record);
        if (mode != "unreached")
            Assert.Throws<InvalidOperationException>(() => diagnostic.ReadText(() =>
            {
                if (mode == "nested") diagnostic.ReadText(() => "never serialized");
                throw new InvalidOperationException("target");
            }));
        if (mode != "lost-boundary") diagnostic.BeforeCleanup();
        diagnostic.AfterCleanup();
        Assert.NotNull(saved);
        Assert.False(saved.RequiredFieldsAvailable);
        Assert.False(saved.Complete);
        Assert.Equal(mode == "nested" ? 1 : 0, queries);
        if (mode == "nested") Assert.True(saved.LostOrRacy);
        else Assert.Equal(mode == "unreached" ? "TargetReadNotReached" : "LostPreCleanupBoundary", saved.Observation);
    }

    [Theory]
    [Trait("Category", "Runner")]
    [InlineData(false)]
    [InlineData(true)]
    public void Diagnostic_observes_each_original_read_without_changing_busy_matching_or_accepted_payload(bool outputFault)
    {
        var calls = 0;
        var predicates = 0;
        var queries = 0;
        OpeningClipboardDiagnostic.Evidence? saved = null;
        var diagnostic = new OpeningClipboardDiagnostic(10, 20,
            () => { queries++; throw new InvalidOperationException("No successful-path owner query"); },
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            () => new("product", "harness", "runtime"), record =>
            {
                saved = record;
                if (outputFault) throw new IOException("diagnostic output failure after accepted read");
            });
        var payload = ClipboardObservation.AwaitText(text =>
        {
            predicates++;
            return text.Contains("Reading");
        }, () => ++calls switch
        {
            1 => throw new COMException("busy", unchecked((int)0x800401D0)),
            2 => "pending",
            3 => "Reading private payload",
            _ => throw new InvalidOperationException("A latched read must not be repeated")
        }, condition =>
        {
            Assert.False(condition());
            Assert.False(condition());
            Assert.True(condition());
            Assert.True(condition());
        }, diagnostic);
        diagnostic.Accepted();
        diagnostic.BeforeCleanup();
        Assert.Null(saved);
        Assert.Equal(0, queries);
        diagnostic.AfterCleanup();

        Assert.Equal("Reading private payload", payload);
        Assert.Equal(3, calls);
        Assert.Equal(2, predicates);
        Assert.NotNull(saved);
        Assert.Equal("NoFaultObserved", saved.Observation);
        Assert.Equal("AfterCleanup", saved.Boundary);
        Assert.Equal(3, saved.ReadsStarted);
        Assert.Equal(3, saved.ReadsCompleted);
        Assert.Equal(1, saved.Busy);
        Assert.Null(saved.Fault);
        Assert.Null(saved.Owner);
        Assert.Equal(outputFault, diagnostic.OutputFailure is not null);
        Assert.DoesNotContain("private payload", System.Text.Json.JsonSerializer.Serialize(saved));
        Assert.False(saved.Complete);
        Assert.True(saved.DiagnosticOnly);
    }
}
