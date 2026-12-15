$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptPath = (Resolve-Path "$PSScriptRoot\..\eng\Test-ImplementationBaseline.ps1").Path
$root = Join-Path $PSScriptRoot ("..\.test-workspaces\implementation-baseline-" + [guid]::NewGuid().ToString('N'))
$dagBare = Join-Path $root 'origin-dag.git'
$originV1 = Join-Path $root 'origin-v1.git'
$originV2 = Join-Path $root 'origin-v2.git'
$originV3 = Join-Path $root 'origin-v3.git'
$clientV1 = Join-Path $root 'client-v1'
$clientV2 = Join-Path $root 'client-v2'
$notRepository = Join-Path $root 'not-a-repository'
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
$pwsh = (Get-Process -Id $PID).Path
$utf8NoBom = [Text.UTF8Encoding]::new($false)

function Invoke-FixtureGit([string]$Repository, [string[]]$Arguments) {
    $output = & $git -C $Repository @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($Arguments -join ' ')." }
    return $output
}
function New-BareRemoteFromDag([string]$Destination, [hashtable]$BranchHeads) {
    Copy-Item -LiteralPath $dagBare -Destination $Destination -Recurse
    Remove-Item -LiteralPath (Join-Path $Destination 'refs\dag') -Recurse -Force
    foreach ($branch in $BranchHeads.Keys) {
        $refPath = Join-Path $Destination ("refs\heads\" + $branch.Replace('/', '\'))
        $refParent = Split-Path $refPath -Parent
        if (!(Test-Path -LiteralPath $refParent)) { $null = New-Item -ItemType Directory -Path $refParent -Force }
        [IO.File]::WriteAllText($refPath, "$($BranchHeads[$branch])`n", $utf8NoBom)
    }
    [IO.File]::WriteAllText((Join-Path $Destination 'HEAD'), "ref: refs/heads/main`n", $utf8NoBom)
}

New-Item $root, $notRepository -ItemType Directory -Force | Out-Null
try {
    $null = Invoke-FixtureGit $root @('init', '--quiet', '--bare', $dagBare)
    $sb = [Text.StringBuilder]::new()
    $addCommit = {
        param([string]$Ref, [int]$Mark, [int]$ParentMark, [int]$Timestamp, [string]$Message)
        $msgBytes = [Text.Encoding]::UTF8.GetByteCount($Message)
        $null = $sb.Append("commit $Ref`nmark :$Mark`ncommitter Baseline Test <baseline@example.invalid> $Timestamp +0000`ndata $msgBytes`n$Message`n")
        if ($ParentMark -gt 0) { $null = $sb.Append("from :$ParentMark`n") }
    }
    $addFile = {
        param([string]$Path, [string]$Content)
        $bytes = [Text.Encoding]::UTF8.GetByteCount($Content)
        $null = $sb.Append("M 100644 inline $Path`ndata $bytes`n$Content`n")
    }
    & $addCommit 'refs/dag/initial' 1 0 1700000000 'current behavior'
    & $addFile 'behavior.txt' "current behavior`n"
    & $addCommit 'refs/dag/upstream' 2 1 1700000001 'upstream behavior supersedes old spec'
    & $addFile 'behavior.txt' "upstream behavior supersedes old spec`n"
    & $addCommit 'refs/dag/client-local' 3 1 1700000002 'independent work'
    & $addFile 'local.txt' "independent work`n"
    & $addCommit 'refs/dag/feature' 4 2 1700000003 'new feature'
    & $addFile 'feature.txt' "new feature`n"
    & $addCommit 'refs/dag/integration' 5 2 1700000004 'approved integration baseline'
    & $addFile 'integration.txt' "approved integration baseline`n"
    & $addCommit 'refs/dag/integration-next' 6 5 1700000005 'next integration baseline'
    & $addFile 'integration.txt' "next integration baseline`n"
    & $addCommit 'refs/dag/ticket' 7 5 1700000006 'ticket implementation'
    & $addFile 'ticket.txt' "ticket implementation`n"
    & $addCommit 'refs/dag/conflict-upstream' 8 2 1700000007 'conflicting upstream behavior'
    & $addFile 'behavior.txt' "conflicting upstream behavior`n"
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
        refs/dag/initial refs/dag/upstream refs/dag/client-local refs/dag/feature `
        refs/dag/integration refs/dag/integration-next refs/dag/ticket refs/dag/conflict-upstream)
    if ($LASTEXITCODE -ne 0 -or $shas.Count -ne 8) { throw 'Fixture rev-parse failed.' }
    $initial = $shas[0].Trim()
    $upstream = $shas[1].Trim()
    $clientLocal = $shas[2].Trim()
    $feature = $shas[3].Trim()
    $integration = $shas[4].Trim()
    $integrationNext = $shas[5].Trim()
    $ticket = $shas[6].Trim()
    $conflictUpstream = $shas[7].Trim()

    New-BareRemoteFromDag $originV1 @{ 'main' = $initial }
    New-BareRemoteFromDag $originV2 @{ 'main' = $upstream; 'integration/pushed' = $integration }
    New-BareRemoteFromDag $originV3 @{ 'main' = $conflictUpstream; 'integration/pushed' = $integrationNext }

    $null = Invoke-FixtureGit $root @('clone', '--quiet', '--branch', 'main', $originV1, $clientV1)
    $null = Invoke-FixtureGit $root @('clone', '--quiet', '--branch', 'main', $originV2, $clientV2)
    # Ensure templates have every DAG object locally so copies can switch directly without extra fetches.
    Copy-Item -Path (Join-Path $dagBare 'objects\*') -Destination (Join-Path $clientV1 '.git\objects') -Recurse -Force
    Copy-Item -Path (Join-Path $dagBare 'objects\*') -Destination (Join-Path $clientV2 '.git\objects') -Recurse -Force

    $shared = @{
        scriptPath = $scriptPath; git = $git; pwsh = $pwsh; root = $root
        originV1 = $originV1; originV2 = $originV2; originV3 = $originV3
        clientV1 = $clientV1; clientV2 = $clientV2; notRepository = $notRepository
        initial = $initial; upstream = $upstream; clientLocal = $clientLocal
        feature = $feature; integration = $integration; integrationNext = $integrationNext
        ticket = $ticket
    }

    $preludeCode = @'
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Invoke-RepoGit([Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Repository, [string[]]$Arguments) {
    $output = & $ctx.git -C $Repository @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($Arguments -join ' ')." }
    return $output
}
function Assert($Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}
function Commit([string]$Repository, [string]$File, [string]$Text) {
    Set-Content -LiteralPath (Join-Path $Repository $File) -Value $Text
    $null = Invoke-RepoGit $Repository @('add', '--', $File)
    $null = Invoke-RepoGit $Repository @('-c', 'user.name=Baseline Test', '-c', 'user.email=baseline@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '-m', $Text)
    return (Invoke-RepoGit $Repository @('rev-parse', 'HEAD')).Trim()
}
function Copy-Client([string]$Template, [string]$Tag) {
    $dest = Join-Path $ctx.root ("c-$Tag-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    Copy-Item -LiteralPath $Template -Destination $dest -Recurse
    return $dest
}
function Get-RepoSnapshot([string]$Repository) {
    $lines = @(Invoke-RepoGit $Repository @('status', '--porcelain=v2', '--branch', '--untracked-files=all'))
    $oidLine = @($lines | Where-Object { $_.StartsWith('# branch.oid ') })[0]
    $oid = $oidLine.Substring('# branch.oid '.Length)
    $worktree = (@($lines | Where-Object { !$_.StartsWith('#') }) -join "`n")
    return @{ oid = $oid; worktree = $worktree }
}
function Check([int]$Order, [string]$Name, [string[]]$Arguments, [string]$Failure = '', $Expected = $null, [string]$Repository, [switch]$WithoutFixtureOptIn, [hashtable]$Environment = $null) {
    if ($ctx.ContainsKey('activePath') -and $ctx.activePath) {
        [IO.File]::WriteAllText($ctx.activePath, "$Order`: $Name")
    }
    $before = Get-RepoSnapshot $Repository
    if (!$WithoutFixtureOptIn -and $Arguments -notcontains '-LocalBase') { $Arguments += '-AllowLocalFixture' }
    $exitCode = 0
    $text = ''
    $streamText = ''
    $errorText = ''
    if ($null -ne $Environment) {
        $start = [Diagnostics.ProcessStartInfo]::new($ctx.pwsh)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($key in $Environment.Keys) { $start.Environment[$key] = $Environment[$key] }
        foreach ($argument in (@('-NoProfile', '-NonInteractive', '-File', $ctx.scriptPath, '-RepositoryPath', $Repository) + $Arguments)) {
            $start.ArgumentList.Add($argument)
        }
        $process = [Diagnostics.Process]::Start($start)
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        try {
            if (!$process.WaitForExit(30000)) { $process.Kill($true); $process.WaitForExit(); throw "$Name timed out." }
            $exitCode = $process.ExitCode
            $text = $output.GetAwaiter().GetResult()
            $errorText = $errors.GetAwaiter().GetResult()
        } finally { $process.Dispose() }
    } else {
        $bound = @{ RepositoryPath = $Repository }
        for ($i = 0; $i -lt $Arguments.Count; $i++) {
            switch ($Arguments[$i]) {
                '-BaseBranch' { $i++; $bound['BaseBranch'] = $Arguments[$i] }
                '-Remote' { $i++; $bound['Remote'] = $Arguments[$i] }
                '-ExpectedBaseRevision' { $i++; $bound['ExpectedBaseRevision'] = $Arguments[$i] }
                '-AllowLocalFixture' { $bound['AllowLocalFixture'] = $true }
                '-LocalBase' { $bound['LocalBase'] = $true }
                default { throw "Unexpected baseline argument: $($Arguments[$i])" }
            }
        }
        $captured = [Collections.Generic.List[string]]::new()
        $capturedStreams = [Collections.Generic.List[string]]::new()
        $capturedErrors = [Collections.Generic.List[string]]::new()
        try {
            & $ctx.scriptPath @bound *>&1 | ForEach-Object {
                if ($_ -is [Management.Automation.ErrorRecord]) {
                    $capturedErrors.Add([string]$_)
                } elseif ($_ -is [Management.Automation.InformationRecord] -or
                    $_ -is [Management.Automation.WarningRecord] -or
                    $_ -is [Management.Automation.VerboseRecord] -or
                    $_ -is [Management.Automation.DebugRecord]) {
                    $capturedStreams.Add([string]$_)
                } else {
                    $captured.Add([string]$_)
                }
            }
        } catch {
            $exitCode = 1
            $capturedErrors.Add($_.Exception.Message)
        }
        $text = ($captured.ToArray() -join "`n")
        $streamText = ($capturedStreams.ToArray() -join "`n")
        $errorText = ($capturedErrors.ToArray() -join "`n")
    }
    Assert (!$text.Contains('fixture-authorization-value') -and !$streamText.Contains('fixture-authorization-value') -and !$errorText.Contains('fixture-authorization-value')) "$Name exposed an Authorization header."
    if ($Failure) {
        Assert ($exitCode -ne 0 -and $errorText.Contains($Failure)) "$Name did not fail as expected: $text $errorText"
    } else {
        Assert ($exitCode -eq 0) "$Name failed: $text $errorText"
    }
    if ($null -ne $Expected) {
        $json = @($text -split '\r?\n' | Where-Object { $_.StartsWith('{') })
        Assert ($json.Count -eq 1) "$Name did not produce one baseline report: $text"
        $report = $json[0] | ConvertFrom-Json
        foreach ($key in $Expected.Keys) { Assert ($report.$key -ceq $Expected[$key]) "$Name reported wrong $key : $text" }
    }
    $after = Get-RepoSnapshot $Repository
    Assert ($after.oid -ceq $before.oid) "$Name changed the checkout tip."
    Assert ($after.worktree -ceq $before.worktree) "$Name changed worktree contents."
    return @{ order = $Order; message = "PASS: $Name" }
}
'@

    $taskBodies = @(
        # Batch 1: implicit local & file URL & explicit file URL & fresh remote main (checks 1, 2, 3, 7)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV1 'v1-basic'
$results.Add((Check 1 'implicit local mirror is not an authoritative remote' @('-BaseBranch', 'main') 'Unsupported remote' -Repository $repo -WithoutFixtureOptIn))
$results.Add((Check 7 'fresh remote main' @('-BaseBranch', 'main') -Repository $repo -Expected @{
    startingBranch = 'main'; startingSha = $ctx.initial; baseRef = 'refs/remotes/origin/main'; baseSha = $ctx.initial
    ahead = 0; behind = 0; diverged = $false; localBase = $false
}))
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', ([Uri]::new($ctx.originV1).AbsoluteUri))
$results.Add((Check 2 'implicit file URL mirror is not an authoritative remote' @('-BaseBranch', 'main') 'Unsupported remote' -Repository $repo -WithoutFixtureOptIn))
$results.Add((Check 3 'explicit file URL fixture' @('-BaseBranch', 'main') -Repository $repo -Expected @{ baseSha = $ctx.initial; ahead = 0; behind = 0 }))
return @($results.ToArray())
'@,
        # Batch 2: Authorization extraheader rejections (checks 4, 5, 6)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV1 'auth'
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', 'https://github.com/geevensingh/org-explorer.git')
$order = 4
foreach ($key in @('http.extraheader', 'http.https://github.com/.extraheader', 'http.https://github.com/geevensingh/org-explorer.git.extraheader')) {
    $null = Invoke-RepoGit $repo @('config', '--local', '--add', $key, 'aUtHoRiZaTiOn: Basic fixture-authorization-value')
    $null = Invoke-RepoGit $repo @('config', '--local', '--add', $key, 'X-Fixture: safe')
    $results.Add((Check $order "reject configured Authorization in $key before authentication or fetch" @('-BaseBranch', 'main') 'Configured HTTP Authorization extraheaders' -Repository $repo -WithoutFixtureOptIn))
    $null = Invoke-RepoGit $repo @('config', '--local', '--unset-all', $key)
    $order++
}
$ghShimDir = Join-Path $ctx.root ('gh-shim-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$null = New-Item -ItemType Directory -Path $ghShimDir -Force
$ghLog = Join-Path $ghShimDir 'gh-calls.log'
$ghShimLines = @(
    '@echo off'
    'if defined GH_HOST if not "%GH_HOST%"=="" ('
    '  echo GH_HOST leaked: %GH_HOST% 1>&2'
    '  exit /b 9'
    ')'
    'if "%~1"=="auth" if "%~2"=="token" ('
    '  if defined GH_TOKEN if not "%GH_TOKEN%"=="" ('
    '    echo GH_TOKEN leaked 1>&2'
    '    exit /b 10'
    '  )'
    "  echo auth-token-ok>>`"$ghLog`""
    '  echo fixture-gh-token'
    '  exit /b 0'
    ')'
    'if "%~1"=="api" if "%~2"=="user" ('
    "  echo api-user-ok>>`"$ghLog`""
    '  echo geevensingh'
    '  exit /b 0'
    ')'
    'if "%~1"=="repo" if "%~2"=="view" ('
    "  echo repo-view-ok>>`"$ghLog`""
    '  echo geevensingh/org-explorer'
    '  exit /b 0'
    ')'
    'if "%~1"=="auth" if "%~2"=="git-credential" ('
    '  exit /b 0'
    ')'
    'echo Unexpected gh args: %* 1>&2'
    'exit /b 11'
)
Set-Content -LiteralPath (Join-Path $ghShimDir 'gh.cmd') -Value ($ghShimLines -join "`r`n") -Encoding ascii
$null = Invoke-RepoGit $repo @('config', '--local', 'http.proxy', 'http://127.0.0.1:1')
$results.Add((Check 29 'clear GH_HOST before geevensingh baseline verification' @('-BaseBranch', 'main') 'Baseline Git command failed: git -c credential.helper=' -Repository $repo -WithoutFixtureOptIn `
    -Environment @{ GH_HOST = 'msft.ghe.com'; GH_TOKEN = 'wrong-token'; GITHUB_TOKEN = 'wrong-token'; PATH = "$ghShimDir;$env:PATH" }))
$recordedCalls = @(Get-Content -LiteralPath $ghLog -ErrorAction Stop)
Assert (($recordedCalls -join ',') -ceq 'auth-token-ok,api-user-ok,repo-view-ok') "Expected all three gh verification calls with cleared GH_HOST, got: $($recordedCalls -join ',')"
$null = Invoke-RepoGit $repo @('config', '--local', '--unset-all', 'http.proxy')
return @($results.ToArray())
'@,
        # Batch 3: stale local main, diverged work, fresh feature, ahead-only (checks 8, 9, 10, 11)
        @'
$results = [Collections.Generic.List[object]]::new()
$staleRepo = Copy-Client $ctx.clientV1 'stale'
$null = Invoke-RepoGit $staleRepo @('remote', 'set-url', 'origin', $ctx.originV2)
$results.Add((Check 8 'stale local main is not the baseline' @('-BaseBranch', 'main') 'Stale implementation baseline' @{
    startingSha = $ctx.initial; baseSha = $ctx.upstream; ahead = 0; behind = 1; diverged = $false
} -Repository $staleRepo))
Assert (((Invoke-RepoGit $staleRepo @('rev-parse', 'refs/heads/main')).Trim()) -ceq $ctx.initial) 'Preflight updated local main.'
Assert (((Invoke-RepoGit $staleRepo @('rev-parse', 'refs/remotes/origin/main')).Trim()) -ceq $ctx.upstream) 'Preflight did not fetch current main.'
$null = Invoke-RepoGit $staleRepo @('reset', '--quiet', '--hard', $ctx.clientLocal)
$results.Add((Check 9 'diverged work is preserved and rejected' @('-BaseBranch', 'main') 'Stale implementation baseline' @{
    baseSha = $ctx.upstream; ahead = 1; behind = 1; diverged = $true
} -Repository $staleRepo))
$null = Invoke-RepoGit $staleRepo @('switch', '--quiet', '--create', 'fresh', 'origin/main')
$results.Add((Check 10 'fresh feature branch' @('-BaseBranch', 'main') -Repository $staleRepo -Expected @{ startingBranch = 'fresh'; baseSha = $ctx.upstream; ahead = 0; behind = 0 }))
$null = Invoke-RepoGit $staleRepo @('reset', '--quiet', '--hard', $ctx.feature)
$results.Add((Check 11 'ahead-only implementation commits' @('-BaseBranch', 'main') -Repository $staleRepo -Expected @{ ahead = 1; behind = 0; diverged = $false }))
return @($results.ToArray())
'@,
        # Batch 4: remote integration/stack baselines (checks 12, 13, 14)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV2 'int-remote'
$null = Invoke-RepoGit $repo @('switch', '--quiet', '--create', 'fresh', $ctx.feature)
$results.Add((Check 12 'wrong ticket baseline cannot pass integration gate' @('-BaseBranch', 'integration/pushed') 'Stale implementation baseline' @{
    baseSha = $ctx.integration; ahead = 1; behind = 1; diverged = $true
} -Repository $repo))
$null = Invoke-RepoGit $repo @('switch', '--quiet', '--create', 'ticket/pushed', $ctx.ticket)
$results.Add((Check 13 'explicit remote integration or stack' @('-BaseBranch', 'integration/pushed') -Repository $repo -Expected @{
    baseRef = 'refs/remotes/origin/integration/pushed'; baseSha = $ctx.integration; ahead = 1; behind = 0
}))
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', $ctx.originV3)
$results.Add((Check 14 'advanced remote integration invalidates ticket baseline' @('-BaseBranch', 'integration/pushed') 'Stale implementation baseline' @{
    baseSha = $ctx.integrationNext; ahead = 1; behind = 1; diverged = $true
} -Repository $repo))
return @($results.ToArray())
'@,
        # Batch 5: linked ticket worktree and local coordinator integration baseline (checks 15, 16, 17, 18, 19)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV2 'worktree-base'
$null = Invoke-RepoGit $repo @('switch', '--quiet', '--create', 'integration/local', 'origin/main')
$local = Commit $repo 'local-integration.txt' 'unpushed coordinator baseline'
$ticketWorktree = Join-Path $ctx.root ('ticket-worktree-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$null = Invoke-RepoGit $repo @('worktree', 'add', '--quiet', '-b', 'ticket/local', $ticketWorktree, 'integration/local')
$results.Add((Check 15 'linked ticket worktree includes exact unpushed integration baseline' @('-BaseBranch', 'integration/local', '-LocalBase', '-ExpectedBaseRevision', $local) -Repository $ticketWorktree -Expected @{
    startingBranch = 'ticket/local'; baseRef = 'refs/heads/integration/local'; baseSha = $local; ahead = 0; behind = 0; localBase = $true
}))
$results.Add((Check 16 'wrong coordinator revision' @('-BaseBranch', 'integration/local', '-LocalBase', '-ExpectedBaseRevision', $ctx.initial) 'coordinator integration branch moved' -Repository $ticketWorktree))
$localNext = Commit $repo 'local-integration.txt' 'coordinator advanced'
$results.Add((Check 17 'moved coordinator branch invalidates pinned worktree baseline' @('-BaseBranch', 'integration/local', '-LocalBase', '-ExpectedBaseRevision', $local) 'coordinator integration branch moved' -Repository $ticketWorktree))
$results.Add((Check 18 'linked ticket worktree missing advanced baseline' @('-BaseBranch', 'integration/local', '-LocalBase', '-ExpectedBaseRevision', $localNext) 'Stale implementation baseline' @{
    startingSha = $local; baseSha = $localNext; ahead = 0; behind = 1
} -Repository $ticketWorktree))
$results.Add((Check 19 'missing local baseline SHA' @('-BaseBranch', 'integration/local', '-LocalBase') 'ExpectedBaseRevision' -Repository $repo))
Assert (@(Invoke-RepoGit $repo @('worktree', 'list', '--porcelain') | Where-Object { $_ -eq 'branch refs/heads/ticket/local' }).Count -eq 1) 'Preflight changed the linked ticket branch.'
return @($results.ToArray())
'@,
        # Batch 6: missing branch, invalid ref, fetch failure, SSH, wrong repo (checks 20, 21, 22, 23, 24)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV2 'remote-errors'
$results.Add((Check 20 'missing remote branch' @('-BaseBranch', 'does-not-exist') 'Baseline Git command failed' -Repository $repo))
$results.Add((Check 21 'invalid base ref' @('-BaseBranch', 'main:other') 'Baseline Git command failed' -Repository $repo))
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', $ctx.notRepository)
$results.Add((Check 22 'fetch failure rejects cached successful baseline' @('-BaseBranch', 'main') 'Baseline Git command failed' -Repository $repo))
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', 'git@github.com:geevensingh/org-explorer.git')
$results.Add((Check 23 'SSH cannot bypass verified fetch credentials' @('-BaseBranch', 'main') 'Unsupported remote' -Repository $repo))
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', 'https://github.com/geevens_microsoft/org-explorer.git')
$results.Add((Check 24 'another repository cannot use this account route' @('-BaseBranch', 'main') 'Unsupported remote' -Repository $repo))
return @($results.ToArray())
'@,
        # Batch 7: untracked, tracked, real merge conflict, detached HEAD (checks 25, 26, 27, 28)
        @'
$results = [Collections.Generic.List[object]]::new()
$repo = Copy-Client $ctx.clientV2 'dirty-merge'
Set-Content -LiteralPath (Join-Path $repo 'untracked.txt') 'unsaved work'
$results.Add((Check 25 'untracked work requires disposition' @('-BaseBranch', 'main') 'requires a clean worktree' -Repository $repo))
Assert ((Get-Content -LiteralPath (Join-Path $repo 'untracked.txt') -Raw).Trim() -ceq 'unsaved work') 'Preflight changed untracked writing.'
Remove-Item -LiteralPath (Join-Path $repo 'untracked.txt')
Set-Content -LiteralPath (Join-Path $repo 'behavior.txt') 'dirty tracked work'
$results.Add((Check 26 'tracked work requires disposition' @('-BaseBranch', 'main') 'requires a clean worktree' -Repository $repo))
Assert ((Get-Content -LiteralPath (Join-Path $repo 'behavior.txt') -Raw).Trim() -ceq 'dirty tracked work') 'Preflight changed tracked writing.'
$null = Commit $repo 'behavior.txt' 'conflicting ticket behavior'
$null = Invoke-RepoGit $repo @('remote', 'set-url', 'origin', $ctx.originV3)
$null = Invoke-RepoGit $repo @('fetch', '--quiet', 'origin')
& $ctx.git -C $repo -c user.name='Baseline Test' -c user.email=baseline@example.invalid merge origin/main 2>&1 | Out-Null
Assert ($LASTEXITCODE -ne 0) 'Expected a real merge conflict.'
$results.Add((Check 27 'in-progress merge blocks implementation' @('-BaseBranch', 'main') 'in-progress MERGE_HEAD' -Repository $repo))
$null = Invoke-RepoGit $repo @('merge', '--abort')
$null = Invoke-RepoGit $repo @('switch', '--quiet', '--detach')
$results.Add((Check 28 'detached HEAD is rejected' @('-BaseBranch', 'main') 'Baseline Git command failed' -Repository $repo))
return @($results.ToArray())
'@
    )

    # Order batches longest-first and run each batch in a bounded real child PowerShell process.
    $orderedBatches = @(
        @{ name = 'worktree-local-base'; body = $taskBodies[4]; timeoutSeconds = 90 },
        @{ name = 'remote-errors'; body = $taskBodies[5]; timeoutSeconds = 90 },
        @{ name = 'stale-and-diverged'; body = $taskBodies[2]; timeoutSeconds = 90 },
        @{ name = 'dirty-and-merge'; body = $taskBodies[6]; timeoutSeconds = 90 },
        @{ name = 'local-and-file-url'; body = $taskBodies[0]; timeoutSeconds = 90 },
        @{ name = 'remote-integration'; body = $taskBodies[3]; timeoutSeconds = 90 },
        @{ name = 'auth-headers'; body = $taskBodies[1]; timeoutSeconds = 90 }
    )
    $contextJsonPath = Join-Path $root 'context.json'
    [IO.File]::WriteAllText($contextJsonPath, ($shared | ConvertTo-Json -Depth 5 -Compress), $utf8NoBom)
    $batchScripts = [Collections.Generic.List[object]]::new()
    for ($b = 0; $b -lt $orderedBatches.Count; $b++) {
        $batch = $orderedBatches[$b]
        $batchPath = Join-Path $root "batch-$b-$($batch.name).ps1"
        $outPath = Join-Path $root "batch-$b-results.json"
        $activePath = Join-Path $root "batch-$b.active"
        $scriptBody = @"
param([string]`$ContextPath, [string]`$ResultPath, [string]`$ActivePath)
`$ctx = Get-Content -LiteralPath `$ContextPath -Raw | ConvertFrom-Json -AsHashtable
`$ctx['activePath'] = `$ActivePath
$preludeCode
`$batchResults = & {
$($batch.body)
}
[IO.File]::WriteAllText(`$ResultPath, (ConvertTo-Json -InputObject @(`$batchResults) -Depth 5 -Compress), [Text.UTF8Encoding]::new(`$false))
"@
        [IO.File]::WriteAllText($batchPath, $scriptBody, $utf8NoBom)
        $batchScripts.Add(@{ name = $batch.name; script = $batchPath; out = $outPath; activePath = $activePath; timeoutSeconds = $batch.timeoutSeconds })
    }
    $maxWorkers = [Math]::Min(3, [Math]::Max(1, [Environment]::ProcessorCount))
    $active = [Collections.Generic.List[object]]::new()
    $allResults = [Collections.Generic.List[object]]::new()
    $nextBatch = 0
    try {
        while ($nextBatch -lt $batchScripts.Count -or $active.Count -gt 0) {
            while ($nextBatch -lt $batchScripts.Count -and $active.Count -lt $maxWorkers) {
                $item = $batchScripts[$nextBatch]
                $pStart = [Diagnostics.ProcessStartInfo]::new($pwsh)
                $pStart.UseShellExecute = $false
                $pStart.CreateNoWindow = $true
                $pStart.RedirectStandardOutput = $true
                $pStart.RedirectStandardError = $true
                foreach ($arg in @('-NoProfile', '-NonInteractive', '-File', $item.script, $contextJsonPath, $item.out, $item.activePath)) {
                    $pStart.ArgumentList.Add($arg)
                }
                $proc = [Diagnostics.Process]::Start($pStart)
                $active.Add(@{
                    name = $item.name; proc = $proc; out = $item.out; activePath = $item.activePath
                    timeoutSeconds = $item.timeoutSeconds; timer = [Diagnostics.Stopwatch]::StartNew()
                    stdout = $proc.StandardOutput.ReadToEndAsync(); stderr = $proc.StandardError.ReadToEndAsync()
                })
                $nextBatch++
            }
            foreach ($worker in @($active.ToArray())) {
                if (!$worker.proc.HasExited) {
                    if ($worker.timer.Elapsed.TotalSeconds -ge $worker.timeoutSeconds) {
                        $activeCheck = if (Test-Path -LiteralPath $worker.activePath -PathType Leaf) {
                            ([IO.File]::ReadAllText($worker.activePath)).Trim()
                        } else { 'startup' }
                        throw "Implementation baseline batch '$($worker.name)' exceeded its $($worker.timeoutSeconds)s deadline while running '$activeCheck'."
                    }
                    continue
                }
                $stdout = $worker.stdout.GetAwaiter().GetResult()
                $stderr = $worker.stderr.GetAwaiter().GetResult()
                $code = $worker.proc.ExitCode
                $worker.proc.Dispose()
                $null = $active.Remove($worker)
                if ($stdout.Contains('fixture-authorization-value') -or $stderr.Contains('fixture-authorization-value')) {
                    throw "Implementation baseline batch '$($worker.name)' exposed an Authorization header."
                }
                if ($code -ne 0) { throw "Implementation baseline batch '$($worker.name)' failed (exit $code): $stdout`n$stderr" }
                $entries = Get-Content -LiteralPath $worker.out -Raw | ConvertFrom-Json -AsHashtable
                foreach ($entry in @($entries)) { $allResults.Add($entry) }
            }
            if ($active.Count -gt 0) { Start-Sleep -Milliseconds 15 }
        }
    } finally {
        foreach ($worker in $active) {
            if (!$worker.proc.HasExited) { $worker.proc.Kill($true); $worker.proc.WaitForExit() }
            $worker.proc.Dispose()
        }
    }
    $ordered = @($allResults | Sort-Object { $_.order })
    if ($ordered.Count -ne 29) { throw "Expected 29 implementation baseline checks, got $($ordered.Count)." }
    foreach ($entry in $ordered) { Write-Host $entry.message }
    Write-Host "PASS: $($ordered.Count) implementation baseline checks using real local Git repositories and remotes; no network or desktop."
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
