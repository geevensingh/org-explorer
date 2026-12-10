$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$_verPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ReleaseVersioning.ps1'))
if ($script:OrgExplorerLoadedScripts['ReleaseVersioning.ps1'] -cne $_verPath) { . $_verPath }

$CompatibilityContractsManifestRelativePath = 'eng/compatibility-contracts.json'
$CompatibilityContractsManifestMaxBytes = 65536

function Read-CompatibilityContractsGitBlob {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][string]$RelativePath,
        [switch]$AllowMissing
    )
    $entries = @(Read-ReleaseGitBatch -Root $Root -Specs @(
        "${Revision}^{commit}",
        "${Revision}:${RelativePath}"
    ) -MaxBytes $CompatibilityContractsManifestMaxBytes `
      -FailureMessage 'Cannot read Git objects for compatibility contracts.')
    if ($entries[0].missing -or $entries[0].type -cne 'commit') {
        throw "Cannot resolve Git commit '$Revision' while reading '$RelativePath'. Fetch full history (fetch-depth: 0)."
    }
    if ($entries[1].missing) {
        if ($AllowMissing) { return $null }
        throw "Required file '$RelativePath' is missing at revision '$Revision'."
    }
    if ($entries[1].type -cne 'blob') {
        throw "Cannot read '$RelativePath' as a blob at revision '$Revision'."
    }
    return $entries[1].text
}

function Assert-NoDuplicateJsonKeys {
    param(
        [Parameter(Mandatory)][Text.Json.JsonElement]$Element,
        [Parameter(Mandatory)][string]$Context
    )
    if ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Object) {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($prop in $Element.EnumerateObject()) {
            if (!$seen.Add($prop.Name)) {
                throw "$Context contains duplicate JSON key '$($prop.Name)'."
            }
            Assert-NoDuplicateJsonKeys -Element $prop.Value -Context $Context
        }
    } elseif ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Array) {
        foreach ($item in $Element.EnumerateArray()) {
            Assert-NoDuplicateJsonKeys -Element $item -Context $Context
        }
    }
}

function ConvertFrom-StrictJsonElement {
    param(
        [Parameter(Mandatory)][Text.Json.JsonElement]$Element
    )
    switch ($Element.ValueKind) {
        ([Text.Json.JsonValueKind]::Object) {
            $map = [ordered]@{}
            $props = @($Element.EnumerateObject())
            if ($props.Count -gt 1) {
                [Array]::Sort($props, [Comparison[object]]{
                    param($a, $b) [StringComparer]::Ordinal.Compare($a.Name, $b.Name)
                })
            }
            foreach ($prop in $props) {
                $map[$prop.Name] = ConvertFrom-StrictJsonElement -Element $prop.Value
            }
            return $map
        }
        ([Text.Json.JsonValueKind]::Array) {
            $list = [Collections.Generic.List[object]]::new()
            foreach ($item in $Element.EnumerateArray()) {
                $list.Add((ConvertFrom-StrictJsonElement -Element $item))
            }
            return ,@($list.ToArray())
        }
        ([Text.Json.JsonValueKind]::String) { return $Element.GetString() }
        ([Text.Json.JsonValueKind]::Number) {
            $i32 = 0
            if ($Element.TryGetInt32([ref]$i32)) { return $i32 }
            $i64 = [long]0
            if ($Element.TryGetInt64([ref]$i64)) { return $i64 }
            return $Element.GetDecimal()
        }
        ([Text.Json.JsonValueKind]::True) { return $true }
        ([Text.Json.JsonValueKind]::False) { return $false }
        ([Text.Json.JsonValueKind]::Null) { return $null }
        default { throw "Unsupported JSON value kind '$($Element.ValueKind)'." }
    }
}

function Write-CanonicalJsonValue {
    param(
        [Parameter(Mandatory)][Text.Json.Utf8JsonWriter]$Writer,
        $Value
    )
    if ($null -eq $Value) {
        $Writer.WriteNullValue()
        return
    }
    if ($Value -is [Text.Json.JsonElement]) {
        switch ($Value.ValueKind) {
            ([Text.Json.JsonValueKind]::Object) {
                $Writer.WriteStartObject()
                $props = @($Value.EnumerateObject())
                if ($props.Count -gt 1) {
                    [Array]::Sort($props, [Comparison[object]]{
                        param($a, $b) [StringComparer]::Ordinal.Compare($a.Name, $b.Name)
                    })
                }
                foreach ($prop in $props) {
                    $Writer.WritePropertyName($prop.Name)
                    Write-CanonicalJsonValue -Writer $Writer -Value $prop.Value
                }
                $Writer.WriteEndObject()
            }
            ([Text.Json.JsonValueKind]::Array) {
                $Writer.WriteStartArray()
                foreach ($item in $Value.EnumerateArray()) {
                    Write-CanonicalJsonValue -Writer $Writer -Value $item
                }
                $Writer.WriteEndArray()
            }
            ([Text.Json.JsonValueKind]::String) { $Writer.WriteStringValue($Value.GetString()) }
            ([Text.Json.JsonValueKind]::Number) {
                $i64 = [long]0
                if ($Value.TryGetInt64([ref]$i64) -and $Value.GetRawText() -ceq $i64.ToString([Globalization.CultureInfo]::InvariantCulture)) {
                    $Writer.WriteNumberValue($i64)
                } else {
                    $Writer.WriteRawValue($Value.GetRawText(), $true)
                }
            }
            ([Text.Json.JsonValueKind]::True) { $Writer.WriteBooleanValue($true) }
            ([Text.Json.JsonValueKind]::False) { $Writer.WriteBooleanValue($false) }
            ([Text.Json.JsonValueKind]::Null) { $Writer.WriteNullValue() }
            default { throw "Unsupported JSON value kind '$($Value.ValueKind)'." }
        }
        return
    }
    if ($Value -is [Collections.IDictionary]) {
        $Writer.WriteStartObject()
        $keys = [string[]]@($Value.get_Keys())
        [Array]::Sort($keys, [StringComparer]::Ordinal)
        foreach ($key in $keys) {
            $Writer.WritePropertyName($key)
            Write-CanonicalJsonValue -Writer $Writer -Value $Value[$key]
        }
        $Writer.WriteEndObject()
        return
    }
    if ($Value -is [string]) {
        $Writer.WriteStringValue($Value)
        return
    }
    if ($Value -is [bool]) {
        $Writer.WriteBooleanValue($Value)
        return
    }
    if ($Value -is [int] -or $Value -is [long]) {
        $Writer.WriteNumberValue([long]$Value)
        return
    }
    if ($Value -is [decimal]) {
        $Writer.WriteNumberValue($Value)
        return
    }
    if ($Value -is [Collections.IEnumerable]) {
        $Writer.WriteStartArray()
        foreach ($item in $Value) {
            Write-CanonicalJsonValue -Writer $Writer -Value $item
        }
        $Writer.WriteEndArray()
        return
    }
    throw "Unsupported contract value type '$($Value.GetType().FullName)'."
}

function ConvertTo-CanonicalContractJson {
    param($Value)
    $ms = [IO.MemoryStream]::new()
    try {
        $writer = [Text.Json.Utf8JsonWriter]::new($ms)
        try {
            Write-CanonicalJsonValue -Writer $writer -Value $Value
            $writer.Flush()
        } finally { $writer.Dispose() }
        return [Text.Encoding]::UTF8.GetString($ms.ToArray())
    } finally { $ms.Dispose() }
}

function Read-CompatibilityContractsManifest {
    [CmdletBinding(DefaultParameterSetName = 'Path')]
    param(
        [Parameter(Mandatory, ParameterSetName = 'Path')][string]$Path,
        [Parameter(Mandatory, ParameterSetName = 'Json')][AllowEmptyString()][string]$Json,
        [Parameter(Mandatory, ParameterSetName = 'Revision')][string]$Root,
        [Parameter(Mandatory, ParameterSetName = 'Revision')][string]$Revision,
        [Parameter(ParameterSetName = 'Revision')][switch]$AllowMissing
    )
    $displayPath = $CompatibilityContractsManifestRelativePath
    if ($PSCmdlet.ParameterSetName -ceq 'Path') {
        $displayPath = $Path
        if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
            throw "Compatibility contract manifest '$Path' does not exist."
        }
        $fileInfo = Get-Item -LiteralPath $Path
        if ($fileInfo.Length -gt $CompatibilityContractsManifestMaxBytes) {
            throw "Compatibility contract manifest '$Path' exceeds the $CompatibilityContractsManifestMaxBytes-byte size limit."
        }
        $bytes = [IO.File]::ReadAllBytes($Path)
        $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
        try {
            $rawJson = $utf8Strict.GetString($bytes)
        } catch {
            throw "Compatibility contract manifest '$Path' is not valid UTF-8: $($_.Exception.Message)"
        }
    } elseif ($PSCmdlet.ParameterSetName -ceq 'Revision') {
        $displayPath = "${Revision}:${CompatibilityContractsManifestRelativePath}"
        $rawJson = Read-CompatibilityContractsGitBlob -Root $Root -Revision $Revision `
            -RelativePath $CompatibilityContractsManifestRelativePath -AllowMissing:$AllowMissing
        if ($null -eq $rawJson) { return $null }
    } else {
        $displayPath = '<inline>'
        $rawJson = $Json
        if ([Text.Encoding]::UTF8.GetByteCount($rawJson) -gt $CompatibilityContractsManifestMaxBytes) {
            throw "Compatibility contract manifest '$displayPath' exceeds the $CompatibilityContractsManifestMaxBytes-byte size limit."
        }
    }

    if ([string]::IsNullOrWhiteSpace($rawJson)) {
        throw "Compatibility contract manifest '$displayPath' is empty."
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
            throw "Compatibility contract manifest '$displayPath' is not valid strict JSON: $($_.Exception.Message)"
        }

        $jsonRoot = $document.RootElement
        if ($jsonRoot.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
            throw "Compatibility contract manifest '$displayPath' must be a JSON object."
        }
        Assert-NoDuplicateJsonKeys -Element $jsonRoot -Context "Compatibility contract manifest '$displayPath'"

        $topProps = [Collections.Generic.Dictionary[string, Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($prop in $jsonRoot.EnumerateObject()) {
            if ($prop.Name -cnotin @('schemaVersion', 'contracts')) {
                throw "Compatibility contract manifest '$displayPath' contains unsupported top-level field '$($prop.Name)'."
            }
            $topProps[$prop.Name] = $prop.Value
        }
        if (!$topProps.ContainsKey('schemaVersion')) {
            throw "Compatibility contract manifest '$displayPath' is missing required integer field 'schemaVersion'."
        }
        $schemaElem = $topProps['schemaVersion']
        $schemaVal = 0
        if ($schemaElem.ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$schemaElem.TryGetInt32([ref]$schemaVal) -or
            $schemaVal -ne 1 -or
            $schemaElem.GetRawText() -cne '1') {
            throw "Compatibility contract manifest '$displayPath' must declare integer schemaVersion 1."
        }
        if (!$topProps.ContainsKey('contracts') -or $topProps['contracts'].ValueKind -ne [Text.Json.JsonValueKind]::Object) {
            throw "Compatibility contract manifest '$displayPath' is missing required object field 'contracts'."
        }

        $contractProps = @($topProps['contracts'].EnumerateObject())
        if ($contractProps.Count -gt 1) {
            [Array]::Sort($contractProps, [Comparison[object]]{
                param($a, $b) [StringComparer]::Ordinal.Compare($a.Name, $b.Name)
            })
        }

        $contractIds = [Collections.Generic.List[string]]::new()
        $contracts = [ordered]@{}
        $canonical = [ordered]@{}
        foreach ($prop in $contractProps) {
            $id = $prop.Name
            if ([string]::IsNullOrWhiteSpace($id) -or
                $id -cne $id.Trim() -or
                $id -match '[\p{Cc}\u0085\u2028\u2029]') {
                throw "Compatibility contract manifest '$displayPath' declares an invalid contract ID '$id'."
            }
            if ($prop.Value.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
                throw "Compatibility contract '$id' in '$displayPath' must be a JSON object."
            }
            $contractIds.Add($id)
            $contracts[$id] = ConvertFrom-StrictJsonElement -Element $prop.Value
            $canonical[$id] = ConvertTo-CanonicalContractJson -Value $prop.Value
        }

        return [ordered]@{
            schemaVersion = 1
            contractIds   = [string[]]@($contractIds.ToArray())
            contracts     = $contracts
            canonical     = $canonical
        }
    } finally {
        if ($null -ne $document) { $document.Dispose() }
    }
}

