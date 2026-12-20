param(
    [Parameter(Mandatory)][string]$ToolsDirectory,
    [Parameter(Mandatory)][ValidateSet('x86', 'x64')][string]$Architecture
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

# PDH requires Performance Monitor Users for a virtual service account.
# Use the well-known SID on localized Windows installations.
$agentAccount = 'NT SERVICE\Vigiloom Agent'
$performanceGroup = 'S-1-5-32-558'
try {
    $agentSid = ([Security.Principal.NTAccount]::new($agentAccount)).Translate([Security.Principal.SecurityIdentifier])
    if ($agentSid -notin (Get-LocalGroupMember -SID $performanceGroup).SID) {
        Add-LocalGroupMember -SID $performanceGroup -Member $agentAccount
        # An already running service needs a fresh token after an upgrade.
        if ((Get-Service -Name 'Vigiloom Agent').Status -eq 'Running') {
            Restart-Service -Name 'Vigiloom Agent' -ErrorAction Stop
        }
    }
} catch { Write-Warning "Check Vigiloom Agent performance counter access. $($_.Exception.Message)" }

function Expand-Tool([string]$Archive, [string[]]$Names, [string]$Destination) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        $matches = @($zip.Entries | Where-Object { $_.Name -in $Names })
        if ($matches.Count -ne 1) { throw "Expected one executable ($($Names -join ', ')) in the dependency package." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($matches[0], $Destination)
    } finally { $zip.Dispose() }
}

function Assert-MicrosoftSignature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
        throw "The dependency is missing a valid Microsoft signature: $Path"
    }
}

$archive = Join-Path $ToolsDirectory 'dependency.zip'
$sysmon = Join-Path $ToolsDirectory 'sysmon-install.exe'
$runtime = Join-Path $ToolsDirectory 'vc-runtime-install.exe'
try {
    $bits = if ($Architecture -eq 'x86') { '32' } else { '64' }
    $sha = if ($bits -eq '32') { 'aa43639d542ca45c9d0c2f589bdf8ecd1c2399c8b0d052c4631354d198a45c52' }
           else { '5e7124f173ed442458429ac0f79a4db2c024cc183c595737d477a7575d81e6dc' }
    $yara = Join-Path $ToolsDirectory "yara$bits.exe"
    if (-not (Test-Path -LiteralPath $yara -PathType Leaf)) {
        Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 `
            -Uri "https://github.com/VirusTotal/yara/releases/download/v4.6.0/yara-4.6.0-2443-win$bits.zip" -OutFile $archive
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sha) { throw 'The YARA package failed SHA-256 verification.' }
        Expand-Tool $archive @("yara$bits.exe", 'yara.exe') $yara
    }
    & $yara --version
    if ($LASTEXITCODE -eq -1073741515) {
        Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 -Uri "https://aka.ms/vc14/vc_redist.$Architecture.exe" -OutFile $runtime
        Assert-MicrosoftSignature $runtime
        $process = Start-Process -FilePath $runtime -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru -WindowStyle Hidden
        if ($process.ExitCode -notin @(0, 1638, 3010)) { throw "Visual C++ runtime installation failed (exit code $($process.ExitCode))." }
        & $yara --version
    }
    if ($LASTEXITCODE -ne 0) { throw "The YARA CLI could not start (exit code $LASTEXITCODE)." }

    $channel = Get-WinEvent -ListLog 'Microsoft-Windows-Sysmon/Operational' -ErrorAction SilentlyContinue
    if (-not $channel -and -not (Get-Service -Name Sysmon, Sysmon64 -ErrorAction SilentlyContinue)) {
        Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 -Uri 'https://download.sysinternals.com/files/Sysmon.zip' -OutFile $archive
        $name = if ([Environment]::Is64BitOperatingSystem) { 'Sysmon64.exe' } else { 'Sysmon.exe' }
        Expand-Tool $archive @($name) $sysmon
        Assert-MicrosoftSignature $sysmon
        Write-Host 'Installing Microsoft Sysmon under the Sysinternals license (https://learn.microsoft.com/sysinternals/license-terms).'
        $process = Start-Process -FilePath $sysmon -ArgumentList '-accepteula', '-i' -Wait -PassThru -WindowStyle Hidden
        if ($process.ExitCode -ne 0) { throw "Sysmon installation failed (exit code $($process.ExitCode))." }
    }
    $grantRead = Join-Path $PSScriptRoot 'grant-sysmon-read.ps1'
    & $grantRead
    foreach ($eventChannel in 'Security', 'Microsoft-Windows-Windows Defender/Operational') {
        # Some Windows editions omit Defender. Domain policy can also restrict a channel.
        try { & $grantRead -Channel $eventChannel }
        catch { Write-Warning "Check Vigiloom Agent read access to $eventChannel. $($_.Exception.Message)" }
    }
} finally {
    foreach ($temporary in @($archive, $sysmon, $runtime)) {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
}
