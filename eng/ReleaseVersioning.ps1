$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$ReleaseIntentsDirectoryPrefix = 'eng/release-intents/'
$ReleaseIntentAllowedKeys = @('schemaVersion', 'kind', 'summary', 'rationale', 'targetVersion', 'contracts')
$ReleaseIntentRecordAllowedKeys = @('path', 'kind', 'summary', 'rationale', 'targetVersion', 'contracts')
$ReleaseIntentAllowedKinds = @('minor', 'breaking', 'major', 'compatible-contract')
$ReleaseIntentMaxBytes = 65536
$script:ReleaseGitExecutable = $null

function Test-ReleaseProperty($Object, [string]$Name) {
    if ($null -eq $Object) { return $false }
    if ($Object -is [Collections.IDictionary]) { return $Object.Contains($Name) }
    return ($Object.PSObject.Properties.Name -ccontains $Name)
}

function Assert-ReleaseVersion([string]$Version) {
    if ($Version -cnotmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z') {
        throw 'Release versions must be canonical stable major.minor.patch, each component at most 999999999.'
    }
}

function Get-ReleaseGitExecutable {
    $gitExeVar = Get-Variable -Name ReleaseGitExe -ErrorAction SilentlyContinue
    if ($null -ne $gitExeVar -and ![string]::IsNullOrEmpty([string]$gitExeVar.Value)) {
        return [string]$gitExeVar.Value
    }
    if ([string]::IsNullOrEmpty($script:ReleaseGitExecutable)) {
        $script:ReleaseGitExecutable = (Get-Command git -CommandType Application | Select-Object -First 1).Source
    }
    return $script:ReleaseGitExecutable
}

function Stop-ReleaseGitProcessTree {
    param(
        [Parameter(Mandatory)][Diagnostics.Process]$Process,
        [object[]]$DrainTasks = @()
    )
    $descendants = [Collections.Generic.List[Diagnostics.Process]]::new()
    try {
        if (!$Process.HasExited) {
            # Snapshot descendant handles before Kill($true) so we can wait for every child
            # (for example, Windows Git's bin\git.exe -> ucrt64\bin\git.exe) to finish OS handle teardown.
            $rootId = $Process.Id
            $rootStart = $null
            try { $rootStart = $Process.StartTime } catch {}
            $childrenByParent = @{}
            try {
                foreach ($row in @(Get-CimInstance -ClassName Win32_Process -Property ProcessId, ParentProcessId -ErrorAction SilentlyContinue)) {
                    $ppid = [int]$row.ParentProcessId
                    if (!$childrenByParent.ContainsKey($ppid)) {
                        $childrenByParent[$ppid] = [Collections.Generic.List[int]]::new()
                    }
                    $childrenByParent[$ppid].Add([int]$row.ProcessId)
                }
            } catch {}
            $queue = [Collections.Generic.Queue[int]]::new()
            $seen = [Collections.Generic.HashSet[int]]::new()
            $queue.Enqueue($rootId)
            $null = $seen.Add($rootId)
            while ($queue.Count -gt 0) {
                $cur = $queue.Dequeue()
                if ($childrenByParent.ContainsKey($cur)) {
                    foreach ($cid in $childrenByParent[$cur]) {
                        if ($seen.Add($cid)) {
                            $queue.Enqueue($cid)
                            try {
                                $childProc = [Diagnostics.Process]::GetProcessById($cid)
                                $keep = $true
                                if ($null -ne $rootStart) {
                                    try { if ($childProc.StartTime -lt $rootStart) { $keep = $false } } catch {}
                                }
                                if ($keep) { $descendants.Add($childProc) } else { $childProc.Dispose() }
                            } catch {}
                        }
                    }
                }
            }
            try { $Process.Kill($true) } catch {}
        }
        try { $null = $Process.WaitForExit(5000) } catch {}
        foreach ($childProc in $descendants) {
            try { $null = $childProc.WaitForExit(5000) } catch {}
        }
        foreach ($task in @($DrainTasks)) {
            if ($null -ne $task) {
                try { $null = $task.Wait(5000) } catch {}
            }
        }
    } finally {
        foreach ($childProc in $descendants) {
            try { $childProc.Dispose() } catch {}
        }
    }
}

function Invoke-ReleaseGitLines {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string[]]$Arguments,
        [string]$FailureMessage = 'Cannot read release intent history from Git. Fetch full history and verify the requested revisions.'
    )
    $gitExe = Get-ReleaseGitExecutable
    $start = [Diagnostics.ProcessStartInfo]::new($gitExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
    foreach ($argument in (@('-C', $Root, '-c', 'core.quotePath=false') + $Arguments)) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    try {
        $process.WaitForExit()
        $global:LASTEXITCODE = $process.ExitCode
        $result = $output.GetAwaiter().GetResult()
        $errorOutput = $errors.GetAwaiter().GetResult()
        if ($errorOutput) { [Console]::Error.Write($errorOutput) }
        if ($process.ExitCode -ne 0) { throw $FailureMessage }
        if ($result.Length) {
            $lines = @($result -split '\r\n|\n|\r')
            if ($lines[-1] -ceq '') { return $lines[0..($lines.Count - 2)] }
            return $lines
        }
        return @()
    } finally {
        if (!$process.HasExited) {
            try { $process.StandardOutput.Close() } catch {}
            Stop-ReleaseGitProcessTree -Process $process -DrainTasks @($output, $errors)
        }
        $process.Dispose()
    }
}

