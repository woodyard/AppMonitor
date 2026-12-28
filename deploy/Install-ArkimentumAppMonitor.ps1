#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs or upgrades the Arkimentum AppMonitor agent (Windows service + tray agent).

.DESCRIPTION
    Run this elevated on the target machine, from an expanded release package that contains the
    Service\, Tray\ and Admin\ folders produced by deploy\Build-Release.ps1.

    The script is idempotent: running it again upgrades the binaries in place, keeps the existing
    configuration, and only re-creates what is missing.

    What it does:
      1. Copies Tray\, Admin\ and Service\ next to the installed folders (<InstallDir>\Service.new and so
         on) while the agent is still running, so that a full disk or a copy that fails or is
         interrupted leaves the installed agent as it is.
      2. Stops the ArkimentumAppMonitor service and any running tray/admin/service processes, and puts the
         new folders in place by renaming (files still in use are retried after stopping their processes
         again); the replaced ones are deleted once the service runs. Where that is not possible - too
         little disk space for a second copy, a folder that cannot be renamed - the files are mirrored
         into the installed folder instead. Creates the all-users Start Menu shortcut for the admin
         console (unless -NoAdminConsole). Should anything fail before the service is running again, it
         is started with the binaries in place and the script fails.
      3. Creates %ProgramData%\Arkimentum\AppMonitor\Logs (the service writes there as LocalSystem;
         the tray agent logs to each user's %LOCALAPPDATA% and needs no shared folder) and sets the
         permissions of the data folder: SYSTEM and Administrators write, Users read.
      4. Creates the ArkimentumAppMonitor service (LocalSystem, delayed auto-start), or reconfigures it
         in place when it exists (it is never deleted here), including description and failure/restart
         actions.
      5. Registers the "Arkimentum AppMonitor" event log source in the Application log.
      6. Writes default preferences under HKLM\SOFTWARE\Arkimentum\AppMonitor - only values that do not
         exist yet or that are passed on the command line - plus optional sample app policies.
      7. Adds the HKLM Run value ArkimentumAppMonitorTray as a logon fallback for the tray agent.
      8. Starts the service and launches the tray agent for the current interactive user.
      9. Runs the prerequisite check once (Arkimentum.AppMonitor.Service.exe --prerequisites), which
         installs or repairs winget for the SYSTEM account when needed. -SkipPrerequisites leaves it
         out; a failure is reported but never fails the installation.

    Group Policy (HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor) always wins over the preference values
    written here. This script never touches the Policies key.

    Cloud service: pass -CloudServerUrl, -CloudOrganizationId and -CloudEnrollmentKey to enrol the
    device in an organization. Those three values are the only ones that have to be provisioned per
    device; everything else can then come from the organization configuration in the cloud. See
    docs\Cloud.md.

    A cloud parameter you do not pass leaves the existing registry value untouched, so re-running the
    installer never un-configures a device by omission; passing one always overwrites (which is how an
    enrollment key is rotated). Passing an empty string ('') writes an empty value, which the agent
    reads as "not configured" - that is how you disconnect a device from the cloud.

    Unattended use: the script asks no questions and reads nothing from the console, so it can be run
    by Intune, by an RMM or by the agent's own self-updater (which expands a release package to a temp
    folder and calls this script with -SourceRoot <temp folder> as SYSTEM). Nothing but the default of
    -SourceRoot depends on where the script itself lives. Use -LogFile to capture a transcript when
    there is no console to read.

.PARAMETER SourceRoot
    Folder containing the Service\, Tray\ and Admin\ subfolders. Default: the folder this script is in.
    The self-updater passes a temporary folder here; the script never assumes it is the install folder
    or that it survives the run.

.PARAMETER InstallDir
    Install root. Default: %ProgramFiles%\Arkimentum\AppMonitor.
    Binaries land in <InstallDir>\Service, <InstallDir>\Tray and <InstallDir>\Admin.

.PARAMETER ScanIntervalMinutes
    Preference value ScanIntervalMinutes (5-10080). Default when not yet configured: 240. An existing
    value is only replaced when you pass the parameter.

.PARAMETER NotificationIntervalMinutes
    Preference value NotificationIntervalMinutes (1-10080). Default when not yet configured: 240. An
    existing value is only replaced when you pass the parameter.

.PARAMETER LogLevel
    Preference value LogLevel. Default when not yet configured: Information. An existing value is only
    replaced when you pass the parameter.

.PARAMETER CloudServerUrl
    Preference value CloudServerUrl (REG_SZ): base URL of the AppMonitor cloud API, for example
    https://appmonitor-contoso.azurewebsites.net. Must be https. Only written when you pass it; an
    existing value is left alone otherwise. Empty = the agent works stand-alone.

.PARAMETER CloudOrganizationId
    Preference value CloudOrganizationId (REG_SZ): the organization GUID from the cloud service's
    Enrollment page. Only written when you pass it.

.PARAMETER CloudEnrollmentKey
    Preference value CloudEnrollmentKey (REG_SZ): the organization enrollment key. The service uses it
    once, exchanges it for a per-device key stored DPAPI-protected in
    %ProgramData%\Arkimentum\AppMonitor\device.credential, and never sends it again. Only written when
    you pass it. It is masked in the summary this script prints.

