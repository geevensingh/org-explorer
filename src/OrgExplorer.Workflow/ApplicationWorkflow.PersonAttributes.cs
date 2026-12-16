using System.Text.Json;

namespace OrgExplorer.Workflow;

public enum PersonTextField
{
    DirectoryName, PreferredName, Alias, JobTitle, Department,
    OfficeBuilding, OfficeNumber, OfficeState, OfficeCountry, LinkedInProfileUrl
}

public interface IProfileLinkOpener
{
    void Open(Uri profileUrl);
}

public partial interface IApplicationWorkflow
{
    void RetainPersonTextDraft(PersonProfile basis, PersonTextField field, string? value);
    PersonProfile? SavePersonTextDraft(PersonProfile basis, PersonTextField field, string? value);
    void DiscardPersonTextDraft(PersonProfile basis, PersonTextField field);
}

public sealed partial class ApplicationWorkflow
{
    private readonly IProfileLinkOpener? profileLinkOpener;
    private readonly Dictionary<(string Email, PersonTextField Field), string?> retainedPersonTextDrafts = [];
    private readonly Dictionary<(string Email, PersonTextField Field), int> personTextSaveRequests = [];
    private bool HasRetainedPersonTextDrafts { get { lock (profileDraftGate) return retainedPersonTextDrafts.Count != 0; } }

    public void RetainPersonTextDraft(PersonProfile basis, PersonTextField field, string? value)
    {
        lock (profileDraftGate)
        {
            var key = (basis.Email.ToLowerInvariant(), field);
            if (field == PersonTextField.PreferredName && value == basis.PreferredName &&
                !personTextSaveRequests.ContainsKey(key) && !failedSaves.ContainsKey($"profile:{key.Item1}:{field}") &&
                people.TryGetValue(basis.Email, out var current) && current.PreferredName == basis.PreferredName)
                retainedPersonTextDrafts.Remove(key);
            else retainedPersonTextDrafts[key] = value;
        }
    }

    public bool OpenLinkedInProfile(string email)
    { lock (workspaceGate) return OpenLinkedInProfileCore(email); }

    private bool OpenLinkedInProfileCore(string email)
    {
        if (workspace is null || !people.TryGetValue(email, out var person)) return Fail("Open a Person first.");
        if (person.LinkedInProfileUrl is null) return Fail("No LinkedIn URL is stored for this Person.");
        try
        {
            var validated = ValidateText(JsonSerializer.SerializeToElement(person.LinkedInProfileUrl),
                PersonTextField.LinkedInProfileUrl, $"{person.Email}.linkedInProfileUrl");
            if (profileLinkOpener is null) return Fail("Browser opening is unavailable.");
            profileLinkOpener.Open(new Uri(validated!, UriKind.Absolute));
            Status = "Opened LinkedIn in your browser.";
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IOException or
                                   UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return Fail("LinkedIn could not be opened: " + ex.Message); }
    }

    public bool EditPersonText(string email, PersonTextField field, string? value)
        => CanBeginLocalSave() && TrackLocalSave(() => EditPersonTextLocked(email, field, value));

    private bool EditPersonTextLocked(string email, PersonTextField field, string? value)
    { lock (workspaceGate) return EditPersonTextCore(email, field, value); }

    public PersonProfile? SavePersonTextDraft(PersonProfile basis, PersonTextField field, string? value)
    {
        var key = (basis.Email.ToLowerInvariant(), field);
        lock (profileDraftGate)
        {
            personTextSaveRequests[key] = personTextSaveRequests.GetValueOrDefault(key) + 1;
            if (field == PersonTextField.PreferredName)
                retainedPersonTextDrafts.TryAdd(key, value);
        }
        try { return CanBeginLocalSave() ? TrackLocalSave(() => SavePersonTextDraftCore(basis, field, value)) : null; }
        finally
        {
            lock (profileDraftGate)
                if (--personTextSaveRequests[key] == 0) personTextSaveRequests.Remove(key);
        }
    }

    private PersonProfile? SavePersonTextDraftCore(PersonProfile basis, PersonTextField field, string? value)
    {
        lock (workspaceGate)
        {
            if (localSqlite && !RefreshWorkspaceCore(onlyIfRevisionChanged: true))
            {
                SaveFailed($"profile:{basis.Email.ToLowerInvariant()}:{field}",
                    "Profile field NOT saved. Draft retained; restore local storage and retry. " + Status);
                return null;
            }
            if (!Enum.IsDefined(field))
            {
                EditPersonTextCore(basis.Email, field, value);
                return null;
            }
            if (workspace is null ||
                !people.TryGetValue(basis.Email, out var current) ||
                ReadText(current, field) != ReadText(basis, field))
            {
                SaveFailed($"profile:{basis.Email.ToLowerInvariant()}:{field}",
                    "Profile field changed externally while a draft was unsaved; changes are NOT saved locally. " +
                    "Discard the draft before editing the delivered value.");
                return null;
            }
            if (!EditPersonTextCore(basis.Email, field, value, clearMatchingDirectoryName: true)) return null;
            lock (profileDraftGate)
            {
                var key = (basis.Email.ToLowerInvariant(), field);
                if (retainedPersonTextDrafts.TryGetValue(key, out var latest) && latest == value &&
                    personTextSaveRequests[key] == 1)
                    retainedPersonTextDrafts.Remove(key);
            }
            return people[basis.Email];
        }
    }

