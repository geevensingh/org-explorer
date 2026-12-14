$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"
$checks = 0
function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Message) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected $Message
}

$root = Join-Path $PSScriptRoot '..'
$gitTemplate = Join-Path $root ('.test-workspaces\release-git-template-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $gitTemplate -Force | Out-Null
$previousGitTemplateDir = $env:GIT_TEMPLATE_DIR
$previousGitNoSystem = $env:GIT_CONFIG_NOSYSTEM
$previousGitGlobal = $env:GIT_CONFIG_GLOBAL
$env:GIT_TEMPLATE_DIR = $gitTemplate
$env:GIT_CONFIG_NOSYSTEM = '1'
$env:GIT_CONFIG_GLOBAL = 'NUL'

function Invoke-FixtureFastImport {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][object[]]$Commits,
        [string]$HeadRef = ''
    )
    $utf8 = [Text.UTF8Encoding]::new($false)
    $ms = [IO.MemoryStream]::new()
    $marks = @{}
    $nextMark = 1
    $writeLine = {
        param([string]$Line)
        $b = $utf8.GetBytes($Line + "`n")
        $ms.Write($b, 0, $b.Length)
    }
    try {
        foreach ($c in $Commits) {
            $mark = $nextMark++
            $marks[$c.name] = $mark
            $ts = 1733700000 + $mark
            & $writeLine "commit refs/fixtures/$($c.name)"
            & $writeLine "mark :$mark"
            & $writeLine "committer Fixture <fixture@example.invalid> $ts +0000"
            $msgBytes = $utf8.GetBytes([string]$c.message)
            & $writeLine "data $($msgBytes.Length)"
            $ms.Write($msgBytes, 0, $msgBytes.Length)
            $ms.WriteByte(10)
            if ($c.Contains('from') -and ![string]::IsNullOrEmpty([string]$c.from)) {
                & $writeLine "from :$($marks[$c.from])"
            }
            if ($c.Contains('merge') -and ![string]::IsNullOrEmpty([string]$c.merge)) {
                & $writeLine "merge :$($marks[$c.merge])"
            }
            if ($c.Contains('deleteAll') -and $c.deleteAll) {
                & $writeLine 'deleteall'
            }
            if ($c.Contains('delete') -and $null -ne $c.delete) {
                foreach ($delPath in @($c.delete)) {
                    & $writeLine "D $delPath"
                }
            }
            if ($c.Contains('files') -and $null -ne $c.files) {
                foreach ($entry in $c.files.GetEnumerator()) {
                    $fileBytes = if ($entry.Value -is [byte[]]) { [byte[]]$entry.Value } else { $utf8.GetBytes([string]$entry.Value) }
                    & $writeLine "M 100644 inline $($entry.Key)"
                    & $writeLine "data $($fileBytes.Length)"
                    $ms.Write($fileBytes, 0, $fileBytes.Length)
                    $ms.WriteByte(10)
                }
            }
            if ($c.Contains('tags') -and $null -ne $c.tags) {
                foreach ($tagName in @($c.tags)) {
                    & $writeLine "reset refs/tags/$tagName"
                    & $writeLine "from :$mark"
                }
            }
        }
        if (![string]::IsNullOrEmpty($HeadRef)) {
            & $writeLine 'reset refs/heads/main'
            & $writeLine "from :$($marks[$HeadRef])"
        }
        & $writeLine 'done'
        $streamBytes = $ms.ToArray()
    } finally { $ms.Dispose() }

    $gitExe = Get-ReleaseGitExecutable
    $start = [Diagnostics.ProcessStartInfo]::new($gitExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('-C', $Root, 'fast-import', '--quiet')) { $start.ArgumentList.Add($arg) }
    $proc = [Diagnostics.Process]::Start($start)
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    try {
        $proc.StandardInput.BaseStream.Write($streamBytes, 0, $streamBytes.Length)
        $proc.StandardInput.BaseStream.Flush()
        $proc.StandardInput.Close()
        $proc.WaitForExit()
        $null = $stdoutTask.GetAwaiter().GetResult()
        $err = $stderrTask.GetAwaiter().GetResult()
        if ($proc.ExitCode -ne 0) { throw "Fixture fast-import failed: $err" }
    } finally {
        if (!$proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
        $proc.Dispose()
    }

    $refArgs = @('rev-parse') + @($Commits | ForEach-Object { "refs/fixtures/$($_.name)" })
    $shas = @(Invoke-ReleaseGitLines -Root $Root -Arguments $refArgs -FailureMessage 'Cannot resolve fixture fast-import commits.')
    $result = @{}
    for ($i = 0; $i -lt $Commits.Count; $i++) {
        $result[$Commits[$i].name] = $shas[$i].Trim()
    }
    return $result
}

Assert (Test-ProductImpact @('src/OrgExplorer.Workflow/ApplicationWorkflow.cs') @()) 'Shipped source must publish.'
Assert (!(Test-ProductImpact @('README.md', 'tests/new-test.cs', 'eng/Run-UiScale.ps1') @())) 'Repository docs/tests/test tooling alone must not publish.'
Assert (Test-ProductImpact @('docs/INSTALLATION.md') @('docs/INSTALLATION.md')) 'Shipped Markdown is a product change.'
Assert (Test-ProductImpact @('docs/new-help.md') @('docs/new-help.md')) 'Linked resources must not depend on an extension allowlist.'
Assert (Test-ProductImpact @('README.md', 'src/assets/new.png') @()) 'Mixed changes must publish.'
foreach ($path in @('src/runtime.json', 'schemas/person.json', 'assets/logo.png', 'NuGet.Config',
    'Directory.Build.props', '.config/dotnet-tools.json', 'eng/Package-Windows.ps1', '.github/workflows/release.yml')) {
    Assert (Test-ProductImpact @($path) @()) "Product dependency/build/packaging effect missing: $path"
}
Assert ((Get-NextReleaseVersion -InitialVersion '0.1.0') -ceq '0.1.0') 'First release uses the deliberate app baseline.'
Assert ((Get-NextReleaseVersion -InitialVersion '0.1.0' -LastVersion '0.1.9') -ceq '0.1.10') 'Versions increment the last successful publication, not source defaults.'
foreach ($version in @('01.2.3', '1.2.3-beta', '1.2.3.4', ' 1.2.3', "1.2.3`n", '1000000000.1.0')) {
    Rejects { Get-NextReleaseVersion -InitialVersion $version } "Noncanonical version accepted: $version"
}

# Live repository Compatibility contract & PR guardrail checks (runs before isolated fixtures mutate PR env vars).
Assert (Test-ProductImpact @('eng/CompatibilityContracts.ps1') @()) 'CompatibilityContracts.ps1 is part of production release scripts and must publish.'
Assert (!(Test-ProductImpact @('eng/compatibility-contracts.json') @())) 'eng/compatibility-contracts.json alone must not be an independent product trigger.'
$expectedContractIds = @(
    'import.schema',
    'packaging.identity',
    'update.protocol',
    'update.settings',
    'update.trust',
    'workspace.favorites',
    'workspace.note',
    'workspace.settings',
    'workspace.snapshot',
    'workspace.sqlite'
)
$liveManifestPath = Join-Path $root 'eng\compatibility-contracts.json'
Assert (Test-Path -LiteralPath $liveManifestPath -PathType Leaf) 'Tracked eng/compatibility-contracts.json manifest must exist.'
$parsedLiveManifest = Read-CompatibilityContractsManifest -Path $liveManifestPath
Assert ($parsedLiveManifest.schemaVersion -eq 1 -and
    (($parsedLiveManifest.contractIds -join ',') -ceq ($expectedContractIds -join ','))) 'Tracked manifest must declare schemaVersion 1 and all 10 canonical Compatibility contract IDs.'
$verifiedLive = Assert-CompatibilityContracts -Root $root
Assert ($verifiedLive.contracts['workspace.sqlite'].supportedWorkspaceVersion -eq 3 -and
    $verifiedLive.contracts['workspace.sqlite'].formatVersion -eq 3 -and
    (($verifiedLive.contracts['workspace.snapshot'].supportedVersions -join ',') -ceq '1,2') -and
    $verifiedLive.contracts['workspace.note'].schemaVersion -eq 1 -and
    $verifiedLive.contracts['workspace.favorites'].formatVersion -eq 1 -and
    $verifiedLive.contracts['import.schema'].schemaVersion -eq 1 -and
    $verifiedLive.contracts['import.schema'].schemaPath -ceq 'schemas/import-v1.schema.json' -and
    $verifiedLive.contracts['import.schema'].sha256 -ceq 'ae6e4bebc73493765deb7e2234de81331e99dfa12792fe25f1f6d7b9ee024d14' -and
    $verifiedLive.contracts['update.protocol'].protocolVersion -eq 1 -and
    $verifiedLive.contracts['update.trust'].schemaVersion -eq 1 -and
    $verifiedLive.contracts['update.trust'].manifestUrl -ceq 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json' -and
    @($verifiedLive.contracts['update.trust'].keys).Count -eq 1 -and
    $verifiedLive.contracts['update.trust'].keys[0].keyId -ceq 'org-explorer-2026-11' -and
    $verifiedLive.contracts['update.trust'].keys[0].algorithm -ceq 'ES256' -and
    $verifiedLive.contracts['update.trust'].keys[0].publicKeySha256 -ceq 'a577f1bb4d8f607b81de93e208c4913fd2777eb2e87660cae3c33b2da0104043' -and
    $verifiedLive.contracts['update.settings'].schemaVersion -eq 1 -and
    $verifiedLive.contracts['workspace.settings'].schemaVersion -eq 1 -and
    $verifiedLive.contracts['packaging.identity'].appId -ceq 'geevensingh.OrgExplorer' -and
    $verifiedLive.contracts['packaging.identity'].platform -ceq 'win-x64' -and
    $verifiedLive.contracts['packaging.identity'].channel -ceq 'win' -and
    $verifiedLive.contracts['packaging.identity'].minimumWindowsBuild -eq 22000) 'Live repository Compatibility contracts must match independent expected values across all 5 surfaces.'
foreach ($badManifestJson in @(
    '',
    '[]',
    '{"schemaVersion":2,"contracts":{}}',
    '{"schemaVersion":"1","contracts":{}}',
    '{"schemaVersion":1,"contracts":{},"extra":true}',
    '{"schemaVersion":1,"schemaVersion":1,"contracts":{}}',
    '{"schemaVersion":1,"contracts":{"a":{"x":1},"a":{"x":2}}}',
    '{"schemaVersion":1,"contracts":{"a":{"x":1,"x":2}}}',
    '{"schemaVersion":1,"contracts":{"a":123}}',
    '{"schemaVersion":1,"contracts":{"a":{}},}'
)) {
    Rejects { Read-CompatibilityContractsManifest -Json $badManifestJson } "Malformed compatibility-contracts manifest must fail closed: $badManifestJson"
}
$liveGuardrail = Assert-ReleasePrGuardrail -Root $root -FromCiEnvironment
Assert (@($liveGuardrail.contractIds).Count -eq 10) 'Live repository PR guardrail must verify all 10 tracked Compatibility contracts.'

