$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path $PSScriptRoot -Parent
$verifier = Join-Path $root 'eng\Verify-DocumentationHandoff.ps1'
$fixture = Join-Path $root ('.ci-results\documentation handoff-' + [guid]::NewGuid().ToString('N'))
$dagBare = Join-Path $fixture 'remote-dag.git'
$remoteV1 = Join-Path $fixture 'remote-v1.git'
$remoteV2 = Join-Path $fixture 'remote-v2.git'
$remoteRewound = Join-Path $fixture 'remote-rewound.git'
$remoteMerged = Join-Path $fixture 'remote-merged.git'
$readerTemplate = Join-Path $fixture 'reader-template'
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
$utf8NoBom = [Text.UTF8Encoding]::new($false)

function Invoke-FixtureGit([string]$Repository, [string[]]$Arguments) {
    $output = & $git -C $Repository @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($output -join "`n")" }
    return $output
}
function New-BareRemoteFromDag([string]$Destination, [hashtable]$BranchHeads, [hashtable]$Tags = @{}) {
    Copy-Item -LiteralPath $dagBare -Destination $Destination -Recurse
    Remove-Item -LiteralPath (Join-Path $Destination 'refs\dag') -Recurse -Force
    foreach ($branch in $BranchHeads.Keys) {
        $refPath = Join-Path $Destination ("refs\heads\" + $branch.Replace('/', '\'))
        $refParent = Split-Path $refPath -Parent
        if (!(Test-Path -LiteralPath $refParent)) { $null = New-Item -ItemType Directory -Path $refParent -Force }
        [IO.File]::WriteAllText($refPath, "$($BranchHeads[$branch])`n", $utf8NoBom)
    }
    foreach ($tag in $Tags.Keys) {
        $tagPath = Join-Path $Destination ("refs\tags\" + $tag.Replace('/', '\'))
        $tagParent = Split-Path $tagPath -Parent
        if (!(Test-Path -LiteralPath $tagParent)) { $null = New-Item -ItemType Directory -Path $tagParent -Force }
        [IO.File]::WriteAllText($tagPath, "$($Tags[$tag])`n", $utf8NoBom)
    }
    [IO.File]::WriteAllText((Join-Path $Destination 'HEAD'), "ref: refs/heads/main`n", $utf8NoBom)
}

$null = New-Item -ItemType Directory -Path $fixture -Force
try {
    $null = Invoke-FixtureGit $fixture @('init', '--quiet', '--bare', '--initial-branch=main', $dagBare)

    $sb = [Text.StringBuilder]::new()
    $addCommit = {
        param([string]$Ref, [int]$Mark, [int]$ParentMark, [int]$Timestamp, [string]$Message)
        $msgBytes = [Text.Encoding]::UTF8.GetByteCount($Message)
        $null = $sb.Append("commit $Ref`nmark :$Mark`ncommitter Fixture <fixture@example.invalid> $Timestamp +0000`ndata $msgBytes`n$Message`n")
        if ($ParentMark -gt 0) { $null = $sb.Append("from :$ParentMark`n") }
    }
    $addFile = {
        param([string]$Path, [string]$Content)
        $bytes = [Text.Encoding]::UTF8.GetByteCount($Content)
        $null = $sb.Append("M 100644 inline $Path`ndata $bytes`n$Content`n")
    }
    & $addCommit 'refs/dag/base' 1 0 1700000000 'Baseline'
    & $addFile 'README.md' "Baseline`n"
    & $addCommit 'refs/dag/doc' 2 1 1700000001 'Approved documentation'
    & $addFile 'GLOSSARY.md' "Approved vocabulary`n"
    & $addFile 'docs/team design.md' "Approved design`n"
    & $addCommit 'refs/dag/advanced' 3 2 1700000002 'Advance the source branch'
    & $addFile 'implementation.txt' "Implementation after the approved design`n"
    & $addCommit 'refs/dag/mixed' 4 1 1700000003 'Mixed documentation and code'
    & $addFile 'mixed.md' "Design`n"
    & $addFile 'mixed.cs' "Code`n"
    & $addCommit 'refs/dag/mixed-submodule' 5 1 1700000004 'Documentation and a submodule gitlink'
    & $addFile 'submodule-design.md' "Design`n"
    $null = $sb.Append("M 160000 :1 component`n")
    & $addCommit 'refs/dag/empty' 6 1 1700000005 'Empty documentation'
    $null = $sb.Append("done`n")

    $fiStart = [Diagnostics.ProcessStartInfo]::new($git)
    $fiStart.UseShellExecute = $false
    $fiStart.CreateNoWindow = $true
    $fiStart.RedirectStandardInput = $true
    $fiStart.RedirectStandardError = $true
    foreach ($arg in @("--git-dir=$dagBare", 'fast-import', '--quiet', '--done')) { $fiStart.ArgumentList.Add($arg) }
    $fiProc = [Diagnostics.Process]::Start($fiStart)
    try {
        $fiErr = $fiProc.StandardError.ReadToEndAsync()
        $fiBytes = $utf8NoBom.GetBytes($sb.ToString())
        $fiProc.StandardInput.BaseStream.Write($fiBytes, 0, $fiBytes.Length)
        $fiProc.StandardInput.Close()
        $fiProc.WaitForExit()
        $errText = $fiErr.GetAwaiter().GetResult()
        if ($fiProc.ExitCode -ne 0) { throw "Fixture fast-import failed: $errText" }
    } finally { $fiProc.Dispose() }

    $shas = @(& $git "--git-dir=$dagBare" rev-parse `
        refs/dag/base refs/dag/doc refs/dag/advanced refs/dag/mixed refs/dag/mixed-submodule refs/dag/empty)
    if ($LASTEXITCODE -ne 0 -or $shas.Count -ne 6) { throw 'Fixture revisions could not be resolved.' }
    $base = $shas[0].Trim()
    $doc = $shas[1].Trim()
    $advanced = $shas[2].Trim()
    $mixed = $shas[3].Trim()
    $submoduleCommit = $shas[4].Trim()
    $empty = $shas[5].Trim()

    # Create remote-v1 without remote-only tag first so the reader clone starts without remote-only,
    # matching the original sequence where remote-only is pushed after clone.
    New-BareRemoteFromDag $remoteV1 @{ 'main' = $base; 'planning' = $doc; 'mixed' = $mixed; 'mixed-submodule' = $submoduleCommit; 'empty' = $empty }
    $null = Invoke-FixtureGit $fixture @('clone', '--quiet', '--no-local', $remoteV1, $readerTemplate)
    [IO.File]::WriteAllText((Join-Path $remoteV1 'refs\tags\remote-only'), "$base`n", $utf8NoBom)
    New-BareRemoteFromDag $remoteV2 @{ 'main' = $base; 'planning' = $advanced; 'mixed' = $mixed; 'mixed-submodule' = $submoduleCommit; 'empty' = $empty } @{ 'remote-only' = $base }
    New-BareRemoteFromDag $remoteRewound @{ 'main' = $base; 'planning' = $base } @{ 'remote-only' = $base }
    New-BareRemoteFromDag $remoteMerged @{ 'main' = $doc; 'planning' = $advanced } @{ 'remote-only' = $base }

    [IO.File]::WriteAllText((Join-Path $readerTemplate '.git\refs\tags\local-only'), "$base`n", $utf8NoBom)
    $configPath = Join-Path $readerTemplate '.git\config'
    $pruneConfig = "`n[fetch]`n`tprune = true`n`tpruneTags = true`n[remote `"origin`"]`n`tprune = true`n`tpruneTags = true`n"
    [IO.File]::AppendAllText($configPath, $pruneConfig, $utf8NoBom)
    'Unsaved local draft' | Set-Content -LiteralPath (Join-Path $readerTemplate 'README.md')
    'Untracked local writing' | Set-Content -LiteralPath (Join-Path $readerTemplate 'draft.txt')

    $beforeStatus = @(Invoke-FixtureGit $readerTemplate @('status', '--porcelain=v1')) -join "`n"
    $beforeHead = (Invoke-FixtureGit $readerTemplate @('rev-parse', 'HEAD')).Trim()
    $beforeRefs = @(Invoke-FixtureGit $readerTemplate @('for-each-ref', '--format=%(refname) %(objectname)')) -join "`n"

    $shared = @{
        verifier = $verifier; git = $git; fixture = $fixture
        readerTemplate = $readerTemplate
        remoteV1 = $remoteV1; remoteV2 = $remoteV2; remoteRewound = $remoteRewound; remoteMerged = $remoteMerged
        base = $base; doc = $doc; advanced = $advanced
        mixed = $mixed; submoduleCommit = $submoduleCommit; empty = $empty
        beforeStatus = $beforeStatus; beforeHead = $beforeHead; beforeRefs = $beforeRefs
    }

    $preludeCode = @'
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$checks = 0
function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
    $script:checks++
}
function Invoke-FixtureGit([string]$Repository, [string[]]$Arguments) {
    $output = & $ctx.git -C $Repository @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($output -join "`n")" }
    return $output
}
function Copy-Reader([string]$Tag) {
    $dest = Join-Path $ctx.fixture ("reader-$Tag-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    Copy-Item -LiteralPath $ctx.readerTemplate -Destination $dest -Recurse
    return $dest
}
function Verify-Handoff([hashtable]$BaseHandoff, [hashtable]$Overrides = @{}) {
    $parameters = $BaseHandoff.Clone()
    foreach ($key in $Overrides.Keys) { $parameters[$key] = $Overrides[$key] }
    & $ctx.verifier @parameters
}
function Rejects([scriptblock]$Action, [string]$Expected) {
    $message = ''
    try { $null = & $Action } catch { $message = $_.Exception.Message }
    Assert (!$message.Contains('fixture-authorization-value')) 'Verification must not expose configured Authorization values.'
    Assert ($message.Contains($Expected)) "Expected rejection containing '$Expected', got '$message'."
}
'@

    $taskBodies = @(
        # Batch 1: local opt-in, initial verify, ref preservation, file URL, advanced branch (10 checks)
        @'
$reader = Copy-Reader 'b1'
$handoff = @{
    RepositoryPath = $reader; SourceBranch = 'planning'; DefaultBranch = 'main'
    BaseCommit = $ctx.base; DocumentationCommit = $ctx.doc
    MarkdownFiles = @('GLOSSARY.md', 'docs/team design.md')
    AllowLocalFixture = $true
}
Rejects { Verify-Handoff $handoff @{ AllowLocalFixture = $false } } 'Unsupported remote'
$initial = Verify-Handoff $handoff
Assert ($initial.SourceTip -ceq $ctx.doc -and $initial.DocumentationCommit -ceq $ctx.doc) 'A source tip equal to the documentation commit must verify.'
Assert ($initial.BaseCommit -ceq $ctx.base -and $initial.MarkdownFiles.Count -eq 2) 'The verified result must preserve the immutable base and exact Markdown paths.'
Assert ((@(Invoke-FixtureGit $reader @('for-each-ref', '--format=%(refname) %(objectname)')) -join "`n") -ceq $ctx.beforeRefs) 'Verification must preserve local-only tags and avoid fetching remote tags even when global and remote pruning are configured.'

$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', ([Uri]::new($ctx.remoteV1).AbsoluteUri))
Rejects { Verify-Handoff $handoff @{ AllowLocalFixture = $false } } 'Unsupported remote'
Assert ((Verify-Handoff $handoff).DocumentationCommit -ceq $ctx.doc) 'A file URL fixture must verify only with explicit local opt-in.'

$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteV2)
$result = Verify-Handoff $handoff @{ MarkdownFiles = @('docs/team design.md', 'GLOSSARY.md') }
Assert ($result.SourceTip -ceq $ctx.advanced -and $result.DocumentationCommit -ceq $ctx.doc) 'A freshly fetched advanced branch must retain the approved documentation SHA rather than reject or replace it.'
Assert (((Invoke-FixtureGit $reader @('rev-parse', 'origin/planning')).Trim()) -ceq $ctx.doc) 'Verification must use fresh remote refs without rewriting existing tracking refs.'

if (((@(Invoke-FixtureGit $reader @('status', '--porcelain=v1')) -join "`n") -cne $ctx.beforeStatus) -or
    (Get-Content -LiteralPath (Join-Path $reader 'README.md') -Raw).Trim() -cne 'Unsaved local draft' -or
    ((Invoke-FixtureGit $reader @('rev-parse', 'HEAD')).Trim()) -cne $ctx.beforeHead -or
    (@(Invoke-FixtureGit $reader @('for-each-ref', '--format=%(refname) %(objectname)')) -join "`n") -cne $ctx.beforeRefs) {
    throw 'Successful verification mutated worktree, HEAD, or refs.'
}
return $checks
'@,
        # Batch 2: unsupported remote URLs, first two Authorization extraheader scopes, and mixed/submodule/empty rejections (18 checks)
        @'
$reader = Copy-Reader 'b2'
$handoff = @{
    RepositoryPath = $reader; SourceBranch = 'planning'; DefaultBranch = 'main'
    BaseCommit = $ctx.base; DocumentationCommit = $ctx.doc
    MarkdownFiles = @('GLOSSARY.md', 'docs/team design.md')
    AllowLocalFixture = $true
}
$httpsUrl = 'https://github.com/geevensingh/org-explorer.git'
$null = Invoke-FixtureGit $reader @('config', '--local', 'protocol.allow', 'never')
foreach ($url in @(
    'git@github.com:geevensingh/org-explorer.git',
    'ssh://git@github.com/geevensingh/org-explorer.git',
    'http://github.com/geevensingh/org-explorer.git'
)) {
    $null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $url)
    Rejects { Verify-Handoff $handoff } 'Unsupported remote'
}
$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $httpsUrl)
foreach ($key in @('http.extraheader', 'http.https://github.com/.extraheader')) {
    $null = Invoke-FixtureGit $reader @('config', '--local', '--add', $key, 'aUtHoRiZaTiOn: Basic fixture-authorization-value')
    $null = Invoke-FixtureGit $reader @('config', '--local', '--add', $key, 'X-Fixture: safe')
    Rejects { Verify-Handoff $handoff } 'Configured HTTP Authorization extraheaders'
    $null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', $key)
}
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', 'protocol.allow')
$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteV2)
Rejects { Verify-Handoff $handoff @{ SourceBranch = 'mixed'; DocumentationCommit = $ctx.mixed; MarkdownFiles = @('mixed.md') } } 'only Markdown'
$null = Invoke-FixtureGit $reader @('config', '--local', 'diff.ignoreSubmodules', 'all')
try {
    Rejects { Verify-Handoff $handoff @{ SourceBranch = 'mixed-submodule'; DocumentationCommit = $ctx.submoduleCommit; MarkdownFiles = @('submodule-design.md') } } 'only Markdown'
} finally {
    $null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', 'diff.ignoreSubmodules')
}
Rejects { Verify-Handoff $handoff @{ SourceBranch = 'empty'; DocumentationCommit = $ctx.empty } } 'non-empty'
return $checks
'@,
        # Batch 3: embedded-credential URLs, remaining extraheader scopes, and parent/path rejections (16 checks)
        @'
$reader = Copy-Reader 'b3'
$handoff = @{
    RepositoryPath = $reader; SourceBranch = 'planning'; DefaultBranch = 'main'
    BaseCommit = $ctx.base; DocumentationCommit = $ctx.doc
    MarkdownFiles = @('GLOSSARY.md', 'docs/team design.md')
    AllowLocalFixture = $true
}
$httpsUrl = 'https://github.com/geevensingh/org-explorer.git'
$null = Invoke-FixtureGit $reader @('config', '--local', 'protocol.allow', 'never')
foreach ($url in @(
    'https://fixture-authorization-value@github.com/geevensingh/org-explorer.git',
    'https://fixture:fixture-authorization-value@github.com/geevensingh/org-explorer.git'
)) {
    $null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $url)
    Rejects { Verify-Handoff $handoff } 'Unsupported remote'
}
$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $httpsUrl)
$key = "http.$httpsUrl.extraheader"
$null = Invoke-FixtureGit $reader @('config', '--local', '--add', $key, 'aUtHoRiZaTiOn: Basic fixture-authorization-value')
$null = Invoke-FixtureGit $reader @('config', '--local', '--add', $key, 'X-Fixture: safe')
Rejects { Verify-Handoff $handoff } 'Configured HTTP Authorization extraheaders'
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', $key)

