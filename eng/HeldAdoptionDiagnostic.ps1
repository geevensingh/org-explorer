function Invoke-HeldAdoptionDiagnostic {
    param(
        [Parameter(Mandatory)][string]$ExpectedRevision,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][string]$RunAttempt,
        [string]$RepositoryPath = (Split-Path $PSScriptRoot -Parent),
        [string]$BaselineRevision = '3bfff2af66ab289fe79f1bd9c629bc893d93d42c',
        [scriptblock]$RunLane = {
            param($Root)
            & (Join-Path $Root 'eng\Run-CiLane.ps1') desktop -DesktopPartition workspace
        }
    )
    $ErrorActionPreference = 'Stop'
    $root = [IO.Path]::GetFullPath($RepositoryPath).TrimEnd('\')
    $oldFlag = $env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC
    $oldSource = $env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION
    $invoked = $false
    $returned = $false
    $precheckPassed = $false
    $failure = $null
    $actual = $null
    $protected = @('src', 'eng/Run-CiLane.ps1', 'eng/DesktopResults.ps1', 'eng/TimingPolicy.ps1',
        'eng/desktop-timing-policy.json', 'eng/high-resolution-timing-policy.json',
        'tests/DesktopScenarios.json', 'tests/DesktopPartitions.json')
    function Assert-DiagnosticSource {
        if ($ExpectedRevision -cnotmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$' -or
            $BaselineRevision -cnotmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$' -or
            $env:GITHUB_SHA -cne $ExpectedRevision -or $RunId -cnotmatch '^[1-9][0-9]*$' -or
            $RunAttempt -cnotmatch '^[1-9][0-9]*$' -or $env:GITHUB_RUN_ID -cne $RunId -or
            $env:GITHUB_RUN_ATTEMPT -cne $RunAttempt -or
            $env:GITHUB_REPOSITORY -cne 'geevensingh/org-explorer' -or
            $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
            $env:GITHUB_WORKFLOW_SHA -cne $ExpectedRevision -or
            $env:GITHUB_WORKFLOW_REF -cne 'geevensingh/org-explorer/.github/workflows/ci.yml@refs/heads/geevensingh-held-adoption-fixture') {
            throw 'Diagnostic source/repository/workflow/run binding is invalid.'
        }
        if (![OperatingSystem]::IsWindows() -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
            $env:GITHUB_REF -cne 'refs/heads/geevensingh-held-adoption-fixture' -or
            $env:HELD_DIAGNOSTIC_CONFLICTING_SELECTIONS -eq 'true') {
            throw 'Only the explicitly selected diagnostic branch on hosted Windows may run this observation.'
        }
        if ((Get-Location).Path.TrimEnd('\') -cne $root -or ![IO.Path]::IsPathFullyQualified($root)) {
            throw 'Diagnostic execution must start in its actual source root, never an overlay or relative directory.'
        }
        if (!$env:LANE_STARTED_AT) { throw 'The original before-setup execution clock is required.' }
        $null = [DateTimeOffset]::Parse($env:LANE_STARTED_AT)
        $top = & git -C $root rev-parse --show-toplevel
        if ($LASTEXITCODE -ne 0 -or [IO.Path]::GetFullPath($top.Trim()).TrimEnd('\') -cne $root) {
            throw 'Diagnostic checkout root is not the selected source.'
        }
        $head = & git -C $root rev-parse HEAD
        if ($LASTEXITCODE -ne 0 -or $head.Trim() -cne $ExpectedRevision) { throw 'Diagnostic HEAD differs from its dispatched source.' }
        $dirty = @(& git -C $root status --porcelain --untracked-files=normal)
        if ($LASTEXITCODE -ne 0 -or $dirty.Count) { throw 'Diagnostic source must be clean.' }
        & git -C $root merge-base --is-ancestor $BaselineRevision HEAD
        if ($LASTEXITCODE -ne 0) { throw 'Diagnostic source must include the approved integration baseline.' }
        & git -C $root diff --quiet $BaselineRevision HEAD -- @protected
        if ($LASTEXITCODE -ne 0) { throw 'Product, original runner, selections or timing policies differ from the approved baseline.' }
    }
    try {
        Assert-DiagnosticSource
        $actual = (& git -C $root rev-parse HEAD).Trim()
        $precheckPassed = $true
        $env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC = '1'
        $env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION = $actual
        $invoked = $true
        & $RunLane $root
        $returned = $true
        Assert-DiagnosticSource
    } catch {
        $failure = $_
        throw
    } finally {
        $env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC = $oldFlag
        $env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION = $oldSource
        try {
            $directory = Join-Path $root '.ci-results'
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
            @{
                schemaVersion = 1; diagnosticOnly = $true; complete = $false
                outcome = 'Nonaccepting diagnostic; never candidate acceptance or a baseline'
                expectedRevision = $ExpectedRevision; observedRevision = $actual; baselineRevision = $BaselineRevision
                repository = $env:GITHUB_REPOSITORY; workflowRef = $env:GITHUB_WORKFLOW_REF; workflowRevision = $env:GITHUB_WORKFLOW_SHA
                runId = $RunId; runAttempt = $RunAttempt; precheckPassed = $precheckPassed
                runnerInvoked = $invoked; runnerReturned = $returned; postcheckPassed = ($returned -and !$failure)
                observedRunnerOutcome = if (!$invoked) { 'NotRun' } elseif ($returned) { 'Returned' } else { 'Threw' }
                error = if ($failure) { $failure.Exception.Message } else { $null }
                invocation = @('eng\Run-CiLane.ps1', 'desktop', '-DesktopPartition', 'workspace')
                workingDirectory = $root; laneStartedAt = $env:LANE_STARTED_AT
                originalExecution = '.ci-results\desktop-workspace\execution.json'
                originalScenarios = '.ci-results\desktop-workspace\scenarios.json'
                originalVerdictsUnchanged = $true
                limits = '900s whole runner execution; 15m hosted watchdog; original 20s observers and 1s actual held adoption'
                completeness = 'Missing/partial component or phase records, refused output, interruption or absent terminal evidence are incomplete, never zero cost or an inferred at-kill state.'
            } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $directory 'held-adoption-diagnostic.json')
        } catch {
            Write-Warning "Nonaccepting diagnostic receipt could not be written: $($_.Exception.GetType().Name)" -WarningAction Continue
        }
    }
}
