param(
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string]$ExpectedRevision,
    [string]$ResultsDirectory = '.ci-results\higher-tier-graph',
    [string]$RunId = $env:GITHUB_RUN_ID,
    [string]$RunAttempt = $env:GITHUB_RUN_ATTEMPT
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\HigherTierGraphSuite.ps1"
. "$PSScriptRoot\ScaleRunner.ps1"

$selection = @{
    schemaVersion = 1
    tier = 'higher-tier-validation'
    contractVersion = $null
    selectionId = 'higher-tier-graph-v1'
    filter = $HigherTierGraphFilter
    excludedFromLowerTierFilter = $LowerTierCoreFilter
    workload = 'OrgExplorer.Core.Tests'
    requiredTests = @($HigherTierGraphTests)
    invocationId = [guid]::NewGuid().ToString('N')
    runId = if ($RunId) { $RunId } else { 'local' }
    runAttempt = if ($RunAttempt) { $RunAttempt } else { 'local' }
    configuration = $null
    configurationErrors = @()
}

Invoke-ScaleSuite -Suite 'higher-tier-graph' -Label 'Higher-tier graph correctness' `
    -ResultsDirectory $ResultsDirectory -ExpectedRevision $ExpectedRevision `
    -Selection $selection -Verify {
        param($run, $build)
        $acceptanceVersion = Get-SourceCiAcceptanceVersion -Revision $state.revision -SourceDirectory $root
        if (!$acceptanceVersion) {
            throw 'Authenticated candidate does not declare a two-tier higher-tier graph selection.'
        }
        $policy = Get-ApprovedCiAcceptancePolicy $acceptanceVersion
        if (!$policy.higherTierGraphSelector -or !@($policy.higherTierGraphTests).Count) {
            throw 'Authenticated candidate acceptance contract does not define a higher-tier graph selection.'
        }
        $selection.contractVersion = $policy.version
        $selection.selectionId = $policy.higherTierGraphSelectionId
        $selection.filter = $policy.higherTierGraphSelector
        $selection.excludedFromLowerTierFilter = $policy.coreSelector
        $selection.requiredTests = @($policy.higherTierGraphTests)
        try { $selection.configuration = Get-HigherTierGraphConfiguration }
        catch { $selection.configurationErrors += "Higher-tier graph configuration unavailable: $($_.Exception.Message)" }
        # Keep the isolated build tree path short enough for Windows MAX_PATH in deep worktrees.
        $graphBuild = Join-Path $root ('.ci-results\b-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        try {
            Invoke-ScaleProcess restore dotnet @('restore', '--artifacts-path', $graphBuild,
                'tests\OrgExplorer.Core.Tests', '--locked-mode')
            Invoke-ScaleProcess test dotnet @('test', '--artifacts-path', $graphBuild,
                'tests\OrgExplorer.Core.Tests', '-c', 'Release', '--no-restore',
                '--filter', $policy.higherTierGraphSelector, '--logger', 'trx', '--results-directory', $run)
            $null = Assert-HigherTierGraphResults -Directory $run
        } finally {
            if (Test-Path -LiteralPath $graphBuild) { Remove-Item -LiteralPath $graphBuild -Recurse -Force }
        }
    }