$slotCoreAndVersioning = {
    param([string]$root)
    $fixture = Join-Path $root ('.test-workspaces\release-' + [guid]::NewGuid().ToString('N'))
    New-Item $fixture -ItemType Directory -Force | Out-Null
    try {
    git -C $fixture init --quiet -b main
    $fCommits = Invoke-FixtureFastImport -Root $fixture -HeadRef 'commitB' -Commits @(
        @{ name = 'first'; message = 'First product'; files = @{
            'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj' = '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup><ItemGroup><Content Include="..\..\docs\help.md" /></ItemGroup></Project>'
            'docs/help.md' = 'shipped'
        } }
        @{ name = 'docs'; from = 'first'; message = 'Docs alone'; files = @{ 'README.md' = 'repository only' } }
        @{ name = 'testsOnly'; from = 'docs'; message = 'Tests alone'; files = @{ 'tests/OnlyTest.Tests.ps1' = 'test only' } }
        @{ name = 'failedProd'; from = 'testsOnly'; message = 'Product whose publication failed'; files = @{ 'src/product.txt' = 'pending product' } }
        @{ name = 'candAfterFailed'; from = 'failedProd'; message = 'Docs after failed product publication'; files = @{ 'README.md' = 'more docs' } }
        @{ name = 'inAppHelp'; from = 'candAfterFailed'; message = 'In-app help'; files = @{ 'docs/help.md' = 'changed shipped Markdown' } }
        @{ name = 'removeShipped'; from = 'inAppHelp'; message = 'Remove shipped resource'; delete = @('docs/help.md'); files = @{
            'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj' = '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>'
        } }
        @{ name = 'propOutputHelp'; from = 'removeShipped'; message = 'Property-based and output-linked help'; files = @{
            'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj' = '<Project><PropertyGroup><Version>0.1.0</Version><HelpRoot>..\..\docs</HelpRoot></PropertyGroup><ItemGroup><Content Include="$(HelpRoot)\property-help.md" /><None Update="..\..\docs\output-help.md" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>'
            'docs/property-help.md' = 'initial help'
            'docs/output-help.md' = 'initial output help'
        } }
        @{ name = 'changedPropHelp'; from = 'propOutputHelp'; message = 'Only property-based shipped Markdown changes'; files = @{ 'docs/property-help.md' = 'changed property help' } }
        @{ name = 'changedOutputHelp'; from = 'changedPropHelp'; message = 'Only output-linked shipped Markdown changes'; files = @{ 'docs/output-help.md' = 'changed output help' } }
        @{ name = 'commitA'; from = 'changedOutputHelp'; message = 'Qualified product commit A'; files = @{ 'src/feature-a.txt' = 'qualified feature A' } }
        @{ name = 'commitB'; from = 'commitA'; message = 'Pending or failed descendant B'; files = @{ 'README.md' = 'pending or failed commit B' } }
        @{ name = 'sideCommit'; from = 'changedOutputHelp'; message = 'Side parent commit'; files = @{ 'src/feature-a.txt' = 'qualified feature A'; 'README.md' = 'pending or failed commit B' } }
        @{ name = 'mergeM'; from = 'commitB'; merge = 'sideCommit'; message = 'Merge side branch' }
    )
    $first = $fCommits.first
    $plan = Get-ReleasePlan -Root $fixture -Candidate $first
    Assert ($plan.publish -and $plan.version -ceq '0.1.0' -and $plan.tag -ceq 'v0.1.0' -and !$plan.lastSourceSha) 'First publication must be explicit.'
    $summaryPath = Join-Path $fixture 'summary.md'
    Write-ReleasePlanSummary -Plan $plan -Path $summaryPath
    $summary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($summary.Contains('Release planned - publication pending') -and
        $summary.Contains('Upstream Main validation qualification is authenticated') -and
        !$summary.Contains('still requires successful scale verification') -and
        $summary.Contains('v0.1.0') -and $summary.Contains('None (first product release)') -and
        $summary.Contains('not confirmation of a published release')) 'A first-release summary must reflect authenticated upstream qualification and distinguish planning from successful publication.'
    Remove-Item -LiteralPath $summaryPath
    $retryPlan = Get-ReleasePlan -Root $fixture -Candidate $first -ReservedVersions @('0.1.0', '0.1.1')
    Assert ($retryPlan.publish -and $retryPlan.version -ceq '0.1.2' -and !$retryPlan.lastSourceSha) 'Failed reserved tags must be skipped without becoming the successful comparison baseline or being overwritten.'
    $last = @{ sourceSha = $first; version = '0.1.0'; tag = 'v0.1.0' }
    $docs = $fCommits.docs
    $docsPlan = Get-ReleasePlan -Root $fixture -Candidate $docs -LastRelease $last
    Assert (!$docsPlan.publish) 'Released product plus docs alone must not publish.'
    'Existing summary' | Set-Content -LiteralPath $summaryPath
    Write-ReleasePlanSummary -Plan $docsPlan -Path $summaryPath
    $summary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($summary.StartsWith('Existing summary') -and
        $summary.Contains('No release published - expected no-op') -and
        $summary.Contains('This is a successful no-op, not a publication failure.') -and
        $summary.Contains('No unpublished product effect.') -and
        $summary.Contains('**v0.1.0 remains the current app release.**') -and
        $summary.Contains('Upstream Main validation qualification succeeded for this candidate; product packaging and publication were intentionally skipped.') -and
        !$summary.Contains('Scale verification and publication were intentionally skipped') -and
        $summary.Contains("/releases/tag/v0.1.0") -and $summary.Contains($first) -and
        $summary.Contains($docs) -and $summary.Contains('<code>README.md</code>') -and
        !$summary.Contains('0.1.1')) 'A no-op summary must confirm upstream qualification succeeded and explain intentional packaging/publication skip without implying qualification or scale verification was skipped.'
    Remove-Item -LiteralPath $summaryPath
    $testsOnly = $fCommits.testsOnly
    $testsOnlyPlan = Get-ReleasePlan -Root $fixture -Candidate $testsOnly -LastRelease $last
    Assert (!$testsOnlyPlan.publish -and $testsOnlyPlan.changedPaths -ccontains 'tests/OnlyTest.Tests.ps1') 'Test-only qualified commits must remain explicit release no-ops.'
    Write-ReleasePlanSummary -Plan $testsOnlyPlan -Path $summaryPath
    $summary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($summary.Contains('Upstream Main validation qualification succeeded for this candidate; product packaging and publication were intentionally skipped.') -and
        !$summary.Contains('Scale verification and publication were intentionally skipped')) 'Test-only no-op summaries must not imply qualification was skipped.'
    Remove-Item -LiteralPath $summaryPath
    $docsPlan.changedPaths = @('docs/<img src=x onerror=alert(1)>`[help].md', 'docs/[guide](help).md', 'docs/`guide`.md')
    Write-ReleasePlanSummary -Plan $docsPlan -Path $summaryPath
    $summary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($summary.Contains('<pre><code>docs/&lt;img src=x onerror=alert(1)&gt;`[help].md</code></pre>') -and
        $summary.Contains('<pre><code>docs/[guide](help).md</code></pre>') -and
        $summary.Contains('<pre><code>docs/`guide`.md</code></pre>') -and
        !$summary.Contains('<img')) 'Changed paths must render as text, not injected Markdown or HTML.'
    Remove-Item -LiteralPath $summaryPath
    $candidate = $fCommits.candAfterFailed
    $plan = Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last
    Assert ($plan.publish -and $plan.version -ceq '0.1.1' -and $plan.sourceSha -ceq $candidate -and $plan.lastSourceSha -ceq $first) 'Pending product changes must survive a later docs-only commit.'
    Write-ReleasePlanSummary -Plan $plan -Path $summaryPath
    $summary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($summary.Contains('Release planned - publication pending') -and
        $summary.Contains('**v0.1.1**') -and $summary.Contains('not confirmation of a published release') -and
        $summary.Contains('<code>src/product.txt</code>') -and
        !$summary.Contains('expected no-op') -and !$summary.Contains('intentionally skipped')) 'Pending product effects must not be presented as a no-op or a successful publication.'
    Remove-Item -LiteralPath $summaryPath
    $manualCiSummaryInput = [ordered]@{
        source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
        ciRunId = [long]420; ciRunAttempt = 2; releaseRunId = [long]780; releaseRunAttempt = 1; mainValidationRun = $false
    }
    Write-ReleasePlanSummary -Plan $plan -Path $summaryPath -ManualCiDispatch $manualCiSummaryInput
    $manualSummary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($manualSummary.Contains('Release planned - publication pending') -and
        $manualSummary.Contains('Owner-dispatched trusted main CI is authenticated for this candidate (Main validation not run)') -and
        $manualSummary.Contains('Trusted main CI (manual dispatch)') -and
        $manualSummary.Contains('CI run 420 attempt 2') -and
        $manualSummary.Contains('release run 780 attempt 1; Main validation not run') -and
        !$manualSummary.Contains('Upstream Main validation qualification')) 'Manual CI dispatch summary must honestly report trusted main CI without claiming Main validation.'
    Remove-Item -LiteralPath $summaryPath
    Write-ReleasePlanSummary -Plan $docsPlan -Path $summaryPath -ManualCiDispatch $manualCiSummaryInput
    $manualNoopSummary = Get-Content -LiteralPath $summaryPath -Raw
    Assert ($manualNoopSummary.Contains('No release published - expected no-op') -and
        $manualNoopSummary.Contains('Trusted main CI succeeded for this candidate (manual CI dispatch; Main validation not run); product packaging and publication were intentionally skipped.') -and
        !$manualNoopSummary.Contains('Upstream Main validation qualification')) 'Manual CI dispatch docs-only no-op summary must not claim Main validation ran.'
    Remove-Item -LiteralPath $summaryPath
    $last = @{ sourceSha = $candidate; version = '0.1.1'; tag = 'v0.1.1' }
    $candidate = $fCommits.inAppHelp
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'MSBuild-linked Markdown must publish.'
    $last = @{ sourceSha = $candidate; version = '0.1.2'; tag = 'v0.1.2' }
    $candidate = $fCommits.removeShipped
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'Removed shipped inputs still count.'
    $candidate = $fCommits.propOutputHelp
    $last = @{ sourceSha = $candidate; version = '0.1.3'; tag = 'v0.1.3' }
    $candidate = $fCommits.changedPropHelp
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'MSBuild property-based shipped resources must not be silently ignored.'
    $last = @{ sourceSha = $candidate; version = '0.1.4'; tag = 'v0.1.4' }
    $candidate = $fCommits.changedOutputHelp
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'Output-copy items inherited by publish must count as shipped resources.'

    # First-parent mainline ancestry ordering and strict anti-rollback.
    $baselineL = $candidate
    $lastL = @{ sourceSha = $baselineL; version = '0.1.5'; tag = 'v0.1.5' }
    $commitA = $fCommits.commitA
    $commitB = $fCommits.commitB

    # Earlier qualified commit A remains eligible while descendant B is pending or failed on main.
    $planAWhileBOnMain = Get-ReleasePlan -Root $fixture -Candidate $commitA -LastRelease $lastL -MainRevision $commitB
    Assert ($planAWhileBOnMain.publish -and $planAWhileBOnMain.sourceSha -ceq $commitA -and
        $planAWhileBOnMain.lastSourceSha -ceq $baselineL -and $planAWhileBOnMain.version -ceq '0.1.6' -and
        ($planAWhileBOnMain.changedPaths -ccontains 'src/feature-a.txt') -and
        !($planAWhileBOnMain.changedPaths -ccontains 'README.md')) 'Earlier qualified commit A must remain eligible while descendant B is pending or failed on main.'

    # First release of earlier qualified commit A while main has moved to descendant B.
    $firstPlanAWhileBOnMain = Get-ReleasePlan -Root $fixture -Candidate $commitA -MainRevision $commitB
    Assert ($firstPlanAWhileBOnMain.publish -and $firstPlanAWhileBOnMain.sourceSha -ceq $commitA -and
        !$firstPlanAWhileBOnMain.lastSourceSha) 'First release of an earlier qualified commit A must remain eligible while main moved to B.'

    # Passing descendant B can publish after failed ancestor A without forcing A to rerun/pass (and carries A's product changes).
    $planBAfterFailedA = Get-ReleasePlan -Root $fixture -Candidate $commitB -LastRelease $lastL -MainRevision $commitB
    Assert ($planBAfterFailedA.publish -and $planBAfterFailedA.sourceSha -ceq $commitB -and
        $planBAfterFailedA.lastSourceSha -ceq $baselineL -and
        ($planBAfterFailedA.changedPaths -ccontains 'src/feature-a.txt') -and
        ($planBAfterFailedA.changedPaths -ccontains 'README.md')) 'Passing descendant B must be eligible to publish after failed ancestor A without forcing A to pass first.'

    # Anti-rollback: once newer descendant B is published, late-finishing older commit A MUST be refused.
    $lastB = @{ sourceSha = $commitB; version = '0.1.6'; tag = 'v0.1.6' }
    $rollbackErr = $null
    try { $null = Get-ReleasePlan -Root $fixture -Candidate $commitA -LastRelease $lastB -MainRevision $commitB } catch { $rollbackErr = $_.Exception.Message }
    Assert ($rollbackErr -match 'roll back') "Older commit A after already-published newer release B must be refused as anti-rollback; got: $rollbackErr"

    # Replacing the exact already-published revision B MUST be refused.
    Rejects { Get-ReleasePlan -Root $fixture -Candidate $commitB -LastRelease $lastB -MainRevision $commitB } 'Replacing an already-published product release with the same revision must fail closed.'
    Rejects { Get-ReleasePlan -Root $fixture -Candidate $commitB -LastRelease $lastB } 'Re-planning the exact already-published revision without MainRevision must fail closed.'

    # Side-parent (non-first-parent) commit merged into main must be refused as both candidate and baseline.
    $sideCommit = $fCommits.sideCommit
    $mergeM = $fCommits.mergeM
    $sideErr = $null
    try { $null = Assert-ReleaseMainlineOrder -Root $fixture -Candidate $sideCommit -MainRevision $mergeM -LastRelease $lastL } catch { $sideErr = $_.Exception.Message }
    Assert ($sideErr -match 'first-parent') "Side-parent commit must be refused off first-parent mainline; got: $sideErr"
    $lastSide = @{ sourceSha = $sideCommit; version = '0.1.5'; tag = 'v0.1.5' }
    $sideBaseErr = $null
    try { $null = Assert-ReleaseMainlineOrder -Root $fixture -Candidate $mergeM -MainRevision $mergeM -LastRelease $lastSide } catch { $sideBaseErr = $_.Exception.Message }
    Assert ($sideBaseErr -match 'first-parent') "Side-parent last release baseline must be refused; got: $sideBaseErr"

    # Shallow checkout must fail closed on mainline ancestry check.
    $shallowFixture = "$fixture-shallow"
    try {
        git clone --quiet --no-local --depth 1 $fixture $shallowFixture
        if ($LASTEXITCODE -ne 0) { throw 'Shallow clone fixture failed.' }
        $shallowErr = $null
        try { $null = Assert-ReleaseMainlineOrder -Root $shallowFixture -Candidate $commitB -MainRevision $commitB } catch { $shallowErr = $_.Exception.Message }
        Assert ($shallowErr -match 'shallow') "Shallow checkout must fail closed on mainline ancestry verification; got: $shallowErr"
    } finally {
        if (Test-Path $shallowFixture) { Remove-Item $shallowFixture -Recurse -Force }
    }

    # Main advancing on origin after checkout must fetch main cleanly without mutating HEAD or working tree.
    $bareOrigin = "$fixture-origin.git"
    $cloneAtA = "$fixture-clone-a"
    try {
        git init --bare --quiet -b main $bareOrigin
        git -C $fixture push --quiet $bareOrigin "${commitA}:refs/heads/main"
        if ($LASTEXITCODE -ne 0) { throw 'Push A to bare origin failed.' }
        git clone --quiet -b main $bareOrigin $cloneAtA
        if ($LASTEXITCODE -ne 0) { throw 'Clone A from bare origin failed.' }
        git -C $fixture push --quiet $bareOrigin "${commitB}:refs/heads/main"
        if ($LASTEXITCODE -ne 0) { throw 'Push B to bare origin failed.' }
        $fetchedPlan = Get-ReleasePlan -Root $cloneAtA -Candidate $commitA -LastRelease $lastL -MainRevision $commitB
        Assert ($fetchedPlan.publish -and $fetchedPlan.sourceSha -ceq $commitA -and
            ((git -C $cloneAtA rev-parse HEAD).Trim() -ceq $commitA) -and
            @(git -C $cloneAtA status --porcelain).Count -eq 0) 'Fetching newer origin/main for ancestry verification must keep checkout HEAD and working tree untouched.'
    } finally {
        if (Test-Path $cloneAtA) { Remove-Item $cloneAtA -Recurse -Force }
        if (Test-Path $bareOrigin) { Remove-Item $bareOrigin -Recurse -Force }
    }
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $wrongKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $private = [Convert]::ToBase64String($key.ExportPkcs8PrivateKey())
        $public = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
        $trustFile = Join-Path $fixture 'trust.json'
        @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
            keys = @(@{ keyId = 'test-active'; algorithm = 'ES256'; publicKey = $public }) } |
            ConvertTo-Json -Depth 5 | Set-Content $trustFile
        $signer = Open-ReleaseSigningKey -TrustFile $trustFile -KeyId test-active -PrivateKeyBase64 $private
        try {
            [IO.File]::WriteAllBytes((Join-Path $fixture 'geevensingh.OrgExplorer-0.1.3-full.nupkg'), [Text.Encoding]::UTF8.GetBytes('abc'))
            $manifestPath = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.3 -Key $signer -KeyId test-active `
                -Now ([DateTimeOffset]::Parse('2026-11-10T00:00:00Z'))
            $envelope = Get-Content $manifestPath -Raw | ConvertFrom-Json
            $payloadBytes = [Convert]::FromBase64String($envelope.payload)
            $payload = [Text.Encoding]::UTF8.GetString($payloadBytes) | ConvertFrom-Json
            $signature = [Convert]::FromBase64String($envelope.signature)
            Assert ($envelope.keyId -ceq 'test-active' -and $envelope.algorithm -ceq 'ES256' -and $signature.Length -eq 64 -and
                $key.VerifyData($payloadBytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
                    [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) 'The envelope must sign exact decoded payload bytes with ES256/P1363.'
            Assert ($payload.protocolVersion -eq 1 -and $payload.appId -ceq 'geevensingh.OrgExplorer' -and
                $payload.version -ceq '0.1.3' -and $payload.platform -ceq 'win-x64' -and $payload.channel -ceq 'win' -and
                $payload.releaseTag -ceq 'v0.1.3' -and @($payload.assets).Count -eq 1) 'Manifest protocol and product identity must match the installed verifier.'
            Assert ($payload.assets[0].fileName -ceq 'geevensingh.OrgExplorer-0.1.3-full.nupkg' -and
                $payload.assets[0].size -eq 3 -and $payload.assets[0].sha256 -ceq 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' -and
                $payload.assets[0].url -ceq 'https://github.com/geevensingh/org-explorer/releases/download/v0.1.3/geevensingh.OrgExplorer-0.1.3-full.nupkg') 'Signed authorization must bind the actual bytes and immutable versioned URL.'
            Assert (([DateTimeOffset]$payload.expiresAt - [DateTimeOffset]$payload.issuedAt).TotalDays -eq 14) 'Metadata validity must be bounded below 31 days.'
            Rejects { New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.3 -Key $signer -KeyId test-active } 'Existing authorization must never be silently overwritten.'
        } finally { $signer.Dispose() }
        foreach ($badPrivate in @('', 'not base64', $public, [Convert]::ToBase64String($wrongKey.ExportPkcs8PrivateKey()))) {
            Rejects { Open-ReleaseSigningKey -TrustFile $trustFile -KeyId test-active -PrivateKeyBase64 $badPrivate } 'Missing, malformed, public-only or mismatched private material must fail.'
        }
        Rejects { Open-ReleaseSigningKey -TrustFile $trustFile -KeyId unknown -PrivateKeyBase64 $private } 'An unembedded active key must fail.'
        Rejects { Open-ReleaseSigningKey -TrustFile $trustFile -KeyId '' -PrivateKeyBase64 $private } 'Missing owner Actions variable must fail.'
        $validTrust = Get-Content $trustFile -Raw | ConvertFrom-Json | ConvertTo-Json -Depth 6 -Compress
        foreach ($invalidTrust in @(
            $validTrust.Replace('"schemaVersion":1', '"schemaVersion":"1"'),
            $validTrust.Insert(1, '"schemaVersion":1,'),
            $validTrust.Insert(1, '"newKeys":[],')
        )) {
            $invalidTrust | Set-Content $trustFile
            Rejects { Open-ReleaseSigningKey -TrustFile $trustFile -KeyId test-active -PrivateKeyBase64 $private } 'Production trust that the actual client parser rejects must not publish.'
        }
        '{"schemaVersion":1,"manifestUrl":"https://example.invalid","keys":[]}' | Set-Content $trustFile
        Rejects { Open-ReleaseSigningKey -TrustFile $trustFile -KeyId test-active -PrivateKeyBase64 $private } 'Empty production trust must fail closed.'
    } finally { $key.Dispose(); $wrongKey.Dispose(); $private = $null }

    # Release intent filename and strict schemaVersion: 1 validation.
    foreach ($validName in @(
        '2026-12-09-add-navigation-history.json',
        '2028-02-29-leap-day-v2.json',
        '2026-01-01-a.json',
        '2026-12-31-123-abc-456.json'
    )) {
        Assert (Test-ReleaseIntentFilename -FileName $validName) "Valid Release intent filename rejected: $validName"
    }
    foreach ($invalidName in @(
        '',
        '2026-12-09-Upper.json',
        '2026-12-09-under_score.json',
        '2026-12-09-.json',
        '2026-12-09--double.json',
        '2026-12-09-trailing-.json',
        '2026-12-09-foo.JSON',
        '2026-12-09-foo.txt',
        '2026-02-29-non-leap.json',
        '2026-04-31-invalid-day.json',
        '2026-13-01-invalid-month.json',
        '2026-00-10-zero-month.json',
        '0000-01-01-zero-year.json',
        '2026-12-9-short-day.json',
        '2026-12-09-café.json',
        "2026-12-09-newline.json`n",
        'eng/release-intents/2026-12-09-with-dir.json',
        '../2026-12-09-escape.json',
        '٢٠٢٦-12-09-arabic-digits.json'
    )) {
        Assert (!(Test-ReleaseIntentFilename -FileName $invalidName)) "Invalid Release intent filename accepted: $invalidName"
    }

    $minorIntent = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"minor","summary":"Add Back/Forward navigation","rationale":"User-visible browsing capability."}' `
        -RelativePath 'eng/release-intents/2026-12-09-add-navigation.json'
    Assert ($minorIntent.schemaVersion -eq 1 -and
        $minorIntent.path -ceq 'eng/release-intents/2026-12-09-add-navigation.json' -and
        $minorIntent.kind -ceq 'minor' -and
        $minorIntent.summary -ceq 'Add Back/Forward navigation' -and
        $minorIntent.rationale -ceq 'User-visible browsing capability.' -and
        !$minorIntent.Contains('targetVersion') -and
        !$minorIntent.Contains('contracts')) 'Valid minor Release intent must parse into a normalized ordered record.'

    $breakingPreOne = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"breaking","summary":"Require workspace format v2","rationale":"Incompatible SQLite schema change.","contracts":["workspace.sqlite"]}' `
        -RelativePath 'eng/release-intents/2026-12-09-workspace-v2.json' `
        -KnownContractIds @('workspace.sqlite', 'import.schema')
    Assert ($breakingPreOne.kind -ceq 'breaking' -and !$breakingPreOne.Contains('targetVersion') -and
        @($breakingPreOne.contracts).Count -eq 1 -and $breakingPreOne.contracts[0] -ceq 'workspace.sqlite') 'Pre-1.0 breaking Release intent without targetVersion must parse cleanly.'

    $breakingPostOne = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"breaking","summary":"Drop v1 update protocol","rationale":"Breaking update trust break.","targetVersion":"2.0.0","contracts":["update.protocol","update.trust"]}' `
        -RelativePath 'eng/release-intents/2026-12-09-update-v2.json' `
        -KnownContractIds @('update.protocol', 'update.trust')
    Assert ($breakingPostOne.kind -ceq 'breaking' -and $breakingPostOne.targetVersion -ceq '2.0.0' -and
        @($breakingPostOne.contracts).Count -eq 2) 'Post-1.0 breaking Release intent with canonical targetVersion >= 2.0.0 must parse cleanly.'

    $majorIntent = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"major","summary":"Graduate Org explorer to 1.0.0","rationale":"Owner-approved v1.0 milestone.","targetVersion":"1.0.0"}' `
        -RelativePath 'eng/release-intents/2026-12-09-graduate-v1.json'
    Assert ($majorIntent.kind -ceq 'major' -and $majorIntent.targetVersion -ceq '1.0.0' -and !$majorIntent.Contains('contracts')) 'Major Release intent must require and retain canonical targetVersion.'

    $compatIntent = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Additive second ES256 bridge signing key.","contracts":["update.trust"]}' `
        -RelativePath 'eng/release-intents/2026-12-09-bridge-key.json' `
        -KnownContractIds @('update.trust')
    Assert ($compatIntent.kind -ceq 'compatible-contract' -and !$compatIntent.Contains('summary') -and
        !$compatIntent.Contains('targetVersion') -and @($compatIntent.contracts).Count -eq 1 -and
        $compatIntent.contracts[0] -ceq 'update.trust') 'compatible-contract intent must omit summary/targetVersion and keep non-empty contracts.'

    # Disk file reading via -Path with strict UTF-8 decoding.
    $intentFile = Join-Path $fixture '2026-12-09-disk-intent.json'
    '{"schemaVersion":1,"kind":"minor","summary":"Disk intent","rationale":"Loaded from file."}' | Set-Content -LiteralPath $intentFile -Encoding utf8NoBOM
    $diskIntent = Read-ReleaseIntent -Path $intentFile -RelativePath 'eng/release-intents/2026-12-09-disk-intent.json'
    Assert ($diskIntent.kind -ceq 'minor' -and $diskIntent.summary -ceq 'Disk intent') 'Read-ReleaseIntent -Path must load UTF-8 intent files.'
    $badUtf8File = Join-Path $fixture '2026-12-09-bad-utf8.json'
    [IO.File]::WriteAllBytes($badUtf8File, [byte[]]@(0x7B, 0xFF, 0xFE, 0x7D))
    Rejects { Read-ReleaseIntent -Path $badUtf8File -RelativePath 'eng/release-intents/2026-12-09-bad-utf8.json' } 'Invalid UTF-8 bytes in Release intent file must be rejected.'

    # Strict schema rejections.
    foreach ($badJson in @(
        '',
        '[]',
        'null',
        '{"schemaVersion":2,"kind":"minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":"1","kind":"minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":1.0,"kind":"minor","summary":"A","rationale":"B"}',
        '{"kind":"minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"patch","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"Minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","unknown":true}',
        '{"schemaVersion":1,"kind":"minor","Kind":"minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"minor","kind":"minor","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B",}',
        '{"schemaVersion":1,"kind":"minor","rationale":"Missing summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"","rationale":"Blank summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"   ","rationale":"Whitespace summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":" Leading space","rationale":"Untrimmed summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"Trailing space ","rationale":"Untrimmed summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"Line 1\nLine 2","rationale":"Multiline summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"Line 1\rLine 2","rationale":"CR in summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"Tab\there","rationale":"Control char in summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"Has summary"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":""}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"   "}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":" Untrimmed"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","targetVersion":"1.0.0"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","targetVersion":null}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"0.0.0"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"1.1.0"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"1.0.1"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"01.0.0"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"v1.0.0"}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"1000000000.0.0"}',
        '{"schemaVersion":1,"kind":"breaking","summary":"A","rationale":"B","targetVersion":"1.0.0"}',
        '{"schemaVersion":1,"kind":"breaking","summary":"A","rationale":"B","targetVersion":"2.1.0"}',
        '{"schemaVersion":1,"kind":"compatible-contract","summary":"Forbidden","rationale":"B","contracts":["update.trust"]}',
        '{"schemaVersion":1,"kind":"compatible-contract","summary":null,"rationale":"B","contracts":["update.trust"]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","targetVersion":"1.0.0","contracts":["update.trust"]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B"}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":[]}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","contracts":[]}',
        '{"schemaVersion":1,"kind":"breaking","summary":"A","rationale":"B","contracts":[]}',
        '{"schemaVersion":1,"kind":"major","summary":"A","rationale":"B","targetVersion":"1.0.0","contracts":[]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":[""]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":[" update.trust"]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":["update.trust","update.trust"]}',
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":"update.trust"}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","contracts":[123]}',
        '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B","contracts":null}'
    )) {
        Rejects { Read-ReleaseIntent -Json $badJson -RelativePath 'eng/release-intents/2026-12-09-bad.json' } "Invalid Release intent JSON must fail closed: $badJson"
    }
    Rejects {
        Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"compatible-contract","rationale":"B","contracts":["unknown.contract"]}' `
            -RelativePath 'eng/release-intents/2026-12-09-unknown-contract.json' `
            -KnownContractIds @('workspace.sqlite', 'update.trust')
    } 'Unrecognized contract ID must fail closed when KnownContractIds is supplied.'
    Rejects {
        Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"minor","summary":"A","rationale":"B"}' `
            -RelativePath 'eng/release-intents/nested/2026-12-09-nested.json'
    } 'Nested subdirectory path under eng/release-intents/ must fail closed.'

    # Assert-ReleaseIntentsInTree and Get-AddedReleaseIntents (working tree + Git revisions).
    $treeFixture = Join-Path $root ('.test-workspaces\release-intents-tree-' + [guid]::NewGuid().ToString('N'))
    New-Item $treeFixture -ItemType Directory -Force | Out-Null
    try {
        git -C $treeFixture init --quiet -b main
        $tCommits = Invoke-FixtureFastImport -Root $treeFixture -Commits @(
            @{ name = 'treeBase'; message = 'Base without intents'; files = @{
                'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj' = '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>'
            } }
            @{ name = 'treeWithTwo'; from = 'treeBase'; message = 'Add two valid intents'; files = @{
                'eng/release-intents/2026-12-09-b-feature.json' = '{"schemaVersion":1,"kind":"minor","summary":"Second alphabetically","rationale":"Feature B."}'
                'eng/release-intents/2026-12-09-a-compat.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Additive key.","contracts":["update.trust"]}'
            } }
            @{ name = 'treePrunedAndAdded'; from = 'treeWithTwo'; message = 'Prune old and add new'; delete = @('eng/release-intents/2026-12-09-b-feature.json'); files = @{
                'eng/release-intents/2026-12-10-c-feature.json' = '{"schemaVersion":1,"kind":"minor","summary":"Third feature","rationale":"Feature C."}'
            } }
            @{ name = 'treeNested'; from = 'treePrunedAndAdded'; message = 'Add nested intent'; files = @{
                'eng/release-intents/nested/2026-12-10-nested.json' = '{"schemaVersion":1,"kind":"minor","summary":"Nested","rationale":"Bad."}'
            } }
        )
        $treeBase = $tCommits.treeBase
        $treeWithTwo = $tCommits.treeWithTwo
        $treePrunedAndAdded = $tCommits.treePrunedAndAdded
        $treeNested = $tCommits.treeNested

        Assert (@(Assert-ReleaseIntentsInTree -Root $treeFixture -Revision $treeBase).Count -eq 0) 'Tree without eng/release-intents/ must return empty list.'
        Assert (@(Assert-ReleaseIntentsInTree -Root $treeFixture).Count -eq 0) 'Working tree without eng/release-intents/ must return empty list.'

        New-Item "$treeFixture\eng\release-intents" -ItemType Directory -Force | Out-Null
        '{"schemaVersion":1,"kind":"minor","summary":"Second alphabetically","rationale":"Feature B."}' |
            Set-Content "$treeFixture\eng\release-intents\2026-12-09-b-feature.json" -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Additive key.","contracts":["update.trust"]}' |
            Set-Content "$treeFixture\eng\release-intents\2026-12-09-a-compat.json" -Encoding utf8NoBOM

        $revIntents = @(Assert-ReleaseIntentsInTree -Root $treeFixture -Revision $treeWithTwo -KnownContractIds @('update.trust', 'workspace.sqlite'))
        Assert ($revIntents.Count -eq 2 -and
            $revIntents[0].path -ceq 'eng/release-intents/2026-12-09-a-compat.json' -and
            $revIntents[1].path -ceq 'eng/release-intents/2026-12-09-b-feature.json') 'Assert-ReleaseIntentsInTree (Git) must validate and sort intents deterministically.'
        $wtIntents = @(Assert-ReleaseIntentsInTree -Root $treeFixture -KnownContractIds @('update.trust', 'workspace.sqlite'))
        Assert ($wtIntents.Count -eq 2 -and $wtIntents[0].path -ceq 'eng/release-intents/2026-12-09-a-compat.json') 'Assert-ReleaseIntentsInTree (working tree) must validate checked-in intents.'
        Rejects { Assert-ReleaseIntentsInTree -Root $treeFixture -Revision $treeWithTwo -KnownContractIds @('workspace.sqlite') } 'Assert-ReleaseIntentsInTree must reject unknown contract IDs when KnownContractIds is supplied.'

        $addedFirst = @(Get-AddedReleaseIntents -Root $treeFixture -BaseRevision $treeBase -HeadRevision $treeWithTwo -KnownContractIds @('update.trust'))
        Assert ($addedFirst.Count -eq 2 -and $addedFirst[1].kind -ceq 'minor') 'Get-AddedReleaseIntents must return newly added intents in range.'

        $addedSecond = @(Get-AddedReleaseIntents -Root $treeFixture -BaseRevision $treeWithTwo -HeadRevision $treePrunedAndAdded)
        Assert ($addedSecond.Count -eq 1 -and
            $addedSecond[0].path -ceq 'eng/release-intents/2026-12-10-c-feature.json') 'Get-AddedReleaseIntents must ignore untouched and deleted intents.'

        # Reject nested/non-JSON/invalid filename in working tree and in Git tree.
        New-Item "$treeFixture\eng\release-intents\nested" -ItemType Directory -Force | Out-Null
        '{"schemaVersion":1,"kind":"minor","summary":"Nested","rationale":"Bad."}' |
            Set-Content "$treeFixture\eng\release-intents\nested\2026-12-10-nested.json" -Encoding utf8NoBOM
        Rejects { Assert-ReleaseIntentsInTree -Root $treeFixture } 'Working tree with nested intent file must fail closed.'
        Rejects { Assert-ReleaseIntentsInTree -Root $treeFixture -Revision $treeNested } 'Git tree with nested intent file must fail closed.'
        Rejects { Get-AddedReleaseIntents -Root $treeFixture -BaseRevision $treePrunedAndAdded -HeadRevision $treeNested } 'Added nested intent file must fail closed.'
    } finally {
        if (Test-Path $treeFixture) { Remove-Item $treeFixture -Recurse -Force }
    }

    # Resolve-ReleaseVersionDecision: initial, patch, minor, breaking (0.x vs >= 1.0.0), major, aggregation, collisions, overflow.
    $initDecision = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0'
    Assert ($initDecision.previousVersion -ceq '' -and $initDecision.resolvedVersion -ceq '0.1.0' -and
        $initDecision.bump -ceq 'initial' -and @($initDecision.intents).Count -eq 0 -and
        @($initDecision.changedContracts).Count -eq 0) 'Initial decision must return baseline version with bump=initial.'
    $initRetry = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -ReservedVersions @('0.1.0', '0.1.1')
    Assert ($initRetry.resolvedVersion -ceq '0.1.2' -and $initRetry.bump -ceq 'initial') 'Initial decision must step patch across reserved baseline tags.'

    $patchDecision = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4'
    Assert ($patchDecision.previousVersion -ceq '0.1.4' -and $patchDecision.resolvedVersion -ceq '0.1.5' -and
        $patchDecision.bump -ceq 'patch' -and @($patchDecision.intents).Count -eq 0) 'No intents must resolve to patch.'
    $patchCompat = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' `
        -Intents @($compatIntent) -ChangedContracts @('update.trust')
    Assert ($patchCompat.resolvedVersion -ceq '0.1.5' -and $patchCompat.bump -ceq 'patch' -and
        @($patchCompat.intents).Count -eq 1 -and !$patchCompat.intents[0].Contains('summary') -and
        @($patchCompat.intents[0].contracts).Count -eq 1 -and
        @($patchCompat.changedContracts).Count -eq 1 -and $patchCompat.changedContracts[0] -ceq 'update.trust') 'compatible-contract intent must preserve patch bump and record intent + changedContracts.'
    $patchReserved = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -ReservedVersions @('0.1.5', '0.1.6')
    Assert ($patchReserved.resolvedVersion -ceq '0.1.7' -and $patchReserved.bump -ceq 'patch') 'Reserved patch tags must step patch forward.'

    $minorDecision = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @($minorIntent)
    Assert ($minorDecision.resolvedVersion -ceq '0.2.0' -and $minorDecision.bump -ceq 'minor' -and
        @($minorDecision.intents).Count -eq 1 -and $minorDecision.intents[0].summary -ceq 'Add Back/Forward navigation') 'minor intent must resolve to next minor.0.'
    $minorReserved = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' `
        -Intents @($minorIntent) -ReservedVersions @('0.2.0', '0.2.1')
    Assert ($minorReserved.resolvedVersion -ceq '0.2.2' -and $minorReserved.bump -ceq 'minor') 'Reserved minor tag collision must step patch (0.2.0 -> 0.2.2) without burning another minor.'

    $preOneBreaking = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @($breakingPreOne)
    Assert ($preOneBreaking.resolvedVersion -ceq '0.2.0' -and $preOneBreaking.bump -ceq 'minor') 'Pre-1.0 breaking intent must resolve to minor.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @($breakingPostOne)
    } 'Pre-1.0 breaking intent declaring targetVersion must fail closed.'

    $postOneBreaking = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.2.3' -Intents @($breakingPostOne)
    Assert ($postOneBreaking.resolvedVersion -ceq '2.0.0' -and $postOneBreaking.bump -ceq 'major') 'Post-1.0 breaking intent with matching targetVersion must resolve to major.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.2.3' -Intents @($breakingPreOne)
    } 'Post-1.0 breaking intent without targetVersion must fail closed.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '2.0.0' -Intents @($breakingPostOne)
    } 'Post-1.0 breaking intent with mismatched targetVersion must fail closed.'

    $gradDecision = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.5.2' -Intents @($majorIntent)
    Assert ($gradDecision.resolvedVersion -ceq '1.0.0' -and $gradDecision.bump -ceq 'major') 'Pre-1.0 major intent with targetVersion 1.0.0 must graduate to 1.0.0.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.0.0' -Intents @($majorIntent)
    } 'Major intent whose targetVersion does not equal nextMajor.0.0 must fail closed.'

    # Multi-intent aggregation: highest bump once per release.
    $minorIntent2 = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"minor","summary":"Second capability","rationale":"Second minor feature."}' `
        -RelativePath 'eng/release-intents/2026-12-10-second-minor.json'
    $aggMinor = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @($minorIntent, $minorIntent2, $breakingPreOne)
    Assert ($aggMinor.resolvedVersion -ceq '0.2.0' -and $aggMinor.bump -ceq 'minor' -and @($aggMinor.intents).Count -eq 3) 'Multiple minor/pre-1.0 breaking intents must apply minor bump once.'
    $aggGrad = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @($minorIntent, $majorIntent, $compatIntent)
    Assert ($aggGrad.resolvedVersion -ceq '1.0.0' -and $aggGrad.bump -ceq 'major' -and @($aggGrad.intents).Count -eq 3) 'Mixed minor + major + compatible-contract intents must resolve to highest bump (major) once.'
    $majorV2 = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"major","summary":"Major v2 milestone","rationale":"Owner milestone.","targetVersion":"2.0.0"}' `
        -RelativePath 'eng/release-intents/2026-12-10-major-v2.json'
    $aggMajorV2 = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.2.3' -Intents @($breakingPostOne, $majorV2)
    Assert ($aggMajorV2.resolvedVersion -ceq '2.0.0' -and $aggMajorV2.bump -ceq 'major' -and @($aggMajorV2.intents).Count -eq 2) 'Agreeing breaking + major intents on >= 1.0.0 must apply major bump once.'
    $majorV3 = Read-ReleaseIntent -Json '{"schemaVersion":1,"kind":"major","summary":"Conflicting v3","rationale":"Wrong target.","targetVersion":"3.0.0"}' `
        -RelativePath 'eng/release-intents/2026-12-10-major-v3.json'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.2.3' -Intents @($breakingPostOne, $majorV3)
    } 'Conflicting targetVersion values across major-resolving intents must fail closed.'

    # Reserved explicit major targetVersion fails closed; component overflow fails closed.
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.5.2' -Intents @($majorIntent) -ReservedVersions @('1.0.0')
    } 'Reserved explicit major targetVersion tag must fail closed rather than skipping to 1.0.1.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '1.2.3' -Intents @($breakingPostOne) -ReservedVersions @('2.0.0')
    } 'Reserved explicit breaking targetVersion tag on >= 1.0.0 must fail closed.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.999999999'
    } 'Patch component overflow must fail closed.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.999999998' -ReservedVersions @('0.1.999999999')
    } 'Reserved-tag skipping into patch overflow must fail closed.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.999999999.0' -Intents @($minorIntent)
    } 'Minor component overflow must fail closed.'
    Assert ((Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.999999999' -Intents @($minorIntent)).resolvedVersion -ceq '0.2.0') 'Minor bump from max patch must advance minor to 0.2.0 cleanly.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '999999999.0.0' -Intents @($majorV2)
    } 'Major component overflow must fail closed.'
    Rejects {
        Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion '0.1.4' -Intents @(@{
            path = 'eng/release-intents/2026-12-10-empty-contracts.json'; kind = 'minor'; summary = 'Feature'; rationale = 'Empty contracts.'; contracts = @()
        })
    } 'Resolve-ReleaseVersionDecision must reject empty contracts array on any intent kind.'

    # Product impact boundaries for ReleaseVersioning.ps1 and eng/release-intents/.
    Assert (Test-ProductImpact @('eng/ReleaseVersioning.ps1') @()) 'ReleaseVersioning.ps1 is part of production release scripts and must publish.'
    Assert (!(Test-ProductImpact @('eng/release-intents/2026-12-09-feature.json') @())) 'eng/release-intents/ files must not be treated as generic product files.'

    # End-to-end Get-ReleasePlan tests with isolated Git repository and Release intents.
    $verFixture = Join-Path $root ('.test-workspaces\release-versioning-' + [guid]::NewGuid().ToString('N'))
    New-Item $verFixture -ItemType Directory -Force | Out-Null
    try {
        git -C $verFixture init --quiet -b main
        $vCommits = Invoke-FixtureFastImport -Root $verFixture -Commits @(
            @{ name = 'v0'; message = 'Initial product'; files = @{
                'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj' = '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>'
            } }
            @{ name = 'vPatch'; from = 'v0'; message = 'Routine fix'; files = @{ 'src/fix1.txt' = 'fix 1' } }
            @{ name = 'vMinor'; from = 'vPatch'; message = 'Feature with minor intent'; files = @{
                'eng/release-intents/2026-12-09-nav-history.json' = '{"schemaVersion":1,"kind":"minor","summary":"Add Back and Forward navigation","rationale":"New user-visible browsing feature."}'
                'src/feature1.txt' = 'feature 1'
            } }
            @{ name = 'vAfterMinor'; from = 'vMinor'; message = 'Fix after minor release'; files = @{ 'src/fix2.txt' = 'fix 2' } }
            @{ name = 'vMilestoneMinor'; from = 'vAfterMinor'; message = 'Milestone-only minor intent'; files = @{
                'eng/release-intents/2026-12-10-milestone-minor.json' = '{"schemaVersion":1,"kind":"minor","summary":"Milestone 0.3 release","rationale":"Agreed milestone without code changes."}'
            } }
            @{ name = 'vPruneOnly'; from = 'vMilestoneMinor'; message = 'Prune historical released intent'; delete = @('eng/release-intents/2026-12-09-nav-history.json') }
            @{ name = 'vPrunePlusFix'; from = 'vPruneOnly'; message = 'Fix after pruning'; files = @{ 'src/fix3.txt' = 'fix 3' } }
            @{ name = 'vCompatOnly'; from = 'vPrunePlusFix'; message = 'Compatible-contract intent alone'; files = @{
                'eng/release-intents/2026-12-11-compat-only.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Additive second trust key.","contracts":["update.trust"]}'
            } }
            @{ name = 'vCompatWithProd'; from = 'vCompatOnly'; message = 'Product change with compatible-contract'; files = @{ 'src/trust-change.txt' = 'trust update' } }
            @{ name = 'vCapOne'; from = 'vCompatWithProd'; message = 'First minor commit'; files = @{
                'eng/release-intents/2026-12-12-cap-one.json' = '{"schemaVersion":1,"kind":"minor","summary":"Capability one","rationale":"First feature."}'
            } }
            @{ name = 'vBreakPre1'; from = 'vCapOne'; message = 'Pre-1.0 breaking commit'; files = @{
                'eng/release-intents/2026-12-12-breaking-pre1.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Pre-1.0 schema change","rationale":"Breaking pre-1.0 change.","contracts":["workspace.sqlite"]}'
            } }
            @{ name = 'vAggMulti'; from = 'vBreakPre1'; message = 'Docs after pending bump intents'; files = @{ 'README.md' = 'docs note' } }
            @{ name = 'vGrad'; from = 'vAggMulti'; message = 'Graduate to 1.0.0 milestone only'; files = @{
                'eng/release-intents/2026-12-13-graduate-v1.json' = '{"schemaVersion":1,"kind":"major","summary":"Graduate Org explorer to 1.0.0","rationale":"Owner-approved graduation.","targetVersion":"1.0.0"}'
            } }
            @{ name = 'vPostOneBreak'; from = 'vGrad'; message = 'Post-1.0 breaking v2'; files = @{
                'eng/release-intents/2026-12-14-breaking-v2.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Update protocol v2","rationale":"Breaking protocol change.","targetVersion":"2.0.0","contracts":["update.protocol"]}'
            } }
            @{ name = 'vConflict'; from = 'vPostOneBreak'; message = 'Conflicting major targetVersion'; files = @{
                'eng/release-intents/2026-12-14-conflict-v3.json' = '{"schemaVersion":1,"kind":"major","summary":"Conflicting v3","rationale":"Mismatch.","targetVersion":"3.0.0"}'
            } }
            @{ name = 'vBadSchema'; from = 'vConflict'; message = 'Add malformed Release intent'; files = @{
                'eng/release-intents/2026-12-15-bad-schema.json' = '{"schemaVersion":1,"kind":"minor","summary":"Unknown field","rationale":"Bad.","extra":1}'
            } }
        )
        $v0 = $vCommits.v0

        # Initial / no-baseline planning returns initial version and bump=initial.
        $pInit = Get-ReleasePlan -Root $verFixture -Candidate $v0
        Assert ($pInit.publish -and $pInit.version -ceq '0.1.0' -and
            $pInit.versionDecision.previousVersion -ceq '' -and
            $pInit.versionDecision.resolvedVersion -ceq '0.1.0' -and
            $pInit.versionDecision.bump -ceq 'initial' -and
            @($pInit.versionDecision.intents).Count -eq 0 -and
            @($pInit.versionDecision.changedContracts).Count -eq 0) 'Initial Get-ReleasePlan must emit structured versionDecision with bump=initial.'

        # Ordinary product change without intents defaults to patch.
        $lastVer = @{ sourceSha = $v0; version = '0.1.0'; tag = 'v0.1.0' }
        $vPatch = $vCommits.vPatch
        $pPatch = Get-ReleasePlan -Root $verFixture -Candidate $vPatch -LastRelease $lastVer
        Assert ($pPatch.publish -and $pPatch.version -ceq '0.1.1' -and
            $pPatch.versionDecision.previousVersion -ceq '0.1.0' -and
            $pPatch.versionDecision.resolvedVersion -ceq '0.1.1' -and
            $pPatch.versionDecision.bump -ceq 'patch' -and
            @($pPatch.versionDecision.intents).Count -eq 0 -and
            @($pPatch.versionDecision.changedContracts).Count -eq 0) 'Ordinary product change without Release intents must resolve to patch.'

        # Minor intent + product change -> 0.2.0.
        $lastVer = @{ sourceSha = $vPatch; version = '0.1.1'; tag = 'v0.1.1' }
        $vMinor = $vCommits.vMinor
        $pMinor = Get-ReleasePlan -Root $verFixture -Candidate $vMinor -LastRelease $lastVer
        Assert ($pMinor.publish -and $pMinor.version -ceq '0.2.0' -and $pMinor.tag -ceq 'v0.2.0' -and
            $pMinor.versionDecision.previousVersion -ceq '0.1.1' -and
            $pMinor.versionDecision.resolvedVersion -ceq '0.2.0' -and
            $pMinor.versionDecision.bump -ceq 'minor' -and
            @($pMinor.versionDecision.intents).Count -eq 1 -and
            $pMinor.versionDecision.intents[0].path -ceq 'eng/release-intents/2026-12-09-nav-history.json' -and
            $pMinor.versionDecision.intents[0].kind -ceq 'minor' -and
            $pMinor.versionDecision.intents[0].summary -ceq 'Add Back and Forward navigation') 'Minor intent must bump to 0.2.0 and populate versionDecision.'

        # Rehearsal / no-baseline planning on a branch containing valid checked-in Release intents succeeds and stays at $initial.
        $pRehearsal = Get-ReleasePlan -Root $verFixture -Candidate $vMinor
        Assert ($pRehearsal.publish -and $pRehearsal.version -ceq '0.1.0' -and
            $pRehearsal.versionDecision.bump -ceq 'initial' -and
            @($pRehearsal.versionDecision.intents).Count -eq 0) 'No-baseline rehearsal planning with valid checked-in intents must return initial version without failing.'

        # Already-released intent left in tree must NOT affect the next release (ordinary fix bumps patch to 0.2.1).
        $lastVer = @{ sourceSha = $vMinor; version = '0.2.0'; tag = 'v0.2.0' }
        $vAfterMinor = $vCommits.vAfterMinor
        $pAfterMinor = Get-ReleasePlan -Root $verFixture -Candidate $vAfterMinor -LastRelease $lastVer
        Assert ($pAfterMinor.publish -and $pAfterMinor.version -ceq '0.2.1' -and
            $pAfterMinor.versionDecision.bump -ceq 'patch' -and
            @($pAfterMinor.versionDecision.intents).Count -eq 0) 'Already-released intents remaining in tree must not bump subsequent releases.'

        # Milestone-only minor intent (no product files changed) MUST authorize publication.
        $lastVer = @{ sourceSha = $vAfterMinor; version = '0.2.1'; tag = 'v0.2.1' }
        $vMilestoneMinor = $vCommits.vMilestoneMinor
        $pMilestoneMinor = Get-ReleasePlan -Root $verFixture -Candidate $vMilestoneMinor -LastRelease $lastVer
        Assert ($pMilestoneMinor.publish -and $pMilestoneMinor.version -ceq '0.3.0' -and
            $pMilestoneMinor.versionDecision.bump -ceq 'minor' -and
            @($pMilestoneMinor.versionDecision.intents).Count -eq 1) 'Milestone-only minor intent must authorize publication without product file edits.'

        # Pruning / deleting historical intents alone MUST NOT trigger publication.
        $lastVer = @{ sourceSha = $vMilestoneMinor; version = '0.3.0'; tag = 'v0.3.0' }
        $vPruneOnly = $vCommits.vPruneOnly
        $pPruneOnly = Get-ReleasePlan -Root $verFixture -Candidate $vPruneOnly -LastRelease $lastVer
        Assert (!$pPruneOnly.publish -and @($pPruneOnly.versionDecision.intents).Count -eq 0) 'Pruning historical intent files alone must never trigger a release.'

        # Pruning historical intent + ordinary product fix -> patch bump (0.3.1), pruned intent ignored.
        $vPrunePlusFix = $vCommits.vPrunePlusFix
        $pPrunePlusFix = Get-ReleasePlan -Root $verFixture -Candidate $vPrunePlusFix -LastRelease $lastVer
        Assert ($pPrunePlusFix.publish -and $pPrunePlusFix.version -ceq '0.3.1' -and
            $pPrunePlusFix.versionDecision.bump -ceq 'patch' -and
            @($pPrunePlusFix.versionDecision.intents).Count -eq 0) 'Pruned historical intent combined with fix must resolve as patch.'

        # compatible-contract intent alone MUST NOT trigger publication; with product change -> patch and intent recorded.
        $lastVer = @{ sourceSha = $vPrunePlusFix; version = '0.3.1'; tag = 'v0.3.1' }
        $vCompatOnly = $vCommits.vCompatOnly
        $pCompatOnly = Get-ReleasePlan -Root $verFixture -Candidate $vCompatOnly -LastRelease $lastVer
        Assert (!$pCompatOnly.publish -and @($pCompatOnly.versionDecision.intents).Count -eq 1 -and
            $pCompatOnly.versionDecision.intents[0].kind -ceq 'compatible-contract') 'compatible-contract intent alone must not trigger publication.'
        $vCompatWithProd = $vCommits.vCompatWithProd
        $pCompatWithProd = Get-ReleasePlan -Root $verFixture -Candidate $vCompatWithProd -LastRelease $lastVer
        Assert ($pCompatWithProd.publish -and $pCompatWithProd.version -ceq '0.3.2' -and
            $pCompatWithProd.versionDecision.bump -ceq 'patch' -and
            @($pCompatWithProd.versionDecision.intents).Count -eq 1 -and
            !$pCompatWithProd.versionDecision.intents[0].Contains('summary')) 'compatible-contract with product change must publish as patch and retain intent.'

        # Multi-commit aggregation + pre-1.0 breaking + pending intent surviving docs-only commit + reserved minor tag skipping.
        $lastVer = @{ sourceSha = $vCompatWithProd; version = '0.3.2'; tag = 'v0.3.2' }
        $vAggMulti = $vCommits.vAggMulti
        $pAggMulti = Get-ReleasePlan -Root $verFixture -Candidate $vAggMulti -LastRelease $lastVer
        Assert ($pAggMulti.publish -and $pAggMulti.version -ceq '0.4.0' -and
            $pAggMulti.versionDecision.bump -ceq 'minor' -and
            @($pAggMulti.versionDecision.intents).Count -eq 2) 'Multiple minor + pre-1.0 breaking intents across commits must aggregate to one minor bump and survive a later docs commit.'
        $pAggReserved = Get-ReleasePlan -Root $verFixture -Candidate $vAggMulti -LastRelease $lastVer -ReservedVersions @('0.4.0', '0.4.1')
        Assert ($pAggReserved.publish -and $pAggReserved.version -ceq '0.4.2' -and
            $pAggReserved.versionDecision.bump -ceq 'minor') 'Reserved minor tag collision in Get-ReleasePlan must step patch to 0.4.2.'

        # Milestone-only major graduation to 1.0.0 without product file edits; reserved v1.0.0 fails closed.
        $lastVer = @{ sourceSha = $vAggMulti; version = '0.4.2'; tag = 'v0.4.2' }
        $vGrad = $vCommits.vGrad
        $pGrad = Get-ReleasePlan -Root $verFixture -Candidate $vGrad -LastRelease $lastVer
        Assert ($pGrad.publish -and $pGrad.version -ceq '1.0.0' -and $pGrad.tag -ceq 'v1.0.0' -and
            $pGrad.versionDecision.previousVersion -ceq '0.4.2' -and
            $pGrad.versionDecision.resolvedVersion -ceq '1.0.0' -and
            $pGrad.versionDecision.bump -ceq 'major' -and
            @($pGrad.versionDecision.intents).Count -eq 1 -and
            $pGrad.versionDecision.intents[0].targetVersion -ceq '1.0.0') 'Milestone-only major graduation intent must publish 1.0.0 without product edits.'
        Rejects {
            Get-ReleasePlan -Root $verFixture -Candidate $vGrad -LastRelease $lastVer -ReservedVersions @('1.0.0')
        } 'Get-ReleasePlan must fail closed when explicit major targetVersion tag v1.0.0 is already reserved.'

        # Post-1.0 (>= 1.0.0) breaking intent resolves to major 2.0.0; omitting targetVersion fails closed.
        $lastVer = @{ sourceSha = $vGrad; version = '1.0.0'; tag = 'v1.0.0' }
        $vPostOneBreak = $vCommits.vPostOneBreak
        $pPostOneBreak = Get-ReleasePlan -Root $verFixture -Candidate $vPostOneBreak -LastRelease $lastVer
        Assert ($pPostOneBreak.publish -and $pPostOneBreak.version -ceq '2.0.0' -and
            $pPostOneBreak.versionDecision.bump -ceq 'major') 'Post-1.0 breaking intent with targetVersion 2.0.0 must resolve to 2.0.0.'

        # Conflicting major targetVersion in same release window fails closed.
        $vConflict = $vCommits.vConflict
        Rejects {
            Get-ReleasePlan -Root $verFixture -Candidate $vConflict -LastRelease $lastVer
        } 'Conflicting targetVersion across intents in one release window must fail closed in Get-ReleasePlan.'

        # Bad intent file added in candidate fails closed for BOTH baseline and initial/no-baseline planning!
        $lastVer = @{ sourceSha = $vConflict; version = '2.0.0'; tag = 'v2.0.0' }
        $vBadSchema = $vCommits.vBadSchema
        Rejects { Get-ReleasePlan -Root $verFixture -Candidate $vBadSchema -LastRelease $lastVer } 'Added malformed intent must fail closed in Get-ReleasePlan.'
        Rejects { Get-ReleasePlan -Root $verFixture -Candidate $vBadSchema } 'Checked-in malformed intent must fail closed during initial/no-baseline planning.'

        # Write-ReleasePlanSummary renders versionDecision and HTML-escapes intent fields while keeping no-ops free of next version.
        $verSumPath = Join-Path $verFixture 'ver-summary.md'
        Write-ReleasePlanSummary -Plan $pMinor -Path $verSumPath
        $minorSum = Get-Content -LiteralPath $verSumPath -Raw
        Assert ($minorSum.Contains('Version decision') -and
            $minorSum.Contains('**0.2.0**') -and $minorSum.Contains('`minor`') -and $minorSum.Contains('`0.1.1`') -and
            $minorSum.Contains('Contributing Release intents') -and
            $minorSum.Contains('eng/release-intents/2026-12-09-nav-history.json') -and
            $minorSum.Contains('Add Back and Forward navigation') -and
            $minorSum.Contains('New user-visible browsing feature.')) 'Minor release plan summary must show versionDecision and contributing Release intents.'
        Remove-Item -LiteralPath $verSumPath

        Write-ReleasePlanSummary -Plan $pGrad -Path $verSumPath
        $gradSum = Get-Content -LiteralPath $verSumPath -Raw
        Assert ($gradSum.Contains('**1.0.0**') -and $gradSum.Contains('`major`') -and
            $gradSum.Contains('target=1.0.0') -and
            $gradSum.Contains('Graduate Org explorer to 1.0.0')) 'Major graduation summary must show major bump, targetVersion, and summary.'
        Remove-Item -LiteralPath $verSumPath

        Write-ReleasePlanSummary -Plan $pCompatOnly -Path $verSumPath
        $compatNoopSum = Get-Content -LiteralPath $verSumPath -Raw
        Assert ($compatNoopSum.Contains('No release published - expected no-op') -and
            !$compatNoopSum.Contains('0.3.2')) 'No-op summary with compatible-contract intent must not announce next unreleased version.'
        Remove-Item -LiteralPath $verSumPath

        $xssPlan = [ordered]@{
            schemaVersion = 1; publish = $true; sourceSha = $vMinor; lastSourceSha = $vPatch; lastTag = 'v0.1.1'
            version = '0.2.0'; tag = 'v0.2.0'; changedPaths = @('eng/release-intents/2026-12-09-xss.json')
            reason = 'Unpublished release intent since the last successful publication.'
            versionDecision = [ordered]@{
                previousVersion = '0.1.1'; resolvedVersion = '0.2.0'; bump = 'minor'; changedContracts = @()
                intents = @([ordered]@{
                    path = 'eng/release-intents/2026-12-09-xss.json'
                    kind = 'minor'
                    summary = 'Render <img src=x onerror=alert(1)> and [link](https://evil.invalid)'
                    rationale = 'Escape <script>alert(1)</script> safely.'
                })
            }
        }
        Write-ReleasePlanSummary -Plan $xssPlan -Path $verSumPath
        $xssSum = Get-Content -LiteralPath $verSumPath -Raw
        Assert ($xssSum.Contains('<pre><code>') -and
            $xssSum.Contains('&lt;img src=x onerror=alert(1)&gt;') -and
            $xssSum.Contains('&lt;script&gt;alert(1)&lt;/script&gt;') -and
            !$xssSum.Contains('<img') -and !$xssSum.Contains('<script')) 'Release intent fields in job summaries must be HTML-encoded inside pre/code blocks.'
        Remove-Item -LiteralPath $verSumPath
    } finally {
        if (Test-Path $verFixture) { Remove-Item $verFixture -Recurse -Force }
    }
    } finally {
        if (Test-Path $fixture) { Remove-Item $fixture -Recurse -Force }
    }
}

$slotCompatibilityAndPr = {
    param([string]$root)
    $liveManifestPath = Join-Path $root 'eng\compatibility-contracts.json'

    # Helper copying the real live Compatibility contract source files into an isolated directory for drift tests.
    $contractSourceFiles = @(
        'eng\compatibility-contracts.json',
        'eng\Package-Windows.ps1',
        'eng\ReleaseSigning.ps1',
        'schemas\import-v1.schema.json',
        'src\OrgExplorer.Desktop\update-trust.json',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.Compatibility.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.Favorites.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.ImportValidation.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.LocalSqlite.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.NoteDocuments.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.PersonNotes.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.Synchronization.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.TeamNoteDocuments.cs',
        'src\OrgExplorer.Workflow\ApplicationWorkflow.Validation.cs',
        'src\OrgExplorer.Workflow\Updates\ReleaseChecks.cs',
        'src\OrgExplorer.Workflow\Updates\UpdateChecker.cs',
        'src\OrgExplorer.Workflow\Updates\UpdateSettings.cs',
        'src\OrgExplorer.Workflow\Updates\UpdateTrust.cs',
        'src\OrgExplorer.Workflow\WorkspaceSettings.cs'
    )
    function Copy-ContractSurfaceFixture([string]$Destination) {
        foreach ($rel in $contractSourceFiles) {
            $dest = Join-Path $Destination $rel
            $dir = [IO.Path]::GetDirectoryName($dest)
            if (!(Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            Copy-Item -LiteralPath (Join-Path $root $rel) -Destination $dest -Force
        }
    }

    $driftFixture = Join-Path $root ('.test-workspaces\compat-drift-' + [guid]::NewGuid().ToString('N'))
    try {
        Copy-ContractSurfaceFixture $driftFixture
        $null = Assert-CompatibilityContracts -Root $driftFixture

        # LF vs CRLF line endings on schemas/import-v1.schema.json must hash identically.
        $schemaPath = Join-Path $driftFixture 'schemas\import-v1.schema.json'
        $schemaText = [IO.File]::ReadAllText($schemaPath, [Text.UTF8Encoding]::new($false, $true))
        [IO.File]::WriteAllText($schemaPath, $schemaText.Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
        $null = Assert-CompatibilityContracts -Root $driftFixture
        [IO.File]::WriteAllText($schemaPath, $schemaText.Replace("`r`n", "`n").Replace("`n", "`r`n"), [Text.UTF8Encoding]::new($false))
        $null = Assert-CompatibilityContracts -Root $driftFixture

        # Representative drift mutations across all 5 Compatibility contract surfaces (all 10 contract IDs).
        $driftMutations = @(
            @{ name = 'workspace.sqlite SupportedWorkspaceVersion'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.Compatibility.cs'; old = 'SupportedWorkspaceVersion { get; init; } = 3;'; new = 'SupportedWorkspaceVersion { get; init; } = 4;' },
            @{ name = 'workspace.sqlite format_version'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.LocalSqlite.cs'; old = 'INSERT INTO workspace VALUES (1, 3, $identity, $revision);'; new = 'INSERT INTO workspace VALUES (1, 4, $identity, $revision);' },
            @{ name = 'workspace.snapshot supportedVersions'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.Synchronization.cs'; old = 'return version is 1 or 2 ? version : throw new UnsupportedWorkspaceVersion("Snapshot publication", version);'; new = 'return version is 1 or 2 or 3 ? version : throw new UnsupportedWorkspaceVersion("Snapshot publication", version);' },
            @{ name = 'workspace.note schemaVersion'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.NoteDocuments.cs'; old = 'if (metadata.SchemaVersion != 1)'; new = 'if (metadata.SchemaVersion != 2)' },
            @{ name = 'workspace.favorites formatVersion'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.Favorites.cs'; old = 'if (reader.GetInt32(1) != 1)'; new = 'if (reader.GetInt32(1) != 2)' },
            @{ name = 'import.schema digest'; file = 'schemas\import-v1.schema.json'; old = '"Partial person updates.'; new = '"Partial person updates (drifted).' },
            @{ name = 'import.schema code version'; file = 'src\OrgExplorer.Workflow\ApplicationWorkflow.ImportValidation.cs'; old = 'number != 1'; new = 'number != 2' },
            @{ name = 'update.protocol protocolVersion'; file = 'src\OrgExplorer.Workflow\Updates\UpdateChecker.cs'; old = 'release.GetProperty("protocolVersion").GetInt32() != 1'; new = 'release.GetProperty("protocolVersion").GetInt32() != 2' },
            @{ name = 'update.trust key change'; file = 'src\OrgExplorer.Desktop\update-trust.json'; old = '"keyId": "org-explorer-2026-11"'; new = '"keyId": "org-explorer-2026-12"' },
            @{ name = 'update.settings schemaVersion'; file = 'src\OrgExplorer.Workflow\Updates\UpdateSettings.cs'; old = 'json.RootElement.GetProperty("schemaVersion").GetInt32() != 1'; new = 'json.RootElement.GetProperty("schemaVersion").GetInt32() != 2' },
            @{ name = 'workspace.settings schemaVersion'; file = 'src\OrgExplorer.Workflow\WorkspaceSettings.cs'; old = 'value.SchemaVersion != 1'; new = 'value.SchemaVersion != 2' },
            @{ name = 'packaging.identity minimumWindowsBuild'; file = 'eng\Package-Windows.ps1'; old = 'minimumWindowsBuild = 22000'; new = 'minimumWindowsBuild = 26100' },
            @{ name = 'packaging.identity appId'; file = 'eng\Package-Windows.ps1'; old = "appId = 'geevensingh.OrgExplorer'"; new = "appId = 'geevensingh.OrgExplorerV2'" }
        )
        foreach ($m in $driftMutations) {
            $target = Join-Path $driftFixture $m.file
            $original = [IO.File]::ReadAllText($target, [Text.UTF8Encoding]::new($false, $true))
            Assert ($original.Contains($m.old)) "Drift fixture target missing expected snippet for $($m.name)."
            try {
                [IO.File]::WriteAllText($target, $original.Replace($m.old, $m.new), [Text.UTF8Encoding]::new($false))
                Rejects { Assert-CompatibilityContracts -Root $driftFixture } "Live drift on $($m.name) must fail closed."
            } finally {
                [IO.File]::WriteAllText($target, $original, [Text.UTF8Encoding]::new($false))
            }
        }

        # Manifest missing a contract ID or carrying an unknown extra contract ID must fail closed.
        $manifestTarget = Join-Path $driftFixture 'eng\compatibility-contracts.json'
        $origManifestText = [IO.File]::ReadAllText($manifestTarget, [Text.UTF8Encoding]::new($false, $true))
        try {
            $missingObj = $origManifestText | ConvertFrom-Json -AsHashtable
            $missingObj.contracts.Remove('workspace.note')
            [IO.File]::WriteAllText($manifestTarget, ($missingObj | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
            Rejects { Assert-CompatibilityContracts -Root $driftFixture } 'Manifest omitting a tracked contract ID must fail closed.'

            $extraObj = $origManifestText | ConvertFrom-Json -AsHashtable
            $extraObj.contracts['invented.contract'] = @{ version = 1 }
            [IO.File]::WriteAllText($manifestTarget, ($extraObj | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
            Rejects { Assert-CompatibilityContracts -Root $driftFixture } 'Manifest declaring an untracked extra contract ID must fail closed.'
        } finally {
            [IO.File]::WriteAllText($manifestTarget, $origManifestText, [Text.UTF8Encoding]::new($false))
        }
    } finally {
        if (Test-Path $driftFixture) { Remove-Item $driftFixture -Recurse -Force }
    }

    # Isolated Git PR guardrail fixtures: immutability, contract diff/coverage, removed-ID & retired-ID lifecycle,
    # -M100% similar-intent pruning, tags, rollout transition, and CI env detection.
    $prFixture = Join-Path $root ('.test-workspaces\compat-pr-' + [guid]::NewGuid().ToString('N'))
    $bridgeKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $bridgePubBytes = $bridgeKey.ExportSubjectPublicKeyInfo()
        $bridgePubB64 = [Convert]::ToBase64String($bridgePubBytes)
        $bridgePubSha = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($bridgePubBytes)).Replace('-', '').ToLowerInvariant()

        $baseSurfaceFiles = @{}
        foreach ($rel in $contractSourceFiles) {
            if ($rel -ceq 'eng\compatibility-contracts.json') { continue }
            $baseSurfaceFiles[$rel.Replace('\', '/')] = [IO.File]::ReadAllBytes((Join-Path $root $rel))
        }
        $baseSurfaceFiles['src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj'] = '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>'

        $liveManifestRaw = [IO.File]::ReadAllText($liveManifestPath, [Text.UTF8Encoding]::new($false, $true))
        $reformattedManifest = ($liveManifestRaw | ConvertFrom-Json -AsHashtable) | ConvertTo-Json -Depth 10 -Compress

        $nonContractFiles = @{ 'eng/compatibility-contracts.json' = $reformattedManifest }
        foreach ($rel in @(
            'src\OrgExplorer.Workflow\ApplicationWorkflow.LocalSqlite.cs',
            'src\OrgExplorer.Workflow\ApplicationWorkflow.Synchronization.cs',
            'src\OrgExplorer.Workflow\ApplicationWorkflow.ImportValidation.cs',
            'src\OrgExplorer.Workflow\Updates\UpdateChecker.cs',
            'eng\Package-Windows.ps1'
        )) {
            $comment = if ($rel.EndsWith('.ps1')) { "`n# routine non-contract comment`n" } else { "`n// routine non-contract comment`n" }
            $origText = [IO.File]::ReadAllText((Join-Path $root $rel), [Text.UTF8Encoding]::new($false, $true))
            $nonContractFiles[$rel.Replace('\', '/')] = $origText + $comment
        }

        $origTrustRaw = [IO.File]::ReadAllText((Join-Path $root 'src\OrgExplorer.Desktop\update-trust.json'), [Text.UTF8Encoding]::new($false, $true))
        $bridgeTrustObj = $origTrustRaw | ConvertFrom-Json -AsHashtable
        $bridgeTrustObj.keys = @($bridgeTrustObj.keys) + @([ordered]@{ keyId = 'org-explorer-2027-01'; algorithm = 'ES256'; publicKey = $bridgePubB64 })
        $bridgeTrustJson = $bridgeTrustObj | ConvertTo-Json -Depth 10

        $bridgeManifestObj = $liveManifestRaw | ConvertFrom-Json -AsHashtable
        $bridgeManifestObj.contracts['update.trust'].keys = @($bridgeManifestObj.contracts['update.trust'].keys) + @([ordered]@{
            algorithm = 'ES256'; keyId = 'org-explorer-2027-01'; publicKeySha256 = $bridgePubSha
        })
        $bridgeManifestJson = $bridgeManifestObj | ConvertTo-Json -Depth 10

        $origPkgRaw = [IO.File]::ReadAllText((Join-Path $root 'eng\Package-Windows.ps1'), [Text.UTF8Encoding]::new($false, $true))
        $bumpedPkgRaw = $origPkgRaw.Replace('minimumWindowsBuild = 22000', 'minimumWindowsBuild = 26100')
        $twoContractManifestObj = $bridgeManifestJson | ConvertFrom-Json -AsHashtable
        $twoContractManifestObj.contracts['packaging.identity'].minimumWindowsBuild = 26100
        $twoContractManifestJson = $twoContractManifestObj | ConvertTo-Json -Depth 10

        $baseWithRetiredManifestObj = $liveManifestRaw | ConvertFrom-Json -AsHashtable
        $baseWithRetiredManifestObj.contracts['legacy.retired'] = [ordered]@{ formatVersion = 1 }
        $baseWithRetiredManifestJson = $baseWithRetiredManifestObj | ConvertTo-Json -Depth 10

        $driftedManifestObj = $liveManifestRaw | ConvertFrom-Json -AsHashtable
        $driftedManifestObj.contracts['workspace.note'].schemaVersion = 2
        $driftedManifestJson = $driftedManifestObj | ConvertTo-Json -Depth 10

        $origCheckerRaw = [IO.File]::ReadAllText((Join-Path $root 'src\OrgExplorer.Workflow\Updates\UpdateChecker.cs'), [Text.UTF8Encoding]::new($false, $true))
        $driftedCheckerRaw = $origCheckerRaw.Replace('release.GetProperty("protocolVersion").GetInt32() != 1', 'release.GetProperty("protocolVersion").GetInt32() != 2')
        Assert ($driftedCheckerRaw -cne $origCheckerRaw) 'UpdateChecker.cs fixture must contain protocolVersion != 1.'
        $origSigningRaw = [IO.File]::ReadAllText((Join-Path $root 'eng\ReleaseSigning.ps1'), [Text.UTF8Encoding]::new($false, $true))
        $driftedSigningRaw = $origSigningRaw.Replace('protocolVersion = 1', 'protocolVersion = 2')
        Assert ($driftedSigningRaw -cne $origSigningRaw) 'ReleaseSigning.ps1 fixture must contain protocolVersion = 1.'

        $mergedMinorIntentJson = '{"schemaVersion":1,"kind":"minor","summary":"Historical merged feature","rationale":"Merged in prior release."}'
        $oldCompatIntentJson = "{`n  `"schemaVersion`": 1,`n  `"kind`": `"compatible-contract`",`n  `"rationale`": `"Additive second ES256 key for bridge rotation.`",`n  `"contracts`": [`n    `"update.trust`"`n  ]`n}`n"
        $similarNewCompatIntentJson = "{`n  `"schemaVersion`": 1,`n  `"kind`": `"compatible-contract`",`n  `"rationale`": `"Additive third ES256 key for bridge rotation.`",`n  `"contracts`": [`n    `"update.trust`"`n  ]`n}`n"
        $retireLegacyIntentJson = '{"schemaVersion":1,"kind":"breaking","summary":"Retire legacy interchange contract","rationale":"Removed legacy contract.","contracts":["legacy.retired"]}'

        New-Item -ItemType Directory -Path $prFixture -Force | Out-Null
        git -C $prFixture init --quiet -b main
        $prCommits = Invoke-FixtureFastImport -Root $prFixture -HeadRef 'baseWithManifest' -Commits @(
            @{ name = 'preManifestBase'; message = 'Pre-manifest baseline'; files = $baseSurfaceFiles; tags = @('v0.1.9') }
            @{ name = 'baseWithManifest'; from = 'preManifestBase'; message = 'Add compatibility contract manifest and merged intent'; tags = @('v0.1.19'); files = @{
                'eng/compatibility-contracts.json' = $liveManifestRaw
                'eng/release-intents/2026-12-01-merged-minor.json' = $mergedMinorIntentJson
            } }
            @{ name = 'nonContractHead'; from = 'baseWithManifest'; message = 'Routine edits without changing tracked contracts'; files = $nonContractFiles }
            @{ name = 'unaccountedHead'; from = 'baseWithManifest'; message = 'Update trust contract without Release intent'; files = @{
                'src/OrgExplorer.Desktop/update-trust.json' = $bridgeTrustJson
                'eng/compatibility-contracts.json' = $bridgeManifestJson
            } }
            @{ name = 'minorWrongHead'; from = 'unaccountedHead'; message = 'Minor intent attempting to cover contract'; files = @{
                'eng/release-intents/2026-12-09-minor-wrong.json' = '{"schemaVersion":1,"kind":"minor","summary":"Add bridge key","rationale":"Wrong kind for contract.","contracts":["update.trust"]}'
            } }
            @{ name = 'compatOkHead'; from = 'unaccountedHead'; message = 'Compatible-contract intent for bridge key'; files = @{
                'eng/release-intents/2026-12-09-bridge-key.json' = $oldCompatIntentJson
            } }
            @{ name = 'breaking0xHead'; from = 'unaccountedHead'; message = 'Pre-1.0 breaking intent covering update.trust'; files = @{
                'eng/release-intents/2026-12-09-break-trust.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Rotate update trust root","rationale":"Breaking key cutover.","contracts":["update.trust"]}'
            } }
            @{ name = 'breaking0xBadTargetHead'; from = 'unaccountedHead'; message = 'Pre-1.0 breaking with targetVersion'; files = @{
                'eng/release-intents/2026-12-09-break-bad-target.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Rotate update trust root","rationale":"Wrong targetVersion on 0.x.","targetVersion":"2.0.0","contracts":["update.trust"]}'
            } }
            @{ name = 'partialHead'; from = 'breaking0xHead'; message = 'Also change packaging.identity without covering it'; files = @{
                'eng/Package-Windows.ps1' = $bumpedPkgRaw
                'eng/compatibility-contracts.json' = $twoContractManifestJson
            } }
            @{ name = 'combinedHead'; from = 'partialHead'; message = 'Cover packaging.identity with major 1.0.0 intent'; files = @{
                'eng/release-intents/2026-12-09-major-v1.json' = '{"schemaVersion":1,"kind":"major","summary":"Graduate to 1.0.0 with new Windows baseline","rationale":"Owner-approved 1.0.0 milestone.","targetVersion":"1.0.0","contracts":["packaging.identity"]}'
            } }
            @{ name = 'unknownContractHead'; from = 'baseWithManifest'; message = 'Unknown contract ID in intent'; files = @{
                'eng/release-intents/2026-12-09-unknown-id.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Bad ID.","contracts":["does.not.exist"]}'
            } }
            @{ name = 'editMergedHead'; from = 'baseWithManifest'; message = 'Modify already-merged Release intent'; files = @{
                'eng/release-intents/2026-12-01-merged-minor.json' = '{"schemaVersion":1,"kind":"minor","summary":"Tampered merged summary","rationale":"Edited historical intent."}'
            } }
            @{ name = 'renameMergedHead'; from = 'baseWithManifest'; message = 'Rename already-merged Release intent'; delete = @('eng/release-intents/2026-12-01-merged-minor.json'); files = @{
                'eng/release-intents/2026-12-09-renamed-minor.json' = $mergedMinorIntentJson
            } }
            @{ name = 'pruneAndAddHead'; from = 'baseWithManifest'; message = 'Prune historical intent and add unrelated new intent'; delete = @('eng/release-intents/2026-12-01-merged-minor.json'); files = @{
                'eng/release-intents/2026-12-10-team-filter.json' = '{"schemaVersion":1,"kind":"minor","summary":"Add quick team filter dropdown","rationale":"Distinct new user-visible search filtering control."}'
            } }
            @{ name = 'baseWithCompatIntent'; from = 'baseWithManifest'; message = 'Merged compatible-contract intent baseline'; files = @{
                'eng/release-intents/2026-12-02-old-bridge-key.json' = $oldCompatIntentJson
            } }
            @{ name = 'pruneSimilarCompatHead'; from = 'baseWithCompatIntent'; message = 'Prune released compatible-contract intent and add very similar new one'; delete = @('eng/release-intents/2026-12-02-old-bridge-key.json'); files = @{
                'eng/release-intents/2026-12-10-new-bridge-key.json' = $similarNewCompatIntentJson
            } }
            @{ name = 'deletedManifestHead'; from = 'baseWithManifest'; message = 'Delete compatibility contracts manifest'; delete = @('eng/compatibility-contracts.json') }
            @{ name = 'driftedUpdateProtocolHead'; from = 'baseWithManifest'; message = 'Bump both update-protocol constants without updating manifest'; files = @{
                'src/OrgExplorer.Workflow/Updates/UpdateChecker.cs' = $driftedCheckerRaw
                'eng/ReleaseSigning.ps1' = $driftedSigningRaw
            } }
            @{ name = 'compatDriftedManifestHead'; from = 'baseWithManifest'; message = 'Change manifest without matching source update'; files = @{
                'eng/compatibility-contracts.json' = $driftedManifestJson
                'eng/release-intents/2026-12-12-drifted-compat.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Drifted manifest-only change.","contracts":["workspace.note"]}'
            } }
            @{ name = 'compatNoopHead'; from = 'baseWithManifest'; message = 'Compatible-contract intent without shipped product changes'; files = @{
                'eng/release-intents/2026-12-12-noop-compat.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Compatible acknowledgement without shipped changes.","contracts":["workspace.note"]}'
            } }
            @{ name = 'baseWithRetiredCandidate'; from = 'baseWithManifest'; message = 'Historical baseline carrying a contract later retired'; files = @{
                'eng/compatibility-contracts.json' = $baseWithRetiredManifestJson
            } }
            @{ name = 'removedUncoveredHead'; from = 'baseWithRetiredCandidate'; message = 'Remove legacy.retired contract without covering intent'; files = @{
                'eng/compatibility-contracts.json' = $liveManifestRaw
                'src/retire-legacy.txt' = 'retire legacy contract'
            } }
            @{ name = 'removedUnknownIdHead'; from = 'baseWithRetiredCandidate'; message = 'Remove legacy.retired with unknown contract ID in intent'; files = @{
                'eng/compatibility-contracts.json' = $liveManifestRaw
                'src/retire-legacy.txt' = 'retire legacy contract'
                'eng/release-intents/2026-12-12-retire-unknown.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Retire legacy","rationale":"Remove contract.","contracts":["legacy.retired","does.not.exist"]}'
            } }
            @{ name = 'removedCoveredHead'; from = 'baseWithRetiredCandidate'; message = 'Remove legacy.retired with breaking intent naming removed ID'; files = @{
                'eng/compatibility-contracts.json' = $liveManifestRaw
                'src/retire-legacy.txt' = 'retire legacy contract'
                'eng/release-intents/2026-12-12-retire-legacy.json' = $retireLegacyIntentJson
            } }
            @{ name = 'removedBranchIntentHead'; from = 'removedUncoveredHead'; message = 'Add breaking intent in second branch commit'; files = @{
                'eng/release-intents/2026-12-12-retire-legacy.json' = $retireLegacyIntentJson
            } }
            @{ name = 'mergedRemovedHead'; from = 'baseWithRetiredCandidate'; merge = 'removedBranchIntentHead'; message = 'Merge two-commit contract retirement PR'; files = @{
                'eng/compatibility-contracts.json' = $liveManifestRaw
                'src/retire-legacy.txt' = 'retire legacy contract'
                'eng/release-intents/2026-12-12-retire-legacy.json' = $retireLegacyIntentJson
            } }
            @{ name = 'afterMergedRemovedHead'; from = 'mergedRemovedHead'; message = 'Subsequent commit after merge-committed contract retirement'; files = @{
                'src/after-merge-retire.txt' = 'follow-up after merge retirement'
                'eng/release-intents/2026-12-13-after-merge.json' = '{"schemaVersion":1,"kind":"minor","summary":"Follow-up after merge retirement","rationale":"Feature after merge-committed retirement."}'
            } }
            @{ name = 'afterRemovedHead'; from = 'removedCoveredHead'; message = 'Subsequent PR after contract removal with unpruned historical intent'; files = @{
                'src/after-retire.txt' = 'subsequent feature after retirement'
                'eng/release-intents/2026-12-13-post-retire-feature.json' = '{"schemaVersion":1,"kind":"minor","summary":"Add post-retirement capability","rationale":"Follow-up feature after contract removal."}'
            } }
            @{ name = 'afterRemovedReuseRetiredHead'; from = 'removedCoveredHead'; message = 'Subsequent PR erroneously referencing already-retired contract ID'; files = @{
                'eng/release-intents/2026-12-13-reuse-retired.json' = '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Should reject already-retired ID.","contracts":["legacy.retired"]}'
            } }
            @{ name = 'post1BreakNoTargetHead'; from = 'unaccountedHead'; message = 'Post-1.0 breaking without targetVersion'; files = @{
                'eng/release-intents/2026-12-11-break-no-target.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Drop old trust","rationale":"Missing targetVersion on >= 1.0.0.","contracts":["update.trust"]}'
            } }
            @{ name = 'post1WrongMajorHead'; from = 'baseWithManifest'; message = 'Post-1.0 major with wrong targetVersion'; files = @{
                'eng/release-intents/2026-12-11-wrong-major.json' = '{"schemaVersion":1,"kind":"major","summary":"Wrong major","rationale":"Should be 2.0.0.","targetVersion":"3.0.0"}'
            } }
            @{ name = 'post1V2OkHead'; from = 'unaccountedHead'; message = 'Post-1.0 breaking with matching targetVersion 2.0.0'; files = @{
                'eng/release-intents/2026-12-11-break-v2.json' = '{"schemaVersion":1,"kind":"breaking","summary":"Drop v1 trust root","rationale":"Approved v2.0.0 breaking release.","targetVersion":"2.0.0","contracts":["update.trust"]}'
            } }
        )

        $preManifestBase = $prCommits.preManifestBase
        $baseWithManifest = $prCommits.baseWithManifest
        $nonContractHead = $prCommits.nonContractHead
        $unaccountedHead = $prCommits.unaccountedHead
        $minorWrongHead = $prCommits.minorWrongHead
        $compatOkHead = $prCommits.compatOkHead
        $breaking0xHead = $prCommits.breaking0xHead
        $breaking0xBadTargetHead = $prCommits.breaking0xBadTargetHead
        $partialHead = $prCommits.partialHead
        $combinedHead = $prCommits.combinedHead
        $unknownContractHead = $prCommits.unknownContractHead
        $editMergedHead = $prCommits.editMergedHead
        $renameMergedHead = $prCommits.renameMergedHead
        $pruneAndAddHead = $prCommits.pruneAndAddHead
        $baseWithCompatIntent = $prCommits.baseWithCompatIntent
        $pruneSimilarCompatHead = $prCommits.pruneSimilarCompatHead
        $deletedManifestHead = $prCommits.deletedManifestHead
        $driftedUpdateProtocolHead = $prCommits.driftedUpdateProtocolHead
        $compatDriftedManifestHead = $prCommits.compatDriftedManifestHead
        $compatNoopHead = $prCommits.compatNoopHead
        $baseWithRetiredCandidate = $prCommits.baseWithRetiredCandidate
        $removedUncoveredHead = $prCommits.removedUncoveredHead
        $removedUnknownIdHead = $prCommits.removedUnknownIdHead
        $removedCoveredHead = $prCommits.removedCoveredHead
        $removedBranchIntentHead = $prCommits.removedBranchIntentHead
        $mergedRemovedHead = $prCommits.mergedRemovedHead
        $afterMergedRemovedHead = $prCommits.afterMergedRemovedHead
        $afterRemovedHead = $prCommits.afterRemovedHead
        $afterRemovedReuseRetiredHead = $prCommits.afterRemovedReuseRetiredHead
        $post1BreakNoTargetHead = $prCommits.post1BreakNoTargetHead
        $post1WrongMajorHead = $prCommits.post1WrongMajorHead
        $post1V2OkHead = $prCommits.post1V2OkHead

        # Rollout transition from a pre-manifest baseline returns no diff and passes PR guardrail.
        Assert (@(Get-CompatibilityContractDiff -Root $prFixture -BaseRevision $preManifestBase -HeadRevision $baseWithManifest).Count -eq 0) 'Pre-manifest baseline diff must return empty for first rollout transition.'
        $rolloutPr = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $preManifestBase -HeadRevision $baseWithManifest -LastPublishedVersion '0.1.9'
        Assert ($rolloutPr.prChecked -and @($rolloutPr.changedContracts).Count -eq 0) 'PR guardrail must allow first rollout transition from a pre-manifest baseline.'

        # Case A: Routine non-contract edits to contract-adjacent files + JSON reformatting -> zero false positives (working-tree check).
        git -C $prFixture checkout --quiet $nonContractHead
        Assert (@(Get-CompatibilityContractDiff -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $nonContractHead).Count -eq 0) 'Formatting-only manifest changes must report zero changed contracts.'
        $nonContractRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest
        Assert ($nonContractRes.prChecked -and @($nonContractRes.changedContracts).Count -eq 0) 'Routine non-contract edits must trigger zero false-positive guardrail failures.'

        # Case B: Unaccounted Compatibility contract diff (update.trust bridge key added in live file + manifest, no intent).
        $diffTrust = @(Get-CompatibilityContractDiff -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $unaccountedHead)
        Assert ($diffTrust.Count -eq 1 -and $diffTrust[0] -ceq 'update.trust') 'Contract diff must identify update.trust as the exact changed contract ID.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $unaccountedHead -LastPublishedVersion '0.1.19' } 'Unaccounted Compatibility contract change must fail closed in PR guardrail.'

        # Case C: minor intent does NOT cover a Compatibility contract change.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $minorWrongHead -LastPublishedVersion '0.1.19' } 'A minor intent must not satisfy a Compatibility contract diff.'

        # Case D: compatible-contract intent covering update.trust passes PR guardrail.
        $compatPrRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $compatOkHead -LastPublishedVersion '0.1.19'
        Assert ($compatPrRes.prChecked -and ($compatPrRes.changedContracts -join ',') -ceq 'update.trust' -and
            @($compatPrRes.addedIntents).Count -eq 1) 'compatible-contract intent covering changed contract must pass PR guardrail.'

        # Case E: breaking intent against published 0.1.19: omits targetVersion passes, declaring targetVersion fails.
        $breakPrRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $breaking0xHead -LastPublishedVersion '0.1.19'
        Assert ($breakPrRes.prChecked -and ($breakPrRes.changedContracts -join ',') -ceq 'update.trust') 'Pre-1.0 breaking intent without targetVersion covering changed contract must pass.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $breaking0xBadTargetHead -LastPublishedVersion '0.1.19' } 'Pre-1.0 breaking intent declaring targetVersion must fail closed against published 0.x baseline.'

        # Case F: Partial coverage (2 contracts changed, only 1 covered) fails; adding major(1.0.0) covering second passes.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $partialHead -LastPublishedVersion '0.1.19' } 'Partial contract coverage (1 of 2 changed contracts) must fail closed.'
        $combinedRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $combinedHead -LastPublishedVersion '0.1.19'
        Assert (($combinedRes.changedContracts -join ',') -ceq 'packaging.identity,update.trust') 'Combined breaking + major intents covering all changed contracts must pass with canonical sorted changedContracts.'

        # Case G: Unrecognized contract ID in added Release intent fails closed.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $unknownContractHead -LastPublishedVersion '0.1.19' } 'Unrecognized contract ID in Release intent must fail closed.'

        # Case H: Modifying an already-merged Release intent file (M) fails closed.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $editMergedHead -LastPublishedVersion '0.1.19' } 'Modifying an already-merged Release intent file must fail closed.'

        # Case I: Renaming an already-merged Release intent file (R100) fails closed.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $renameMergedHead -LastPublishedVersion '0.1.19' } 'Renaming an already-merged Release intent file must fail closed.'

        # Case J: Pruning an old merged intent (D) + adding an unrelated OR very similar new intent (A) passes cleanly under -M100%.
        $pruneRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $pruneAndAddHead -LastPublishedVersion '0.1.19'
        Assert ($pruneRes.prChecked -and @($pruneRes.addedIntents).Count -eq 1) 'Pruning an old intent while adding an unrelated new intent must pass.'
        $pruneSimilarRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithCompatIntent -HeadRevision $pruneSimilarCompatHead -LastPublishedVersion '0.1.19'
        Assert ($pruneSimilarRes.prChecked -and @($pruneSimilarRes.addedIntents).Count -eq 1 -and
            $pruneSimilarRes.addedIntents[0].path -ceq 'eng/release-intents/2026-12-10-new-bridge-key.json') 'Pruning a released compatible-contract intent while adding a very similar new compatible-contract intent must pass under -M100%.'

        # Case K: Deleting eng/compatibility-contracts.json or drifting source vs manifest fails closed.
        Rejects { Get-CompatibilityContractDiff -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $deletedManifestHead } 'Deleting eng/compatibility-contracts.json must fail closed in diff.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $deletedManifestHead -LastPublishedVersion '0.1.19' } 'Deleting eng/compatibility-contracts.json must fail closed in PR guardrail.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $driftedUpdateProtocolHead -LastPublishedVersion '0.1.19' } 'Drifted candidate update.protocol constants without manifest update must fail closed in PR guardrail.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -HeadRevision $driftedUpdateProtocolHead } 'No-base revision PR guardrail must reject candidate source drift against its manifest.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $compatDriftedManifestHead -LastPublishedVersion '0.1.19' } 'Drifted manifest-only change disagreeing with candidate source must fail closed in PR guardrail.'

        # Case K2: Removing a Compatibility contract ID from eng/compatibility-contracts.json + retired-ID historical intents.
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithRetiredCandidate -HeadRevision $removedUncoveredHead -LastPublishedVersion '0.1.19' } 'Removing a Compatibility contract ID without naming it in an added intent must fail closed in PR guardrail.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithRetiredCandidate -HeadRevision $removedUnknownIdHead -LastPublishedVersion '0.1.19' } 'Removing a Compatibility contract ID while also naming a genuinely unknown ID must fail closed in PR guardrail.'
        $removedPrRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithRetiredCandidate -HeadRevision $removedCoveredHead -LastPublishedVersion '0.1.19'
        Assert ($removedPrRes.prChecked -and ($removedPrRes.changedContracts -join ',') -ceq 'legacy.retired' -and
            @($removedPrRes.addedIntents).Count -eq 1) 'Removing a Compatibility contract ID with a breaking intent naming that removed ID must pass PR guardrail.'
        $removedTwoCommitPrRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithRetiredCandidate -HeadRevision $removedBranchIntentHead -LastPublishedVersion '0.1.19'
        Assert ($removedTwoCommitPrRes.prChecked -and ($removedTwoCommitPrRes.changedContracts -join ',') -ceq 'legacy.retired' -and
            @($removedTwoCommitPrRes.addedIntents).Count -eq 1) 'Two-commit PR retiring a Compatibility contract ID must pass PR guardrail.'
        $removedNoBaseRes = Assert-ReleasePrGuardrail -Root $prFixture -HeadRevision $removedCoveredHead
        Assert (!$removedNoBaseRes.prChecked -and @($removedNoBaseRes.contractIds).Count -eq 10) 'No-base single-tree guardrail check after merging a contract removal must not reject the historical breaking intent.'
        $afterRemovedPrRes = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $removedCoveredHead -HeadRevision $afterRemovedHead -LastPublishedVersion '0.2.0'
        Assert ($afterRemovedPrRes.prChecked -and @($afterRemovedPrRes.changedContracts).Count -eq 0 -and
            @($afterRemovedPrRes.addedIntents).Count -eq 1) 'Subsequent PR after contract removal with unpruned historical intent naming the retired ID must pass PR guardrail.'
        $afterRemovedNoBaseRes = Assert-ReleasePrGuardrail -Root $prFixture -HeadRevision $afterRemovedHead
        Assert (!$afterRemovedNoBaseRes.prChecked -and $afterRemovedNoBaseRes.treeIntentCount -eq 3) 'Subsequent no-base check with unpruned historical retired-ID intent must pass.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $removedCoveredHead -HeadRevision $afterRemovedReuseRetiredHead -LastPublishedVersion '0.2.0' } 'A subsequent PR adding a new intent referencing an already-retired contract ID must fail closed.'

        # Case L: Published product release version is the baseline; existing tags (including failed-attempt reserved tags) are used only for collision checks.
        git -C $prFixture tag v0.4.2 $baseWithManifest
        git -C $prFixture tag v1.0.0 $baseWithManifest
        $publishedReleasesState = [ordered]@{
            releases = @(
                @{ id = 10; tag_name = 'v0.4.2'; draft = $false; prerelease = $false; published_at = '2026-12-08T00:00:00Z'
                    assets = @(@{ id = 402; name = 'release-provenance.json' }) },
                @{ id = 11; tag_name = 'metadata-v0.4.2-999-1'; draft = $false; prerelease = $false; published_at = '2026-12-09T00:00:00Z'
                    assets = @(@{ id = 403; name = 'release-provenance.json' }) },
                @{ id = 12; tag_name = 'v1.0.0'; draft = $true; prerelease = $false; published_at = '2026-12-10T00:00:00Z'
                    assets = @() },
                @{ id = 13; tag_name = 'v1.0.1'; draft = $false; prerelease = $true; published_at = '2026-12-10T01:00:00Z'
                    assets = @() }
            )
            tags = @(
                @{ ref = 'refs/tags/v0.4.2'; object = @{ type = 'commit'; sha = $baseWithManifest } },
                @{ ref = 'refs/tags/v1.0.0'; object = @{ type = 'commit'; sha = $baseWithManifest } },
                @{ ref = 'refs/tags/v1.0.1'; object = @{ type = 'commit'; sha = $baseWithManifest } }
            )
            provenanceByAssetId = @{
                '402' = [ordered]@{
                    schemaVersion = 1; kind = 'product-release'; version = '0.4.2'; tag = 'v0.4.2'
                    sourceSha = $baseWithManifest; ciRunId = 100; verificationRunId = 200
                }
            }
        }
        $mockReleaseReadApi = {
            param([string]$Endpoint, [bool]$Paginate)
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/releases') {
                return ,@($publishedReleasesState.releases)
            }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/git/matching-refs/tags/v') {
                return ,@($publishedReleasesState.tags)
            }
            if ($Endpoint -cmatch '^repos/geevensingh/org-explorer/releases/assets/([0-9]+)\z') {
                $aid = $Matches[1]
                if ($publishedReleasesState.provenanceByAssetId.ContainsKey($aid)) {
                    return $publishedReleasesState.provenanceByAssetId[$aid]
                }
            }
            throw "Unexpected ReadApi endpoint: $Endpoint"
        }
        $baselineRes = Get-PublishedReleaseBaseline -Root $prFixture -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
        Assert ($baselineRes.publishedVersion -ceq '0.4.2' -and
            ('1.0.0' -cin $baselineRes.reservedVersions) -and
            ('1.0.1' -cin $baselineRes.reservedVersions) -and
            ('0.4.2' -cin $baselineRes.reservedVersions)) 'Published baseline must select last published product v0.4.2 while retaining reserved failed/prerelease tags for collision checks.'

        # With published v0.4.2 and reserved v1.0.0: pre-1.0 breaking passes, targetVersion=2.0.0 fails, and targetVersion=1.0.0 fails on reserved collision!
        $pre1WithReservedV1 = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $breaking0xHead `
            -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
        Assert ($pre1WithReservedV1.prChecked -and ($pre1WithReservedV1.changedContracts -join ',') -ceq 'update.trust') `
            'Published v0.4.2 with reserved failed tag v1.0.0 must still accept valid pre-1.0 breaking intents.'
        Rejects {
            Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $post1V2OkHead `
                -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
        } 'Published v0.4.2 with reserved v1.0.0 tag must reject targetVersion 2.0.0 (matching production planning against 0.4.2).'
        Rejects {
            Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $combinedHead `
                -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
        } 'Published v0.4.2 with reserved v1.0.0 tag must reject targetVersion 1.0.0 due to tag collision.'

        # Invalid provenance, metadata-only releases, or tag-SHA mismatch must fail closed in Get-PublishedReleaseBaseline.
        $savedReleases = $publishedReleasesState.releases
        $savedProv402 = $publishedReleasesState.provenanceByAssetId['402']
        try {
            $publishedReleasesState.releases = @(@{ id = 11; tag_name = 'metadata-v0.4.2-999-1'; draft = $false; prerelease = $false; published_at = '2026-12-09T00:00:00Z'; assets = @() })
            Rejects { Get-PublishedReleaseBaseline -Root $prFixture -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi } 'Metadata-only published releases with no product release must fail closed.'
            $publishedReleasesState.releases = $savedReleases
            $badProv = [ordered]@{
                schemaVersion = 1; kind = 'product-release'; version = '0.4.2'; tag = 'v0.4.2'
                sourceSha = ('f' * 40); ciRunId = 100; verificationRunId = 200
            }
            $publishedReleasesState.provenanceByAssetId['402'] = $badProv
            Rejects { Get-PublishedReleaseBaseline -Root $prFixture -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi } 'Published tag/sourceSha provenance mismatch must fail closed.'
            $publishedReleasesState.provenanceByAssetId['402'] = $savedProv402
            $publishedReleasesState.releases = @()
            $emptyBaseline = Get-PublishedReleaseBaseline -Root $prFixture -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
            Assert ($emptyBaseline.publishedVersion -ceq '' -and ('1.0.0' -cin $emptyBaseline.reservedVersions)) 'Zero published releases must return empty publishedVersion while preserving reserved tags.'
        } finally {
            $publishedReleasesState.releases = $savedReleases
            $publishedReleasesState.provenanceByAssetId['402'] = $savedProv402
        }

        # Post-1.0 published baseline (1.2.3) enforces targetVersion=2.0.0 on breaking/major and rejects tag collisions.
        git -C $prFixture tag v1.2.3 $baseWithManifest
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $post1BreakNoTargetHead -LastPublishedVersion '1.2.3' } 'Post-1.0 breaking intent omitting targetVersion must fail closed against published >= 1.0.0 baseline.'
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $post1WrongMajorHead -LastPublishedVersion '1.2.3' } 'Major intent with mismatched targetVersion against published baseline must fail closed.'
        $post1Ok = Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $post1V2OkHead -LastPublishedVersion '1.2.3'
        Assert ($post1Ok.prChecked -and @($post1Ok.addedIntents).Count -eq 1) 'Post-1.0 breaking intent with matching targetVersion 2.0.0 must pass.'

        git -C $prFixture tag v2.0.0 $baseWithManifest
        Rejects { Assert-ReleasePrGuardrail -Root $prFixture -BaseRevision $baseWithManifest -HeadRevision $post1V2OkHead -LastPublishedVersion '1.2.3' } 'Colliding targetVersion against an existing local v2.0.0 tag must fail closed in PR guardrail.'

        # Case M: -FromCiEnvironment fails closed on pull_request with missing PR_BASE_SHA and runs working-tree PR diff + published baseline checks when set.
        $savedGhEvent = $env:GITHUB_EVENT_NAME
        $savedPrBase = $env:PR_BASE_SHA
        try {
            $env:GITHUB_EVENT_NAME = 'pull_request'
            $env:PR_BASE_SHA = ''
            Rejects { Assert-ReleasePrGuardrail -Root $prFixture -FromCiEnvironment } 'pull_request CI without PR_BASE_SHA must fail closed.'
            $env:PR_BASE_SHA = $baseWithManifest
            $envOk = Assert-ReleasePrGuardrail -Root $prFixture -FromCiEnvironment
            Assert ($envOk.prChecked) 'pull_request CI with PR_BASE_SHA must execute PR diff checks.'
            git -C $prFixture checkout --quiet $breaking0xHead
            $envBreakOk = Assert-ReleasePrGuardrail -Root $prFixture -FromCiEnvironment -Repository 'geevensingh/org-explorer' -ReadApi $mockReleaseReadApi
            Assert ($envBreakOk.prChecked -and @($envBreakOk.addedIntents).Count -eq 1) 'pull_request CI with added pre-1.0 breaking intent must validate against published baseline v0.4.2 even when local v1.0.0/v1.2.3/v2.0.0 tags exist.'
            git -C $prFixture checkout --quiet $unaccountedHead
            Rejects { Assert-ReleasePrGuardrail -Root $prFixture -FromCiEnvironment } 'pull_request CI with PR_BASE_SHA must fail closed on unaccounted contract diff.'
        } finally {
            $env:GITHUB_EVENT_NAME = $savedGhEvent
            $env:PR_BASE_SHA = $savedPrBase
        }

        # Get-ReleasePlan Compatibility contract integration: candidate source verification, diff, coverage, changedContracts, unknown IDs, removed IDs, no-baseline rehearsal, rollout transition.
        $lastPreManifest = @{ sourceSha = $preManifestBase; version = '0.1.9'; tag = 'v0.1.9' }
        $planRollout = Get-ReleasePlan -Root $prFixture -Candidate $baseWithManifest -LastRelease $lastPreManifest
        Assert ($planRollout.publish -and $planRollout.version -ceq '0.2.0' -and
            $planRollout.versionDecision.bump -ceq 'minor' -and
            @($planRollout.versionDecision.changedContracts).Count -eq 0) 'Get-ReleasePlan must safely transition from a pre-manifest published baseline.'

        $lastWithManifest = @{ sourceSha = $baseWithManifest; version = '0.1.19'; tag = 'v0.1.19' }
        $planNonContract = Get-ReleasePlan -Root $prFixture -Candidate $nonContractHead -LastRelease $lastWithManifest
        Assert ($planNonContract.publish -and $planNonContract.version -ceq '0.1.20' -and
            $planNonContract.versionDecision.bump -ceq 'patch' -and
            @($planNonContract.versionDecision.changedContracts).Count -eq 0) 'Routine non-contract edits must plan cleanly as patch with zero changedContracts.'

        # Candidate source-vs-manifest verification in Get-ReleasePlan (both baseline and no-baseline branches, plus pre-manifest baseline).
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $driftedUpdateProtocolHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must reject candidate whose update-protocol constants drifted from its unchanged manifest.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $driftedUpdateProtocolHead -LastRelease $lastPreManifest } 'Get-ReleasePlan rollout transition from pre-manifest baseline must still verify candidate source against candidate manifest.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $driftedUpdateProtocolHead } 'No-baseline Get-ReleasePlan must reject candidate whose update-protocol constants drifted from its unchanged manifest.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $compatDriftedManifestHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must reject manifest-only contract change disagreeing with candidate source.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $compatDriftedManifestHead } 'No-baseline Get-ReleasePlan must reject manifest-only contract change disagreeing with candidate source.'

        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $unaccountedHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must fail closed on unaccounted Compatibility contract diff.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $minorWrongHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must reject a minor intent trying to cover a Compatibility contract diff.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $partialHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must fail closed on partial Compatibility contract coverage.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $unknownContractHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must reject an unrecognized contract ID in an added intent.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $unknownContractHead -LastRelease $lastPreManifest } 'Get-ReleasePlan rollout transition must still validate candidate intents against candidate manifest contract IDs.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $unknownContractHead } 'Initial/no-baseline Get-ReleasePlan must reject an unrecognized contract ID in checked-in intents.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $deletedManifestHead -LastRelease $lastWithManifest } 'Get-ReleasePlan must fail closed when eng/compatibility-contracts.json is removed.'

        $lastWithRetired = @{ sourceSha = $baseWithRetiredCandidate; version = '0.1.19'; tag = 'v0.1.19' }
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $removedUncoveredHead -LastRelease $lastWithRetired } 'Get-ReleasePlan must fail closed when a Compatibility contract ID is removed without an added covering intent.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $removedUnknownIdHead -LastRelease $lastWithRetired } 'Get-ReleasePlan must reject genuinely unknown contract IDs even when removing a contract.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $removedUnknownIdHead } 'No-baseline Get-ReleasePlan must reject genuinely unknown contract IDs alongside a valid retired contract ID.'
        $planRemovedCovered = Get-ReleasePlan -Root $prFixture -Candidate $removedCoveredHead -LastRelease $lastWithRetired
        Assert ($planRemovedCovered.publish -and $planRemovedCovered.version -ceq '0.2.0' -and
            $planRemovedCovered.versionDecision.bump -ceq 'minor' -and
            ($planRemovedCovered.versionDecision.changedContracts -join ',') -ceq 'legacy.retired' -and
            @($planRemovedCovered.versionDecision.intents).Count -eq 1) 'Get-ReleasePlan must accept removing a contract ID with a breaking intent naming it and record it in versionDecision.changedContracts.'
        $planRemovedNoBaseline = Get-ReleasePlan -Root $prFixture -Candidate $removedCoveredHead
        Assert ($planRemovedNoBaseline.publish -and $planRemovedNoBaseline.version -ceq '0.1.0' -and
            $planRemovedNoBaseline.versionDecision.bump -ceq 'initial') 'No-baseline Get-ReleasePlan must accept a contract-retirement commit whose intent names the ID retired in that commit.'

        $lastAfterRemoval = @{ sourceSha = $removedCoveredHead; version = '0.2.0'; tag = 'v0.2.0' }
        $planAfterRemoval = Get-ReleasePlan -Root $prFixture -Candidate $afterRemovedHead -LastRelease $lastAfterRemoval
        Assert ($planAfterRemoval.publish -and $planAfterRemoval.version -ceq '0.3.0' -and
            $planAfterRemoval.versionDecision.bump -ceq 'minor' -and
            @($planAfterRemoval.versionDecision.changedContracts).Count -eq 0 -and
            @($planAfterRemoval.versionDecision.intents).Count -eq 1) 'Subsequent Get-ReleasePlan after contract removal with unpruned historical intent must pass cleanly.'
        $planAfterRemovalRehearsal = Get-ReleasePlan -Root $prFixture -Candidate $afterRemovedHead
        Assert ($planAfterRemovalRehearsal.publish -and $planAfterRemovalRehearsal.version -ceq '0.1.0' -and
            $planAfterRemovalRehearsal.versionDecision.bump -ceq 'initial') 'No-baseline Get-ReleasePlan rehearsal (Test-ReleaseCandidate.ps1) after contract retirement with retained historical intent must pass cleanly.'
        $planAfterMergedRemovalRehearsal = Get-ReleasePlan -Root $prFixture -Candidate $afterMergedRemovedHead
        Assert ($planAfterMergedRemovalRehearsal.publish -and $planAfterMergedRemovalRehearsal.version -ceq '0.1.0' -and
            $planAfterMergedRemovalRehearsal.versionDecision.bump -ceq 'initial') 'No-baseline Get-ReleasePlan rehearsal after merge-committed two-commit contract retirement must pass cleanly.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $afterRemovedReuseRetiredHead -LastRelease $lastAfterRemoval } 'Subsequent Get-ReleasePlan must reject a newly added intent referencing an already-retired contract ID.'
        Rejects { Get-ReleasePlan -Root $prFixture -Candidate $afterRemovedReuseRetiredHead } 'No-baseline Get-ReleasePlan must reject a newly added intent referencing an already-retired contract ID.'

        $planCompatWithProduct = Get-ReleasePlan -Root $prFixture -Candidate $compatOkHead -LastRelease $lastWithManifest
        Assert ($planCompatWithProduct.publish -and $planCompatWithProduct.version -ceq '0.1.20' -and
            $planCompatWithProduct.versionDecision.bump -ceq 'patch' -and
            ($planCompatWithProduct.versionDecision.changedContracts -join ',') -ceq 'update.trust' -and
            @($planCompatWithProduct.versionDecision.intents).Count -eq 1 -and
            $planCompatWithProduct.versionDecision.intents[0].kind -ceq 'compatible-contract') 'Get-ReleasePlan with compatible-contract + product change must publish patch and populate changedContracts.'

        $planCombinedMajor = Get-ReleasePlan -Root $prFixture -Candidate $combinedHead -LastRelease $lastWithManifest
        Assert ($planCombinedMajor.publish -and $planCombinedMajor.version -ceq '1.0.0' -and
            $planCombinedMajor.versionDecision.bump -ceq 'major' -and
            ($planCombinedMajor.versionDecision.changedContracts -join ',') -ceq 'packaging.identity,update.trust') 'Get-ReleasePlan with breaking + major covering changed contracts must publish 1.0.0 and populate changedContracts.'

        $planCompatNoop = Get-ReleasePlan -Root $prFixture -Candidate $compatNoopHead -LastRelease $lastWithManifest
        Assert (!$planCompatNoop.publish -and
            @($planCompatNoop.versionDecision.changedContracts).Count -eq 0 -and
            @($planCompatNoop.versionDecision.intents).Count -eq 1 -and
            $planCompatNoop.versionDecision.intents[0].kind -ceq 'compatible-contract') 'compatible-contract intent without shipped product edits must not trigger publication while retaining the intent record.'

        # Pipe-deadlock regression: reading >50 large blobs with long paths exceeding Windows stdin/stdout pipe buffers must never hang.
        $pipeFiles = @{}
        $pipePaths = [Collections.Generic.List[string]]::new()
        $padBlock = 'x' * 20480
        for ($i = 1; $i -le 65; $i++) {
            $longSlug = ('long-intent-pipe-buffer-regression-segment-' + ('a' * 95) + "-$i")
            $rel = "eng/release-intents/2026-12-10-$longSlug.json"
            $pipePaths.Add($rel)
            $pipeFiles[$rel] = "{`"schemaVersion`":1,`"kind`":`"minor`",`"summary`":`"Pipe test $i`",`"rationale`":`"$padBlock-$i`"}"
        }
        $pipeCommits = Invoke-FixtureFastImport -Root $prFixture -Commits @(
            @{ name = 'pipePressure'; message = 'Add 65 large blobs with long paths'; files = $pipeFiles }
        )
        $pipeSha = $pipeCommits.pipePressure
        $pipeSpecs = [string[]]@($pipePaths | ForEach-Object { "${pipeSha}:$_" })
        Assert (([Text.Encoding]::UTF8.GetByteCount(($pipeSpecs -join "`n") + "`n")) -gt 12000) 'Pipe-pressure test specs must exceed standard Windows anonymous pipe buffer capacity.'
        $pipeRead = @(Read-ReleaseGitBatch -Root $prFixture -Specs $pipeSpecs -MaxBytes 65536)
        Assert ($pipeRead.Count -eq 65 -and !$pipeRead[0].missing -and !$pipeRead[64].missing -and
            $pipeRead[0].text.Contains("$padBlock-1") -and $pipeRead[64].text.Contains("$padBlock-65")) `
            'Read-ReleaseGitBatch must read >50 large blobs with long paths without pipe deadlocks.'

        # Batch-reader abort cleanup regression: Close-ReleaseGitBatchReader -Abort must close stdin/stdout
        # and wait for wrapper->child exit + stderr EOF so deleting $Root never races a terminating child git.exe.
        $abortWrapDir = Join-Path $root ".test-workspaces\release-abort-wrap-$([guid]::NewGuid().ToString('N').Substring(0,8))"
        $abortGitDir = Join-Path $root ".test-workspaces\release-abort-git-$([guid]::NewGuid().ToString('N').Substring(0,8))"
        $abortHungDir = Join-Path $root ".test-workspaces\release-abort-hung-$([guid]::NewGuid().ToString('N').Substring(0,8))"
        $pwshExe = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
        $wrapReader = $null
        $gitReader = $null
        $hungReader = $null
        try {
            New-Item -Path $abortWrapDir -ItemType Directory -Force | Out-Null
            $gracefulMarker = Join-Path $abortWrapDir 'child-eof.marker'
            $childScriptPath = Join-Path $prFixture 'abort-wrap-child.ps1'
            $parentScriptPath = Join-Path $prFixture 'abort-wrap-parent.ps1'
            @'
param([string]$Marker)
[Console]::Out.WriteLine('child-ready')
[Console]::Out.Flush()
$null = [Console]::In.ReadToEnd()
if ($Marker) { [IO.File]::WriteAllText($Marker, 'eof') }
'@ | Set-Content -LiteralPath $childScriptPath -Encoding utf8NoBOM
            @'
param([string]$PwshExe, [string]$ChildDir, [string]$ChildScriptPath, [string]$Marker)
$psi = [Diagnostics.ProcessStartInfo]::new($PwshExe)
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.WorkingDirectory = $ChildDir
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
foreach ($a in @('-NoProfile', '-File', $ChildScriptPath, $Marker)) { $psi.ArgumentList.Add($a) }
$child = [Diagnostics.Process]::Start($psi)
try {
    $childReady = $child.StandardOutput.ReadLine()
    if ($childReady -cne 'child-ready') { throw "Unexpected child readiness line: $childReady" }
    [Console]::Out.WriteLine('ready')
    [Console]::Out.Flush()
    $null = [Console]::In.ReadToEnd()
    try { $child.StandardInput.Close() } catch {}
    $child.WaitForExit()
} finally {
    if (!$child.HasExited) { try { $child.Kill($true); $child.WaitForExit(5000) } catch {} }
    $child.Dispose()
}
'@ | Set-Content -LiteralPath $parentScriptPath -Encoding utf8NoBOM
            $startWrapperReader = {
                param([string]$ChildDir, [string]$ChildScript, [string]$Marker, [string]$ReadyMessage)
                $psi = [Diagnostics.ProcessStartInfo]::new($pwshExe)
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                $psi.RedirectStandardInput = $true
                $psi.RedirectStandardOutput = $true
                $psi.RedirectStandardError = $true
                $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
                foreach ($a in @('-NoProfile', '-File', $parentScriptPath, $pwshExe, $ChildDir, $ChildScript, $Marker)) {
                    $psi.ArgumentList.Add($a)
                }
                $proc = [Diagnostics.Process]::Start($psi)
                $reader = @{
                    process    = $proc
                    stdin      = $proc.StandardInput.BaseStream
                    stdout     = $proc.StandardOutput.BaseStream
                    errors     = $proc.StandardError.ReadToEndAsync()
                    utf8Strict = [Text.UTF8Encoding]::new($false, $true)
                    closed     = $false
                }
                $readyLine = $proc.StandardOutput.ReadLine()
                Assert ($readyLine -ceq 'ready') $ReadyMessage
                return $reader
            }
            $wrapReader = & $startWrapperReader $abortWrapDir $childScriptPath $gracefulMarker `
                'Wrapper regression fixture must signal readiness once child holds WorkingDirectory.'
            Close-ReleaseGitBatchReader -Reader $wrapReader -Abort
            Assert $wrapReader.errors.IsCompleted 'Close-ReleaseGitBatchReader -Abort must drain stderr EOF before returning.'
            Assert (Test-Path -LiteralPath $gracefulMarker) 'Close-ReleaseGitBatchReader -Abort must close stdin so a wrapper waits for its child to exit cleanly before returning.'
            Remove-Item -LiteralPath $abortWrapDir -Recurse -Force
            Assert (!(Test-Path -LiteralPath $abortWrapDir)) 'Directory held by wrapper child must be removable immediately after Close-ReleaseGitBatchReader -Abort.'

            # Mid-blob oversized abort against real git cat-file --batch (>128 KB exceeds Windows 64 KB pipe buffer).
            New-Item -Path $abortGitDir -ItemType Directory -Force | Out-Null
            $null = git -C $abortGitDir init --quiet -b main
            $oversizeCommits = Invoke-FixtureFastImport -Root $abortGitDir -Commits @(
                @{ name = 'oversize'; message = 'Add oversized blob'; files = @{ 'large.txt' = ('B' * 163840) } }
            )
            $gitReader = Open-ReleaseGitBatchReader -Root $abortGitDir
            Rejects {
                Read-ReleaseGitBatchObjects -Reader $gitReader -Specs @("$($oversizeCommits.oversize):large.txt") -MaxBytes 64
            } 'Read-ReleaseGitBatchObjects must reject oversized blob mid-stream.'
            $abortSw = [Diagnostics.Stopwatch]::StartNew()
            Close-ReleaseGitBatchReader -Reader $gitReader -Abort
            $abortSw.Stop()
            Assert ($gitReader.errors.IsCompleted -and $abortSw.Elapsed.TotalMilliseconds -lt 4000) `
                "Close-ReleaseGitBatchReader -Abort must unblock a mid-blob writer promptly and drain stderr EOF (elapsed=$($abortSw.Elapsed.TotalMilliseconds.ToString('F0'))ms)."
            Remove-Item -LiteralPath $abortGitDir -Recurse -Force
            Assert (!(Test-Path -LiteralPath $abortGitDir)) 'Real Git repo must be removable immediately after mid-blob Close-ReleaseGitBatchReader -Abort.'

            # Forced-kill fallback: a hung wrapper->child ignoring EOF must have its descendant awaited before return.
            New-Item -Path $abortHungDir -ItemType Directory -Force | Out-Null
            $hungChildScriptPath = Join-Path $prFixture 'abort-hung-child.ps1'
            @'
param([string]$Marker)
[Console]::Out.WriteLine('child-ready')
[Console]::Out.Flush()
Start-Sleep -Seconds 30
'@ | Set-Content -LiteralPath $hungChildScriptPath -Encoding utf8NoBOM
            $hungReader = & $startWrapperReader $abortHungDir $hungChildScriptPath '' `
                'Hung wrapper regression fixture must signal readiness once child holds WorkingDirectory.'
            Close-ReleaseGitBatchReader -Reader $hungReader -Abort -GracefulWaitMilliseconds 200
            Assert $hungReader.errors.IsCompleted 'Forced-kill fallback must drain stderr EOF before returning.'
            Remove-Item -LiteralPath $abortHungDir -Recurse -Force
            Assert (!(Test-Path -LiteralPath $abortHungDir)) 'Directory held by hung wrapper child must be removable immediately after forced-kill fallback.'
        } finally {
            if ($null -ne $wrapReader -and !$wrapReader.closed) { Close-ReleaseGitBatchReader -Reader $wrapReader -Abort }
            if ($null -ne $gitReader -and !$gitReader.closed) { Close-ReleaseGitBatchReader -Reader $gitReader -Abort }
            if ($null -ne $hungReader -and !$hungReader.closed) { Close-ReleaseGitBatchReader -Reader $hungReader -Abort -GracefulWaitMilliseconds 200 }
            if (Test-Path -LiteralPath $abortWrapDir) { Remove-Item -LiteralPath $abortWrapDir -Recurse -Force }
            if (Test-Path -LiteralPath $abortGitDir) { Remove-Item -LiteralPath $abortGitDir -Recurse -Force }
            if (Test-Path -LiteralPath $abortHungDir) { Remove-Item -LiteralPath $abortHungDir -Recurse -Force }
        }
    } finally {
        $bridgeKey.Dispose()
        if (Test-Path $prFixture) { Remove-Item $prFixture -Recurse -Force }
    }
}

try {
    $slotBodies = @($slotCoreAndVersioning, $slotCompatibilityAndPr)
    $workers = [Math]::Min(2, [Environment]::ProcessorCount)
    if ($workers -le 1) {
        foreach ($body in $slotBodies) { & $body $root }
    } else {
        $helperDefs = @(
            'function Assert { ' + (Get-Command Assert).ScriptBlock + ' }'
            'function Rejects { ' + (Get-Command Rejects).ScriptBlock + ' }'
            'function Invoke-FixtureFastImport { ' + (Get-Command Invoke-FixtureFastImport).ScriptBlock + ' }'
        ) -join "`n"
        $scriptTemplate = @"
param([string]`$rootArg, [string]`$bodyText)
`$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "`$rootArg\eng\Release.ps1"
`$script:checks = 0
$helperDefs
& ([scriptblock]::Create(`$bodyText)) `$rootArg
return `$script:checks
"@
        $pool = [RunspaceFactory]::CreateRunspacePool(1, $workers)
        $pool.Open()
        $jobs = [Collections.Generic.List[object]]::new()
        try {
            foreach ($body in $slotBodies) {
                $ps = [PowerShell]::Create()
                $ps.RunspacePool = $pool
                $null = $ps.AddScript($scriptTemplate).AddArgument($root).AddArgument($body.ToString())
                $jobs.Add(@{ ps = $ps; ar = $ps.BeginInvoke() })
            }
            foreach ($job in $jobs) {
                try {
                    $out = $job.ps.EndInvoke($job.ar)
                    if ($job.ps.InvocationStateInfo.State -eq [Management.Automation.PSInvocationState]::Failed) {
                        throw $job.ps.InvocationStateInfo.Reason
                    }
                    if ($job.ps.Streams.Error.Count -gt 0) {
                        throw $job.ps.Streams.Error[0].Exception
                    }
                    foreach ($count in @($out)) {
                        if ($count -is [int]) { $script:checks += $count }
                    }
                } finally { $job.ps.Dispose() }
            }
        } finally {
            $pool.Close()
            $pool.Dispose()
        }
    }
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    $env:GIT_CONFIG_NOSYSTEM = $previousGitNoSystem
    $env:GIT_CONFIG_GLOBAL = $previousGitGlobal
    if (Test-Path $gitTemplate) { Remove-Item $gitTemplate -Recurse -Force }
}
Write-Host "PASS: $checks release checks."
