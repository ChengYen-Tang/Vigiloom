param([switch]$Purge)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as Administrator.' }
. (Join-Path $PSScriptRoot 'native.ps1')
. (Join-Path $PSScriptRoot 'service-operations.ps1')
$programRoot = Join-Path $env:ProgramFiles 'VigiloomAgent'
$agentRoot = Join-Path $programRoot 'Agent'
$maintenance = [IO.File]::Open((Join-Path $agentRoot 'repair.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
$stateRoot = Join-Path $env:ProgramData 'VigiloomAgent'
$backup = Join-Path $stateRoot 'Updater\service-backup.json'
$agentName = 'Vigiloom Agent'
$updaterName = 'Vigiloom Updater'
$agentRegistry = "HKLM:\SYSTEM\CurrentControlSet\Services\$agentName"
$updaterRegistry = "HKLM:\SYSTEM\CurrentControlSet\Services\$updaterName"
$expectedUpdater = '"' + (Join-Path $programRoot 'Updater\Vigiloom.Updater.exe') + '"'
$prefix = '"' + $agentRoot.TrimEnd('\') + '\'
function Get-ServiceConfiguration {
    $agent = Get-ItemProperty -LiteralPath $agentRegistry
    $updater = Get-ItemProperty -LiteralPath $updaterRegistry
    if (-not $agent.ImagePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        -not $agent.ImagePath.EndsWith('\Vigiloom.Agent.exe"', [StringComparison]::OrdinalIgnoreCase) -or
        $updater.ImagePath -ne $expectedUpdater -or $agent.ObjectName -ne 'NT SERVICE\Vigiloom Agent' -or
        $updater.ObjectName -ne 'LocalSystem') { throw 'Unexpected service configuration; no services were removed.' }
    return @{ AgentImage = $agent.ImagePath; AgentEnvironment = @($agent.Environment); UpdaterEnvironment = @($updater.Environment) }
}
$agentExists = Test-Path -LiteralPath $agentRegistry
$updaterExists = Test-Path -LiteralPath $updaterRegistry
if ($Purge -and -not $agentExists -and -not $updaterExists) {
    if (-not (Test-Path -LiteralPath $backup -PathType Leaf)) { throw 'No saved Vigiloom installation was found.' }
    $saved = Get-Content -LiteralPath $backup -Raw | ConvertFrom-Json
    if (-not $saved.AgentImage.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        -not $saved.AgentImage.EndsWith('\Vigiloom.Agent.exe"', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Unexpected saved service configuration; no files were removed.'
    }
} else {
    if (-not $agentExists -or -not $updaterExists) { throw 'Both Vigiloom services are required; no services were removed.' }
    [void](Get-ServiceConfiguration)
    Stop-VigiloomService $updaterName
    $lock = [IO.File]::Open((Join-Path $agentRoot 'updater.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $data = Get-ServiceConfiguration
        $data | ConvertTo-Json | Set-Content -LiteralPath $backup -Encoding UTF8
        Stop-VigiloomService $agentName
        if ($Purge) {
            try {
                $productType = Get-ItemPropertyValue -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions' -Name ProductType
                if ($productType -in 'WinNT', 'ServerNT') {
                    $sid = ([Security.Principal.NTAccount]::new('NT SERVICE', $agentName)).Translate([Security.Principal.SecurityIdentifier])
                    if ($sid -in (Get-LocalGroupMember -SID 'S-1-5-32-558').SID) {
                        Remove-LocalGroupMember -SID 'S-1-5-32-558' -Member "NT SERVICE\$agentName"
                    }
                }
            } catch { Write-Warning "Could not clean up performance counter membership. $($_.Exception.Message)" }
        }
        [Vigiloom.Setup.Native]::Delete($agentName)
        [Vigiloom.Setup.Native]::Delete($updaterName)
    } finally { $lock.Dispose() }
}
} finally { $maintenance.Dispose() }
if ($Purge) {
    foreach ($task in @(Get-ScheduledTask -TaskName 'Vigiloom-Updater-*' -ErrorAction SilentlyContinue)) {
        if ($task.TaskName -cmatch '^Vigiloom-Updater-[0-9a-fA-F]{32}$') {
            Unregister-ScheduledTask -InputObject $task -Confirm:$false
        }
    }
    foreach ($path in @($programRoot, $stateRoot)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
    foreach ($source in @('Vigiloom.Agent', 'Vigiloom.Updater')) {
        if ([Diagnostics.EventLog]::SourceExists($source) -and [Diagnostics.EventLog]::LogNameFromSourceName($source, '.') -eq 'Application') {
            [Diagnostics.EventLog]::DeleteEventSource($source)
        }
    }
    Write-Host 'Vigiloom Agent and Updater were removed from this computer.'
} else {
    Write-Host 'Vigiloom services were removed. Identity, queued data, settings and installed versions were retained.'
    Write-Host 'Run restore.ps1 from the installed Tools directory to restore this installation.'
}
Write-Host 'Removing locally does not delete or revoke the Agent on the central platform.'