$null = Invoke-FixtureGit $reader @('config', '--local', 'http.https://github.com/.extraheader', 'Authorization: Basic fixture-authorization-value')
$null = Invoke-FixtureGit $reader @('config', '--local', "http.$httpsUrl.extraheader", 'X-Fixture: safe')
Rejects { Verify-Handoff $handoff } 'Configured HTTP Authorization extraheaders'
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', 'http.https://github.com/.extraheader')
$null = Invoke-FixtureGit $reader @('config', '--local', 'http.https://example.invalid/.extraheader', 'Authorization: Basic fixture-authorization-value')
Rejects { Verify-Handoff $handoff } "transport 'https' not allowed"
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', 'http.https://example.invalid/.extraheader')
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', "http.$httpsUrl.extraheader")
$null = Invoke-FixtureGit $reader @('config', '--local', '--unset-all', 'protocol.allow')

$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteV2)
Rejects { Verify-Handoff $handoff @{ BaseCommit = $ctx.advanced } } 'immediate parent'
Rejects { Verify-Handoff $handoff @{ MarkdownFiles = @('GLOSSARY.md') } } 'exact changed Markdown paths'
Rejects { Verify-Handoff $handoff @{ MarkdownFiles = @('GLOSSARY.md', 'GLOSSARY.md') } } 'Duplicate Markdown path'
return $checks
'@,
        # Batch 4: rewound, missing default, merged, and final preservation assertions (9 checks)
        @'