.PARAMETER AgentUpdateFeedUrl
    Preference value AgentUpdateFeedUrl (REG_SZ): the release feed the self-updater reads - a GitHub
    latest-release API URL (https://api.github.com/repos/OWNER/REPO/releases/latest), a direct
    manifest.json URL, or 'cloud' for the cloud API's release mirror. Empty = the default feed, the
    official AppMonitor releases on GitHub. Only written when you pass it.

.PARAMETER NoAutoUpdate
    Write AgentAutoUpdate = 0, so the agent never updates itself. Use this when the agent is packaged
    and deployed by Intune, Configuration Manager or an RMM. Without the switch the value is left
    alone (built-in default: 1 = the agent updates itself).

.PARAMETER LogFile
    Append a transcript of this run to a file. Useful when the script is run with no console attached
    (self-update, Intune Win32 app, scheduled task). The folder is created if necessary; a transcript
    that cannot be started is reported as a warning and never fails the installation.

.PARAMETER NoStart
    Install and configure, but do not start the service or the tray agent.

.PARAMETER NoSampleApps
    Do not create the sample Apps\<AppId> subkeys.

.PARAMETER SkipPrerequisites
    Do not run the prerequisite check after the service has been started. By default the installer runs
    <InstallDir>\Service\Arkimentum.AppMonitor.Service.exe --prerequisites once, which installs or
    repairs winget (the Microsoft.DesktopAppInstaller package) for the SYSTEM account when it is
    missing or too old. That needs outbound HTTPS to github.com, aka.ms, nuget.org and the PowerShell
    Gallery; use this switch on isolated machines where winget is provisioned in the image. A failing
    check never fails the installation - it is reported as a warning.

.PARAMETER NoAdminConsole
    Do not create the all-users Start Menu shortcut "Arkimentum AppMonitor Admin" (and remove it if a
    previous install created one). The Admin\ binaries are still copied, so the console can be started
    from <InstallDir>\Admin\Arkimentum.AppMonitor.Admin.exe. It opens on the organization pages; the
    per-machine pages (--local) and the headless --export / --import are deprecated.

.PARAMETER Force
    Overwrite the values of the sample apps that already exist instead of leaving them alone. Nothing
    else: general preferences are only replaced by the parameters passed on the command line, and an
    existing service is always reconfigured in place. (Agents up to 1.1.58 pass -Force when they update
    themselves, together with -NoSampleApps.)

.EXAMPLE
    .\Install-ArkimentumAppMonitor.ps1

.EXAMPLE
    .\Install-ArkimentumAppMonitor.ps1 -ScanIntervalMinutes 120 -LogLevel Debug -NoSampleApps

.EXAMPLE
    # Managed by the cloud: provision the three connection values and let the organization
    # configuration supply everything else.
    .\Install-ArkimentumAppMonitor.ps1 -NoSampleApps `
        -CloudServerUrl 'https://appmonitor-contoso.azurewebsites.net' `
        -CloudOrganizationId '3f2504e0-4f89-11d3-9a0c-0305e82c3301' `
        -CloudEnrollmentKey 'ek_live_9c1f...' `
        -LogFile "$env:ProgramData\Arkimentum\AppMonitor\Logs\install.log"

.NOTES
    Uninstall with Uninstall-ArkimentumAppMonitor.ps1.
    Configuration reference: docs\Registry.md. Cloud service: docs\Cloud.md.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$SourceRoot = $PSScriptRoot,

    [string]$InstallDir = (Join-Path $env:ProgramFiles 'Arkimentum\AppMonitor'),

    [ValidateRange(5, 10080)]
    [int]$ScanIntervalMinutes = 240,

    [ValidateRange(1, 10080)]
    [int]$NotificationIntervalMinutes = 240,

    [ValidateSet('Trace', 'Debug', 'Information', 'Warning', 'Error')]
    [string]$LogLevel = 'Information',

    # ---- cloud service (docs\Cloud.md). Only written when passed; existing values stay as they are.
    [AllowEmptyString()]
    [string]$CloudServerUrl,

    [AllowEmptyString()]
    [string]$CloudOrganizationId,

    [AllowEmptyString()]
    [string]$CloudEnrollmentKey,

    [AllowEmptyString()]
    [string]$AgentUpdateFeedUrl,

    [switch]$NoAutoUpdate,

    [string]$LogFile,

    [switch]$NoStart,
    [switch]$NoSampleApps,
    [switch]$NoAdminConsole,
    [switch]$SkipPrerequisites,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# Never wait for a console answer: this script also runs unattended (Intune, RMM, the agent's own
# self-updater as SYSTEM with no console at all). ShouldProcess prompts only at ConfirmPreference,
# which is left at High; no cmdlet below is High-impact, so nothing prompts.
$ConfirmPreference = 'High'

# --------------------------------------------------------------------------------- 64-bit host

# These three functions are the same in Uninstall-ArkimentumAppMonitor.ps1: each script has to work on its own.
function ConvertTo-CommandLine {
    <#
        Joins arguments the way Windows programs take them apart again. Windows PowerShell does not do that for an argument
        with quotes of its own (the quotes around the service path were lost, and the path was registered without them), nor
        for an empty one, which it leaves out.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string[]]$Arguments)
    $quoted = foreach ($argument in $Arguments) {
        if ($argument -and $argument -notmatch '[\s"]') { $argument; continue }
        # Backslashes count double only in front of a quote, the closing one included.
        '"' + (($argument -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
    }
    return ($quoted -join ' ')
}

function Get-ForwardedArgument {
    <# The parameters this script was given, as arguments for "powershell.exe -File". Switches only when they were given. #>
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Parameters)
    foreach ($entry in $Parameters.GetEnumerator()) {
        $value = [string]$entry.Value
        if ($entry.Value -is [System.Management.Automation.SwitchParameter]) {
            if ($entry.Value.IsPresent) { '-{0}' -f $entry.Key }
        }
        elseif ($value -match '^[-\u2013\u2014\u2015]') {
            # As an argument of its own, a value with a dash in front would be taken for a parameter name.
            '-{0}:{1}' -f $entry.Key, $value
        }
        else {
            '-{0}' -f $entry.Key
            $value   # also when it is empty: '' un-configures a cloud value, leaving it out keeps it
        }
    }
}

function Invoke-NativeHost {
    <#
        Runs a script in the PowerShell at -HostPath with the given parameters and returns its exit code. The console, the
        redirected output and the current folder (relative paths) are the ones of this process.
    #>
    param(
        [Parameter(Mandatory)][string]$HostPath,
        [Parameter(Mandatory)][string]$ScriptPath,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Parameters
    )
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $HostPath
    $start.Arguments = ConvertTo-CommandLine (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ScriptPath) + @(Get-ForwardedArgument $Parameters))
    $start.WorkingDirectory = (Get-Location -PSProvider FileSystem).ProviderPath
    $start.UseShellExecute = $false
    # The module folders of PowerShell 7 are of no use to Windows PowerShell; without the variable it finds its own.
    if ($PSVersionTable.PSVersion.Major -gt 5) { $start.EnvironmentVariables.Remove('PSModulePath') }
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        return $process.ExitCode
    } finally { $process.Dispose() }
}

# The Intune Management Extension, many RMM agents and some scheduled tasks start "powershell.exe" as a 32-bit
# process. There HKLM\SOFTWARE is redirected to WOW6432Node, where the agent never looks, and the service binary
# is x64. Re-launch this script in the native 64-bit host with the same parameters and hand its exit code back,
# so a plain "powershell.exe -File Install-ArkimentumAppMonitor.ps1 ..." install command works from anywhere.
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    $nativeHost = Join-Path $env:WINDIR 'SysNative\WindowsPowerShell\v1.0\powershell.exe'
    if (Test-Path -LiteralPath $nativeHost) {
        exit (Invoke-NativeHost -HostPath $nativeHost -ScriptPath $PSCommandPath -Parameters $PSBoundParameters)
    }
}

# --------------------------------------------------------------------------------- transcript

$script:TranscriptStarted = $false
if ($LogFile) {
    try {
        $logFolder = Split-Path -Parent $LogFile
        if ($logFolder -and -not (Test-Path -LiteralPath $logFolder)) {
            New-Item -ItemType Directory -Path $logFolder -Force | Out-Null
        }
        Start-Transcript -LiteralPath $LogFile -Append -ErrorAction Stop | Out-Null
        $script:TranscriptStarted = $true
    } catch {
        Write-Warning ("Could not start the transcript at {0}: {1}" -f $LogFile, $_.Exception.Message)
    }
}

# --------------------------------------------------------------------------------- constants

$ServiceName        = 'ArkimentumAppMonitor'
$ServiceDisplayName = 'Arkimentum AppMonitor Agent'
$ServiceDescription = 'Monitors configured applications for updates from winget and vendor web sites, notifies users and installs updates according to policy.'
$ServiceExeName     = 'Arkimentum.AppMonitor.Service.exe'
$TrayExeName        = 'Arkimentum.AppMonitor.Tray.exe'
$AdminExeName       = 'Arkimentum.AppMonitor.Admin.exe'
$AdminShortcutName  = 'Arkimentum AppMonitor Admin'
$StartMenuFolder    = 'Arkimentum'
$EventLogSource     = 'Arkimentum AppMonitor'
$RunValueName       = 'ArkimentumAppMonitorTray'
$RunKey             = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$PreferenceKey      = 'HKLM:\SOFTWARE\Arkimentum\AppMonitor'
$PolicyKey          = 'HKLM:\SOFTWARE\Policies\Arkimentum\AppMonitor'
$ProgramDataRoot    = Join-Path $env:ProgramData 'Arkimentum\AppMonitor'
$LogDirectory       = Join-Path $ProgramDataRoot 'Logs'

$script:StepNumber = 0
# True while this run has the service stopped (see the trap after "Stopping the service").
$script:AgentDown = $false
# True while payload folders are being replaced.
$script:PayloadSwitching = $false
$script:ScExitCode = 0

function Write-Step {
    param([Parameter(Mandatory)][string]$Message)
    $script:StepNumber++
    Write-Host ''
    Write-Host ("[{0}] {1}" -f $script:StepNumber, $Message) -ForegroundColor Cyan
}

function Write-Info {
    param([Parameter(Mandatory)][string]$Message)
    Write-Host "    $Message"
}

# --------------------------------------------------------------------------------- helpers

