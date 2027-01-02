# Requires Windows PowerShell 5.1 started as Administrator.
param([string]$Server, [switch]$VerifyCertificate)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Start Windows PowerShell as Administrator before running this installer.'
}
. (Join-Path $PSScriptRoot 'platform.ps1')
$version = [Environment]::OSVersion.Version
if (-not (Test-AgentWindowsVersion $version)) {
    throw 'This Agent requires Windows 10 version 1607 or later, or Windows Server 2016 or later, within the .NET 11 support policy.'
}

$bundle = $PSScriptRoot
$stage = (New-Item -Path $env:ProgramFiles -Name ([IO.Path]::GetRandomFileName()) -ItemType Directory).FullName
try {
    Expand-AgentPayload $stage
    $agentSource = Join-Path $stage 'agent'
    $updaterSource = Join-Path $stage 'updater'
    $programRoot = Join-Path $env:ProgramFiles 'VigiloomAgent'
    $stateRoot = Join-Path $env:ProgramData 'VigiloomAgent'
    $agentRoot = Join-Path $programRoot 'Agent\initial'
    $updaterRoot = Join-Path $programRoot 'Updater'
    $agentState = Join-Path $stateRoot 'Agent'
    $updaterState = Join-Path $stateRoot 'Updater'
    $agentName = 'Vigiloom Agent'
    $updaterName = 'Vigiloom Updater'
    foreach ($file in @((Join-Path $agentSource 'Vigiloom.Agent.exe'), (Join-Path $updaterSource 'Vigiloom.Updater.exe'),
        (Join-Path $bundle 'native.ps1'), (Join-Path $bundle 'service-operations.ps1'), (Join-Path $bundle 'remove.ps1'), (Join-Path $bundle 'restore.ps1'), (Join-Path $bundle 'change-server.ps1'),
        (Join-Path $bundle 'install-dependencies.ps1'), (Join-Path $bundle 'grant-sysmon-read.ps1'))) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw 'The installer bundle is incomplete.' }
    }
    $architecture = Get-AgentExecutableArchitecture (Join-Path $agentSource 'Vigiloom.Agent.exe')
    if ((Get-AgentExecutableArchitecture (Join-Path $updaterSource 'Vigiloom.Updater.exe')) -ne $architecture) {
        throw 'Agent and Updater must have the same Windows architecture.'
    }
    if ($architecture -eq 'x64' -and -not [Environment]::Is64BitOperatingSystem) {
        throw 'This x64 Agent package requires a 64-bit Windows system; use the x86 package instead.'
    }
    if ((Test-Path -LiteralPath $programRoot) -or (Test-Path -LiteralPath $stateRoot) -or
        (Get-Service -Name $agentName -ErrorAction SilentlyContinue) -or (Get-Service -Name $updaterName -ErrorAction SilentlyContinue)) {
        throw 'An existing Vigiloom Agent installation or state was found. It will not be overwritten.'
    }

    # Check both self-contained runtimes before requesting enrollment or creating services.
    foreach ($executable in @((Join-Path $agentSource 'Vigiloom.Agent.exe'), (Join-Path $updaterSource 'Vigiloom.Updater.exe'))) {
        try { & $executable check-runtime }
        catch { throw "The bundled Agent or Updater could not start. Check the Windows runtime dependencies. $($_.Exception.Message)" }
        if ($LASTEXITCODE -ne 0) { throw 'The bundled Agent or Updater could not start. Check the Windows runtime dependencies.' }
    }

    $serverText = if ($Server) { $Server } else { Read-Host 'Vigiloom server URL' }
    $parsedServer = $null
    if (-not [Uri]::TryCreate($serverText, [UriKind]::Absolute, [ref]$parsedServer) -or $parsedServer.Scheme -notin @('http', 'https') -or
        $parsedServer.UserInfo -or $parsedServer.Query -or $parsedServer.Fragment) { throw 'Enter an HTTP or HTTPS URL without credentials, query or fragment.' }
    $serverText = $parsedServer.AbsoluteUri.TrimEnd('/') + '/'
    if ($parsedServer.Scheme -eq 'https' -and -not $VerifyCertificate) {
        [Console]::Error.WriteLine('Warning: Agent and Updater will not verify the Gateway certificate. Use -VerifyCertificate to require a trusted certificate.')
    }
    if ($VerifyCertificate -and $parsedServer.Scheme -ne 'https') { throw '-VerifyCertificate requires an HTTPS Gateway URL.' }
    $previousCheck = $env:VIGILOOM_AGENT_VERIFY_CERTIFICATE
    try {
        $env:VIGILOOM_AGENT_VERIFY_CERTIFICATE = $VerifyCertificate.IsPresent.ToString()
        $ticket = & (Join-Path $agentSource 'Vigiloom.Agent.exe') install-prepare $serverText
        if ($LASTEXITCODE -ne 0 -or -not $ticket) { throw 'Could not prepare installation. Check administrator credentials and Vigiloom Server version.' }
    } finally {
        $env:VIGILOOM_AGENT_VERIFY_CERTIFICATE = $previousCheck
    }

    . (Join-Path $bundle 'native.ps1')

    function New-ProtectedDirectory([string]$Path, [Security.Principal.SecurityIdentifier]$Owner,
        [Security.Principal.SecurityIdentifier[]]$FullAccess, [Security.Principal.SecurityIdentifier]$Traverse) {
        $security = New-Object Security.AccessControl.DirectorySecurity
        $security.SetAccessRuleProtection($true, $false)
        $security.SetOwner($Owner)
        $inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
        foreach ($sid in $FullAccess) {
            $rule = New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', $inherit, 'None', 'Allow')
            $security.AddAccessRule($rule)
        }
        if ($Traverse) {
            $rule = New-Object Security.AccessControl.FileSystemAccessRule($Traverse, 'ReadAndExecute', 'None', 'None', 'Allow')
            $security.AddAccessRule($rule)
        }
        [void][IO.Directory]::CreateDirectory($Path, $security)
    }

    $agentCreated = $false
    $updaterCreated = $false
    $programCreated = $false
    $stateCreated = $false
    $activated = $false
    $createdEventSources = [Collections.Generic.List[string]]::new()
    try {
        [Vigiloom.Setup.Native]::EnableRestorePrivilege()
        # The low-privilege Agent cannot register its own Windows event source.
        foreach ($source in @('Vigiloom.Agent', 'Vigiloom.Updater')) {
            if ([Diagnostics.EventLog]::SourceExists($source)) {
                if ([Diagnostics.EventLog]::LogNameFromSourceName($source, '.') -ne 'Application') {
                    throw "Windows event source $source is already registered to a different log."
                }
            } else {
                [Diagnostics.EventLog]::CreateEventSource($source, 'Application')
                $createdEventSources.Add($source)
            }
        }
        [Vigiloom.Setup.Native]::Create($agentName, ('"' + (Join-Path $agentRoot 'Vigiloom.Agent.exe') + '"'), 'NT SERVICE\Vigiloom Agent', $true)
        $agentCreated = $true
        [Vigiloom.Setup.Native]::Create($updaterName, ('"' + (Join-Path $updaterRoot 'Vigiloom.Updater.exe') + '"'), $null, $false)
        $updaterCreated = $true
        $agentSid = ([Security.Principal.NTAccount]::new('NT SERVICE', $agentName)).Translate([Security.Principal.SecurityIdentifier])
        $systemSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
        $adminsSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
        New-ProtectedDirectory $stateRoot $adminsSid @($systemSid, $adminsSid) $agentSid
        $stateCreated = $true
        New-ProtectedDirectory $agentState $agentSid @($agentSid, $systemSid, $adminsSid) $null
        New-ProtectedDirectory $updaterState $adminsSid @($systemSid, $adminsSid) $null
        [void](New-Item -ItemType Directory -Path $programRoot)
        $programCreated = $true
        $toolsRoot = Join-Path $programRoot 'Tools'
        [void](New-Item -ItemType Directory -Path $agentRoot, $updaterRoot, $toolsRoot -Force)
        Copy-Item -LiteralPath (Join-Path $bundle 'native.ps1'), (Join-Path $bundle 'service-operations.ps1'), (Join-Path $bundle 'remove.ps1'), (Join-Path $bundle 'restore.ps1'), (Join-Path $bundle 'change-server.ps1') -Destination $toolsRoot
        try {
            $env:VIGILOOM_AGENT_VERIFY_CERTIFICATE = $VerifyCertificate.IsPresent.ToString()
            & (Join-Path $bundle 'install-dependencies.ps1') -ToolsDirectory $toolsRoot -Architecture $architecture `
                -Downloader (Join-Path $updaterSource 'Vigiloom.Updater.exe') -Server $serverText -Ticket $ticket
            Copy-Item -Path (Join-Path $agentSource '*') -Destination $agentRoot -Recurse -Force
            Copy-Item -Path (Join-Path $updaterSource '*') -Destination $updaterRoot -Recurse -Force
            $registration = $ticket | & (Join-Path $agentSource 'Vigiloom.Agent.exe') install-complete $serverText
            if ($LASTEXITCODE -ne 0) { throw 'Could not register this computer with Vigiloom.' }
        } finally {
            $ticket = $null
            $env:VIGILOOM_AGENT_VERIFY_CERTIFICATE = $previousCheck
        }
        $parts = "$registration".Trim() -split ' ', 2
        if ($parts.Count -ne 2) { throw 'The platform returned invalid registration information.' }
        $device, $enrollment = $parts
        $registration = $null
        $bytes = [Text.Encoding]::ASCII.GetBytes($enrollment)
        try { [IO.File]::WriteAllBytes((Join-Path $agentState 'enrollment.pending'), $bytes) }
        finally { [Array]::Clear($bytes, 0, $bytes.Length); $enrollment = $null }
        $activated = $true
        $agentRegistry = "HKLM:\SYSTEM\CurrentControlSet\Services\$agentName"
        $updaterRegistry = "HKLM:\SYSTEM\CurrentControlSet\Services\$updaterName"
        New-ItemProperty -LiteralPath $agentRegistry -Name Environment -PropertyType MultiString -Value @(
            "VIGILOOM_AGENT_VERIFY_CERTIFICATE=$($VerifyCertificate.IsPresent)",
            "Vigiloom__Agent__Server=$serverText", "Vigiloom__Agent__StateDirectory=$agentState",
            "Vigiloom__Agent__ToolsDirectory=$toolsRoot", 'Vigiloom__Agent__UpdaterPipe=Vigiloom.Updater') | Out-Null
        New-ItemProperty -LiteralPath $updaterRegistry -Name Environment -PropertyType MultiString -Value @(
            "VIGILOOM_AGENT_VERIFY_CERTIFICATE=$($VerifyCertificate.IsPresent)",
            "Vigiloom__Updater__Server=$serverText", "Vigiloom__Updater__DeviceId=$device",
            "Vigiloom__Updater__InstallationRoot=$(Join-Path $programRoot 'Agent')", "Vigiloom__Updater__StateDirectory=$updaterState",
            "Vigiloom__Updater__AgentSid=$($agentSid.Value)") | Out-Null
        Start-Service -Name $updaterName
        Start-Service -Name $agentName
        Write-Host 'Vigiloom Agent and Updater services are installed. Check enrollment status in Vigiloom.'
    }
    catch {
        $enrollment = $null
        if ($activated) {
            Write-Warning 'Service startup failed. The installation and Agent identity have been retained for diagnosis.'
        } else {
            if ($updaterCreated) { Stop-Service -Name $updaterName -ErrorAction SilentlyContinue; [Vigiloom.Setup.Native]::Delete($updaterName) }
            if ($agentCreated) { [Vigiloom.Setup.Native]::Delete($agentName) }
            if ($programCreated) { Remove-Item -LiteralPath $programRoot -Recurse -Force }
            if ($stateCreated) { Remove-Item -LiteralPath $stateRoot -Recurse -Force }
            foreach ($source in $createdEventSources) {
                try { [Diagnostics.EventLog]::DeleteEventSource($source) }
                catch { Write-Warning "Could not remove newly created event source $source." }
            }
            Write-Warning 'Installation failed before Agent startup; newly created installation files were removed.'
        }
        throw
    }
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
