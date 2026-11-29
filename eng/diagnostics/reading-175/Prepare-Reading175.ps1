param([Parameter(Mandatory)][string] $ScratchRoot)
$ErrorActionPreference = 'Stop'
$baseline = 'ce4c17c1926e6b2218e4be92a035bbbab71091a3'
$repo = git rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'An owned repository checkout is required.' }
$repo = [IO.Path]::GetFullPath($repo)
$scratch = [IO.Path]::GetFullPath($ScratchRoot)
if (![IO.Path]::IsPathFullyQualified($ScratchRoot) -or
    $scratch.StartsWith($repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $scratch -eq $repo -or (Test-Path -LiteralPath $scratch)) {
    throw 'Preparation requires a new, external, explicitly owned scratch directory.'
}
$ancestor = Split-Path $scratch -Parent
while ($ancestor) {
    if (Test-Path -LiteralPath $ancestor) {
        if ((Get-Item -LiteralPath $ancestor).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Scratch ancestors must not be reparse points.'
        }
    }
    $ancestor = Split-Path $ancestor -Parent
}
$observed = git rev-parse refs/remotes/origin/diagnostic-reading-baseline-175
if ($LASTEXITCODE -ne 0 -or $observed -cne $baseline) { throw 'The fetched historical baseline is not the approved immutable revision.' }
$diagnosticSha = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Diagnostic checkout identity is unavailable.' }
New-Item -ItemType Directory -Path $scratch | Out-Null
$source = Join-Path $scratch 'source'
$archive = Join-Path $scratch 'baseline.zip'
git archive --format=zip --output=$archive $baseline
if ($LASTEXITCODE -ne 0) { throw 'Immutable baseline archive failed.' }
$archiveHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
Expand-Archive -LiteralPath $archive -DestinationPath $source
$toolOutput = Join-Path $scratch 'tool-build'
dotnet build (Join-Path $PSScriptRoot 'Reading175.csproj') -c Release --artifacts-path $toolOutput --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Diagnostic-only tooling build failed.' }
$tool = Join-Path $toolOutput 'bin\Reading175\release\Reading175.dll'
dotnet $tool overlay $source $PSScriptRoot
if ($LASTEXITCODE -ne 0) { throw 'Source-preserving scratch overlay failed.' }
$manifest = Join-Path $source 'reading175-overlay.json'
@{
    schema = 1; diagnosticCheckoutSha = $diagnosticSha; observedSourceRevision = $baseline
    archiveSha256 = $archiveHash; overlaySha256 = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
    toolSha256 = (Get-FileHash -LiteralPath $tool -Algorithm SHA256).Hash
    source = $source; tool = $tool; preparedAt = [DateTimeOffset]::UtcNow.ToString('O')
    acceptance = $false; environmentEquivalence = $false; bitwiseHistoricalBuildEquivalence = $false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $scratch 'preparation.json')
Write-Host "Prepared diagnostic-only immutable source and overlay at $scratch. No UI was executed."