function Assert-Native64Bit {
    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        throw 'Run this script in 64-bit PowerShell. A 32-bit host would write the configuration to the WOW6432Node redirected registry view, where the agent does not look.'
    }
}

function Get-ServiceOrNull {
    param([Parameter(Mandatory)][string]$Name)
    Get-Service -Name $Name -ErrorAction SilentlyContinue
}

function Invoke-Sc {
    <# Runs sc.exe and returns its output; the exit code is in $script:ScExitCode. #>
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [switch]$IgnoreFailure
    )
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = "$env:SystemRoot\System32\sc.exe"
    $start.Arguments = ConvertTo-CommandLine $Arguments
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd().Trim()
        $process.WaitForExit()
        $script:ScExitCode = $process.ExitCode
    } finally { $process.Dispose() }
    if ($script:ScExitCode -ne 0 -and -not $IgnoreFailure) {
        throw ("sc.exe {0} failed with exit code {1}: {2}" -f ($Arguments -join ' '), $script:ScExitCode, $output)
    }
    return $output
}

function Set-AgentService {
    <#
        Creates the service, or reconfigures the existing one in place, and returns which of the two it was. An existing
        service is never deleted first: while any process holds a handle to it (the Services console, monitoring software)
        Windows only marks it for deletion, a new one cannot be created, and the device is left without its agent. A service
        that somebody else has marked for deletion is waited for.
    #>
    param([int]$TimeoutSeconds = 60)
    $definition = @('binPath=', ('"{0}"' -f $serviceExe), 'start=', 'delayed-auto',
                    'obj=', 'LocalSystem', 'DisplayName=', $ServiceDisplayName)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $verb = if (Get-ServiceOrNull -Name $ServiceName) { 'config' } else { 'create' }
        $output = Invoke-Sc -Arguments (@($verb, $ServiceName) + $definition) -IgnoreFailure
        $code = $script:ScExitCode
        if ($code -eq 0) { return $verb }
        # 1060 = it has gone since it was looked up, 1072 = marked for deletion, 1073 = it exists after all
        if (@(1060, 1072, 1073) -notcontains $code -or (Get-Date) -ge $deadline) {
            throw ("sc.exe {0} {1} failed with exit code {2}: {3}" -f $verb, $ServiceName, $code, $output)
        }
        Start-Sleep -Seconds 2
    }
}

function Protect-DataFolder {
    <#
        Sets the permissions of %ProgramData%\Arkimentum\AppMonitor (SYSTEM and Administrators write, Users read) and moves
        aside what other accounts have put there. The installed service does the work (--protect-data), so the rules exist
        once, and it does the same at every start; a failure here is therefore a warning, never a failed installation.
        Returns $true when everything could be done.
    #>
    param(
        [Parameter(Mandatory)][string]$Executable,
        [int]$TimeoutSeconds = 120
    )
    try {
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = $Executable
        $start.Arguments = '--protect-data'
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $process = [System.Diagnostics.Process]::Start($start)
        try {
            $reading = $process.StandardOutput.ReadToEndAsync()
            if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
                try { $process.Kill() } catch { }
                throw "it did not finish within $TimeoutSeconds seconds"
            }
            foreach ($line in @($reading.Result -split "`r?`n" | Where-Object { $_ })) {
                if ($line.StartsWith('WARNING: ')) { Write-Warning $line.Substring(9) } else { Write-Info $line }
            }
            return ($process.ExitCode -eq 0)
        } finally { $process.Dispose() }
    } catch {
        Write-Warning ("The permissions of the data folder could not be set now: {0}. The service does it when it starts." -f $_.Exception.Message)
        return $false
    }
}

function Stop-AgentProcesses {
    param([string[]]$Names = @('Arkimentum.AppMonitor.Tray', 'Arkimentum.AppMonitor.Admin', 'Arkimentum.AppMonitor.Service'))
    $stopped = @()
    foreach ($name in $Names) {
        $procs = @(Get-Process -Name $name -ErrorAction SilentlyContinue)
        foreach ($p in $procs) {
            try {
                $p | Stop-Process -Force -ErrorAction Stop
                $stopped += $p
                Write-Info ("Stopped process {0} (pid {1})" -f $name, $p.Id)
            } catch {
                Write-Warning ("Could not stop {0} (pid {1}): {2}" -f $name, $p.Id, $_.Exception.Message)
            }
        }
    }
    # Stop-Process returns before the process is gone, and its files stay locked until it is.
    foreach ($p in $stopped) {
        try {
            if (-not $p.WaitForExit(15000)) { Write-Warning ("{0} (pid {1}) has not exited after 15 s" -f $p.ProcessName, $p.Id) }
        } catch { }
    }
}

function Copy-Payload {
    <#
        Mirrors one payload folder. When files are in use - a tray agent started again after Stop-AgentProcesses (a
        click on one of its notifications does that) or one that has not exited yet - the processes named in
        -LockingProcesses are stopped again and the copy is retried, a few times, before the installation fails.
    #>
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string[]]$LockingProcesses = @(),
        [int]$Attempts = 4
    )
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $roboArgs = @($Source, $Destination, '/MIR', '/R:2', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    for ($attempt = 1; ; $attempt++) {
        $output = & "$env:SystemRoot\System32\robocopy.exe" @roboArgs
        # robocopy: 0-7 = success (files copied / nothing to do), 8+ = at least one failure
        if ($LASTEXITCODE -lt 8) { break }
        if ($attempt -ge $Attempts -or $LockingProcesses.Count -eq 0) {
            throw ("robocopy '{0}' -> '{1}' failed with exit code {2}: {3}" -f $Source, $Destination, $LASTEXITCODE, ($output -join ' '))
        }
        Write-Warning ("Copying {0} failed (robocopy exit code {1}, attempt {2} of {3}); stopping {4} again and retrying" -f
            $Destination, $LASTEXITCODE, $attempt, $Attempts, ($LockingProcesses -join ', '))
        Stop-AgentProcesses -Names $LockingProcesses
        Start-Sleep -Seconds 3
    }
    $global:LASTEXITCODE = 0
    Write-Info ("Copied {0} -> {1}" -f $Source, $Destination)
}

function Remove-PayloadFolder {
    <# Deletes a staged or replaced payload folder; returns whether it is gone. #>
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $true }
    try { Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop } catch { }
    return (-not (Test-Path -LiteralPath $Path))
}

function Rename-PayloadFolder {
    <#
        Renames a payload folder and returns whether that worked. Windows refuses it while any file in the folder is open:
        the processes in -LockingProcesses are stopped again, a virus scanner that reads the new files is waited for.
    #>
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$NewPath,
        [string[]]$LockingProcesses = @(),
        [int]$Attempts = 4,
        [int]$DelaySeconds = 3
    )
    for ($attempt = 1; ; $attempt++) {
        try {
            Rename-Item -LiteralPath $Path -NewName (Split-Path -Leaf $NewPath) -ErrorAction Stop
            return $true
        } catch {
            Write-Warning ("Renaming {0} to {1} failed (attempt {2} of {3}): {4}" -f $Path, (Split-Path -Leaf $NewPath), $attempt, $Attempts, $_.Exception.Message)
        }
        if ($attempt -ge $Attempts) { return $false }
        if ($LockingProcesses.Count -gt 0) { Stop-AgentProcesses -Names $LockingProcesses }
        Start-Sleep -Seconds $DelaySeconds
    }
}

function Restore-PayloadFolder {
    <#
        Puts <Destination>.old back when <Destination> is missing: a run that ended between the two renames of
        Switch-PayloadFolder, by an error or a power cut. Does nothing otherwise.
    #>
    param([Parameter(Mandatory)][string]$Destination, [int]$DelaySeconds = 3)
    if ((Test-Path -LiteralPath $Destination) -or -not (Test-Path -LiteralPath "$Destination.old")) { return }
    if (Rename-PayloadFolder -Path "$Destination.old" -NewPath $Destination -DelaySeconds $DelaySeconds) {
        Write-Warning ("{0} was missing and has been put back." -f $Destination)
    }
}

