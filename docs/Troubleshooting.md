# Troubleshooting

Start here, always:

```powershell
# service log (today)
Get-Content "$env:ProgramData\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Service_$(Get-Date -Format yyyyMMdd).log" -Tail 200

# tray log for the current user
Get-Content "$env:LOCALAPPDATA\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Tray_$(Get-Date -Format yyyyMMdd).log" -Tail 200

# service state and event log
Get-Service ArkimentumAppMonitor
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Arkimentum AppMonitor' } -MaxEvents 20
```

Raise the detail level while investigating - no restart needed:

```powershell
Set-ItemProperty 'HKLM:\SOFTWARE\Arkimentum\AppMonitor' -Name LogLevel -Value 'Debug'
```

The service applies a new `LogLevel` within one configuration refresh and logs
`Log level changed from Information to Debug (source: local preference)`: a registry change at the next
reload (every `PolicyTickSeconds`, 60 s by default, and before every scan), an organization change when
the device next polls (`CloudSyncIntervalMinutes`, 15 min, or **Check now** in the tray). The tray agent
follows the level the service reports (its `--debug` switch pins it to `Debug`).

Set it back to `Information` afterwards - `Debug` and `Trace` produce large files.

On a device managed by the cloud service, `LogLevel` may be coming from the organization configuration
and out-rank what you just wrote - `--show-config` says which layer won. See
[The cloud service](#the-cloud-service) and [Agent self-update](#agent-self-update) below.

## Run the service in a console

The fastest way to see what the agent does is to stop the service and run the same executable
interactively, from an **elevated** prompt:

```powershell
Stop-Service ArkimentumAppMonitor
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --console
```

It logs to the console and to the normal log file, and still serves the named pipe, so a tray agent
keeps working against it. Ctrl+C stops it; start the service again afterwards.

The executable is manifested `asInvoker`, so it starts without a UAC prompt; when console mode is not
elevated it logs a warning, because machine-wide installs and the inventory of other users' hives
will fail. A console run as an administrator is still not the same as LocalSystem - problems specific
to the service account (winget, proxy, per-user paths) need the service itself, or a console started
as SYSTEM with PsExec (`psexec -s -i`).

Command-line switches:

| Switch | Effect |
| --- | --- |
| `--console` | Run interactively instead of under the SCM. Ctrl+C stops it. |
| `--scan-once` | Run exactly one scan in the console, then exit. |
| `--show-config` | Print the effective configuration, the resolved applications and the layer each value came from, then exit. |
| `--no-delay` | Skip `StartupDelaySeconds` (implied by `--console` and `--scan-once`). |
| `--user-config` | **Testing only.** Read the configuration from `HKCU\SOFTWARE\Arkimentum\AppMonitor` instead of HKLM and keep logs and state under `%LOCALAPPDATA%\Arkimentum\AppMonitor`, so the whole pipeline can be exercised without administrative rights. |
| `--version` | Print the service version and exit. |

A quick end-to-end check without touching the machine configuration:

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --show-config
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --scan-once --no-delay
```

## winget is not found under SYSTEM

**Symptom:** every winget application fails with "winget not found" or a provider error; web-source
applications work.

winget ships in the App Installer MSIX package, which is installed *per user*. LocalSystem often has
no registered copy, and `%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe` (the alias) does not exist
for the service account.

**Ask the agent first.** The service repairs this by itself when `AutoInstallPrerequisites = 1` (the
default), so before doing anything by hand, run the check and read what it says:

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --prerequisites
# 0 = winget is healthy for SYSTEM, 2 = still unavailable, 1 = the check itself failed
```

The same information - detected version and path, healthy or not, last action, last error - is on the
admin console's Overview page, together with an *Install or repair prerequisites* button. The
service's own attempts are in the service log; the lines are tagged `Prerequisite`:

```powershell
Select-String -Path "$env:ProgramData\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Service_*.log" -Pattern 'Prerequisite' |
    Select-Object -Last 40
```

Common reasons the automatic repair does not succeed:

- **No internet access.** It needs outbound HTTPS to `github.com` and `objects.githubusercontent.com`
  (App Installer release assets), `aka.ms`, `nuget.org` (VCLibs 14 Desktop, Microsoft.UI.Xaml 2.8) and
  the PowerShell Gallery (`www.powershellgallery.com`, `psg-prod-eastus.azureedge.net`) for the
  `Microsoft.WinGet.Client` module route. Allow those endpoints for the SYSTEM account, or accept that
  **offline machines must have App Installer provisioned in the image** and set
  `AutoInstallPrerequisites = 0` so the service stops trying.
- **A proxy that SYSTEM does not use.** `ProxyUrl` configures the agent's own web downloads, not
  winget and not PowerShell; the machine-wide (WinHTTP) proxy is what the repair sees -
  `netsh winhttp show proxy`.
- **WDAC/AppLocker or an MSIX policy** that blocks `Add-AppxProvisionedPackage` or PSGallery installs.
- **The check is turned off** - `AutoInstallPrerequisites = 0`, or the value is set by Group Policy
  (the admin console shows it locked).

Check what the machine has:

```powershell
Get-AppxPackage -AllUsers Microsoft.DesktopAppInstaller |
    Select-Object Name, Version, PackageUserInformation
Get-ChildItem 'C:\Program Files\WindowsApps' -Filter 'Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe' -Directory |
    ForEach-Object { Join-Path $_.FullName 'winget.exe' } | Where-Object { Test-Path $_ }
```

Fixes, in order of preference:

0. Let the service do it: `AutoInstallPrerequisites = 1`, then
   `Arkimentum.AppMonitor.Service.exe --prerequisites` (or the admin console button). It installs or
   repairs the package for all users and the tray agent registers it for each signed-in user.
1. Provision App Installer for all users (Microsoft Store for Business / Intune / `Add-AppxProvisionedPackage`),
   then have each user sign in once so the package is registered. On Windows 11 Enterprise it is
   normally already provisioned.
2. Install or update it from the Microsoft Store on a pilot machine and confirm
   `C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe\winget.exe` exists.
3. If the binary exists but the agent does not find it, point it there explicitly:
   `WingetPath = C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_<version>_x64__8wekyb3d8bbwe\winget.exe`
   (REG_SZ). Treat this as temporary - the path contains the package version and breaks on the next
   App Installer update.
4. If winget genuinely cannot be made available on the device, turn it off
   (`WingetEnabled = 0`) and configure the applications you need as web sources instead.

Verify as SYSTEM, not as yourself:

```powershell
psexec -s -accepteula winget --version
```

## winget asks for source agreements

**Symptom:** winget calls hang or fail on first use, or the log shows a prompt about source
agreements or the MSIX terms.

The agreement is per user, and LocalSystem has its own profile. Run once as SYSTEM:

```powershell
psexec -s -accepteula winget list --accept-source-agreements --accept-package-agreements
```

Then confirm `winget source list` works as SYSTEM. If your environment needs additional flags for
every call (for example `--disable-interactivity`), set them once in `WingetGlobalArgs`; avoid
arguments that change winget's output format, because update detection parses that output.

## No tray icon, no notifications

Check in this order:

1. Is the tray process running in the user's session?
   `Get-Process Arkimentum.AppMonitor.Tray -ErrorAction SilentlyContinue`
2. Is launching enabled? `LaunchTrayAgent` must not be 0 in either the policy or the preference key.
3. Is the executable where the service looks? The search order is the `TrayPath` value (read from
   `HKLM\SOFTWARE\Arkimentum\AppMonitor` only, not from the Policies key), then the service's own folder,
   then `..\Tray\`. A non-standard layout needs
   `TrayPath = <full path to Arkimentum.AppMonitor.Tray.exe>` (REG_SZ).
4. Is the logon fallback in place?
   `Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name ArkimentumAppMonitorTray`
5. Start it by hand in the user's session and read the tray log:
   `& "$env:ProgramFiles\Arkimentum\AppMonitor\Tray\Arkimentum.AppMonitor.Tray.exe"`
6. Only one instance runs per session (mutex `Local\Arkimentum.AppMonitor.Tray`); a second start exits
   and leaves the running agent in the notification area. Add `--show` to make it open its window.
   (Agents up to 1.1.40 opened the window on any second start, and every logon has one - the service
   and the Run value both start the agent - so the window appeared about half a minute after sign-in.)
7. The icon may be hidden in the notification-area overflow - check Taskbar settings.
8. No toasts at all, but the icon works: `NotificationsEnabled` is 0, or Windows Focus assist /
   notification settings suppress them for `Arkimentum.AppMonitor.Tray`.

Remote Desktop and Windows "session 0" services: the tray agent only exists in interactive sessions.
If nobody is logged on, user-context updates simply wait.

## The tray agent cannot connect to the service

**Symptom:** the tray log repeats connection failures to `Arkimentum.AppMonitor.Agent`.

- Is the service running? `Get-Service ArkimentumAppMonitor`. If it is stopped, the pipe does not exist.
- Does the pipe exist? `[System.IO.Directory]::GetFiles('\\.\pipe\') -match 'Arkimentum'`
- Access denied: the pipe allows Authenticated Users, so a denial usually means the client is not an
  authenticated interactive user (a sandbox, a different logon type, or an AppContainer). Run the
  tray agent as the normal signed-in user.
- The tray agent runs as administrator: installers up to 1.1.60, started by hand, started it with their
  own rights, and it then installed per-user applications as administrator too. End it once from an
  elevated PowerShell (`Stop-Process -Name Arkimentum.AppMonitor.Tray -Force`); the service starts it
  again with the user's rights.
- Third-party endpoint protection can block named-pipe access between a service and user
  applications; allow `Arkimentum.AppMonitor.Service.exe` and `Arkimentum.AppMonitor.Tray.exe`.
- Only one service instance may own the pipe. If you are running `--console` *and* the service, stop
  one of them.

## An application is never detected

The agent compares the version found in the machine's Uninstall keys with the version from the
source. Detection fails when the regex does not match.

```powershell
# what the inventory actually contains
$paths = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
         'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
Get-ItemProperty $paths -ErrorAction SilentlyContinue |
    Where-Object DisplayName -match '7-?zip' |
    Select-Object DisplayName, DisplayVersion, Publisher

# test the configured regex against it
'7-Zip 26.03 (x64)' -match '^7-Zip'
```

Common causes:

- `DetectDisplayNameRegex` too strict (vendor renamed the entry, added "(x64)", a locale suffix or a
  version number). Without the regex, the configured `DisplayName` is matched as a whole-word prefix.
- The application is per-user only, so the service's machine inventory does not see it - set
  `Context = user` (or leave `auto` and make sure the user is logged on with a tray agent running).
- `DetectPublisherRegex` does not match the actual `Publisher` string.
- The entry is filtered out on purpose: entries marked `SystemComponent = 1`, with a
  `ReleaseType` of `Update`/`Hotfix`/`Security Update`, or with a `ParentKeyName` are skipped.
- Web source: `VersionRegex` no longer matches the vendor page (see below).
- winget source: the `WingetId` is wrong and no row of `winget list` passes the identity rule either
  (see [An install asked for administrator rights](#an-install-asked-for-administrator-rights) for how
  the id is resolved), or winget reports the installed version as "Unknown" (then
  `WingetIncludeUnknown` decides whether it counts; since the release after 1.1.60 it also gives winget's
  own `--include-unknown`, without which winget answers such an upgrade with *No available upgrade found*,
  0x8A15002B, and installs nothing).
- For an application whose registry version is unreliable, point `DetectFilePath` at the installed
  executable and let the file version decide.

### The organization Inventory says "no winget package" for a per-user install

The winget ids of per-user installs come from the tray agent: the service runs as LocalSystem and its
own `winget list --scope user` only sees SYSTEM's packages, so before each inventory it asks every
connected tray agent for that user's listing (`runUserPackageList`, about 45 seconds). A user who has
no tray agent running, or one from a version that predates the message, therefore shows "no winget
package" for their per-user installs unless the catalog (or a configured application) already knows
the product and supplies the id. The service log says how many user-scope rows each agent reported.

### winget says "No installed package found" for an installed program / inventory shows "No winget package"

Seen with Node.js installed from the vendor MSI (winget 1.30): `winget list` prints the program with a
pseudo id such as `ARP\Machine\X64\{89850E15-…}` and an empty Source column, `winget upgrade` never lists
it, and `winget list --id OpenJS.NodeJS --exact` answers *No installed package found matching input
criteria* - although it is installed and `winget show --id OpenJS.NodeJS --exact` knows the package. The
cause is winget's correlation: it ties an installed program to a package through the MSI product code
(or ARP name and publisher), and when the index carries that product code in more than one package
(`OpenJS.NodeJS.LTS` and an `OpenJS.NodeJS.22` line) it refuses to pick one. Whether a given id still
correlates varies between winget versions, users and SYSTEM, so do not rely on it.

The agent handles this without configuration, as long as the application's detection rule
(`DetectDisplayNameRegex`, e.g. `^Node\.js$`) finds the program in the registry:

- the scan takes the installed version from the registry and the available version from
  `winget show --id <WingetId> --exact` (the first configured id winget knows); the log says
  *winget does not correlate the installed product (24.19.0, registry); available version 26.7.0 from
  the package 'OpenJS.NodeJS'*;
- the install runs `winget install --id <id> --exact ... --scope machine` (`--scope user` in the tray)
  instead of `winget upgrade`, and the vendor installer upgrades the program in place;
- success is judged by the registry afterwards: the update only counts as installed when the detected
  version reached the expected one, otherwise it fails with the registry version and winget's exit code
  in the message.

When the log says instead that winget *neither lists it under the configured id(s) nor knows a package*,
the `WingetId` is wrong: check it with `winget search --id <id> --exact`. The organization Inventory
still shows such programs as "No winget package" (winget has no id for them); a configured application
or a catalog entry for the product supplies the id there.

To see exactly what SYSTEM's winget lists - which is what the service works with, and can differ from
your own terminal - run `deploy\Get-SystemWingetDiagnostics.ps1` elevated (it runs `winget list` and
friends as SYSTEM through a one-shot scheduled task and writes
`%ProgramData%\Arkimentum\AppMonitor\Logs\system-winget.txt`); add
`-Extra 'show --id OpenJS.NodeJS --exact --disable-interactivity'` to include the package check.

## A web source stopped working

Vendor pages change. Check the two moving parts by hand:

```powershell
$html = Invoke-WebRequest 'https://www.7-zip.org/download.html' -UseBasicParsing
[regex]::Match($html.Content, 'Download 7-Zip (\d+\.\d+)').Groups[1].Value   # -> 26.03
```

Then confirm the download URL that the placeholders produce
(`{version}`, `{version_nodots}`, `{version_major}`, `{version_underscore}`) really exists. If the
vendor moved to a different URL pattern, update `DownloadUrl`, and update `Sha256Url`/`Sha256` if you
verify hashes.

### The application vanished after switching its source to the vendor web site

Switching an application from winget to `web` is not a way around a winget refusal: the web source
needs `VersionUrl`, `VersionRegex` and `DownloadUrl` of its own (or a catalog entry that supplies
them). Without them the configuration reader drops the application on every reload and logs

```text
[WRN] RegistryConfigurationReader: App JanDeDobbeleer.OhMyPosh uses the web source but lacks VersionUrl/DownloadUrl; skipping
```

so it is neither scanned nor listed, whatever `Enabled` says. Both admin consoles now refuse to
publish or save such an application and name the missing fields; fill them in, or set the source back
to winget. For a package winget refuses because the install technology changed, see
[winget says the install technology is different](#winget-says-the-install-technology-is-different).

An update that was already scheduled when the application was dropped used to stay in the tray at
"Preparing updates…" for good: the install flow found no policy to run and left the update scheduled.
The agent now forgets tracked updates of applications that are no longer configured, enabled or valid,
both at the next scan and the moment such an install comes up (`... no longer configured; dropping its
scheduled install` in the service log).

## Proxy and TLS interception

Web sources use the agent's own HTTP client as LocalSystem, which does **not** pick up a user's
Internet Options proxy.

- Set `ProxyUrl` (for example `http://proxy.contoso.com:8080`) for the agent's own downloads. One address only: a list
  (`proxy1:8080;proxy2:8080`) or the `http=proxy:8080` form cannot be used. The agent then uses the system proxy and logs
  *The setting ProxyUrl (…) is not a usable proxy address*; a publish that contains such a value is refused with a
  message naming `ProxyUrl`.
- `ProxyUrl` does not configure winget. Configure winget's proxy separately (for example
  `winget settings` / `--proxy`, or a machine-wide `WinHTTP` proxy set with
  `netsh winhttp set proxy`), and remember that it must apply to the SYSTEM account.
- A TLS-inspecting proxy must have its root certificate in the machine's Trusted Root store, or
  downloads fail with a trust error.
- If a vendor blocks the default user agent or requires a redirect chain, the error text appears in
  the service log; in that case prefer the winget source for that application.

## The update is found but never installs

- A configured process is running: the update sits in `WaitingForClose`. Check `ProcessNames` and
  whether the process really belongs to that user's session. While other installs are running or
  queued it stays `Scheduled` instead ("letting the other queued installs go first" in the service
  log): the close prompt only comes when it is next in line.
- It is deferred: the log and the tray UI show the time it returns.
- It is not mandatory and the user keeps dismissing it - that is by design. Set `Mandatory = 1` with
  a `DeadlineHours` to enforce it.
- Nothing closes at the deadline: `ForceCloseAtDeadline` is 0, or the grace period
  (`CloseGracePeriodMinutes`) has not elapsed yet. It has to pass while the device is awake: after sleep or a
  restart of the service the user is asked again with a whole new grace period (*the device slept while the time to
  a forced close ran* in the service log). A device that is never awake that long at a stretch never closes the
  application by force; choose a shorter grace period.
- User-context update whose user is not signed in (or has no tray agent): it waits, tracked, until that
  user's tray agent is connected (*user … has no connected tray agent; the install waits until the user is
  back* in the service log). Nothing is checked, asked, closed or downloaded for it meanwhile. A mandatory
  one that is overdue asks again, with a new grace period, when the user is back.
- *The tray agent of … went away during the install*: the user signed out, or the agent ended, in the middle of a
  per-user install. This is not counted as a failure; the check at the agent's return shows whether the install
  finished (*the interrupted install had finished*) or it is tried again. After three times in a row the next is
  reported as failed (*The tray agent disconnected during the install, 4 times in a row*): look for what ends the
  agent, usually the installer itself.
- *queued for 2.0, but 2.1 is offered by now*: a scan found a newer version while the update waited for its turn.
  The newer one is offered anew; "Install now" for the old version does not carry over to it.
- The installer fails: `LastError` and the exit code are in the log. Try the same installer command
  by hand, silently, as SYSTEM.
- The installer's own log: winget runs get `--log`, so an MSI (or Inno, burn) writes its log to
  `%ProgramData%\Arkimentum\AppMonitor\Logs\Installers` (service) or
  `%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Installers` (tray), named
  `<AppId>_<WingetId>_<yyyyMMdd-HHmmss>[_<step>].log`. A failed install's message ends with
  `Installer log: <path>`; the service log names the file at the start of every upgrade. In an MSI log,
  the gaps between the `Action start` timestamps show where the time went. Kept 14 days, at most 50 files.
- The install takes long because winget installs a dependency first (Snagit and the WebView2 runtime):
  winget does this when it does not list the dependency as installed. The agent adds
  `--skip-dependencies` when the dependency is in the Uninstall registry under the package's name but
  winget does not list it (see [Architecture.md](Architecture.md), "Dependencies winget does not see");
  the service log then says *dependency … is installed (…, registry) but winget does not list it*. At
  `Debug` it says why it did not skip.
- The install times out: raise `InstallTimeoutMinutes` for slow installers.

### "Waiting for another installation to finish" / exit 1618 (0x8A150102)

Windows Installer runs one installation at a time; while Windows Update, Intune or a setup someone started
installs, every MSI-based installer is refused with 1618 (winget: 0x8A150102, *Another installation is
already in progress*). From the release after 1.1.48 the service looks before each install, at the update's turn and before
it asks anyone to close an application: while the `Global\_MSIExecute` mutex exists (since the release after
1.1.60 only when the mutex belongs to SYSTEM or BUILTIN\Administrators and the Windows Installer service, an
`msiexec.exe` in session 0, runs) it keeps the turn,
looks again every 10 seconds for up to 15 minutes, and the tray's card says *Waiting for another
installation to finish*. The service log names who holds Windows Installer when the wait begins
(*Windows Installer is in use by msiexec.exe pid … started by …*, every msiexec except the service
instance `msiexec.exe /V`; none listed means the installing process uses Windows Installer directly) and
how long the wait took. Still busy after 15 minutes, or refused with 1618 anyway (an installation that
started after the look, a bootstrapper exe that starts msiexec later): the update goes back to Available
and is tried again by itself about 10 minutes later (*trying again in about 10 min (not counted as a
failure)*, Warning). That is no failure: no retry used up, no "failed" toast, no InstallFailed event, the
user's deferrals untouched; *Install now* tries at once. A take-over (`WingetReplaceOnMismatch`) whose
install is refused after the old version was removed is the exception: that is reported as a failure,
because the application is missing then.

Since the release after 1.1.60 this does not go on unseen: when Windows Installer has been busy at every attempt
for a day (at least six of them), the next one is reported as a failure, with toast, history entry and
InstallFailed event: *Windows Installer was in use by another installation at each of the last 58 attempts, over
25 hours, so X was not updated. In use by msiexec.exe (pid …, session …, started by …).* No installation takes
that long, so look for a hung one: the pid and its parent say whose it is, the service log has its command line,
and a restart ends it.

### "winget's 1.142.0 package installs 1.141.2; waiting for a corrected package"

Sometimes a winget-pkgs manifest carries a version label whose installers are an older release's:
`Microsoft.VisualStudioCode` 1.142.0 pointed at the 1.141.2 installers for over a week (October 2026,
winget-pkgs issue #453148). winget installs the installed version again and exits 0, so up to 1.1.50 every
attempt asked the user to close VS Code, reinstalled 1.141.2 and failed as *winget reported success …
but … is still at 1.141.2, expected 1.142.0*, using up a retry. From 1.1.51 the service checks first, at
the update's turn and before the Windows Installer wait or any close prompt: `winget show --id X --exact
--scope user|machine` (the update's context, run as SYSTEM) names the installer, and when that is an `.exe`
the service reads the version resource from the start of the file - the PE image without its payload
(VS Code's 230 MB setup: 0.9 MB, under a second). A version read this way is used again for up to 4 hours,
but only when it lets the install go ahead: one that would hold the update is always read afresh, since a
vendor may replace the file under the same URL. A read that gave no version is not repeated for an hour, and
automatic installs in that time go ahead unchecked. *Install now* on the application reads again in any case (up to 1.1.60 every answer, also none, was kept until the service
restarted). An installer that carries
exactly the installed version while the package claims a newer one holds the update: nothing is closed
or started, no failure is counted, no toast, history entry or InstallFailed event; the card says *winget's
1.142.0 package installs 1.141.2; waiting for a corrected package*, the update's LastError (device report)
says the same, and the service log has a Warning *winget's package … installs 1.141.2 (…exe), the version
already installed*. The next automatic attempt checks again after 2 hours; *Install now* checks at once.
A corrected manifest keeps its version label but points at other installers, so it installs at the next
check without anyone pressing anything. Only exact equality with the installed version counts: a setup that
carries a number of its own (a wrapper's 1.0.0.0, a build number), an MSI or MSIX installer, an exe without a
version resource, a winget that prints its output in another language, or any failure of the check lets the
install go ahead as before.

### An uninstall window flashes up during a per-user update (Inno Setup)

When a package's manifest says `UpgradeBehavior: uninstallPrevious`, winget first runs the old version's
registered `QuietUninstallString`; Inno Setup registers `"…\unins000.exe" /SILENT`, which asks nothing but
shows a progress window (GIMP on H-SURFACELAP5, 2026-10-19). For a user-context install the tray therefore
rewrites, in the user's own `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall` only, the Inno entries
of that application (`Inno Setup: Setup Version` present, matched by the app's detection rule) from `/SILENT`
to `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` for the duration of the install, and puts the original back
afterwards if the entry is still there with that value (tray log: *made the Inno uninstaller of … very
silent*, *restored the quiet uninstall command of …*). The service never does this: its installs run in
session 0, and it does not write HKLM.

### "No network connection for the download" (0x80072EE7, 0x80072EFD, 0x80072EFF, …)

winget could not reach the download server: *InternetOpenUrl() failed. 0x80072ee7 : The server name or
address could not be resolved*, *0x80072efd : A connection with the server could not be established*,
*0x80072efe/0x80072eff* (connection ended or reset), *0x80072f19* (the certificate revocation server could not
be reached), also as an installer's own code (*Installer failed with exit code: 0x80072eff*, an MSIX that
streams its payload). Typical for a laptop or VM that sleeps or changes networks (H-PARALLELSVM, November
2026: about half of all failures, and Chrome, Acrobat Reader and Firefox used up their three automatic
retries that way). From the release after 1.1.58 such an attempt is no failure: no retry used up, no
history entry, InstallFailed event or "failed" toast; the update's LastError says the network was
unavailable, the card says *No network connection for the download; trying again at …*, and it is tried
again by itself after 30 minutes (service log: *the installer could not be downloaded …; trying again in
about 30 min (not counted as a failure)*). *Update* tries at once. Only connectivity codes count
(timeouts, name resolution, connect/abort/reset, revocation server, Delivery Optimization making no
progress); a certificate error or an HTTP 404 stays a plain failure. A network that stays away is reported
after all: at the 7th refusal in a row, once the first one is a day old, the attempt is a normal failure.

### "Downloading … you'll be asked to close … when it's ready" (the installer is downloaded before the prompt)

From the release after 1.1.58, when an application of a winget update is running at its install turn, the
installer is downloaded first and the user is asked to close the application only once it is on disk; the
install then reuses the file. The sequence in the service log (machine-wide; a per-user update says *in the
session of S-1-5-…*, and the tray log has *Downloading the installer of … ahead of its install* and
*Download ahead of …: success=True*):

1. *Git: git-bash (pid 1234, session 1, …) running; downloading the 2.56.1 installer first (as SYSTEM), the
   user is asked to close it once it is on disk*
2. *git: downloading the installer of 'Git.Git' 2.56.1 ahead of the install (inno, System scope) using …*, then
   the progress steps (*Git: downloading (70 MB)*, *verifying the download*)
3. *git: the installer of 'Git.Git' 2.56.1 (… bytes) is ready in C:\Windows\SystemTemp\WinGet\defaultState\Git.Git.2.56.1\<sha256> …*
   and *Git: the 2.56.1 installer is on disk after 41 s (inno, 70 MB): …; asking for the application to be closed now*
4. *Git: waiting for the user to close …* (the prompt), and after *Close apps and update* the usual
   *Installing Git 2.55.0 -> 2.56.1* - its winget output has *Successfully verified installer hash* without a
   *Downloading https://…* line, and winget's own log (SYSTEM's: `C:\Windows\SystemTemp\WinGet\defaultState\`…
   or the `DiagOutputDir` of the user's App Installer package) has *Found existing installer file at '…'.
   Verifying file hash.* and *Existing installer file hash matches. Will use existing installer.*
5. After the install: *Git: winget used the installer downloaded ahead (it is no longer at …)*. The other
   answer, *winget did not use the installer downloaded ahead (…): it selected another installer or version and
   downloaded for itself; deleted it*, means `winget upgrade` chose another installer than `winget download`
   (it prefers one of the installed copy's type) - harmless, the download simply happened twice; an
   `--installer-type` in the application's `WingetExtraArgs` pins it for both.

Not downloaded ahead, and asked first as before: web-source updates, MSIX and Store installers (*the
installer is not downloaded ahead (winget installs the 'msix' installer … without downloading it first)*),
a version winget cut short in its listing, and a version whose download ahead failed once (*downloading the
installer ahead failed …; asking for the application to be closed first, as before … Not tried ahead again for
2.56.1*; a newer version tries again). A network refusal during the download is a network hold (below):
nothing is closed. A tray agent older than the service never acknowledges the request (*did not acknowledge
the download of …'s installer within 30 s*); its user is asked first. A download whose update is superseded,
installed, dropped or older than 7 days is deleted at the next scan (*the installer downloaded ahead is no
longer needed …*). Only the agent's own SHA-256-named file in winget's folder is ever deleted.

### "The installer found its files in use" (Git: "The following process(es) use Git for Windows")

Some installers refuse to run while processes use their files and, with their message box suppressed,
simply cancel: Git for Windows exits with 1 (winget 0x8A150006, *Installer failed with exit code: 1*), and
its log in `Logs\Installers` says *Defaulting to Cancel for suppressed message box (Retry/Cancel): The
following process(es) use Git for Windows: grep (PID 22352) cut (PID 26720) tail (PID 14748) Please
terminate those processes and retry.* On CPC-hsk-HSNE00X (2026-11-20..25) these were Git Bash tools left
running for five days (same pids in all five failures), not in the catalog's `processNames` (`git-bash`,
`git`, `bash` - bash itself was gone). From the release after 1.1.58 the agent reads that message from
winget's output and the end of the installer log. Such an attempt is no failure (no retry, history entry,
event or toast); the executables named that still run in a user session (never session 0) are added to the
update's processes as full paths (`PendingUpdate.InUseProcessPaths`, e.g.
`C:\Program Files\Git\usr\bin\grep.exe`), so the next turn asks the user to close *grep, cut, tail* like any
blocking application, and *Close apps and update* closes exactly those executables - not another product's
`grep.exe`. For a per-user install only the user's own running programs count, not elevated ones or another
user's. Without anything to ask about (the tools had already ended) the automatic install waits 10
minutes; the card says *The installer found its files in use; trying again at …*. After three such refusals
in a row that the turn never saw coming, the next one is a normal failure. A newer version or a successful
install forgets the learned paths. The catalog's `git` entry was left as it is: listing `grep`/`tail` by name
would match every MSYS2 or Cygwin tool on a developer machine, and the orphans are caught by the installer's
own message instead.

### "The uninstaller of the installed … fails" (0x8A150030, Windows ADK)

For packages whose manifest says `UpgradeBehavior: uninstallPrevious`, winget runs the installed version's
uninstaller before the new installer. When that uninstaller fails, winget exits 0x8A150030 with *Starting
package uninstall... Uninstall failed with exit code: 2148077575* (0x80091007; Windows ADK 10.1.28000.1 on
H-PARALLELSVM, ten identical failures in November 2026). No retry can get past that, so from the release
after 1.1.58 it is a failure (history entry, event, toast) with a reason that says what to do - *Repair or
uninstall … by hand, then use its Update button* - and while the same version is installed it is not
retried automatically and is left out of *Update all* (`PendingUpdate.UninstallFailedVersion`); the card's
own *Update* still tries. A newer package gets one automatic attempt.

## winget found no applicable upgrade, but winget upgrade lists the application

Symptom: an update fails with *winget found no applicable upgrade for 'X' (User scope); installed
version is still ...* (or *the installed package type does not match the installer type*), although
`winget upgrade` in a terminal lists that very application. Typical for products the user installed
from the vendor's own download, not through winget: Perplexity Comet, Bing Wallpaper.

Cause: `winget upgrade` compares the manifest's installers with how the product is installed and
refuses when nothing matches. A manifest that declares only a machine-scope installer never matches a
per-user install (Comet); an exe wrapper in the manifest never matches an ARP entry created by a
per-user MSI (Bing Wallpaper). Those filters are built from the installed package's metadata and no
`winget upgrade` argument relaxes them.

What the agent does: it first tries the plain upgrade with the id the scan resolved and then every
winget id configured for the application. Only when all of them refused does it, in the
user's session, retry as `winget install --force`. `--force` makes winget skip the installed-package
lookup, so no such filter is built. The retry is always filtered to installers that need no
administrator rights: `--scope user` first and, when winget has no per-user installer
(`0x8A150010`, *No applicable installer found*), `--installer-type msix`. When neither exists the
update fails with *'X' has no per-user or MSIX installer in winget, only a machine-wide one* and
nothing is started (see [An install asked for administrator rights](#an-install-asked-for-administrator-rights)).
Success is still judged by the version winget reports afterwards. The retry never runs as SYSTEM,
because a user-scope installer started there would land in SYSTEM's profile; a machine-wide install
with the same problem keeps the original message and needs the vendor installer configured as a web
source instead.

### An MSIX package whose manifest only has an elevated installer is installed for all users by the service

Some packages are registered for the user as MSIX packages while their winget manifest only ships an
installer that needs elevation and declares no scope - `Microsoft.WindowsAppRuntime.1.6` is an exe
(`windowsappruntimeinstall-x64.exe --quiet`) that provisions the runtime. Neither `--scope user` nor
`--installer-type msix` (nor `--scope machine`) selects it, and the service never sees the package at
all, because MSIX registrations are per user. When the user context would give up with the message
above, the tray asks `winget list --id X --exact --details --scope user` what is installed (since the release
after 1.1.60 in whatever language winget prints it: the values are read, not the translated labels); only when
**every** installed row of that id has *Installer Category: msix* and one common *Package Family Name*
does it hand the install to the service (`requestSystemInstall`, at most once per install). The
service accepts only for the user-context install it is waiting for, from that very tray, for one of
the update's own winget ids and a well-formed family name. From the release after 1.1.58 it also makes
sure itself that the id is the application - configured in the application's `WingetId`, or a package
whose name in `winget show --id X --exact`, asked as SYSTEM, matches the application's detection rule -
and that the family is installed for that very user. It then runs an **unscoped**
`winget install --id X --exact` as SYSTEM in session 0 (no UAC prompt is possible there), with
`Get-AppxPackage -AllUsers` / `Get-AppxProvisionedPackage -Online` for that family before and after.
Classic (exe/MSI) installs, portable-only packages and an older service (no answer within 60 seconds)
keep the old failure unchanged.

The same hand-over serves an MSIX installer that winget *does* select for the user but Windows refuses
with **0x80073D28** (*The package installation failed because administrator privileges are
required*, agents from 1.1.50): the package declares restricted capabilities such as
`packagedServices` / `localSystemServices` (it installs its own Windows service), which only an
administrator may add. `Anthropic.Claude` is the case (H-PARALLELSVM, 2026-10-21). Here the service
runs `winget install --id X --exact --scope machine --installer-type msix`: winget ignores the
manifest's scope for MSIX, stages the package and **provisions** it for all users, and as SYSTEM
registers it for nobody ("registration deferred"). Unscoped it would try a per-user add as SYSTEM, or
pick a user-scope exe that installs into SYSTEM's own profile. Expect the "next sign-in" outcome below:
Windows registers a provisioned package at logon. A side effect: users who sign in to the device for
the first time get the application too. The failure messages start with *winget could not upgrade
'X' (User scope): Windows refused its MSIX package because installing it requires administrator
rights (0x80073D28).*

Reading the outcome from the cloud event alone (the tray's install result is the event text):

- *... was installed for all users by the AppMonitor service; this user's copy is now 1.6.9 (package
  A -> B)* - the user's registration moved at once.
- *Installed ... for all users via the AppMonitor service (package B); your copy is still 1.6.6
  (package A -> A) and switches over at your next sign-in or restart* - recorded as installed with a
  restart pending; the next scan after the sign-in shows whether it took.
- *... no newer <family> package is on the device (user package ..., machine ...)* - winget reported
  success but nothing newer arrived.
- *... could not install it for all users: <reason>* - refused, failed, or no answer.
- *... the service refused: 'X' is not one of the application's configured winget ids, ...* - the user's
  session resolved an id the service cannot match to the application (the name in winget differs from the
  one the detection rule expects). When X is right, add it to the application's `WingetId`
  (`;`-separated).
- *... the service refused: the package family '...' is not installed for this user* - the user's copy is
  gone, or registered for somebody else only.

Every message ends with `Service: winget install for all users: exit 0x........; after: <packages>;
before: <packages>`, where each package reads `<version> <arch> [<SID> <InstallState>, ...]`,
followed by `provisioned <version>` or `not provisioned` (S-1-5-18 is SYSTEM). A user SID with
*Staged* or missing next to the new version, while the old version is still *Installed* for it, is the
"pending sign-in" case; the old failure text always comes first when the hand-over did not succeed.

## Several installs of one application

Symptom (agents up to 1.1.35): *winget reported success (exit 0x00000000) but 'X' is still at
<older version>, expected <new version>*, or *winget found no applicable upgrade ... installed version
is still ...*, for an application that `winget list --id X` shows more than once - and the same update
comes back after every scan. Typical: the .NET runtimes (`Microsoft.DotNet.DesktopRuntime.8`,
`Microsoft.DotNet.AspNetCore.8`), which keep every patch release registered side by side, so 8.0.30
stays next to 8.0.31; or two builds of PuTTY. The older agents read whichever row winget printed
first, and the scan and the check after the install could each pick a different one.

The rule now, the same for the scan and for every check after an install: winget lists a package
once per installed version, and **the highest installed version is the application's version**. An
update is offered only when a version newer than that highest install is available, and an install
counts as verified as soon as the expected version (or a newer one) is among the installs, however many
older releases stay registered. winget itself keeps offering the upgrade for the older row (8.0.30 ->
8.0.31 while 8.0.31 is installed too); the agent ignores that offer, so there is no re-install loop.
The log shows it at Debug: *winget lists 2 installs of 'X' ... the highest, ..., counts*. The registry
inventory (web sources, icons) already used the highest matching `DisplayVersion`.

Consequence: an older copy that stays registered is never updated or reported on its own. If it
matters (an old PuTTY that users still start), remove it:
`winget uninstall --id X --exact --version <old version>`.

### The same update is "installed" at every scan (agents up to 1.1.39)

Symptom: *Installed Mozilla Firefox 157.0.0.0: already up to date* in the service log once per scan,
an "installed" toast and a Recent entry each time, and the next scan offers 156.0.1 -> 157.0 again.
The installs sat under **two of the application's configured winget ids**: the current MSIX package
(`Mozilla.Firefox.MSIX` 157.0.0.0) and a leftover Uninstall entry of the classic build
(`Mozilla.Firefox` 156.0.1, in HKCU, pointing at a folder that does not exist - an unelevated run of
the machine-wide installer had written it). winget's full listing shows each under its own id, so the
scan took the first configured id and read 156.0.1; asked by id after the install, winget lists the
MSIX build under `Mozilla.Firefox` as well, so the check found 157.0.0.0 and reported success.

Since 1.1.40 the highest-install rule spans every configured id of the application, in the scan as
in the check after an install (Debug: *winget lists the product under 2 configured ids ... the highest
installed version, ..., counts*). And an install for which winget ran nothing is no longer an install:
the service logs *Nothing to install for X: ... is already installed ... not recorded as an install*,
shows no toast, records no history entry or event, and does not offer that version again until a newer
one appears. The leftover entry itself is harmless then; to remove it, delete the key under
`HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall` whose `InstallLocation` no longer exists.

### An MSIX copy is offered the classic build's update (agents up to 1.1.46)

Symptom: a user-context update such as *Mozilla Firefox 157.0.0.0 -> 157.0.1 (Winget, User)* fails
at every attempt with *winget could not upgrade 'Mozilla.Firefox' (User scope): no applicable upgrade
found ... Installing over it with 'winget install --force' failed as well*, while the user's Firefox is
the MSIX package and `winget show --id Mozilla.Firefox.MSIX` has nothing newer. The same leftover
HKCU entry as above (156.0.1 under `Mozilla.Firefox`) carried the exe package's 157.0.1 over to the
MSIX copy, and the `--force` fallback then tried to put the exe Firefox next to it.

In agents after 1.1.46:

- Across an application's winget ids, only the install that counts keeps an available version: an
  older install of another package lends its offer to nobody (same id side by side, the .NET rule,
  and the same version under two ids still count).
- In a user's session, an offer the listings leave ambiguous (the upgrade listing names another id,
  several rows under the offered id, one version under two configured ids) is checked once per scan:
  `winget list --id X --exact --details` says whether the copy is an MSIX package, and
  `winget show --id X --exact --installer-type msix` whether the offered package has an MSIX installer.
  If not, the first other configured id that has one decides with its own version (Debug/Information:
  *winget offers ... but the installed copy is the MSIX package ...; no update*). An MSIX package winget
  manages by its only id (`Microsoft.WindowsAppRuntime.1.6`) keeps its offer for the service hand-over.
- The `--force` fallback and the take-over never run a non-MSIX installer over an MSIX copy; the
  update fails with *X is installed as an MSIX package; winget offers no MSIX update for it* and
  nothing is started or handed to the service.
- A failed update is retried automatically (up to three times) only 45 minutes or more after the
  failure, so the tray's quick successive scans no longer use up the retries; *Install now* retries
  at once.

### The service reports an MSIX application at a strange version (agents up to 1.1.56)

Symptom: the service log says *PowerShell 7: 2026.1110.418.0 is up to date (winget, System)*, and the
device report, the inventory or the tray's *Recent* tab show PowerShell at 2026.1110.418.0 while the
user's own listing shows 7.7.0.0 (Windows Terminal alike: 3001.25.3131.0 for 1.25.3131.0).

Cause: as LocalSystem, `winget list --scope machine` lists a **provisioned msixbundle** by the bundle's
identity name and the bundle's own version (`Microsoft.PowerShell  Microsoft.PowerShell
2026.1110.418.0`, local identifier `MSIX\Microsoft.PowerShell_2026.1110.418.0_neutral_~_8wekyb3d8bbwe`).
The bundle version is not the application's, and SYSTEM's `winget upgrade` compares the manifest's
versions against it, so the machine scope can never see 7.7.1.

In agents after 1.1.56 the service reads such rows as what they stand for. When a row of an application it
checks is named like an MSIX package (`Microsoft.PowerShell`), it enumerates the machine's packages and
bundles once per scan (`Get-AppxPackage -AllUsers -PackageTypeFilter Main,Bundle` in Windows PowerShell
5.1, plus the provisioned bundles under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications`).
A row whose Name is a bundle's package name and whose version is that bundle's then reads the version of
the family's highest package (registered or staged for any user), or *unknown* when there is none, never
the bundle's; it carries no update in the machine scope (MSIX bundles are updated in each user's
context, so give such applications context *auto* or *user*), and SYSTEM's upgrade offers for the bundle
are ignored. Information: *'Microsoft.PowerShell' is a provisioned MSIX bundle in winget's System-scope
listing, which shows the bundle's version 2026.1110.418.0; its package is at 7.7.0.0. MSIX packages are
updated in each user's context, so this scope offers no update.* The cloud inventory's machine-scope rows
get the package version the same way. Records written earlier with the bundle's version (the 1.1.56
take-over's tracked update and history entry) are corrected at the next scan, once each: *powershell|System|-:
installed version corrected from 2026.1110.418.0 (the provisioned MSIX bundle's) to 7.7.0.0 (its
package's)*. A cloud event already sent keeps its version. If the enumeration fails, a Warning says
*Enumerating the MSIX packages for the machine-scope listing failed (...)*, and bundle rows read
*unknown*.

### An application was updated twice, for the device and for the user (agents up to 1.1.59)

Symptom: the tray shows two cards for one application (Oh My Posh, Claude, Teams, Outlook), and shortly after
the first install a second one "installs" and finds nothing to do.

Cause: an MSIX package that is provisioned for all users appears in SYSTEM's winget listing and in that of
every user who has it registered. Both offered the update, although the machine-wide install moves the user's
registration as well.

Agents after 1.1.59 install it once, as SYSTEM, and log *the update to 33.6.1 for S-1-12-1-... is the MSIX
package the service updates for all users; not installing it twice*. If the machine-wide update fails, or the
next scan still finds the user's copy outdated, the update is offered for the user as before.

## winget says the install technology is different

Symptom: the tray's card says *winget offers 7.7.0.0 only with a different installer type than the
installed copy; it cannot be upgraded in place* (agents up to 1.1.55: the update failed, with a toast),
and winget's output contains

> A newer version was found, but the install technology is different from the current version
> installed. Please uninstall the package and install the newer version.

(exit code `0x8A15008E`). Oh My Posh (`JanDeDobbeleer.OhMyPosh`) is the typical case: the installed
build came from the old Inno Setup exe while the current manifest ships an MSIX package. PowerShell 7.7.0
(November 2026) is another: it ships only as MSIX, while devices have the MSI (`PowerShell 7-x64`).

Cause: the product on the device was installed with a different technology than the one the manifest
now uses (exe to MSIX, MSI to exe, ...). winget will not upgrade across that line, and no argument
changes it - `winget install --force` would only put the new package next to the old one.

Without the take-over below, the agent does not count this as a failure: nothing was installed and
every further attempt would be refused alike, so the update is **held** for that version
(`PendingUpdate.TechnologyMismatchVersion` in `state.json`) - no failure count, history entry, cloud
event or toast, and no automatic install, close prompt or forced close. The hold has no time limit; it
ends when a newer version is offered, when `WingetReplaceOnMismatch` is switched on for the application
(the next policy tick runs the take-over, without waiting for a scan), or when the user picks *Update*
(which may simply be refused and held again). Reminders that the update exists continue as usual.

Before the refusal there may be a **partial upgrade**: winget installs the latest version that still has
an installer of the installed copy's type, so `winget upgrade` of PowerShell 7.6.9 (MSI) installed 7.6.10
(the last MSI) and exited 0. The agent records that as installed - history, cloud event and toast say
*7.6.9.0 -> 7.6.10.0* and *7.7.0.0 still pending* - and keeps the update for 7.7.0.0 pending, with no
post-install grace and no failure counted (agents up to 1.1.55 reported *still at 7.6.10.0, expected
7.7.0.0* as a failure). The next attempt then meets the refusal and the hold.

Fix: set `WingetReplaceOnMismatch = 1` (DWORD) on that application, in the registry or in the
application editor ("Replace mismatched installs"). The agent then does what winget's message asks:
`winget uninstall --id <id> --exact` for the current package, followed by `winget install --id <id>
--exact` for the new one, both silent and in the same context as the upgrade. Success is judged only
by the version winget reports afterwards. If several versions of the package are registered and winget
refuses to choose between them (`0x8A150016`, *Multiple versions of this package are installed*), the
agent retries the uninstall once with `--all-versions` so that every registered version is removed.
Because winget reports such a multi-uninstall as failed (`0x8A150066`, *multiple uninstall failed*) when
even one registration resists, the agent judges the removal by what winget lists afterwards - the
package gone, or a different version than the one being replaced - and goes on to the install with a
warning in the log rather than stopping on the exit code.

If winget still lists the old version after that, the agent looks for the usual reason it cannot be
removed: a stale Windows Installer registration, an Uninstall key whose product Windows Installer no
longer has, so its `MsiExec.exe /I{GUID}` uninstall string answers 1605 (*unknown product*) for ever
and winget reports `0x8A150066`. Only an entry in the scope the take-over runs in (HKLM for the
service, the user's own hive for the tray) whose display name is the one winget lists for the id (or
matches `DetectDisplayNameRegex`), that carries an MSI product code, and whose product
`MsiQueryProductState` reports as *not installed*, qualifies; the agent then deletes that Uninstall key
and asks winget again, and continues with the install when the package is gone from the listing. Every
deleted key is logged at Warning with its path, display name, version, product code and the Windows
Installer state that justified it; when nothing qualifies, the failure says *no stale Windows Installer
registration found for it*.

Nothing is uninstalled before the replacement is known to be there:

1. `winget show`, with the filter the install will use (`--scope machine` as LocalSystem; `--scope user`,
   then `--installer-type msix` in a user's session), must succeed and name an installer. *No applicable
   installer*, any other failure, a timeout: the current install is left in place. (Agents up to 1.1.60 went
   ahead as LocalSystem when winget gave no answer.)
2. The new installer is downloaded with `winget download` into the folder where winget's install looks for it,
   unless it already is there; the log says *is ready in ...*. When the download fails or its SHA-256 is not the
   manifest's, the current install is left in place.
3. What cannot be downloaded ahead - winget streams an MSIX package, a manifest may prohibit the download, an old
   winget has no `download` - is only asked for: one byte of the installer's URL, through the configured proxy.
   *404*/*410*: the current install is left in place. No connection: the same. Any other answer proves
   nothing about winget's own download, and the take-over goes on.

When the reason is the network, the update is held and tried again like any other
(*The network was unavailable*), not counted as a failure.

As LocalSystem an **MSIX** installer (PowerShell 7.7: the manifest has nothing else and declares no scope): the
install runs `winget install ... --scope machine --installer-type msix`, which stages the package and
provisions it for all users (as SYSTEM, registration is deferred to each user); `--custom`/`--override`
from `WingetExtraArgs` are left off that install (an MSIX package takes no installer switches - drop
MSI-only arguments such as `--custom USE_MU=0` from the application anyway). SYSTEM's winget listing may
not show a package registered for nobody, so when it does not show the new version the agent reads the
package registrations (`Get-AppxPackage -AllUsers`, `Get-AppxProvisionedPackage -Online`, Windows
PowerShell 5.1) for the family SYSTEM's `winget list --details` names, or - when it names none - for
packages whose name is the winget id (`Microsoft.PowerShell`); a provisioned or registered package at the
target version or newer counts as installed. Windows registers a provisioned package for existing users
only at their next sign-in, so the service then asks the tray agent of every signed-in user to register
that family right away (`RegisterPackageMessage`; the tray does what `Add-AppxPackage
-RegisterByFamilyName -MainPackage <family>` does, unelevated, and skips it when the user has it
already). A failure there is only a warning in the tray's log; the next sign-in registers it anyway.
For PowerShell this means `C:\Program Files\PowerShell\7` goes away with the MSI: the MSIX `pwsh` lives
in each user's package registration, so scheduled tasks and scripts that run `pwsh` as SYSTEM lose it.

Caveat: it is off by default because the uninstall comes first. Between the two steps the application
is not installed. If the install then fails, the error says so (*The previous install was removed;
installing ... failed ... The application may now be missing on this device; it will be installed
again.*), and the agent keeps that on record (`ReinstallOwed` in `state.json`, written before the
uninstall, so a restart in the middle does not lose it). The card reads *Removed for its update and not
installed right now*, scans that find nothing keep the update, and the agent runs a plain `winget install`
in the same scope: after 45 minutes at the earliest, up to three failures in a row, then only when the user
picks *Install* on the card. The record ends when the application is installed again, by whomever, when it
leaves the configuration, or 7 days after the removal, so an application the user has decided to do without
does not come back for ever; until then, removing it by hand does not stop the agent (disable the
application instead). The uninstall never passes `--purge`, so
winget leaves the user's data alone, but a product that keeps its settings inside its install
directory can still lose them.

## An install asked for administrator rights

The guarantee: nothing the tray agent starts in a user's session asks for administrator rights.
Machine-wide installs are the service's job (LocalSystem, session 0, never a prompt).

- **The id winget itself names, resolved by the app's identity rule.** The scan does not need a
  curated list of alternative ids. The winget id is the id of the row in winget's own listing whose
  name passes the application's identity rule (`DetectDisplayNameRegex`, or the `DisplayName` as a
  whole-word prefix when no regex is set; winget has no publisher column, so `DetectPublisherRegex`
  plays no part here). Configured ids are hints that take precedence, in this order:
  1. a configured id that the full per-scope `winget list` (read once per scan and scope) lists, or
     that `winget list --id <id> --exact` finds when the listing cannot settle it;
  2. otherwise the row of the full per-scope `winget list` whose name passes the rule - the log says
     *resolved winget id '...' from winget's ... listing by name* (Adobe Reader 32-bit resolves to
     `Adobe.Acrobat.Reader.32-bit` for a policy naming `Adobe.Acrobat.Reader.64-bit`);
  3. then `winget upgrade` (the listing, fetched once per scan and scope), which names the id that can
     actually upgrade the product: a configured id in that listing wins, otherwise a row whose name
     passes the rule and that describes the same install (same id, installed version or name).
     `winget list` shows an installed product under every manifest that matches it, so this is how the
     Firefox MSIX build ends up under `Mozilla.Firefox.MSIX` and a per-user Chrome under
     `Google.Chrome.EXE` (the only Chrome package with a user-scope installer).

  Rows with a pseudo id (`MSIX\...`, `ARP\...`), a truncated id (`…`) or no source are never used.
  When several rows pass the rule, the id sharing the most leading dot-separated segments with the
  first configured id wins, then the highest installed version, then the id in alphabetical order.
  When the upgrade listing names nothing usable, the scan keeps the `winget list` match, so products
  that `winget upgrade` refuses (Perplexity Comet, Bing Wallpaper) are still found. The identity rule
  therefore has to be precise: `^Google Chrome$` does not pick up Chrome Beta, `^Google Chrome` would.
- **The resolved id first, then the configured ids, before any fallback.** The install tries the id
  the scan resolved, then each configured id, with the plain `winget upgrade --scope user`. An id
  winget does not list as installed at all (`0x8A150014`) is skipped: it is a hint for another build
  of the product. The fallbacks (`winget install --force`, the `WingetReplaceOnMismatch` take-over)
  only run once every remaining id refused with *no applicable upgrade* (`0x8A15002B`) or *install
  technology is different* (`0x8A15008E`).
- **Never a machine-wide installer per user.** The fallbacks' `winget install` runs with
  `--scope user`, then with `--installer-type msix` (MSIX installs are per user and never elevate),
  never without a filter. When winget has neither (`0x8A150010`), the update fails without running
  anything. The take-over checks this with `winget show` before it uninstalls, so it does not remove
  an application winget has no such installer for; an install that has to be made up for later
  (*Removed for its update*) uses the same two filters.
- **Never a portable copy instead of an update.** Before the `--scope user` attempt the agent asks
  `winget show --scope user` which installer that selects. When it is a portable package (Notepad++
  and VLC only offer a portable zip in user scope) the attempt is skipped and only the MSIX attempt
  remains, because a portable install would put a second copy next to the real one instead of
  updating it. The take-over's pre-check treats a portable user-scope installer as no per-user
  installer at all.
- **RunAsInvoker for everything the tray starts.** winget, and the installers it or a web source
  starts, run with `__COMPAT_LAYER=RunAsInvoker`: Windows does not raise a UAC prompt for an
  installer whose manifest asks for administrator rights; it runs with the user's rights and succeeds
  per user or fails. This does not stop a program that explicitly asks for elevation, which is why
  the filter above comes first.

What the user sees instead of a prompt: a failed update with the reason, for example *'Mozilla.Firefox'
has no per-user or MSIX installer in winget, only a machine-wide one; the agent does not start
installers that need administrator rights in a user's session.*

Example: a device with both Firefox builds - the MSIX package (listed by winget under both
`Mozilla.Firefox` and `Mozilla.Firefox.MSIX`) and the classic build in `C:\Program Files\Mozilla
Firefox`. The scan matched the MSIX build under `Mozilla.Firefox`; `winget upgrade --id
Mozilla.Firefox --scope user` refused (`0x8A15002B`), and older agents then ran an unscoped
`winget install --force --id Mozilla.Firefox`, whose only installer is the machine-wide nullsoft
setup: a UAC prompt. `winget upgrade --scope user` lists exactly one Firefox row, under
`Mozilla.Firefox.MSIX`, so the scan now picks that id - by id when it is configured, by name
(*Mozilla Firefox* passes `^Mozilla Firefox`) when it is not - and its MSIX installer upgrades the
build silently; if the listing is unavailable, the install still tries any configured
`Mozilla.Firefox.MSIX` before any fallback.

## SYSTEM is refused its own files, or machine-wide installs ask for UAC

Symptoms seen on 1.1.2 to 1.1.7, all at once on the same device: `StateStore: Could not save state ...
Access to the path is denied` although the ACL on `state.json` is correct, `winget.exe was not found
(SYSTEM context)` right after a prerequisite check had found it, `Could not close ... Access is
denied` when the service tried to end a process, and installers the SYSTEM service started that ran in
the user's session and showed a UAC prompt (winget printed "The installer will request to run as
administrator. Expect a prompt."; the service log shows `Started "winget.exe" ... in session 1`).

Cause: identifying a pipe client with `NamedPipeServerStream.RunAsClient` leaked the client's
impersonation into the service's async flow on .NET 10. The calling thread was reverted, but every
continuation after the next await - and every task started from them - ran as the tray's user. Fixed in
1.1.8: the client is identified from its process token without impersonating, and a regression test
covers the flow. `ImpersonationGuard` still logs and reverts should any thread ever be found
impersonating (`Thread N was still impersonating ...` in the service log); on 1.1.8 that line should
never appear.

## The service state was lost or cannot be read

`%ProgramData%\Arkimentum\AppMonitor\state.json` holds the tracked updates (deadlines, deferrals, holds)
and the install history. Every save goes to a temporary file that is flushed to disk and moved into
place, and the state before it stays next to it as `state.json.bak`. When `state.json` cannot be read
at the start of the service, it is kept as `state.json.unreadable` and the backup is used; the service log
says so. Without a usable backup the service starts with an empty state and the next scan finds the
updates again, without their earlier deadlines and deferrals.

To reset the state on purpose, stop the service and delete `state.json`: a missing file is a fresh start,
the backup is not used for it.

## The close-apps prompt keeps coming back
(Before the prompt became a toast it was a dialog window; what follows applies to both.)

Since 1.1.6 a process running in session 0 (as SYSTEM, a scheduled task, an RMM agent's script) is not
treated as blocking at all and is left to the installer; only processes in interactive user sessions
are prompted for or closed. If a device on 1.1.4 or 1.1.5 reported "Could not close pwsh (pid …,
session 0, NT AUTHORITY\SYSTEM …): Access is denied", that is this case.

"Close apps and update" closes what the **tray agent** can reach, and that is only windowed processes
in the user's own session at the user's own integrity level. Three kinds of process are out of its
reach:

- **Console processes** - `pwsh` in Windows Terminal, `node`, `python`. They have no main window, so
  `WM_CLOSE` does nothing at all.
- **Elevated processes** - an administrative PowerShell. A medium-integrity agent may not touch them.
- **Processes in another session** - another signed-in user, a scheduled task, or anything in session 0.

Before 1.2 the service re-checked the blocking processes just before installing, found one of those,
and prompted again - so pressing the button simply brought the prompt straight back, forever.

Now the tray kills what it can in its own session and then hands the rest to the service, which runs
as LocalSystem and can end any of them. In the service log this looks like:

```text
PowerShell 7: closing pwsh (pid 4242, session 3, H-SURFACELAP5\bob) before the install (the user chose Close apps and update)
Terminated pwsh (pid 4242, session 3, H-SURFACELAP5\bob) to install PowerShell 7
```

The prompt itself marks those processes - "pwsh (elevated)", "pwsh (another session
(H-SURFACELAP5\bob))" - and says that the service closes them.

A prompt that comes back at the notification interval after nobody answered it is by design: no answer
within 30 seconds is "Not now", and "Not now" means "ask me again later" (see the next section).

If the prompt still reappears straight after **Close apps and update**:

- Check the **tray version**: an agent older than 1.2 does not send `CloseBlockingProcesses`, so the
  service keeps the old prompt-and-wait behaviour. Update the agent on that device.
- If the install fails instead with `Could not close pwsh (pid …, session …, …)`, the process
  resisted termination even as SYSTEM. Since 1.2 the line says **why** and **which** executable it was:

  ```text
  Could not close pwsh (pid 9, session 0, NT AUTHORITY\SYSTEM, elevated, C:\Program Files\PowerShell\7\pwsh.exe): Win32Exception: Access is denied (Win32 error 5 / 0x00000005)
  ```

  The Win32 code is the part to act on (5 = access denied, typically a protected process; 6 = the
  handle went away). The path tells you whose `pwsh` it is - a scheduled task, an RMM agent, or the
  user's own shell. End it by hand or reboot; the update is retried after the next scan.
- If the line instead reads `pwsh (pid 4711, …, C:\rmm\pwsh.exe): restarted (pid 4711) started again`,
  the kill worked and something restarted the process immediately. The install fails on purpose rather
  than running into files that are still held: find what respawns it (a service, a scheduled task, an
  RMM agent - the path names it), stop that, and let the next scan retry.
- The service only closes processes for a user request that is less than an hour old, or when
  `ForceCloseAtDeadline = 1` and the grace period has run out with the device awake. Anything else keeps asking the user,
  by design.
- Since the release after 1.1.60 the request covers only what was running at the click. An application opened
  again while the update waited for its turn is asked about once more (service log: *chrome (pid …) started after
  the user chose Close apps and update; not closing it for that, asking again*). When the same happens after the
  second click, the update fails with `… started again` and nothing is closed: something relaunches the
  application by itself, or the user went on working in it. The update's button tries again.

## An update is stuck on "Waiting for you to close"

A card that sits on `Waiting for you to close: pwsh` and never moves used to mean the close-apps prompt
had been dismissed without an answer: the service never heard one, the update stayed in
`WaitingForClose`, and in `Quiet` mode nothing prompted again until the next notification interval.

Now:

- The prompt is a toast that waits 30 seconds. Every way it ends without a button - no answer, its
  **X** - is treated as **Not now**, so the service knows the user declined. A click on the toast body
  opens the main window and only takes the prompt down; the card there offers **Close apps and update**.
  For a mandatory update "Not now" sends nothing (it cannot be dismissed); the update waits, still
  `WaitingForClose`, until the service asks again at the notification interval.
- The card itself carries a **Close apps and update** button while an update is waiting, and its status
  says so. Pressing it does what the prompt's button does, at once and without asking again - whether
  the prompt is still on screen (it is taken down) or went away - and needs no new prompt from the service.
  The log says where the answer came from: `User chose Close apps and update for X (on its update card)`.

To see how each prompt ended, check the tray log (`%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\`):

```powershell
Select-String -Path "$env:LOCALAPPDATA\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Tray_*.log" `
  -Pattern 'close-apps prompt|Close apps and update|Not now'
```

| Tray log line | Meaning |
| --- | --- |
| `Showing the close-apps prompt for X (blocking: …)` | The toast went up; the 30 seconds start. |
| `User chose Close apps and update` / `User deferred X by N minutes` / `User chose Not now` | A button. |
| `No answer to the close-apps prompt for X within 30 s; taking it as Not now` | The timeout. |
| `User closed the close-apps prompt` | The toast's X; "Not now". |
| `Took down the close-apps prompt for X: the user opened the main window from it, …` | The toast's body: no answer; the update keeps waiting and its card offers Close apps and update. |
| `Cannot show the close-apps prompt for X: Windows reports the agent's notifications as DisabledForUser` | Notifications for Arkimentum AppMonitor are switched off in Windows (Settings > System > Notifications, or by policy). The user is never asked and every prompt ends as "Not now"; switch them back on. |
| `Took down the close-apps prompt for X: the update moved on` | Installed, installing or deferred meanwhile; nothing was answered. |

Focus assist / Do not disturb also keeps the toast off the screen (it goes straight to the notification
centre), so a user in a meeting is "asked" without seeing it and the prompt ends as "Not now"; the next
one comes at the notification interval.

## The tray lists applications that are not installed here

`Details → Monitored applications` shows the applications the **last check found on this device**, not
the whole configuration: machine-wide installs for everyone, per-user installs only for the signed-in
user. When the configuration covers more than that, a second line says so - "3 of 12 monitored
applications apply to this device".

If the list still looks wrong:

- **Everything is listed.** No scan has produced results yet (fresh install, or `state.json` was
  deleted), so the agent falls back to showing every enabled application. Press **Check now** and look
  again.
- **Something installed is missing.** The check for it failed, so the previous answer stands. Look for
  `Check failed for <app>` in the service log.
- **A per-user application is missing.** Per-user installs are only checked for users whose tray agent
  is connected; sign in, let the tray connect and run a scan.
- **The agent or the service is older than 1.2.** An older service sends the whole enabled set, and an
  older tray ignores the new count - in both cases the panel reads exactly as it did before.
- The **admin console** deliberately keeps showing the full configured count: it is a view of the
  policy, not of one device.

## Configuration changes have no effect

Ask the agent what it actually sees first - it prints every value with the layer it came from:

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --show-config
```

Then work through:

- Values written to the wrong view: a 32-bit PowerShell or a 32-bit installer writes to
  `WOW6432Node`. Use a 64-bit process.
- Group Policy wins: a value in `HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor` overrides the same value
  in `HKLM\SOFTWARE\Arkimentum\AppMonitor`. Compare both keys.
- The value is out of range: it is clamped, not rejected (for example `ScanIntervalMinutes = 1`
  becomes 5).
- The application was skipped: a winget application without `WingetId`, or a web application without
  `VersionUrl`/`DownloadUrl`, is dropped with a warning in the log.
- The change is simply not picked up yet - it is read at the next `PolicyTickSeconds` or scan; restart the
  service to apply it immediately: `Restart-Service ArkimentumAppMonitor`. (`LogLevel` needs no restart;
  `LogDirectory`, `LogRetentionDays` and `MaxLogFileSizeMB` are only read at start-up.)
- The catalog is off (`UseCatalog = 0`) and the values you relied on came from it.

## Admin console

Log: `%ProgramData%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Admin_yyyyMMdd.log` (the same
folder as the service log). Headless runs write there too, so start there when `--export` or
`--import` returns exit code 1.

```powershell
Get-Content "$env:ProgramData\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Admin_$(Get-Date -Format yyyyMMdd).log" -Tail 100
```

### The console closes immediately, or nothing happens when I start it

The executable is `asInvoker` and elevates itself: it relaunches with the `runas` verb and the first
process exits. If the UAC prompt is **declined** (or the user is not an administrator and cannot
supply credentials), the relaunch fails, a message says that administrative rights are required, and
the process exits with code **1**. Nothing is written.

- Start it from an account that is a local administrator, or supply administrator credentials in the
  prompt.
- Check `%ProgramData%\...\Arkimentum.AppMonitor.Admin_yyyyMMdd.log` for the "elevation declined"
  line - a genuine crash looks different.
- UAC disabled through "Never notify" plus an unelevated session, or a policy that blocks
  `ShellExecute` with `runas` (`ConsentPromptBehaviorAdmin = 0` with `EnableLUA = 0`, kiosk or LOB
  lockdowns), can make the relaunch fail. Start the executable from an already-elevated prompt
  instead.
- From a script or an RMM, run it in an already-elevated context; there is no `--elevate` or
  credentials switch.

### Values are greyed out: "Managed by Group Policy / Intune"

That value exists under `HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor`, which wins over the preference
key, so the console refuses to edit it (a local write would simply be ignored by the agent, and
overwritten at the next policy refresh).

```powershell
# what policy actually sets
reg query 'HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor' /s
gpresult /h "$env:TEMP\gp.html"    # which GPO it came from
```

Change it where it is set - the GPO, or the Intune configuration profile or platform script that
writes the Policies key. If the key was written by a script rather than by real policy (an export run
with `--policy`), remove those values from the Policies key to hand control back to the console.

### Testing without administrative rights

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Admin\Arkimentum.AppMonitor.Admin.exe" --user-config
```

Reads and writes `HKCU\SOFTWARE\Arkimentum\AppMonitor` instead of HKLM, does not elevate, and disables
service control (Start/Stop/Restart and "Scan now" are unavailable, because the service reads HKLM and
runs as LocalSystem). Pair it with `Arkimentum.AppMonitor.Service.exe --user-config --console` to
exercise the whole pipeline unprivileged. Lab use only - nothing the console writes in this mode
affects the installed agent.

### Export or import fails

| Symptom | Cause / fix |
| --- | --- |
| `--export` exits 1, log says access denied | The target folder is not writable, or the path is on a share the elevated token cannot reach (mapped drives are per-logon-session: use a UNC path). |
| `--import` rejects the file: "Unsupported settings document schema" | The profile is not `arkimentum-appmonitor-settings/1` - it was produced by a different (newer) version. Re-export it from a matching build. |
| `--import` reports unknown value names or out-of-range numbers | The profile is validated as a whole before anything is written, so nothing changed. Fix the named entries, or re-export from a machine running this version. |
| Import succeeded but a setting did not change | It is policy-managed; the preference layer was updated but the Policies key still wins. Check `--show-config` on the service. |
| Import removed applications you wanted to keep | **Replace** is the default: `Apps\<AppId>` subkeys that are not in the profile are deleted. Use `--merge` (or *Merge* in the dialog). See the Merge/Replace table in [`AdminConsole.md`](AdminConsole.md#merge-vs-replace-precisely). |
| The `.reg` file imported but the agent ignores the values | It was imported by a 32-bit process, so everything landed in `WOW6432Node`. Re-import from a 64-bit prompt, or use `reg import <file> /reg:64`. |
| "Test detection" works in the console but the service never finds the update | The console checks as the signed-in administrator; the service checks as LocalSystem, where winget may not be provisioned - see [winget is not found under SYSTEM](#winget-is-not-found-under-system). Per-user applications are checked by the tray agent in the user's own session. |

### Changes in the console have no effect on the service

The service re-reads the registry on every policy tick (`PolicyTickSeconds`, default 60 s), so give it
a minute before concluding anything - a restart is not needed. If it still disagrees, ask the service
what it sees: `Arkimentum.AppMonitor.Service.exe --show-config` prints every value with the layer it
came from.

## The cloud service

Only relevant when `CloudServerUrl` is configured. Full background: [`Cloud.md`](Cloud.md).

Start with the status file and the switches - they answer most questions without reading a log:

```powershell
Get-Content "$env:ProgramData\Arkimentum\AppMonitor\cloud-status.json" | ConvertFrom-Json | Format-List

$svc = "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe"
& $svc --cloud-status     # enrolled? device id, last sync, applied config version, last error
& $svc --cloud-enroll     # force an enrolment now and print what the server said
& $svc --report-now       # send a report immediately
& $svc --show-config      # every value with the layer it came from, Cloud included
```

### The device never shows up in the console

- All three values must be present, and in the **64-bit** view. A 32-bit script writes them to
  `WOW6432Node`, where the agent does not look:
  `Get-ItemProperty 'HKLM:\SOFTWARE\Arkimentum\AppMonitor' | Select-Object Cloud*`
- `CloudServerUrl` must be `https` and absolute - the client refuses anything else (loopback excepted).
  No trailing path.
- `CloudOrganizationId` must parse as a GUID.
- Run `--cloud-enroll` and read the error. An invalid-key error usually means the enrollment key was
  rotated after this device was provisioned; devices that already enrolled are unaffected by a
  rotation, only new ones.
- Outbound HTTPS from the **SYSTEM** account to the API host, through `ProxyUrl` if one is set.

### Enrolled, but every call fails with 401 or 403

A 401 from the API itself (code `unauthorized`) means that the device key was revoked, or the device record was
deleted in the console. A 403, or a 401 that comes from something in between such as a proxy, says nothing about the
credential: the agent keeps it and tries again later.

After the API's own 401 the agent recovers on its own - the log says *the cloud API rejected the device credential … the device will re-enroll* and it
enrols again on the next attempt, re-attaching to its existing record through `MachineGuid` rather than
creating a duplicate. When the enrollment is refused (the key was rotated, for example), the stored credential is kept
and tried again. To force an enrollment now:

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --cloud-enroll
```

Only delete `%ProgramData%\Arkimentum\AppMonitor\device.credential` first if the file itself is
unreadable.

### `Device credential at ... could not be read; the device will re-enroll`

DPAPI could not unprotect the file - usually because it was copied from another machine (in a disk
image, for example). Harmless: delete it and let the device enrol again. Never include
`device.credential` in a reference image.

### Files were moved to `SetAside`

The data folder `%ProgramData%\Arkimentum\AppMonitor` may be written by SYSTEM and administrators only. The service checks
that at every start. A file or folder that another account owns or could have changed is not used; it is moved to
`SetAside\` (administrators only) and the log says so (`Data folder: ...`). Nothing needs to be done: the organization
configuration is downloaded again, and the device enrolls again if its credential was among them. If `state.json` was
moved, deferrals and deadlines start over; to keep them, look at the file, and if you trust it, copy it back from an
elevated prompt while the service is stopped.

`--cloud-status` shows *NOT USED* and the reason next to a cached configuration the service does not apply, for example one
that belongs to another organization than the configured one.

### A published configuration has no effect

In this order:

1. `cloud-status.json` - did the device fetch the version the console shows? It syncs at most every
   `CloudSyncIntervalMinutes`, then applies at the next `PolicyTickSeconds`.
2. `CloudConfigEnabled` - 0 means the device enrols and reports but configures itself locally.
3. `--show-config` - if the value's layer says `Policy`, Group Policy is out-ranking the cloud. That
   is by design; change it in the GPO or unassign it.
4. Is the value one of `CloudServerUrl`, `CloudOrganizationId`, `CloudEnrollmentKey`? Those are always
   dropped from the cloud layer, on purpose.

Note that `LogLevel` itself can come from the organization configuration: if setting it locally seems
to be ignored, the cloud is winning.

### Configuration arrives, but nothing is ever reported

`CloudReportingEnabled = 0`. That is the whole mechanism - the device still fetches configuration and
still runs queued commands, it just sends nothing about itself.

### A queued command never runs

Commands are collected by the device, not pushed to it: expect up to one `CloudSyncIntervalMinutes`,
and nothing at all while the device is offline. **Check now** in the tray pulls the configuration and
its commands immediately, so it is the quickest way to make a device act on what was just published. The console shows a command as pending until the device
acknowledges it in its next report.

### The device is offline for a long time

Nothing breaks. The organization configuration is cached in
`%ProgramData%\Arkimentum\AppMonitor\cloud-config.json` and keeps being used; scans, deadlines,
deferrals and installs carry on; events accumulate and go out with the first report that succeeds. A
failed sync is a warning in the log and a retry on the next interval.

If `cloud-config.json` is corrupt the agent logs
`Cached organization configuration at ... is unreadable and will be ignored` and falls back to the
registry layers. Delete the file and let the next sync rewrite it.

## Agent self-update

Only relevant when `AgentAutoUpdate` is on (the default) and a feed is reachable. Mechanics:
[`SelfUpdate.md`](SelfUpdate.md).

```powershell
$svc = "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe"
& $svc --check-update     # 0 = nothing to do, 2 = an update is available, 1 = the feed could not be read
& $svc --update-now       # 0 = installer started or nothing to do, 1 = failed
& $svc --version
```

The decision is printed as one of `UpToDate`, `ChannelMismatch`, `PinnedByTargetVersion`, `NoManifest`,
`Disabled`, `Blocked`, `BackedOff`, `UpdateAvailable`, `Failed` or `Launched`, with a reason.

### It never updates

`--check-update` names the reason; the candidates are:

- `AgentAutoUpdate = 0` - deliberate, typically because Intune or an RMM owns the binaries.
- `AgentUpdateFeedUrl = cloud`, but the cloud connection is not configured, or no release is stored in the API's mirror
  (`Disabled`). An empty value is not "no feed": it means the default, the releases on GitHub.
- The release failed on this device before; the schedule waits 1 to 24 hours before it tries that one again
  (`BackedOff`, `update-failure.json`). *Update now* and `--update-now` do not wait.
- The manifest's `channel` does not match `AgentUpdateChannel` (`stable` vs `preview`).
- `AgentTargetVersion` is a ceiling and the published version is above it (`PinnedByTargetVersion`).
  Self-update never downgrades either, so a device on a higher version is left alone.
- An application install is running, or the installer of a previous agent update still runs
  (`Blocked`).
- The feed host is unreachable from the SYSTEM account. With `AgentUpdateFeedUrl` pointing at GitHub
  that means `api.github.com`, `github.com` and `objects.githubusercontent.com`; set the value to `cloud`
  to read the manifest from the cloud API's mirror instead on locked-down networks (the package still comes from the
  manifest's `packageUrl`).
- The feed URL, or the `packageUrl` in the manifest, is not `https`; the reason says so.
- The feed URL is a GitHub **HTML page** (`github.com/<owner>/<repo>/releases/latest`) rather than the
  API URL (`api.github.com/repos/<owner>/<repo>/releases/latest`), or the repository is private - no
  token is ever sent, so private repositories must be mirrored.

### The download stalls

A package download on which nothing arrives for two minutes is given up (`Failed`, *The download stalled*) and tried again
after 30 minutes. A slow download that still moves is not cut off.

### It downloads but fails verification

The SHA-256 of the downloaded package did not match the manifest. The agent logs both hashes and
installs nothing - that is the mechanism working. Causes: a truncated download, a proxy that rewrites
or inspects the body, or a package that is genuinely not the one that was published. Re-run
`--update-now`; if it repeats, fix the release.

### It installed and now the service will not start

The self-updater runs the installer from the extracted package:
`Install-ArkimentumAppMonitor.ps1 -SourceRoot <temp> -NoSampleApps -SkipPrerequisites`, detached
as SYSTEM. Check, in order, from an **elevated** PowerShell (the package folders are closed to other users):

```powershell
Get-Service ArkimentumAppMonitor | Format-List *
sc.exe qc ArkimentumAppMonitor     # binPath must point into %ProgramFiles%\Arkimentum\AppMonitor\Service
$upd = "$env:ProgramData\Arkimentum\AppMonitor\AgentUpdates"
Get-ChildItem $upd -Recurse -Depth 1
Get-Content (Join-Path $upd '<version>-<random>\install.log') -Tail 100   # the installer's own output
Get-Content "$env:ProgramData\Arkimentum\AppMonitor\update-pending.json"
```

`install.log` is where the failure will be: the self-updater redirects the installer's output there.
`update-pending.json` records the attempt, and the service turns it into either an *Agent
updated* or a failed-update event. The downloaded package and the extracted payload are
kept under `AgentUpdates\<version>-<random>\` (the two most recent), so you can run the installer by
hand from there - add `-LogFile` to capture a fresh transcript. Configuration, `state.json`,
`device.credential` and `cloud-config.json` all live outside the install folder and are never touched
by an upgrade.

When `Service\` itself is missing and `Service.old\` is there, the device lost power in the instant the folders were
swapped: run the installer again, or rename `Service.old` to `Service` and start the service.

### An update keeps reinstalling itself

Two mechanisms are replacing the same files - typically self-update and an Intune Win32 app deployment
of the same product. Set `AgentAutoUpdate = 0` (locally, from the admin console, or as a policy
registry value) and let the deployment tool own the binaries, or stop deploying it and let the agent
update itself.

## The service does not start

```powershell
Get-Service ArkimentumAppMonitor | Format-List *
Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager' } -MaxEvents 20 |
    Where-Object Message -match 'Arkimentum'
```

- Wrong binary path after a manual move: `sc.exe qc ArkimentumAppMonitor`.
- Framework-dependent build without the .NET Desktop Runtime on the machine - either install the
  runtime or deploy the self-contained build (`Build-Release.ps1 -SelfContained`).
- The log folder is not writable by LocalSystem (only relevant with a custom `LogDirectory`).
- Run `Arkimentum.AppMonitor.Service.exe --console` elevated: startup errors that the SCM only reports as
  "the service did not respond" are printed in full there.

## Collecting a support bundle

```powershell
$dest = "$env:TEMP\ArkimentumAppMonitor-support"
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Copy-Item "$env:ProgramData\Arkimentum\AppMonitor\Logs\*.log" $dest -ErrorAction SilentlyContinue
Copy-Item "$env:ProgramData\Arkimentum\AppMonitor\state.json*" $dest -ErrorAction SilentlyContinue
Copy-Item "$env:LOCALAPPDATA\Arkimentum\AppMonitor\Logs\*.log" $dest -ErrorAction SilentlyContinue
# installer logs written by winget --log (service and tray)
Copy-Item "$env:ProgramData\Arkimentum\AppMonitor\Logs\Installers" "$dest\Installers" -Recurse -ErrorAction SilentlyContinue
Copy-Item "$env:LOCALAPPDATA\Arkimentum\AppMonitor\Logs\Installers" "$dest\InstallersUser" -Recurse -ErrorAction SilentlyContinue
# cloud link and the cached organization configuration (device.credential is deliberately NOT copied:
# it is the device's secret and is useless off this machine anyway - DPAPI is machine-bound)
Copy-Item "$env:ProgramData\Arkimentum\AppMonitor\cloud-status.json" $dest -ErrorAction SilentlyContinue
Copy-Item "$env:ProgramData\Arkimentum\AppMonitor\cloud-config.json" $dest -ErrorAction SilentlyContinue
# a machine-readable snapshot of the configuration (same content as the admin console's JSON export)
& "$env:ProgramFiles\Arkimentum\AppMonitor\Admin\Arkimentum.AppMonitor.Admin.exe" --export "$dest\settings.json"
reg export 'HKLM\SOFTWARE\Arkimentum\AppMonitor' "$dest\preferences.reg" /y
reg export 'HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor' "$dest\policy.reg" /y 2>$null
Compress-Archive -Path "$dest\*" -DestinationPath "$env:TEMP\ArkimentumAppMonitor-support.zip" -Force
```

The logs contain application names, versions, user names and SIDs; treat the bundle accordingly.
