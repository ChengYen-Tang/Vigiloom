# Run from the extracted Agent bundle or the installed Tools directory.
param([string]$Server)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as Administrator.' }
. (Join-Path $PSScriptRoot 'service-operations.ps1')

$agent = 'Vigiloom Agent'
$updater = 'Vigiloom Updater'
$agentKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$agent"
$updaterKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$updater"
function Get-ServiceSetting([string[]]$values, [string]$key) {
    $lines = @($values | Where-Object { $_.StartsWith("$key=", [StringComparison]::OrdinalIgnoreCase) })
    if ($lines.Count -ne 1 -or $lines[0].Length -le $key.Length + 1) { throw "Missing or ambiguous setting: $key" }
    return $lines[0].Substring($key.Length + 1)
}
function Set-AgentCommand([string]$command) {
    $service = Get-CimInstance Win32_Service -Filter "Name='$agent'"
    $change = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{ PathName = $command }
    if ($change.ReturnValue -ne 0) { throw "Cannot configure Agent maintenance (code $($change.ReturnValue))." }
}
function Invoke-ServerChange([string]$action) {
    # The service account owns the DPAPI key. Keep the administrator out of the identity vault.
    $controller = Get-Service -Name $agent
    try {
        Set-AgentCommand ('"' + $helper + '" change-server')
        $controller.Start([string[]]@($action, $Server, $device))
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 200
            $controller.Refresh()
            if ($controller.Status -eq 'Running') {
                if ($action -eq 'apply') { $script:changed = $true }
                return
            }
            if ($controller.Status -eq 'Stopped') { break }
        } while ($watch.Elapsed.TotalSeconds -lt 65)
        throw "Agent maintenance failed ($action). Check the URL, registration and Windows Application log."
    } finally {
        $controller.Dispose()
        try { Stop-VigiloomService $agent }
        finally { Set-AgentCommand $originalCommand }
    }
}

$agentService = Get-ItemProperty -LiteralPath $agentKey
$updaterService = Get-ItemProperty -LiteralPath $updaterKey
if ($agentService.ObjectName -ne 'NT SERVICE\Vigiloom Agent' -or $updaterService.ObjectName -ne 'LocalSystem') {
    throw 'Unexpected Vigiloom service accounts.'
}
$agentEnv = $agentService.Environment
$updaterEnv = $updaterService.Environment
$root = [IO.Path]::GetFullPath((Get-ServiceSetting $updaterEnv 'Vigiloom__Updater__InstallationRoot'))
if ((Split-Path -Leaf $root) -ne 'Agent' -or
    $updaterService.ImagePath -ne ('"' + (Join-Path (Split-Path -Parent $root) 'Updater\Vigiloom.Updater.exe') + '"')) {
    throw 'Unexpected Agent installation root.'
}
$device = Get-ServiceSetting $updaterEnv 'Vigiloom__Updater__DeviceId'
$old = Get-ServiceSetting $agentEnv 'Vigiloom__Agent__Server'
$other = Get-ServiceSetting $updaterEnv 'Vigiloom__Updater__Server'
if ($old.TrimEnd('/') -cne $other.TrimEnd('/')) { throw 'Agent and Updater server settings disagree.' }
$verify = [bool]::Parse((Get-ServiceSetting $agentEnv 'VIGILOOM_AGENT_VERIFY_CERTIFICATE'))
if ($verify -ne [bool]::Parse((Get-ServiceSetting $updaterEnv 'VIGILOOM_AGENT_VERIFY_CERTIFICATE'))) {
    throw 'Check the certificate settings for both services.'
}
Write-Host "Current Vigiloom server: $old"
if (-not $Server) { $Server = Read-Host 'New Vigiloom server URL' }
$url = $null
if (-not [Uri]::TryCreate($Server, [UriKind]::Absolute, [ref]$url) -or $url.Scheme -notin @('http','https') -or
    $url.UserInfo -or $url.Query -or $url.Fragment) { throw 'Enter an HTTP or HTTPS URL without credentials, query or fragment.' }
if ($verify -and $url.Scheme -ne 'https') { throw 'Certificate verification requires HTTPS.' }
if (-not $verify) { Write-Warning 'The Agent will authenticate to the supplied URL without verifying the Gateway certificate.' }
$Server = $url.AbsoluteUri.TrimEnd('/') + '/'
$maintenance = [IO.File]::Open((Join-Path $root 'repair.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$stage = $null
try {
    if ((Compare-Object $agentEnv (Get-ItemProperty -LiteralPath $agentKey).Environment) -or
        (Compare-Object $updaterEnv (Get-ItemProperty -LiteralPath $updaterKey).Environment)) {
        throw 'Service configuration changed. Run the command again.'
    }
    if ($PSScriptRoot -eq (Join-Path (Split-Path -Parent $root) 'Tools')) {
        $helper = Join-Path $root 'initial\Vigiloom.Agent.exe'
    } else {
        $stage = (New-Item -Path $root -Name ([IO.Path]::GetRandomFileName()) -ItemType Directory).FullName
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'payload\agent') -Destination $stage -Recurse
        $helper = Join-Path $stage 'agent\Vigiloom.Agent.exe'
    }
    & $helper check-runtime
    if ($LASTEXITCODE -ne 0) { throw 'The bundled Agent cannot start on this host.' }
    $agentRunning = (Get-Service -Name $agent).Status -eq 'Running'
    $updaterRunning = (Get-Service -Name $updater).Status -eq 'Running'
    $changed = $false
    try {
        Stop-VigiloomService $updater
        Stop-VigiloomService $agent
        $originalCommand = (Get-ItemProperty -LiteralPath $agentKey).ImagePath
        if ($originalCommand -notmatch '^"([^"]+\\Vigiloom\.Agent\.exe)"$' -or
            -not $Matches[1].StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Unexpected Agent service configuration.'
        }
        Write-Host 'Checking the registered Agent and device at the new Gateway...'
        Invoke-ServerChange 'apply'
        $replacement = $Server.Replace('$', '$$')
        Set-ItemProperty -LiteralPath $agentKey -Name Environment -Value ([string[]]($agentEnv -replace '^Vigiloom__Agent__Server=.*$', "Vigiloom__Agent__Server=$replacement"))
        Set-ItemProperty -LiteralPath $updaterKey -Name Environment -Value ([string[]]($updaterEnv -replace '^Vigiloom__Updater__Server=.*$', "Vigiloom__Updater__Server=$replacement"))
        Start-Service -Name $updater
        Start-Service -Name $agent
        Start-Sleep -Seconds 2
        foreach ($name in @($agent, $updater)) {
            if ((Get-Service -Name $name).Status -ne 'Running') { throw "$name stopped during startup." }
        }
    } catch {
        Write-Warning 'Server change failed. Restoring the previous configuration.'
        if ($changed) {
            Stop-VigiloomService $updater
            Stop-VigiloomService $agent
            Set-ItemProperty -LiteralPath $agentKey -Name Environment -Value $agentEnv
            Set-ItemProperty -LiteralPath $updaterKey -Name Environment -Value $updaterEnv
            Invoke-ServerChange 'restore'
        }
        if ($updaterRunning) { Start-Service -Name $updater }
        if ($agentRunning) { Start-Service -Name $agent }
        throw
    }
    Write-Host "Verified the existing identity. Agent and Updater are running with $Server"
} finally {
    $maintenance.Dispose()
    if ($stage -and (Split-Path -Parent $stage) -eq $root -and
        (Get-ItemProperty -LiteralPath $agentKey).ImagePath -notlike "*$stage*") {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
