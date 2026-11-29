function Write-Reading175Binding {
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][hashtable] $Binding,
        [scriptblock] $FlushToDisk = { param([IO.FileStream] $Stream) $Stream.Flush($true) }
    )
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Binding | ConvertTo-Json -Depth 8 -WarningAction Stop))
    if ($bytes.Length -gt 65536) { throw 'Diagnostic binding exceeds its bound.' }
    $stagingPath = $Path + '.uncommitted-' + [guid]::NewGuid().ToString('N')
    $output = [IO.File]::Open($stagingPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try {
        $output.Write($bytes, 0, $bytes.Length)
        & $FlushToDisk $output
    } finally { $output.Dispose() }
    [IO.File]::Move($stagingPath, $Path)
}
