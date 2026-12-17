namespace OrgExplorer.Workflow;

public sealed record SnapshotPerson(
    string Email,
    string? DirectoryName,
    string? PreferredName,
    string? Alias,
    string? JobTitle,
    string? Department,
    string? OfficeState,
    string? OfficeCountry,
    string? LinkedInProfileUrl,
    string? ManagerEmail,
    bool Archived,
    PersonCategory Category);

public sealed record SnapshotPeople(
    Guid WorkspaceId,
    Guid Revision,
    IReadOnlyList<SnapshotPerson> People);

public static class WorkspaceSnapshotReader
{
    public static SnapshotPeople ReadPeople(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A synchronization folder or .oesnapshot file path is required.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        var normalized = Path.GetPathRoot(fullPath) is { } root && fullPath.Length > root.Length
            ? Path.TrimEndingDirectorySeparator(fullPath)
            : fullPath;
        ApplicationWorkflow.RejectSnapshotLinks(normalized);
        if (Directory.Exists(normalized))
            return ReadFromFolder(normalized);
        if (!File.Exists(normalized))
            throw new FileNotFoundException("Snapshot path was not found.", normalized);
        if (!string.Equals(Path.GetExtension(normalized), ".oesnapshot", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A snapshot file must have the .oesnapshot extension.", nameof(path));
        var delivered = ApplicationWorkflow.ReadDeliveredSnapshot(normalized);
        var validatedPeople = ApplicationWorkflow.ValidateDeliveredSnapshotPeople(delivered);
        return ProjectPeople(delivered.Data, validatedPeople);
    }

    private static SnapshotPeople ReadFromFolder(string folder)
    {
        var files = Directory.GetFiles(folder, "*.oesnapshot").Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
            throw new IOException("No complete Workspace snapshot (.oesnapshot) was found in the synchronization folder.");
        var delivered = files.Select(ApplicationWorkflow.ReadDeliveredSnapshot).ToArray();
        var validatedByHash = new Dictionary<string, Dictionary<string, PersonProfile>>(StringComparer.Ordinal);
        foreach (var item in delivered)
        {
            if (!validatedByHash.ContainsKey(item.Hash))
                validatedByHash[item.Hash] = ApplicationWorkflow.ValidateDeliveredSnapshotPeople(item);
            ApplicationWorkflow.ValidateDeliveredSnapshotConsistency(delivered, item);
        }
        var heads = ApplicationWorkflow.FindDeliveredSnapshotHeads(delivered);
        if (heads.Length == 0)
            throw new FormatException(
                "Synchronization folder snapshots contain cyclic revision ancestry with no unique head.");
        if (heads.Length > 1)
            throw new IOException(
                "Divergent complete Workspace versions were found in the synchronization folder. " +
                "Resolve divergence in Org explorer or pass a specific .oesnapshot file.");
        var latest = heads[0];
        return ProjectPeople(latest.Data, validatedByHash[latest.Hash]);
    }

    private static SnapshotPeople ProjectPeople(
        ApplicationWorkflow.LogicalSnapshot data, Dictionary<string, PersonProfile> loaded)
    {
        var projected = loaded.Values
            .OrderBy(person => person.Email, StringComparer.OrdinalIgnoreCase)
            .Select(person => new SnapshotPerson(
                person.Email,
                person.DirectoryName,
                person.PreferredName,
                person.Alias,
                person.JobTitle,
                person.Department,
                person.OfficeState,
                person.OfficeCountry,
                person.LinkedInProfileUrl,
                person.ManagerEmail,
                person.Archived,
                PersonCategories.FromEmail(person.Email)))
            .ToArray();
        return new(data.WorkspaceId, data.Revision, Array.AsReadOnly(projected));
    }
}
