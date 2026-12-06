using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static class ProfileSubmission
{
    internal static readonly (string Control, Func<PersonProfile, string?> Read)[] TextFields =
    [
        ("DirectoryNameEditor", person => person.DirectoryName),
        ("Alias", person => person.Alias),
        ("JobTitle", person => person.JobTitle),
        ("Department", person => person.Department),
        ("OfficeBuilding", person => person.OfficeBuilding),
        ("OfficeNumber", person => person.OfficeNumber),
        ("OfficeState", person => person.OfficeState),
        ("OfficeCountry", person => person.OfficeCountry),
        ("LinkedInProfileUrl", person => person.LinkedInProfileUrl)
    ];

    internal sealed record Control(string Name, string HelpText, bool Enabled, bool Offscreen,
        Func<string> ReadValue, Func<Action> PrepareInvoke);
    internal sealed record Controls(Func<string, Control?> Find)
    {
        internal Control Required(string id) =>
            Find(id) ?? throw new InvalidOperationException("Missing actual UI control: " + id);
    }
    internal sealed record Submission(string Owner, string Workspace, bool Editing, IReadOnlyList<string?> Text,
        bool HasTeamName, string? TeamName);
    private sealed record Prepared(Submission Submission, Action Invoke);

    internal static Submission Save(Func<Controls> observe, Action<Func<bool>> awaitState, string? expectedOwner = null)
    {
        string? owner = null;
        var prepared = ControlReadiness.AwaitControl(() =>
        {
            var controls = observe();
            var currentOwner = controls.Required("Email").Name;
            if (expectedOwner is not null && expectedOwner != currentOwner)
                throw new InvalidOperationException("The explicit profile Save expectation belongs to a different owner.");
            if (owner is not null && owner != currentOwner)
                throw new InvalidOperationException("The explicit profile Save owner changed during preparation.");
            owner = currentOwner;
            var editing = !controls.Required("ProfileEditingState").Offscreen;
            if (!editing)
                throw new InvalidOperationException("The explicit profile Save owner is not editing.");
            var workspace = controls.Required("WorkspaceChrome").HelpText;
            if (string.IsNullOrWhiteSpace(workspace)) return null!;
            var text = TextFields.Select(field =>
                controls.Required(field.Control).ReadValue() is { Length: > 0 } value ? value : null).ToArray();
            var team = controls.Find("TeamNameEditor");
            var hasTeamName = team is { Offscreen: false };
            var teamName = hasTeamName && team!.ReadValue() is { Length: > 0 } name ? name : null;
            var save = controls.Required("SaveProfile");
            if (!save.Enabled) return null!;
            return new Prepared(new(owner, workspace, editing, text, hasTeamName, teamName), save.PrepareInvoke());
        }, current => current is not null, awaitState);
        prepared.Invoke();
        return prepared.Submission;
    }
}