function Test-PayloadSpace {
    <# Whether the disk has room for a second copy of the payload, with 200 MB to spare. A disk that cannot be asked counts as large enough. #>
    param([Parameter(Mandatory)][string[]]$Sources, [Parameter(Mandatory)][string]$InstallDir, [long]$FreeBytes = -1)
    if ($FreeBytes -lt 0) {
        try {
            $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir)
            $FreeBytes = (New-Object System.IO.DriveInfo ([System.IO.Path]::GetPathRoot($full))).AvailableFreeSpace
        } catch { return $true }
    }
    [long]$needed = 200MB
    foreach ($source in $Sources) {
        foreach ($file in @(Get-ChildItem -LiteralPath $source -Recurse -Force | Where-Object { -not $_.PSIsContainer })) { $needed += $file.Length + 4KB }
    }
    return ($FreeBytes -ge $needed)
}

function New-StagedPayload {
    <#
        Copies one payload folder to <Destination>.new, complete and written to the disk, without touching <Destination>.
        Returns $false when <Destination> cannot be replaced by renaming; the caller then copies in place. Throws when the
        copy itself fails: nothing has been stopped or replaced at that point.
    #>
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
    $staged = "$Destination.new"
    # Left by an interrupted run: files with the right size and time, but not necessarily with their contents.
    if (-not (Remove-PayloadFolder $staged)) {
        Write-Warning ("{0} is left from an earlier run and cannot be deleted." -f $staged)
        return $false
    }
    $installed = Get-Item -LiteralPath $Destination -Force -ErrorAction SilentlyContinue
    if ($installed -and ($installed.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        Write-Info ("{0} is a link to another folder." -f $Destination)
        return $false
    }
    New-Item -ItemType Directory -Path $staged -Force | Out-Null
    if ($installed) {
        # Permissions given to the installed folder itself go with it; inherited ones come from the same parent.
        try {
            # Not Get-Acl: started by way of PowerShell 7, Windows PowerShell finds that version's module first and cannot load it.
            $folder = New-Object System.IO.DirectoryInfo $installed.FullName
            $acl = if ($PSVersionTable.PSVersion.Major -gt 5) { [System.IO.FileSystemAclExtensions]::GetAccessControl($folder) } else { $folder.GetAccessControl() }
            if ($acl.AreAccessRulesProtected -or $acl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]).Count -gt 0) {
                $access = [System.Security.AccessControl.AccessControlSections]::Access
                $security = New-Object System.Security.AccessControl.DirectorySecurity
                $security.SetSecurityDescriptorSddlForm($acl.GetSecurityDescriptorSddlForm($access), $access)
                $folder = New-Object System.IO.DirectoryInfo $staged
                if ($PSVersionTable.PSVersion.Major -gt 5) { [System.IO.FileSystemAclExtensions]::SetAccessControl($folder, $security) } else { $folder.SetAccessControl($security) }
            }
        } catch {
            Write-Warning ("The permissions of {0} could not be copied: {1}" -f $Destination, $_.Exception.Message)
            Remove-PayloadFolder $staged | Out-Null
            return $false
        }
    }
    try {
        Copy-Payload -Source $Source -Destination $staged
        # The rename reaches the disk before the contents may: after a power cut the files would be there, but empty.
        foreach ($file in @(Get-ChildItem -LiteralPath $staged -Recurse -Force | Where-Object { -not $_.PSIsContainer })) {
            try {
                $stream = New-Object System.IO.FileStream ($file.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
                try { $stream.Flush($true) } finally { $stream.Dispose() }
            } catch { }   # read-only, or being scanned: Windows writes it out by itself within seconds
        }
    } catch {
        Remove-PayloadFolder $staged | Out-Null
        throw
    }
    return $true
}

function Switch-PayloadFolder {
    <#
        Puts <Destination>.new in the place of <Destination>, which becomes <Destination>.old. When a rename is refused for
        good, the installed folder is back (or still) in place and the files are mirrored into it from -Source.
    #>
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string[]]$LockingProcesses = @(),
        [int]$DelaySeconds = 3
    )
    $staged = "$Destination.new"
    $replaced = "$Destination.old"
    $switched = $false
    if (-not (Test-Path -LiteralPath $Destination)) {
        $switched = Rename-PayloadFolder -Path $staged -NewPath $Destination -DelaySeconds $DelaySeconds
    }
    elseif (-not (Remove-PayloadFolder $replaced)) {
        Write-Warning ("{0} is left from an earlier run and cannot be deleted." -f $replaced)
    }
    elseif (Rename-PayloadFolder -Path $Destination -NewPath $replaced -LockingProcesses $LockingProcesses -DelaySeconds $DelaySeconds) {
        $switched = Rename-PayloadFolder -Path $staged -NewPath $Destination -DelaySeconds $DelaySeconds
        if (-not $switched) {
            Restore-PayloadFolder -Destination $Destination -DelaySeconds $DelaySeconds
            # Not copied into a new folder: should that fail as well, a half-filled one would hide the complete one in .old.
            if (-not (Test-Path -LiteralPath $Destination)) { throw ("{0} could not be replaced, nor put back from {1}." -f $Destination, $replaced) }
        }
    }
    if ($switched) {
        Write-Info ("Replaced {0}" -f $Destination)
        return
    }
    Write-Warning ("{0} cannot be replaced by renaming; copying into it instead." -f $Destination)
    Copy-Payload -Source $Source -Destination $Destination -LockingProcesses $LockingProcesses
}

function Set-PreferenceValue {
    <#
        Writes a value under HKLM\SOFTWARE\Arkimentum\AppMonitor.
        Existing values are kept unless -Always is used, or -Overwritable for a value that the script's -Force may replace.
    #>
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][AllowEmptyString()]$Value,
        [Parameter(Mandatory)][ValidateSet('DWord', 'String', 'MultiString')][string]$Type,
        [switch]$Always,
        [switch]$Overwritable
    )
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -Path $Path -Force | Out-Null }
    $existing = Get-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $existing -and -not $Always -and -not ($Force -and $Overwritable)) {
        Write-Info ("Kept existing {0}\{1}" -f (Split-Path -Leaf $Path), $Name)
        return
    }
    New-ItemProperty -LiteralPath $Path -Name $Name -Value $Value -PropertyType $Type -Force | Out-Null
    Write-Info ("Set {0} = {1} ({2})" -f $Name, ($Value -join ','), $Type)
}

function Get-MaskedSecret {
    <# Never print an enrollment key: show only its length and the first few characters. #>
    param([AllowEmptyString()][string]$Value)
    if ([string]::IsNullOrEmpty($Value)) { return '(not set)' }
    if ($Value.Length -le 6) { return ('{0} ({1} characters)' -f ('*' * $Value.Length), $Value.Length) }
    return ('{0}{1} ({2} characters)' -f $Value.Substring(0, 4), ('*' * 8), $Value.Length)
}

function Get-CurrentPreference {
    <# Current value of a preference, or $null. Used for the summary, never for a decision. #>
    param([Parameter(Mandatory)][string]$Name)
    $item = Get-ItemProperty -LiteralPath $PreferenceKey -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $null }
    return $item.$Name
}

# --------------------------------------------------------------------------------- validation

Assert-Native64Bit

# ---- cloud parameters: validate before anything is changed on the machine.
$cloudParams = @('CloudServerUrl', 'CloudOrganizationId', 'CloudEnrollmentKey')
$cloudGiven = @($cloudParams | Where-Object { $PSBoundParameters.ContainsKey($_) })

