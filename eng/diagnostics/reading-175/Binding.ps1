function Write-Reading175Binding {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][hashtable] $Binding)
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Binding | ConvertTo-Json -Depth 8 -WarningAction Stop))
    if ($bytes.Length -gt 65536) { throw 'Diagnostic binding exceeds its bound.' }
    $output = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try {
        $output.Write($bytes, 0, $bytes.Length)
        $output.Flush($true)
    } finally { $output.Dispose() }
}
