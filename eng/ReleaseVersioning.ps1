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
$ReleaseIntentAllowedKinds = @('minor', 'breaking', 'major', 'compatible-contract')
$ReleaseIntentMaxBytes = 65536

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
            if ($kind -ceq 'compatible-contract' -and $contracts.Count -eq 0) {
                throw "Release intent '$displayPath' with kind 'compatible-contract' requires at least one contract ID in 'contracts'."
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

function Invoke-ReleaseVersioningGitLines {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string[]]$Arguments
    )
    $gitExeVar = Get-Variable -Name ReleaseGitExe -ErrorAction SilentlyContinue
    $gitExe = if ($null -ne $gitExeVar -and ![string]::IsNullOrEmpty([string]$gitExeVar.Value)) {
        [string]$gitExeVar.Value
    } else {
        (Get-Command git -CommandType Application | Select-Object -First 1).Source
    }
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
        $result = $output.GetAwaiter().GetResult()
        $errorOutput = $errors.GetAwaiter().GetResult()
        if ($errorOutput) { [Console]::Error.Write($errorOutput) }
        if ($process.ExitCode -ne 0) {
            throw 'Cannot read release intent history from Git. Fetch full history and verify the requested revisions.'
        }
        if ($result.Length) {
            $lines = @($result -split '\r\n|\n|\r')
            if ($lines[-1] -ceq '') { return $lines[0..($lines.Count - 2)] }
            return $lines
        }
        return @()
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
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

    $gitExeVar = Get-Variable -Name ReleaseGitExe -ErrorAction SilentlyContinue
    $gitExe = if ($null -ne $gitExeVar -and ![string]::IsNullOrEmpty([string]$gitExeVar.Value)) {
        [string]$gitExeVar.Value
    } else {
        (Get-Command git -CommandType Application | Select-Object -First 1).Source
    }
    $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
    $chunkSize = 25
    for ($startIdx = 0; $startIdx -lt $RelativePaths.Count; $startIdx += $chunkSize) {
        $endIdx = [Math]::Min($startIdx + $chunkSize - 1, $RelativePaths.Count - 1)
        $batchPaths = @($RelativePaths[$startIdx..$endIdx])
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
        $errors = $process.StandardError.ReadToEndAsync()
        try {
            # Write LF-delimited object specs explicitly in bounded chunks so Windows CRLF or pipe buffers never stall.
            $specLines = ($batchPaths | ForEach-Object { "${Revision}:$_" }) -join "`n"
            $specBytes = [Text.Encoding]::UTF8.GetBytes($specLines + "`n")
            $process.StandardInput.BaseStream.Write($specBytes, 0, $specBytes.Length)
            $process.StandardInput.BaseStream.Flush()
            $process.StandardInput.Close()

            $stdout = $process.StandardOutput.BaseStream
            foreach ($relPath in $batchPaths) {
                $headerBuf = [IO.MemoryStream]::new()
                try {
                    while ($true) {
                        $b = $stdout.ReadByte()
                        if ($b -lt 0) { throw "Unexpected EOF reading Release intent '$relPath' at revision '$Revision'." }
                        if ($b -eq 10) { break }
                        if ($b -ne 13) { $headerBuf.WriteByte([byte]$b) }
                    }
                    $header = [Text.Encoding]::ASCII.GetString($headerBuf.ToArray())
                } finally { $headerBuf.Dispose() }

                if ($header -cnotmatch '^[0-9a-f]{40} blob ([0-9]+)\z') {
                    throw "Cannot read Release intent '$relPath' at revision '$Revision'."
                }
                $size = [long]$Matches[1]
                if ($size -gt $ReleaseIntentMaxBytes) {
                    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
                    throw "Release intent '$relPath' exceeds the $ReleaseIntentMaxBytes-byte size limit."
                }
                $blobBytes = New-Object byte[] ([int]$size)
                $offset = 0
                while ($offset -lt $size) {
                    $read = $stdout.Read($blobBytes, $offset, [int]($size - $offset))
                    if ($read -le 0) { throw "Unexpected EOF reading bytes of Release intent '$relPath' at revision '$Revision'." }
                    $offset += $read
                }
                $lf = $stdout.ReadByte()
                if ($lf -ne 10) { throw "Unexpected delimiter reading Release intent '$relPath' at revision '$Revision'." }
                try {
                    $texts[$relPath] = $utf8Strict.GetString($blobBytes)
                } catch {
                    throw "Release intent '$relPath' at revision '$Revision' is not valid UTF-8: $($_.Exception.Message)"
                }
            }
            $process.WaitForExit()
            $errorOutput = $errors.GetAwaiter().GetResult()
            if ($errorOutput) { [Console]::Error.Write($errorOutput) }
            if ($process.ExitCode -ne 0) {
                throw "Cannot read Release intents at revision '$Revision'."
            }
        } finally {
            if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
            $process.Dispose()
        }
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
        $paths = @(Invoke-ReleaseVersioningGitLines -Root $Root -Arguments @('ls-tree', '-r', '--name-only', $Revision, '--', $ReleaseIntentsDirectoryPrefix))
        $sortedPaths = @($paths | Where-Object { ![string]::IsNullOrEmpty($_) })
        [Array]::Sort($sortedPaths, [StringComparer]::Ordinal)
        foreach ($relPath in $sortedPaths) {
            Assert-ReleaseIntentRelativePath -RelativePath $relPath
        }
        if ($sortedPaths.Count -eq 0) { return @() }
        $blobTexts = Read-ReleaseGitBlobTexts -Root $Root -Revision $Revision -RelativePaths $sortedPaths
        foreach ($relPath in $sortedPaths) {
            $readArgs = @{ Json = $blobTexts[$relPath]; RelativePath = $relPath }
            if ($hasKnown) { $readArgs.KnownContractIds = $KnownContractIds }
            $intents.Add((Read-ReleaseIntent @readArgs))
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
    $paths = @(Invoke-ReleaseVersioningGitLines -Root $Root -Arguments @(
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

function Test-ReleaseIntentProperty($Object, [string]$Name) {
    if ($null -eq $Object) { return $false }
    if ($Object -is [Collections.IDictionary]) { return $Object.Contains($Name) }
    return ($Object.PSObject.Properties.Name -ccontains $Name)
}

function Assert-CanonicalReleaseVersion([string]$Version) {
    if ($Version -cnotmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z') {
        throw 'Release versions must be canonical stable major.minor.patch, each component at most 999999999.'
    }
}

function Step-ReleasePatchVersion([string]$Version) {
    Assert-CanonicalReleaseVersion $Version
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
    Assert-CanonicalReleaseVersion $InitialVersion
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

    Assert-CanonicalReleaseVersion $LastVersion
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
        if (!(Test-ReleaseIntentProperty $intent 'kind') -or !(Test-ReleaseIntentProperty $intent 'rationale')) {
            throw 'Release intent entry is missing required fields.'
        }
        $intentPath = if (Test-ReleaseIntentProperty $intent 'path') { [string]$intent.path } else { '' }
        $kind = [string]$intent.kind
        $rationale = [string]$intent.rationale
        if ($kind -cnotin $ReleaseIntentAllowedKinds) {
            throw "Release intent '$intentPath' has unsupported kind '$kind'."
        }

        $hasSummary = (Test-ReleaseIntentProperty $intent 'summary') -and $null -ne $intent.summary
        $hasTarget = (Test-ReleaseIntentProperty $intent 'targetVersion') -and $null -ne $intent.targetVersion
        $hasContracts = (Test-ReleaseIntentProperty $intent 'contracts') -and $null -ne $intent.contracts
        $targetVersion = if ($hasTarget) { [string]$intent.targetVersion } else { '' }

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
        if ($hasContracts) { $record.contracts = [string[]]@($intent.contracts) }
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