if ($PSBoundParameters.ContainsKey('CloudServerUrl') -and $CloudServerUrl) {
    $uri = $null
    if (-not [Uri]::TryCreate($CloudServerUrl, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https') {
        throw "-CloudServerUrl must be an absolute https URL, for example https://appmonitor-contoso.azurewebsites.net (got '$CloudServerUrl')."
    }
    # Trailing slashes are harmless but make the logged URLs inconsistent between devices.
    $CloudServerUrl = $CloudServerUrl.TrimEnd('/')
}

if ($PSBoundParameters.ContainsKey('CloudOrganizationId') -and $CloudOrganizationId) {
    $guid = [Guid]::Empty
    if (-not [Guid]::TryParse($CloudOrganizationId, [ref]$guid)) {
        throw "-CloudOrganizationId must be a GUID, for example 3f2504e0-4f89-11d3-9a0c-0305e82c3301 (got '$CloudOrganizationId')."
    }
    $CloudOrganizationId = $guid.ToString('D')
}

# 'cloud' is a value of its own: the cloud API's release mirror.
if ($PSBoundParameters.ContainsKey('AgentUpdateFeedUrl') -and $AgentUpdateFeedUrl -and $AgentUpdateFeedUrl.Trim() -ne 'cloud') {
    $feedUri = $null
    if (-not [Uri]::TryCreate($AgentUpdateFeedUrl, [UriKind]::Absolute, [ref]$feedUri) -or $feedUri.Scheme -ne 'https') {
        throw "-AgentUpdateFeedUrl must be an absolute https URL - a GitHub latest-release API URL or a manifest.json URL - or 'cloud' (got '$AgentUpdateFeedUrl')."
    }
}

# Enrolment needs all three. Warn rather than fail: an administrator may well be setting them in two
# steps, or supplying the other two through Group Policy.
if ($cloudGiven.Count -gt 0 -and $cloudGiven.Count -lt 3) {
    # Note the parentheses around the concatenation: -f would otherwise bind to the last string only.
    Write-Warning (("Cloud enrolment needs CloudServerUrl, CloudOrganizationId and CloudEnrollmentKey together; " +
                    "only {0} given. The agent stays stand-alone until all three are present (from here, from " +
                    "Group Policy or from the admin console).") -f ($cloudGiven -join ', '))
}

# -SourceRoot defaults to the script's own folder, but the default cannot be trusted: under Windows PowerShell 5.1,
# when a script with comment-based help or a [CmdletBinding()] attribute is started with "powershell.exe -File",
# $PSScriptRoot is still empty while the parameter defaults are evaluated (it is populated once the body runs).
# That is exactly how Intune and most RMM agents start this script, so resolve the folder here instead.
if ([string]::IsNullOrWhiteSpace($SourceRoot)) { $SourceRoot = $PSScriptRoot }
if ([string]::IsNullOrWhiteSpace($SourceRoot) -and $PSCommandPath) { $SourceRoot = Split-Path -Parent $PSCommandPath }
if ([string]::IsNullOrWhiteSpace($SourceRoot) -and $MyInvocation.MyCommand.Path) { $SourceRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }
if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    throw 'Could not determine where the release package is. Pass -SourceRoot <folder that contains Service\, Tray\ and Admin\>.'
}
$SourceRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
$serviceSource = Join-Path $SourceRoot 'Service'
$traySource    = Join-Path $SourceRoot 'Tray'
$adminSource   = Join-Path $SourceRoot 'Admin'
$serviceSourceExe = Join-Path $serviceSource $ServiceExeName
$traySourceExe    = Join-Path $traySource $TrayExeName
$adminSourceExe   = Join-Path $adminSource $AdminExeName

foreach ($required in @($serviceSourceExe, $traySourceExe)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Payload not found: $required. -SourceRoot must point at a folder that contains the Service\ and Tray\ folders from the release package."
    }
}

# The admin console is optional in the payload: an older package may not contain it.
$hasAdminPayload = Test-Path -LiteralPath $adminSourceExe -PathType Leaf
if (-not $hasAdminPayload) {
    Write-Warning "Admin console not found in the payload ($adminSourceExe); it will not be installed. Build the package with deploy\Build-Release.ps1 to include it."
}

$serviceInstallDir = Join-Path $InstallDir 'Service'
$trayInstallDir    = Join-Path $InstallDir 'Tray'
$adminInstallDir   = Join-Path $InstallDir 'Admin'
$serviceExe        = Join-Path $serviceInstallDir $ServiceExeName
$trayExe           = Join-Path $trayInstallDir $TrayExeName
$adminExe          = Join-Path $adminInstallDir $AdminExeName

# All-users Start Menu: %ProgramData%\Microsoft\Windows\Start Menu\Programs\Arkimentum
$startMenuDir      = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) $StartMenuFolder
$adminShortcut     = Join-Path $startMenuDir ("{0}.lnk" -f $AdminShortcutName)

Write-Host 'Arkimentum AppMonitor - install' -ForegroundColor Green
Write-Host "  Source      : $SourceRoot"
Write-Host "  Install dir : $InstallDir"
Write-Host "  Log dir     : $LogDirectory"

# --------------------------------------------------------------------------------- stage

# The service last: when the tray or admin files cannot be replaced, the service that is started again is still the
# release it was, which looks for the update again, instead of a new service that believes it is current.
$payloads = @(
    @{ Staged = $false; Source = $traySource; Destination = $trayInstallDir; LockingProcesses = @('Arkimentum.AppMonitor.Tray') }
    if ($hasAdminPayload) { @{ Staged = $false; Source = $adminSource; Destination = $adminInstallDir; LockingProcesses = @('Arkimentum.AppMonitor.Admin') } }
    @{ Staged = $false; Source = $serviceSource; Destination = $serviceInstallDir; LockingProcesses = @('Arkimentum.AppMonitor.Service') }
)

Write-Step 'Copying the new binaries next to the installed ones'
if ($PSCmdlet.ShouldProcess($InstallDir, 'Copy payload')) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    foreach ($payload in $payloads) {
        Restore-PayloadFolder -Destination $payload.Destination
        # What an interrupted run left must not count against the free space.
        Remove-PayloadFolder "$($payload.Destination).new" | Out-Null
        if (Test-Path -LiteralPath $payload.Destination) { Remove-PayloadFolder "$($payload.Destination).old" | Out-Null }
    }
    if (Test-PayloadSpace -Sources @($payloads | ForEach-Object { $_.Source }) -InstallDir $InstallDir) {
        # The agent is still running: whatever fails here leaves it as it is.
        foreach ($payload in $payloads) { $payload.Staged = New-StagedPayload -Source $payload.Source -Destination $payload.Destination }
    } else {
        Write-Warning 'Not enough disk space for a second copy; the installed files are replaced one by one once the agent is stopped.'
    }
}

# --------------------------------------------------------------------------------- stop

Write-Step 'Stopping the service and any running agents'
$existingService = Get-ServiceOrNull -Name $ServiceName
if ($existingService) {
    if ($existingService.Status -ne 'Stopped') {
        if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop service')) {
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            $deadline = (Get-Date).AddSeconds(60)
            while ((Get-ServiceOrNull -Name $ServiceName).Status -ne 'Stopped' -and (Get-Date) -lt $deadline) {
                Start-Sleep -Milliseconds 500
            }
            Write-Info ("Service status: {0}" -f (Get-ServiceOrNull -Name $ServiceName).Status)
        }
    } else {
        Write-Info 'Service already stopped.'
    }
} else {
    Write-Info 'Service not installed yet.'
}
Stop-AgentProcesses