function Open-ReleaseGitBatchReader {
    param(
        [Parameter(Mandatory)][string]$Root
    )
    $gitExe = Get-ReleaseGitExecutable
    $start = [Diagnostics.ProcessStartInfo]::new($gitExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
    foreach ($argument in @('-C', $Root, 'cat-file', '--batch')) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    return @{
        process    = $process
        stdin      = $process.StandardInput.BaseStream
        stdout     = $process.StandardOutput.BaseStream
        errors     = $process.StandardError.ReadToEndAsync()
        utf8Strict = [Text.UTF8Encoding]::new($false, $true)
        closed     = $false
    }
}

function Close-ReleaseGitBatchReader {
    param(
        [AllowNull()]$Reader,
        [switch]$ThrowOnNonZero,
        [switch]$Abort,
        [string]$FailureMessage = 'Cannot read Git objects.',
        [int]$GracefulWaitMilliseconds = 5000
    )
    if ($null -eq $Reader -or $Reader.closed) { return }
    $Reader.closed = $true
    $process = $Reader.process
    try {
        try { $process.StandardInput.Close() } catch {}
        if ($Abort) {
            # Close stdout as well so a mid-blob writer exits via broken pipe instead of stalling until timeout,
            # allowing a Windows Git wrapper (bin\git.exe) to wait for its child to release -C $Root before exiting.
            try { $process.StandardOutput.Close() } catch {}
            if (!$process.WaitForExit($GracefulWaitMilliseconds)) {
                Stop-ReleaseGitProcessTree -Process $process -DrainTasks @($Reader.errors)
            }
        } else {
            if (!$process.WaitForExit($GracefulWaitMilliseconds)) {
                try { $process.StandardOutput.Close() } catch {}
                Stop-ReleaseGitProcessTree -Process $process -DrainTasks @($Reader.errors)
            }
            $errorOutput = $Reader.errors.GetAwaiter().GetResult()
            if ($errorOutput) { [Console]::Error.Write($errorOutput) }
            if ($ThrowOnNonZero -and $process.ExitCode -ne 0) { throw $FailureMessage }
        }
    } finally {
        if (!$process.HasExited) {
            try { $process.StandardInput.Close() } catch {}
            try { $process.StandardOutput.Close() } catch {}
            Stop-ReleaseGitProcessTree -Process $process -DrainTasks @($Reader.errors)
        } elseif ($null -ne $Reader.errors -and !$Reader.errors.IsCompleted) {
            try { $null = $Reader.errors.Wait(5000) } catch {}
        }
        $process.Dispose()
    }
}

function Read-ReleaseGitBatchObjects {
    param(
        [Parameter(Mandatory)]$Reader,
        [Parameter(Mandatory)][string[]]$Specs,
        [int]$MaxBytes = $ReleaseIntentMaxBytes,
        [switch]$IncludeTreeEntries
    )
    $results = [Collections.Generic.List[object]]::new()
    if ($Specs.Count -eq 0) { return ,@() }

    $stdin = $Reader.stdin
    $stdout = $Reader.stdout
    $utf8Strict = $Reader.utf8Strict
    foreach ($spec in $Specs) {
        if ($spec -match '[\r\n]') {
            throw 'Invalid Git object spec containing a line break.'
        }
        # Send one LF-delimited object spec and fully drain its stdout response before writing the
        # next request so long paths or large blobs can never fill both pipe buffers and deadlock.
        $specBytes = [Text.Encoding]::UTF8.GetBytes($spec + "`n")
        $stdin.Write($specBytes, 0, $specBytes.Length)
        $stdin.Flush()

        $headerBuf = [IO.MemoryStream]::new()
        try {
            while ($true) {
                $b = $stdout.ReadByte()
                if ($b -lt 0) { throw "Unexpected EOF reading Git object '$spec'." }
                if ($b -eq 10) { break }
                if ($b -ne 13) { $headerBuf.WriteByte([byte]$b) }
            }
            $header = [Text.Encoding]::ASCII.GetString($headerBuf.ToArray())
        } finally { $headerBuf.Dispose() }

        if ($header.EndsWith(' missing', [StringComparison]::Ordinal)) {
            $results.Add([ordered]@{ spec = $spec; missing = $true; type = ''; sha = ''; text = $null; parents = [string[]]@(); entries = @() })
            continue
        }
        if ($header -cnotmatch '^([0-9a-f]{40}) ([a-z]+) ([0-9]+)\z') {
            throw "Unexpected Git cat-file header '$header' for '$spec'."
        }
        $objSha = $Matches[1]
        $objType = $Matches[2]
        $size = [long]$Matches[3]
        if ($objType -ceq 'blob' -and $size -gt $MaxBytes) {
            throw "Git blob '$spec' exceeds the $MaxBytes-byte size limit."
        }
        $objBytes = New-Object byte[] ([int]$size)
        $offset = 0
        while ($offset -lt $size) {
            $read = $stdout.Read($objBytes, $offset, [int]($size - $offset))
            if ($read -le 0) { throw "Unexpected EOF reading bytes of Git object '$spec'." }
            $offset += $read
        }
        $lf = $stdout.ReadByte()
        if ($lf -ne 10) { throw "Unexpected delimiter reading Git object '$spec'." }
        $text = $null
        $parents = [string[]]@()
        $entries = @()
        if ($objType -ceq 'blob') {
            try { $text = $utf8Strict.GetString($objBytes) } catch {
                throw "Git blob '$spec' is not valid UTF-8: $($_.Exception.Message)"
            }
        } elseif ($objType -ceq 'commit') {
            $parentList = [Collections.Generic.List[string]]::new()
            $pos = 0
            while ($pos -lt $objBytes.Length) {
                $nl = [Array]::IndexOf($objBytes, [byte]10, $pos)
                if ($nl -lt 0) { $nl = $objBytes.Length }
                $len = $nl - $pos
                if ($len -eq 0) { break }
                if ($len -eq 47 -and $objBytes[$pos] -eq 112) {
                    $hdrLine = [Text.Encoding]::ASCII.GetString($objBytes, $pos, $len)
                    if ($hdrLine.StartsWith('parent ', [StringComparison]::Ordinal)) {
                        $parentList.Add($hdrLine.Substring(7))
                    }
                }
                $pos = $nl + 1
            }
            $parents = [string[]]@($parentList.ToArray())
        } elseif ($objType -ceq 'tree' -and $IncludeTreeEntries) {
            $entryList = [Collections.Generic.List[object]]::new()
            $pos = 0
            while ($pos -lt $objBytes.Length) {
                $sp = [Array]::IndexOf($objBytes, [byte]32, $pos)
                if ($sp -lt 0) { throw "Malformed Git tree object '$spec'." }
                $mode = [Text.Encoding]::ASCII.GetString($objBytes, $pos, $sp - $pos)
                $nul = [Array]::IndexOf($objBytes, [byte]0, $sp + 1)
                if ($nul -lt 0 -or ($nul + 21) -gt $objBytes.Length) { throw "Malformed Git tree object '$spec'." }
                $name = [Text.Encoding]::UTF8.GetString($objBytes, $sp + 1, $nul - $sp - 1)
                $entrySha = [Convert]::ToHexString($objBytes, $nul + 1, 20).ToLowerInvariant()
                $pos = $nul + 21
                $entryList.Add([ordered]@{ mode = $mode; name = $name; sha = $entrySha })
            }
            $entries = @($entryList.ToArray())
        }
        $results.Add([ordered]@{ spec = $spec; missing = $false; type = $objType; sha = $objSha; text = $text; parents = $parents; entries = $entries })
    }
    return ,@($results.ToArray())
}

function Read-ReleaseGitTreePaths {
    param(
        [Parameter(Mandatory)]$Reader,
        [Parameter(Mandatory)][string]$RootTreeSpec,
        [AllowEmptyString()][string]$Prefix = '',
        [switch]$AllowMissingRoot
    )
    $rootObjs = Read-ReleaseGitBatchObjects -Reader $Reader -Specs @($RootTreeSpec) -IncludeTreeEntries
    $rootObj = $rootObjs[0]
    if ($rootObj.missing) {
        if ($AllowMissingRoot) { return ,[string[]]@() }
        throw "Cannot read Git tree '$RootTreeSpec'."
    }
    if ($rootObj.type -cne 'tree') {
        if ($AllowMissingRoot) { return ,[string[]]@() }
        throw "Git object '$RootTreeSpec' is not a tree."
    }
    $paths = [Collections.Generic.List[string]]::new()
    $queue = [Collections.Generic.List[object]]::new()
    foreach ($entry in $rootObj.entries) {
        $rel = if ([string]::IsNullOrEmpty($Prefix)) { $entry.name } else { "$Prefix/$($entry.name)" }
        if ($entry.mode -ceq '40000' -or $entry.mode -ceq '040000') {
            $queue.Add(@{ prefix = $rel; spec = $entry.sha })
        } else {
            $paths.Add($rel)
        }
    }
    while ($queue.Count -gt 0) {
        $level = @($queue.ToArray())
        $queue.Clear()
        $treeObjs = Read-ReleaseGitBatchObjects -Reader $Reader -Specs ([string[]]@($level | ForEach-Object { $_.spec })) -IncludeTreeEntries
        for ($i = 0; $i -lt $level.Count; $i++) {
            $dirPrefix = $level[$i].prefix
            $obj = $treeObjs[$i]
            if ($obj.missing -or $obj.type -cne 'tree') { throw "Cannot read Git subtree '$dirPrefix'." }
            foreach ($entry in $obj.entries) {
                $rel = "$dirPrefix/$($entry.name)"
                if ($entry.mode -ceq '40000' -or $entry.mode -ceq '040000') {
                    $queue.Add(@{ prefix = $rel; spec = $entry.sha })
                } else {
                    $paths.Add($rel)
                }
            }
        }
    }
    $arr = [string[]]@($paths.ToArray())
    [Array]::Sort($arr, [StringComparer]::Ordinal)
    return ,$arr
}

function Compare-ReleaseGitTrees {
    param(
        [Parameter(Mandatory)]$Reader,
        [Parameter(Mandatory)][string]$BaseTreeSpec,
        [Parameter(Mandatory)][string]$HeadTreeSpec
    )
    $rootObjs = Read-ReleaseGitBatchObjects -Reader $Reader -Specs @($BaseTreeSpec, $HeadTreeSpec) -IncludeTreeEntries
    if ($rootObjs[0].missing -or $rootObjs[0].type -cne 'tree') {
        throw "Cannot read Git tree '$BaseTreeSpec'."
    }
    if ($rootObjs[1].missing -or $rootObjs[1].type -cne 'tree') {
        throw "Cannot read Git tree '$HeadTreeSpec'."
    }

    $diffEntries = [Collections.Generic.List[object]]::new()
    $headFiles = [Collections.Generic.List[string]]::new()
    $baseFiles = [Collections.Generic.List[string]]::new()
    $isTreeMode = { param([string]$m) $m -ceq '40000' -or $m -ceq '040000' }

    # Queues for BFS: single-tree collection (shared / added-only / deleted-only) and paired-tree diffing.
    $singleQueue = [Collections.Generic.List[object]]::new()
    $pairQueue = [Collections.Generic.List[object]]::new()

    $compareEntries = {
        param([string]$Prefix, [object[]]$BaseList, [object[]]$HeadList)
        $baseMap = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
        foreach ($e in $BaseList) { $baseMap[$e.name] = $e }
        $headMap = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
        foreach ($e in $HeadList) { $headMap[$e.name] = $e }

        foreach ($h in $HeadList) {
            $rel = if ([string]::IsNullOrEmpty($Prefix)) { $h.name } else { "$Prefix/$($h.name)" }
            $hIsTree = & $isTreeMode $h.mode
            if (!$baseMap.ContainsKey($h.name)) {
                if ($hIsTree) {
                    $singleQueue.Add(@{ prefix = $rel; spec = $h.sha; kind = 'A' })
                } else {
                    $headFiles.Add($rel)
                    $diffEntries.Add(@{ status = 'A'; path = $rel })
                }
            } else {
                $b = $baseMap[$h.name]
                $bIsTree = & $isTreeMode $b.mode
                if ($bIsTree -and $hIsTree) {
                    if ($b.sha -ceq $h.sha) {
                        $singleQueue.Add(@{ prefix = $rel; spec = $h.sha; kind = 'S' })
                    } else {
                        $pairQueue.Add(@{ prefix = $rel; baseSpec = $b.sha; headSpec = $h.sha })
                    }
                } elseif ($bIsTree -and !$hIsTree) {
                    $singleQueue.Add(@{ prefix = $rel; spec = $b.sha; kind = 'D' })
                    $headFiles.Add($rel)
                    $diffEntries.Add(@{ status = 'A'; path = $rel })
                } elseif (!$bIsTree -and $hIsTree) {
                    $baseFiles.Add($rel)
                    $diffEntries.Add(@{ status = 'D'; path = $rel })
                    $singleQueue.Add(@{ prefix = $rel; spec = $h.sha; kind = 'A' })
                } else {
                    $headFiles.Add($rel)
                    $baseFiles.Add($rel)
                    if ($b.sha -cne $h.sha -or $b.mode -cne $h.mode) {
                        $isTypeChange = (($b.mode -ceq '120000') -ne ($h.mode -ceq '120000')) -or
                            (($b.mode -ceq '160000') -ne ($h.mode -ceq '160000'))
                        $diffEntries.Add(@{ status = $(if ($isTypeChange) { 'T' } else { 'M' }); path = $rel })
                    }
                }
            }
        }
        foreach ($b in $BaseList) {
            if ($headMap.ContainsKey($b.name)) { continue }
            $rel = if ([string]::IsNullOrEmpty($Prefix)) { $b.name } else { "$Prefix/$($b.name)" }
            if (& $isTreeMode $b.mode) {
                $singleQueue.Add(@{ prefix = $rel; spec = $b.sha; kind = 'D' })
            } else {
                $baseFiles.Add($rel)
                $diffEntries.Add(@{ status = 'D'; path = $rel })
            }
        }
    }

    if ($rootObjs[0].sha -ceq $rootObjs[1].sha) {
        foreach ($e in $rootObjs[1].entries) {
            if (& $isTreeMode $e.mode) {
                $singleQueue.Add(@{ prefix = $e.name; spec = $e.sha; kind = 'S' })
            } else {
                $headFiles.Add($e.name)
                $baseFiles.Add($e.name)
            }
        }
    } else {
        & $compareEntries '' $rootObjs[0].entries $rootObjs[1].entries
    }

    while ($pairQueue.Count -gt 0 -or $singleQueue.Count -gt 0) {
        $pairs = @($pairQueue.ToArray()); $pairQueue.Clear()
        $singles = @($singleQueue.ToArray()); $singleQueue.Clear()
        $specs = [Collections.Generic.List[string]]::new()
        foreach ($p in $pairs) { $specs.Add($p.baseSpec); $specs.Add($p.headSpec) }
        foreach ($s in $singles) { $specs.Add($s.spec) }
        $objs = Read-ReleaseGitBatchObjects -Reader $Reader -Specs @($specs.ToArray()) -IncludeTreeEntries
        $idx = 0
        foreach ($p in $pairs) {
            $bObj = $objs[$idx]; $hObj = $objs[$idx + 1]; $idx += 2
            if ($bObj.missing -or $bObj.type -cne 'tree' -or $hObj.missing -or $hObj.type -cne 'tree') {
                throw "Cannot read Git subtree '$($p.prefix)'."
            }
            & $compareEntries $p.prefix $bObj.entries $hObj.entries
        }
        foreach ($s in $singles) {
            $obj = $objs[$idx]; $idx++
            if ($obj.missing -or $obj.type -cne 'tree') { throw "Cannot read Git subtree '$($s.prefix)'." }
            $kind = $s.kind
            foreach ($e in $obj.entries) {
                $rel = "$($s.prefix)/$($e.name)"
                if (& $isTreeMode $e.mode) {
                    $singleQueue.Add(@{ prefix = $rel; spec = $e.sha; kind = $kind })
                } elseif ($kind -ceq 'S') {
                    $headFiles.Add($rel)
                    $baseFiles.Add($rel)
                } elseif ($kind -ceq 'A') {
                    $headFiles.Add($rel)
                    $diffEntries.Add(@{ status = 'A'; path = $rel })
                } else {
                    $baseFiles.Add($rel)
                    $diffEntries.Add(@{ status = 'D'; path = $rel })
                }
            }
        }
    }

    $sortedDiff = @($diffEntries.ToArray())
    if ($sortedDiff.Count -gt 1) {
        [Array]::Sort($sortedDiff, [Comparison[object]]{
            param($a, $b) [StringComparer]::Ordinal.Compare($a.path, $b.path)
        })
    }
    $headArr = [string[]]@($headFiles.ToArray()); [Array]::Sort($headArr, [StringComparer]::Ordinal)
    $baseArr = [string[]]@($baseFiles.ToArray()); [Array]::Sort($baseArr, [StringComparer]::Ordinal)
    return [ordered]@{
        diffEntries = $sortedDiff
        headFiles   = $headArr
        baseFiles   = $baseArr
    }
}

function Read-ReleaseGitBatch {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string[]]$Specs,
        [int]$MaxBytes = $ReleaseIntentMaxBytes,
        [string]$FailureMessage = 'Cannot read Git objects.'
    )
    if ($Specs.Count -eq 0) { return @() }
    $reader = Open-ReleaseGitBatchReader -Root $Root
    $completed = $false
    try {
        $entries = Read-ReleaseGitBatchObjects -Reader $reader -Specs $Specs -MaxBytes $MaxBytes
        $completed = $true
        Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero -FailureMessage $FailureMessage
        return @($entries)
    } finally {
        if (!$completed) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
    }
}

