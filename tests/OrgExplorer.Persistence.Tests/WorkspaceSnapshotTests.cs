using Microsoft.Extensions.Time.Testing;
using OrgExplorer.Workflow;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using OrgExplorer.Desktop.Smoke;
using OrgExplorer.TestFixtures;
using System.Diagnostics;
using Xunit;

namespace OrgExplorer.Persistence.Tests;

public sealed class WorkspaceSnapshotTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".test-workspaces",
        "snapshots-" + Guid.NewGuid().ToString("N")));
    private string Local(string name) => Path.Combine(root, name);
    private const string Initial = """
        {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000001",
         "observedAt":"2026-11-01T17:00:00Z","producer":"Snapshot acceptance","people":[
         {"email":"report@example.com","displayName":"Report","managerEmail":"manager@example.com"},
         {"email":"manager@example.com","displayName":"Manager","managerEmail":null}]}
        """;

    [Fact]
    public void Saved_Favorites_arrangement_publishes_adopts_and_reopens_without_sorting_or_navigation()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        Assert.Empty(second.FavoritePeople);
        Assert.Equal(first.Synchronization.LocalRevision, second.Synchronization.LocalRevision);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.ReorderFavorite("report@example.com", "manager@example.com"), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Exact private writing")!;
        Assert.True(first.BeginProfileEdit("manager@example.com"), first.Status);
        Assert.True(first.StageProfileTeamName("Private platform"), first.Status);
        Assert.True(first.SaveProfileEdit(), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        Assert.True(second.SyncNow(), second.Status);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal(first.Synchronization.LocalRevision, second.Synchronization.LocalRevision);
        Assert.Equal(["manager@example.com", "report@example.com"], second.People.Select(person => person.Email));
        Assert.Equal("Exact private writing", second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal("Private platform", second.GetRelationships("manager@example.com")!.Person.TeamName);
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        var navigation = second.PeopleNavigation;
        Assert.True(first.ReorderFavorite("report@example.com", null), first.Status);
        var revision = first.Synchronization.LocalRevision;
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        Assert.True(second.SyncNow(), second.Status);
        Assert.Equal(["manager@example.com", "report@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal(navigation, second.PeopleNavigation);
        Assert.Equal(revision, second.Synchronization.LocalRevision);
        Assert.True(second.SyncNow(), second.Status);
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(revision, reopened.Synchronization.LocalRevision);
        Assert.Equal(["manager@example.com", "report@example.com"], reopened.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Exact private writing", reopened.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.True(reopened.EditFavorite("manager@example.com", false), reopened.Status);
        Assert.True(reopened.EditFavorite("manager@example.com", true), reopened.Status);
        Assert.Equal(["report@example.com", "manager@example.com"], reopened.FavoritePeople.Select(person => person.Email));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_Favorites_initialize_once_in_the_adoption_transaction_without_rewriting_immutable_delivery(bool empty)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var additions = first.PreviewImport("""
            {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000014",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"z-tie@example.com","displayName":"Directory Z","preferredName":"Alpha","managerEmail":null},
             {"email":"a-tie@example.com","displayName":"Alpha","managerEmail":null}]}
            """);
        Assert.True(first.ApplyImport(additions.Id), first.Status);
        if (!empty)
            foreach (var email in new[] { "manager@example.com", "report@example.com", "z-tie@example.com", "a-tie@example.com" })
                Assert.True(first.EditFavorite(email, true), first.Status);
        Assert.True(first.EditPersonText("report@example.com", PersonTextField.DirectoryName, null), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Legacy private Markdown")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        var artifact = Assert.Single(Directory.GetFiles(Local("incoming"), "*.oesnapshot"));
        RewriteSnapshot(artifact, data =>
        {
            data.Remove("favoriteOrder");
            var rows = data["people"]!.AsArray();
            var z = rows.Single(row => row!["key"]!.GetValue<string>() == "z-tie@example.com")!;
            rows.Remove(z);
            rows.Insert(0, z);
        });
        var envelope = JsonNode.Parse(File.ReadAllBytes(artifact))!.AsObject();
        envelope["version"] = 1;
        File.WriteAllText(artifact, envelope.ToJsonString());
        var legacyBytes = File.ReadAllBytes(artifact);
        var legacyRevision = first.Synchronization.LocalRevision;
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        var expected = empty ? Array.Empty<string>() :
            ["z-tie@example.com", "a-tie@example.com", "manager@example.com", "report@example.com"];
        Assert.Equal(expected, second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Legacy private Markdown", second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(first.Synchronization.WorkspaceId, second.Synchronization.WorkspaceId);
        Assert.NotEqual(legacyRevision, second.Synchronization.LocalRevision);
        Assert.Equal(legacyBytes, File.ReadAllBytes(artifact));
        var initialized = second.Synchronization.LocalRevision;
        Assert.True(second.SyncNow(), second.Status);
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(initialized, reopened.Synchronization.LocalRevision);
        Assert.Equal(expected, reopened.FavoritePeople.Select(person => person.Email));
        Assert.True(reopened.EditFavorite("report@example.com", true), reopened.Status);
        Assert.True(reopened.EditFavorite("manager@example.com", true), reopened.Status);
        Assert.True(reopened.ReorderFavorite("manager@example.com", null), reopened.Status);
        Assert.True(reopened.SyncNow(), reopened.Status);
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal(empty ? ["report@example.com", "manager@example.com"] :
            ["z-tie@example.com", "a-tie@example.com", "report@example.com", "manager@example.com"],
            receiver.FavoritePeople.Select(person => person.Email));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Existing_local_Favorites_gain_a_single_ordered_continuation_without_replacing_a_published_legacy_revision(
        bool published, bool unresolvedReceipt)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Pre-transport private writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        byte[]? legacyBytes = null;
        string? legacyArtifact = null;
        if (published)
        {
            Assert.True(first.SyncNow(), first.Status);
            legacyArtifact = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
            RewriteSnapshot(legacyArtifact, data => data.Remove("favoriteOrder"));
            var envelope = JsonNode.Parse(File.ReadAllBytes(legacyArtifact))!.AsObject();
            envelope["version"] = 1;
            File.WriteAllText(legacyArtifact, envelope.ToJsonString());
            legacyBytes = File.ReadAllBytes(legacyArtifact);
        }
        var original = first.Synchronization.LocalRevision;
        var timeline = first.GetProfileTimeline("report@example.com")!;
        first.Dispose();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Local("first"), "workspace.sqlite"), Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE synchronization RENAME TO old_sync;
                CREATE TABLE synchronization (
                    singleton INTEGER PRIMARY KEY CHECK(singleton=1), folder TEXT,
                    published_revision TEXT, joining INTEGER NOT NULL DEFAULT 0, divergence TEXT
                );
                INSERT INTO synchronization SELECT singleton,folder,published_revision,joining,divergence FROM old_sync;
                DROP TABLE old_sync;
                """;
            command.ExecuteNonQuery();
            if (published)
            {
                command.CommandText = "UPDATE snapshot_inventory SET hash=$hash;";
                command.Parameters.AddWithValue("$hash", JsonNode.Parse(legacyBytes!)!["sha256"]!.GetValue<string>());
                command.ExecuteNonQuery();
            }
        }
        var receipt = Path.Combine(Local("first"), $"local-write-{Guid.NewGuid():N}.json");
        if (unresolvedReceipt) File.WriteAllText(receipt, "Unresolved original transaction");
        using var upgraded = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(upgraded.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), upgraded.Status);
        if (unresolvedReceipt)
        {
            Assert.Equal(original, upgraded.Synchronization.LocalRevision);
            Assert.Equal(["report@example.com", "manager@example.com"], upgraded.FavoritePeople.Select(person => person.Email));
            Assert.Equal("Pre-transport private writing", upgraded.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
            Assert.True(upgraded.LocalSave.HasUnresolvedOutcome);
            Assert.False(upgraded.ReorderFavorite("manager@example.com", "report@example.com"));
            Assert.Equal("Unresolved original transaction", File.ReadAllText(receipt));
            File.Delete(receipt);
            Assert.True(upgraded.ReconcileLocalSaves(), upgraded.Status);
            Assert.True(upgraded.RefreshWorkspace(), upgraded.Status);
        }
        var current = upgraded.Synchronization.LocalRevision;
        Assert.NotEqual(original, current);
        Assert.Equal(["report@example.com", "manager@example.com"], upgraded.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Pre-transport private writing", upgraded.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(JsonSerializer.Serialize(timeline), JsonSerializer.Serialize(upgraded.GetProfileTimeline("report@example.com")));
        Assert.True(upgraded.SyncNow(), upgraded.Status);
        if (published) Assert.Equal(legacyBytes, File.ReadAllBytes(legacyArtifact!));
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(current, reopened.Synchronization.LocalRevision);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal(current, receiver.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], receiver.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Pre-transport private writing", receiver.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pristine_legacy_local_Workspace_can_still_join_an_ordered_complete_snapshot(bool initializedOrder)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Pristine Join adopts complete writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        var artifact = Assert.Single(Directory.GetFiles(Local("incoming"), "*.oesnapshot"));
        var original = File.ReadAllBytes(artifact);
        Guid? seedRevision;
        if (initializedOrder)
        {
            using (var seed = Create("second")) seedRevision = seed.Synchronization.LocalRevision;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(Local("second"), "workspace.sqlite"), Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE synchronization SET snapshot_format=1;";
            command.ExecuteNonQuery();
        }
        else
        {
            System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "workspace-sqlite-v3-pristine-87c6ade.zip"), Local("second"));
            seedRevision = Guid.Parse("1f32abe5-7cc4-4d72-8722-b3edf1c564a3");
        }
        using var second = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), second.Status);
        Assert.Empty(second.People);
        Assert.Empty(second.FavoritePeople);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.Equal(seedRevision, second.Synchronization.LocalRevision);
        using (var reopenedSeed = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked()))
        {
            Assert.True(reopenedSeed.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopenedSeed.Status);
            Assert.Equal(seedRevision, reopenedSeed.Synchronization.LocalRevision);
            Assert.Empty(reopenedSeed.FavoritePeople);
        }
        Assert.True(second.SyncNow(), second.Status);
        Assert.Equal(first.Synchronization.WorkspaceId, second.Synchronization.WorkspaceId);
        Assert.Equal(first.Synchronization.LocalRevision, second.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Pristine Join adopts complete writing",
            second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(original, File.ReadAllBytes(artifact));
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(first.Synchronization.LocalRevision, reopened.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], reopened.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Pristine Join adopts complete writing",
            reopened.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reopening_legacy_pending_Join_retains_its_seed_and_can_adopt_ordered_writing(bool initializedOrder)
    {
        using var writer = Create("writer");
        Assert.True(writer.ApplyImport(writer.PreviewImport(Initial).Id), writer.Status);
        Assert.True(writer.EditFavorite("report@example.com", true), writer.Status);
        Assert.True(writer.EditFavorite("manager@example.com", true), writer.Status);
        var note = writer.CreatePersonNote("report@example.com", "Private", "Pending Join preserves complete writing")!;
        var transport = Local("transport");
        Assert.True(writer.ConfigureSynchronizationFolder(transport), writer.Status);
        Assert.True(writer.SyncNow(), writer.Status);
        var bytes = File.ReadAllBytes(Assert.Single(Directory.GetFiles(transport, "*.oesnapshot")));
        Guid? seedRevision;
        if (initializedOrder)
        {
            using (var seed = Create("receiver"))
            {
                seedRevision = seed.Synchronization.LocalRevision;
                Assert.True(seed.ConfigureSynchronizationFolder(transport, true), seed.Status);
            }
            using var connection = new SqliteConnection($"Data Source={Path.Combine(Local("receiver"), "workspace.sqlite")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE synchronization SET snapshot_format=1;";
            command.ExecuteNonQuery();
        }
        else
        {
            System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "workspace-sqlite-v3-pristine-87c6ade.zip"), Local("receiver"));
            seedRevision = Guid.Parse("1f32abe5-7cc4-4d72-8722-b3edf1c564a3");
            using var connection = new SqliteConnection($"Data Source={Path.Combine(Local("receiver"), "workspace.sqlite")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE synchronization (
                    singleton INTEGER PRIMARY KEY CHECK(singleton=1), folder TEXT,
                    published_revision TEXT, joining INTEGER NOT NULL DEFAULT 0, divergence TEXT
                );
                INSERT INTO synchronization(singleton,folder,joining) VALUES(1,$folder,1);
                CREATE TABLE revision_ancestry(sequence INTEGER PRIMARY KEY, revision TEXT NOT NULL UNIQUE);
                INSERT INTO revision_ancestry(revision) SELECT revision FROM workspace;
                CREATE TABLE resolved_revisions(revision TEXT PRIMARY KEY);
                """;
            command.Parameters.AddWithValue("$folder", transport);
            command.ExecuteNonQuery();
        }

        using var receiver = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(receiver.OpenWorkspace(Local("receiver"), WorkspaceOpenMode.ExistingOnly), receiver.Status);
        Assert.Equal(seedRevision, receiver.Synchronization.LocalRevision);
        Assert.Equal(transport, receiver.Synchronization.Folder);
        Assert.True(receiver.ConfigureSynchronizationFolder(transport, true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal(writer.Synchronization.LocalRevision, receiver.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], receiver.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Pending Join preserves complete writing", receiver.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(transport, "*.oesnapshot"))));
    }

    [Fact]
    public void Changed_order_for_an_accepted_immutable_revision_is_refused_without_replacing_local_or_provider_content()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Exact immutable-version writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        var revision = second.Synchronization.LocalRevision;
        var artifact = Assert.Single(Directory.GetFiles(Local("incoming"), "*.oesnapshot"));
        var original = File.ReadAllBytes(artifact);
        RewriteSnapshot(artifact, data => data["favoriteOrder"] = new JsonArray("manager@example.com", "report@example.com"));
        var changed = File.ReadAllBytes(artifact);
        Assert.False(second.SyncNow());
        Assert.NotNull(second.Synchronization.Error);
        Assert.Null(second.LocalSaveError);
        Assert.Equal(revision, second.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Exact immutable-version writing", second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(changed, File.ReadAllBytes(artifact));
        Assert.Null(second.GetWorkspaceVersionReview());
        File.WriteAllBytes(artifact, original);
        Assert.True(second.SyncNow(), second.Status);
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(revision, reopened.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], reopened.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Exact immutable-version writing", reopened.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
    }

    [Fact]
    public void New_publication_reuses_complete_content_validation_for_retention_and_rechecks_later_delivery()
    {
        var observer = new ExitPublicationObserver();
        using var first = Create("first", observer);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Previous complete version"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Assert.Equal(2, Directory.GetFiles(Local("outgoing"), "*.oesnapshot").Length);
        var note = first.CreateTeamNote("manager@example.com", "Exact owner note", "Newest complete writing")!;
        var latest = first.Synchronization.LocalRevision;
        observer.ValidationWrites = 0;
        Assert.True(first.SyncNow(), first.Status);
        Assert.Equal(3, observer.ValidationWrites);
        Assert.Equal(latest, first.Synchronization.PublishedRevision);
        Assert.False(first.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal(latest, receiver.Synchronization.LocalRevision);
        Assert.Equal("Newest complete writing", receiver.GetTeamNotes("manager@example.com").Single(item => item.Id == note.Id).Markdown);
        var delivered = Directory.GetFiles(Local("outgoing"), "*.oesnapshot").Single(file =>
            Path.GetFileName(file).Contains(latest!.Value.ToString("D")));
        var original = File.ReadAllBytes(delivered);
        RewriteSnapshot(delivered, data =>
        {
            var row = data["people"]![0]!;
            var person = JsonNode.Parse(row["value"]!.GetValue<string>())!.AsObject();
            person.Remove("managerEmail");
            row["value"] = person.ToJsonString();
        });
        Assert.False(first.SyncNow());
        Assert.NotNull(first.Synchronization.Error);
        Assert.Equal(latest, first.Synchronization.LocalRevision);
        File.WriteAllBytes(delivered, original);
        Assert.True(first.SyncNow(), first.Status);
    }

    [Fact]
    public void Changed_previously_validated_content_is_rejected_during_the_same_publication_pass()
    {
        var publisher = new SnapshotPublisher();
        using var first = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        var earlier = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        Assert.True(first.EditPreferredName("report@example.com", "Durable newest writing"), first.Status);
        var latest = first.Synchronization.LocalRevision;
        publisher.BeforeSnapshot = () => RewriteSnapshot(earlier, data =>
        {
            var row = data["people"]![0]!;
            var person = JsonNode.Parse(row["value"]!.GetValue<string>())!.AsObject();
            person.Remove("managerEmail");
            row["value"] = person.ToJsonString();
        });
        Assert.False(first.SyncNow());
        Assert.NotNull(first.Synchronization.Error);
        Assert.True(File.Exists(earlier));
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(latest, reopened.Synchronization.LocalRevision);
        Assert.Equal("Durable newest writing", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Held_incoming_retention_provider_IO_does_not_block_or_overwrite_a_healthy_local_save(
        bool holdWrite, bool siblingSave)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var note = first.SaveNoteDraft(first.BeginNoteDraft(NoteScope.Person, "report@example.com")!,
            "Local owner note", "Original committed note")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        var publisher = new SnapshotPublisher();
        using var writeEntered = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        var observer = new RetentionWriteObserver(Local("incoming"), writeEntered, releaseWrite);
        using var second = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher, fileObserver: observer);
        Assert.True(second.OpenWorkspace(Local("second")), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        var previous = Assert.Single(Directory.GetFiles(Local("incoming"), "*.oesnapshot"));
        var previousBytes = File.ReadAllBytes(previous);
        var originalRevision = second.Synchronization.LocalRevision;
        var basis = second.BeginNoteDraft(NoteScope.Person, "report@example.com", note.Id)!;
        Assert.True(first.EditPreferredName("report@example.com", "Incoming must not replace later local writing"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        File.Delete(previous);
        observer.Armed = holdWrite;
        publisher.Hold = !holdWrite;
        publisher.Entered.Reset();
        var entered = holdWrite ? writeEntered : publisher.Entered;
        var syncing = Task.Run(second.SyncNow);
        Task<NoteDraft?>? saving = null;
        bool synchronized;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)), "Incoming adoption did not reach actual retained-snapshot provider I/O.");
            saving = Task.Run(() =>
            {
                if (!siblingSave)
                    return second.SaveNoteDraft(basis, note.Title, "Saved while provider retention is held");
                using var sibling = ApplicationWorkflow.CreateFileBacked();
                Assert.True(sibling.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), sibling.Status);
                return sibling.SaveNoteDraft(sibling.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!,
                    note.Title, "Saved while provider retention is held");
            });
            Assert.NotNull(await saving.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.False(syncing.IsCompleted);
            Assert.False(holdWrite ? releaseWrite.IsSet : publisher.Release.IsSet);
            using var independent = ApplicationWorkflow.CreateFileBacked();
            Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.NotEqual(originalRevision, independent.Synchronization.LocalRevision);
            Assert.Equal("Saved while provider retention is held",
                independent.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!.Markdown);
        }
        finally
        {
            releaseWrite.Set();
            publisher.Release.Set();
            if (saving is not null) await saving.WaitAsync(TimeSpan.FromSeconds(10));
            synchronized = await syncing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(synchronized);
        Assert.Equal(previousBytes, File.ReadAllBytes(previous));
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Saved while provider retention is held",
            reopened.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!.Markdown);
        Assert.Null(reopened.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Theory]
    [InlineData("note-draft")]
    [InlineData("workspace-path")]
    [InlineData("workspace-identity")]
    public async Task Incoming_retention_revalidates_Workspace_and_retained_writing_after_held_provider_publication(string change)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        var publisher = new SnapshotPublisher();
        using var second = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        Assert.True(second.OpenWorkspace(Local("second")), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        var previous = Assert.Single(Directory.GetFiles(Local("incoming"), "*.oesnapshot"));
        var basis = second.BeginNoteDraft(NoteScope.Person, "report@example.com")!;
        var originalRevision = second.Synchronization.LocalRevision;
        var currentIdentity = second.Synchronization.WorkspaceId;
        Assert.True(first.EditPreferredName("report@example.com", "Incoming must remain deferred"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Deliver("outgoing", "incoming");
        File.Delete(previous);
        publisher.Hold = true;
        publisher.Entered.Reset();
        var syncing = Task.Run(second.SyncNow);
        Task? changing = null;
        bool synchronized;
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)), "Retained-snapshot publication was not held.");
            changing = Task.Run(() =>
            {
                if (change == "note-draft")
                {
                    second.RetainNoteDraft(basis);
                    Assert.True(second.HasUnsavedNoteDraft(NoteScope.Person, basis.Id));
                }
                else if (change == "workspace-path")
                {
                    Assert.True(second.OpenWorkspace(Local("other")), second.Status);
                    currentIdentity = second.Synchronization.WorkspaceId;
                }
                else
                {
                    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(Local("second"), "workspace.sqlite"),
                        Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1
                    }.ToString());
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE workspace SET identity='96000000-0000-4000-8000-000000000099';";
                    command.ExecuteNonQuery();
                    currentIdentity = Guid.Parse("96000000-0000-4000-8000-000000000099");
                }
            });
            await changing.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(publisher.Release.IsSet);
            Assert.False(syncing.IsCompleted);
        }
        finally
        {
            publisher.Release.Set();
            if (changing is not null) await changing.WaitAsync(TimeSpan.FromSeconds(10));
            synchronized = await syncing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(synchronized);
        if (change == "note-draft")
        {
            Assert.True(second.HasUnsavedNoteDraft(NoteScope.Person, basis.Id));
            Assert.False(second.CanSafelyClose);
        }
        if (change == "workspace-path")
        {
            Assert.Empty(second.People);
            Assert.Null(second.Synchronization.Folder);
            Assert.Equal(currentIdentity, second.Synchronization.WorkspaceId);
        }
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(originalRevision, reopened.Synchronization.LocalRevision);
        Assert.Null(reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        if (change == "workspace-identity") Assert.Equal(currentIdentity, reopened.Synchronization.WorkspaceId);
    }

    [Fact]
    public async Task Held_exit_publication_read_does_not_block_local_writing_or_acknowledge_its_newer_head()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var observer = new ExitPublicationObserver
        {
            BeforePublicationRead = () =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Exit publication read was not released.");
            }
        };
        using var first = Create("first", observer);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        var published = first.Synchronization.LocalRevision;
        var basis = first.BeginNoteDraft(NoteScope.Person, "report@example.com")!;
        var verifying = Task.Run(first.VerifyExitPublication);
        Task<NoteDraft?>? saving = null;
        bool verified;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            saving = Task.Run(() => first.SaveNoteDraft(basis, "Exact local note", "Writing while provider verification is held"));
            Assert.NotNull(await saving.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.False(release.IsSet);
            Assert.NotEqual(published, first.Synchronization.LocalRevision);
        }
        finally
        {
            release.Set();
            if (saving is not null) await saving.WaitAsync(TimeSpan.FromSeconds(10));
            verified = await verifying.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(verified);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Writing while provider verification is held",
            reopened.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!.Markdown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_exit_publication_verification_and_synchronization_serialize_without_lease_sharing_violation(bool verifyFirst)
    {
        using var entered = new ManualResetEventSlim();
        using var concurrentEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = 0;
        var observer = new ExitPublicationObserver
        {
            BeforePublicationRead = () =>
            {
                if (!verifyFirst || Interlocked.Exchange(ref hold, 0) != 1) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Exit publication read was not released.");
            },
            BeforeValidationWrite = () =>
            {
                if (verifyFirst || Interlocked.Exchange(ref hold, 0) != 1) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Snapshot validation was not released.");
            }
        };
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: new FakeTimeProvider());
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var published = first.Synchronization.LocalRevision;
        if (verifyFirst) boundary.BeforeSync = () => concurrentEntered.Set();
        else boundary.BeforeExitVerification = () => concurrentEntered.Set();
        Volatile.Write(ref hold, 1);

        Task<bool>? verifying = null;
        Task<bool>? syncing = null;
        bool verified, synchronized;
        try
        {
            if (verifyFirst)
            {
                verifying = Task.Run(first.VerifyExitPublication);
                Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
                syncing = first.SynchronizeAsync();
                Assert.True(concurrentEntered.Wait(TimeSpan.FromSeconds(15)));
                await Task.Yield();
                Assert.False(release.IsSet);
                Assert.False(syncing.IsCompleted);
            }
            else
            {
                syncing = first.SynchronizeAsync();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
                verifying = Task.Run(first.VerifyExitPublication);
                Assert.True(concurrentEntered.Wait(TimeSpan.FromSeconds(15)));
                await Task.Yield();
                Assert.False(release.IsSet);
                Assert.False(verifying.IsCompleted);
            }
            Assert.Null(first.Synchronization.Error);
        }
        finally
        {
            release.Set();
            synchronized = syncing is not null && await syncing.WaitAsync(TimeSpan.FromSeconds(10));
            verified = verifying is not null && await verifying.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.True(verified, first.Synchronization.Error ?? first.Status);
        Assert.True(synchronized, first.Synchronization.Error ?? first.Status);
        Assert.Null(first.Synchronization.Error);
        Assert.Equal(published, first.Synchronization.LocalRevision);
        Assert.Equal(published, first.Synchronization.PublishedRevision);
        Assert.True(first.ExitStatus.CanClose);
    }

    [Fact]
    public void Unconfigured_workspace_summary_explains_local_only_storage_and_retains_lineage_for_later_configuration()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Local-only preferred name"), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Local-only note", "# Committed locally")!;
        var localRevision = first.Synchronization.LocalRevision;

        Assert.True(first.Synchronization.Supported);
        Assert.Null(first.Synchronization.Folder);
        Assert.Null(first.Synchronization.PublishedRevision);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        Assert.Equal("No synchronization folder configured. Changes stay on this computer only.",
            first.Synchronization.Summary);

        Assert.False(first.ConfigureSynchronizationFolder(Path.Combine(Local("first"), "nested-sync")));
        Assert.Null(first.Synchronization.Folder);
        Assert.NotNull(first.Synchronization.Error);
        Assert.Equal("No synchronization folder configured. Changes stay on this computer only.\n" +
            first.Synchronization.Error, first.Synchronization.Summary);

        Directory.CreateDirectory(Local("join-empty"));
        Assert.False(first.ConfigureSynchronizationFolder(Local("join-empty"), joinExistingWorkspace: true));
        Assert.Null(first.Synchronization.Folder);
        Assert.NotNull(first.Synchronization.Error);
        Assert.Equal("No synchronization folder configured. Changes stay on this computer only.\n" +
            first.Synchronization.Error, first.Synchronization.Summary);

        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.NotNull(first.Synchronization.Folder);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        Assert.Equal(localRevision, first.Synchronization.LocalRevision);
        Assert.Contains("Locally saved; latest version is not confirmed published.", first.Synchronization.Summary);
        Assert.Contains("Provider delivery elsewhere is unknown.", first.Synchronization.Summary);

        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.False(first.Synchronization.HasUnpublishedChanges);
        Assert.Equal(localRevision, first.Synchronization.PublishedRevision);
        Assert.Equal("Locally saved and published. Provider delivery elsewhere is unknown.",
            first.Synchronization.Summary);

        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), joinExistingWorkspace: true),
            second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(localRevision, second.Synchronization.LocalRevision);
        Assert.Equal("Local-only preferred name", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal("# Committed locally", second.BeginNoteDraft(NoteScope.Person, "report@example.com", note.Id)!.Markdown);
    }

    [Fact]
    public async Task Unconfigured_local_only_workspace_closes_cleanly_including_after_failed_configure_or_join()
    {
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Committed local-only edit"), first.Status);
        var revision = first.Synchronization.LocalRevision;

        Assert.Null(first.Synchronization.Folder);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        Assert.True(first.ExitStatus.CanClose);
        Assert.False(first.ExitStatus.HasUnsavedChanges);
        Assert.False(first.ExitStatus.HasUnpublishedChanges);
        Assert.Null(first.ExitStatus.Error);

        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await first.PrepareForExitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref syncCalls));
        Assert.True(first.ExitStatus.CanClose);
        Assert.Null(first.Synchronization.Error);

        // Failed Configure leaving Folder null must not block normal exit.
        Assert.False(first.ConfigureSynchronizationFolder(Path.Combine(Local("first"), "nested-sync")));
        Assert.Null(first.Synchronization.Folder);
        Assert.NotNull(first.Synchronization.Error);
        Assert.True(first.ExitStatus.CanClose);
        Assert.False(first.ExitStatus.HasUnpublishedChanges);
        Assert.Null(first.ExitStatus.Error);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await first.PrepareForExitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref syncCalls));

        // Failed Join on a non-empty Workspace leaving Folder null must not block normal exit.
        Directory.CreateDirectory(Local("bad-join"));
        Assert.False(first.ConfigureSynchronizationFolder(Local("bad-join"), joinExistingWorkspace: true));
        Assert.Null(first.Synchronization.Folder);
        Assert.NotNull(first.Synchronization.Error);
        Assert.True(first.ExitStatus.CanClose);
        Assert.Null(first.ExitStatus.Error);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await first.PrepareForExitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref syncCalls));

        // Configuring a folder later restores strict publication requirement and publishes prior committed local edits.
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.False(first.ExitStatus.CanClose);
        Assert.True(first.ExitStatus.HasUnpublishedChanges);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await first.PrepareForExitAsync(timeout.Token);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        Assert.Equal(revision, first.Synchronization.PublishedRevision);
        Assert.True(first.ExitStatus.CanClose);

        // Pending Join (Folder is non-null) still enforces publication/join before normal exit.
        using var joining = Create("joining");
        Assert.True(joining.ConfigureSynchronizationFolder(Local("outgoing"), joinExistingWorkspace: true),
            joining.Synchronization.Error);
        Assert.NotNull(joining.Synchronization.Folder);
        Assert.False(joining.ExitStatus.CanClose);
        Assert.True(joining.ExitStatus.HasUnpublishedChanges);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await joining.PrepareForExitAsync(timeout.Token);
        Assert.True(joining.ExitStatus.CanClose);
        Assert.Equal(revision, joining.Synchronization.LocalRevision);
        Assert.Equal("Committed local-only edit", joining.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public async Task Unconfigured_local_only_workspace_still_blocks_exit_for_unsaved_drafts_local_faults_and_unavailable_storage()
    {
        using var commitEntered = new ManualResetEventSlim();
        using var commitRelease = new ManualResetEventSlim(true);
        var holdCommit = false;
        var observer = new PhaseHoldObserver("local-sqlite-commit", () => Volatile.Read(ref holdCommit),
            commitEntered, commitRelease);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        var exitClock = new FakeTimeProvider();
        using var first = new WorkspaceViewModel(proxy, timeProvider: exitClock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);

        // 1. Explicit Preferred-name and Profile drafts block exit on a local-only Workspace.
        var report = first.GetRelationships("report@example.com")!.Person;
        first.RetainPersonTextDraft(report, PersonTextField.PreferredName, "Unsubmitted local name");
        Assert.True(first.BeginProfileEdit("manager@example.com"));
        Assert.True(first.StageProfileText(PersonTextField.Department, "Unsubmitted local department"));
        Assert.False(first.ExitStatus.CanClose);
        Assert.True(first.ExitStatus.HasUnsavedChanges);
        Assert.False(first.ExitStatus.HasUnpublishedChanges);
        Assert.Contains("may be lost", first.ExitStatus.Message);
        Assert.DoesNotContain("remains on this computer", first.ExitStatus.Message);
        using (var cancel = new CancellationTokenSource())
        {
            var closing = first.PrepareForExitAsync(cancel.Token);
            exitClock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
            exitClock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
            Assert.False(closing.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(15)));
        }
        first.DiscardPersonTextDraft(report, PersonTextField.PreferredName);
        first.CancelProfileEdit();
        Assert.True(first.ExitStatus.CanClose);

        // 2. Active local note autosave holds exit until locally committed, then exits without SyncNow.
        commitEntered.Reset();
        commitRelease.Reset();
        Volatile.Write(ref holdCommit, true);
        var note = first.CreateOwnedNoteDraft(NoteScope.Person, "report@example.com")!;
        first.UpdateNoteDraft(NoteScope.Person, note.Id, "Pending local-only note", "Committed before local-only close");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var closing = first.PrepareForExitAsync(timeout.Token);
            try
            {
                Assert.True(commitEntered.Wait(TimeSpan.FromSeconds(15)));
                Assert.False(closing.IsCompleted);
                Assert.False(first.ExitStatus.CanClose);
                Assert.True(first.ExitStatus.HasUnsavedChanges);
                Assert.False(first.ExitStatus.HasUnpublishedChanges);
            }
            finally
            {
                Volatile.Write(ref holdCommit, false);
                commitRelease.Set();
            }
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, Volatile.Read(ref syncCalls));
        Assert.True(first.ExitStatus.CanClose);
        using (var reopened = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
            Assert.Equal("Committed before local-only close",
                reopened.BeginNoteDraft(NoteScope.Person, "report@example.com", note.Id)!.Markdown);
        }

        // 3. Unavailable local SQLite storage still blocks local-only exit.
        var database = Path.Combine(Local("first"), "workspace.sqlite");
        var retained = database + ".unavailable";
        File.Move(database, retained);
        try
        {
            using var cancel = new CancellationTokenSource();
            var closing = first.PrepareForExitAsync(cancel.Token);
            try
            {
                await WorkspaceSignals.WaitForAsync(first, closing, () => first.LocalSave.EditsPaused);
                Assert.False(closing.IsCompleted);
                Assert.False(first.ExitStatus.CanClose);
                Assert.True(first.ExitStatus.HasUnsavedChanges);
                Assert.False(first.IsWorkspaceCurrent);
            }
            finally
            {
                cancel.Cancel();
                try { await closing.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            }
        }
        finally { File.Move(retained, database); }
        Assert.True(first.ReconcileLocalSaves(), first.Status);

        // 4. Unresolved sibling local transaction still blocks local-only exit.
        using var siblingEntered = new ManualResetEventSlim();
        using var siblingRelease = new ManualResetEventSlim();
        using var sibling = ApplicationWorkflow.CreateFileBacked(fileObserver: new ExitLocalCommitObserver(siblingEntered, siblingRelease));
        Assert.True(sibling.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), sibling.Status);
        var siblingSave = Task.Run(() => sibling.EditPreferredName("report@example.com", "Sibling local-only edit"));
        using (var cancel = new CancellationTokenSource())
        {
            Task? closing = null;
            try
            {
                Assert.True(siblingEntered.Wait(TimeSpan.FromSeconds(15)));
                closing = first.PrepareForExitAsync(cancel.Token);
                await WorkspaceSignals.WaitForAsync(first, closing, () => first.LocalSave.HasUnresolvedOutcome);
                Assert.False(closing.IsCompleted);
                Assert.False(first.ExitStatus.CanClose);
                Assert.Equal(LocalSavePhase.Indeterminate, first.LocalSave.Phase);
            }
            finally
            {
                cancel.Cancel();
                siblingRelease.Set();
                await siblingSave.WaitAsync(TimeSpan.FromSeconds(10));
                if (closing is not null)
                    try { await closing.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            }
        }
        Assert.True(first.ReconcileLocalSaves(), first.Status);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await first.PrepareForExitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref syncCalls));
        Assert.True(first.ExitStatus.CanClose);
    }

    [Fact]
    public async Task Active_configure_synchronization_folder_holds_exit_until_configured_and_published()
    {
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var configEntered = new ManualResetEventSlim();
        using var configRelease = new ManualResetEventSlim();
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        boundary.BeforeConfigure = () =>
        {
            configEntered.Set();
            if (!configRelease.Wait(TimeSpan.FromSeconds(10)))
                throw new IOException("Held ConfigureSynchronizationFolder was not released.");
        };

        var exitClock = new FakeTimeProvider();
        using var first = new WorkspaceViewModel(proxy, timeProvider: exitClock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Committed before configure"), first.Status);
        var localRevision = first.Synchronization.LocalRevision;
        Assert.Null(first.Synchronization.Folder);
        Assert.True(first.ExitStatus.CanClose);

        var outgoing = Local("outgoing");
        var configuring = Task.Run(() => first.ConfigureSynchronizationFolder(outgoing));
        Task? exiting = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var released = false;
        try
        {
            Assert.True(configEntered.Wait(TimeSpan.FromSeconds(15)));
            Assert.Null(first.Synchronization.Folder);
            Assert.True(first.IsConfiguringSynchronization);
            Assert.True(first.IsSynchronizing);
            Assert.False(first.ExitStatus.CanClose);
            Assert.True(first.ExitStatus.IsConfiguringSynchronization);
            Assert.True(first.ExitStatus.IsSynchronizing);
            Assert.False(first.ExitStatus.HasUnsavedChanges);
            Assert.False(first.ExitStatus.HasUnpublishedChanges);
            Assert.Contains("configuration is in progress", first.ExitStatus.Message);
            Assert.DoesNotContain("may be lost", first.ExitStatus.Message);

            exiting = first.PrepareForExitAsync(timeout.Token);
            exitClock.Advance(TimeSpan.FromMilliseconds(150));
            await Task.Yield();
            Assert.False(configRelease.IsSet);
            Assert.False(exiting.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref syncCalls));
            released = true;
        }
        finally
        {
            if (!released) timeout.Cancel();
            configRelease.Set();
            await configuring.WaitAsync(TimeSpan.FromSeconds(10));
            if (!released && exiting is not null)
                try { await exiting.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }

        Assert.True(await configuring, first.Synchronization.Error);
        await exiting!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(first.IsConfiguringSynchronization);
        Assert.False(first.IsSynchronizing);
        Assert.Equal(outgoing, first.Synchronization.Folder);
        Assert.Equal(localRevision, first.Synchronization.PublishedRevision);
        Assert.False(first.Synchronization.HasUnpublishedChanges);
        Assert.True(first.ExitStatus.CanClose);
        Assert.Equal(1, Volatile.Read(ref syncCalls));

        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(outgoing, reopened.Synchronization.Folder);
        Assert.False(reopened.Synchronization.HasUnpublishedChanges);
        Assert.Equal(localRevision, reopened.Synchronization.PublishedRevision);

        using var joined = Create("joined");
        Assert.True(joined.ConfigureSynchronizationFolder(outgoing, joinExistingWorkspace: true), joined.Synchronization.Error);
        Assert.True(joined.SyncNow(), joined.Synchronization.Error);
        Assert.Equal("Committed before configure", joined.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public async Task Failed_active_configure_leaving_folder_null_returns_clean_local_only_exit()
    {
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var configEntered = new ManualResetEventSlim();
        using var configRelease = new ManualResetEventSlim();
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        boundary.BeforeConfigure = () =>
        {
            configEntered.Set();
            if (!configRelease.Wait(TimeSpan.FromSeconds(10)))
                throw new IOException("Held failed ConfigureSynchronizationFolder was not released.");
        };

        var exitClock = new FakeTimeProvider();
        using var first = new WorkspaceViewModel(proxy, timeProvider: exitClock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);

        var invalidNested = Path.Combine(Local("first"), "nested-sync");
        var configuring = Task.Run(() => first.ConfigureSynchronizationFolder(invalidNested));
        Task? exiting = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var released = false;
        try
        {
            Assert.True(configEntered.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(first.IsConfiguringSynchronization);
            Assert.True(first.IsSynchronizing);
            Assert.False(first.ExitStatus.CanClose);
            Assert.True(first.ExitStatus.IsConfiguringSynchronization);
            Assert.True(first.ExitStatus.IsSynchronizing);
            Assert.False(first.ExitStatus.HasUnsavedChanges);

            exiting = first.PrepareForExitAsync(timeout.Token);
            exitClock.Advance(TimeSpan.FromMilliseconds(150));
            await Task.Yield();
            Assert.False(configRelease.IsSet);
            Assert.False(exiting.IsCompleted);
            released = true;
        }
        finally
        {
            if (!released) timeout.Cancel();
            configRelease.Set();
            await configuring.WaitAsync(TimeSpan.FromSeconds(10));
            if (!released && exiting is not null)
                try { await exiting.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }

        Assert.False(await configuring);
        await exiting!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(first.Synchronization.Folder);
        Assert.NotNull(first.Synchronization.Error);
        Assert.False(first.IsConfiguringSynchronization);
        Assert.False(first.IsSynchronizing);
        Assert.True(first.ExitStatus.CanClose);
        Assert.Null(first.ExitStatus.Error);
        Assert.Equal(0, Volatile.Read(ref syncCalls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Known_blocked_publication_does_not_repeatedly_probe_local_exit_state(bool pendingJoin)
    {
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var exitClock = new FakeTimeProvider();
        using var first = new WorkspaceViewModel(proxy, timeProvider: exitClock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        if (pendingJoin)
        {
            Directory.CreateDirectory(Local("empty-join"));
            Assert.True(first.ConfigureSynchronizationFolder(Local("empty-join"), joinExistingWorkspace: true), first.Status);
        }
        else
        {
            Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
            Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
            Directory.Move(Local("outgoing"), Local("offline"));
        }
        var verifications = 0;
        boundary.BeforeExitVerification = () => Interlocked.Increment(ref verifications);
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        try
        {
            await WorkspaceSignals.WaitForAsync(first, () => first.Synchronization.Error is not null && !first.IsSynchronizing);
            for (var tick = 0; tick < 5; tick++)
            {
                exitClock.Advance(TimeSpan.FromMilliseconds(50));
                await Task.Yield();
            }
            Assert.Equal(0, Volatile.Read(ref verifications));
            Assert.False(closing.IsCompleted);
            Assert.True(first.CanEditLocalWorkspace);
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Normal_exit_freshly_verifies_an_already_published_head_without_revalidating_or_exporting_it()
    {
        var observer = new ExitPublicationObserver();
        using var first = Create("first", observer);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var revision = first.Synchronization.LocalRevision;
        var artifact = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        var bytes = File.ReadAllBytes(artifact);
        using var remote = Create("remote");
        Assert.True(remote.ConfigureSynchronizationFolder(Local("outgoing"), true), remote.Synchronization.Error);
        Assert.True(remote.SyncNow(), remote.Synchronization.Error);
        Assert.True(remote.EditPreferredName("report@example.com", "Incoming adoption is not required merely to quit"), remote.Status);
        Assert.True(remote.SyncNow(), remote.Synchronization.Error);
        var incoming = Directory.GetFiles(Local("outgoing"), "*.oesnapshot")
            .Single(file => file != artifact);
        var incomingBytes = File.ReadAllBytes(incoming);
        Assert.True(first.ExitStatus.CanClose);
        observer.ValidationWrites = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await first.PrepareForExitAsync(timeout.Token);

        Assert.True(first.ExitStatus.CanClose);
        Assert.Equal(0, observer.ValidationWrites);
        Assert.True(observer.PublicationReads > 0);
        Assert.Equal(revision, first.Synchronization.PublishedRevision);
        Assert.Equal(revision, first.Synchronization.LocalRevision);
        Assert.Null(first.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal(bytes, File.ReadAllBytes(artifact));
        Assert.Equal(incomingBytes, File.ReadAllBytes(incoming));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Normal_exit_reloads_a_real_sibling_local_commit_after_cached_ready_and_confirms_that_exact_head(bool siblingPublishes)
    {
        var observer = new ExitPublicationObserver();
        using var first = Create("first", observer);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var cached = first.Synchronization.LocalRevision;
        using var sibling = ApplicationWorkflow.CreateFileBacked();
        Assert.True(sibling.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), sibling.Status);
        Assert.True(sibling.EditPreferredName("report@example.com", "Exact sibling commit after cached Ready"), sibling.Status);
        var latest = sibling.Synchronization.LocalRevision;
        if (siblingPublishes) Assert.True(sibling.SyncNow(), sibling.Synchronization.Error);
        Assert.NotEqual(cached, latest);
        Assert.Equal(cached, first.Synchronization.LocalRevision);
        Assert.True(first.ExitStatus.CanClose);
        observer.ValidationWrites = 0;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PrepareForExitAsync(timeout.Token);

        Assert.True(first.ExitStatus.CanClose);
        Assert.Equal(latest, first.Synchronization.LocalRevision);
        Assert.Equal(latest, first.Synchronization.PublishedRevision);
        if (siblingPublishes) Assert.Equal(0, observer.ValidationWrites);
        else Assert.True(observer.ValidationWrites > 0);
        using var receiving = Create("receiver");
        Assert.True(receiving.ConfigureSynchronizationFolder(Local("outgoing"), true), receiving.Synchronization.Error);
        Assert.True(receiving.SyncNow(), receiving.Synchronization.Error);
        Assert.Equal(latest, receiving.Synchronization.LocalRevision);
        Assert.Equal("Exact sibling commit after cached Ready", receiving.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Theory]
    [InlineData("folder-unavailable")]
    [InlineData("artifact-unavailable")]
    [InlineData("corrupt-envelope")]
    [InlineData("changed-receipted-content")]
    public async Task Normal_exit_refuses_unavailable_or_mutated_publication_after_cached_ready_and_retains_evidence(string failure)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var revision = first.Synchronization.LocalRevision;
        var artifact = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        Assert.True(first.ExitStatus.CanClose);
        FileStream? held = null;
        if (failure == "folder-unavailable") Directory.Move(Local("outgoing"), Local("unavailable"));
        if (failure == "artifact-unavailable") held = new FileStream(artifact, FileMode.Open, FileAccess.Read, FileShare.None);
        if (failure == "corrupt-envelope") File.WriteAllText(artifact, """{"format":"incomplete delivery"}""");
        if (failure == "changed-receipted-content")
            RewriteSnapshot(artifact, content => content["resolvedRevisions"] = new JsonArray(Guid.NewGuid().ToString("D")));
        var retained = failure == "folder-unavailable"
            ? Path.Combine(Local("unavailable"), Path.GetFileName(artifact)) : artifact;
        var bytes = held is null ? File.ReadAllBytes(retained) : null;
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        try
        {
            await WorkspaceSignals.WaitForAsync(first, closing, () => first.Synchronization.Error is not null && !first.IsSynchronizing);
            Assert.False(closing.IsCompleted);
            Assert.False(first.ExitStatus.CanClose);
            Assert.False(first.ExitStatus.HasUnsavedChanges);
            Assert.True(first.CanEditLocalWorkspace);
            Assert.Equal(revision, first.Synchronization.LocalRevision);
            Assert.Equal("Report", first.GetRelationships("report@example.com")!.Person.DirectoryName);
            if (bytes is not null) Assert.Equal(bytes, File.ReadAllBytes(retained));
        }
        finally
        {
            cancel.Cancel();
            held?.Dispose();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        }
    }

    [Fact]
    public async Task Normal_exit_local_head_probe_failure_pauses_local_edits_instead_of_reporting_only_a_remote_outage()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.True(first.ExitStatus.CanClose);
        var database = Path.Combine(Local("first"), "workspace.sqlite");
        var retained = database + ".unavailable";
        File.Move(database, retained);
        var bytes = File.ReadAllBytes(retained);
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        try
        {
            await WorkspaceSignals.WaitForAsync(first, closing, () => first.LocalSave.EditsPaused);
            Assert.False(closing.IsCompleted);
            Assert.False(first.ExitStatus.CanClose);
            Assert.False(first.IsWorkspaceCurrent);
            Assert.False(first.CanEditLocalWorkspace);
            Assert.Null(first.Synchronization.Error);
            Assert.Equal(LocalSavePhase.Failed, first.LocalSave.Phase);
            Assert.Equal(bytes, File.ReadAllBytes(retained));
        }
        finally
        {
            cancel.Cancel();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            File.Move(retained, database);
        }
        Assert.True(first.ReconcileLocalSaves(), first.Status);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PrepareForExitAsync(timeout.Token);
        Assert.True(first.ExitStatus.CanClose);
    }

    [Fact]
    public async Task Normal_exit_refuses_an_actual_unresolved_sibling_transaction_even_after_cached_ready()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var sibling = ApplicationWorkflow.CreateFileBacked(fileObserver: new ExitLocalCommitObserver(entered, release));
        Assert.True(sibling.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), sibling.Status);
        var saving = Task.Run(() => sibling.EditPreferredName("report@example.com", "Exact real sibling transaction"));
        using var cancel = new CancellationTokenSource();
        Task? closing = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(first.ExitStatus.CanClose);
            closing = first.PrepareForExitAsync(cancel.Token);
            await WorkspaceSignals.WaitForAsync(first, closing, () => first.LocalSave.HasUnresolvedOutcome);
            Assert.False(closing.IsCompleted);
            Assert.False(first.ExitStatus.CanClose);
            Assert.False(first.CanEditLocalWorkspace);
            var fault = first.LocalSave;
            Assert.Equal(LocalSavePhase.Indeterminate, fault.Phase);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(1)));
            release.Set();
            Assert.True(await saving.WaitAsync(TimeSpan.FromSeconds(10)), sibling.Status);
            Assert.Equal(fault, first.LocalSave);
        }
        finally
        {
            cancel.Cancel();
            release.Set();
            await saving.WaitAsync(TimeSpan.FromSeconds(10));
            if (closing is not null)
                try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        Assert.True(first.ReconcileLocalSaves(), first.Status);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PrepareForExitAsync(timeout.Token);
        Assert.True(first.ExitStatus.CanClose);
        using var reading = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
        Assert.Equal("Exact real sibling transaction", reading.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.False(reading.Synchronization.HasUnpublishedChanges);
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task Normal_exit_drains_current_writing_and_requires_its_latest_publication_not_an_older_export(NoteScope scope)
    {
        using var latestEntered = new ManualResetEventSlim();
        using var releaseLatest = new ManualResetEventSlim();
        var exports = 0;
        var publisher = new SnapshotPublisher
        {
            Hold = true,
            BeforeSnapshot = () =>
            {
                if (Interlocked.Increment(ref exports) != 2) return;
                latestEntered.Set();
                if (!releaseLatest.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Latest export was not released.");
            }
        };
        using var first = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(filePublisher: publisher));
        Assert.True(first.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        var original = first.Synchronization.LocalRevision;
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)));
            var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
            var note = first.CreateOwnedNoteDraft(scope, owner)!;
            first.UpdateNoteDraft(scope, note.Id, "Latest exit writing", "Exact owner writing after close request");
            Assert.True(first.NavigatePerson(owner == "report@example.com" ? "manager@example.com" : "report@example.com"));
            Assert.True(await first.FlushNoteDraftsAsync().WaitAsync(TimeSpan.FromSeconds(15)), first.Status);
            Assert.True(first.ExitStatus.HasUnpublishedChanges);
            Assert.False(closing.IsCompleted);
            publisher.Release.Set();
            Assert.True(latestEntered.Wait(TimeSpan.FromSeconds(15)));
            Assert.Equal(original, first.Synchronization.PublishedRevision);
            Assert.False(first.ExitStatus.CanClose);
            Assert.False(closing.IsCompleted);
            releaseLatest.Set();
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(first.ExitStatus.CanClose);
            using var reading = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
            Assert.Equal("Exact owner writing after close request", reading.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            Assert.False(reading.Synchronization.HasUnpublishedChanges);
            Deliver("outgoing", "incoming");
            using var second = Create("second");
            Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.Equal("Exact owner writing after close request", second.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        }
        finally
        {
            cancel.Cancel();
            publisher.Release.Set();
            releaseLatest.Set();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        }
    }

    [Fact]
    public async Task Canceling_exit_preserves_explicit_profile_and_Preferred_name_drafts_without_implicitly_saving_them()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var revision = first.Synchronization.LocalRevision;
        var person = first.GetRelationships("report@example.com")!.Person;
        first.RetainPersonTextDraft(person, PersonTextField.PreferredName, "Unsubmitted exact name");
        Assert.True(first.BeginProfileEdit("manager@example.com"));
        Assert.True(first.StageProfileText(PersonTextField.Department, "Unsubmitted exact department"));
        Assert.True(first.NavigatePerson("report@example.com"));
        var selection = first.PeopleNavigation;
        var profile = first.ProfileEdit;
        var name = first.GetPersonTextDraft(person.Email, PersonTextField.PreferredName);
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        Assert.True(first.ExitStatus.HasUnsavedChanges);
        Assert.False(first.ExitStatus.HasUnpublishedChanges);
        Assert.Contains("may be lost", first.ExitStatus.Message);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(selection, first.PeopleNavigation);
        Assert.Equal(profile, first.ProfileEdit);
        Assert.Equal(name, first.GetPersonTextDraft(person.Email, PersonTextField.PreferredName));
        Assert.Equal(revision, first.Synchronization.LocalRevision);
        using var reading = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
        Assert.Null(reading.GetRelationships(person.Email)!.Person.PreferredName);
        Assert.Null(reading.GetRelationships("manager@example.com")!.Person.Department);
    }

    [Fact]
    public async Task Missing_publication_is_not_local_data_loss_and_cancel_does_not_wait_for_a_hung_export()
    {
        var publisher = new SnapshotPublisher { Hold = true };
        using var first = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(filePublisher: publisher));
        Assert.True(first.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.NavigatePerson("report@example.com"));
        var selection = first.PeopleNavigation;
        using var cancel = new CancellationTokenSource();
        var closing = first.PrepareForExitAsync(cancel.Token);
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)));
            Assert.False(first.ExitStatus.HasUnsavedChanges);
            Assert.True(first.ExitStatus.HasUnpublishedChanges);
            Assert.Contains("remains on this computer", first.ExitStatus.Message);
            Assert.DoesNotContain("may be lost", first.ExitStatus.Message);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.True(first.IsSynchronizing);
            Assert.Equal(selection, first.PeopleNavigation);
            Assert.True(first.NavigatePerson("manager@example.com"));
            publisher.Release.Set();
            await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
            Assert.True(first.ExitStatus.CanClose);
            Assert.True(cancel.IsCancellationRequested);
        }
        finally { publisher.Release.Set(); await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing); }
    }

    [Fact]
    public async Task Failed_publication_remains_truthful_after_cancel_and_a_fresh_exit_retries_without_replaying_edits()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Directory.Move(Local("outgoing"), Local("unavailable"));
        var revision = first.Synchronization.LocalRevision;
        using (var cancel = new CancellationTokenSource())
        {
            var closing = first.PrepareForExitAsync(cancel.Token);
            await WorkspaceSignals.WaitForAsync(first, () => first.Synchronization.Error is not null && !first.IsSynchronizing);
            var state = first.Synchronization;
            Assert.False(first.ExitStatus.CanClose);
            Assert.False(first.ExitStatus.HasUnsavedChanges);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(state, first.Synchronization);
            Assert.Equal(revision, first.Synchronization.LocalRevision);
        }
        Directory.Move(Local("unavailable"), Local("outgoing"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PrepareForExitAsync(timeout.Token);
        Assert.True(first.ExitStatus.CanClose);
        Assert.Equal(revision, first.Synchronization.LocalRevision);
    }

    [Fact]
    public async Task Periodic_synchronization_tick_during_exit_preparation_does_not_start_sync_or_block_normal_exit()
    {
        var clock = new FakeTimeProvider();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var observer = new ExitPublicationObserver
        {
            BeforePublicationRead = () =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Exit publication read was not released.");
            }
        };
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var published = first.Synchronization.LocalRevision;
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        observer.ValidationWrites = 0;
        clock.Advance(TimeSpan.FromSeconds(20));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var closing = first.PrepareForExitAsync(timeout.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            clock.Advance(TimeSpan.FromSeconds(40));
            Assert.False(first.IsSynchronizing);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.Null(first.Synchronization.Error);
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            release.Set();
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
            await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        }

        Assert.True(first.ExitStatus.CanClose);
        Assert.False(first.IsSynchronizing);
        Assert.Null(first.Synchronization.Error);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        Assert.Equal(0, observer.ValidationWrites);
        Assert.True(observer.PublicationReads > 0);
        Assert.Equal(published, first.Synchronization.PublishedRevision);
    }

    [Fact]
    public async Task Canceling_normal_exit_restores_periodic_synchronization_without_resetting_its_cadence()
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        var person = first.GetRelationships("report@example.com")!.Person;
        first.RetainPersonTextDraft(person, PersonTextField.PreferredName, "Unsubmitted draft holding exit");
        clock.Advance(TimeSpan.FromSeconds(20));

        using (var cancel = new CancellationTokenSource())
        {
            var closing = first.PrepareForExitAsync(cancel.Token);
            try
            {
                clock.Advance(TimeSpan.FromSeconds(40));
                Assert.False(first.IsSynchronizing);
                Assert.Equal(1, Volatile.Read(ref syncCalls));
                Assert.False(closing.IsCompleted);
                clock.Advance(TimeSpan.FromSeconds(15));
            }
            finally
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(15)));
                await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
            }
        }

        first.DiscardPersonTextDraft(person, PersonTextField.PreferredName);
        Assert.True(first.EditPreferredName("report@example.com", "Published on restored cadence"), first.Status);
        var latest = first.Synchronization.LocalRevision;
        Assert.True(first.Synchronization.HasUnpublishedChanges);

        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.False(first.IsSynchronizing);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        Assert.True(first.Synchronization.HasUnpublishedChanges);

        clock.Advance(TimeSpan.FromSeconds(1));
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing && !first.Synchronization.HasUnpublishedChanges);
        Assert.Equal(2, Volatile.Read(ref syncCalls));
        Assert.Equal(latest, first.Synchronization.PublishedRevision);
        Assert.Null(first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Synchronization.Error);
        Assert.True(receiver.SyncNow(), receiver.Synchronization.Error);
        Assert.Equal(latest, receiver.Synchronization.LocalRevision);
        Assert.Equal("Published on restored cadence", receiver.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public async Task External_periodic_synchronization_suppression_covers_post_prepare_exit_gap_and_restores_cadence_on_dispose()
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.Equal(1, Volatile.Read(ref syncCalls));

        using (var outer = first.SuppressPeriodicSynchronization())
        {
            var duplicate = first.SuppressPeriodicSynchronization();
            duplicate.Dispose();
            duplicate.Dispose(); // Idempotent dispose must not release the remaining outer suppression.

            clock.Advance(TimeSpan.FromSeconds(20));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await first.PrepareForExitAsync(timeout.Token);

            // Simulate a 60 s timer tick in the post-PrepareForExitAsync yield/close gap.
            clock.Advance(TimeSpan.FromSeconds(40));
            Assert.False(first.IsSynchronizing);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.True(first.ExitStatus.CanClose);
            Assert.Null(first.Synchronization.Error);
            clock.Advance(TimeSpan.FromSeconds(15));
        }

        Assert.True(first.EditPreferredName("report@example.com", "Published after outer suppression release"), first.Status);
        var latest = first.Synchronization.LocalRevision;
        Assert.True(first.Synchronization.HasUnpublishedChanges);

        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.False(first.IsSynchronizing);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        Assert.True(first.Synchronization.HasUnpublishedChanges);

        clock.Advance(TimeSpan.FromSeconds(1));
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing && !first.Synchronization.HasUnpublishedChanges);
        Assert.Equal(2, Volatile.Read(ref syncCalls));
        Assert.Equal(latest, first.Synchronization.PublishedRevision);
        Assert.Null(first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Synchronization.Error);
        Assert.True(receiver.SyncNow(), receiver.Synchronization.Error);
        Assert.Equal(latest, receiver.Synchronization.LocalRevision);
        Assert.Equal("Published after outer suppression release", receiver.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public async Task Injected_synchronization_clock_does_not_freeze_or_advance_the_save_request_deadline()
    {
        var coreClock = new TimerSignalFakeTimeProvider();
        var savingClock = new FakeTimeProvider();
        var synchronizationClock = new FakeTimeProvider();
        var core = ApplicationWorkflow.CreateFileBacked(timeProvider: coreClock);
        using var first = new WorkspaceViewModel(core, timeProvider: savingClock,
            synchronizationTimeProvider: synchronizationClock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        using var holder = new SqliteConnection($"Data Source={Path.Combine(Local("first"), "workspace.sqlite")};Pooling=False");
        holder.Open();
        using var held = holder.BeginTransaction();
        var coreEntered = coreClock.CaptureNextTimer();
        var saving = first.RunLocalSaveAsync(() => first.EditFavorite("report@example.com", true));
        try
        {
            await coreEntered.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotEqual(0, core.LocalSave.OutstandingRequests);
            synchronizationClock.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal(LocalSavePhase.Pending, first.LocalSave.Phase);
            savingClock.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(LocalSavePhase.Stalled, first.LocalSave.Phase);
            Assert.True(first.LocalSave.HasUnresolvedOutcome);
            Assert.True(first.NavigatePerson("manager@example.com"), first.Status);
        }
        finally { held.Rollback(); }
        Assert.True(await saving, first.Status);
        Assert.True(await first.SynchronizeAsync(), first.Synchronization.Error);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.True(reopened.GetRelationships("report@example.com")!.Person.IsFavorite);
    }

    [Fact]
    public async Task Automatic_cadence_publishes_continuous_edits_without_waiting_for_idle()
    {
        var clock = new FakeTimeProvider();
        using var first = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(), timeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        for (var edit = 1; edit <= 5; edit++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.True(first.EditPreferredName("report@example.com", $"Continuous writing {edit}"), first.Status);
        }
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Empty(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        Assert.True(first.EditPreferredName("report@example.com", "Writing at second 59"), first.Status);
        clock.Advance(TimeSpan.FromSeconds(1));
        await WorkspaceSignals.WaitForAsync(first, () => !first.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Writing at second 59", second.GetRelationships("report@example.com")!.Person.PreferredName);
        for (var edit = 1; edit <= 6; edit++)
        {
            Assert.True(first.EditPreferredName("report@example.com", $"Next minute {edit}"), first.Status);
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        await WorkspaceSignals.WaitForAsync(first, () => !first.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Next minute 6", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Contains("delivery elsewhere is unknown", first.Synchronization.Summary);
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task Busy_periodic_ticks_do_not_extend_manual_publication_or_reset_idle_cadence(NoteScope scope)
    {
        var clock = new FakeTimeProvider();
        var publisher = new SnapshotPublisher { Hold = true };
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!,
            "Exact owner note", "Original committed writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        var head = first.Synchronization.LocalRevision;
        Guid? next = null;
        var syncing = first.SynchronizeAsync();
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)), "The actual snapshot publication was not held.");
            Assert.True(first.IsSynchronizing);
            Assert.Equal(1, Volatile.Read(ref publisher.ActiveSnapshotPublications));
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.False(syncing.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.NotNull(first.SaveNoteDraft(first.BeginNoteDraft(scope, owner, note.Id)!,
                note.Title, "Writing for the next scheduled period"));
            next = first.Synchronization.LocalRevision;
            Assert.NotEqual(head, next);
            Assert.False(publisher.Release.IsSet);
        }
        finally
        {
            publisher.Release.Set();
            Assert.True(await syncing.WaitAsync(TimeSpan.FromSeconds(10)), first.Synchronization.Error);
        }
        Assert.False(first.IsSynchronizing);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        Assert.Equal(head, first.Synchronization.PublishedRevision);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal("Original committed writing", receiver.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(first.IsSynchronizing);
        Assert.Equal(1, Volatile.Read(ref syncCalls));
        clock.Advance(TimeSpan.FromSeconds(1));
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        Assert.Equal(2, Volatile.Read(ref syncCalls));
        Assert.Equal(next, first.Synchronization.PublishedRevision);
        Deliver("outgoing", "incoming");
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal("Writing for the next scheduled period",
            receiver.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        Assert.Null(receiver.BeginNoteDraft(scope, owner == "report@example.com" ? "manager@example.com" : "report@example.com", note.Id));
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task Explicit_sync_during_active_publication_retains_newer_writing_followup_across_periodic_ticks(NoteScope scope)
    {
        var clock = new FakeTimeProvider();
        var publisher = new SnapshotPublisher { Hold = true };
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);
        using var first = new WorkspaceViewModel(proxy, synchronizationTimeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!,
            "Exact owner note", "Original committed writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        var original = first.Synchronization.LocalRevision;
        Task<bool>? explicitSync = null;
        Guid? latest = null;
        clock.Advance(TimeSpan.FromSeconds(60));
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)), "The idle periodic publication was not held.");
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.NotNull(first.SaveNoteDraft(first.BeginNoteDraft(scope, owner, note.Id)!,
                note.Title, "Newer owner writing needs an explicit follow-up"));
            latest = first.Synchronization.LocalRevision;
            Assert.NotEqual(original, latest);
            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
                Assert.Equal("Newer owner writing needs an explicit follow-up",
                    reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            }
            explicitSync = first.SynchronizeAsync();
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.False(explicitSync.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref publisher.ActiveSnapshotPublications));
            Assert.False(publisher.Release.IsSet);
            publisher.Release.Set();
            Assert.True(await explicitSync.WaitAsync(TimeSpan.FromSeconds(10)), first.Synchronization.Error);
        }
        finally
        {
            publisher.Release.Set();
            if (explicitSync is not null) await explicitSync.WaitAsync(TimeSpan.FromSeconds(10));
            else await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        }
        Assert.False(first.IsSynchronizing);
        Assert.Equal(2, Volatile.Read(ref syncCalls));
        Assert.Equal(latest, first.Synchronization.PublishedRevision);
        Assert.False(first.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        using var receiver = Create("receiver");
        Assert.True(receiver.ConfigureSynchronizationFolder(Local("incoming"), true), receiver.Status);
        Assert.True(receiver.SyncNow(), receiver.Status);
        Assert.Equal(latest, receiver.Synchronization.LocalRevision);
        Assert.Equal("Newer owner writing needs an explicit follow-up",
            receiver.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        Assert.Null(receiver.BeginNoteDraft(scope, owner == "report@example.com" ? "manager@example.com" : "report@example.com", note.Id));
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task Periodic_and_manual_requests_share_export_while_newer_owner_writing_commits_independently(NoteScope scope)
    {
        var clock = new FakeTimeProvider();
        using var secondExport = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var publications = 0;
        var publisher = new SnapshotPublisher
        {
            Hold = true,
            BeforeSnapshot = () =>
            {
                if (Interlocked.Increment(ref publications) != 2) return;
                secondExport.Set();
                if (!releaseSecond.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Second export was not released.");
            }
        };
        using var first = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(filePublisher: publisher), timeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        var original = first.Synchronization.LocalRevision;
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)));
        Task<bool>? manual = null;
        try
        {
            Assert.True(first.IsSynchronizing);
            Assert.Equal(WorkspaceSynchronizationPhase.Publishing, first.Synchronization.Phase);
            var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
            var note = first.CreateOwnedNoteDraft(scope, owner)!;
            first.UpdateNoteDraft(scope, note.Id, "Writing during real export", "First owner generation");
            var localCommits = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(await first.FlushNoteDraftsAsync().WaitAsync(TimeSpan.FromSeconds(10)), first.Status);
            var firstCommitMs = localCommits.Elapsed.TotalMilliseconds;
            Assert.Equal(1, Volatile.Read(ref publisher.ActiveSnapshotPublications));
            Assert.False(publisher.Release.IsSet);
            first.UpdateNoteDraft(scope, note.Id, "Writing during real export", "Latest owner generation");
            Assert.True(first.NavigatePerson(owner == "report@example.com" ? "manager@example.com" : "report@example.com"), first.Status);
            Assert.True(await first.FlushNoteDraftsAsync().WaitAsync(TimeSpan.FromSeconds(10)), first.Status);
            using (var reading = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
                Assert.Equal("Latest owner generation", reading.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            }
            Assert.Equal(1, Volatile.Read(ref publisher.ActiveSnapshotPublications));
            Assert.Equal(1, Volatile.Read(ref publications));
            Assert.True(first.IsSynchronizing);
            Assert.False(publisher.Release.IsSet);
            Console.WriteLine($"SNAPSHOT-EXPORT-LOCAL-COMMIT scope={scope}; firstMs={firstCommitMs:F4}; " +
                $"latestReopenedMs={localCommits.Elapsed.TotalMilliseconds:F4}; timingUse=diagnostic; publisherActive=true");
            clock.Advance(TimeSpan.FromSeconds(120));
            manual = first.SynchronizeAsync();
            Assert.False(manual.IsCompleted);
            publisher.Release.Set();
            Assert.True(secondExport.Wait(TimeSpan.FromSeconds(15)));
            Assert.Equal(original, first.Synchronization.PublishedRevision);
            Assert.True(first.Synchronization.HasUnpublishedChanges);
            Assert.True(first.CanEditLocalWorkspace);
            Deliver("outgoing", "incoming");
            using var second = Create("second");
            Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.Null(second.BeginNoteDraft(scope, owner, note.Id));
            releaseSecond.Set();
            Assert.True(await manual.WaitAsync(TimeSpan.FromSeconds(10)), first.Synchronization.Error);
            Assert.False(first.IsSynchronizing);
            Assert.False(first.Synchronization.HasUnpublishedChanges);
            Deliver("outgoing", "incoming");
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.Equal("Latest owner generation", second.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            Assert.False(first.Synchronization.Diverged);
        }
        finally
        {
            publisher.Release.Set();
            releaseSecond.Set();
            if (manual is not null) await manual.WaitAsync(TimeSpan.FromSeconds(10));
            await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        }
    }

    [Fact]
    public async Task Automatic_incoming_checks_keep_the_last_valid_root_and_retry_without_pausing_local_edits()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var clock = new FakeTimeProvider();
        using var second = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(), timeProvider: clock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        second.ChangePeopleQuery("Report");
        var browsing = second.PeopleNavigation;
        Assert.True(first.EditPreferredName("report@example.com", "Automatically delivered"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var newest = Directory.GetFiles(Local("incoming"), "*.oesnapshot").Single(path =>
            Path.GetFileName(path).Contains(first.Synchronization.LocalRevision!.Value.ToString("D")));
        var valid = File.ReadAllBytes(newest);
        File.WriteAllBytes(newest, valid[..(valid.Length / 2)]);
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(second, () => second.Synchronization.Error is not null && !second.IsSynchronizing);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.CanEditLocalWorkspace);
        Assert.Null(second.LocalSaveError);
        File.WriteAllBytes(newest, valid);
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(second, () => second.GetRelationships("report@example.com")!.Person.PreferredName == "Automatically delivered" &&
            !second.IsSynchronizing);
        Assert.Null(second.Synchronization.Error);
        Assert.Equal(browsing, second.PeopleNavigation);
        Directory.Move(Local("incoming"), Local("provider-unavailable"));
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(second, () => second.Synchronization.Error is not null && !second.IsSynchronizing);
        Assert.True(second.EditPreferredName("report@example.com", "Local writing during outage"), second.Status);
        Assert.True(second.CanEditLocalWorkspace);
        Assert.Null(second.LocalSaveError);
        Directory.Move(Local("provider-unavailable"), Local("incoming"));
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(second, () => !second.Synchronization.HasUnpublishedChanges && !second.IsSynchronizing);
        Assert.Null(second.Synchronization.Error);
        Deliver("incoming", "outgoing");
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.Equal("Local writing during outage", first.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopening_unpublished_work_resumes_on_the_cadence_without_replaying_mutations(bool alreadyOpen)
    {
        Guid? revision;
        using (var first = Create("first"))
        {
            Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
            Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
            Assert.True(first.EditPreferredName("report@example.com", "Committed before reopen"), first.Status);
            revision = first.Synchronization.LocalRevision;
        }
        var clock = new FakeTimeProvider();
        var core = ApplicationWorkflow.CreateFileBacked();
        if (alreadyOpen) Assert.True(core.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), core.Status);
        using var reopened = new WorkspaceViewModel(core, timeProvider: clock);
        if (!alreadyOpen) Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(revision, reopened.Synchronization.LocalRevision);
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(reopened, () => !reopened.Synchronization.HasUnpublishedChanges && !reopened.IsSynchronizing);
        Assert.Equal(revision, reopened.Synchronization.LocalRevision);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Committed before reopen", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Single(second.GetProfileTimeline("report@example.com")!.Changes);
        reopened.Dispose();
        Assert.True(second.EditFavorite("report@example.com", true), second.Status);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Deliver("incoming", "outgoing");
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(reopened.IsSynchronizing);
        using var reading = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
        Assert.False(reading.GetRelationships("report@example.com")!.Person.IsFavorite);
    }

    [Fact]
    public async Task A_lost_automatic_sync_return_is_visible_and_retry_does_not_replay_committed_writing()
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var first = new WorkspaceViewModel(proxy, timeProvider: clock);
        Assert.True(first.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "One committed edit"), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        var revision = first.Synchronization.LocalRevision;
        boundary.AfterSync = () => throw new IOException("Actual complete publication return was lost.");
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        Assert.Contains("return was lost", first.Synchronization.Error);
        Assert.True(first.CanEditLocalWorkspace);
        Assert.Null(first.LocalSaveError);
        boundary.AfterSync = null;
        clock.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceSignals.WaitForAsync(first, () => !first.IsSynchronizing);
        Assert.Null(first.Synchronization.Error);
        Assert.Equal(revision, first.Synchronization.LocalRevision);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("One committed edit", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Single(second.GetProfileTimeline("report@example.com")!.Changes);
    }

    [Fact]
    public void Explicit_publication_and_fresh_join_transfer_one_identity_and_complete_local_writing()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private writing", "# Exact Markdown")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        var identity = first.Synchronization.WorkspaceId;
        var revision = first.Synchronization.LocalRevision;
        Assert.NotNull(identity);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.False(first.Synchronization.HasUnpublishedChanges);
        Assert.Contains("delivery elsewhere is unknown", first.Synchronization.Summary);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), joinExistingWorkspace: true),
            second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(identity, second.Synchronization.WorkspaceId);
        Assert.Equal(revision, second.Synchronization.LocalRevision);
        Assert.Equal(2, second.People.Count);
        Assert.Equal("# Exact Markdown", Assert.Single(second.GetPersonNotes("report@example.com")).Markdown);
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(identity, reopened.Synchronization.WorkspaceId);
        Assert.Equal(note, Assert.Single(reopened.GetPersonNotes("report@example.com")));
        var replay = reopened.PreviewImport(Initial);
        Assert.True(replay.CanApply, reopened.Status);
        Assert.Contains("no-op", Assert.Single(replay.Changes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clean_continuation_preserves_private_dormant_names_current_paths_photos_and_complete_frozen_history(bool reviewedPhotoImport)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        second.ChangePeopleQuery("Report");
        var navigation = second.PeopleNavigation;
        Assert.True(first.ReorderFavorite("report@example.com", null), first.Status);
        const string manager = "manager@example.com", report = "report@example.com";
        var image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
        var portrait = Local("portrait.png");
        File.WriteAllBytes(portrait, image);
        Assert.True(first.EditPhoto(manager, portrait), first.Status);
        Assert.True(first.BeginProfileEdit(manager), first.Status);
        Assert.True(first.StageProfileTeamName("Private platform"), first.Status);
        Assert.True(first.SaveProfileEdit(), first.Status);
        var team = first.CreateTeamNote(manager, "Former context", "# Frozen manager writing")!;
        Assert.True(first.EditPersonText(manager, PersonTextField.JobTitle, "Changed context"), first.Status);
        Assert.True(Assert.Single(first.GetTeamNotes(manager)).NeedsReview);
        string? importPath = null;
        if (reviewedPhotoImport)
        {
            importPath = Local("reviewed-continuation.json");
            File.WriteAllText(importPath, """
                {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000004",
                 "observedAt":"2026-11-02T17:00:00Z","producer":"Snapshot reviewed photo continuation","people":[
                 {"email":"manager@example.com","department":"Imported observation","photoPath":"portrait.png"},
                 {"email":"report@example.com","managerEmail":null}]}
                """);
            var preview = first.PreviewImportFile(importPath);
            Assert.True(preview.CanApply, first.Status);
            Assert.True(first.ApplyImport(preview.Id), first.Status);
        }
        else Assert.True(first.EditPersonManager(report, null), first.Status);
        var expected = Assert.Single(first.GetHistoricalTeamContexts(report));
        Assert.True(Assert.Single(expected.TeamNotes).NeedsReview);
        Assert.True(first.EditTeamNote(team.Id, "Current writing", "New current Markdown"), first.Status);
        Assert.True(first.EditPhoto(manager, null), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");

        // Even a hash-valid artifact is incomplete without resources retained only by history.
        var latest = Directory.GetFiles(Local("incoming"), "*.oesnapshot").Single(file =>
            Path.GetFileName(file).Contains(first.Synchronization.LocalRevision!.Value.ToString("D")));
        var original = File.ReadAllBytes(latest);
        RewriteSnapshot(latest, data => data["photos"] = new JsonArray());
        Assert.False(second.SyncNow());
        Assert.True(second.IsWorkspaceCurrent);
        Assert.Empty(second.GetHistoricalTeamContexts(report));
        Assert.Null(second.GetPhoto(report));
        Assert.Equal(navigation, second.PeopleNavigation);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        File.WriteAllBytes(latest, original);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(navigation, second.PeopleNavigation);
        Assert.Equal(["manager@example.com", "report@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Private platform", second.GetRelationships(manager)!.Person.TeamName);
        Assert.Empty(second.GetTeamNames(manager));
        Assert.Null(second.GetPhoto(manager));
        Assert.Null(second.GetPhoto(report));
        if (importPath is not null)
        {
            var revision = second.Synchronization.LocalRevision;
            var replay = second.PreviewImportFile(importPath);
            Assert.True(replay.CanApply, second.Status);
            Assert.Contains("no-op", Assert.Single(replay.Changes));
            Assert.True(second.ApplyImport(replay.Id), second.Status);
            Assert.Equal(revision, second.Synchronization.LocalRevision);
            Assert.Null(second.GetPhoto(manager));
        }
        Assert.True(first.EditPhoto(report, portrait), first.Status);
        File.Delete(portrait);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(navigation, second.PeopleNavigation);
        Assert.Equal(image, second.GetPhoto(report)!.Bytes.ToArray());
        var actual = Assert.Single(second.GetHistoricalTeamContexts(report));
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.CapturedAt, actual.CapturedAt);
        Assert.Equal(expected.DisplayProvenance, actual.DisplayProvenance);
        Assert.Equal(expected.TeamNotes, actual.TeamNotes);
        Assert.Null(Assert.Single(actual.ReportingChain).TeamName);
        Assert.NotNull(Assert.Single(actual.ReportingChain).PhotoPath);
        Assert.Equal(first.GetProfileTimeline(manager)!.DisplayChanges, second.GetProfileTimeline(manager)!.DisplayChanges);
        Assert.True(second.EditPersonManager(report, manager), second.Status);
        Assert.Equal("Private platform", Assert.Single(second.GetTeamNames(report)).Name);
        Assert.Equal(manager, Assert.Single(second.GetTeamNames(report)).Owner.Email);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(image, reopened.GetPhoto(report)!.Bytes.ToArray());
        Assert.Equal(expected.TeamNotes, reopened.GetHistoricalTeamContexts(report)[0].TeamNotes);
        Assert.Equal(first.GetTeamNotes(manager), reopened.GetTeamNotes(manager));
        Assert.Equal(["manager@example.com", "report@example.com"], reopened.FavoritePeople.Select(person => person.Email));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("hash")]
    [InlineData("format")]
    [InlineData("identity")]
    [InlineData("ancestry")]
    [InlineData("accepted-evidence")]
    [InlineData("missing-person-field")]
    [InlineData("null-record")]
    [InlineData("missing-order")]
    [InlineData("null-order")]
    [InlineData("object-order")]
    [InlineData("missing-favorite")]
    [InlineData("duplicate-favorite")]
    [InlineData("unknown-favorite")]
    [InlineData("non-favorite")]
    [InlineData("null-favorite")]
    [InlineData("non-string-favorite")]
    [InlineData("legacy-ordered")]
    [InlineData("legacy-null-order")]
    public void Invalid_delivery_keeps_the_last_valid_Workspace_and_explicit_error(string damage)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Retain private writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var originalRevision = second.Synchronization.LocalRevision;
        Assert.True(first.EditFavorite("manager@example.com", false), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "New delivered name"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var latest = Directory.GetFiles(Local("incoming"), "*.oesnapshot").Single(file =>
            Path.GetFileName(file).Contains(first.Synchronization.LocalRevision!.Value.ToString("D")));
        var original = File.ReadAllBytes(latest);
        switch (damage)
        {
            case "truncated": File.WriteAllBytes(latest, original[..(original.Length / 2)]); break;
            case "hash":
                var envelope = JsonNode.Parse(original)!.AsObject();
                envelope["sha256"] = new string('0', 64);
                File.WriteAllText(latest, envelope.ToJsonString());
                break;
            case "format":
                var unsupported = JsonNode.Parse(original)!.AsObject();
                unsupported["version"] = 999;
                File.WriteAllText(latest, unsupported.ToJsonString());
                break;
            default:
                RewriteSnapshot(latest, data =>
                {
                    if (damage == "identity") data["workspaceId"] = Guid.NewGuid().ToString("D");
                    if (damage == "ancestry") data["ancestry"] = new JsonArray(Guid.NewGuid().ToString("D"));
                    if (damage == "accepted-evidence") data["acceptedImports"] = new JsonArray();
                    if (damage == "missing-person-field")
                    {
                        var row = data["people"]![0]!;
                        var person = JsonNode.Parse(row["value"]!.GetValue<string>())!.AsObject();
                        person.Remove("managerEmail");
                        row["value"] = person.ToJsonString();
                    }
                    if (damage == "null-record") data["people"]![0] = null;
                    if (damage == "missing-order") data.Remove("favoriteOrder");
                    if (damage is "null-order" or "legacy-null-order") data["favoriteOrder"] = null;
                    if (damage == "object-order") data["favoriteOrder"] = new JsonObject();
                    if (damage == "missing-favorite") data["favoriteOrder"] = new JsonArray();
                    if (damage == "duplicate-favorite")
                        data["favoriteOrder"] = new JsonArray("report@example.com", "REPORT@example.com");
                    if (damage == "unknown-favorite") data["favoriteOrder"] = new JsonArray("unknown@example.com");
                    if (damage == "non-favorite") data["favoriteOrder"] = new JsonArray("report@example.com", "manager@example.com");
                    if (damage == "null-favorite") data["favoriteOrder"] = new JsonArray((JsonNode?)null);
                    if (damage == "non-string-favorite") data["favoriteOrder"] = new JsonArray(42);
                });
                if (damage is "legacy-ordered" or "legacy-null-order")
                {
                    var legacy = JsonNode.Parse(File.ReadAllBytes(latest))!.AsObject();
                    legacy["version"] = 1;
                    File.WriteAllText(latest, legacy.ToJsonString());
                }
                break;
        }
        var deliveredBytes = Directory.GetFiles(Local("incoming"), "*.oesnapshot").ToDictionary(file => file, File.ReadAllBytes);
        Assert.False(second.SyncNow());
        Assert.NotNull(second.Synchronization.Error);
        Assert.True(second.IsWorkspaceCurrent);
        Assert.Null(second.LocalSaveError);
        Assert.Equal(originalRevision, second.Synchronization.LocalRevision);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Retain private writing", second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        foreach (var (path, bytes) in deliveredBytes) Assert.Equal(bytes, File.ReadAllBytes(path));
        using (var retained = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked()))
        {
            Assert.True(retained.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), retained.Status);
            Assert.Equal(originalRevision, retained.Synchronization.LocalRevision);
            Assert.Equal(["report@example.com", "manager@example.com"], retained.FavoritePeople.Select(person => person.Email));
            Assert.Equal("Retain private writing", retained.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        }
        File.WriteAllBytes(latest, original);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("New delivered name", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(first.Synchronization.LocalRevision, second.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com"], second.FavoritePeople.Select(person => person.Email));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_publication_resumes_after_restart_without_replaying_the_committed_mutation(bool afterPublish)
    {
        var publisher = new SnapshotPublisher { Interrupt = true, AfterPublish = afterPublish };
        Guid? committed;
        using (var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(filePublisher: publisher)))
        {
            Assert.True(app.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), app.Status);
            Assert.True(app.ApplyImport(app.PreviewImport(Initial).Id), app.Status);
            Assert.True(app.ConfigureSynchronizationFolder(Local("outgoing")), app.Synchronization.Error);
            committed = app.Synchronization.LocalRevision;
            Assert.False(app.SyncNow());
            Assert.True(app.Synchronization.HasUnpublishedChanges);
            Assert.Null(app.LocalSaveError);
            var basis = app.GetRelationships("report@example.com")!.Person;
            app.RetainPersonTextDraft(basis, PersonTextField.PreferredName, "Still editable during sync failure");
            Assert.NotNull(app.SavePersonTextDraft(basis, PersonTextField.PreferredName, "Still editable during sync failure"));
            Assert.NotNull(app.Synchronization.Error);
            committed = app.Synchronization.LocalRevision;
        }
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(committed, reopened.Synchronization.LocalRevision);
        Assert.True(reopened.Synchronization.HasUnpublishedChanges);
        Assert.True(reopened.SyncNow(), reopened.Synchronization.Error);
        Assert.False(reopened.Synchronization.HasUnpublishedChanges);
        Assert.Equal(committed, reopened.Synchronization.LocalRevision);
        Assert.Equal("Still editable during sync failure", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Single(reopened.GetProfileTimeline("report@example.com")!.Changes);
    }

    [Theory]
    [InlineData("preferred")]
    [InlineData("profile")]
    [InlineData("note")]
    public async Task Incoming_adoption_cannot_overwrite_a_draft_retained_during_actual_validation(string kind)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var validationStarted = new ManualResetEventSlim();
        using var releaseValidation = new ManualResetEventSlim();
        using var validationCommitting = new ManualResetEventSlim();
        var validation = new ChoiceValidationObserver(validationStarted, releaseValidation, validationCommitting, releaseValidation);
        using var second = Create("second", validation);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var originalRevision = second.Synchronization.LocalRevision;
        Assert.True(first.ReorderFavorite("report@example.com", null), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Incoming"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        if (kind == "profile") Assert.True(second.BeginProfileEdit("report@example.com"), second.Status);
        validation.Armed = 1;
        var synchronizing = Task.Run(second.SyncNow);
        NoteDraft? note = null;
        try
        {
            Assert.True(validationStarted.Wait(TimeSpan.FromSeconds(15)), "Actual snapshot validation never started.");
            Assert.False(validation.PreparationExpired, "The actual validation hold expired before draft retention.");
            Assert.False(synchronizing.IsCompleted);
            Assert.False(second.LocalSave.EditsPaused);
            if (kind == "preferred")
                second.RetainPersonTextDraft(second.GetRelationships("report@example.com")!.Person,
                    PersonTextField.PreferredName, "Retained private name");
            else if (kind == "profile")
                Assert.True(second.StageProfileText(PersonTextField.JobTitle, "Retained private title"), second.Status);
            else
            {
                note = second.BeginNoteDraft(NoteScope.Person, "report@example.com")!;
                second.RetainNoteDraft(note);
            }
        }
        finally { releaseValidation.Set(); }
        Assert.False(await synchronizing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(validation.PreparationExpired);
        Assert.True(validationCommitting.IsSet);
        Assert.Equal(originalRevision, second.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.False(second.CanSafelyClose);
        Assert.True(second.NavigatePerson("manager@example.com"), second.Status);
        if (kind == "preferred")
            Assert.Equal("Retained private name", second.GetPersonTextDraft("report@example.com", PersonTextField.PreferredName)!.Value);
        else if (kind == "profile")
        {
            Assert.True(second.NavigatePerson("report@example.com"), second.Status);
            Assert.Equal("Retained private title", second.ProfileEdit!.Draft.JobTitle);
        }
        else Assert.True(second.HasUnsavedNoteDraft(NoteScope.Person, note!.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_local_commit_during_export_stays_unpublished_and_does_not_change_the_exported_version(bool reviewedImport)
    {
        var publisher = new SnapshotPublisher { Hold = true };
        using var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(filePublisher: publisher));
        Assert.True(app.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), app.Status);
        Assert.True(app.ApplyImport(app.PreviewImport(Initial).Id), app.Status);
        Assert.True(app.ConfigureSynchronizationFolder(Local("outgoing")), app.Synchronization.Error);
        var exporting = app.Synchronization.LocalRevision;
        var sync = Task.Run(app.SyncNow);
        Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)));
        try
        {
            Assert.True(app.NavigatePerson("report@example.com"), app.Status);
            if (reviewedImport)
            {
                var preview = app.PreviewImport("""
                    {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000003",
                     "observedAt":"2026-11-02T17:00:00Z","people":[
                     {"email":"report@example.com","preferredName":"Committed during export"}]}
                    """);
                Assert.True(preview.CanApply, app.Status);
                Assert.True(app.ApplyImport(preview.Id), app.Status);
            }
            else Assert.True(app.EditPreferredName("report@example.com", "Committed during export"), app.Status);
            Assert.NotEqual(exporting, app.Synchronization.LocalRevision);
        }
        finally { publisher.Release.Set(); }
        Assert.True(await sync.WaitAsync(TimeSpan.FromSeconds(10)), app.Synchronization.Error);
        Assert.Equal(exporting, app.Synchronization.PublishedRevision);
        Assert.True(app.Synchronization.HasUnpublishedChanges);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(app.SyncNow(), app.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Committed during export", second.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public void Reordered_duplicates_and_stale_delivery_cannot_roll_back_a_clean_newer_local_version()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var old = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(first.EditPreferredName("report@example.com", "Latest"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        File.Copy(old, Path.Combine(Local("incoming"), "provider conflict duplicate.oesnapshot"));
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var newest = second.Synchronization.LocalRevision;
        foreach (var file in Directory.GetFiles(Local("incoming"), "*.oesnapshot")) File.Delete(file);
        File.Copy(old, Path.Combine(Local("incoming"), "late delivery.oesnapshot"));
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal(newest, second.Synchronization.LocalRevision);
        Assert.Equal("Latest", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.False(second.Synchronization.HasUnpublishedChanges);
    }

    [Fact]
    public async Task Genuine_divergence_preserves_both_complete_versions_and_pauses_new_edits_across_restart()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using (var second = Create("second"))
        {
            Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.True(second.EditPreferredName("report@example.com", "Second private version"), second.Status);
            Assert.True(first.EditPreferredName("report@example.com", "First private version"), first.Status);
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            Assert.False(second.SyncNow());
            Assert.True(second.Synchronization.Diverged);
            Assert.False(second.Compatibility.SupportsOrdinaryEdits);
            Assert.Equal("Second private version", second.GetRelationships("report@example.com")!.Person.PreferredName);
            Assert.True(second.NavigatePerson("manager@example.com"), second.Status);
            Assert.False(second.EditPreferredName("report@example.com", "Must not overwrite"));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(Local("second"), "snapshot-conflicts"), "*.oesnapshot").Length);
        }
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.True(reopened.Synchronization.Diverged);
        Assert.True(reopened.NavigatePerson("report@example.com"), reopened.Status);
        Assert.Equal("Second private version", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.False(reopened.SyncNow());
        var review = reopened.GetWorkspaceVersionReview()!;
        var retained = Directory.GetFiles(Path.Combine(Local("second"), "snapshot-conflicts"), "*.oesnapshot")
            .ToDictionary(file => file, File.ReadAllBytes);
        using var cancel = new CancellationTokenSource();
        var closing = reopened.PrepareForExitAsync(cancel.Token);
        try
        {
            await WorkspaceSignals.WaitForAsync(reopened, () => !reopened.IsSynchronizing);
            Assert.False(closing.IsCompleted);
            Assert.True(reopened.ExitStatus.HasConflict);
            Assert.False(reopened.ExitStatus.CanClose);
            Assert.Equal(review.Id, reopened.GetWorkspaceVersionReview()!.Id);
            foreach (var (file, bytes) in retained) Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        finally
        {
            cancel.Cancel();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    [Fact]
    public void Deliberate_complete_version_selection_retains_the_other_version_for_recovery_after_restart()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport("""
            {"schemaVersion":1,"batchId":"96000000-0000-4000-8000-000000000015",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"other@example.com","displayName":"Other","managerEmail":null}]}
            """).Id), first.Status);
        foreach (var email in new[] { "report@example.com", "manager@example.com", "other@example.com" })
            Assert.True(first.EditFavorite(email, true), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Guid localVersion, incomingVersion;
        var image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
        File.WriteAllBytes(Local("conflict-photo.png"), image);
        HistoricalTeamContext localCapture;
        using (var second = Create("second"))
        {
            Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.True(second.ReorderFavorite("manager@example.com", "report@example.com"), second.Status);
            Assert.True(second.EditPreferredName("report@example.com", "Second complete version"), second.Status);
            Assert.NotNull(second.CreatePersonNote("report@example.com", "Local only", "Preserve all local writing"));
            Assert.True(second.EditPhoto("manager@example.com", Local("conflict-photo.png")), second.Status);
            Assert.NotNull(second.CreateTeamNote("manager@example.com", "Local history", "Frozen unchosen writing"));
            Assert.True(second.EditPersonManager("report@example.com", null), second.Status);
            localCapture = Assert.Single(second.GetHistoricalTeamContexts("report@example.com"));
            localVersion = second.Synchronization.LocalRevision!.Value;
            Assert.True(first.ReorderFavorite("other@example.com", "report@example.com"), first.Status);
            Assert.True(first.EditPreferredName("report@example.com", "First complete version"), first.Status);
            Assert.NotNull(first.CreateTeamNote("manager@example.com", "Incoming only", "Preserve all incoming writing"));
            incomingVersion = first.Synchronization.LocalRevision!.Value;
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            Assert.False(second.SyncNow());
            Assert.Equal(["manager@example.com", "report@example.com", "other@example.com"],
                second.FavoritePeople.Select(person => person.Email));
            Assert.False(second.ReorderFavorite("other@example.com", null));
            var review = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
            Assert.Equal(2, review.Versions.Count);
            Assert.True(second.NavigatePerson("manager@example.com"), second.Status);
            var navigation = second.PeopleNavigation;
            Assert.True(second.ChooseWorkspaceVersion(review.Id, incomingVersion), second.Synchronization.Error);
            Assert.Equal(navigation, second.PeopleNavigation);
            Assert.Equal(["other@example.com", "report@example.com", "manager@example.com"],
                second.FavoritePeople.Select(person => person.Email));
            Assert.False(second.Synchronization.Diverged);
            Assert.True(second.CanEditLocalWorkspace);
            Assert.Equal("First complete version", second.GetRelationships("report@example.com")!.Person.PreferredName);
            Assert.Empty(second.GetPersonNotes("report@example.com"));
            Assert.Null(second.GetPhoto("manager@example.com"));
            Assert.Empty(second.GetHistoricalTeamContexts("report@example.com"));
            Assert.Equal("Preserve all incoming writing", Assert.Single(second.GetTeamNotes("manager@example.com")).Markdown);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            for (var index = 0; index < 3; index++)
            {
                Assert.True(second.EditPersonText("report@example.com", PersonTextField.OfficeNumber, "Routine after resolution " + index), second.Status);
                Assert.True(second.SyncNow(), second.Synchronization.Error);
            }
        }
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(["other@example.com", "report@example.com", "manager@example.com"],
            reopened.FavoritePeople.Select(person => person.Email));
        var recovery = Assert.IsType<WorkspaceVersionReview>(reopened.GetWorkspaceVersionReview());
        Assert.Contains(recovery.Versions, item => item.Revision == localVersion && item.Retained);
        Assert.Contains(recovery.Versions, item => item.Revision == incomingVersion && item.Retained);
        Assert.True(reopened.ChooseWorkspaceVersion(recovery.Id, localVersion), reopened.Synchronization.Error);
        Assert.Equal(["manager@example.com", "report@example.com", "other@example.com"],
            reopened.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Second complete version", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal("Preserve all local writing", Assert.Single(reopened.GetPersonNotes("report@example.com")).Markdown);
        Assert.Equal("Frozen unchosen writing", Assert.Single(reopened.GetTeamNotes("manager@example.com")).Markdown);
        Assert.Equal(image, reopened.GetPhoto("manager@example.com")!.Bytes.ToArray());
        var restoredCapture = Assert.Single(reopened.GetHistoricalTeamContexts("report@example.com"));
        Assert.Equal(localCapture.Id, restoredCapture.Id);
        Assert.Equal(localCapture.TeamNotes, restoredCapture.TeamNotes);
        Assert.Equal(localCapture.DisplayProvenance, restoredCapture.DisplayProvenance);
        Assert.True(reopened.SyncNow(), reopened.Synchronization.Error);
        Deliver("incoming", "outgoing");
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.Equal(["manager@example.com", "report@example.com", "other@example.com"],
            first.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Second complete version", first.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal("Preserve all local writing", Assert.Single(first.GetPersonNotes("report@example.com")).Markdown);
        Assert.Equal(image, first.GetPhoto("manager@example.com")!.Bytes.ToArray());
        Assert.Equal(localCapture.TeamNotes, Assert.Single(first.GetHistoricalTeamContexts("report@example.com")).TeamNotes);
    }

    [Fact]
    public void Arrival_during_the_real_selection_commit_is_retained_and_requires_another_deliberate_choice()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var observer = new SelectionArrivalObserver();
        using var second = Create("second", observer);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.EditPreferredName("report@example.com", "Chosen local complete version"), second.Status);
        var local = second.Synchronization.LocalRevision!.Value;
        Assert.True(first.EditPreferredName("report@example.com", "Initially shown incoming version"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.False(second.SyncNow());
        var review = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.True(first.EditPreferredName("report@example.com", "Unseen later writing"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var arriving = first.Synchronization.LocalRevision!.Value;
        observer.Arrive = () => Deliver("outgoing", "incoming");
        Assert.False(second.ChooseWorkspaceVersion(review.Id, local));
        Assert.True(observer.ObservedCommit);
        Assert.True(second.Synchronization.Diverged);
        Assert.False(second.CanEditLocalWorkspace);
        Assert.True(second.NavigatePerson("manager@example.com"), second.Status);
        var refreshed = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.Contains(refreshed.Versions, item => item.Revision == arriving && item.Retained);
        Assert.False(second.ChooseWorkspaceVersion(review.Id, local));
        Assert.True(second.ChooseWorkspaceVersion(refreshed.Id, arriving), second.Synchronization.Error);
        Assert.Equal("Unseen later writing", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
    }

    private sealed class SelectionArrivalObserver : IWorkspaceFileObserver
    {
        public Action? Arrive;
        public Action? AfterCommit;
        public bool ObservedCommit;
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name == "snapshot.adopt-commit" && phase.Kind == WorkspaceStoragePhaseKind.End)
            {
                var action = AfterCommit;
                AfterCommit = null;
                action?.Invoke();
            }
            if (phase.Name != "snapshot.adopt-commit" || phase.Kind != WorkspaceStoragePhaseKind.Begin || Arrive is not { } arrive)
                return;
            Arrive = null;
            ObservedCommit = true;
            arrive();
        }
    }

    [Fact]
    public void Selection_remains_read_only_across_restart_when_postcommit_arrival_validation_is_unavailable()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var observer = new SelectionArrivalObserver();
        using var second = Create("second", observer);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.EditPreferredName("report@example.com", "Selected local version"), second.Status);
        var local = second.Synchronization.LocalRevision!.Value;
        Assert.True(first.EditPreferredName("report@example.com", "Other complete version"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.False(second.SyncNow());
        var review = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        FileStream? held = null;
        observer.AfterCommit = () => held = new FileStream(
            Directory.GetFiles(Local("incoming"), "*.oesnapshot").Single(path =>
                path.Contains(first.Synchronization.LocalRevision!.Value.ToString("D"))),
            FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            Assert.False(second.ChooseWorkspaceVersion(review.Id, local));
            Assert.NotNull(held);
            Assert.True(second.Synchronization.Diverged);
            Assert.False(second.CanEditLocalWorkspace);
            Assert.Equal("Selected local version", second.GetRelationships("report@example.com")!.Person.PreferredName);
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
            Assert.True(reopened.Synchronization.Diverged);
            Assert.False(reopened.CanEditLocalWorkspace);
            Assert.Equal("Selected local version", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        }
        finally { held?.Dispose(); }
        var current = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.True(second.ChooseWorkspaceVersion(current.Id, second.Synchronization.LocalRevision!.Value), second.Synchronization.Error);
        Assert.True(second.CanEditLocalWorkspace);
    }

    [Fact]
    public async Task Held_completed_retirement_Delete_callback_does_not_block_local_saving_or_publish_its_newer_head()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var observer = new CompletedRetirementObserver(Local("outgoing"), entered, release);
        using var first = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        var oldest = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        Assert.True(first.EditPreferredName("report@example.com", "Previous published state"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        var previous = first.Synchronization.LocalRevision;
        Assert.True(first.EditPreferredName("report@example.com", "Latest exported state"), first.Status);
        var exported = first.Synchronization.LocalRevision;
        var basis = first.BeginNoteDraft(NoteScope.Person, "report@example.com")!;
        observer.Armed = true;
        var publishing = Task.Run(first.SyncNow);
        Task<NoteDraft?>? saving = null;
        bool published;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)), "Cleanup never reached its completed provider Delete callback.");
            Assert.False(File.Exists(oldest));
            Assert.NotNull(observer.CompletedDeletion);
            Assert.False(File.Exists(observer.CompletedDeletion));
            saving = Task.Run(() => first.SaveNoteDraft(basis, "Local owner note", "Durable during a completed-effect callback hold"));
            Assert.NotNull(await saving.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.False(release.IsSet);
            Assert.False(publishing.IsCompleted);
            using var independent = ApplicationWorkflow.CreateFileBacked();
            Assert.True(independent.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.Equal("Durable during a completed-effect callback hold",
                independent.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!.Markdown);
            Assert.NotEqual(exported, independent.Synchronization.LocalRevision);
            Assert.Equal(exported, independent.Synchronization.PublishedRevision);
        }
        finally
        {
            release.Set();
            if (saving is not null) await saving.WaitAsync(TimeSpan.FromSeconds(10));
            published = await publishing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.True(published, first.Synchronization.Error);
        Assert.Equal(exported, first.Synchronization.PublishedRevision);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
        var remaining = Directory.GetFiles(Local("outgoing"), "*.oesnapshot");
        Assert.Equal(2, remaining.Length);
        Assert.Contains(remaining, file => file.Contains(previous!.Value.ToString("D")));
        Assert.Contains(remaining, file => file.Contains(exported!.Value.ToString("D")));
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Durable during a completed-effect callback hold",
            reopened.BeginNoteDraft(NoteScope.Person, basis.OwnerEmail, basis.Id)!.Markdown);
    }

    [Theory]
    [InlineData("workspace-path")]
    [InlineData("workspace-identity")]
    [InlineData("configuration")]
    [InlineData("inventory")]
    [InlineData("provider-replacement")]
    public async Task Completed_retirement_callback_preserves_provider_replacements_and_fences_local_inventory_changes(string change)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var observer = new CompletedRetirementObserver(Local("outgoing"), entered, release);
        using var first = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        Assert.True(first.OpenWorkspace(Local("first")), first.Status);
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        var oldest = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        var expectedHash = JsonNode.Parse(File.ReadAllBytes(oldest))!["sha256"]!.GetValue<string>();
        Assert.True(first.EditPreferredName("report@example.com", "Previous"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Current"), first.Status);
        var replacement = System.Text.Encoding.UTF8.GetBytes("Uninventoried provider bytes arriving after completed Delete");
        observer.Armed = true;
        var publishing = Task.Run(first.SyncNow);
        Task? changing = null;
        bool published;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)), "Cleanup never reached its completed provider Delete callback.");
            Assert.False(File.Exists(oldest));
            Assert.Equal(expectedHash, ReadInventoryHash());
            changing = Task.Run(() =>
            {
                if (change == "workspace-path")
                    Assert.True(first.OpenWorkspace(Local("other")), first.Status);
                else if (change == "configuration")
                {
                    using var sibling = ApplicationWorkflow.CreateFileBacked();
                    Assert.True(sibling.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), sibling.Status);
                    Assert.True(sibling.ConfigureSynchronizationFolder(Local("other-provider")), sibling.Status);
                }
                else if (change == "provider-replacement")
                    File.WriteAllBytes(oldest, replacement);
                else
                {
                    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(Local("first"), "workspace.sqlite"),
                        Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1
                    }.ToString());
                    connection.Open();
                    using var command = connection.CreateCommand();
                    if (change == "workspace-identity")
                        command.CommandText = "UPDATE workspace SET identity='96000000-0000-4000-8000-000000000098';";
                    else
                    {
                        expectedHash = (expectedHash[0] == 'A' ? "B" : "A") + expectedHash[1..];
                        command.CommandText = "UPDATE snapshot_inventory SET hash=$hash WHERE folder=$folder AND name=$name;";
                        command.Parameters.AddWithValue("$hash", expectedHash);
                        command.Parameters.AddWithValue("$folder", Local("outgoing"));
                        command.Parameters.AddWithValue("$name", Path.GetFileName(oldest));
                    }
                    Assert.Equal(1, command.ExecuteNonQuery());
                }
            });
            await changing.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(release.IsSet);
            Assert.False(publishing.IsCompleted);
        }
        finally
        {
            release.Set();
            if (changing is not null) await changing.WaitAsync(TimeSpan.FromSeconds(10));
            published = await publishing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        if (change == "provider-replacement")
        {
            Assert.True(published, first.Synchronization.Error);
            Assert.Equal(replacement, File.ReadAllBytes(oldest));
            Assert.Null(ReadInventoryHash());
        }
        else
        {
            Assert.False(published);
            Assert.Equal(expectedHash, ReadInventoryHash());
            if (change == "workspace-path")
            {
                Assert.Empty(first.People);
                Assert.Null(first.Synchronization.Folder);
            }
        }

        string? ReadInventoryHash()
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(Local("first"), "workspace.sqlite"),
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT hash FROM snapshot_inventory WHERE folder=$folder AND name=$name;";
            command.Parameters.AddWithValue("$folder", Local("outgoing"));
            command.Parameters.AddWithValue("$name", Path.GetFileName(oldest));
            return command.ExecuteScalar() as string;
        }
    }

    [Fact]
    public void Routine_retention_keeps_two_complete_versions_without_pruning_resources_history_or_provider_files()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
        File.WriteAllBytes(Local("retained.png"), image);
        Assert.True(first.EditPhoto("manager@example.com", Local("retained.png")), first.Status);
        var note = first.CreateTeamNote("manager@example.com", "Captured", "# Original frozen writing")!;
        Assert.True(first.EditPersonManager("report@example.com", null), first.Status);
        var capture = Assert.Single(first.GetHistoricalTeamContexts("report@example.com"));
        Assert.True(first.EditTeamNote(note.Id, "Current", "Current writing"), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        var original = Assert.Single(Directory.GetFiles(Local("outgoing"), "*.oesnapshot"));
        var providerCopy = Path.Combine(Local("outgoing"), "provider conflict copy.oesnapshot");
        File.Copy(original, providerCopy);
        var providerBytes = File.ReadAllBytes(providerCopy);
        File.WriteAllText(Path.Combine(Local("outgoing"), "provider notes.txt"), "Do not remove unknown data");
        File.WriteAllText(Path.Combine(Local("outgoing"), ".unknown.pending"), "Unknown interrupted provider bytes");
        Guid? previous = null;
        for (var index = 0; index < 5; index++)
        {
            previous = first.Synchronization.LocalRevision;
            Assert.True(first.EditPreferredName("report@example.com", "Routine " + index), first.Status);
            Assert.True(first.SyncNow(), first.Synchronization.Error);
        }
        var owned = Directory.GetFiles(Local("outgoing"), "*.oesnapshot").Where(file => file != providerCopy).ToArray();
        Assert.Equal(2, owned.Length);
        Assert.Contains(owned, file => file.Contains(previous!.Value.ToString("D")));
        Assert.Contains(owned, file => file.Contains(first.Synchronization.LocalRevision!.Value.ToString("D")));
        Assert.Equal(providerBytes, File.ReadAllBytes(providerCopy));
        Assert.Equal("Do not remove unknown data", File.ReadAllText(Path.Combine(Local("outgoing"), "provider notes.txt")));
        Assert.Equal("Unknown interrupted provider bytes", File.ReadAllText(Path.Combine(Local("outgoing"), ".unknown.pending")));
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Routine 4", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal(image, reopened.GetPhoto("manager@example.com")!.Bytes.ToArray());
        var actual = Assert.Single(reopened.GetHistoricalTeamContexts("report@example.com"));
        Assert.Equal(capture.Id, actual.Id);
        Assert.Equal(capture.TeamNotes, actual.TeamNotes);
        Assert.Equal(capture.DisplayProvenance, actual.DisplayProvenance);
        Assert.Equal(first.GetProfileTimeline("report@example.com")!.DisplayChanges,
            reopened.GetProfileTimeline("report@example.com")!.DisplayChanges);
        Assert.Contains("no-op", Assert.Single(reopened.PreviewImport(Initial).Changes));
    }

    [Fact]
    public void Only_an_explicit_fresh_deletion_removes_retained_recovery_not_current_data_or_provider_copies()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.EditPreferredName("report@example.com", "Kept local writing"), second.Status);
        var local = second.Synchronization.LocalRevision!.Value;
        Assert.True(first.EditPreferredName("report@example.com", "Explicitly deleted recovery"), first.Status);
        var incoming = first.Synchronization.LocalRevision!.Value;
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        Assert.False(second.SyncNow());
        var conflict = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.False(second.DeleteRetainedWorkspaceVersion(conflict.Id, incoming));
        Assert.True(second.ChooseWorkspaceVersion(conflict.Id, local), second.Synchronization.Error);
        Assert.False(second.DeleteRetainedWorkspaceVersion(conflict.Id, incoming));
        var recovery = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        var current = second.Synchronization.LocalRevision;
        Assert.False(second.DeleteRetainedWorkspaceVersion(recovery.Id, current!.Value));
        Assert.True(second.DeleteRetainedWorkspaceVersion(recovery.Id, incoming), second.Synchronization.Error);
        var after = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.DoesNotContain(after.Versions, item => item.Revision == incoming && item.Retained);
        Assert.Contains(after.Versions, item => item.Revision == local && item.Retained);
        Assert.Equal(current, second.Synchronization.LocalRevision);
        Assert.Equal("Kept local writing", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
    }

    [Theory]
    [InlineData(NoteScope.Person, false)]
    [InlineData(NoteScope.Team, false)]
    [InlineData(NoteScope.Person, true)]
    [InlineData(NoteScope.Team, true)]
    public async Task Whole_version_choice_cannot_bypass_an_accepted_note_handoff_or_unknown_outcome_with_newer_writing(
        NoteScope scope, bool loseAcknowledgment)
    {
        var clock = new FakeTimeProvider();
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Team ? "manager@example.com" : "report@example.com";
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!, "Exact owner", "Original note")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var second = new WorkspaceViewModel(proxy, timeProvider: clock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        Assert.True(second.OpenOwnedNote(scope, note.Id, editing: true), second.Status);
        var returned = new TaskCompletionSource<NoteDraft?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handedOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        long requestedAt = 0;
        long calledAt = 0, returnedAt = 0;
        boundary.BeforeNoteSave = () => Interlocked.CompareExchange(ref calledAt, Stopwatch.GetTimestamp(), 0);
        boundary.AfterNoteSave = accepted =>
        {
            if (Interlocked.CompareExchange(ref returnedAt, Stopwatch.GetTimestamp(), 0) != 0) return;
            returned.SetResult(accepted);
            if (accepted is null) return;
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new IOException("Controlled selection handoff expired.");
            if (loseAcknowledgment) throw new IOException("Controlled loss of actual committed note acknowledgment.");
        };
        second.WorkspaceChanged += (_, _) =>
        {
            if (returned.Task.IsCompleted && second.GetRetainedNoteDraft(scope, note.Id) is not { IsSaving: true })
                handedOff.TrySetResult();
        };
        string Observation() => "HANDOFF-OBSERVATION " + JsonSerializer.Serialize(new
        {
            scope, loseAcknowledgment, requestedAt, calledAt = Interlocked.Read(ref calledAt),
            returnedAt = Interlocked.Read(ref returnedAt), timestampFrequency = Stopwatch.Frequency,
            elapsedMs = Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds,
            save = second.LocalSave, coreSave = boundary.Inner.LocalSave,
            second.Status, coreStatus = boundary.Inner.Status,
            saving = second.GetRetainedNoteDraft(scope, note.Id)?.IsSaving
        });
        requestedAt = Stopwatch.GetTimestamp();
        second.UpdateNoteDraft(scope, note.Id, note.Title, "Actual committed note before acknowledgment");
        var initial = Assert.IsType<RetainedNoteDraft>(second.GetRetainedNoteDraft(scope, note.Id));
        Assert.Equal("Actual committed note before acknowledgment", initial.Markdown);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        NoteDraft? accepted = null;
        try
        {
            try { accepted = await returned.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { Assert.Fail("The public save did not return within the existing five-second entry bound. " + Observation()); }
            Assert.True(accepted is not null, "The public save returned a refusal, not an accepted note. " + Observation());
            Assert.Equal(LocalSavePhase.Pending, second.LocalSave.Phase);
            Assert.Equal("Actual committed note before acknowledgment", accepted!.Markdown);
            second.UpdateNoteDraft(scope, note.Id, note.Title, "Newer exact owner writing");
            var admitted = Assert.IsType<RetainedNoteDraft>(second.GetRetainedNoteDraft(scope, note.Id));
            Assert.Equal("Newer exact owner writing", admitted.Markdown);
            Assert.Same(initial.Basis, admitted.Basis);
            Assert.True(admitted.IsSaving, Observation());
            Assert.True(first.EditPreferredName("report@example.com", "Divergent other computer"), first.Status);
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            Assert.False(second.SyncNow());
            var review = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
            Assert.False(second.ChooseWorkspaceVersion(review.Id, first.Synchronization.LocalRevision!.Value));
            var draft = Assert.IsType<RetainedNoteDraft>(second.GetRetainedNoteDraft(scope, note.Id));
            Assert.True(draft.IsSaving);
            Assert.Equal(owner, draft.Basis.OwnerEmail);
            Assert.Equal("Newer exact owner writing", draft.Markdown);
            Assert.True(second.NavigatePerson(scope == NoteScope.Team ? "report@example.com" : "manager@example.com"), second.Status);
        }
        finally
        {
            release.Set();
            try { await handedOff.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { Assert.Fail("The released public save did not finish its view-model handoff. " + Observation()); }
            boundary.BeforeNoteSave = null;
            boundary.AfterNoteSave = null;
        }
        Assert.False(await second.FlushNoteDraftsAsync());
        var retained = Assert.IsType<RetainedNoteDraft>(second.GetRetainedNoteDraft(scope, note.Id));
        Assert.Same(loseAcknowledgment ? initial.Basis : accepted, retained.Basis);
        Assert.Equal(note.Id, retained.Basis.Id);
        Assert.Equal(owner, retained.Basis.OwnerEmail);
        if (loseAcknowledgment)
        {
            Assert.Equal(LocalSavePhase.Indeterminate, second.LocalSave.Phase);
            Assert.True(second.LocalSave.HasUnresolvedOutcome);
        }
        var currentReview = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.False(second.ChooseWorkspaceVersion(currentReview.Id, first.Synchronization.LocalRevision!.Value));
        Assert.Equal("Newer exact owner writing", second.GetRetainedNoteDraft(scope, note.Id)!.Markdown);
        Assert.False(second.CanSafelyClose);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Actual committed note before acknowledgment", reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task Stalled_accepted_note_return_refuses_later_input_without_misreporting_it_as_retained_writing(NoteScope scope)
    {
        var clock = new FakeTimeProvider();
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var app = new WorkspaceViewModel(proxy, timeProvider: clock);
        Assert.True(app.OpenWorkspace(Local("stalled-input"), WorkspaceOpenMode.OpenOrCreate), app.Status);
        Assert.True(app.ApplyImport(app.PreviewImport(Initial).Id), app.Status);
        var owner = scope == NoteScope.Team ? "manager@example.com" : "report@example.com";
        var note = app.SaveNoteDraft(app.BeginNoteDraft(scope, owner)!, "Exact stalled owner", "Original note")!;
        Assert.True(app.NavigatePerson(owner), app.Status);
        Assert.True(app.OpenOwnedNote(scope, note.Id, editing: true), app.Status);
        var returned = new TaskCompletionSource<NoteDraft?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handedOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        boundary.AfterNoteSave = accepted =>
        {
            returned.SetResult(accepted);
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled stalled-return handoff expired.");
        };
        app.WorkspaceChanged += (_, _) =>
        {
            if (returned.Task.IsCompleted && app.GetRetainedNoteDraft(scope, note.Id) is not { IsSaving: true })
                handedOff.TrySetResult();
        };
        app.UpdateNoteDraft(scope, note.Id, note.Title, "Committed before the request stalled");
        clock.Advance(TimeSpan.FromMilliseconds(250));
        try
        {
            Assert.NotNull(await returned.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            var basis = app.GetRetainedNoteDraft(scope, note.Id)!.Basis;
            clock.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(LocalSavePhase.Stalled, app.LocalSave.Phase);
            app.UpdateNoteDraft(scope, note.Id, note.Title, "Input attempted only after editing paused");
            var refused = Assert.IsType<RetainedNoteDraft>(app.GetRetainedNoteDraft(scope, note.Id));
            Assert.Same(basis, refused.Basis);
            Assert.Equal(note.Id, refused.Basis.Id);
            Assert.Equal(owner, refused.Basis.OwnerEmail);
            Assert.Equal("Committed before the request stalled", refused.Markdown);
            Assert.Contains("Editing paused", app.Status);
            Assert.True(refused.IsSaving);
            Assert.False(app.CanSafelyClose);
        }
        finally
        {
            release.Set();
            await handedOff.Task.WaitAsync(TimeSpan.FromSeconds(15));
            boundary.AfterNoteSave = null;
        }
        Assert.True(await app.FlushNoteDraftsAsync(), app.Status);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("stalled-input"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Committed before the request stalled", reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
    }

    [Theory]
    [InlineData(NoteScope.Person)]
    [InlineData(NoteScope.Team)]
    public async Task A_clean_admitted_choice_refuses_a_later_unknown_committed_child_until_reconciliation_and_fresh_review(NoteScope scope)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Team ? "manager@example.com" : "report@example.com";
        var photo = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/jP8P8/AAb+Av4jsC+eAAAAAElFTkSuQmCC");
        File.WriteAllBytes(Local("choice-owner.png"), photo);
        Assert.True(first.EditPhoto(owner, Local("choice-owner.png")), first.Status);
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!, "Exact choice owner", "Original complete note")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var preparing = new ManualResetEventSlim();
        using var prepared = new ManualResetEventSlim();
        using var committing = new ManualResetEventSlim();
        using var releaseValidation = new ManualResetEventSlim();
        var observer = new ChoiceValidationObserver(preparing, prepared, committing, releaseValidation);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        var saveClock = new FakeTimeProvider();
        using var second = new WorkspaceViewModel(proxy, timeProvider: saveClock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        Assert.True(second.OpenOwnedNote(scope, note.Id, editing: true), second.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Deliberately selected incoming version"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var review = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        var incoming = first.Synchronization.LocalRevision!.Value;
        Assert.True(second.CanSafelyClose);
        Assert.False(second.LocalSave.HasUnresolvedOutcome);
        observer.Armed = 1;
        var choosing = Task.Run(() => second.ChooseWorkspaceVersion(review.Id, incoming));
        Guid? committedChild = null;
        try
        {
            Assert.True(preparing.Wait(TimeSpan.FromSeconds(15)), "The actual choice review never prepared its isolated validation store.");
            var candidate = Assert.Single(Directory.GetDirectories(Local("second"), "snapshot-*"),
                path => File.Exists(Path.Combine(path, "workspace.sqlite")));
            prepared.Set();
            Assert.True(committing.Wait(TimeSpan.FromSeconds(15)), "Actual choice validation never reached its held SQLite Commit.");
            boundary.AfterSave = () => throw new IOException("Actual note commit returned after choice admission, but its acknowledgment was lost.");
            second.UpdateNoteDraft(scope, note.Id, note.Title, "Committed child after clean choice admission");
            saveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WorkspaceSignals.WaitForAsync(second, () => second.GetRetainedNoteDraft(scope, note.Id) is { IsSaving: false } &&
                second.LocalSave.Phase == LocalSavePhase.Indeterminate);
            committedChild = second.Synchronization.LocalRevision;
            Assert.NotEqual(review.LocalRevision, committedChild);
            using (var reading = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reading.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reading.Status);
                Assert.Equal(committedChild, reading.Synchronization.LocalRevision);
                Assert.Equal("Committed child after clean choice admission", reading.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            }
            second.DiscardUnsavedChanges(note.Id);
            Assert.Null(second.GetRetainedNoteDraft(scope, note.Id));
            Assert.True(second.LocalSave.HasUnresolvedOutcome);
            Assert.False(second.CanSafelyClose);
            Assert.True(observer.CommitActive && !choosing.IsCompleted && !observer.PreparationExpired &&
                !releaseValidation.IsSet && File.Exists(Path.Combine(candidate, "workspace.sqlite")),
                "The same actual validation Commit must remain held through the lost return and explicit buffer discard.");
        }
        finally
        {
            prepared.Set();
            releaseValidation.Set();
            boundary.AfterSave = null;
            await choosing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(await choosing);
        Assert.Equal(committedChild, second.Synchronization.LocalRevision);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.LocalSave.HasUnresolvedOutcome);
        Assert.False(second.ChooseWorkspaceVersion(review.Id, incoming));
        Assert.Equal(committedChild, second.Synchronization.LocalRevision);
        Assert.True(second.ReconcileLocalSaves(), second.Status);
        Assert.False(second.LocalSave.HasUnresolvedOutcome);
        // The later commit invalidates the shown review independently of the unknown-outcome lease.
        Assert.False(second.ChooseWorkspaceVersion(review.Id, incoming));
        var fresh = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.Contains(fresh.Versions, version => version.Revision == committedChild && version.Retained);
        Assert.True(second.ChooseWorkspaceVersion(fresh.Id, incoming), second.Synchronization.Error);
        Assert.Equal("Deliberately selected incoming version", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal("Original complete note", second.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        var recovery = Assert.IsType<WorkspaceVersionReview>(second.GetWorkspaceVersionReview());
        Assert.Contains(recovery.Versions, version => version.Revision == committedChild && version.Retained);
        Assert.True(second.ChooseWorkspaceVersion(recovery.Id, committedChild!.Value), second.Synchronization.Error);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Committed child after clean choice admission", reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        Assert.Equal(photo, reopened.GetPhoto(owner)!.Bytes.ToArray());
        Assert.Null(reopened.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    private sealed class ChoiceValidationObserver(ManualResetEventSlim preparing, ManualResetEventSlim prepared,
        ManualResetEventSlim committing, ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public int Armed;
        public long PreparationStarted;
        public volatile bool CommitActive, PreparationExpired;
        private bool observingCommit;
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name == "snapshot.validate-write" && phase.Kind == WorkspaceStoragePhaseKind.Begin &&
                Interlocked.Exchange(ref Armed, 0) != 0)
            {
                observingCommit = true;
                PreparationStarted = Stopwatch.GetTimestamp();
                preparing.Set();
                PreparationExpired = !prepared.Wait(TimeSpan.FromSeconds(15));
            }
            if (!observingCommit || phase.Name != "snapshot.validate-commit") return;
            CommitActive = phase.Kind == WorkspaceStoragePhaseKind.Begin;
            if (CommitActive)
            {
                committing.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The owning choice test did not release its actual validation Commit.");
            }
            else observingCommit = false;
        }
    }

    [Fact]
    public void Adoption_preserves_the_previous_known_good_complete_version_even_if_the_provider_removed_its_export()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var previous = second.Synchronization.LocalRevision!.Value;
        Assert.True(first.EditPreferredName("report@example.com", "Only delivered continuation"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        foreach (var file in Directory.GetFiles(Local("incoming"), "*.oesnapshot")) File.Delete(file);
        var latest = Directory.GetFiles(Local("outgoing"), "*.oesnapshot").Single(file =>
            file.Contains(first.Synchronization.LocalRevision!.Value.ToString("D")));
        File.Copy(latest, Path.Combine(Local("incoming"), Path.GetFileName(latest)));
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var retained = Directory.GetFiles(Local("incoming"), "*.oesnapshot");
        Assert.Equal(2, retained.Length);
        Assert.Contains(retained, file => file.Contains(previous.ToString("D")));
        Assert.Equal("Only delivered continuation", second.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public void Fresh_join_intent_does_not_authorize_overwriting_a_later_commit_from_another_local_client()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        var seedIdentity = second.Synchronization.WorkspaceId;
        using (var independent = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.True(independent.ApplyImport(independent.PreviewImport(Initial).Id), independent.Status);
            Assert.True(independent.EditPreferredName("report@example.com", "New independent local commit"), independent.Status);
        }
        Assert.False(second.SyncNow());
        Assert.Equal(seedIdentity, second.Synchronization.WorkspaceId);
        Assert.Equal("New independent local commit", second.GetRelationships("report@example.com")!.Person.PreferredName);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(seedIdentity, reopened.Synchronization.WorkspaceId);
        Assert.Equal("New independent local commit", reopened.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    [Fact]
    public void Actual_folder_unavailability_does_not_pause_local_writing_and_latest_publication_resumes()
    {
        using var app = Create("first");
        Assert.True(app.ApplyImport(app.PreviewImport(Initial).Id), app.Status);
        Assert.True(app.EditFavorite("report@example.com", true), app.Status);
        Assert.True(app.EditFavorite("manager@example.com", true), app.Status);
        Assert.True(app.ConfigureSynchronizationFolder(Local("outgoing")), app.Synchronization.Error);
        Assert.True(app.SyncNow(), app.Synchronization.Error);
        Directory.Move(Local("outgoing"), Local("provider-unavailable"));
        Assert.False(app.SyncNow());
        Assert.NotNull(app.Synchronization.Error);
        Assert.Equal(WorkspaceSynchronizationPhase.Idle, app.Synchronization.Phase);
        Assert.True(app.ReorderFavorite("manager@example.com", "report@example.com"), app.Status);
        var basis = app.GetRelationships("report@example.com")!.Person;
        app.RetainPersonTextDraft(basis, PersonTextField.PreferredName, "Durable while provider is unavailable");
        Assert.NotNull(app.SavePersonTextDraft(basis, PersonTextField.PreferredName, "Durable while provider is unavailable"));
        var note = app.CreatePersonNote("report@example.com", "Independent local note", "Writing does not require the provider")!;
        Assert.NotNull(app.Synchronization.Error);
        Assert.Null(app.LocalSaveError);
        Assert.True(app.IsWorkspaceCurrent);
        Assert.True(app.Synchronization.HasUnpublishedChanges);
        var committed = app.Synchronization.LocalRevision;
        using (var reading = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(reading.OpenWorkspace(Local("first"), WorkspaceOpenMode.ExistingOnly), reading.Status);
            Assert.Equal(["manager@example.com", "report@example.com"], reading.FavoritePeople.Select(person => person.Email));
            Assert.Equal("Durable while provider is unavailable", reading.GetRelationships("report@example.com")!.Person.PreferredName);
            Assert.Equal(note, Assert.Single(reading.GetPersonNotes("report@example.com")));
            Assert.True(reading.Synchronization.HasUnpublishedChanges);
        }
        Directory.Move(Local("provider-unavailable"), Local("outgoing"));
        Assert.True(app.SyncNow(), app.Synchronization.Error);
        Assert.Null(app.Synchronization.Error);
        Assert.Equal(committed, app.Synchronization.PublishedRevision);
        Assert.False(app.Synchronization.HasUnpublishedChanges);
    }

    [Theory]
    [InlineData(NoteScope.Person, false)]
    [InlineData(NoteScope.Team, false)]
    [InlineData(NoteScope.Person, true)]
    [InlineData(NoteScope.Team, true)]
    public async Task Published_note_commit_with_an_unacknowledged_newer_generation_still_blocks_incoming_adoption(NoteScope scope, bool automatic)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!, "Private writing", "Original committed writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var saveClock = new FakeTimeProvider();
        var syncClock = new FakeTimeProvider();
        using var second = new WorkspaceViewModel(proxy, timeProvider: saveClock, synchronizationTimeProvider: syncClock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        Assert.True(second.OpenOwnedNote(scope, note.Id, editing: true), second.Status);
        using var committed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        boundary.AfterSave = () =>
        {
            committed.Set();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new IOException("Controlled accepted-return wait expired.");
        };
        second.UpdateNoteDraft(scope, note.Id, note.Title, "Submitted committed writing");
        saveClock.Advance(TimeSpan.FromMilliseconds(250));
        try
        {
            Assert.True(committed.Wait(TimeSpan.FromSeconds(15)), "Real note commit never reached its accepted-return boundary.");
            second.UpdateNoteDraft(scope, note.Id, note.Title, "Newer retained writing before acknowledgment");
            using (var independent = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
                Assert.True(independent.SyncNow(), independent.Synchronization.Error);
            }
            Deliver("incoming", "outgoing");
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Assert.NotNull(first.SaveNoteDraft(first.BeginNoteDraft(scope, owner, note.Id)!, note.Title, "Incoming subsequent version"));
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            if (automatic)
            {
                syncClock.Advance(TimeSpan.FromSeconds(60));
                await WorkspaceSignals.WaitForAsync(second, () => second.Synchronization.Error is not null && !second.IsSynchronizing);
            }
            else Assert.False(second.SyncNow());
            Assert.Equal("Submitted committed writing", second.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            Assert.Equal("Newer retained writing before acknowledgment",
                second.GetRetainedNoteDraft(scope, note.Id)!.Markdown);
        }
        finally { boundary.AfterSave = null; release.Set(); }
        Assert.True(await second.FlushNoteDraftsAsync(), second.Status);
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal("Newer retained writing before acknowledgment", reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("person-note")]
    [InlineData("team-note")]
    public async Task A_real_held_adoption_commit_cannot_block_browsing_or_discard_a_later_draft(string kind)
    {
        using var installing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var scope = kind == "team-note" ? NoteScope.Team : NoteScope.Person;
        var owner = kind == "team-note" ? "manager@example.com" : "report@example.com";
        var original = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!, "Exact owner note", "Original committed note")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var observer = new SnapshotPhaseObserver(installing, release);
        using var second = Create("second", observer);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        if (kind == "profile") Assert.True(second.BeginProfileEdit(owner), second.Status);
        else Assert.True(second.OpenOwnedNote(scope, original.Id, editing: true), second.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Incoming before later draft"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        installing.Reset();
        observer.Armed = true;
        var sync = Task.Run(second.SyncNow);
        var stillInstalling = false;
        NoteDraft? retainedBasis = null;
        try
        {
            Assert.True(installing.Wait(TimeSpan.FromSeconds(15)), "Actual adoption never reached its sealed local commit boundary.");
            await Task.Run(() =>
            {
                if (kind == "profile")
                    Assert.True(second.StageProfileText(PersonTextField.JobTitle, "Later private draft"), second.Status);
                else
                {
                    second.UpdateNoteDraft(scope, original.Id, original.Title, "Later exact owner writing");
                    retainedBasis = second.GetRetainedNoteDraft(scope, original.Id)!.Basis;
                    Assert.Equal(owner, retainedBasis.OwnerEmail);
                    Assert.Equal("Original committed note", retainedBasis.Markdown);
                }
                Assert.True(second.NavigatePerson(owner == "report@example.com" ? "manager@example.com" : "report@example.com"), second.Status);
            }).WaitAsync(TimeSpan.FromSeconds(15));
            stillInstalling = !sync.IsCompleted && second.Synchronization.Error is null;
            if (retainedBasis is not null)
                Assert.Same(retainedBasis, second.GetRetainedNoteDraft(scope, original.Id)!.Basis);
        }
        finally { release.Set(); }
        var synchronized = await sync.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(stillInstalling, "Browsing/draft admission waited for the held adoption to finish or fail.");
        Assert.True(synchronized, second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        Assert.Equal("Incoming before later draft", second.GetRelationships("report@example.com")!.Person.PreferredName);
        if (kind == "profile")
        {
            Assert.Equal("Later private draft", second.ProfileEdit!.Draft.JobTitle);
            Assert.False(second.CanSafelyClose);
        }
        else
        {
            Assert.True(await second.FlushNoteDraftsAsync(), second.Status);
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
            Assert.Equal("Later exact owner writing", reopened.BeginNoteDraft(scope, owner, original.Id)!.Markdown);
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Deliver("incoming", "outgoing");
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Assert.Equal("Later exact owner writing", first.BeginNoteDraft(scope, owner, original.Id)!.Markdown);
        }
    }

    private sealed class SnapshotPhaseObserver(ManualResetEventSlim committing, ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public bool Armed;
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (Armed && phase.Name == "snapshot.adopt-commit" && phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                committing.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The owning adoption test did not release its actual transaction.");
            }
        }
    }

    [Theory]
    [InlineData(NoteScope.Person, false)]
    [InlineData(NoteScope.Person, true)]
    [InlineData(NoteScope.Team, false)]
    [InlineData(NoteScope.Team, true)]
    public async Task Unknown_note_reconciliation_does_not_block_browsing_behind_snapshot_IO_or_lose_the_latest_generation(
        NoteScope scope, bool newerGeneration)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var owner = scope == NoteScope.Person ? "report@example.com" : "manager@example.com";
        var note = first.SaveNoteDraft(first.BeginNoteDraft(scope, owner)!, "Exact recovery owner", "Original committed writing")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var readEntered = new ManualResetEventSlim();
        using var releaseRead = new ManualResetEventSlim();
        var observer = new SnapshotReadObserver(readEntered, releaseRead);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        using var second = new WorkspaceViewModel(proxy);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson(owner), second.Status);
        Assert.True(second.OpenOwnedNote(scope, note.Id, editing: true), second.Status);
        using var committed = new ManualResetEventSlim();
        using var loseReturn = new ManualResetEventSlim();
        boundary.AfterSave = () =>
        {
            committed.Set();
            if (!loseReturn.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled accepted return was not released.");
            boundary.AfterSave = null;
            throw new IOException("Actual committed note return was lost.");
        };
        second.UpdateNoteDraft(scope, note.Id, note.Title, "Committed before lost acknowledgment");
        Assert.True(committed.Wait(TimeSpan.FromSeconds(15)));
        if (newerGeneration) second.UpdateNoteDraft(scope, note.Id, note.Title, "Latest retained owner generation");
        loseReturn.Set();
        await WorkspaceSignals.WaitForAsync(second, () => second.GetRetainedNoteDraft(scope, note.Id) is { IsSaving: false } &&
            second.LocalSave.HasUnresolvedOutcome, TimeSpan.FromSeconds(15));
        using (var independent = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.True(independent.SyncNow(), independent.Synchronization.Error);
        }
        Deliver("incoming", "outgoing");
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.NotNull(first.SaveNoteDraft(first.BeginNoteDraft(scope, owner, note.Id)!, note.Title, "Incoming child writing"));
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");

        using var reconciledCore = new ManualResetEventSlim();
        using var continueReconcile = new ManualResetEventSlim();
        using var discarding = new ManualResetEventSlim();
        boundary.AfterReconcile = () =>
        {
            reconciledCore.Set();
            if (!continueReconcile.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled reconciliation was not released.");
        };
        boundary.BeforeDiscard = () => discarding.Set();
        var recovery = Task.Run(second.ReconcileLocalSaves);
        Assert.True(reconciledCore.Wait(TimeSpan.FromSeconds(15)));
        observer.Armed = true;
        Task<bool>? sync = null;
        var browsedWhileHeld = false;
        try
        {
            sync = Task.Run(second.SyncNow);
            Assert.True(readEntered.Wait(TimeSpan.FromSeconds(15)), "Actual snapshot local read never entered.");
            boundary.AfterReconcile = null;
            continueReconcile.Set();
            Assert.True(discarding.Wait(TimeSpan.FromSeconds(15)), "Reconciliation never reached the actual core draft acknowledgment.");
            Assert.True(await Task.Run(() => second.NavigatePerson(owner == "report@example.com"
                ? "manager@example.com" : "report@example.com")).WaitAsync(TimeSpan.FromSeconds(15)), second.Status);
            browsedWhileHeld = observer.Active && observer.OperationId != Guid.Empty && !releaseRead.IsSet && !sync.IsCompleted &&
                second.Synchronization.Phase == WorkspaceSynchronizationPhase.Checking;
        }
        finally
        {
            continueReconcile.Set();
            releaseRead.Set();
            if (sync is not null) await sync.WaitAsync(TimeSpan.FromSeconds(10));
            await recovery.WaitAsync(TimeSpan.FromSeconds(10));
            observer.Armed = false;
        }
        Assert.True(browsedWhileHeld, "Draft acknowledgment held the view-model gate behind actual snapshot storage I/O.");
        Assert.True(await recovery, second.Status);
        Assert.False(second.LocalSave.HasUnresolvedOutcome);
        if (newerGeneration)
        {
            var retained = second.GetRetainedNoteDraft(scope, note.Id)!;
            Assert.Equal(owner, retained.Basis.OwnerEmail);
            Assert.Equal("Committed before lost acknowledgment", retained.Basis.Markdown);
            Assert.Equal("Latest retained owner generation", retained.Markdown);
            Assert.False(second.SyncNow());
            Assert.True(await second.RetryNoteDraftAsync(scope, note.Id), second.Status);
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
            Assert.Equal("Latest retained owner generation", reopened.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
            Assert.False(second.SyncNow());
            Assert.True(second.Synchronization.Diverged);
        }
        else
        {
            Assert.Null(second.GetRetainedNoteDraft(scope, note.Id));
            Assert.True(second.SyncNow(), second.Synchronization.Error);
            Assert.Equal("Incoming child writing", second.BeginNoteDraft(scope, owner, note.Id)!.Markdown);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discarding_a_note_buffer_does_not_authorize_adoption_while_its_actual_acknowledgment_is_unknown(bool automatic)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var note = first.SaveNoteDraft(first.BeginNoteDraft(NoteScope.Person, "report@example.com")!, "Actual unknown return", "Original")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var clock = new FakeTimeProvider();
        using var second = new WorkspaceViewModel(proxy, timeProvider: clock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        Assert.True(second.OpenOwnedNote(NoteScope.Person, note.Id, editing: true), second.Status);
        boundary.AfterSave = () =>
        {
            boundary.AfterSave = null;
            throw new IOException("Actual committed note return was lost.");
        };
        second.UpdateNoteDraft(NoteScope.Person, note.Id, note.Title, "Committed unknown writing");
        Assert.False(await second.FlushNoteDraftsAsync());
        await WorkspaceSignals.WaitForAsync(second, () => second.GetRetainedNoteDraft(NoteScope.Person, note.Id) is { IsSaving: false } &&
            second.LocalSave.HasUnresolvedOutcome, TimeSpan.FromSeconds(15));
        second.DiscardUnsavedChanges(note.Id);
        Assert.Null(second.GetRetainedNoteDraft(NoteScope.Person, note.Id));
        Assert.True(second.LocalSave.HasUnresolvedOutcome);
        using (var independent = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
            Assert.True(independent.SyncNow(), independent.Synchronization.Error);
        }
        Deliver("incoming", "outgoing");
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Assert.True(first.EditPreferredName("report@example.com", "Incoming after unknown return"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        if (automatic)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            await WorkspaceSignals.WaitForAsync(second, () => second.Synchronization.Error is not null && !second.IsSynchronizing);
        }
        else Assert.False(second.SyncNow());
        Assert.True(second.LocalSave.HasUnresolvedOutcome);
        Assert.True(second.ReconcileLocalSaves(), second.Status);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Incoming after unknown return", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal("Committed unknown writing", second.BeginNoteDraft(NoteScope.Person, "report@example.com", note.Id)!.Markdown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_already_admitted_sync_cannot_adopt_after_a_later_lost_note_return_and_buffer_discard(bool automatic)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        var note = first.SaveNoteDraft(first.BeginNoteDraft(NoteScope.Person, "report@example.com")!, "Exact owner", "Original")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var saveClock = new FakeTimeProvider();
        var syncClock = new FakeTimeProvider();
        using var second = new WorkspaceViewModel(proxy, timeProvider: saveClock, synchronizationTimeProvider: syncClock);
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.NavigatePerson("report@example.com"), second.Status);
        Assert.True(second.OpenOwnedNote(NoteScope.Person, note.Id, editing: true), second.Status);
        using var admitted = new ManualResetEventSlim();
        using var continueSync = new ManualResetEventSlim();
        using var favoriteCommitted = new ManualResetEventSlim();
        using var releaseFavorite = new ManualResetEventSlim();
        boundary.BeforeSync = () =>
        {
            admitted.Set();
            if (!continueSync.Wait(TimeSpan.FromSeconds(20))) throw new IOException("Admitted synchronization was not released.");
        };
        Task<bool>? sync = null;
        Task<bool>? favorite = null;
        if (automatic) syncClock.Advance(TimeSpan.FromSeconds(60));
        else sync = second.SynchronizeAsync();
        try
        {
            Assert.True(admitted.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(second.BeginProfileEdit("manager@example.com"), second.Status);
            Assert.True(second.StageProfileText(PersonTextField.JobTitle, "Independent profile draft"), second.Status);
            var fieldBasis = second.GetRelationships("report@example.com")!.Person;
            second.RetainPersonTextDraft(fieldBasis, PersonTextField.PreferredName, "Independent field draft");
            boundary.AfterFavorite = () =>
            {
                favoriteCommitted.Set();
                if (!releaseFavorite.Wait(TimeSpan.FromSeconds(20))) throw new IOException("Independent successful return was not released.");
            };
            favorite = second.RunLocalSaveAsync(() => second.EditFavorite("report@example.com", true));
            Assert.True(favoriteCommitted.Wait(TimeSpan.FromSeconds(15)));
            boundary.AfterSave = () => throw new IOException("The later actual committed note return was lost.");
            second.UpdateNoteDraft(NoteScope.Person, note.Id, note.Title, "Committed after synchronization admission");
            saveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WorkspaceSignals.WaitForAsync(second, () => second.GetRetainedNoteDraft(NoteScope.Person, note.Id) is { IsSaving: false } &&
                second.LocalSave.Phase == LocalSavePhase.Indeterminate);
            Assert.False(second.ReconcileLocalSaves());
            second.CancelProfileEdit();
            second.DiscardPersonTextDraft(fieldBasis, PersonTextField.PreferredName);
            releaseFavorite.Set();
            Assert.True(await favorite.WaitAsync(TimeSpan.FromSeconds(15)), second.Status);
            Assert.Equal(LocalSavePhase.Indeterminate, second.LocalSave.Phase);
            using (var independent = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
                Assert.True(independent.SyncNow(), independent.Synchronization.Error);
            }
            Deliver("incoming", "outgoing");
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Assert.Equal(second.Synchronization.LocalRevision, first.Synchronization.LocalRevision);
            Assert.True(first.EditPreferredName("report@example.com", "Incoming after later unknown outcome"), first.Status);
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            second.DiscardUnsavedChanges(note.Id);
            Assert.Null(second.GetRetainedNoteDraft(NoteScope.Person, note.Id));
            Assert.True(second.LocalSave.HasUnresolvedOutcome);
        }
        finally
        {
            boundary.BeforeSync = null;
            boundary.AfterSave = null;
            boundary.AfterFavorite = null;
            releaseFavorite.Set();
            continueSync.Set();
            if (favorite is not null) await favorite.WaitAsync(TimeSpan.FromSeconds(10));
            if (sync is not null) await sync.WaitAsync(TimeSpan.FromSeconds(10));
            await WorkspaceSignals.WaitForAsync(second, () => !second.IsSynchronizing);
        }
        if (sync is not null) Assert.False(await sync.WaitAsync(TimeSpan.FromSeconds(10)));
        await WorkspaceSignals.WaitForAsync(second, () => !second.IsSynchronizing);
        Assert.False(second.Synchronization.Diverged, second.Synchronization.Summary);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.NotNull(second.Synchronization.Error);
        Assert.True(second.LocalSave.HasUnresolvedOutcome);
        Assert.True(second.ReconcileLocalSaves(), second.Status);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Incoming after later unknown outcome", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.GetRelationships("report@example.com")!.Person.IsFavorite);
        Assert.Equal("Committed after synchronization admission",
            second.BeginNoteDraft(NoteScope.Person, "report@example.com", note.Id)!.Markdown);
    }

    [Fact]
    public async Task A_failed_actual_local_adoption_commit_preserves_the_valid_root_and_requires_local_recovery()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.EditFavorite("report@example.com", true), first.Status);
        Assert.True(first.EditFavorite("manager@example.com", true), first.Status);
        var note = first.CreatePersonNote("report@example.com", "Private", "Retain through adoption failure")!;
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        using var observer = new WorkspaceFixtures.WalCommitRefusal(Local("second"));
        using var second = Create("second", observer);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        var oldRevision = second.Synchronization.LocalRevision;
        Assert.True(first.ReorderFavorite("report@example.com", null), first.Status);
        Assert.True(first.EditPreferredName("report@example.com", "Complete incoming local transaction"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        observer.Armed = true;
        Assert.False(await Task.Run(second.SyncNow).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(observer.ActualCommitFailed);
        Assert.Contains("SqliteException", second.LocalSave.Error);
        Assert.Equal(oldRevision, second.Synchronization.LocalRevision);
        Assert.Equal(["report@example.com", "manager@example.com"], second.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Retain through adoption failure", second.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Null(second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.True(second.IsWorkspaceCurrent);
        Assert.True(second.LocalSave.EditsPaused);
        Assert.Equal(LocalSaveOutcome.NotCommitted, second.LocalSave.Outcome);
        Assert.True(second.NavigatePerson("manager@example.com"), second.Status);
        Assert.True(second.ReconcileLocalSaves(), second.Status);
        Assert.False(second.LocalSave.HasUnresolvedOutcome);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.Equal("Complete incoming local transaction", second.GetRelationships("report@example.com")!.Person.PreferredName);
        Assert.Equal(["manager@example.com", "report@example.com"], second.FavoritePeople.Select(person => person.Email));
        using var reopened = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked());
        Assert.True(reopened.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), reopened.Status);
        Assert.Equal(["manager@example.com", "report@example.com"], reopened.FavoritePeople.Select(person => person.Email));
        Assert.Equal("Retain through adoption failure", reopened.GetPersonNotes("report@example.com").Single(item => item.Id == note.Id).Markdown);
        Assert.Equal(second.Synchronization.LocalRevision!.Value.ToString("D"), second.LocalSave.CommittedRevision);
    }

    [Fact]
    public async Task A_published_Person_save_still_in_its_actual_VM_return_lifetime_defers_adoption_until_acknowledged()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, SnapshotSaveBoundary>();
        var boundary = (SnapshotSaveBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        using var second = new WorkspaceViewModel(proxy, timeProvider: new FakeTimeProvider());
        Assert.True(second.OpenWorkspace(Local("second"), WorkspaceOpenMode.OpenOrCreate), second.Status);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        using var syncAdmitted = new ManualResetEventSlim();
        using var startSync = new ManualResetEventSlim();
        boundary.BeforeSync = () =>
        {
            syncAdmitted.Set();
            if (!startSync.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled synchronization admission was not released.");
        };
        var synchronizing = Task.Run(second.SyncNow);
        Assert.True(syncAdmitted.Wait(TimeSpan.FromSeconds(15)));
        using var committed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        boundary.AfterFavorite = () =>
        {
            committed.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled Person accepted return was not released.");
        };
        var saving = second.RunLocalSaveAsync(() => second.EditFavorite("report@example.com", true));
        try
        {
            Assert.True(committed.Wait(TimeSpan.FromSeconds(15)));
            using (var independent = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(independent.OpenWorkspace(Local("second"), WorkspaceOpenMode.ExistingOnly), independent.Status);
                Assert.True(independent.SyncNow(), independent.Synchronization.Error);
            }
            Deliver("incoming", "outgoing");
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Assert.True(first.EditPreferredName("report@example.com", "Incoming after Person commit"), first.Status);
            Assert.True(first.SyncNow(), first.Synchronization.Error);
            Deliver("outgoing", "incoming");
            Assert.True(second.LocalSave.OutstandingRequests > 0);
            Assert.Equal(LocalSavePhase.Pending, second.LocalSave.Phase);
            boundary.BeforeSync = null;
            startSync.Set();
            Assert.False(await synchronizing.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            boundary.BeforeSync = null;
            boundary.AfterFavorite = null;
            startSync.Set();
            release.Set();
            await Task.WhenAll(saving, synchronizing).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.True(await saving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(second.GetRelationships("report@example.com")!.Person.IsFavorite);
        Assert.Equal("Incoming after Person commit", second.GetRelationships("report@example.com")!.Person.PreferredName);
    }

    private sealed class TimerSignalFakeTimeProvider : FakeTimeProvider
    {
        private TaskCompletionSource nextTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task CaptureNextTimer() => Volatile.Read(ref nextTimer).Task;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Exchange(ref nextTimer, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return timer;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_adoption_driver_excludes_slow_preparation_but_still_rejects_late_actual_actions(bool lateAction)
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("outgoing")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        var holdClock = new FakeTimeProvider();
        using var control = new SnapshotAdoptionCommitControl(clock: holdClock);
        using var second = Create("second", control);
        Assert.True(second.ConfigureSynchronizationFolder(Local("incoming"), true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(first.EditPreferredName("report@example.com", "Incoming after prepared controls"), first.Status);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        Deliver("outgoing", "incoming");
        SnapshotAdoptionObservation? observed = null;
        PersonProfile? draftBasis = null;
        Task<bool>? sync = null;
        Exception? failure = null;
        var synchronized = false;
        try
        {
            HeldSnapshotAdoption.Run(control,
                () =>
                {
                    holdClock.Advance(TimeSpan.FromMilliseconds(1200));
                    return new(
                        () =>
                        {
                            Assert.True(second.BeginProfileEdit("report@example.com"), second.Status);
                            draftBasis = second.ProfileEdit!.Basis;
                        },
                        () =>
                        {
                            if (lateAction) holdClock.Advance(TimeSpan.FromMilliseconds(1200));
                            second.StageProfileText(PersonTextField.JobTitle, "Exact prepared owner draft");
                        },
                        () => Assert.True(second.NavigatePerson("manager@example.com"), second.Status),
                        () => Assert.Equal("manager@example.com", second.PeopleNavigation.SelectedEmail));
                },
                () => sync = Task.Run(second.SyncNow),
                () =>
                {
                    control.WaitForStateAsync(state => state.Held, TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                    WorkspaceSignals.WaitForAsync(second,
                        () => second.Synchronization.Phase == WorkspaceSynchronizationPhase.Adopting,
                        TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                },
                () => { },
                value => observed = value);
        }
        catch (InvalidOperationException error) { failure = error; }
        finally
        {
            if (sync is not null) synchronized = await sync.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotNull(observed);
        Assert.True(observed.DiagnosticsComplete, observed.DiagnosticErrorType);
        Assert.All(observed.Milestones.Where(value => value.Stage.StartsWith("prepare-controls", StringComparison.Ordinal)),
            value => Assert.False(value.CommitPhaseHeld));
        if (lateAction)
        {
            Assert.Equal("Native browsing/draft admission outlasted the actual held adoption Commit phase.", failure?.Message);
            Assert.Equal("Failed", observed.Outcome);
            Assert.Contains(observed.Milestones, value => value.Stage == "held-verdict" && !value.CommitPhaseHeld);
            Assert.True(synchronized, second.Synchronization.Error);
            Assert.True(control.Read() is { Kind: WorkspaceStoragePhaseKind.End, CompletedAt: > 0, HoldExpired: true });
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal("Passed", observed.Outcome);
            Assert.Contains(observed.Milestones, value => value.Stage == "held-verdict" && value.CommitPhaseHeld &&
                value.OperationId != Guid.Empty);
            Assert.True(synchronized, second.Synchronization.Error);
            Assert.True(second.NavigatePerson("report@example.com"), second.Status);
            Assert.Equal("Exact prepared owner draft", second.ProfileEdit!.Draft.JobTitle);
            Assert.Same(draftBasis, second.ProfileEdit.Basis);
            Assert.Equal("Incoming after prepared controls", second.GetRelationships("report@example.com")!.Person.PreferredName);
        }
    }

    [Fact]
    public async Task Periodic_and_explicit_synchronization_expose_distinct_observable_trigger_state_under_controlled_clock()
    {
        var clock = new FakeTimeProvider();
        using var localReadEntered = new ManualResetEventSlim();
        using var localReadRelease = new ManualResetEventSlim(true);
        var holdLocalRead = false;
        var observer = new PhaseHoldObserver("snapshot.local-read", () => Volatile.Read(ref holdLocalRead),
            localReadEntered, localReadRelease);
        var publisher = new SnapshotPublisher();
        using var viewModel = new WorkspaceViewModel(
            ApplicationWorkflow.CreateFileBacked(fileObserver: observer, filePublisher: publisher),
            synchronizationTimeProvider: clock);
        Assert.Equal(WorkspaceSynchronizationTrigger.None, viewModel.SynchronizationTrigger);
        Assert.True(viewModel.OpenWorkspace(Local("first"), WorkspaceOpenMode.OpenOrCreate), viewModel.Status);
        Assert.True(viewModel.ApplyImport(viewModel.PreviewImport(Initial).Id), viewModel.Status);
        Assert.True(viewModel.ConfigureSynchronizationFolder(Local("sync")), viewModel.Synchronization.Error);
        Assert.Equal(WorkspaceSynchronizationTrigger.None, viewModel.SynchronizationTrigger);

        // 1. Explicit SynchronizeAsync on unpublished workspace exposes Explicit trigger and Publishing phase.
        publisher.Hold = true;
        var explicitSync = viewModel.SynchronizeAsync();
        try
        {
            Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(15)), "Explicit sync did not reach publication.");
            Assert.True(viewModel.IsSynchronizing);
            Assert.Equal(WorkspaceSynchronizationTrigger.Explicit, viewModel.SynchronizationTrigger);
            Assert.Equal(WorkspaceSynchronizationPhase.Publishing, viewModel.Synchronization.Phase);
        }
        finally
        {
            publisher.Hold = false;
            publisher.Release.Set();
        }
        Assert.True(await explicitSync.WaitAsync(TimeSpan.FromSeconds(10)), viewModel.Synchronization.Error);
        Assert.False(viewModel.IsSynchronizing);
        Assert.Equal(WorkspaceSynchronizationTrigger.None, viewModel.SynchronizationTrigger);
        Assert.False(viewModel.Synchronization.HasUnpublishedChanges);

        // 2. Automatic periodic idle check exposes Automatic trigger and Checking phase without spuriously entering Publishing.
        var observedIdlePhases = new List<WorkspaceSynchronizationPhase>();
        var observedTriggers = new List<WorkspaceSynchronizationTrigger>();
        var triggerGate = new object();
        void RecordSyncChange(object? _, EventArgs __)
        {
            lock (triggerGate)
            {
                observedIdlePhases.Add(viewModel.Synchronization.Phase);
                observedTriggers.Add(viewModel.SynchronizationTrigger);
            }
        }
        viewModel.WorkspaceChanged += RecordSyncChange;
        localReadEntered.Reset();
        localReadRelease.Reset();
        Volatile.Write(ref holdLocalRead, true);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.True(localReadEntered.Wait(TimeSpan.FromSeconds(15)), "Periodic check did not reach snapshot.local-read.");
            Assert.True(viewModel.IsSynchronizing);
            Assert.Equal(WorkspaceSynchronizationTrigger.Automatic, viewModel.SynchronizationTrigger);
            Assert.Equal(WorkspaceSynchronizationPhase.Checking, viewModel.Synchronization.Phase);
        }
        finally
        {
            Volatile.Write(ref holdLocalRead, false);
            localReadRelease.Set();
        }
        await WorkspaceSignals.WaitForAsync(viewModel, () => !viewModel.IsSynchronizing);
        viewModel.WorkspaceChanged -= RecordSyncChange;
        Assert.Equal(WorkspaceSynchronizationTrigger.None, viewModel.SynchronizationTrigger);
        lock (triggerGate)
        {
            Assert.Contains(WorkspaceSynchronizationPhase.Checking, observedIdlePhases);
            Assert.DoesNotContain(WorkspaceSynchronizationPhase.Publishing, observedIdlePhases);
            Assert.Contains(WorkspaceSynchronizationTrigger.Automatic, observedTriggers);
        }

        // 3. Explicit SynchronizeAsync joining an in-flight automatic periodic check promotes trigger to Explicit immediately.
        var promotedEvents = 0;
        void WatchPromotion(object? _, EventArgs e)
        {
            if (e is WorkspaceChangedEventArgs { StatusOnly: true } &&
                viewModel.SynchronizationTrigger == WorkspaceSynchronizationTrigger.Explicit)
                Interlocked.Increment(ref promotedEvents);
        }
        viewModel.WorkspaceChanged += WatchPromotion;
        localReadEntered.Reset();
        localReadRelease.Reset();
        Volatile.Write(ref holdLocalRead, true);
        Task<bool>? joined = null;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.True(localReadEntered.Wait(TimeSpan.FromSeconds(15)), "Second periodic check did not reach snapshot.local-read.");
            Assert.Equal(WorkspaceSynchronizationTrigger.Automatic, viewModel.SynchronizationTrigger);
            joined = viewModel.SynchronizeAsync();
            Assert.Equal(WorkspaceSynchronizationTrigger.Explicit, viewModel.SynchronizationTrigger);
            Assert.True(Volatile.Read(ref promotedEvents) > 0, "Promoting automatic sync to Explicit must notify subscribers.");
        }
        finally
        {
            Volatile.Write(ref holdLocalRead, false);
            localReadRelease.Set();
        }
        Assert.True(await joined!.WaitAsync(TimeSpan.FromSeconds(10)), viewModel.Synchronization.Error);
        viewModel.WorkspaceChanged -= WatchPromotion;
        Assert.False(viewModel.IsSynchronizing);
        Assert.Equal(WorkspaceSynchronizationTrigger.None, viewModel.SynchronizationTrigger);
    }

    [Fact]
    public void Choosing_workspace_version_resets_synchronization_phase_to_idle()
    {
        using var first = Create("first");
        Assert.True(first.ApplyImport(first.PreviewImport(Initial).Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(Local("sync")), first.Synchronization.Error);
        Assert.True(first.SyncNow(), first.Synchronization.Error);
        using var second = Create("second");
        Assert.True(second.ConfigureSynchronizationFolder(Local("sync"), joinExistingWorkspace: true), second.Synchronization.Error);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.True(first.EditPreferredName("report@example.com", "First divergent"), first.Status);
        Assert.True(second.EditPreferredName("report@example.com", "Second divergent"), second.Status);
        Assert.True(second.SyncNow(), second.Synchronization.Error);
        Assert.False(first.SyncNow());
        Assert.True(first.Synchronization.Diverged);
        var review = first.GetWorkspaceVersionReview();
        Assert.NotNull(review);

        Assert.True(first.ChooseWorkspaceVersion(review!.Id, review.Versions.First(v => v.IsLocal).Revision), first.Status);

        Assert.False(first.Synchronization.Diverged);
        Assert.Equal(WorkspaceSynchronizationPhase.Idle, first.Synchronization.Phase);
        Assert.Null(first.Synchronization.Error);
        Assert.True(first.Synchronization.HasUnpublishedChanges);
    }

    private sealed class PhaseHoldObserver(string phaseName, Func<bool> shouldHold,
        ManualResetEventSlim entered, ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Kind != WorkspaceStoragePhaseKind.Begin || phase.Name != phaseName || !shouldHold()) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new IOException("Controlled storage phase hold expired: " + phaseName);
        }
    }

    private sealed class CompletedRetirementObserver(string folder, ManualResetEventSlim entered,
        ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public bool Armed;
        public string? CompletedDeletion;
        public void Observe(WorkspaceFileEffect effect)
        {
            if (!Armed || effect.Kind != WorkspaceFileEffectKind.Delete ||
                Path.GetDirectoryName(effect.Path) != folder || !effect.Path.EndsWith(".retiring", StringComparison.Ordinal)) return;
            CompletedDeletion = effect.Path;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("The completed Delete callback's cleanup lifetime hold was not released.");
        }
    }

    private sealed class RetentionWriteObserver(string folder, ManualResetEventSlim entered,
        ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public bool Armed;
        public void Observe(WorkspaceFileEffect effect)
        {
            if (!Armed || effect.Kind != WorkspaceFileEffectKind.Flush ||
                Path.GetDirectoryName(effect.Path) != folder || !effect.Path.EndsWith(".pending", StringComparison.Ordinal)) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Retained-snapshot provider write was not released.");
        }
    }

    private sealed class ExitPublicationObserver : IWorkspaceFileObserver
    {
        public int ValidationWrites, PublicationReads;
        public Action? BeforePublicationRead, BeforeValidationWrite;
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name == "snapshot.validate-write" && phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                Interlocked.Increment(ref ValidationWrites);
                BeforeValidationWrite?.Invoke();
            }
            if (phase.Name == "exit.publication-read" && phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                Interlocked.Increment(ref PublicationReads);
                BeforePublicationRead?.Invoke();
            }
        }
    }

    private sealed class ExitLocalCommitObserver(ManualResetEventSlim entered, ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-commit" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("The real sibling commit was not released.");
        }
    }

    private sealed class SnapshotReadObserver(ManualResetEventSlim reading, ManualResetEventSlim release) : IWorkspaceFileObserver
    {
        public volatile bool Armed;
        public volatile bool Active;
        public Guid OperationId;
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (!Armed || phase.Name != "local-sqlite-read-snapshot") return;
            Active = phase.Kind == WorkspaceStoragePhaseKind.Begin;
            if (Active)
            {
                OperationId = phase.Id;
                reading.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The owning snapshot-read test did not release its known-held physical snapshot.");
            }
        }
    }

    public class SnapshotSaveBoundary : DispatchProxy
    {
        public IApplicationWorkflow Inner { get; set; } = null!;
        public Action? BeforeNoteSave { get; set; }
        public Action<NoteDraft?>? AfterNoteSave { get; set; }
        public Action? AfterSave { get; set; }
        public Action? AfterReconcile { get; set; }
        public Action? BeforeDiscard { get; set; }
        public Action? AfterFavorite { get; set; }
        public Action? BeforeSync { get; set; }
        public Action? AfterSync { get; set; }
        public Action? BeforeConfigure { get; set; }
        public Action? BeforeExitVerification { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IApplicationWorkflow.DiscardUnsavedChanges)) BeforeDiscard?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.SaveNoteDraft)) BeforeNoteSave?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.SyncNow)) BeforeSync?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.ConfigureSynchronizationFolder)) BeforeConfigure?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.VerifyExitPublication)) BeforeExitVerification?.Invoke();
            object? result;
            try { result = targetMethod!.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            if (targetMethod.Name == nameof(IApplicationWorkflow.SaveNoteDraft) && result is NoteDraft)
                AfterSave?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.SaveNoteDraft))
                AfterNoteSave?.Invoke(result as NoteDraft);
            if (targetMethod.Name == nameof(IApplicationWorkflow.ReconcileLocalSaves) && result is true)
                AfterReconcile?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.EditFavorite) && result is true)
                AfterFavorite?.Invoke();
            if (targetMethod.Name == nameof(IApplicationWorkflow.SyncNow) && result is true)
                AfterSync?.Invoke();
            return result;
        }
    }

    private sealed class SnapshotPublisher : IWorkspaceFilePublisher
    {
        public bool Interrupt, AfterPublish, Hold;
        public int ActiveSnapshotPublications;
        public Action? BeforeSnapshot;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public void Publish(string staged, string destination, string? backup,
            WorkspaceFilePublicationMode mode = WorkspaceFilePublicationMode.Automatic)
        {
            var snapshot = destination.EndsWith(".oesnapshot", StringComparison.Ordinal);
            if (snapshot) Interlocked.Increment(ref ActiveSnapshotPublications);
            try
            {
                if (snapshot)
                {
                    BeforeSnapshot?.Invoke();
                    Entered.Set();
                    if (Hold && !Release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Controlled publication wait expired.");
                    if (Interrupt && !AfterPublish) throw new IOException("Interrupted before publication.");
                }
                new WorkspaceFilePublisher().Publish(staged, destination, backup, mode);
                if (Interrupt && snapshot)
                    throw new IOException("Interrupted after publication; outcome not acknowledged.");
            }
            finally
            {
                if (snapshot) Interlocked.Decrement(ref ActiveSnapshotPublications);
            }
        }
    }

    [Fact]
    public void Repeated_identical_synchronization_failures_advance_error_generation_and_reset_on_success()
    {
        using var app = Create("sync-gen");
        var folder = Local("sync-gen-transport");
        Directory.CreateDirectory(folder);
        Assert.True(app.ConfigureSynchronizationFolder(folder), app.Status);
        Assert.True(app.SyncNow(), app.Status);
        Assert.Null(app.Synchronization.Error);
        Assert.Equal(0, app.Synchronization.ErrorGeneration);

        Directory.Delete(folder, recursive: true);
        Assert.False(app.SyncNow());
        var firstError = app.Synchronization.Error;
        var firstGen = app.Synchronization.ErrorGeneration;
        Assert.NotNull(firstError);
        Assert.True(firstGen > 0);

        Assert.False(app.SyncNow());
        Assert.Equal(firstError, app.Synchronization.Error);
        Assert.True(app.Synchronization.ErrorGeneration > firstGen);

        Directory.CreateDirectory(folder);
        Assert.True(app.SyncNow(), app.Status);
        Assert.Null(app.Synchronization.Error);
        Assert.Equal(0, app.Synchronization.ErrorGeneration);
    }

    private static void RewriteSnapshot(string path, Action<JsonObject> change)
    {
        var envelope = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        var content = JsonNode.Parse(Convert.FromBase64String(envelope["content"]!.GetValue<string>()))!.AsObject();
        change(content);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(content);
        envelope["content"] = Convert.ToBase64String(bytes);
        envelope["sha256"] = Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllText(path, envelope.ToJsonString());
    }

    private WorkspaceViewModel Create(string name, IWorkspaceFileObserver? observer = null)
    {
        var app = new WorkspaceViewModel(ApplicationWorkflow.CreateFileBacked(fileObserver: observer));
        Assert.True(app.OpenWorkspace(Local(name), WorkspaceOpenMode.OpenOrCreate), app.Status);
        return app;
    }

    private void Deliver(string from, string to)
    {
        Directory.CreateDirectory(Local(to));
        foreach (var path in Directory.GetFiles(Local(from), "*.oesnapshot"))
            File.Copy(path, Path.Combine(Local(to), Path.GetFileName(path)), true);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