    public void DiscardPersonTextDraft(PersonProfile basis, PersonTextField field)
    {
        if (localSqlite) { DiscardPersonTextDraftCore(basis, field); return; }
        lock (workspaceGate)
            DiscardPersonTextDraftCore(basis, field);
    }

    private void DiscardPersonTextDraftCore(PersonProfile basis, PersonTextField field)
    {
        if (!Enum.IsDefined(field))
        {
            Fail("Choose a supported textual Person field to cancel.");
            return;
        }
        failedSaves.TryRemove($"profile:{basis.Email.ToLowerInvariant()}:{field}", out _);
        lock (profileDraftGate) retainedPersonTextDrafts.Remove((basis.Email.ToLowerInvariant(), field));
        Status = "Person text entry cancelled. Independent writing and storage errors are retained.";
    }

    private bool EditPersonTextCore(string email, PersonTextField field, string? value, bool clearMatchingDirectoryName = false)
    {
        if (workspace is null || !people.TryGetValue(email, out var person)) return Fail("Open a Person first.");
        try
        {
            if (!Enum.IsDefined(field)) throw new FormatException("Choose a supported textual Person field; email is not editable.");
            var property = TextFields.Single(f => f.Field == field).Property;
            var validated = ValidateText(JsonSerializer.SerializeToElement(value), field, $"{person.Email}.{property}");
            if (clearMatchingDirectoryName && field == PersonTextField.PreferredName &&
                validated is not null && person.DirectoryName is not null &&
                string.Equals(validated.Trim(), person.DirectoryName.Trim(), StringComparison.OrdinalIgnoreCase))
                validated = null;
            var proposed = new Dictionary<string, PersonProfile>(people, StringComparer.OrdinalIgnoreCase)
            { [person.Email] = WithText(person, field, validated) };
            var history = CaptureLocalHistory(person, proposed[person.Email], property);
            if (!Save(proposed, batches, history: history, operation: $"profile:{email.ToLowerInvariant()}:{field}")) return false;
            if (field == PersonTextField.PreferredName) AcceptIndependentProfileChange(person, proposed[person.Email]);
            people = proposed;
            profileHistory = history;
            InvalidateProjections();
            pending = null;
            Status = "Saved locally.";
            return true;
        }
        catch (FormatException ex)
        {
            return SaveFailed($"profile:{email.ToLowerInvariant()}:{field}",
                "Edit rejected; changes are NOT saved locally: " + ex.Message);
        }
    }

    private static readonly (PersonTextField Field, string Property, string Label)[] TextFields =
    [
        (PersonTextField.DirectoryName, "displayName", "Directory name"),
        (PersonTextField.PreferredName, "preferredName", "Preferred name"),
        (PersonTextField.Alias, "alias", "Alias"),
        (PersonTextField.JobTitle, "jobTitle", "Job title"),
        (PersonTextField.Department, "department", "Department"),
        (PersonTextField.OfficeBuilding, "officeBuilding", "Office building"),
        (PersonTextField.OfficeNumber, "officeNumber", "Office number"),
        (PersonTextField.OfficeState, "officeState", "Office state"),
        (PersonTextField.OfficeCountry, "officeCountry", "Office country"),
        (PersonTextField.LinkedInProfileUrl, "linkedInProfileUrl", "LinkedIn URL")
    ];

    private static string? ValidateText(JsonElement value, PersonTextField field, string scope)
    {
        var text = Text(value, scope);
        if (text is not null && field == PersonTextField.LinkedInProfileUrl &&
            (!text.StartsWith("https://", StringComparison.Ordinal) || text.Any(char.IsWhiteSpace) ||
             !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
             uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host)))
            throw new FormatException($"{scope}: expected an absolute HTTPS URL or null; use https:// or clear the link.");
        return text;
    }

    private static string? ReadText(PersonProfile person, PersonTextField field) => field switch
    {
        PersonTextField.DirectoryName => person.DirectoryName,
        PersonTextField.PreferredName => person.PreferredName,
        PersonTextField.Alias => person.Alias,
        PersonTextField.JobTitle => person.JobTitle,
        PersonTextField.Department => person.Department,
        PersonTextField.OfficeBuilding => person.OfficeBuilding,
        PersonTextField.OfficeNumber => person.OfficeNumber,
        PersonTextField.OfficeState => person.OfficeState,
        PersonTextField.OfficeCountry => person.OfficeCountry,
        PersonTextField.LinkedInProfileUrl => person.LinkedInProfileUrl,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    private static PersonProfile WithText(PersonProfile person, PersonTextField field, string? value) => field switch
    {
        PersonTextField.DirectoryName => person with { DirectoryName = value },
        PersonTextField.PreferredName => person with { PreferredName = value },
        PersonTextField.Alias => person with { Alias = value },
        PersonTextField.JobTitle => person with { JobTitle = value },
        PersonTextField.Department => person with { Department = value },
        PersonTextField.OfficeBuilding => person with { OfficeBuilding = value },
        PersonTextField.OfficeNumber => person with { OfficeNumber = value },
        PersonTextField.OfficeState => person with { OfficeState = value },
        PersonTextField.OfficeCountry => person with { OfficeCountry = value },
        PersonTextField.LinkedInProfileUrl => person with { LinkedInProfileUrl = value },
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
}