function Assert-ReleaseContractIdList {
    param(
        [AllowNull()][AllowEmptyCollection()]$Value,
        [Parameter(Mandatory)][string]$Context,
        [switch]$RequireNonEmpty,
        [AllowEmptyCollection()][string[]]$KnownContractIds
    )
    if ($null -eq $Value -or !($Value -is [Collections.IList])) {
        throw "$Context must be a JSON array of strings."
    }
    $knownSet = $null
    if ($PSBoundParameters.ContainsKey('KnownContractIds') -and $null -ne $KnownContractIds) {
        $knownSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($id in $KnownContractIds) {
            if (![string]::IsNullOrEmpty($id)) { $null = $knownSet.Add($id) }
        }
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $result = [Collections.Generic.List[string]]::new()
    foreach ($entry in $Value) {
        if ($entry -isnot [string]) {
            throw "$Context must contain only strings."
        }
        if ([string]::IsNullOrWhiteSpace($entry) -or
            $entry -cne $entry.Trim() -or
            $entry -match '[\p{Cc}\u0085\u2028\u2029]') {
            throw "$Context contains a blank or untrimmed contract ID."
        }
        if (!$seen.Add($entry)) {
            throw "$Context contains duplicate contract ID '$entry'."
        }
        if ($null -ne $knownSet -and !$knownSet.Contains($entry)) {
            throw "$Context references unrecognized contract ID '$entry'."
        }
        $result.Add($entry)
    }
    if ($RequireNonEmpty -and $result.Count -eq 0) {
        throw "$Context must be a non-empty array when present; omit 'contracts' when none apply."
    }
    return ,[string[]]@($result.ToArray())
}

function Assert-ReleaseIntentKnownContracts {
    param(
        [Parameter(Mandatory)]$Intent,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$KnownContractIds
    )
    if (!(Test-ReleaseProperty $Intent 'contracts') -or $null -eq $Intent.contracts) { return }
    $intentPath = if (Test-ReleaseProperty $Intent 'path') { [string]$Intent.path } else { '<inline>' }
    $null = Assert-ReleaseContractIdList -Value $Intent.contracts `
        -Context "Release intent '$intentPath' field 'contracts'" -RequireNonEmpty -KnownContractIds $KnownContractIds
}

function Assert-ReleaseIntentRecord {
    param(
        [AllowNull()]$Intent,
        [int]$PreviousMajor = -1,
        [string]$ExpectedResolvedVersion = '',
        [AllowEmptyCollection()][string[]]$KnownContractIds
    )
    if ($null -eq $Intent -or $Intent -is [string] -or $Intent -is [Collections.IList] -or
        !($Intent -is [Collections.IDictionary] -or $Intent -is [PSCustomObject])) {
        throw 'Release intent entry must be an object.'
    }
    $intentProps = if ($Intent -is [Collections.IDictionary]) { @($Intent.Keys) }
        else { @($Intent.PSObject.Properties.Name) }
    foreach ($propName in $intentProps) {
        if ($propName -cnotin $ReleaseIntentRecordAllowedKeys) {
            throw "Release intent contains unsupported field '$propName'."
        }
    }
    foreach ($reqProp in @('path', 'kind', 'rationale')) {
        if ($reqProp -cnotin $intentProps) {
            throw "Release intent is missing required field '$reqProp'."
        }
    }
    if ($Intent.path -isnot [string] -or $Intent.kind -isnot [string] -or $Intent.rationale -isnot [string]) {
        throw 'Release intent path, kind, and rationale must be strings.'
    }
    Assert-ReleaseIntentRelativePath -RelativePath $Intent.path
    $displayPath = $Intent.path
    $kind = $Intent.kind
    if ($kind -cnotin $ReleaseIntentAllowedKinds) {
        throw "Release intent '$displayPath' has invalid kind '$kind'; expected one of: $($ReleaseIntentAllowedKinds -join ', ')."
    }
    $rationale = $Intent.rationale
    if ([string]::IsNullOrWhiteSpace($rationale) -or
        $rationale -cne $rationale.Trim() -or
        $rationale -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F\u0080-\u009F\u2028\u2029]') {
        throw "Release intent '$displayPath' must provide a non-blank trimmed 'rationale' without control characters."
    }

    $hasSummary = $intentProps -ccontains 'summary'
    $summary = ''
    if ($kind -ceq 'compatible-contract') {
        if ($hasSummary) {
            throw "Release intent '$displayPath' with kind 'compatible-contract' must not declare 'summary'."
        }
    } else {
        if (!$hasSummary -or $Intent.summary -isnot [string] -or
            [string]::IsNullOrWhiteSpace($Intent.summary) -or
            $Intent.summary -cne $Intent.summary.Trim() -or
            $Intent.summary -match '[\p{Cc}\u0085\u2028\u2029]') {
            throw "Release intent '$displayPath' must provide a non-blank single-line trimmed 'summary'."
        }
        $summary = $Intent.summary
    }

    $hasTarget = $intentProps -ccontains 'targetVersion'
    $targetVersion = ''
    if ($kind -cin @('minor', 'compatible-contract')) {
        if ($hasTarget) {
            throw "Release intent '$displayPath' with kind '$kind' must not declare 'targetVersion'."
        }
    } elseif ($kind -ceq 'major') {
        if (!$hasTarget -or $Intent.targetVersion -isnot [string] -or
            $Intent.targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z') {
            throw "Release intent '$displayPath' with kind 'major' requires a canonical 'targetVersion' string ('X.0.0')."
        }
        $targetVersion = $Intent.targetVersion
        if ($ExpectedResolvedVersion -and $targetVersion -cne $ExpectedResolvedVersion) {
            throw "Release intent '$displayPath' targetVersion '$targetVersion' does not match resolved version '$ExpectedResolvedVersion'."
        }
    } elseif ($kind -ceq 'breaking') {
        if ($PreviousMajor -eq 0) {
            if ($hasTarget) {
                throw "Pre-1.0 Release intent '$displayPath' with kind 'breaking' must not declare 'targetVersion'."
            }
        } elseif ($PreviousMajor -gt 0) {
            if (!$hasTarget -or $Intent.targetVersion -isnot [string] -or
                $Intent.targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z' -or
                $Intent.targetVersion -ceq '1.0.0') {
                throw "Post-1.0 Release intent '$displayPath' with kind 'breaking' requires canonical targetVersion >= 2.0.0."
            }
            $targetVersion = $Intent.targetVersion
            if ($ExpectedResolvedVersion -and $targetVersion -cne $ExpectedResolvedVersion) {
                throw "Release intent '$displayPath' targetVersion '$targetVersion' does not match resolved version '$ExpectedResolvedVersion'."
            }
        } elseif ($hasTarget) {
            if ($Intent.targetVersion -isnot [string] -or
                $Intent.targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z' -or
                $Intent.targetVersion -ceq '1.0.0') {
                throw "Release intent '$displayPath' with kind 'breaking' declares invalid targetVersion."
            }
            $targetVersion = $Intent.targetVersion
        }
    }

    $hasContracts = $intentProps -ccontains 'contracts'
    $contracts = $null
    if ($kind -ceq 'compatible-contract' -and !$hasContracts) {
        throw "Release intent '$displayPath' with kind 'compatible-contract' requires a non-empty 'contracts' array."
    }
    if ($hasContracts) {
        $contractArgs = @{
            Value           = $Intent.contracts
            Context         = "Release intent '$displayPath' field 'contracts'"
            RequireNonEmpty = $true
        }
        if ($PSBoundParameters.ContainsKey('KnownContractIds') -and $null -ne $KnownContractIds) {
            $contractArgs.KnownContractIds = $KnownContractIds
        }
        $contracts = Assert-ReleaseContractIdList @contractArgs
    }

    $normalized = [ordered]@{
        path = $displayPath
        kind = $kind
    }
    if ($hasSummary) { $normalized.summary = $summary }
    $normalized.rationale = $rationale
    if ($hasTarget) { $normalized.targetVersion = $targetVersion }
    if ($hasContracts) { $normalized.contracts = $contracts }
    return $normalized
}

function Test-ReleaseIntentFilename {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$FileName
    )
    if ([string]::IsNullOrEmpty($FileName)) { return $false }
    if ($FileName -cnotmatch '^([0-9]{4})-([0-9]{2})-([0-9]{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.json\z') {
        return $false
    }
    $year = [int]$Matches[1]
    $month = [int]$Matches[2]
    $day = [int]$Matches[3]
    $parsed = [DateTime]::MinValue
    if (![DateTime]::TryParseExact(
        "$($Matches[1])-$($Matches[2])-$($Matches[3])",
        'yyyy-MM-dd',
        [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::None,
        [ref]$parsed)) {
        return $false
    }
    return ($parsed.Year -eq $year -and $parsed.Month -eq $month -and $parsed.Day -eq $day)
}

function Assert-ReleaseIntentRelativePath {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$RelativePath
    )
    if ([string]::IsNullOrEmpty($RelativePath) -or
        !$RelativePath.StartsWith($ReleaseIntentsDirectoryPrefix, [StringComparison]::Ordinal)) {
        throw "Release intent path '$RelativePath' must be directly under '$ReleaseIntentsDirectoryPrefix'."
    }
    $fileName = $RelativePath.Substring($ReleaseIntentsDirectoryPrefix.Length)
    if ($fileName.Contains('/') -or $fileName.Contains('\') -or !(Test-ReleaseIntentFilename -FileName $fileName)) {
        throw "Release intent path '$RelativePath' must use an ASCII lowercase kebab-case dated filename (YYYY-MM-DD-slug.json) directly under '$ReleaseIntentsDirectoryPrefix'."
    }
}

function Read-ReleaseIntent {
    [CmdletBinding(DefaultParameterSetName = 'Json')]
    param(
        [Parameter(Mandatory, ParameterSetName = 'Json')][AllowEmptyString()][string]$Json,
        [Parameter(Mandatory, ParameterSetName = 'Path')][string]$Path,
        [AllowEmptyString()][string]$RelativePath = '',
        [AllowEmptyCollection()][string[]]$KnownContractIds
    )
    $recordPath = $RelativePath
    if ($PSCmdlet.ParameterSetName -ceq 'Path') {
        if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
            throw "Release intent file '$Path' does not exist."
        }
        $fileName = [IO.Path]::GetFileName($Path)
        if ([string]::IsNullOrEmpty($recordPath)) {
            if (!(Test-ReleaseIntentFilename -FileName $fileName)) {
                throw "Release intent filename '$fileName' must be an ASCII lowercase kebab-case dated filename (YYYY-MM-DD-slug.json)."
            }
            $recordPath = $ReleaseIntentsDirectoryPrefix + $fileName
        } else {
            Assert-ReleaseIntentRelativePath -RelativePath $recordPath
            $expectedFileName = $recordPath.Substring($ReleaseIntentsDirectoryPrefix.Length)
            if ($fileName -cne $expectedFileName) {
                throw "Release intent file '$Path' does not match relative path '$recordPath'."
            }
        }
        $fileInfo = Get-Item -LiteralPath $Path
        if ($fileInfo.Length -gt $ReleaseIntentMaxBytes) {
            throw "Release intent '$recordPath' exceeds the $ReleaseIntentMaxBytes-byte size limit."
        }
        $bytes = [IO.File]::ReadAllBytes($Path)
        $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
        try {
            $rawJson = $utf8Strict.GetString($bytes)
        } catch {
            throw "Release intent '$recordPath' is not valid UTF-8: $($_.Exception.Message)"
        }
    } else {
        if (![string]::IsNullOrEmpty($recordPath)) {
            Assert-ReleaseIntentRelativePath -RelativePath $recordPath
        }
        $rawJson = $Json
        if ([Text.Encoding]::UTF8.GetByteCount($rawJson) -gt $ReleaseIntentMaxBytes) {
            throw "Release intent '$recordPath' exceeds the $ReleaseIntentMaxBytes-byte size limit."
        }
    }

    $displayPath = if ([string]::IsNullOrEmpty($recordPath)) { '<inline>' } else { $recordPath }
    if ([string]::IsNullOrWhiteSpace($rawJson)) {
        throw "Release intent '$displayPath' is empty."
    }

    $knownSet = $null
    if ($PSBoundParameters.ContainsKey('KnownContractIds') -and $null -ne $KnownContractIds) {
        $knownSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($id in $KnownContractIds) {
            if (![string]::IsNullOrEmpty($id)) { $null = $knownSet.Add($id) }
        }
    }

    $options = [Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 16
    $options.AllowTrailingCommas = $false
    $options.CommentHandling = [Text.Json.JsonCommentHandling]::Disallow

    $document = $null
    try {
        try {
            $document = [Text.Json.JsonDocument]::Parse($rawJson, $options)
        } catch {
            throw "Release intent '$displayPath' is not valid strict JSON: $($_.Exception.Message)"
        }

        $root = $document.RootElement
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
            throw "Release intent '$displayPath' must be a JSON object."
        }

        $props = [Collections.Generic.Dictionary[string, Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($prop in $root.EnumerateObject()) {
            if ($prop.Name -cnotin $ReleaseIntentAllowedKeys) {
                throw "Release intent '$displayPath' contains unsupported field '$($prop.Name)'."
            }
            if ($props.ContainsKey($prop.Name)) {
                throw "Release intent '$displayPath' contains duplicate JSON key '$($prop.Name)'."
            }
            $props[$prop.Name] = $prop.Value
        }

        if (!$props.ContainsKey('schemaVersion')) {
            throw "Release intent '$displayPath' is missing required integer field 'schemaVersion'."
        }
        $schemaElem = $props['schemaVersion']
        $schemaValue = 0
        if ($schemaElem.ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$schemaElem.TryGetInt32([ref]$schemaValue) -or
            $schemaValue -ne 1 -or
            $schemaElem.GetRawText() -cne '1') {
            throw "Release intent '$displayPath' must declare integer schemaVersion 1."
        }

        if (!$props.ContainsKey('kind') -or $props['kind'].ValueKind -ne [Text.Json.JsonValueKind]::String) {
            throw "Release intent '$displayPath' is missing required string field 'kind'."
        }
        $kind = $props['kind'].GetString()
        if ($kind -cnotin $ReleaseIntentAllowedKinds) {
            throw "Release intent '$displayPath' has invalid kind '$kind'; expected one of: $($ReleaseIntentAllowedKinds -join ', ')."
        }

        if (!$props.ContainsKey('rationale') -or $props['rationale'].ValueKind -ne [Text.Json.JsonValueKind]::String) {
            throw "Release intent '$displayPath' is missing required string field 'rationale'."
        }
        $rationale = $props['rationale'].GetString()
        if ([string]::IsNullOrWhiteSpace($rationale) -or
            $rationale -cne $rationale.Trim() -or
            $rationale -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F\u0080-\u009F\u2028\u2029]') {
            throw "Release intent '$displayPath' must provide a non-blank trimmed 'rationale' without control characters."
        }

        $hasSummary = $props.ContainsKey('summary')
        $summary = ''
        if ($kind -ceq 'compatible-contract') {
            if ($hasSummary) {
                throw "Release intent '$displayPath' with kind 'compatible-contract' must not declare 'summary'."
            }
        } else {
            if (!$hasSummary -or $props['summary'].ValueKind -ne [Text.Json.JsonValueKind]::String) {
                throw "Release intent '$displayPath' with kind '$kind' requires a string 'summary'."
            }
            $summary = $props['summary'].GetString()
            if ([string]::IsNullOrWhiteSpace($summary) -or
                $summary -cne $summary.Trim() -or
                $summary -match '[\p{Cc}\u0085\u2028\u2029]') {
                throw "Release intent '$displayPath' must provide a non-blank single-line trimmed 'summary'."
            }
        }

        $hasTargetVersion = $props.ContainsKey('targetVersion')
        $targetVersion = ''
        if ($kind -cin @('minor', 'compatible-contract')) {
            if ($hasTargetVersion) {
                throw "Release intent '$displayPath' with kind '$kind' must not declare 'targetVersion'."
            }
        } elseif ($kind -ceq 'major') {
            if (!$hasTargetVersion -or $props['targetVersion'].ValueKind -ne [Text.Json.JsonValueKind]::String) {
                throw "Release intent '$displayPath' with kind 'major' requires a canonical 'targetVersion' string ('X.0.0')."
            }
            $targetVersion = $props['targetVersion'].GetString()
            if ($targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z') {
                throw "Release intent '$displayPath' declares invalid targetVersion '$targetVersion'; expected canonical 'X.0.0' (X in 1..999999999)."
            }
        } elseif ($kind -ceq 'breaking') {
            if ($hasTargetVersion) {
                if ($props['targetVersion'].ValueKind -ne [Text.Json.JsonValueKind]::String) {
                    throw "Release intent '$displayPath' must declare 'targetVersion' as a canonical 'X.0.0' string when present."
                }
                $targetVersion = $props['targetVersion'].GetString()
                if ($targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z' -or $targetVersion -ceq '1.0.0') {
                    throw "Release intent '$displayPath' with kind 'breaking' declares invalid targetVersion '$targetVersion'; breaking intents omit targetVersion on 0.x and target X.0.0 (X >= 2) once >= 1.0.0."
                }
            }
        }

        $hasContracts = $props.ContainsKey('contracts')
        $contracts = [Collections.Generic.List[string]]::new()
        if ($kind -ceq 'compatible-contract' -and !$hasContracts) {
            throw "Release intent '$displayPath' with kind 'compatible-contract' requires a non-empty 'contracts' array."
        }
        if ($hasContracts) {
            $contractsElem = $props['contracts']
            if ($contractsElem.ValueKind -ne [Text.Json.JsonValueKind]::Array) {
                throw "Release intent '$displayPath' field 'contracts' must be a JSON array of strings."
            }
            $seenContracts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($entry in $contractsElem.EnumerateArray()) {
                if ($entry.ValueKind -ne [Text.Json.JsonValueKind]::String) {
                    throw "Release intent '$displayPath' field 'contracts' must contain only strings."
                }
                $contractId = $entry.GetString()
                if ([string]::IsNullOrWhiteSpace($contractId) -or
                    $contractId -cne $contractId.Trim() -or
                    $contractId -match '[\p{Cc}\u0085\u2028\u2029]') {
                    throw "Release intent '$displayPath' contains a blank or untrimmed contract ID in 'contracts'."
                }
                if (!$seenContracts.Add($contractId)) {
                    throw "Release intent '$displayPath' contains duplicate contract ID '$contractId' in 'contracts'."
                }
                if ($null -ne $knownSet -and !$knownSet.Contains($contractId)) {
                    throw "Release intent '$displayPath' references unrecognized contract ID '$contractId'."
                }
                $contracts.Add($contractId)
            }
            if ($contracts.Count -eq 0) {
                throw "Release intent '$displayPath' field 'contracts' must be a non-empty array when present; omit 'contracts' when none apply."
            }
        }

        $result = [ordered]@{
            schemaVersion = 1
            path          = $recordPath
            kind          = $kind
        }
        if ($hasSummary) { $result.summary = $summary }
        $result.rationale = $rationale
        if ($hasTargetVersion) { $result.targetVersion = $targetVersion }
        if ($hasContracts) { $result.contracts = [string[]]@($contracts.ToArray()) }
        return $result
    } finally {
        if ($null -ne $document) { $document.Dispose() }
    }
}

function Read-ReleaseGitBlobTexts {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][string[]]$RelativePaths
    )
    $texts = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    if ($RelativePaths.Count -eq 0) { return $texts }

    $specs = [string[]]@($RelativePaths | ForEach-Object { "${Revision}:$_" })
    $entries = @(Read-ReleaseGitBatch -Root $Root -Specs $specs -MaxBytes $ReleaseIntentMaxBytes `
        -FailureMessage "Cannot read Release intents at revision '$Revision'.")
    for ($i = 0; $i -lt $RelativePaths.Count; $i++) {
        $relPath = $RelativePaths[$i]
        $entry = $entries[$i]
        if ($entry.missing -or $entry.type -cne 'blob') {
            throw "Cannot read Release intent '$relPath' at revision '$Revision'."
        }
        $texts[$relPath] = $entry.text
    }
    return $texts
}

