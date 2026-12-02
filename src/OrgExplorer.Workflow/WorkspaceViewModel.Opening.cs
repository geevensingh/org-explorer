namespace OrgExplorer.Workflow;

public sealed partial class WorkspaceViewModel
{
    private readonly TimeProvider openingClock;
    private readonly object openingPresentationGate = new();
    private WorkspaceOpening? openingSnapshot;
    private long openingStarted;
    private TimeSpan openingElapsed;
    private int openingRequest;

    public event EventHandler? WorkspaceOpeningChanged;
    public bool CancelWorkspaceOpening(Guid attemptId) => workflow.CancelWorkspaceOpening(attemptId);
    public WorkspaceOpening? Opening { get { lock (openingPresentationGate) return openingSnapshot; } }
    public WorkspaceOpeningPresentation? OpeningPresentation
    {
        get
        {
            lock (openingPresentationGate)
                return openingSnapshot is { } attempt ? new(attempt,
                    attempt.Outcome == WorkspaceOpeningOutcome.Opening
                        ? openingClock.GetElapsedTime(openingStarted) : openingElapsed) : null;
        }
    }

    private void ForwardOpeningChange(object? sender, EventArgs e)
    {
        if (workflow.Opening is not { } attempt) return;
        // Terminal results include settled navigation, not just the storage operation.
        if (attempt.Outcome != WorkspaceOpeningOutcome.Opening && Volatile.Read(ref openingRequest) != 0) return;
        AcceptOpening(attempt);
    }

    private void AcceptOpening(WorkspaceOpening attempt)
    {
        lock (openingPresentationGate)
        {
            if (openingSnapshot?.AttemptId != attempt.AttemptId) openingStarted = openingClock.GetTimestamp();
            openingElapsed = openingClock.GetElapsedTime(openingStarted);
            openingSnapshot = attempt;
        }
        PropertyChanged?.Invoke(this, new(nameof(Opening)));
        PropertyChanged?.Invoke(this, new(nameof(OpeningPresentation)));
        WorkspaceOpeningChanged?.Invoke(this, EventArgs.Empty);
    }
}
