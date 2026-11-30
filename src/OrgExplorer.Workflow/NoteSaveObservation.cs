using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace OrgExplorer.Workflow;

public sealed record NoteSaveObservation(
    string Phase, long Timestamp, int ThreadId, NoteScope Scope, Guid Id, string Owner,
    string TitleSha256, string WritingSha256, Guid SubmissionId, long? CurrentGeneration,
    long? SubmittedGeneration, bool? Retained = null, bool? Accepted = null,
    Guid? StoragePhaseId = null, bool CoveredSubmission = false, long ObservationTicks = 0)
{
    public static NoteSaveObservation Capture(string phase, NoteDraft basis, string title, string writing,
        Guid submission = default, long? currentGeneration = null, long? submittedGeneration = null,
        bool? retained = null, bool? accepted = null)
    {
        var timestamp = Stopwatch.GetTimestamp();
        return new(phase, timestamp, Environment.CurrentManagedThreadId, basis.Scope, basis.Id, basis.OwnerEmail,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title))),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(writing))),
            submission, currentGeneration, submittedGeneration, retained, accepted);
    }
}

public interface INoteSaveObserver : IWorkspaceFileObserver
{
    NoteSaveObservation? CurrentNotification { get; }
    void ObserveNoteSave(NoteSaveObservation observation);
}

public partial interface IApplicationWorkflow
{
    INoteSaveObserver? NoteSaveObserver => null;
}

public sealed partial class ApplicationWorkflow
{
    public INoteSaveObserver? NoteSaveObserver => fileObserver as INoteSaveObserver;
}
