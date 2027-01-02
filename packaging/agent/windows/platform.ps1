function Test-AgentWindowsVersion([version]$Version) {
    return $Version -ge [version]'10.0.14393'
}

function Get-AgentExecutableArchitecture([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $reader = [IO.BinaryReader]::new($stream)
        if ($stream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid Windows executable: $Path" }
        [void]$stream.Seek(0x3c, [IO.SeekOrigin]::Begin)
        $offset = $reader.ReadUInt32()
        if ($offset -gt $stream.Length - 6) { throw "Invalid Windows executable: $Path" }
        [void]$stream.Seek($offset, [IO.SeekOrigin]::Begin)
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid Windows executable: $Path" }
        switch ($reader.ReadUInt16()) {
            0x014c { return 'x86' }
            0x8664 { return 'x64' }
            default { throw "Unsupported Windows executable architecture: $Path" }
        }
    } finally { $stream.Dispose() }
}

# Extract only to a fresh directory under the caller's protected staging root.
function Expand-AgentPayload([string]$Stage) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archives = @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Name -cmatch '^agent-win-x(64|86)(-compat)?\.zip$' })
    if ($archives.Count -ne 1) { throw 'Expected one Agent update ZIP in the installer.' }
    $agent = Join-Path $Stage 'agent'
    [IO.Compression.ZipFile]::ExtractToDirectory($archives[0].FullName, $agent)
    [IO.Directory]::Move((Join-Path $agent 'updater'), (Join-Path $Stage 'updater'))
}
