param(
    [Parameter(Mandatory)]
    [ValidateSet('core', 'filesystem', 'desktop-people', 'desktop-workspace', 'high-resolution-reading', 'high-resolution-context')]
    [string]$Worker,
    [Parameter(Mandatory)][string]$ProducerAttempt,
    [string]$Repository = $env:GITHUB_REPOSITORY,
    [string]$Revision = $env:GITHUB_SHA,
    [string]$RunId = $env:GITHUB_RUN_ID,
    [string]$ExecutionAttempt = $env:GITHUB_RUN_ATTEMPT,
    [AllowEmptyString()][string]$ArtifactId,
    [string]$OutputPath = $env:GITHUB_OUTPUT,
    [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent)
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\TimingPolicy.ps1"
if ($Repository -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z' -or
    $Revision -cnotmatch '^[0-9a-f]{40}\z' -or $RunId -cnotmatch '^[1-9][0-9]*\z' -or
    $ProducerAttempt -cnotmatch '^[1-9][0-9]*\z' -or $ProducerAttempt -cne $ExecutionAttempt -or
    [string]::IsNullOrWhiteSpace($OutputPath)) {
    throw 'Receipt requires the actual execution repository, candidate, run, captured attempt and output channel.'
}
$partition = switch -CaseSensitive ($Worker) {
    desktop-people { 'people' }
    desktop-workspace { 'workspace' }
    high-resolution-reading { 'reading' }
    high-resolution-context { 'context' }
    default { '' }
}
if (($partition -or $ArtifactId) -and $ArtifactId -cnotmatch '^[1-9][0-9]*\z') {
    throw "$Worker requires a successful evidence upload with a nonempty exact artifact ID."
}
$contractVersion = Get-SourceCiAcceptanceVersion -Revision $Revision -SourceDirectory $SourceDirectory
if (!$contractVersion) {
    throw 'Authenticated candidate does not contain a supported CI receipt acceptance contract.'
}
$policy = Get-ApprovedCiAcceptancePolicy $contractVersion
$receipt = if ($policy.version -ceq 'ci-two-tier-v2') {
    [ordered]@{
        schemaVersion = $policy.receiptSchemaVersion; contractVersion = $policy.version
        tier = $policy.tier; worker = $Worker
        selection = (Get-LowerTierWorkerSelection $policy.version $Worker)
        repository = $Repository; revision = $Revision; runId = $RunId; producerAttempt = $ProducerAttempt
        artifactId = $ArtifactId; artifactName = if ($ArtifactId) { "$Worker-attempt-$ProducerAttempt" } else { $null }
    }
} else {
    [ordered]@{
        schemaVersion = 1; contractVersion = $policy.version; worker = $Worker
        repository = $Repository; revision = $Revision; runId = $RunId; producerAttempt = $ProducerAttempt
        artifactId = $ArtifactId; artifactName = if ($ArtifactId) { "$Worker-attempt-$ProducerAttempt" } else { $null }
    }
}
$json = $receipt | ConvertTo-Json -Compress
$key = if ($partition) { $partition } else { 'receipt' }
"$key=$json" | Add-Content -LiteralPath $OutputPath -Encoding utf8NoBOM
$json