function Read-ContractSourceText {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$RelativePath
    )
    $fullPath = Join-Path $Root ($RelativePath.Replace('/', '\'))
    if (!(Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        throw "Live Compatibility contract source file '$RelativePath' is missing."
    }
    $bytes = [IO.File]::ReadAllBytes($fullPath)
    $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
    try {
        return $utf8Strict.GetString($bytes)
    } catch {
        throw "Live Compatibility contract source file '$RelativePath' is not valid UTF-8: $($_.Exception.Message)"
    }
}

function Get-SingleRegexIntCapture {
    param(
        [Parameter(Mandatory)][string]$Text,
        [Parameter(Mandatory)][string]$Pattern,
        [Parameter(Mandatory)][string]$Description
    )
    $matches = [regex]::Matches($Text, $Pattern)
    if ($matches.Count -eq 0) {
        throw "Could not extract $Description from live source."
    }
    $values = [Collections.Generic.HashSet[int]]::new()
    foreach ($m in $matches) {
        $parsed = 0
        if (![int]::TryParse($m.Groups[1].Value, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
            throw "Extracted non-integer value '$($m.Groups[1].Value)' for $Description."
        }
        $null = $values.Add($parsed)
    }
    if ($values.Count -ne 1) {
        throw "Inconsistent values found for $Description ($((@($values) | Sort-Object) -join ', '))."
    }
    return @($values)[0]
}

function Get-SingleRegexStringCapture {
    param(
        [Parameter(Mandatory)][string]$Text,
        [Parameter(Mandatory)][string]$Pattern,
        [Parameter(Mandatory)][string]$Description
    )
    $matches = [regex]::Matches($Text, $Pattern)
    if ($matches.Count -eq 0) {
        throw "Could not extract $Description from live source."
    }
    $values = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($m in $matches) {
        $null = $values.Add($m.Groups[1].Value)
    }
    if ($values.Count -ne 1) {
        throw "Inconsistent values found for $Description ($((@($values) | Sort-Object) -join ', '))."
    }
    return @($values)[0]
}

function Parse-CSharpIntPatternVersions {
    param(
        [Parameter(Mandatory)][string]$Expression,
        [Parameter(Mandatory)][string]$Description
    )
    $parts = @($Expression -split '\s+or\s+')
    $versions = [Collections.Generic.HashSet[int]]::new()
    foreach ($part in $parts) {
        $trimmed = $part.Trim()
        $parsed = 0
        if (![int]::TryParse($trimmed, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
            throw "Cannot parse version token '$trimmed' in $Description."
        }
        $null = $versions.Add($parsed)
    }
    if ($versions.Count -eq 0) {
        throw "No versions extracted for $Description."
    }
    $arr = [int[]]@($versions)
    [Array]::Sort($arr)
    return $arr
}

function Get-LiveCompatibilityContracts {
    param(
        [Parameter(Mandatory)][string]$Root
    )
    # 1. workspace.sqlite
    $compatCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.Compatibility.cs'
    $validationCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.Validation.cs'
    $localSqliteCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.LocalSqlite.cs'
    $syncCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.Synchronization.cs'
    $favoritesCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.Favorites.cs'

    $compatSupported = Get-SingleRegexIntCapture -Text $compatCs `
        -Pattern 'public\s+int\s+SupportedWorkspaceVersion\s*\{\s*get;\s*init;\s*\}\s*=\s*(\d+)\s*;' `
        -Description 'workspace.sqlite SupportedWorkspaceVersion (Compatibility.cs)'
    $validationSupported = Get-SingleRegexIntCapture -Text $validationCs `
        -Pattern 'SupportedWorkspaceVersion\s*=\s*(\d+)' `
        -Description 'workspace.sqlite SupportedWorkspaceVersion (Validation.cs)'
    $validationMin = Get-SingleRegexIntCapture -Text $validationCs `
        -Pattern 'family\s+is\s+"Workspace"\s+or\s+"SQLite Workspace"\s+&&\s+version\s*<\s*(\d+)' `
        -Description 'workspace.sqlite UnsupportedWorkspaceVersion floor (Validation.cs)'
    $sqliteSupported = Get-SingleRegexIntCapture -Text $localSqliteCs `
        -Pattern 'SupportedWorkspaceVersion\s*=\s*(\d+)' `
        -Description 'workspace.sqlite SupportedWorkspaceVersion (LocalSqlite.cs)'
    if ($compatSupported -ne $validationSupported -or $compatSupported -ne $validationMin -or $compatSupported -ne $sqliteSupported) {
        throw "Inconsistent workspace.sqlite SupportedWorkspaceVersion across source files (Compatibility=$compatSupported, Validation=$validationSupported/$validationMin, LocalSqlite=$sqliteSupported)."
    }

    $sqliteInsertFmt = Get-SingleRegexIntCapture -Text $localSqliteCs `
        -Pattern 'INSERT\s+INTO\s+workspace\s+VALUES\s*\(\s*1\s*,\s*(\d+)\s*,' `
        -Description 'workspace.sqlite INSERT format_version (LocalSqlite.cs)'
    $sqliteReadFmt = Get-SingleRegexIntCapture -Text $localSqliteCs `
        -Pattern 'if\s*\(\s*version\s*!=\s*(\d+)\s*\)\s*throw\s+new\s+UnsupportedWorkspaceVersion\s*\(\s*"SQLite Workspace"' `
        -Description 'workspace.sqlite read format_version (LocalSqlite.cs)'
    $syncWorkspaceFmt = Get-SingleRegexIntCapture -Text $syncCs `
        -Pattern 'data\.WorkspaceFormat\s*!=\s*(\d+)' `
        -Description 'workspace.sqlite snapshot WorkspaceFormat (Synchronization.cs)'
    $syncUpdateFmt = Get-SingleRegexIntCapture -Text $syncCs `
        -Pattern 'UPDATE\s+workspace\s+SET\s+format_version\s*=\s*(\d+)' `
        -Description 'workspace.sqlite UPDATE format_version (Synchronization.cs)'
    $syncExistsFmt = Get-SingleRegexIntCapture -Text $syncCs `
        -Pattern 'AND\s+format_version\s*=\s*(\d+)\s*\)' `
        -Description 'workspace.sqlite EXISTS format_version (Synchronization.cs)'
    $favWorkspaceFmt = Get-SingleRegexIntCapture -Text $favoritesCs `
        -Pattern 'SELECT\s+format_version,\s*revision\s+FROM\s+workspace\s+WHERE\s+singleton=1;[\s\S]{0,200}?reader\.GetInt32\(0\)\s*!=\s*(\d+)' `
        -Description 'workspace.sqlite workspace format_version check (Favorites.cs)'
    if ($sqliteInsertFmt -ne $sqliteReadFmt -or $sqliteInsertFmt -ne $syncWorkspaceFmt -or
        $sqliteInsertFmt -ne $syncUpdateFmt -or $sqliteInsertFmt -ne $syncExistsFmt -or
        $sqliteInsertFmt -ne $favWorkspaceFmt) {
        throw "Inconsistent workspace.sqlite format_version across source files (insert=$sqliteInsertFmt, read=$sqliteReadFmt, sync=$syncWorkspaceFmt/$syncUpdateFmt/$syncExistsFmt, favorites=$favWorkspaceFmt)."
    }

    # 2. workspace.snapshot, workspace.note, workspace.favorites
    $snapLocalMatch = [regex]::Match($syncCs, 'return\s+version\s+(?:is\s+([0-9]+(?:\s+or\s+[0-9]+)*)|==\s*([0-9]+))\s*\?\s*version\s*:\s*throw\s+new\s+UnsupportedWorkspaceVersion\s*\(\s*"Snapshot publication"')
    if (!$snapLocalMatch.Success) {
        throw 'Could not extract workspace.snapshot supported versions from ReadLocalSnapshotFormat (Synchronization.cs).'
    }
    $snapLocalExpr = if ($snapLocalMatch.Groups[1].Success) { $snapLocalMatch.Groups[1].Value } else { $snapLocalMatch.Groups[2].Value }
    $snapLocalVersions = Parse-CSharpIntPatternVersions -Expression $snapLocalExpr -Description 'workspace.snapshot ReadLocalSnapshotFormat'

    $snapEnvelopeMatch = [regex]::Match($syncCs, 'envelope\.Version\s+(?:is\s+not\s*\(\s*([0-9]+(?:\s+or\s+[0-9]+)*)\s*\)|is\s+not\s+([0-9]+)|!=\s*([0-9]+))')
    if (!$snapEnvelopeMatch.Success) {
        throw 'Could not extract workspace.snapshot supported versions from SnapshotEnvelope validation (Synchronization.cs).'
    }
    $snapEnvExpr = if ($snapEnvelopeMatch.Groups[1].Success) { $snapEnvelopeMatch.Groups[1].Value } `
        elseif ($snapEnvelopeMatch.Groups[2].Success) { $snapEnvelopeMatch.Groups[2].Value } `
        else { $snapEnvelopeMatch.Groups[3].Value }
    $snapEnvVersions = Parse-CSharpIntPatternVersions -Expression $snapEnvExpr -Description 'workspace.snapshot SnapshotEnvelope'
    if (($snapLocalVersions -join ',') -cne ($snapEnvVersions -join ',')) {
        throw "Inconsistent workspace.snapshot supportedVersions (ReadLocalSnapshotFormat=[$($snapLocalVersions -join ',')], SnapshotEnvelope=[$($snapEnvVersions -join ',')])."
    }

    $noteDocsCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.NoteDocuments.cs'
    $personNotesCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.PersonNotes.cs'
    $teamNoteDocsCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.TeamNoteDocuments.cs'
    $noteReadVer = Get-SingleRegexIntCapture -Text $noteDocsCs `
        -Pattern 'if\s*\(\s*metadata\.SchemaVersion\s*!=\s*(\d+)\s*\)' `
        -Description 'workspace.note SchemaVersion check (NoteDocuments.cs)'
    $personNoteWriteVer = Get-SingleRegexIntCapture -Text $personNotesCs `
        -Pattern 'new\s+NoteMetadata\s*\(\s*(\d+)\s*,\s*"person"' `
        -Description 'workspace.note person write SchemaVersion (PersonNotes.cs)'
    $teamNoteWriteVer = Get-SingleRegexIntCapture -Text $teamNoteDocsCs `
        -Pattern 'new\s+TeamNoteMetadata\s*\(\s*(\d+)\s*,\s*"team"' `
        -Description 'workspace.note team write SchemaVersion (TeamNoteDocuments.cs)'
    if ($noteReadVer -ne $personNoteWriteVer -or $noteReadVer -ne $teamNoteWriteVer) {
        throw "Inconsistent workspace.note schemaVersion across note files (read=$noteReadVer, personWrite=$personNoteWriteVer, teamWrite=$teamNoteWriteVer)."
    }

    $favReadVer = Get-SingleRegexIntCapture -Text $favoritesCs `
        -Pattern 'if\s*\(\s*reader\.GetInt32\(1\)\s*!=\s*(\d+)\s*\)\s*throw\s+new\s+UnsupportedWorkspaceVersion\s*\(\s*"Favorites order"' `
        -Description 'workspace.favorites read format_version (Favorites.cs)'
    $favWriteVer = Get-SingleRegexIntCapture -Text $favoritesCs `
        -Pattern 'INSERT\s+INTO\s+favorite_order\s+VALUES\s*\(\s*1\s*,\s*(\d+)\s*,\s*\$sequence\s*\)' `
        -Description 'workspace.favorites write format_version (Favorites.cs)'
    if ($favReadVer -ne $favWriteVer) {
        throw "Inconsistent workspace.favorites format_version (read=$favReadVer, write=$favWriteVer)."
    }

    # 3. import.schema
    $importSchemaRel = 'schemas/import-v1.schema.json'
    $importSchemaText = Read-ContractSourceText -Root $Root -RelativePath $importSchemaRel
    $importNormalized = $importSchemaText.Replace("`r`n", "`n").Replace("`r", "`n")
    $importNormalizedBytes = [Text.UTF8Encoding]::new($false, $true).GetBytes($importNormalized)
    $importSha256 = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($importNormalizedBytes)).Replace('-', '').ToLowerInvariant()

    $jsonOpts = [Text.Json.JsonDocumentOptions]::new()
    $jsonOpts.MaxDepth = 32
    $jsonOpts.AllowTrailingCommas = $false
    $jsonOpts.CommentHandling = [Text.Json.JsonCommentHandling]::Disallow
    $importDoc = [Text.Json.JsonDocument]::Parse($importSchemaText, $jsonOpts)
    try {
        Assert-NoDuplicateJsonKeys -Element $importDoc.RootElement -Context "Import schema '$importSchemaRel'"
        $constElem = $importDoc.RootElement.GetProperty('properties').GetProperty('schemaVersion').GetProperty('const')
        $importSchemaVer = 0
        if ($constElem.ValueKind -ne [Text.Json.JsonValueKind]::Number -or !$constElem.TryGetInt32([ref]$importSchemaVer)) {
            throw "Import schema '$importSchemaRel' must declare integer properties.schemaVersion.const."
        }
    } finally { $importDoc.Dispose() }

    $importValidationCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/ApplicationWorkflow.ImportValidation.cs'
    $importCodeVer = Get-SingleRegexIntCapture -Text $importValidationCs `
        -Pattern 'TryGetDecimal\(out\s+var\s+number\)\s*\|\|\s*number\s*!=\s*(\d+)' `
        -Description 'import.schema ValidateImportVersion (ImportValidation.cs)'
    if ($importSchemaVer -ne $importCodeVer) {
        throw "Inconsistent import.schema schemaVersion (schema=$importSchemaVer, ImportValidation.cs=$importCodeVer)."
    }

    # 4. update.protocol, update.trust, update.settings, workspace.settings
    $updateCheckerCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/Updates/UpdateChecker.cs'
    $updateTrustCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/Updates/UpdateTrust.cs'
    $updateSettingsCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/Updates/UpdateSettings.cs'
    $releaseChecksCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/Updates/ReleaseChecks.cs'
    $workspaceSettingsCs = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Workflow/WorkspaceSettings.cs'
    $releaseSigningPs1 = Read-ContractSourceText -Root $Root -RelativePath 'eng/ReleaseSigning.ps1'

    $checkerProtocolVer = Get-SingleRegexIntCapture -Text $updateCheckerCs `
        -Pattern 'release\.GetProperty\("protocolVersion"\)\.GetInt32\(\)\s*!=\s*(\d+)' `
        -Description 'update.protocol protocolVersion (UpdateChecker.cs)'
    $signerProtocolVer = Get-SingleRegexIntCapture -Text $releaseSigningPs1 `
        -Pattern 'protocolVersion\s*=\s*(\d+)' `
        -Description 'update.protocol protocolVersion (ReleaseSigning.ps1)'
    if ($checkerProtocolVer -ne $signerProtocolVer) {
        throw "Inconsistent update.protocol protocolVersion (UpdateChecker.cs=$checkerProtocolVer, ReleaseSigning.ps1=$signerProtocolVer)."
    }

    $trustText = Read-ContractSourceText -Root $Root -RelativePath 'src/OrgExplorer.Desktop/update-trust.json'
    $trustDoc = [Text.Json.JsonDocument]::Parse($trustText, $jsonOpts)
    try {
        $trustRoot = $trustDoc.RootElement
        if ($trustRoot.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
            throw 'update-trust.json must be a JSON object.'
        }
        Assert-NoDuplicateJsonKeys -Element $trustRoot -Context 'src/OrgExplorer.Desktop/update-trust.json'
        $trustFieldNames = @($trustRoot.EnumerateObject() | ForEach-Object { $_.Name } | Sort-Object)
        if (($trustFieldNames -join ',') -cne 'keys,manifestUrl,schemaVersion') {
            throw "update-trust.json has unexpected fields: $($trustFieldNames -join ', ')."
        }
        $trustSchemaVer = 0
        $trustSchemaElem = $trustRoot.GetProperty('schemaVersion')
        if ($trustSchemaElem.ValueKind -ne [Text.Json.JsonValueKind]::Number -or !$trustSchemaElem.TryGetInt32([ref]$trustSchemaVer)) {
            throw 'update-trust.json schemaVersion must be an integer.'
        }
        $trustManifestUrl = $trustRoot.GetProperty('manifestUrl').GetString()
        if ([string]::IsNullOrWhiteSpace($trustManifestUrl)) {
            throw 'update-trust.json manifestUrl must be a non-empty string.'
        }
        $keysElem = $trustRoot.GetProperty('keys')
        if ($keysElem.ValueKind -ne [Text.Json.JsonValueKind]::Array) {
            throw 'update-trust.json keys must be a JSON array.'
        }
        $keyEntries = [Collections.Generic.List[object]]::new()
        $seenKeyIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $keysElem.EnumerateArray()) {
            if ($entry.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
                throw 'update-trust.json keys entries must be JSON objects.'
            }
            $entryFields = @($entry.EnumerateObject() | ForEach-Object { $_.Name } | Sort-Object)
            if (($entryFields -join ',') -cne 'algorithm,keyId,publicKey') {
                throw "update-trust.json key entry has unexpected fields: $($entryFields -join ', ')."
            }
            $kid = $entry.GetProperty('keyId').GetString()
            $alg = $entry.GetProperty('algorithm').GetString()
            $pubB64 = $entry.GetProperty('publicKey').GetString()
            if ([string]::IsNullOrWhiteSpace($kid) -or !$seenKeyIds.Add($kid)) {
                throw "update-trust.json has blank or duplicate keyId '$kid'."
            }
            if ([string]::IsNullOrWhiteSpace($alg) -or [string]::IsNullOrWhiteSpace($pubB64)) {
                throw "update-trust.json key '$kid' has blank algorithm or publicKey."
            }
            $spkiBytes = [Convert]::FromBase64String($pubB64)
            $pubSha256 = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($spkiBytes)).Replace('-', '').ToLowerInvariant()
            $keyEntries.Add([ordered]@{
                algorithm       = $alg
                keyId           = $kid
                publicKeySha256 = $pubSha256
            })
        }
        $sortedKeys = @($keyEntries.ToArray())
        if ($sortedKeys.Count -gt 1) {
            [Array]::Sort($sortedKeys, [Comparison[object]]{
                param($a, $b) [StringComparer]::Ordinal.Compare($a.keyId, $b.keyId)
            })
        }
    } finally { $trustDoc.Dispose() }

    $trustCodeSchemaVer = Get-SingleRegexIntCapture -Text $updateTrustCs `
        -Pattern 'root\.GetProperty\("schemaVersion"\)\.GetInt32\(\)\s*!=\s*(\d+)' `
        -Description 'update.trust schemaVersion (UpdateTrust.cs)'
    $trustSignerSchemaVer = Get-SingleRegexIntCapture -Text $releaseSigningPs1 `
        -Pattern '\$root\.GetProperty\(''schemaVersion''\)\.GetInt32\(\)\s*-ne\s*(\d+)' `
        -Description 'update.trust schemaVersion (ReleaseSigning.ps1)'
    if ($trustSchemaVer -ne $trustCodeSchemaVer -or $trustSchemaVer -ne $trustSignerSchemaVer) {
        throw "Inconsistent update.trust schemaVersion (update-trust.json=$trustSchemaVer, UpdateTrust.cs=$trustCodeSchemaVer, ReleaseSigning.ps1=$trustSignerSchemaVer)."
    }

    $updateSettingsReadVer = Get-SingleRegexIntCapture -Text $updateSettingsCs `
        -Pattern 'json\.RootElement\.GetProperty\("schemaVersion"\)\.GetInt32\(\)\s*!=\s*(\d+)' `
        -Description 'update.settings read schemaVersion (UpdateSettings.cs)'
    $updateSettingsWriteVer = Get-SingleRegexIntCapture -Text $updateSettingsCs `
        -Pattern 'new\s*\{\s*schemaVersion\s*=\s*(\d+)\s*,\s*checkOnStartup\s*=' `
        -Description 'update.settings write schemaVersion (UpdateSettings.cs)'
    if ($updateSettingsReadVer -ne $updateSettingsWriteVer) {
        throw "Inconsistent update.settings schemaVersion (read=$updateSettingsReadVer, write=$updateSettingsWriteVer)."
    }

    $wsSettingsReadVer = Get-SingleRegexIntCapture -Text $workspaceSettingsCs `
        -Pattern 'value\.SchemaVersion\s*!=\s*(\d+)' `
        -Description 'workspace.settings read SchemaVersion (WorkspaceSettings.cs)'
    $wsSettingsWriteVer1 = Get-SingleRegexIntCapture -Text $workspaceSettingsCs `
        -Pattern 'return\s+new\s*\(\s*(\d+)\s*,\s*current\?\.LastWorkspacePath' `
        -Description 'workspace.settings UpdateWorkspace SchemaVersion (WorkspaceSettings.cs)'
    $wsSettingsWriteVer2 = Get-SingleRegexIntCapture -Text $workspaceSettingsCs `
        -Pattern 'SavePreference\s*\(\s*current\s*=>\s*new\s*\(\s*(\d+)\s*,\s*canonical' `
        -Description 'workspace.settings OpenWorkspaceCore SchemaVersion (WorkspaceSettings.cs)'
    if ($wsSettingsReadVer -ne $wsSettingsWriteVer1 -or $wsSettingsReadVer -ne $wsSettingsWriteVer2) {
        throw "Inconsistent workspace.settings schemaVersion (read=$wsSettingsReadVer, write=$wsSettingsWriteVer1/$wsSettingsWriteVer2)."
    }

    # 5. packaging.identity
    $packagePs1 = Read-ContractSourceText -Root $Root -RelativePath 'eng/Package-Windows.ps1'
    $vpkPackId = Get-SingleRegexStringCapture -Text $packagePs1 -Pattern '--packId\s+([^\s''"`]+)' -Description 'packaging.identity vpk --packId (Package-Windows.ps1)'
    $vpkChannel = Get-SingleRegexStringCapture -Text $packagePs1 -Pattern '--channel\s+([^\s''"`]+)' -Description 'packaging.identity vpk --channel (Package-Windows.ps1)'
    $pkgAppId = Get-SingleRegexStringCapture -Text $packagePs1 -Pattern "appId\s*=\s*'([^']+)'" -Description 'packaging.identity metadata appId (Package-Windows.ps1)'
    $pkgPlatform = Get-SingleRegexStringCapture -Text $packagePs1 -Pattern "platform\s*=\s*'([^']+)'" -Description 'packaging.identity metadata platform (Package-Windows.ps1)'
    $pkgChannel = Get-SingleRegexStringCapture -Text $packagePs1 -Pattern "channel\s*=\s*'([^']+)'" -Description 'packaging.identity metadata channel (Package-Windows.ps1)'
    $pkgMinWinBuild = Get-SingleRegexIntCapture -Text $packagePs1 -Pattern 'minimumWindowsBuild\s*=\s*(\d+)' -Description 'packaging.identity minimumWindowsBuild (Package-Windows.ps1)'

    $checkerAppId = Get-SingleRegexStringCapture -Text $updateCheckerCs -Pattern 'release\.GetProperty\("appId"\)\.GetString\(\)\s*!=\s*"([^"]+)"' -Description 'packaging.identity appId (UpdateChecker.cs)'
    $checkerPlatform = Get-SingleRegexStringCapture -Text $updateCheckerCs -Pattern 'release\.GetProperty\("platform"\)\.GetString\(\)\s*!=\s*"([^"]+)"' -Description 'packaging.identity platform (UpdateChecker.cs)'
    $checkerChannel = Get-SingleRegexStringCapture -Text $updateCheckerCs -Pattern 'release\.GetProperty\("channel"\)\.GetString\(\)\s*!=\s*"([^"]+)"' -Description 'packaging.identity channel (UpdateChecker.cs)'
    $relChecksPlatform = Get-SingleRegexStringCapture -Text $releaseChecksCs -Pattern 'public\s+string\s+Platform\s*=>\s*"([^"]+)"' -Description 'packaging.identity Platform (ReleaseChecks.cs)'
    $relChecksChannel = Get-SingleRegexStringCapture -Text $releaseChecksCs -Pattern 'public\s+string\s+Channel\s*=>\s*"([^"]+)"' -Description 'packaging.identity Channel (ReleaseChecks.cs)'
    $signerAppId = Get-SingleRegexStringCapture -Text $releaseSigningPs1 -Pattern "appId\s*=\s*'([^']+)'" -Description 'packaging.identity appId (ReleaseSigning.ps1)'
    $signerPlatform = Get-SingleRegexStringCapture -Text $releaseSigningPs1 -Pattern "platform\s*=\s*'([^']+)'" -Description 'packaging.identity platform (ReleaseSigning.ps1)'
    $signerChannel = Get-SingleRegexStringCapture -Text $releaseSigningPs1 -Pattern "channel\s*=\s*'([^']+)'" -Description 'packaging.identity channel (ReleaseSigning.ps1)'

    if ($pkgAppId -cne $vpkPackId -or $pkgAppId -cne $checkerAppId -or $pkgAppId -cne $signerAppId) {
        throw "Inconsistent packaging.identity appId (Package-Windows=$pkgAppId/$vpkPackId, UpdateChecker=$checkerAppId, ReleaseSigning=$signerAppId)."
    }
    if ($pkgPlatform -cne $checkerPlatform -or $pkgPlatform -cne $relChecksPlatform -or $pkgPlatform -cne $signerPlatform) {
        throw "Inconsistent packaging.identity platform (Package-Windows=$pkgPlatform, UpdateChecker=$checkerPlatform, ReleaseChecks=$relChecksPlatform, ReleaseSigning=$signerPlatform)."
    }
    if ($pkgChannel -cne $vpkChannel -or $pkgChannel -cne $checkerChannel -or $pkgChannel -cne $relChecksChannel -or $pkgChannel -cne $signerChannel) {
        throw "Inconsistent packaging.identity channel (Package-Windows=$pkgChannel/$vpkChannel, UpdateChecker=$checkerChannel, ReleaseChecks=$relChecksChannel, ReleaseSigning=$signerChannel)."
    }

    $contracts = [ordered]@{
        'import.schema' = [ordered]@{
            schemaPath    = $importSchemaRel
            schemaVersion = $importSchemaVer
            sha256        = $importSha256
        }
        'packaging.identity' = [ordered]@{
            appId               = $pkgAppId
            channel             = $pkgChannel
            minimumWindowsBuild = $pkgMinWinBuild
            platform            = $pkgPlatform
        }
        'update.protocol' = [ordered]@{
            protocolVersion = $checkerProtocolVer
        }
        'update.settings' = [ordered]@{
            schemaVersion = $updateSettingsReadVer
        }
        'update.trust' = [ordered]@{
            keys          = @($sortedKeys)
            manifestUrl   = $trustManifestUrl
            schemaVersion = $trustSchemaVer
        }
        'workspace.favorites' = [ordered]@{
            formatVersion = $favReadVer
        }
        'workspace.note' = [ordered]@{
            schemaVersion = $noteReadVer
        }
        'workspace.settings' = [ordered]@{
            schemaVersion = $wsSettingsReadVer
        }
        'workspace.snapshot' = [ordered]@{
            supportedVersions = [int[]]@($snapLocalVersions)
        }
        'workspace.sqlite' = [ordered]@{
            formatVersion             = $sqliteInsertFmt
            supportedWorkspaceVersion = $compatSupported
        }
    }

    $ids = [string[]]@($contracts.Keys)
    [Array]::Sort($ids, [StringComparer]::Ordinal)
    $canonical = [ordered]@{}
    foreach ($id in $ids) {
        $canonical[$id] = ConvertTo-CanonicalContractJson -Value $contracts[$id]
    }
    return [ordered]@{
        schemaVersion = 1
        contractIds   = $ids
        contracts     = $contracts
        canonical     = $canonical
    }
}

function Assert-CompatibilityContracts {
    param(
        [Parameter(Mandatory)][string]$Root
    )
    $manifestPath = Join-Path $Root 'eng\compatibility-contracts.json'
    $manifest = Read-CompatibilityContractsManifest -Path $manifestPath
    $live = Get-LiveCompatibilityContracts -Root $Root

    $allIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($id in $manifest.contractIds) { $null = $allIds.Add($id) }
    foreach ($id in $live.contractIds) { $null = $allIds.Add($id) }
    $sortedAll = [string[]]@($allIds)
    [Array]::Sort($sortedAll, [StringComparer]::Ordinal)

    $mismatches = [Collections.Generic.List[string]]::new()
    foreach ($id in $sortedAll) {
        $inManifest = $manifest.canonical.Contains($id)
        $inLive = $live.canonical.Contains($id)
        if (!$inManifest) {
            $mismatches.Add("missing from eng/compatibility-contracts.json: $id")
        } elseif (!$inLive) {
            $mismatches.Add("untracked extra contract ID in eng/compatibility-contracts.json: $id")
        } elseif ($manifest.canonical[$id] -cne $live.canonical[$id]) {
            $mismatches.Add("drifted contract '$id': manifest=$($manifest.canonical[$id]) live=$($live.canonical[$id])")
        }
    }
    if ($mismatches.Count -gt 0) {
        throw "Live repository Compatibility contracts disagree with eng/compatibility-contracts.json:`n - $($mismatches -join "`n - ")"
    }
    return $manifest
}

function Compare-CompatibilityContractsManifests {
    param(
        [AllowNull()]$BaseManifest,
        [AllowNull()]$HeadManifest,
        [string]$BaseLabel = 'base',
        [string]$HeadLabel = 'head'
    )
    if ($null -eq $BaseManifest) { return [string[]]@() }
    if ($null -eq $HeadManifest) {
        throw "Compatibility contract manifest '$CompatibilityContractsManifestRelativePath' was removed between '$BaseLabel' and '$HeadLabel'."
    }
    $allIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($id in $BaseManifest.contractIds) { $null = $allIds.Add($id) }
    foreach ($id in $HeadManifest.contractIds) { $null = $allIds.Add($id) }
    $sortedAll = [string[]]@($allIds)
    [Array]::Sort($sortedAll, [StringComparer]::Ordinal)

    $changed = [Collections.Generic.List[string]]::new()
    foreach ($id in $sortedAll) {
        $inBase = $BaseManifest.canonical.Contains($id)
        $inHead = $HeadManifest.canonical.Contains($id)
        if (!$inBase -or !$inHead -or ($BaseManifest.canonical[$id] -cne $HeadManifest.canonical[$id])) {
            $changed.Add($id)
        }
    }
    return [string[]]@($changed.ToArray())
}

function Get-AllowedCompatibilityContractIds {
    param(
        [AllowNull()]$BaseManifest,
        [AllowNull()]$HeadManifest
    )
    if ($null -eq $BaseManifest -and $null -eq $HeadManifest) { return $null }
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($null -ne $BaseManifest) {
        foreach ($id in $BaseManifest.contractIds) { $null = $ids.Add($id) }
    }
    if ($null -ne $HeadManifest) {
        foreach ($id in $HeadManifest.contractIds) { $null = $ids.Add($id) }
    }
    $sorted = [string[]]@($ids)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    return ,$sorted
}

function Get-CompatibilityContractDiff {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$BaseRevision,
        [Parameter(Mandatory)][string]$HeadRevision
    )
    $batch = @(Read-ReleaseGitBatch -Root $Root -Specs @(
        "${BaseRevision}^{commit}",
        "${HeadRevision}^{commit}",
        "${BaseRevision}:${CompatibilityContractsManifestRelativePath}",
        "${HeadRevision}:${CompatibilityContractsManifestRelativePath}"
    ) -MaxBytes $CompatibilityContractsManifestMaxBytes `
      -FailureMessage 'Cannot read Git objects for compatibility contracts.')
    if ($batch[0].missing -or $batch[0].type -cne 'commit') {
        throw "Cannot resolve Git commit '$BaseRevision' for compatibility contract diff. Fetch full history (fetch-depth: 0)."
    }
    if ($batch[1].missing -or $batch[1].type -cne 'commit') {
        throw "Cannot resolve Git commit '$HeadRevision' for compatibility contract diff. Fetch full history (fetch-depth: 0)."
    }
    if ($batch[2].missing) {
        return @()
    }
    if ($batch[2].type -cne 'blob') {
        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$BaseRevision'."
    }
    if ($batch[3].missing) {
        throw "Compatibility contract manifest '$CompatibilityContractsManifestRelativePath' was removed between '$BaseRevision' and '$HeadRevision'."
    }
    if ($batch[3].type -cne 'blob') {
        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$HeadRevision'."
    }
    $baseManifest = Read-CompatibilityContractsManifest -Json $batch[2].text
    $headManifest = Read-CompatibilityContractsManifest -Json $batch[3].text
    return Compare-CompatibilityContractsManifests -BaseManifest $baseManifest -HeadManifest $headManifest `
        -BaseLabel $BaseRevision -HeadLabel $HeadRevision
}

function Assert-CompatibilityContractCoverage {
    param(
        [AllowNull()][AllowEmptyCollection()][string[]]$ChangedContracts = @(),
        [AllowNull()][AllowEmptyCollection()][object[]]$AddedIntents = @()
    )
    if (@($ChangedContracts).Count -eq 0) { return }
    $covered = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($intent in @($AddedIntents)) {
        if ($null -eq $intent) { continue }
        $kind = [string]$intent.kind
        if ($kind -cnotin @('breaking', 'major', 'compatible-contract')) { continue }
        if ((Test-ReleaseProperty $intent 'contracts') -and $null -ne $intent.contracts) {
            foreach ($contractId in @($intent.contracts)) {
                if (![string]::IsNullOrEmpty($contractId)) { $null = $covered.Add([string]$contractId) }
            }
        }
    }
    $uncovered = @($ChangedContracts | Where-Object { !$covered.Contains($_) })
    if ($uncovered.Count -gt 0) {
        throw "Compatibility contract(s) changed without an added breaking, major, or compatible-contract Release intent covering them: $($uncovered -join ', ')."
    }
}

function Get-PublishedReleaseTagState {
    param(
        [Parameter(Mandatory)][string]$Root
    )
    $dotGit = Join-Path $Root '.git'
    if ((Test-Path -LiteralPath $dotGit -PathType Container) -and
        !(Test-Path -LiteralPath (Join-Path $dotGit 'reftable'))) {
        $tagSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $refsTagsDir = Join-Path $dotGit 'refs\tags'
        if (Test-Path -LiteralPath $refsTagsDir -PathType Container) {
            foreach ($filePath in [IO.Directory]::EnumerateFiles($refsTagsDir, '*', [IO.SearchOption]::AllDirectories)) {
                $rel = [IO.Path]::GetRelativePath($refsTagsDir, $filePath).Replace('\', '/')
                if ($rel.StartsWith('v', [StringComparison]::Ordinal)) { $null = $tagSet.Add($rel) }
            }
        }
        $packedRefs = Join-Path $dotGit 'packed-refs'
        if (Test-Path -LiteralPath $packedRefs -PathType Leaf) {
            foreach ($line in [IO.File]::ReadLines($packedRefs)) {
                if ($line.Length -ge 52 -and $line[40] -eq ' ' -and
                    $line.Substring(41).StartsWith('refs/tags/v', [StringComparison]::Ordinal)) {
                    $null = $tagSet.Add($line.Substring(51))
                }
            }
        }
        $tagLines = @($tagSet)
    } else {
        $tagLines = @(Invoke-ReleaseGitLines -Root $Root -Arguments @('tag', '-l', 'v*') `
            -FailureMessage 'Cannot inspect local Git release tags.')
    }
    $reserved = [Collections.Generic.List[string]]::new()
    $highestVersion = ''
    $bestMajor = -1
    $bestMinor = -1
    $bestPatch = -1
    foreach ($tag in $tagLines) {
        if ($tag -cmatch '^v(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z') {
            $maj = [int]$Matches[1]
            $min = [int]$Matches[2]
            $pat = [int]$Matches[3]
            $ver = "$maj.$min.$pat"
            $reserved.Add($ver)
            if ($maj -gt $bestMajor -or
                ($maj -eq $bestMajor -and $min -gt $bestMinor) -or
                ($maj -eq $bestMajor -and $min -eq $bestMinor -and $pat -gt $bestPatch)) {
                $bestMajor = $maj
                $bestMinor = $min
                $bestPatch = $pat
                $highestVersion = $ver
            }
        }
    }
    return [ordered]@{
        highestVersion   = $highestVersion
        reservedVersions = [string[]]@($reserved.ToArray())
    }
}

