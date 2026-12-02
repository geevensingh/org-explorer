namespace OrgExplorer.Workflow;

public enum WorkspaceOpeningStep { Checking, Creating, Reading, Preparing }
public enum WorkspaceOpeningOutcome { Opening, Ready, Failed, Cancelled }

public sealed record WorkspaceOpening(Guid AttemptId, string Path, WorkspaceOpenMode Mode,
    WorkspaceOpeningStep Step, IReadOnlyList<WorkspaceOpeningStep> CompletedSteps,
    WorkspaceOpeningOutcome Outcome = WorkspaceOpeningOutcome.Opening, string? Error = null)
{
    public bool CanCancel { get; init; }
    public bool CancellationRequested { get; init; }
    public bool CreatedWorkspace { get; init; }
    public string? FailureReason { get; init; }
    public string? TechnicalDetails { get; init; }

    public static string Describe(WorkspaceOpeningStep step) => step switch
    {
        WorkspaceOpeningStep.Checking => "Checking location and format",
        WorkspaceOpeningStep.Creating => "Creating local Workspace",
        WorkspaceOpeningStep.Reading => "Reading and validating saved data",
        WorkspaceOpeningStep.Preparing => "Preparing local access",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}

public sealed record WorkspaceOpeningPresentation(WorkspaceOpening Attempt, TimeSpan Elapsed)
{
    public string Heading => Attempt.CancellationRequested ? "Cancelling..." : "Opening workspace";
    public string SafeStopMessage => Attempt.CancellationRequested
        ? "Waiting for current work and local resources to stop safely. Opening has not finished." : "";
    public bool ShowCancel => Attempt.CanCancel || Attempt.CancellationRequested;
    public bool IsTakingLonger => Attempt.Outcome == WorkspaceOpeningOutcome.Opening &&
        Elapsed >= TimeSpan.FromSeconds(10);
    public string CurrentStep => WorkspaceOpening.Describe(Attempt.Step);
    public string CompletedSteps => string.Join("\n", Attempt.CompletedSteps.Select(WorkspaceOpening.Describe));
    public string ElapsedText => $"Elapsed: {Math.Floor(Elapsed.TotalSeconds * 10) / 10:F1} seconds";
    public string Diagnostics => $"Workspace: {Attempt.Path}\nAttempt: {Attempt.AttemptId}\nMode: {Attempt.Mode}\n" +
        $"Outcome: {Attempt.Outcome}\nCancellation requested: {Attempt.CancellationRequested}\n" +
        $"Workspace created: {Attempt.CreatedWorkspace}\n" +
        $"Current step: {CurrentStep}\nCompleted steps:\n{CompletedSteps}\n" +
        $"{ElapsedText}" + (Attempt.Error is { } error ? $"\nError: {error}" : "");
}
