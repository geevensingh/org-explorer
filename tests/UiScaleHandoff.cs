using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OrgExplorer.Workflow;

namespace OrgExplorer.TestFixtures;

// Linked only into test projects. The interchange is the product's complete published snapshot, never SQLite files.
internal static class UiScaleHandoff
{
    internal sealed record Binding(string Revision, string RunId);
    internal sealed record Manifest(int SchemaVersion, Binding Binding, string SourceWorkspace,
        Guid WorkspaceId, Guid Head, string SnapshotFile, string SnapshotSha256, string PayloadSha256,
        string PreferencesSha256, RememberedView Selection, string PublicStateSha256);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal static void Capture(string directory, string workspace, string snapshots, string preferencesPath,
        Binding binding)
    {
        ValidateBinding(binding);
        if (Directory.Exists(directory)) throw new IOException("A handoff must not reuse an earlier bundle.");
        using var app = ApplicationWorkflow.CreateFileBacked();
        Require(app.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly), app.Status);
        RequirePublished(app);
        var state = app.Synchronization;
        var name = $"{state.WorkspaceId:D}-{state.LocalRevision:D}.oesnapshot";
        var snapshot = File.ReadAllBytes(Path.Combine(snapshots, name));
        var payload = ValidateEnvelope(snapshot, state.WorkspaceId!.Value, state.LocalRevision!.Value);
        var preferencesBytes = File.ReadAllBytes(preferencesPath);
        var preferences = new WorkspaceSettings(preferencesPath);
        Require(preferences.PreferenceError is null && preferences.LastWorkspacePath == Path.GetFullPath(workspace),
            preferences.PreferenceError ?? "The captured preferences name a different Workspace.");
        var selected = preferences.GetLastView(workspace) ??
            throw new InvalidOperationException("The first worker has no actual remembered selection.");
        ValidateSelection(app, selected);
        var manifest = new Manifest(1, binding, Path.GetFullPath(workspace), state.WorkspaceId.Value,
            state.LocalRevision.Value, name, Hash(snapshot), payload, Hash(preferencesBytes), selected, PublicStateHash(app));
        Directory.CreateDirectory(directory);
        WriteNew(Path.Combine(directory, name), snapshot);
        WriteNew(Path.Combine(directory, "preferences.json"), preferencesBytes);
        WriteNew(Path.Combine(directory, "handoff.json"), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        // Recheck the original head without mutating or publishing it. A later commit cannot hide behind this handoff.
        using var check = ApplicationWorkflow.CreateFileBacked();
        Require(check.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly), check.Status);
        RequirePublished(check);
        Require(check.Synchronization.WorkspaceId == manifest.WorkspaceId &&
            check.Synchronization.LocalRevision == manifest.Head, "The source advanced while capturing its handoff.");
    }

    internal static Manifest Receive(string directory, string workspace, string snapshots, string preferencesPath,
        Binding binding, string receiptPath)
    {
        ValidateBinding(binding);
        var manifestBytes = File.ReadAllBytes(Path.Combine(directory, "handoff.json"));
        var manifest = JsonSerializer.Deserialize<Manifest>(manifestBytes, Json) ??
            throw new FormatException("Missing logical handoff metadata.");
        Require(manifest.SchemaVersion == 1 && SameBinding(manifest.Binding, binding),
            "The logical handoff belongs to a different candidate or run.");
        Require(manifest.WorkspaceId != Guid.Empty && manifest.Head != Guid.Empty &&
            manifest.SnapshotFile == $"{manifest.WorkspaceId:D}-{manifest.Head:D}.oesnapshot" &&
            Path.IsPathFullyQualified(manifest.SourceWorkspace) &&
            !string.Equals(Path.GetFullPath(workspace), manifest.SourceWorkspace, StringComparison.OrdinalIgnoreCase),
            "The logical handoff has an invalid identity or reused physical Workspace.");
        var expectedFiles = new[] { "handoff.json", "preferences.json", manifest.SnapshotFile }.Order(StringComparer.Ordinal);
        Require(Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(expectedFiles) &&
            !Directory.EnumerateDirectories(directory).Any(), "The handoff must contain only its complete logical snapshot and metadata/preferences.");
        var snapshotBytes = File.ReadAllBytes(Path.Combine(directory, manifest.SnapshotFile));
        Require(Hash(snapshotBytes) == manifest.SnapshotSha256 &&
            ValidateEnvelope(snapshotBytes, manifest.WorkspaceId, manifest.Head) == manifest.PayloadSha256,
            "The complete published snapshot does not match the bound payload.");
        var preferencesBytes = File.ReadAllBytes(Path.Combine(directory, "preferences.json"));
        Require(Hash(preferencesBytes) == manifest.PreferencesSha256, "The recorded preferences changed.");
        var originalPreferences = new WorkspaceSettings(Path.Combine(directory, "preferences.json"));
        Require(originalPreferences.PreferenceError is null &&
            originalPreferences.LastWorkspacePath == manifest.SourceWorkspace &&
            originalPreferences.GetLastView(manifest.SourceWorkspace) == manifest.Selection,
            "The recorded selection is missing, invalid or different from the original preferences.");
        Require(!Directory.Exists(workspace) && !Directory.Exists(snapshots) && !File.Exists(preferencesPath) &&
            !File.Exists(receiptPath), "A receiver must use fresh physical folders, preferences and receipt.");
        Directory.CreateDirectory(snapshots);
        WriteNew(Path.Combine(snapshots, manifest.SnapshotFile), snapshotBytes);
        using (var joined = ApplicationWorkflow.CreateFileBacked())
        {
            Require(joined.OpenWorkspace(workspace) &&
                joined.ConfigureSynchronizationFolder(snapshots, joinExistingWorkspace: true) && joined.SyncNow(), joined.Status);
            RequirePublished(joined);
            Require(joined.Synchronization.WorkspaceId == manifest.WorkspaceId &&
                joined.Synchronization.LocalRevision == manifest.Head &&
                PublicStateHash(joined) == manifest.PublicStateSha256,
                "Public FileBacked Join did not preserve the exact complete owner/note/photo/history state and logical identity.");
            ValidateSelection(joined, manifest.Selection);
            var relocated = JsonNode.Parse(preferencesBytes)!.AsObject();
            relocated["lastWorkspacePath"] = Path.GetFullPath(workspace);
            foreach (var item in relocated["workspaces"]!.AsArray())
            {
                Require(item!["path"]!.GetValue<string>() == manifest.SourceWorkspace,
                    "Unexpected unrelated Workspace preferences cannot be manufactured or silently remapped.");
                item["path"] = Path.GetFullPath(workspace);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(preferencesPath)!);
            WriteNew(preferencesPath, JsonSerializer.SerializeToUtf8Bytes(relocated, Json));
        }
        // A new independent public reopen must see the same committed state, not only the joining instance.
        using (var reopened = ApplicationWorkflow.CreateFileBacked())
        {
            var restored = new WorkspaceSettings(preferencesPath);
            Require(restored.PreferenceError is null && restored.RestoreWorkspace(reopened) &&
                restored.GetLastView(workspace) == manifest.Selection &&
                restored.GetPaneProportions(workspace) == originalPreferences.GetPaneProportions(manifest.SourceWorkspace),
                restored.PreferenceError ?? "Relocated preferences did not durably restore.");
            RequirePublished(reopened);
            Require(reopened.Synchronization.WorkspaceId == manifest.WorkspaceId &&
                reopened.Synchronization.LocalRevision == manifest.Head &&
                PublicStateHash(reopened) == manifest.PublicStateSha256, "Independent durable Join reopen differs.");
        }
        WriteNew(receiptPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, outcome = "Passed", binding, handoffSha256 = Hash(manifestBytes),
            manifest.WorkspaceId, manifest.Head, manifest.SnapshotSha256, manifest.PayloadSha256,
            manifest.PreferencesSha256, manifest.Selection, manifest.PublicStateSha256,
            sourceWorkspace = manifest.SourceWorkspace, receiverWorkspace = Path.GetFullPath(workspace),
            scope = "Separate Windows worker; public FileBacked Join of the actual published complete logical snapshot, followed by independent durable reopen. Not continuation of the first physical process/store."
        }, Json));
        return manifest;
    }

    private static void ValidateBinding(Binding binding)
    {
        Require(binding.Revision is not null && Regex.IsMatch(binding.Revision, "^[0-9a-f]{40}$") &&
            !string.IsNullOrWhiteSpace(binding.RunId), "Incomplete candidate or run identity.");
    }

    private static bool SameBinding(Binding source, Binding target)
    {
        ValidateBinding(source);
        return source == target;
    }

    private static string ValidateEnvelope(byte[] bytes, Guid identity, Guid head)
    {
        using var envelope = JsonDocument.Parse(bytes);
        var root = envelope.RootElement;
        var payload = root.GetProperty("content").GetBytesFromBase64();
        var hash = Hash(payload);
        Require(root.GetProperty("format").GetString() == "OrgExplorer complete logical Workspace" &&
            root.GetProperty("version").GetInt32() == 2 && root.GetProperty("sha256").GetString() == hash,
            "Invalid complete-snapshot envelope/integrity.");
        using var content = JsonDocument.Parse(payload);
        Require(content.RootElement.GetProperty("workspaceId").GetGuid() == identity &&
            content.RootElement.GetProperty("revision").GetGuid() == head, "Snapshot logical identity/head mismatch.");
        return hash;
    }

    internal static string PublicStateHash(IApplicationWorkflow app) => WorkspacePublicState.Hash(app);

    private static void ValidateSelection(IApplicationWorkflow app, RememberedView view)
    {
        Require(app.GetRelationships(view.PersonEmail) is not null, "Remembered Person missing from snapshot.");
        if (view.Source is null) return;
        Require(view.NoteId is { } && view.NoteOwnerEmail is not null, "Remembered note identity is missing.");
        var exists = view.Source switch
        {
            SearchSource.PersonNote => app.GetPersonNotes(view.NoteOwnerEmail!, true).Any(note => note.Id == view.NoteId),
            SearchSource.OwnedTeamNote => app.GetTeamNotes(view.NoteOwnerEmail!, true).Any(note => note.Id == view.NoteId),
            SearchSource.InheritedTeamNote => app.GetInheritedTeamNotes(view.PersonEmail)
                .Any(note => note.Note.Id == view.NoteId && note.Owner.Email == view.NoteOwnerEmail),
            SearchSource.HistoricalTeamNote => app.GetHistoricalTeamContexts(view.PersonEmail)
                .Any(context => context.Id == view.HistoricalContextId &&
                    context.TeamNotes.Any(note => note.Id == view.NoteId && note.OwnerEmail == view.NoteOwnerEmail)),
            _ => false
        };
        Require(exists, "The exact remembered owner/note/context does not exist in the actual snapshot.");
    }

    private static void RequirePublished(IApplicationWorkflow app) =>
        Require(app.IsWorkspaceCurrent && app.CanSafelyClose && app.LocalSaveError is null && app.OperationError is null &&
            app.Synchronization is { WorkspaceId: not null, LocalRevision: not null, Error: null, Diverged: false,
                Phase: WorkspaceSynchronizationPhase.Idle, HasUnpublishedChanges: false },
            "The logical handoff requires an idle, healthy, current and completely published durable Workspace.");
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(true);
    }
}