# From here until the service is started again the device has no running agent. Whatever fails in between, it must
# not stay that way (a self-update whose tray copy failed once left a device without its service until the next
# reboot): the service is started again with whatever binaries are in place - and registered again first, should it be
# missing - and the installation still fails. A folder that is missing because its replacement failed halfway is put back.
$script:AgentDown = [bool]$existingService
trap {
    if ($script:PayloadSwitching) {
        foreach ($payload in $payloads) { try { Restore-PayloadFolder -Destination $payload.Destination } catch { } }
    }
    if ($script:AgentDown -and -not $NoStart) {
        Write-Warning ("The installation failed: {0}" -f $_.Exception.Message)
        try {
            if (-not (Get-ServiceOrNull -Name $ServiceName)) {
                Set-AgentService | Out-Null
                Write-Warning 'The service was missing and has been registered again.'
            }
            Start-Service -Name $ServiceName -ErrorAction Stop
            Write-Warning 'The service was started again with the binaries that are in place.'
        } catch {
            Write-Warning ("The service could not be started again: {0}" -f $_.Exception.Message)
        }
    }
    if ($script:TranscriptStarted) { try { Stop-Transcript | Out-Null } catch { } }
    break
}

# --------------------------------------------------------------------------------- copy

Write-Step 'Replacing the binaries'
if ($PSCmdlet.ShouldProcess($InstallDir, 'Replace binaries')) {
    $script:PayloadSwitching = $true
    foreach ($payload in $payloads) {
        $replace = @{ Source = $payload.Source; Destination = $payload.Destination; LockingProcesses = $payload.LockingProcesses }
        if ($payload.Staged) { Switch-PayloadFolder @replace } else { Copy-Payload @replace }
    }
    $script:PayloadSwitching = $false
}

