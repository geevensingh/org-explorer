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
$fixture = Join-Path $root ('.test-workspaces\release-' + [guid]::NewGuid().ToString('N'))
New-Item "$fixture\src\OrgExplorer.Desktop" -ItemType Directory -Force | Out-Null
New-Item "$fixture\docs" -ItemType Directory -Force | Out-Null
function Commit-Fixture([string]$Message) {
    git -C $fixture add --all
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m $Message
    if ($LASTEXITCODE -ne 0) { throw 'Fixture commit failed.' }
    return (git -C $fixture rev-parse HEAD).Trim()
}
try {
    git -C $fixture init --quiet
    '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup><ItemGroup><Content Include="..\..\docs\help.md" /></ItemGroup></Project>' |
        Set-Content "$fixture\src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj"
    'shipped' | Set-Content "$fixture\docs\help.md"
    $first = Commit-Fixture 'First product'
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
    'repository only' | Set-Content "$fixture\README.md"
    $docs = Commit-Fixture 'Docs alone'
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
    New-Item "$fixture\tests" -ItemType Directory -Force | Out-Null
    'test only' | Set-Content "$fixture\tests\OnlyTest.Tests.ps1"
    $testsOnly = Commit-Fixture 'Tests alone'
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
    'pending product' | Set-Content "$fixture\src\product.txt"
    $null = Commit-Fixture 'Product whose publication failed'
    'more docs' | Set-Content "$fixture\README.md"
    $candidate = Commit-Fixture 'Docs after failed product publication'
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
    'changed shipped Markdown' | Set-Content "$fixture\docs\help.md"
    $candidate = Commit-Fixture 'In-app help'
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'MSBuild-linked Markdown must publish.'
    $last = @{ sourceSha = $candidate; version = '0.1.2'; tag = 'v0.1.2' }
    Remove-Item "$fixture\docs\help.md"
    '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>' |
        Set-Content "$fixture\src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj"
    $candidate = Commit-Fixture 'Remove shipped resource'
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'Removed shipped inputs still count.'
    '<Project><PropertyGroup><Version>0.1.0</Version><HelpRoot>..\..\docs</HelpRoot></PropertyGroup><ItemGroup><Content Include="$(HelpRoot)\property-help.md" /><None Update="..\..\docs\output-help.md" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>' |
        Set-Content "$fixture\src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj"
    'initial help' | Set-Content "$fixture\docs\property-help.md"
    'initial output help' | Set-Content "$fixture\docs\output-help.md"
    $candidate = Commit-Fixture 'Property-based and output-linked help'
    $last = @{ sourceSha = $candidate; version = '0.1.3'; tag = 'v0.1.3' }
    'changed property help' | Set-Content "$fixture\docs\property-help.md"
    $candidate = Commit-Fixture 'Only property-based shipped Markdown changes'
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'MSBuild property-based shipped resources must not be silently ignored.'
    $last = @{ sourceSha = $candidate; version = '0.1.4'; tag = 'v0.1.4' }
    'changed output help' | Set-Content "$fixture\docs\output-help.md"
    $candidate = Commit-Fixture 'Only output-linked shipped Markdown changes'
    Assert ((Get-ReleasePlan -Root $fixture -Candidate $candidate -LastRelease $last).publish) 'Output-copy items inherited by publish must count as shipped resources.'

    # First-parent mainline ancestry ordering and strict anti-rollback.
    $baselineL = $candidate
    $lastL = @{ sourceSha = $baselineL; version = '0.1.5'; tag = 'v0.1.5' }
    'qualified feature A' | Set-Content "$fixture\src\feature-a.txt"
    $commitA = Commit-Fixture 'Qualified product commit A'
    'pending or failed commit B' | Set-Content "$fixture\README.md"
    $commitB = Commit-Fixture 'Pending or failed descendant B'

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
    $treeB = (git -C $fixture rev-parse "$commitB^{tree}").Trim()
    $sideCommit = (git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $treeB -p $baselineL -m 'Side parent commit').Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Side commit creation failed.' }
    $mergeM = (git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $treeB -p $commitB -p $sideCommit -m 'Merge side branch').Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Merge commit creation failed.' }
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
} finally {
    Remove-Item $fixture -Recurse -Force
}
Write-Host "PASS: $checks release checks."
