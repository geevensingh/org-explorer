namespace OrgExplorer.Workflow.Updates;

public enum UpdateNoticeKind { None, Progress, Failure }

public static class UpdateNoticeClassifier
{
    public static UpdateNoticeKind Classify(ReleaseCheckStatus status) => status switch
    {
        ReleaseCheckStatus.VerificationFailed or ReleaseCheckStatus.NotConfigured or
            ReleaseCheckStatus.Failed => UpdateNoticeKind.Failure,
        _ => UpdateNoticeKind.None
    };

    public static UpdateNoticeKind Classify(UpdateInstallStatus status) => status switch
    {
        UpdateInstallStatus.Downloading or UpdateInstallStatus.Verifying or
            UpdateInstallStatus.WaitingForLocalWork or UpdateInstallStatus.Restarting => UpdateNoticeKind.Progress,
        UpdateInstallStatus.DownloadFailed or UpdateInstallStatus.VerificationFailed or
            UpdateInstallStatus.LocalWorkBlocked or UpdateInstallStatus.InstallFailed => UpdateNoticeKind.Failure,
        _ => UpdateNoticeKind.None
    };
}