function Assert-ReleaseIntentsInTree {
    param(
        [Parameter(Mandatory)][string]$Root,
        [AllowEmptyString()][string]$Revision = '',
        [AllowEmptyCollection()][string[]]$KnownContractIds
    )
    $hasKnown = $PSBoundParameters.ContainsKey('KnownContractIds') -and $null -ne $KnownContractIds
    $intents = [Collections.Generic.List[object]]::new()

    if (![string]::IsNullOrEmpty($Revision)) {
        $reader = Open-ReleaseGitBatchReader -Root $Root
        $completed = $false
        try {
            $revObjs = Read-ReleaseGitBatchObjects -Reader $reader -Specs @("${Revision}^{commit}")
            if ($revObjs[0].missing -or $revObjs[0].type -cne 'commit') {
                throw 'Cannot read release intent history from Git. Fetch full history and verify the requested revisions.'
            }
            $sortedPaths = Read-ReleaseGitTreePaths -Reader $reader -RootTreeSpec "${Revision}:eng/release-intents" -Prefix 'eng/release-intents' -AllowMissingRoot
            foreach ($relPath in $sortedPaths) {
                Assert-ReleaseIntentRelativePath -RelativePath $relPath
            }
            if ($sortedPaths.Count -gt 0) {
                $blobSpecs = [string[]]@($sortedPaths | ForEach-Object { "${Revision}:$_" })
                $blobObjs = Read-ReleaseGitBatchObjects -Reader $reader -Specs $blobSpecs -MaxBytes $ReleaseIntentMaxBytes
                for ($i = 0; $i -lt $sortedPaths.Count; $i++) {
                    $relPath = $sortedPaths[$i]
                    $entry = $blobObjs[$i]
                    if ($entry.missing -or $entry.type -cne 'blob') {
                        throw "Cannot read Release intent '$relPath' at revision '$Revision'."
                    }
                    $readArgs = @{ Json = $entry.text; RelativePath = $relPath }
                    if ($hasKnown) { $readArgs.KnownContractIds = $KnownContractIds }
                    $intents.Add((Read-ReleaseIntent @readArgs))
                }
            }
            $completed = $true
            Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero -FailureMessage "Cannot read Release intents at revision '$Revision'."
        } finally {
            if (!$completed) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
        }
        return @($intents.ToArray())
    }

    $intentsDir = Join-Path $Root 'eng\release-intents'
    if (!(Test-Path -LiteralPath $intentsDir -PathType Container)) {
        return @()
    }
    $files = @(Get-ChildItem -LiteralPath $intentsDir -File -Recurse -Force)
    $entries = @($files | ForEach-Object {
        @{
            fullPath     = $_.FullName
            relativePath = [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
        }
    })
    if ($entries.Count -gt 1) {
        [Array]::Sort($entries, [Comparison[object]]{
            param($a, $b)
            [StringComparer]::Ordinal.Compare($a.relativePath, $b.relativePath)
        })
    }
    foreach ($entry in $entries) {
        Assert-ReleaseIntentRelativePath -RelativePath $entry.relativePath
        $readArgs = @{ Path = $entry.fullPath; RelativePath = $entry.relativePath }
        if ($hasKnown) { $readArgs.KnownContractIds = $KnownContractIds }
        $intents.Add((Read-ReleaseIntent @readArgs))
    }
    return @($intents.ToArray())
}

function Get-AddedReleaseIntents {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$BaseRevision,
        [Parameter(Mandatory)][string]$HeadRevision,
        [AllowEmptyCollection()][string[]]$KnownContractIds
    )
    $hasKnown = $PSBoundParameters.ContainsKey('KnownContractIds') -and $null -ne $KnownContractIds
    $paths = @(Invoke-ReleaseGitLines -Root $Root -Arguments @(
        'diff', '--name-only', '--diff-filter=A', '--no-renames', $BaseRevision, $HeadRevision, '--', $ReleaseIntentsDirectoryPrefix
    ))
    $sortedPaths = @($paths | Where-Object { ![string]::IsNullOrEmpty($_) })
    [Array]::Sort($sortedPaths, [StringComparer]::Ordinal)
    foreach ($relPath in $sortedPaths) {
        Assert-ReleaseIntentRelativePath -RelativePath $relPath
    }
    if ($sortedPaths.Count -eq 0) { return @() }
    $blobTexts = Read-ReleaseGitBlobTexts -Root $Root -Revision $HeadRevision -RelativePaths $sortedPaths
    $intents = [Collections.Generic.List[object]]::new()
    foreach ($relPath in $sortedPaths) {
        $readArgs = @{ Json = $blobTexts[$relPath]; RelativePath = $relPath }
        if ($hasKnown) { $readArgs.KnownContractIds = $KnownContractIds }
        $intents.Add((Read-ReleaseIntent @readArgs))
    }
    return @($intents.ToArray())
}

