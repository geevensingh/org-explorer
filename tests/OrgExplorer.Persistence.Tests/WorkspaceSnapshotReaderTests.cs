using System.Text.Json.Nodes;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Persistence.Tests;

public sealed class WorkspaceSnapshotReaderTests : IDisposable
{
    private readonly string root = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", ".test-workspaces",
        "snapshot-reader-" + Guid.NewGuid().ToString("N")));

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string Local(string name) => Path.Combine(root, name);

    private IApplicationWorkflow CreateWorkspace(string name)
    {
        var workflow = ApplicationWorkflow.CreateFileBacked();
        Assert.True(workflow.OpenWorkspace(Local(name)), workflow.Status);
        return workflow;
    }

    private string WritePng(string name)
    {
        Directory.CreateDirectory(root);
        var path = Local(name);
        File.WriteAllBytes(path, OnePixelPng);
        return path;
    }

    [Fact]
    public void ReadPeople_loads_single_v2_snapshot_and_projects_only_structured_person_fields()
    {
        using var workflow = CreateWorkspace("source");
        var photoFile = WritePng("report.png");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000001",
              "observedAt": "2026-12-01T17:00:00Z",
              "producer": "Snapshot reader test",
              "people": [
                {
                  "email": "manager@example.com",
                  "displayName": "Morgan Manager",
                  "jobTitle": "Engineering Director",
                  "department": "Core Platform",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "managerEmail": null
                },
                {
                  "email": "report@example.com",
                  "displayName": "Priyanka Rao (Cloud)",
                  "preferredName": "Priya",
                  "alias": "prao",
                  "jobTitle": "Principal PM",
                  "department": "Cloud AI",
                  "officeBuilding": "Studio A",
                  "officeNumber": "0042",
                  "officeState": "Washington",
                  "officeCountry": "United States",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/priya-rao",
                  "managerEmail": "manager@example.com",
                  "isFavorite": true
                },
                {
                  "email": "v-contractor@example.com",
                  "displayName": "Sam Vendor",
                  "jobTitle": "Consultant",
                  "managerEmail": "manager@example.com"
                },
                {
                  "email": "archived@example.com",
                  "displayName": "Jordan Former",
                  "managerEmail": "manager@example.com",
                  "archived": true
                }
              ]
            }
            """);
        Assert.True(import.CanApply, string.Join("; ", import.Errors));
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        Assert.True(workflow.EditPhoto("report@example.com", photoFile), workflow.Status);
        Assert.NotNull(workflow.CreatePersonNote("report@example.com", "Private note", "Secret person context"));
        Assert.NotNull(workflow.CreateTeamNote("manager@example.com", "Private team note", "Secret team context"));
        Assert.True(workflow.BeginProfileEdit("manager@example.com"), workflow.Status);
        Assert.True(workflow.StageProfileTeamName("Secret team label"), workflow.Status);
        Assert.True(workflow.SaveProfileEdit(), workflow.Status);

        var syncFolder = Local("sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var snapshotFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        var beforeEntries = Directory.EnumerateFileSystemEntries(syncFolder).Order(StringComparer.Ordinal).ToArray();

        var result = WorkspaceSnapshotReader.ReadPeople(snapshotFile);

        Assert.Equal(workflow.Synchronization.WorkspaceId, result.WorkspaceId);
        Assert.Equal(workflow.Synchronization.LocalRevision, result.Revision);
        Assert.Equal(beforeEntries, Directory.EnumerateFileSystemEntries(syncFolder).Order(StringComparer.Ordinal).ToArray());

        Assert.Equal(
            ["archived@example.com", "manager@example.com", "report@example.com", "v-contractor@example.com"],
            result.People.Select(person => person.Email).ToArray());

        var report = result.People.Single(person => person.Email == "report@example.com");
        Assert.Equal("Priyanka Rao (Cloud)", report.DirectoryName);
        Assert.Equal("Priya", report.PreferredName);
        Assert.Equal("prao", report.Alias);
        Assert.Equal("Principal PM", report.JobTitle);
        Assert.Equal("Cloud AI", report.Department);
        Assert.Equal("Washington", report.OfficeState);
        Assert.Equal("United States", report.OfficeCountry);
        Assert.Equal("https://www.linkedin.com/in/priya-rao", report.LinkedInProfileUrl);
        Assert.Equal("manager@example.com", report.ManagerEmail);
        Assert.False(report.Archived);
        Assert.Equal(PersonCategories.Employee, report.Category);

        var vendor = result.People.Single(person => person.Email == "v-contractor@example.com");
        Assert.Equal(PersonCategories.Vendor, vendor.Category);
        Assert.Null(vendor.LinkedInProfileUrl);
        Assert.False(vendor.Archived);

        var archived = result.People.Single(person => person.Email == "archived@example.com");
        Assert.True(archived.Archived);
        Assert.Equal("manager@example.com", archived.ManagerEmail);
        Assert.Equal(PersonCategories.Employee, archived.Category);

        Assert.Equal(
            ["Alias", "Archived", "Category", "Department", "DirectoryName", "Email", "JobTitle",
             "LinkedInProfileUrl", "ManagerEmail", "OfficeCountry", "OfficeState", "PreferredName"],
            typeof(SnapshotPerson).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            ["People", "Revision", "WorkspaceId"],
            typeof(SnapshotPeople).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ReadPeople_selects_latest_snapshot_from_sync_folder_by_logical_ancestry_ignoring_timestamps()
    {
        using var workflow = CreateWorkspace("linear");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000002",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null },
                { "email": "report@example.com", "displayName": "Priya Report", "managerEmail": "manager@example.com" }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("linear-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var rev1 = workflow.Synchronization.LocalRevision!.Value;
        var rev1File = Path.Combine(syncFolder, $"{workflow.Synchronization.WorkspaceId:D}-{rev1:D}.oesnapshot");
        Assert.True(File.Exists(rev1File));

        Assert.True(workflow.EditPersonText("report@example.com", PersonTextField.LinkedInProfileUrl,
            "https://www.linkedin.com/in/priya-updated"), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var rev2 = workflow.Synchronization.LocalRevision!.Value;
        var rev2File = Path.Combine(syncFolder, $"{workflow.Synchronization.WorkspaceId:D}-{rev2:D}.oesnapshot");
        Assert.True(File.Exists(rev2File));
        Assert.Equal(2, Directory.GetFiles(syncFolder, "*.oesnapshot").Length);

        var rev2Timestamp = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(rev2File, rev2Timestamp);
        File.SetLastWriteTimeUtc(rev1File, rev2Timestamp.AddHours(2));
        var beforeEntries = Directory.EnumerateFileSystemEntries(syncFolder).Order(StringComparer.Ordinal).ToArray();

        var result = WorkspaceSnapshotReader.ReadPeople(syncFolder);

        Assert.Equal(workflow.Synchronization.WorkspaceId, result.WorkspaceId);
        Assert.Equal(rev2, result.Revision);
        Assert.Equal("https://www.linkedin.com/in/priya-updated",
            result.People.Single(person => person.Email == "report@example.com").LinkedInProfileUrl);
        Assert.Equal(beforeEntries, Directory.EnumerateFileSystemEntries(syncFolder).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ReadPeople_rejects_cyclic_resolved_revisions_without_unique_head()
    {
        using var workflow = CreateWorkspace("cyclic");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000003",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("cyclic-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var originalFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        var workspaceId = workflow.Synchronization.WorkspaceId!.Value;
        var revA = Guid.Parse("97000000-0000-4000-8000-0000000000a1");
        var revB = Guid.Parse("97000000-0000-4000-8000-0000000000b2");
        var fileA = Path.Combine(syncFolder, $"{workspaceId:D}-{revA:D}.oesnapshot");
        var fileB = Path.Combine(syncFolder, $"{workspaceId:D}-{revB:D}.oesnapshot");
        File.Copy(originalFile, fileA);
        File.Copy(originalFile, fileB);
        File.Delete(originalFile);

        WorkspaceFixtures.RewriteSnapshot(fileA, data =>
        {
            data["revision"] = revA.ToString("D");
            data["ancestry"] = new JsonArray(revA.ToString("D"));
            data["resolvedRevisions"] = new JsonArray(revB.ToString("D"));
        });
        WorkspaceFixtures.RewriteSnapshot(fileB, data =>
        {
            data["revision"] = revB.ToString("D");
            data["ancestry"] = new JsonArray(revB.ToString("D"));
            data["resolvedRevisions"] = new JsonArray(revA.ToString("D"));
        });

        var error = Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(syncFolder));
        Assert.Contains("no unique head", error.Message);
    }

    [Fact]
    public void ReadPeople_loads_interchange_v1_snapshot_without_decoding_photos()
    {
        using var workflow = CreateWorkspace("legacy-v1");
        var photoFile = WritePng("v1-photo.png");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000004",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                {
                  "email": "manager@example.com",
                  "displayName": "Morgan Manager",
                  "linkedInProfileUrl": "https://www.linkedin.com/in/morgan-manager",
                  "managerEmail": null
                }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        Assert.True(workflow.EditPhoto("manager@example.com", photoFile), workflow.Status);
        var syncFolder = Local("legacy-v1-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var snapshotFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));

        WorkspaceFixtures.RewriteSnapshot(snapshotFile, data =>
        {
            data.Remove("favoriteOrder");
            var photo = Assert.Single(data["photos"]!.AsArray())!.AsObject();
            photo["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("not-a-valid-png-or-jpeg"));
        });
        var envelope = JsonNode.Parse(File.ReadAllBytes(snapshotFile))!.AsObject();
        envelope["version"] = 1;
        File.WriteAllText(snapshotFile, envelope.ToJsonString());

        var result = WorkspaceSnapshotReader.ReadPeople(snapshotFile);

        Assert.Equal(workflow.Synchronization.WorkspaceId, result.WorkspaceId);
        Assert.Equal(workflow.Synchronization.LocalRevision, result.Revision);
        var person = Assert.Single(result.People);
        Assert.Equal("manager@example.com", person.Email);
        Assert.Equal("https://www.linkedin.com/in/morgan-manager", person.LinkedInProfileUrl);
    }

    [Fact]
    public void ReadPeople_selects_resolved_branch_head_when_divergence_was_explicitly_resolved()
    {
        var syncFolder = Local("resolved-sync");
        using var first = CreateWorkspace("resolved-first");
        var import = first.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000005",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null }
              ]
            }
            """);
        Assert.True(first.ApplyImport(import.Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(syncFolder), first.Status);
        Assert.True(first.SyncNow(), first.Status);

        using var second = CreateWorkspace("resolved-second");
        Assert.True(second.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true), second.Status);
        Assert.True(second.SyncNow(), second.Status);

        Assert.True(first.EditPreferredName("manager@example.com", "First Choice"), first.Status);
        Assert.True(second.EditPreferredName("manager@example.com", "Second Branch"), second.Status);
        Assert.True(second.SyncNow(), second.Status);
        var unchosenFile = Path.Combine(syncFolder,
            $"{second.Synchronization.WorkspaceId:D}-{second.Synchronization.LocalRevision:D}.oesnapshot");
        var unchosenBytes = File.ReadAllBytes(unchosenFile);

        Assert.False(first.SyncNow());
        Assert.True(first.Synchronization.Diverged);
        var review = first.GetWorkspaceVersionReview();
        Assert.NotNull(review);
        Assert.True(first.ChooseWorkspaceVersion(review!.Id, first.Synchronization.LocalRevision!.Value), first.Status);
        Assert.True(first.SyncNow(), first.Status);

        // Retain the unchosen branch snapshot in the folder alongside the resolved head so
        // head selection must recognize resolvedRevisions rather than failing as divergent.
        if (!File.Exists(unchosenFile)) File.WriteAllBytes(unchosenFile, unchosenBytes);
        var resolvedRevision = first.Synchronization.LocalRevision!.Value;

        var result = WorkspaceSnapshotReader.ReadPeople(syncFolder);

        Assert.Equal(first.Synchronization.WorkspaceId, result.WorkspaceId);
        Assert.Equal(resolvedRevision, result.Revision);
        Assert.Equal("First Choice", Assert.Single(result.People).PreferredName);
    }

    [Fact]
    public void ReadPeople_rejects_divergent_heads_in_sync_folder()
    {
        var syncFolder = Local("diverged-sync");
        var secondOutgoing = Local("diverged-second-outgoing");
        using var first = CreateWorkspace("diverged-first");
        var import = first.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000006",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null }
              ]
            }
            """);
        Assert.True(first.ApplyImport(import.Id), first.Status);
        Assert.True(first.ConfigureSynchronizationFolder(syncFolder), first.Status);
        Assert.True(first.SyncNow(), first.Status);

        Directory.CreateDirectory(secondOutgoing);
        foreach (var file in Directory.GetFiles(syncFolder, "*.oesnapshot"))
            File.Copy(file, Path.Combine(secondOutgoing, Path.GetFileName(file)));
        using var second = CreateWorkspace("diverged-second");
        Assert.True(second.ConfigureSynchronizationFolder(secondOutgoing, joinExistingWorkspace: true), second.Status);
        Assert.True(second.SyncNow(), second.Status);

        Assert.True(first.EditPreferredName("manager@example.com", "Branch A"), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Assert.True(second.EditPreferredName("manager@example.com", "Branch B"), second.Status);
        Assert.True(second.SyncNow(), second.Status);

        var branchBFile = Path.Combine(secondOutgoing,
            $"{second.Synchronization.WorkspaceId:D}-{second.Synchronization.LocalRevision:D}.oesnapshot");
        File.Copy(branchBFile, Path.Combine(syncFolder, Path.GetFileName(branchBFile)));

        var error = Assert.Throws<IOException>(() => WorkspaceSnapshotReader.ReadPeople(syncFolder));
        Assert.Contains("Divergent", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadPeople_rejects_corrupted_sha256_in_single_file_and_folder()
    {
        using var workflow = CreateWorkspace("corrupt-sha");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000007",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("corrupt-sha-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var validFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));

        var badFile = Path.Combine(syncFolder, "corrupted.oesnapshot");
        var envelope = JsonNode.Parse(File.ReadAllBytes(validFile))!.AsObject();
        envelope["sha256"] = new string('0', 64);
        File.WriteAllText(badFile, envelope.ToJsonString());

        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(badFile));
        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(syncFolder));
    }

    [Fact]
    public void ReadPeople_rejects_multiple_workspace_ids_in_sync_folder()
    {
        using var first = CreateWorkspace("multi-ws-first");
        using var second = CreateWorkspace("multi-ws-second");
        var firstSync = Local("multi-ws-sync-1");
        var secondSync = Local("multi-ws-sync-2");
        Assert.True(first.ConfigureSynchronizationFolder(firstSync), first.Status);
        Assert.True(first.SyncNow(), first.Status);
        Assert.True(second.ConfigureSynchronizationFolder(secondSync), second.Status);
        Assert.True(second.SyncNow(), second.Status);

        var foreignFile = Assert.Single(Directory.GetFiles(secondSync, "*.oesnapshot"));
        File.Copy(foreignFile, Path.Combine(firstSync, Path.GetFileName(foreignFile)));

        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(firstSync));
    }

    [Fact]
    public void ReadPeople_rejects_conflicting_content_for_same_revision()
    {
        using var workflow = CreateWorkspace("conflict-rev");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000008",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("conflict-rev-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var originalFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        var duplicateFile = Path.Combine(syncFolder, "conflicting-copy.oesnapshot");
        File.Copy(originalFile, duplicateFile);
        WorkspaceFixtures.RewriteSnapshot(duplicateFile, data =>
            WorkspaceFixtures.EditSnapshotRow(data, "people", "manager@example.com",
                profile => profile["preferredName"] = "Tampered Same Revision"));

        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(syncFolder));
    }

    [Fact]
    public void ReadPeople_rejects_empty_folder_missing_path_blank_path_and_invalid_graph()
    {
        Assert.Throws<ArgumentException>(() => WorkspaceSnapshotReader.ReadPeople("   "));
        Assert.Throws<FileNotFoundException>(() => WorkspaceSnapshotReader.ReadPeople(Local("does-not-exist")));

        var emptyFolder = Local("empty-sync");
        Directory.CreateDirectory(emptyFolder);
        File.WriteAllText(Path.Combine(emptyFolder, ".orgexplorer-snapshot-lease"), "");
        File.WriteAllText(Path.Combine(emptyFolder, ".in-flight.pending"), "partial");
        Assert.Throws<IOException>(() => WorkspaceSnapshotReader.ReadPeople(emptyFolder));

        using var workflow = CreateWorkspace("invalid-graph");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000009",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "managerEmail": null },
                { "email": "report@example.com", "displayName": "Priya Report", "managerEmail": "manager@example.com" }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var graphSync = Local("invalid-graph-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(graphSync), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var graphFile = Assert.Single(Directory.GetFiles(graphSync, "*.oesnapshot"));
        WorkspaceFixtures.RewriteSnapshot(graphFile, data =>
            WorkspaceFixtures.EditSnapshotRow(data, "people", "manager@example.com",
                profile => profile["archived"] = true));

        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(graphFile));
        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(graphSync));

        // Invalid note scope and duplicate history keys fail closed just like SyncNow.
        var noteFile = Local("invalid-note-scope.oesnapshot");
        File.Copy(graphFile, noteFile);
        WorkspaceFixtures.RewriteSnapshot(noteFile, data =>
        {
            WorkspaceFixtures.EditSnapshotRow(data, "people", "manager@example.com",
                profile => profile["archived"] = false);
            var notes = data["notes"]!.AsArray();
            notes.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["scope"] = "invalid-scope",
                ["id"] = Guid.NewGuid().ToString("D"),
                ["owner"] = "manager@example.com",
                ["metadata"] = "{}",
                ["markdown"] = "bad"
            });
        });
        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(noteFile));

        var histFile = Local("dup-history-key.oesnapshot");
        File.Copy(graphFile, histFile);
        WorkspaceFixtures.RewriteSnapshot(histFile, data =>
        {
            WorkspaceFixtures.EditSnapshotRow(data, "people", "manager@example.com",
                profile => profile["archived"] = false);
            var hist = data["history"]!.AsArray();
            hist.Add(hist[0]!.DeepClone());
        });
        Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(histFile));
    }

    [Fact]
    public void ReadPeople_rejects_missing_or_inconsistent_profile_history_like_synchronization()
    {
        using var workflow = CreateWorkspace("history");
        var import = workflow.PreviewImport("""
            {
              "schemaVersion": 1,
              "batchId": "97000000-0000-4000-8000-000000000010",
              "observedAt": "2026-12-01T17:00:00Z",
              "people": [
                { "email": "manager@example.com", "displayName": "Morgan Manager", "jobTitle": "Director", "managerEmail": null },
                { "email": "report@example.com", "displayName": "Priya Report", "jobTitle": "Engineer", "managerEmail": "manager@example.com" }
              ]
            }
            """);
        Assert.True(workflow.ApplyImport(import.Id), workflow.Status);
        var syncFolder = Local("history-sync");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var validFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        Assert.Equal(2, WorkspaceSnapshotReader.ReadPeople(validFile).People.Count);

        var missingFile = Local("missing-history.oesnapshot");
        File.Copy(validFile, missingFile);
        WorkspaceFixtures.RewriteSnapshot(missingFile, data =>
        {
            var history = data["history"]!.AsArray();
            history.Remove(history.Single(row => row!["key"]!.GetValue<string>() == "report@example.com"));
        });
        var missing = Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(missingFile));
        Assert.Contains("history", missing.Message, StringComparison.OrdinalIgnoreCase);

        var inconsistentFile = Local("inconsistent-history.oesnapshot");
        File.Copy(validFile, inconsistentFile);
        WorkspaceFixtures.RewriteSnapshot(inconsistentFile, data =>
            WorkspaceFixtures.EditSnapshotRow(data, "people", "report@example.com",
                profile => profile["jobTitle"] = "Tampered title"));
        var inconsistent = Assert.Throws<FormatException>(() => WorkspaceSnapshotReader.ReadPeople(inconsistentFile));
        Assert.Contains("does not match the current Profile", inconsistent.Message);
    }

    [Fact]
    public void ReadPeople_rejects_non_oesnapshot_file_before_reading_its_contents()
    {
        Directory.CreateDirectory(root);
        var livePath = Local("workspace.sqlite");
        File.WriteAllText(livePath, "not a snapshot");
        using var exclusive = new FileStream(livePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var error = Assert.Throws<ArgumentException>(() => WorkspaceSnapshotReader.ReadPeople(livePath));
        Assert.Contains(".oesnapshot", error.Message);
    }

    [Fact]
    public void ReadPeople_rejects_directory_junction_and_file_beneath_junction()
    {
        using var workflow = CreateWorkspace("junction");
        var syncFolder = Local("junction-target");
        Assert.True(workflow.ConfigureSynchronizationFolder(syncFolder), workflow.Status);
        Assert.True(workflow.SyncNow(), workflow.Status);
        var snapshotFile = Assert.Single(Directory.GetFiles(syncFolder, "*.oesnapshot"));
        var junctionFolder = Local("junction-link");

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/c mklink /J \"{junctionFolder}\" \"{syncFolder}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        Assert.True(process.WaitForExit(10_000), "Junction creation did not finish.");
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        try
        {
            Assert.Throws<IOException>(() => WorkspaceSnapshotReader.ReadPeople(junctionFolder));
            Assert.Throws<IOException>(() =>
                WorkspaceSnapshotReader.ReadPeople(Path.Combine(junctionFolder, Path.GetFileName(snapshotFile))));
        }
        finally
        {
            if (Directory.Exists(junctionFolder)) Directory.Delete(junctionFolder);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