$reader = Copy-Reader 'b4'
$handoff = @{
    RepositoryPath = $reader; SourceBranch = 'planning'; DefaultBranch = 'main'
    BaseCommit = $ctx.base; DocumentationCommit = $ctx.doc
    MarkdownFiles = @('GLOSSARY.md', 'docs/team design.md')
    AllowLocalFixture = $true
}
$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteRewound)
Rejects { Verify-Handoff $handoff } 'not reachable from the pushed source branch'

$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteV2)
Rejects { Verify-Handoff $handoff @{ DefaultBranch = 'missing' } } 'Git fetch failed'

$null = Invoke-FixtureGit $reader @('remote', 'set-url', 'origin', $ctx.remoteMerged)
Rejects { Verify-Handoff $handoff } 'already reachable from the default branch'

Assert (((@(Invoke-FixtureGit $reader @('status', '--porcelain=v1')) -join "`n") -ceq $ctx.beforeStatus) -and
    (Get-Content -LiteralPath (Join-Path $reader 'README.md') -Raw).Trim() -ceq 'Unsaved local draft') 'Verification must preserve tracked and untracked local writing.'
Assert (((Invoke-FixtureGit $reader @('rev-parse', 'HEAD')).Trim()) -ceq $ctx.beforeHead) 'Verification must not change the checkout.'
Assert ((@(Invoke-FixtureGit $reader @('for-each-ref', '--format=%(refname) %(objectname)')) -join "`n") -ceq $ctx.beforeRefs) 'Successful and rejected verification must clean up temporary refs without changing existing refs.'
return $checks
'@
    )

    # Run batches sequentially so CoreContracts' 4-slot outer runner does not oversubscribe 4-vCPU hosted VMs.
    $maxWorkers = 1
    $pool = [RunspaceFactory]::CreateRunspacePool(1, $maxWorkers)
    $pool.Open()
    $jobs = [Collections.Generic.List[object]]::new()
    try {
        foreach ($body in $taskBodies) {
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            $null = $ps.AddScript("param(`$ctx)`n$preludeCode`n$body").AddArgument($shared)
            $jobs.Add(@{ ps = $ps; ar = $ps.BeginInvoke() })
        }
        $totalChecks = 0
        foreach ($job in $jobs) {
            try {
                $out = $job.ps.EndInvoke($job.ar)
                if ($job.ps.InvocationStateInfo.State -eq [Management.Automation.PSInvocationState]::Failed) {
                    throw $job.ps.InvocationStateInfo.Reason
                }
                if ($job.ps.Streams.Error.Count -gt 0) {
                    throw $job.ps.Streams.Error[0].Exception
                }
                foreach ($item in $out) { $totalChecks += [int]$item }
            } finally { $job.ps.Dispose() }
        }
    } finally {
        $pool.Close()
        $pool.Dispose()
    }
    if ($totalChecks -ne 51) { throw "Expected 51 documentation-handoff checks, got $totalChecks." }
    Write-Host "PASS: $totalChecks documentation-handoff checks using real local Git remotes."
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