function Step-ReleasePatchVersion([string]$Version) {
    Assert-ReleaseVersion $Version
    $parts = $Version.Split('.')
    if ([int]$parts[2] -eq 999999999) {
        throw 'Patch version space exhausted; an owner-reviewed version policy change is required.'
    }
    return "$($parts[0]).$($parts[1]).$([int]$parts[2] + 1)"
}

function Resolve-ReleaseVersionDecision {
    param(
        [Parameter(Mandatory)][string]$InitialVersion,
        [AllowEmptyString()][string]$LastVersion = '',
        [AllowEmptyCollection()][object[]]$Intents = @(),
        [AllowEmptyCollection()][string[]]$ReservedVersions = @(),
        [AllowEmptyCollection()][string[]]$ChangedContracts = @()
    )
    Assert-ReleaseVersion $InitialVersion
    $normalizedContracts = [string[]]@($ChangedContracts | Where-Object { $null -ne $_ })

    if ([string]::IsNullOrEmpty($LastVersion)) {
        $resolved = $InitialVersion
        while ($resolved -cin $ReservedVersions) {
            $resolved = Step-ReleasePatchVersion $resolved
        }
        return [ordered]@{
            previousVersion  = ''
            resolvedVersion  = $resolved
            bump             = 'initial'
            intents          = @()
            changedContracts = $normalizedContracts
        }
    }

    Assert-ReleaseVersion $LastVersion
    $parts = $LastVersion.Split('.')
    $major = [int]$parts[0]
    $minor = [int]$parts[1]
    $isPreOne = ($major -eq 0)

    $bumpRank = 1 # 1=patch, 2=minor, 3=major
    $decisionIntents = [Collections.Generic.List[object]]::new()
    $majorTargets = [Collections.Generic.List[string]]::new()
    $seenMajorTargets = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

    foreach ($intent in @($Intents)) {
        if ($null -eq $intent) { throw 'Release intent entry cannot be null.' }
        if (!(Test-ReleaseProperty $intent 'kind') -or !(Test-ReleaseProperty $intent 'rationale')) {
            throw 'Release intent entry is missing required fields.'
        }
        $intentPath = if (Test-ReleaseProperty $intent 'path') { [string]$intent.path } else { '' }
        $kind = [string]$intent.kind
        $rationale = [string]$intent.rationale
        if ($kind -cnotin $ReleaseIntentAllowedKinds) {
            throw "Release intent '$intentPath' has unsupported kind '$kind'."
        }

        $hasSummary = (Test-ReleaseProperty $intent 'summary') -and $null -ne $intent.summary
        $hasTarget = (Test-ReleaseProperty $intent 'targetVersion') -and $null -ne $intent.targetVersion
        $hasContracts = Test-ReleaseProperty $intent 'contracts'
        $targetVersion = if ($hasTarget) { [string]$intent.targetVersion } else { '' }
        $contracts = $null
        if ($hasContracts) {
            $contracts = Assert-ReleaseContractIdList -Value $intent.contracts `
                -Context "Release intent '$intentPath' field 'contracts'" -RequireNonEmpty
        } elseif ($kind -ceq 'compatible-contract') {
            throw "Release intent '$intentPath' with kind 'compatible-contract' requires a non-empty 'contracts' array."
        }

        if ($kind -ceq 'compatible-contract') {
            if ($hasTarget) {
                throw "Release intent '$intentPath' with kind 'compatible-contract' must not declare targetVersion."
            }
        } elseif ($kind -ceq 'minor') {
            if ($hasTarget) {
                throw "Release intent '$intentPath' with kind 'minor' must not declare targetVersion."
            }
            if ($bumpRank -lt 2) { $bumpRank = 2 }
        } elseif ($kind -ceq 'breaking') {
            if ($isPreOne) {
                if ($hasTarget) {
                    throw "Pre-1.0 Release intent '$intentPath' with kind 'breaking' resolves to minor and must not declare targetVersion."
                }
                if ($bumpRank -lt 2) { $bumpRank = 2 }
            } else {
                if (!$hasTarget -or $targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z') {
                    throw "Release intent '$intentPath' with kind 'breaking' resolves to major from $LastVersion and requires canonical targetVersion."
                }
                if ($seenMajorTargets.Add($targetVersion)) { $majorTargets.Add($targetVersion) }
                $bumpRank = 3
            }
        } elseif ($kind -ceq 'major') {
            if (!$hasTarget -or $targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z') {
                throw "Release intent '$intentPath' with kind 'major' requires canonical targetVersion."
            }
            if ($seenMajorTargets.Add($targetVersion)) { $majorTargets.Add($targetVersion) }
            $bumpRank = 3
        }

        $record = [ordered]@{
            path = $intentPath
            kind = $kind
        }
        if ($hasSummary) { $record.summary = [string]$intent.summary }
        $record.rationale = $rationale
        if ($hasTarget) { $record.targetVersion = $targetVersion }
        if ($hasContracts) { $record.contracts = $contracts }
        $decisionIntents.Add($record)
    }

    $bump = switch ($bumpRank) {
        3 { 'major' }
        2 { 'minor' }
        default { 'patch' }
    }

    if ($bump -ceq 'major') {
        if ($major -eq 999999999) {
            throw 'Major version space exhausted; an owner-reviewed version policy change is required.'
        }
        $expectedTarget = "$($major + 1).0.0"
        if ($majorTargets.Count -gt 1) {
            throw "Conflicting targetVersion values across major-resolving Release intents: $($majorTargets -join ', ')."
        }
        if ($majorTargets.Count -ne 1 -or $majorTargets[0] -cne $expectedTarget) {
            $declared = if ($majorTargets.Count -gt 0) { $majorTargets[0] } else { '' }
            throw "Release intent targetVersion '$declared' does not match expected next major version '$expectedTarget' from $LastVersion."
        }
        $resolved = $expectedTarget
        if ($resolved -cin $ReservedVersions) {
            throw "Explicit major targetVersion '$resolved' (tag 'v$resolved') is already reserved; inspect the failed milestone release before proceeding."
        }
    } elseif ($bump -ceq 'minor') {
        if ($minor -eq 999999999) {
            throw 'Minor version space exhausted; an owner-reviewed version policy change is required.'
        }
        $resolved = "$major.$($minor + 1).0"
        while ($resolved -cin $ReservedVersions) {
            $resolved = Step-ReleasePatchVersion $resolved
        }
    } else {
        $resolved = Step-ReleasePatchVersion $LastVersion
        while ($resolved -cin $ReservedVersions) {
            $resolved = Step-ReleasePatchVersion $resolved
        }
    }

    return [ordered]@{
        previousVersion  = $LastVersion
        resolvedVersion  = $resolved
        bump             = $bump
        intents          = @($decisionIntents.ToArray())
        changedContracts = $normalizedContracts
    }
}