function Assert-ReleasePrGuardrail {
    param(
        [Parameter(Mandatory)][string]$Root,
        [AllowEmptyString()][string]$BaseRevision = '',
        [AllowEmptyString()][string]$HeadRevision = '',
        [switch]$FromCiEnvironment
    )
    $effectiveBaseInput = $BaseRevision
    if ([string]::IsNullOrEmpty($effectiveBaseInput) -and $FromCiEnvironment) {
        if ($env:GITHUB_EVENT_NAME -ceq 'pull_request') {
            if ([string]::IsNullOrWhiteSpace($env:PR_BASE_SHA)) {
                throw 'Pull request CI requires PR_BASE_SHA to run the release PR guardrail.'
            }
            $effectiveBaseInput = $env:PR_BASE_SHA.Trim()
        } elseif (![string]::IsNullOrWhiteSpace($env:PR_BASE_SHA)) {
            $effectiveBaseInput = $env:PR_BASE_SHA.Trim()
        }
    }

    $isWorkingTreeHead = [string]::IsNullOrEmpty($HeadRevision)
    if ([string]::IsNullOrEmpty($effectiveBaseInput)) {
        if ($isWorkingTreeHead) {
            $manifest = Assert-CompatibilityContracts -Root $Root
            $treeIntents = @(Assert-ReleaseIntentsInTree -Root $Root)
        } else {
            $reader = Open-ReleaseGitBatchReader -Root $Root
            $completed = $false
            try {
                $headBatch = Read-ReleaseGitBatchObjects -Reader $reader -Specs @(
                    "${HeadRevision}^{commit}",
                    "${HeadRevision}:${CompatibilityContractsManifestRelativePath}"
                ) -MaxBytes $CompatibilityContractsManifestMaxBytes
                if ($headBatch[0].missing -or $headBatch[0].type -cne 'commit') {
                    throw "Cannot resolve head revision '$HeadRevision' for release PR guardrail."
                }
                if ($headBatch[1].missing) {
                    throw "Required file '$CompatibilityContractsManifestRelativePath' is missing at revision '$($headBatch[0].sha)'."
                }
                if ($headBatch[1].type -cne 'blob') {
                    throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$($headBatch[0].sha)'."
                }
                $manifest = Read-CompatibilityContractsManifest -Json $headBatch[1].text
                $headCommit = $headBatch[0].sha
                $treePaths = Read-ReleaseGitTreePaths -Reader $reader -RootTreeSpec "${headCommit}:eng/release-intents" -Prefix 'eng/release-intents' -AllowMissingRoot
                foreach ($relPath in $treePaths) { Assert-ReleaseIntentRelativePath -RelativePath $relPath }
                $treeIntentList = [Collections.Generic.List[object]]::new()
                if ($treePaths.Count -gt 0) {
                    $intentBlobs = Read-ReleaseGitBatchObjects -Reader $reader `
                        -Specs ([string[]]@($treePaths | ForEach-Object { "${headCommit}:$_" })) `
                        -MaxBytes $ReleaseIntentMaxBytes
                    for ($i = 0; $i -lt $treePaths.Count; $i++) {
                        $relPath = $treePaths[$i]
                        $entry = $intentBlobs[$i]
                        if ($entry.missing -or $entry.type -cne 'blob') {
                            throw "Cannot read Release intent '$relPath' at revision '$headCommit'."
                        }
                        $treeIntentList.Add((Read-ReleaseIntent -Json $entry.text -RelativePath $relPath))
                    }
                }
                $treeIntents = @($treeIntentList.ToArray())
                $completed = $true
                Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero -FailureMessage "Cannot read Git objects at revision '$HeadRevision'."
            } finally {
                if (!$completed) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
            }
        }
        return [ordered]@{
            contractIds      = $manifest.contractIds
            treeIntentCount  = $treeIntents.Count
            prChecked        = $false
            changedContracts = @()
            addedIntents     = @()
        }
    }

    $headSpec = if ($isWorkingTreeHead) { 'HEAD' } else { $HeadRevision }
    $reader = Open-ReleaseGitBatchReader -Root $Root
    $readerCompleted = $false
    try {
        $commitSpecs = if ($isWorkingTreeHead) {
            @("${effectiveBaseInput}^{commit}", "${headSpec}^{commit}")
        } else {
            @("${effectiveBaseInput}^{commit}", "${headSpec}^{commit}", "${headSpec}:${CompatibilityContractsManifestRelativePath}")
        }
        $commitBatch = Read-ReleaseGitBatchObjects -Reader $reader -Specs $commitSpecs `
            -MaxBytes $CompatibilityContractsManifestMaxBytes
        if ($commitBatch[0].missing -or $commitBatch[0].type -cne 'commit') {
            throw "Cannot resolve PR base revision '$effectiveBaseInput'; fetch full history (fetch-depth: 0)."
        }
        if ($commitBatch[1].missing -or $commitBatch[1].type -cne 'commit') {
            throw "Cannot resolve head revision '$headSpec' for release PR guardrail."
        }
        $baseCommit = $commitBatch[0].sha
        $headCommit = $commitBatch[1].sha

        if ($isWorkingTreeHead) {
            $manifest = Assert-CompatibilityContracts -Root $Root
        } else {
            if ($commitBatch[2].missing) {
                throw "Required file '$CompatibilityContractsManifestRelativePath' is missing at revision '$headCommit'."
            }
            if ($commitBatch[2].type -cne 'blob') {
                throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$headCommit'."
            }
            $manifest = Read-CompatibilityContractsManifest -Json $commitBatch[2].text
        }

        $effectiveBase = ''
        if ($baseCommit -ceq $headCommit) {
            $effectiveBase = $baseCommit
        } else {
            # Fast-path: bounded BFS over commit parents in the already-open cat-file --batch stream.
            $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            $null = $visited.Add($headCommit)
            $frontier = [Collections.Generic.List[string]]::new()
            foreach ($p in @($commitBatch[1].parents)) {
                if ($p -ceq $baseCommit) { $effectiveBase = $baseCommit; break }
                if ($visited.Add($p)) { $frontier.Add($p) }
            }
            while ([string]::IsNullOrEmpty($effectiveBase) -and $frontier.Count -gt 0 -and $visited.Count -le 32) {
                $layer = [string[]]@($frontier.ToArray())
                $frontier.Clear()
                $parentObjs = Read-ReleaseGitBatchObjects -Reader $reader -Specs $layer
                foreach ($po in $parentObjs) {
                    if ($po.missing -or $po.type -cne 'commit') { continue }
                    foreach ($p in @($po.parents)) {
                        if ($p -ceq $baseCommit) { $effectiveBase = $baseCommit; break }
                        if ($visited.Add($p)) { $frontier.Add($p) }
                    }
                    if (![string]::IsNullOrEmpty($effectiveBase)) { break }
                }
            }
            if ([string]::IsNullOrEmpty($effectiveBase)) {
                $mergeBaseLines = @(Invoke-ReleaseGitLines -Root $Root -Arguments @('merge-base', $baseCommit, $headCommit) `
                    -FailureMessage "Cannot find common ancestor between PR base '$baseCommit' and head '$headCommit'; fetch full history (fetch-depth: 0).")
                $effectiveBase = $mergeBaseLines[0]
            }
        }

        $diffLines = @(Invoke-ReleaseGitLines -Root $Root -Arguments @(
            'diff', '--name-status', '-M100%', $effectiveBase, $headCommit, '--', $ReleaseIntentsDirectoryPrefix, $CompatibilityContractsManifestRelativePath
        ) -FailureMessage 'Cannot diff release intents and compatibility contract manifest between PR base and head.')
        $addedIntentPathList = [Collections.Generic.List[string]]::new()
        $manifestTouched = $false
        foreach ($line in $diffLines) {
            if ([string]::IsNullOrEmpty($line)) { continue }
            $cols = $line.Split("`t")
            $status = $cols[0]
            $path1 = if ($cols.Count -ge 2) { $cols[1] } else { '' }
            $path2 = if ($cols.Count -ge 3) { $cols[2] } else { '' }
            if ($path1 -ceq $CompatibilityContractsManifestRelativePath -or $path2 -ceq $CompatibilityContractsManifestRelativePath) {
                $manifestTouched = $true
            }
            $touchesIntents = $path1.StartsWith($ReleaseIntentsDirectoryPrefix, [StringComparison]::Ordinal) -or
                $path2.StartsWith($ReleaseIntentsDirectoryPrefix, [StringComparison]::Ordinal)
            if ($touchesIntents) {
                if ($status -cnotin @('A', 'D')) {
                    throw "Release intents under '$ReleaseIntentsDirectoryPrefix' are immutable once merged; disallowed change '$line'."
                }
                if ($status -ceq 'A') {
                    $addedIntentPathList.Add($path1)
                }
            }
        }

        $needBaseManifest = $manifestTouched -or $addedIntentPathList.Count -gt 0
        $baseManifest = $null
        $headCommitManifest = $manifest
        $addedIntents = @()

        if ($isWorkingTreeHead) {
            $treeIntents = @(Assert-ReleaseIntentsInTree -Root $Root)
            if ($needBaseManifest) {
                $sortedAdded = [string[]]@($addedIntentPathList.ToArray())
                [Array]::Sort($sortedAdded, [StringComparer]::Ordinal)
                foreach ($relPath in $sortedAdded) {
                    Assert-ReleaseIntentRelativePath -RelativePath $relPath
                }
                $extraSpecs = [Collections.Generic.List[string]]::new()
                $extraSpecs.Add("${effectiveBase}:${CompatibilityContractsManifestRelativePath}")
                if ($manifestTouched) { $extraSpecs.Add("${headCommit}:${CompatibilityContractsManifestRelativePath}") }
                foreach ($relPath in $sortedAdded) { $extraSpecs.Add("${headCommit}:$relPath") }
                $extraBatch = Read-ReleaseGitBatchObjects -Reader $reader -Specs @($extraSpecs.ToArray()) `
                    -MaxBytes $CompatibilityContractsManifestMaxBytes
                $cursor = 0
                $baseEntry = $extraBatch[$cursor]; $cursor++
                if (!$baseEntry.missing) {
                    if ($baseEntry.type -cne 'blob') {
                        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$effectiveBase'."
                    }
                    $baseManifest = Read-CompatibilityContractsManifest -Json $baseEntry.text
                }
                if ($manifestTouched) {
                    $headEntry = $extraBatch[$cursor]; $cursor++
                    if ($headEntry.missing) {
                        $headCommitManifest = $null
                    } elseif ($headEntry.type -cne 'blob') {
                        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$headCommit'."
                    } else {
                        $headCommitManifest = Read-CompatibilityContractsManifest -Json $headEntry.text
                    }
                }
                $allowedContractIds = Get-AllowedCompatibilityContractIds -BaseManifest $baseManifest -HeadManifest $headCommitManifest
                if ($sortedAdded.Count -gt 0) {
                    $parsedAdded = [Collections.Generic.List[object]]::new()
                    for ($i = 0; $i -lt $sortedAdded.Count; $i++) {
                        $relPath = $sortedAdded[$i]
                        $intentEntry = $extraBatch[$cursor + $i]
                        if ($intentEntry.missing -or $intentEntry.type -cne 'blob') {
                            throw "Cannot read Release intent '$relPath' at revision '$headCommit'."
                        }
                        $readArgs = @{ Json = $intentEntry.text; RelativePath = $relPath }
                        if ($null -ne $allowedContractIds) { $readArgs.KnownContractIds = $allowedContractIds }
                        $parsedAdded.Add((Read-ReleaseIntent @readArgs))
                    }
                    $addedIntents = @($parsedAdded.ToArray())
                }
            }
        } else {
            $treePaths = Read-ReleaseGitTreePaths -Reader $reader -RootTreeSpec "${headCommit}:eng/release-intents" -Prefix 'eng/release-intents' -AllowMissingRoot
            foreach ($relPath in $treePaths) {
                Assert-ReleaseIntentRelativePath -RelativePath $relPath
            }
            $batchSpecs = [Collections.Generic.List[string]]::new()
            foreach ($relPath in $treePaths) { $batchSpecs.Add("${headCommit}:$relPath") }
            if ($needBaseManifest) { $batchSpecs.Add("${effectiveBase}:${CompatibilityContractsManifestRelativePath}") }
            $batch = if ($batchSpecs.Count -gt 0) {
                Read-ReleaseGitBatchObjects -Reader $reader -Specs @($batchSpecs.ToArray()) `
                    -MaxBytes $CompatibilityContractsManifestMaxBytes
            } else { @() }
            $treeIntentList = [Collections.Generic.List[object]]::new()
            $treeIntentByPath = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            for ($i = 0; $i -lt $treePaths.Count; $i++) {
                $relPath = $treePaths[$i]
                $entry = $batch[$i]
                if ($entry.missing -or $entry.type -cne 'blob') {
                    throw "Cannot read Release intent '$relPath' at revision '$headCommit'."
                }
                $parsed = Read-ReleaseIntent -Json $entry.text -RelativePath $relPath
                $treeIntentList.Add($parsed)
                $treeIntentByPath[$relPath] = $parsed
            }
            $treeIntents = @($treeIntentList.ToArray())
            if ($needBaseManifest) {
                $baseEntry = $batch[$treePaths.Count]
                if (!$baseEntry.missing) {
                    if ($baseEntry.type -cne 'blob') {
                        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$effectiveBase'."
                    }
                    $baseManifest = Read-CompatibilityContractsManifest -Json $baseEntry.text
                }
                $allowedContractIds = Get-AllowedCompatibilityContractIds -BaseManifest $baseManifest -HeadManifest $headCommitManifest
                if ($addedIntentPathList.Count -gt 0) {
                    $sortedAdded = [string[]]@($addedIntentPathList.ToArray())
                    [Array]::Sort($sortedAdded, [StringComparer]::Ordinal)
                    $parsedAdded = [Collections.Generic.List[object]]::new()
                    foreach ($relPath in $sortedAdded) {
                        Assert-ReleaseIntentRelativePath -RelativePath $relPath
                        if (!$treeIntentByPath.ContainsKey($relPath)) {
                            throw "Cannot read Release intent '$relPath' at revision '$headCommit'."
                        }
                        $intent = $treeIntentByPath[$relPath]
                        if ($null -ne $allowedContractIds) {
                            Assert-ReleaseIntentKnownContracts -Intent $intent -KnownContractIds $allowedContractIds
                        }
                        $parsedAdded.Add($intent)
                    }
                    $addedIntents = @($parsedAdded.ToArray())
                }
            }
        }
        $readerCompleted = $true
        Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero -FailureMessage 'Cannot read Git objects for release PR guardrail.'
    } finally {
        if (!$readerCompleted) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
    }

    $changedContracts = [string[]]@()
    if ($manifestTouched) {
        $changedContracts = [string[]]@(Compare-CompatibilityContractsManifests -BaseManifest $baseManifest -HeadManifest $headCommitManifest `
            -BaseLabel $effectiveBase -HeadLabel $headCommit)
    }
    Assert-CompatibilityContractCoverage -ChangedContracts $changedContracts -AddedIntents $addedIntents

    if ($addedIntents.Count -gt 0) {
        $tagState = Get-PublishedReleaseTagState -Root $Root
        if (![string]::IsNullOrEmpty($tagState.highestVersion)) {
            $null = Resolve-ReleaseVersionDecision -InitialVersion '0.1.0' -LastVersion $tagState.highestVersion `
                -Intents $addedIntents -ReservedVersions $tagState.reservedVersions -ChangedContracts $changedContracts
        }
    }

    return [ordered]@{
        contractIds      = $manifest.contractIds
        treeIntentCount  = $treeIntents.Count
        prChecked        = $true
        baseRevision     = $effectiveBase
        headRevision     = $headCommit
        changedContracts = [string[]]@($changedContracts)
        addedIntents     = @($addedIntents)
    }
}