Write-Step 'Admin console Start Menu shortcut (all users)'
if (-not $hasAdminPayload) {
    Write-Info 'Skipped: the payload contains no Admin\ folder.'
} elseif ($NoAdminConsole) {
    if ((Test-Path -LiteralPath $adminShortcut) -and $PSCmdlet.ShouldProcess($adminShortcut, 'Remove shortcut (-NoAdminConsole)')) {
        Remove-Item -LiteralPath $adminShortcut -Force
        Write-Info 'Removed the shortcut left by an earlier install.'
    } else {
        Write-Info 'Skipped (-NoAdminConsole).'
    }
    Write-Info ("The console can still be started from {0}" -f $adminExe)
} elseif ($PSCmdlet.ShouldProcess($adminShortcut, 'Create Start Menu shortcut')) {
    try {
        New-Item -ItemType Directory -Path $startMenuDir -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        try {
            $lnk = $shell.CreateShortcut($adminShortcut)
            $lnk.TargetPath       = $adminExe
            $lnk.IconLocation     = "$adminExe,0"
            $lnk.WorkingDirectory = $adminInstallDir
            $lnk.Description      = 'Manage Arkimentum AppMonitor centrally: sign in and configure your organization.'
            $lnk.Save()
        } finally {
            [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
        Write-Info ("Shortcut: {0} -> {1}" -f $adminShortcut, $adminExe)
        Write-Info 'The console opens on the organization pages and needs no elevation; only the deprecated per-machine pages (--local) do.'
    } catch {
        Write-Warning ("Could not create the Start Menu shortcut: {0}. Start the console from {1} instead." -f $_.Exception.Message, $adminExe)
    }
}

Write-Step 'Creating data folders'
if ($PSCmdlet.ShouldProcess($LogDirectory, 'Create log folder')) {
    New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
    Write-Info "Service log folder: $LogDirectory"
    if (Protect-DataFolder -Executable $serviceExe) {
        Write-Info ("{0}: SYSTEM and Administrators write, Users read." -f $ProgramDataRoot)
    }
    Write-Info 'Tray agents log to %LOCALAPPDATA%\Arkimentum\AppMonitor\Logs in each user profile.'
}

# --------------------------------------------------------------------------------- service

Write-Step 'Creating / updating the Windows service'
if ($PSCmdlet.ShouldProcess($ServiceName, 'Create or reconfigure service')) {
    if ((Set-AgentService) -eq 'config') { Write-Info 'Existing service reconfigured.' } else { Write-Info 'Service created.' }
}

if ($PSCmdlet.ShouldProcess($ServiceName, 'Set description and recovery actions')) {
    Invoke-Sc -Arguments @('description', $ServiceName, $ServiceDescription) | Out-Null
    # Restart after 60 s on the first three failures; the failure counter resets after 24 h.
    Invoke-Sc -Arguments @('failure', $ServiceName, 'reset=', '86400',
                           'actions=', 'restart/60000/restart/60000/restart/60000') | Out-Null
    # Also apply the recovery actions when the service exits with a non-zero code (not just on a crash).
    Invoke-Sc -Arguments @('failureflag', $ServiceName, '1') | Out-Null
    Write-Info 'Description and recovery actions set (restart 3x after 60 s, reset after 24 h).'
}

# --------------------------------------------------------------------------------- event log

Write-Step 'Registering the event log source'
# SourceExists enumerates every event log and throws when one of them (for example Security) cannot
# be read; treat that as "unknown" and let the creation attempt decide.
$sourceExists = $false
try {
    $sourceExists = [System.Diagnostics.EventLog]::SourceExists($EventLogSource)
} catch {
    Write-Warning ("Could not query the event log sources ({0}); attempting to create the source anyway." -f $_.Exception.Message)
}
if ($sourceExists) {
    Write-Info "Event log source '$EventLogSource' already exists."
} elseif ($PSCmdlet.ShouldProcess($EventLogSource, 'Create event log source')) {
    try {
        New-EventLog -LogName 'Application' -Source $EventLogSource -ErrorAction Stop
        Write-Info "Created event log source '$EventLogSource' in the Application log."
    } catch {
        Write-Warning ("Could not create the event log source: {0}. The service falls back to file logging only." -f $_.Exception.Message)
    }
}

# --------------------------------------------------------------------------------- registry

Write-Step 'Writing default preferences (HKLM\SOFTWARE\Arkimentum\AppMonitor)'
if ($PSCmdlet.ShouldProcess($PreferenceKey, 'Write default preferences')) {
    if (-not (Test-Path -LiteralPath $PreferenceKey)) { New-Item -Path $PreferenceKey -Force | Out-Null }

    # Values explicitly passed on the command line always win over an existing value.
    Set-PreferenceValue -Path $PreferenceKey -Name 'ScanIntervalMinutes' -Value $ScanIntervalMinutes -Type DWord `
        -Always:([bool]$PSBoundParameters.ContainsKey('ScanIntervalMinutes'))
    Set-PreferenceValue -Path $PreferenceKey -Name 'NotificationIntervalMinutes' -Value $NotificationIntervalMinutes -Type DWord `
        -Always:([bool]$PSBoundParameters.ContainsKey('NotificationIntervalMinutes'))
    Set-PreferenceValue -Path $PreferenceKey -Name 'LogLevel' -Value $LogLevel -Type String `
        -Always:([bool]$PSBoundParameters.ContainsKey('LogLevel'))
    # 1 = the service launches the tray agent into every interactive session (the normal setup).
    Set-PreferenceValue -Path $PreferenceKey -Name 'LaunchTrayAgent' -Value 1 -Type DWord
}

# --------------------------------------------------------------------------------- cloud

# The three Cloud* values are the whole per-device provisioning surface when the cloud service is in
# use: everything else can then be delivered as organization configuration (docs\Cloud.md). They are
# written only when passed, and a passed value always wins over what is already there - re-running the
# installer with a new enrollment key rotates it. Nothing is deleted: omitting a parameter never
# unconfigures a device. The organization configuration can never override these values, because they
# are what the agent uses to reach the cloud in the first place.
if ($cloudGiven.Count -gt 0 -or $PSBoundParameters.ContainsKey('AgentUpdateFeedUrl') -or $NoAutoUpdate) {
    Write-Step 'Writing cloud and self-update preferences'
    if ($PSCmdlet.ShouldProcess($PreferenceKey, 'Write cloud preferences')) {
        if ($PSBoundParameters.ContainsKey('CloudServerUrl')) {
            Set-PreferenceValue -Path $PreferenceKey -Name 'CloudServerUrl' -Value $CloudServerUrl -Type String -Always
        }
        if ($PSBoundParameters.ContainsKey('CloudOrganizationId')) {
            Set-PreferenceValue -Path $PreferenceKey -Name 'CloudOrganizationId' -Value $CloudOrganizationId -Type String -Always
        }
        if ($PSBoundParameters.ContainsKey('CloudEnrollmentKey')) {
            # Written through the same helper, but the value is never echoed.
            if (-not (Test-Path -LiteralPath $PreferenceKey)) { New-Item -Path $PreferenceKey -Force | Out-Null }
            New-ItemProperty -LiteralPath $PreferenceKey -Name 'CloudEnrollmentKey' -Value $CloudEnrollmentKey -PropertyType String -Force | Out-Null
            Write-Info ("Set CloudEnrollmentKey = {0} (String)" -f (Get-MaskedSecret $CloudEnrollmentKey))
        }
        if ($PSBoundParameters.ContainsKey('AgentUpdateFeedUrl')) {
            Set-PreferenceValue -Path $PreferenceKey -Name 'AgentUpdateFeedUrl' -Value $AgentUpdateFeedUrl -Type String -Always
        }
        if ($NoAutoUpdate) {
            Set-PreferenceValue -Path $PreferenceKey -Name 'AgentAutoUpdate' -Value 0 -Type DWord -Always
            Write-Info 'The agent will not update itself; deploy new releases with your own tooling.'
        }
        if ($cloudGiven.Count -eq 3) {
            Write-Info 'The service enrols on its first sync and stores the per-device key in'
            Write-Info ("  {0}\device.credential (DPAPI, SYSTEM + Administrators only)." -f $ProgramDataRoot)
            Write-Info 'Check it afterwards with: Arkimentum.AppMonitor.Service.exe --cloud-status'
        }
    }
}

if ($NoSampleApps) {
    Write-Step 'Sample app policies skipped (-NoSampleApps)'
} else {
    Write-Step 'Writing sample app policies (HKLM\SOFTWARE\Arkimentum\AppMonitor\Apps)'
    # ---------------------------------------------------------------------------------------
    # Minimal starter set so a fresh install has something to show. Apart from 7-Zip everything
    # is Enabled=0, so nothing is installed on users' machines until an administrator turns it on.
    # The AppIds are the ones used by the shipped catalog, so detection regexes, vendor URLs and
    # anything else omitted here is filled in from catalog.json. Behaviour (Mandatory, deadlines,
    # deferrals) is never taken from the catalog - it comes from these values or the global
    # Default* values. Replace this set with your own: see docs\Registry.md and
    # Set-SampleConfiguration.ps1.
    # ---------------------------------------------------------------------------------------
    $sampleApps = @(
        [ordered]@{
            AppId = '7zip'
            Values = [ordered]@{
                DisplayName  = @{ Type = 'String';      Value = '7-Zip' }
                Enabled      = @{ Type = 'DWord';       Value = 1 }        # the harmless one: on by default
                Source       = @{ Type = 'String';      Value = 'winget' }
                WingetId     = @{ Type = 'String';      Value = '7zip.7zip' }
                Mandatory    = @{ Type = 'DWord';       Value = 0 }        # user may keep deferring
                ProcessNames = @{ Type = 'MultiString'; Value = @('7zFM', '7zG') }
            }
        },
        [ordered]@{
            AppId = 'chrome'
            Values = [ordered]@{
                DisplayName   = @{ Type = 'String';      Value = 'Google Chrome' }
                Enabled       = @{ Type = 'DWord';       Value = 0 }       # review, then set to 1
                Source        = @{ Type = 'String';      Value = 'winget' }
                WingetId      = @{ Type = 'String';      Value = 'Google.Chrome' }
                Mandatory     = @{ Type = 'DWord';       Value = 1 }
                DeadlineHours = @{ Type = 'DWord';       Value = 72 }
                MaxDeferrals  = @{ Type = 'DWord';       Value = 3 }
                ProcessNames  = @{ Type = 'MultiString'; Value = @('chrome') }
            }
        },
        [ordered]@{
            AppId = 'notepadplusplus'
            Values = [ordered]@{
                DisplayName  = @{ Type = 'String';      Value = 'Notepad++' }
                Enabled      = @{ Type = 'DWord';       Value = 0 }        # review, then set to 1
                Source       = @{ Type = 'String';      Value = 'winget' }
                WingetId     = @{ Type = 'String';      Value = 'Notepad++.Notepad++' }
                Mandatory    = @{ Type = 'DWord';       Value = 0 }
                ProcessNames = @{ Type = 'MultiString'; Value = @('notepad++') }
            }
        }
    )

    if ($PSCmdlet.ShouldProcess("$PreferenceKey\Apps", 'Write sample app policies')) {
        foreach ($app in $sampleApps) {
            $appKey = Join-Path "$PreferenceKey\Apps" $app.AppId
            if (-not (Test-Path -LiteralPath $appKey)) { New-Item -Path $appKey -Force | Out-Null }
            Write-Info ("App: {0}" -f $app.AppId)
            foreach ($entry in $app.Values.GetEnumerator()) {
                Set-PreferenceValue -Path $appKey -Name $entry.Key -Value $entry.Value.Value -Type $entry.Value.Type -Overwritable
            }
        }
    }
}

Write-Step 'Registering the tray agent logon fallback'
if ($PSCmdlet.ShouldProcess("$RunKey\$RunValueName", 'Write Run value')) {
    # The service normally starts the tray agent itself (LaunchTrayAgent=1). This Run value is the
    # fallback that also covers sessions created while the service is stopped.
    New-ItemProperty -LiteralPath $RunKey -Name $RunValueName -Value ('"{0}"' -f $trayExe) -PropertyType String -Force | Out-Null
    Write-Info ('{0} = "{1}"' -f $RunValueName, $trayExe)
}

# --------------------------------------------------------------------------------- start

if ($NoStart) {
    Write-Step 'Start skipped (-NoStart)'
} else {
    Write-Step 'Starting the service'
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Start service')) {
        Start-Service -Name $ServiceName
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-ServiceOrNull -Name $ServiceName).Status -ne 'Running' -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
        }
        $status = (Get-ServiceOrNull -Name $ServiceName).Status
        $script:AgentDown = $false
        Write-Info "Service status: $status"
        if ($status -ne 'Running') {
            Write-Warning "The service did not reach Running. Check $LogDirectory and the Application event log (source '$EventLogSource')."
        }
    }

    # Only for a real interactive administrator. When the installer runs as SYSTEM - the self-updater,
    # an Intune Win32 app, a scheduled task - there is no user session to put a tray icon in, and the
    # service launches the tray agent into each session itself (LaunchTrayAgent = 1).
    $runningAsSystem = $false
    try {
        $runningAsSystem = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value -eq 'S-1-5-18'
    } catch { }
    if ($runningAsSystem) {
        Write-Step 'Tray agent launch skipped (running as SYSTEM - no interactive session)'
        Write-Info 'The service starts the tray agent in every interactive session (LaunchTrayAgent = 1).'
    } elseif ([Environment]::UserInteractive) {
        Write-Step 'Launching the tray agent for the current session'
        if ($PSCmdlet.ShouldProcess($trayExe, 'Start tray agent')) {
            try {
                Start-Process -FilePath $trayExe -ErrorAction Stop | Out-Null
                Write-Info 'Tray agent started for the account running this script.'
            } catch {
                Write-Info ("Tray agent not started here ({0}). It starts at the next logon, or when the service launches it into the session." -f $_.Exception.Message)
            }
        }
    }
}

# --------------------------------------------------------------------------------- clean up

# Only now: until the service runs, the replaced folders are the way back.
if (-not $WhatIfPreference) {
    foreach ($payload in $payloads) {
        foreach ($leftover in @("$($payload.Destination).new", "$($payload.Destination).old")) {
            if (-not (Remove-PayloadFolder $leftover)) { Write-Warning ("Could not delete {0}; the next installation does." -f $leftover) }
        }
    }
}

# --------------------------------------------------------------------------------- prerequisites

# winget (the Microsoft.DesktopAppInstaller package) is the agent's only runtime prerequisite - the
# binaries themselves are self-contained. The service can install or repair it for the SYSTEM account;
# running the check here means a fresh machine is ready before the first scan instead of up to one
# check interval later. This never fails the installation: a machine without internet access, or one
# where winget is provisioned in the image, is a legitimate state.
$script:PrerequisiteOutcome = 'not run'
if ($SkipPrerequisites) {
    Write-Step 'Prerequisite check skipped (-SkipPrerequisites)'
    Write-Info 'Run it later with: Arkimentum.AppMonitor.Service.exe --prerequisites'
    $script:PrerequisiteOutcome = 'skipped (-SkipPrerequisites)'
} elseif ($NoStart) {
    Write-Step 'Prerequisite check skipped (-NoStart)'
    $script:PrerequisiteOutcome = 'skipped (-NoStart)'
} else {
    Write-Step 'Checking prerequisites (winget for the SYSTEM account)'
    Write-Info 'Needs outbound HTTPS to github.com, aka.ms, nuget.org and the PowerShell Gallery.'
    if ($PSCmdlet.ShouldProcess($serviceExe, 'Run --prerequisites')) {
        try {
            $prereqOutput = & $serviceExe '--prerequisites' 2>&1
            $prereqExit = $LASTEXITCODE
            foreach ($line in @($prereqOutput)) { Write-Info ("  {0}" -f $line) }
            switch ($prereqExit) {
                0 {
                    Write-Info 'Prerequisites are in order (winget is available to the SYSTEM account).'
                    $script:PrerequisiteOutcome = 'OK'
                }
                2 {
                    Write-Warning ('winget is still not usable by the SYSTEM account. Applications with Source=winget will fail their update check until it is. ' +
                                   'See docs\Troubleshooting.md; on isolated machines provision App Installer in the image and set AutoInstallPrerequisites=0.')
                    $script:PrerequisiteOutcome = 'winget not available (exit 2)'
                }
                default {
                    Write-Warning ("The prerequisite check failed with exit code {0}. The installation is complete; re-run it later with: `"{1}`" --prerequisites" -f $prereqExit, $serviceExe)
                    $script:PrerequisiteOutcome = "failed (exit $prereqExit)"
                }
            }
        } catch {
            Write-Warning ("Could not run the prerequisite check: {0}. Re-run it later with: `"{1}`" --prerequisites" -f $_.Exception.Message, $serviceExe)
            $script:PrerequisiteOutcome = 'could not run'
        }
        $global:LASTEXITCODE = 0
    }
}

# --------------------------------------------------------------------------------- summary

$policyPresent = Test-Path -LiteralPath $PolicyKey

Write-Host ''
Write-Host 'Installation complete.' -ForegroundColor Green
Write-Host "  Service          : $ServiceName ($ServiceDisplayName), LocalSystem, delayed auto-start"
Write-Host "  Service binary   : $serviceExe"
Write-Host "  Tray binary      : $trayExe"
if ($hasAdminPayload) {
    Write-Host "  Admin console    : $adminExe"
    if ($NoAdminConsole) {
        Write-Host '  Start Menu       : no shortcut (-NoAdminConsole) - start the console from the path above'
    } else {
        Write-Host "  Start Menu       : $adminShortcut"
    }
    Write-Host '  Admin log        : %LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Admin_yyyyMMdd.log'
} else {
    Write-Host '  Admin console    : not in this payload'
}
Write-Host "  Preferences      : HKLM\SOFTWARE\Arkimentum\AppMonitor"

# Cloud summary: the effective preference values, whether they came from this run or an earlier one.
# A value passed on the command line is reported even under -WhatIf, where nothing was written yet.
# The enrollment key is masked; it is a shared organization secret.
$effectiveServerUrl = if ($PSBoundParameters.ContainsKey('CloudServerUrl'))      { $CloudServerUrl }      else { Get-CurrentPreference 'CloudServerUrl' }
$effectiveOrgId     = if ($PSBoundParameters.ContainsKey('CloudOrganizationId')) { $CloudOrganizationId } else { Get-CurrentPreference 'CloudOrganizationId' }
$effectiveKey       = if ($PSBoundParameters.ContainsKey('CloudEnrollmentKey'))  { $CloudEnrollmentKey }  else { Get-CurrentPreference 'CloudEnrollmentKey' }
$effectiveFeed      = if ($PSBoundParameters.ContainsKey('AgentUpdateFeedUrl'))  { $AgentUpdateFeedUrl }  else { Get-CurrentPreference 'AgentUpdateFeedUrl' }
$effectiveAutoUpd   = if ($NoAutoUpdate) { 0 } else { Get-CurrentPreference 'AgentAutoUpdate' }
if ($effectiveServerUrl) {
    Write-Host "  Cloud server     : $effectiveServerUrl"
    Write-Host ("  Organization id  : {0}" -f $(if ($effectiveOrgId) { $effectiveOrgId } else { '(not set - the agent stays stand-alone)' }))
    Write-Host ("  Enrollment key   : {0}" -f (Get-MaskedSecret ([string]$effectiveKey)))
    Write-Host ("  Device credential: {0}\device.credential (created at the first sync)" -f $ProgramDataRoot)
    Write-Host ("  Cloud status     : {0}\cloud-status.json, or `"{1}`" --cloud-status" -f $ProgramDataRoot, $serviceExe)
} else {
    Write-Host '  Cloud server     : (not configured - stand-alone agent, no data leaves the device)'
}
Write-Host ("  Agent self-update: {0}{1}" -f
    $(if ($null -ne $effectiveAutoUpd -and [int]$effectiveAutoUpd -eq 0) { 'off (AgentAutoUpdate = 0)' } else { 'on (default)' }),
    $(if (-not $effectiveFeed) { ' - default feed (GitHub releases)' } elseif ($effectiveFeed.Trim() -eq 'cloud') { ' - feed from the cloud API mirror' } else { " - feed $effectiveFeed" }))
Write-Host ("  Group Policy key : HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor {0}" -f $(if ($policyPresent) { '(present - it overrides the preferences above)' } else { '(not present)' }))
Write-Host "  Service log      : $LogDirectory\Arkimentum.AppMonitor.Service_yyyyMMdd.log"
Write-Host '  Tray log         : %LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Tray_yyyyMMdd.log'
Write-Host "  State file       : $ProgramDataRoot\state.json"
Write-Host "  Event log        : Application, source '$EventLogSource'"
Write-Host "  Prerequisites    : $script:PrerequisiteOutcome (winget for the SYSTEM account)"
Write-Host ''
Write-Host 'Troubleshooting: run the service interactively with'
Write-Host ("  `"{0}`" --console" -f $serviceExe)
Write-Host 'Configuration is managed centrally: enrol the device, then publish the settings from the browser admin'
Write-Host 'console or from the Start Menu -> Arkimentum -> Arkimentum AppMonitor Admin. See docs\AdminConsole.md.'
Write-Host 'Stand-alone devices: docs\Registry.md or Set-SampleConfiguration.ps1.'
if ($effectiveServerUrl) {
    Write-Host 'Cloud service, provisioning and troubleshooting: docs\Cloud.md. Self-update: docs\SelfUpdate.md.'
}

if ($script:TranscriptStarted) {
    try { Stop-Transcript | Out-Null } catch { }
}
