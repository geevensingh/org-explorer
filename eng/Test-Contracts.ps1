param(
    [string] $ResultsDirectory = '.ci-results\contracts'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
$results = [IO.Path]::GetFullPath($ResultsDirectory, $root)
New-Item -ItemType Directory -Path $results -Force | Out-Null
$logPath = Join-Path $results 'contracts.log'
[IO.File]::WriteAllText($logPath, '')

function Invoke-ContractStep([string] $Name, [scriptblock] $Action) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $header = "=== START: $Name ==="
    Write-Host $header
    Add-Content -LiteralPath $logPath -Value $header -Encoding utf8
    try {
        & $Action 2>&1 6>&1 | ForEach-Object {
            $text = "$_"
            Write-Host $text
            Add-Content -LiteralPath $logPath -Value $text -Encoding utf8
        }
        $footer = "=== PASS: $Name ($([Math]::Round($timer.Elapsed.TotalSeconds, 2))s) ==="
        Write-Host $footer
        Add-Content -LiteralPath $logPath -Value $footer -Encoding utf8
    } catch {
        $failure = "=== FAIL: $Name ($([Math]::Round($timer.Elapsed.TotalSeconds, 2))s): $($_.Exception.Message) ==="
        Add-Content -LiteralPath $logPath -Value $failure -Encoding utf8
        throw
    }
}

$suites = @(
    'Release.Tests.ps1',
    'Release.Gates.Tests.ps1',
    'Release.Publication.Tests.ps1',
    'Release.Renewal.Tests.ps1',
    'Release.Workflow.Tests.ps1',
    'Release.Payload.Tests.ps1',
    'Update.TrustLifetime.Tests.ps1',
    'ApplicationIcon.Tests.ps1'
)

Push-Location $root
try {
    foreach ($suite in $suites) {
        $suitePath = Join-Path $root "tests\$suite"
        Invoke-ContractStep $suite { & $suitePath }
    }

    $productDir = Join-Path $results 'product-check'
    if (Test-Path -LiteralPath $productDir) {
        Remove-Item -LiteralPath $productDir -Recurse -Force
    }
    $buildDir = Join-Path $results 'build'

    Invoke-ContractStep 'desktop-release-publish' {
        & dotnet restore src\OrgExplorer.Desktop --locked-mode --artifacts-path $buildDir
        if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for src\OrgExplorer.Desktop.' }
        & dotnet publish src\OrgExplorer.Desktop -c Release --no-restore --artifacts-path $buildDir `
            -p:UseSharedCompilation=false -o $productDir
        if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed for src\OrgExplorer.Desktop.' }
    }

    Invoke-ContractStep 'Update.Trust.Tests.ps1' {
        & (Join-Path $root 'tests\Update.Trust.Tests.ps1') `
            -Assembly (Join-Path $productDir 'OrgExplorer.Desktop.dll') `
            -Configuration (Join-Path $root 'src\OrgExplorer.Desktop\update-trust.json')
    }

    Invoke-ContractStep 'ApplicationIcon.Tests.ps1 -Executable' {
        & (Join-Path $root 'tests\ApplicationIcon.Tests.ps1') `
            -Executable (Join-Path $productDir 'OrgExplorer.Desktop.exe')
    }

    Invoke-ContractStep 'product-output-isolation' {
        $files = @(Get-ChildItem -LiteralPath $productDir -Recurse -File)
        if ($files.Count -eq 0) { throw 'Product publish output is empty.' }
        $leaked = @($files | Where-Object {
            $_.FullName -match '(?i)fixtures|test-workspaces|OrgExplorer\.(Core\.Tests|Persistence\.Tests|Desktop\.Tests|Desktop\.Smoke|Installer\.)|ScaleFixture|ControlledUpdateEffects|BannedApiAnalyzers' -or
            $_.FullName -match '(?i)[\\/]analyzers[\\/]' -or
            $_.Name -match '(?i)Analyzers\.dll\z'
        })
        if ($leaked.Count -gt 0) {
            $names = ($leaked | ForEach-Object { [IO.Path]::GetRelativePath($productDir, $_.FullName) }) -join ', '
            throw "Fictitious fixtures, test assemblies, or analyzers leaked into product publish output: $names"
        }
        Write-Host "PASS: verified $($files.Count) published product files contain zero leaked test/fixture/analyzer assemblies."
    }
} finally {
    Pop-Location
}
