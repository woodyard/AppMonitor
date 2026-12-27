# Architecture

## Components

| Component | Project | Runs as | Responsibility |
| --- | --- | --- | --- |
| Service | `src\Arkimentum.AppMonitor.Service` → `Arkimentum.AppMonitor.Service.exe` | LocalSystem, service `ArkimentumAppMonitor` (delayed auto-start) | Reads the configuration, scans for updates, tracks state, enforces deadlines, installs machine-wide updates, hosts the named pipe, launches tray agents. |
| Tray agent | `src\Arkimentum.AppMonitor.Tray` → `Arkimentum.AppMonitor.Tray.exe` | The logged-on user, one instance per interactive session | Tray icon and toasts, deferral/install choices, closing the user's applications, and per-user scans and installs in that user's session. |
| Admin console | `src\Arkimentum.AppMonitor.Admin` → `Arkimentum.AppMonitor.Admin.exe` | An administrator, elevated (manifest `asInvoker` + self-elevation with the `runas` verb at startup; exit code 1 when UAC is declined) | Edits `HKLM\SOFTWARE\Arkimentum\AppMonitor`, shows policy-managed values as locked, starts/stops the service, asks it to scan, and exports the configuration as a JSON profile, a `.reg` file or a deployment script. See [AdminConsole.md](AdminConsole.md). |
| Core | `src\Arkimentum.AppMonitor.Core` | library | Registry reader, models, inventory scanner, update providers, version comparison, file logging, IPC, and the settings schema / store / exporters used by the admin console (`Configuration\SettingsSchema.cs`, `RegistrySettingsStore.cs`, `SettingsDocument.cs`, `SettingsExporter.cs`). |
| Cloud client | `src\Arkimentum.AppMonitor.Core\Cloud` (`CloudClient`, `CloudConfigCache`, `DeviceCredentialStore`, `CloudContracts`) | library, used by the service and the console | Enrolment, configuration fetch with ETag, reporting, release manifests, the DPAPI-protected device credential, and the wire contracts both sides serialise. Inert until `CloudServerUrl` is configured. |
| Cloud service | `cloud\` (Azure Functions, Azure SQL, Blob, Bicep) | Azure, optional | Organization configuration, device records and inventory, queued commands, the release mirror, and the Entra-authenticated admin API. See [`Cloud.md`](Cloud.md) and [`cloud/README.md`](../cloud/README.md). |
| Brand UI | `src\Arkimentum.AppMonitor.UI` | library | WPF theme, styles, fonts and shared controls used by the tray agent and the admin console. |
| Catalog | `catalog\catalog.json`, published next to the service exe | data | Ready-made application definitions (winget ids, vendor URLs, detection regexes, process names) used as a fallback layer for per-app **identity, source and detection** values. It never supplies behaviour. |

```mermaid
flowchart LR
    subgraph Machine["Machine (session 0)"]
        SVC["Arkimentum.AppMonitor.Service.exe<br/>LocalSystem"]
        STATE[("state.json<br/>%ProgramData%")]
        SLOG[("Service log<br/>%ProgramData%\...\Logs")]
        CAT[("catalog.json")]
        CCFG[("cloud-config.json<br/>cached org configuration")]
        CRED[("device.credential<br/>DPAPI")]
    end

    subgraph Registry["Registry (HKLM, read-only)"]
        POL["SOFTWARE\Policies\Arkimentum\AppMonitor<br/>Group Policy / Intune"]
        PREF["SOFTWARE\Arkimentum\AppMonitor<br/>local preferences"]
    end

    subgraph Sessions["Interactive sessions"]
        T1["Arkimentum.AppMonitor.Tray.exe<br/>session 1"]
        T2["Arkimentum.AppMonitor.Tray.exe<br/>session 2"]
        TLOG[("Tray log<br/>%LOCALAPPDATA%")]
        ADM["Arkimentum.AppMonitor.Admin.exe<br/>elevated, on demand"]
    end

    subgraph Sources["Update sources"]
        WG["winget"]
        WEB["Vendor web sites<br/>version page + installer"]
    end

    subgraph CloudSvc["Cloud service (optional)"]
        API["AppMonitor API<br/>/api/v1/device/*, /api/v1/admin/*"]
        GH["GitHub Releases<br/>manifest.json + package.zip"]
    end

    POL -- "wins over" --> CCFG
    CCFG -- "wins over" --> PREF
    POL --> SVC
    CCFG --> SVC
    PREF --> SVC
    CAT --> SVC
    SVC -- "enroll / config / report<br/>outbound HTTPS" --> API
    API --> CCFG
    API --> CRED
    CRED --> SVC
    SVC -- "manifest + package,<br/>SHA-256 verified" --> GH
    ADM -- "Entra ID token:<br/>devices, inventory, publish" --> API
    SVC <--> STATE
    SVC --> SLOG
    SVC -- "machine-wide checks and installs" --> WG
    SVC --> WEB
    SVC <-- "named pipe Arkimentum.AppMonitor.Agent<br/>newline-delimited JSON" --> T1
    SVC <-- "named pipe" --> T2
    SVC -- "launches into session (LaunchTrayAgent=1)" --> T1
    T1 -- "per-user checks and installs" --> WG
    T1 --> WEB
    T1 --> TLOG
    ADM -- "reads and writes" --> PREF
    POL -. "read-only: shown locked" .-> ADM
    SVC <-- "named pipe (admin client):<br/>state, requestScan" --> ADM
```

There are no network listeners. The only local interface is the named pipe; everything else is
outbound HTTPS - to winget sources and vendor sites, and, when the cloud service is configured, to the
API and the release feed. Administrator commands are queued server-side and collected by the device on
its next poll; nothing reaches into the machine.

With no `CloudServerUrl` configured, the whole *Cloud service* box is absent: the agent behaves exactly
as it did before, and `cloud-config.json` and `device.credential` never exist.

## Scan cycle

```mermaid
sequenceDiagram
    participant S as Service
    participant R as Registry + catalog
    participant I as Inventory (Uninstall keys)
    participant P as Providers (winget / web)
    participant T as Tray agent (user session)

    S->>R: Read settings and app policies
    S->>I: Enumerate installed apps (HKLM + every loaded user hive)
    S->>S: Resolve Context for each app (auto -> system / user)
    par system and user context at the same time
        S->>P: Check system-context apps (one winget list + one winget upgrade --scope machine; web in parallel)
    and
        S->>T: RunUserScan (apps resolved to that user)
        T->>P: Check in the user's session (HKCU inventory, one winget list + one winget upgrade --scope user)
        T-->>S: UserScanResult
    end
    S->>S: Merge results into the pending-update set, persist state.json
    S->>T: Notify / PromptClose / RunUserInstall as the policy state machine dictates
```

- The first scan runs `StartupDelaySeconds` after service start (when `ScanOnStartup` is on), then
  every `ScanIntervalMinutes`.
- Between scans a lightweight tick every `PolicyTickSeconds` re-evaluates deferrals, deadlines,
  blocking processes and notification cadence; it does not contact any source.
- The service checks the system-context applications and asks the tray agents for the user-context
  checks at the same time, and merges once all of them are in (a tray gets 10 minutes to answer).
- winget is started a fixed number of times per scan and scope, however many applications are
  configured: one full `winget list` and one `winget upgrade` per winget source the applications use
  (`--scope machine` in the service, `--scope user` in each tray). Every winget application is then
  resolved in memory against that snapshot (`WingetProvider.ClassifyInListing`, then the name and upgrade-listing
  rules in [Troubleshooting.md](Troubleshooting.md#an-install-asked-for-administrator-rights)).
  `winget list --id <id> --exact` only runs for an id the listing cannot
  settle (a truncated id cell, a row without a source, an id winget printed that the table parser did
  not split into a row; at most 10 per scan and scope), and for every application when the full
  listing failed (logged once as a warning). The log line *winget snapshot (System): list 0.6s (57
  rows), upgrade 0.5s (0 rows); 56 app(s) matched in 27 ms; 0 per-app fallback(s); 2 winget
  process(es)* shows what a scan cost. Installs and the checks after them still ask winget about their
  one id, afresh.
- Uncorrelated installs: winget sometimes cannot tie an installed product to any package, typically
  because the index carries the product's MSI product code in more than one package (Node.js from the
  vendor MSI: `OpenJS.NodeJS.LTS` and an `OpenJS.NodeJS.22` line). The listing then shows the product only
  under a pseudo id such as `ARP\Machine\X64\{GUID}` without a source, `winget upgrade` never offers it,
  and `winget list --id <id> --exact` answers "No installed package found". When no configured id is
  installed according to winget, no listing row passes the identity rule, but the registry detection
  found the application, the check asks `winget show --id <id> --exact [--source <source>]` for the
  configured ids in order (an id winget does not know is skipped; cached per id, source and scope for
  the scan) and compares the first package's `Version:` with the registry's version. The result and the
  pending update carry `WingetUncorrelated = true`; the install then skips `winget upgrade` and runs
  `winget install --id <id> --exact [--source <source>] --silent --accept-package-agreements
  --accept-source-agreements --disable-interactivity --scope machine` (the service) or `--scope user`
  (the tray - never unscoped, no MSIX or portable fallback), so the vendor installer upgrades the
  product in place. winget still cannot see the product afterwards, so the result is judged by the
  registry alone: the application's detection rule is applied to the context's Uninstall entries once
  more (the tray receives the rule with `runUserInstall`), and only a version at or above the expected
  one counts as success. When winget knows none of the ids the application stays "not installed", as
  before; when `winget show` fails the check fails and a tracked update is kept.
- Installer logs: every winget run that installs or uninstalls (`upgrade`, `install` in all its
  fallbacks, the take-over's `uninstall`, the SYSTEM hand-over's install) passes `--log <file>`, and
  winget hands the path to installers that take a log switch (an MSI's `/log`, Inno's `/LOG=`); a
  nullsoft installer without one writes nothing. The service writes to `<LogDirectory>\Installers`, the
  tray to `%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Installers`. File names are
  `<AppId>_<WingetId>_<yyyyMMdd-HHmmss>[_<step>].log` (local time; step `install`, `install-msix`,
  `reinstall`, `reinstall-msix`, `install-allusers`, `uninstall`, `uninstall-all`; none for the plain
  upgrade; `-2`, `-3` for a second run in the same second). The service log names the file next to
  *upgrading '…' via winget*, and a failed install ends its message with `Installer log: <path>` (only
  when the installer wrote something), which reaches the cloud event. Before each install the folder
  is pruned: `*.log` files older than 14 days, empty files older than 6 hours, and all but the 50
  newest are deleted (`InstallerLogs.Prune`, never fails the install). A `--log`/`-o` already in
  `WingetExtraArgs` or `WingetGlobalArgs` wins; nothing is added then.
- Dependencies winget does not see: before an upgrade or install, `winget show --id <id> --exact
  --source <source>` with the run's own scope or installer-type filter says which dependencies the
  installer winget will pick declares (the `Dependencies:` section of its `Installer:` block). The
  run gets `--skip-dependencies` only when every dependency is a package dependency (no Windows
  features, libraries or external dependencies), winget does not list it in any scope
  (`winget list --id <dep> --exact` without `--scope`), and an Uninstall entry (HKLM 64-bit and
  WOW6432Node, plus HKCU in the tray; `SystemComponent` entries included) has exactly the package's
  name from `winget show --id <dep> --exact` ("Found <Name> [<id>]"), at a version not below a
  minimum the installer requires. A dependency winget lists is left to winget, which handles it
  correctly. Any lookup that fails means no skip. The case: TechSmith Snagit's MSI declares
  `Microsoft.EdgeWebView2Runtime`, whose Uninstall entry ("Microsoft Edge WebView2 Runtime", a
  `SystemComponent` under WOW6432Node) winget never correlates, so every Snagit update reinstalled the
  runtime for about six minutes. Logged at Information: *dependency Microsoft.EdgeWebView2Runtime
  ('Microsoft Edge WebView2 Runtime') is installed (155.0.4283.45, registry) but winget does not list it;
  installing with --skip-dependencies.*; the reason for not skipping at Debug. The verdict is cached per
  dependency for the provider instance (one scan or one install).
- Web applications are checked in parallel (up to `UpdateChecker.MaxParallelChecks`, 3, at a time)
  alongside the winget applications and never wait for them; winget applications are checked one
  after the other because winget keeps machine-wide state.
- A single check may not take longer than `CheckTimeoutMinutes` (default 3); a single install may not
  take longer than `InstallTimeoutMinutes` (default 30).
- A failure for one application never fails the scan: it is recorded as an error result for that
  application.

### Per-user winget packages in the inventory

The same session-0 boundary applies to the installed-app inventory the service reports to the cloud.
The registry scan sees every loaded user hive and tags each entry with `Context=User` and the owning
SID, but `winget list --scope user` run by LocalSystem only enumerates SYSTEM's own packages, so a
per-user install (GitHub Desktop, Bicep CLI, ...) used to arrive without a package id. Before each
inventory the service therefore sends `runUserPackageList` to every connected tray agent; each agent
runs `winget list --scope user` in its own session and answers with `userPackageListResult`.
Discovery matches a per-user registry entry against its own user's rows first and only then against
the rows the service produced itself, and a row nothing in the registry claims becomes a
`winget`-origin entry in user context. The service waits about 45 seconds, caches the last successful
listing per SID and carries on without the missing ones - a busy tray, an agent older than the
message (it never answers) or a user with no tray running simply falls back to the catalog for the
package id, which is the behaviour that existed before.

### Service command line

The service executable doubles as its own diagnostic tool (`asInvoker`, so it starts without a UAC
prompt; console mode warns when it is not elevated).

| Switch | Effect |
| --- | --- |
| *(none)* | Run under the Service Control Manager. |
| `--console` | Run interactively; still hosts the pipe, so a tray agent can connect. |
| `--scan-once` | One scan in the console, then exit. |
| `--show-config` | Print the effective configuration, the resolved applications, and the layer each value came from. |
| `--no-delay` | Skip `StartupDelaySeconds` (implied by `--console` and `--scan-once`). |
| `--prerequisites` | Run the prerequisite check once in the console and exit: `0` = winget is healthy for SYSTEM, `2` = still unavailable, `1` = the check itself failed. Used by the installer and by the admin console's *Install or repair prerequisites* button. |
| `--user-config` | Testing only: configuration from `HKCU`, logs and state under `%LOCALAPPDATA%`, no admin rights needed. |
| `--cloud-status` | Print the cloud link's state - enrolled or not, device id, last configuration version and time, last report, last error, plus the effective settings and what is cached - and exit. Read-only, so it is safe while the service is running. Exit code 0. |
| `--cloud-enroll` | Enrol now using `CloudOrganizationId` and `CloudEnrollmentKey`, write `device.credential`, then exit: `0` = enrolled, `1` = failed. |
| `--report-now` | Build and send a report from the current state, then exit: `0` = sent, `1` = failed. |
| `--check-update` | Read the release manifest, print the decision (`UpToDate`, `ChannelMismatch`, `PinnedByTargetVersion`, `NoManifest`, `UpdateAvailable`, `Disabled`) and exit without installing: `0` = nothing to do, `2` = an update is available, `1` = the feed could not be read. |
| `--update-now` | Check, download, verify the SHA-256 and start the installer: `0` = started or nothing to do, `1` = failed. |
| `--version` | Print the service version. |

## Cloud sync cycle

Runs only when `CloudServerUrl` and `CloudOrganizationId` are configured. It is a separate loop from
the scan cycle, on `CloudSyncIntervalMinutes` (default 15), and a failure in it never affects update
management.

```mermaid
sequenceDiagram
    participant S as Service
    participant D as device.credential
    participant A as Cloud API
    participant C as cloud-config.json

    S->>D: Load the device credential
    alt None yet
        S->>A: POST /api/v1/device/enroll (organizationId + enrollmentKey + machineGuid)
        A-->>S: deviceId + deviceKey
        S->>D: DPAPI-protect, write, restrict the ACL
    end
    S->>A: GET /api/v1/device/config (Authorization: Device id:key, If-None-Match)
    alt 304
        S->>S: Keep the cached configuration
    else 200
        S->>C: Cache settings + configVersion
        S->>S: Queue the commands that came with it
    end
    S->>S: Execute queued commands (ScanNow, ReportNow, RepairPrerequisites, UpdateAgent)
    opt CloudReportingEnabled
        S->>A: POST /api/v1/device/report (inventory, updates, events, acknowledged commands)
        A-->>S: accepted, configChanged
    end
```

- The configuration is resolved from the **cached file**, not from a network call: the reader layers
  `cloud-config.json` between the policy key and the local preferences on every read, so an unreachable
  server changes nothing about how the device behaves.
- Whether the cloud layer applies at all (`CloudConfigEnabled`) is read from the registry layers only,
  and the layer can never supply `CloudServerUrl`, `CloudOrganizationId` or `CloudEnrollmentKey`.
- A report is also sent right after a scan and after an install finishes, not only on the interval.
- `ReportResponse.ConfigChanged` lets the server tell the device to fetch a new configuration at once
  instead of waiting for the next interval.

Data flows in full, the security model, and the exact fields that leave the device:
[`Cloud.md`](Cloud.md).

## Self-update

Runs on `AgentUpdateCheckIntervalHours` (default 12) when `AgentAutoUpdate` is on, and on demand
(`--update-now`, the *Update agent* command, or a `updateAgent` message from the tray agent or the
admin console).

1. Read the manifest from `AgentUpdateFeedUrl` - a GitHub releases API URL (`.../releases/latest` or
   `.../releases/tags/v1.2.0`, public repositories only) or a direct `manifest.json` - or from the cloud
   API's mirror (`/api/v1/device/release`) when the value is `cloud`.
2. Compare `channel` with `AgentUpdateChannel`, and `version` with the running version and
   `AgentTargetVersion` (a ceiling: anything newer is skipped). `minimumSupportedVersion` is advisory -
   an agent below it logs a warning and updates.
3. Postpone while an application install is running, or while the installer of a previous agent update
   still runs. The schedule leaves a release that failed on this device alone for 1, 4, 12, then 24 hours.
4. Download `packageUrl` to a new folder `%ProgramData%\Arkimentum\AppMonitor\AgentUpdates\<version>-<random>\`,
   hash the file and compare with `sha256`. A mismatch deletes the folder and abandons the update.
5. Extract, check the package really contains `Install-ArkimentumAppMonitor.ps1` and
   `Service\Arkimentum.AppMonitor.Service.exe`, write `update-pending.json`, then start
   `Install-ArkimentumAppMonitor.ps1 -SourceRoot <extracted> -NoSampleApps -SkipPrerequisites`
   **detached as SYSTEM**, output redirected to `install.log` in the same folder - detached because the
   installer stops the service that started it.
6. The installer copies the binaries next to the installed ones, stops the service, swaps the folders by renaming,
   reconfigures the service in place and starts it again. Configuration,
   `state.json`, `device.credential` and `cloud-config.json` live outside the install folder and are
   untouched.
7. On the next start the service reads `update-pending.json`: a changed version is logged as *Agent
   updated* and reported as an `AgentUpdated` event; an unchanged version once the installer has
   ended is a failed update, reported once per attempt (`update-failure.json`). The two most recent package folders are kept.

Releases come from `.github/workflows/release.yml` on a `v*` tag; see [`SelfUpdate.md`](SelfUpdate.md).

## Prerequisites

winget - the `Microsoft.DesktopAppInstaller` package - is the agent's only runtime prerequisite (the
executables are published self-contained). It is also the component most likely to be missing for the
`SYSTEM` account, because App Installer is a per-user MSIX that is not necessarily provisioned for
all users.

The service's **PrerequisiteManager** closes that gap when `AutoInstallPrerequisites = 1` (default):

```mermaid
flowchart TD
    START["Service start, then every<br/>PrerequisiteCheckIntervalHours (24)"] --> CHECK{"winget available to SYSTEM<br/>and >= WingetMinimumVersion?"}
    CHECK -- yes --> OK["Healthy - record version and path"]
    CHECK -- no --> MODULE["Microsoft.WinGet.Client module:<br/>Repair-WinGetPackageManager -AllUsers -Latest"]
    MODULE -- "module missing or failed" --> BUNDLE["Download App Installer .msixbundle + licence<br/>(microsoft/winget-cli release) plus<br/>VCLibs 14 Desktop and Microsoft.UI.Xaml 2.8"]
    BUNDLE --> PROV["Add-AppxProvisionedPackage (all users)"]
    MODULE --> RECHECK{"available now?"}
    PROV --> RECHECK
    RECHECK -- yes --> OK
    RECHECK -- no --> UNHEALTHY["Unhealthy - record last action and error;<br/>winget applications fail their check"]
    OK --> TRAY["Tray agent registers the provisioned package<br/>for the signed-in user<br/>(Add-AppxPackage -RegisterByFamilyName)"]
```

- Everything runs as `LocalSystem`, without user involvement and without a UAC prompt.
- The status (winget version and path, healthy or not, last action and last error) is part of what the
  admin console shows on its Overview page, which can also trigger a repair.
- `Arkimentum.AppMonitor.Service.exe --prerequisites` runs the same check once from a console.
- Outbound HTTPS required: `github.com` and `objects.githubusercontent.com` (the release assets),
  `aka.ms` (redirects), `nuget.org` (the VCLibs / UI.Xaml dependency packages) and the PowerShell
  Gallery (`www.powershellgallery.com`, `psg-prod-eastus.azureedge.net`) for the module route. With
  `AutoInstallPrerequisites = 0` the agent does none of this on its own, so winget has to be provisioned in the image; a
  repair an administrator asks for still runs, unless `WingetEnabled = 0`.

Settings: `AutoInstallPrerequisites`, `PrerequisiteCheckIntervalHours`, `WingetMinimumVersion` - see
[Registry.md](Registry.md#prerequisites).

## Update state machine

Each detected update is tracked as a `PendingUpdate`, keyed by `AppId|Context|UserSid`.

```mermaid
stateDiagram-v2
    [*] --> Available: update detected
    Available --> Deferred: user defers (deferrals left, before deadline)
    Deferred --> Available: DeferredUntilUtc reached
    Available --> Scheduled: user chooses Install now / AutoInstall
    Deferred --> Scheduled: deadline reached (mandatory)
    Scheduled --> WaitingForClose: its turn comes, nothing else is ready, a configured process is running
    Scheduled --> Installing: its turn comes and nothing is blocking
    WaitingForClose --> Scheduled: user closes the apps (queued again)
    WaitingForClose --> Installing: forced close at its turn, once ForceCloseAtUtc has passed
    WaitingForClose --> Deferred: user defers (still allowed)
    Installing --> Installed: installer succeeded
    Installing --> Failed: installer failed or timed out
    Installing --> Available: the user's tray agent went away (interrupted, held for the next check)
    Scheduled --> Available: a newer version replaces the one asked for
    WaitingForClose --> Available: a newer version replaces the one asked for
    Failed --> Available: next scan still sees the update
    Installed --> [*]
```

Rules encoded in the model (`PendingUpdate`):

| Rule | Behaviour |
| --- | --- |
| Deferral allowed | Not while `Installing`, `Installed` or `Scheduled`; not past the deadline; and only while `MaxDeferrals = 0` (unlimited) or `DeferralCount < MaxDeferrals`. |
| Deadline | Only mandatory updates have one: `DeadlineUtc = FirstDetectedUtc + DeadlineHours`. `DeadlineHours = 0` means no deadline, so a mandatory update waits for the user but can no longer be deferred once deferrals run out. |
| Past deadline | `Mandatory` and `now >= DeadlineUtc`: deferral is refused and the install is forced. |
| Blocking processes | The `ProcessNames` of the application that are currently running. For user-context updates only processes in that user's session count. |
| Forced close | When the deadline has passed and `ForceCloseAtDeadline = 1`, the user is warned and `ForceCloseAtUtc = now + CloseGracePeriodMinutes`. From then on, when the update's install turn comes, the tray agent asks the windows to close (`WM_CLOSE`), waits the graceful period, and kills what is left; the service then terminates every survivor in every session. With `ForceCloseAtDeadline = 0` the update simply waits. The countdown only runs while the service does - see "The grace period is time the device was awake" below. |
| Install now | `InstallRequested` and `PrioritizedUtc` (its place in the queue) belong to the version they were given for. When that update is installed, by the agent or outside of it, and when a newer version replaces it while the request still waits, both end (`PolicyEngine.Merge`): the newer version is offered like any other, and nobody is asked to close an application for a version they did not ask for. An update that installs by itself (`AutoInstall`, past its deadline, still to be installed again) goes on by itself with the newer version. |
| Close apps and update | The user pressing the button on the close-apps prompt (or on the update's card in the tray window, which does the same) sets `ForceCloseRequestedUtc`, which for the next hour lets the service terminate the blocking processes that were already running at the click; one started since is asked about again - see "Closing blocking applications" below. |
| Auto install | `AutoInstall = 1` installs without asking as soon as no blocking process is running - no notification other than the optional "installed" toast (`ShowInstalledNotifications`, off by default). |
| Notification style | `NotificationMode` (global, per-app override). `Quiet` (default) announces an update once - `PendingUpdate.Announced` records it - and afterwards only notifies about a deadline approaching, applications to close, or a failed install; there is no "installing" toast. `Reminders` is the pre-1.2 behaviour: one reminder per `NotificationIntervalMinutes` for as long as the update is pending. |
| Dismiss | A non-mandatory update the user dismissed is re-announced after `NotificationIntervalMinutes` in `Reminders` mode; in `Quiet` mode it stays dismissed until a new version appears or a deadline approaches. |
| Failure | `FailureCount` and `LastError` are kept; the update reappears in the next scan and is retried. |
| Windows Installer busy | An attempt refused because another installation held Windows Installer (MSI 1618, winget 0x8A150102; `InstallResult.InstallerBusy`), or whose wait at the turn ran out (below), is no failure: `PolicyEngine.MarkInstallerBusy` puts the update back to `Available` with `InstallerBusyUntilUtc = now + 10 min`, before which `Decide` neither installs, prompts nor force-closes for it. `FailureCount`, the deferrals and `InstallRequested` are untouched; *Install now* and a newer version clear it. Not forever: once at least 6 attempts in a row found it busy and the first of them is 24 hours old (`InstallerBusyRefusals`, `InstallerBusySinceUtc`, `PolicyEngine.HoldsForInstaller`), the next one is an ordinary failure - retry count, history, cloud event, toast - that names who holds Windows Installer as far as that is known. An install, a failure and a newer version end the count; *Install now* does not. |
| Network unavailable | An attempt that could not reach the download server (a WinINet/WinHTTP/Winsock connectivity code as winget's exit code or in its output, `InstallFailureClassifier.NetworkErrors`; `InstallResult.NetworkUnavailable`, also from the tray) is no failure: `PolicyEngine.MarkNetworkUnavailable` puts the update back to `Available` with the reason as `LastError` and `NetworkRetryUtc = now + 30 min`, before which `Decide` neither installs, prompts nor force-closes. *Update* and a newer version clear it. After 6 refusals in a row whose first is a day old (`HoldsForNetwork`), the next is a normal failure. |
| Interrupted | The user's tray agent went away during a per-user install (sign-out, crash, a lost connection), or the service stopped during one. The install may have finished all the same, so this is no failure: `PolicyEngine.MarkInterrupted` puts the update back to `Available` with `InterruptedAtUtc`, and `Decide` neither installs, prompts nor force-closes for it until a scan **begun after that** has looked, which the service asks for as soon as the user's agent is back. The scan either finds the new version (recorded as an install, history and cloud event included) or lets the update be tried again; *Update* and a newer version end the hold, too. `FailureCount`, deferrals, `InstallRequested` and `ReinstallOwed` are untouched. After 3 interruptions in a row (`Interruptions`, `HoldsForInterruption`) the next is a normal failure that says so. See [Installs and the tray's connection](#installs-and-the-trays-connection). |
| Processes in use | The installer refused to run while processes used its files and named them (Git for Windows' Inno message *The following process(es) use …: grep (PID n) …*, from winget's output or the end of the installer log; `InstallResult.ProcessesInUse`) is no failure: `PolicyEngine.MarkProcessesInUse` adds the named executables still running outside session 0 to `ProcessNames` as full paths (`InUseProcessPaths`; `ProcessSelector` matches those by image path, for detection and closing alike), clears a *Close apps and update* given for the old list, and holds the automatic install (not the close prompt) until `InUseRetryUtc = now + 10 min`. After 3 such refusals in a row the next is a normal failure. A newer version or an install forgets the paths. |
| Uninstaller of the installed version fails | winget's 0x8A150030 (*Uninstall failed with exit code …*, from `UpgradeBehavior: uninstallPrevious`; `InstallResult.PreviousUninstallFailed`) is a failure, and `PolicyEngine.MarkPreviousUninstallFailed` records the installed version (`UninstallFailedVersion`): while it is still installed, `Merge` does not retry it automatically and the service refuses it in *Update all* (an `InstallNow` that does not pick it; the tray leaves it out too). The card's own *Update* tries; a newer available version gets one attempt. |
| Installer type changed | winget's refusal *the install technology is different* (0x8A15008E) with no take-over run (`WingetReplaceOnMismatch` off; `InstallResult.TechnologyMismatch`, also from the tray) is no failure: `PolicyEngine.MarkTechnologyMismatch` puts the update back to `Available` with `TechnologyMismatchVersion = AvailableVersion` and the reason as `LastError`, and `Decide` neither installs, prompts nor force-closes for that version - without a time limit - until a newer version is offered, the take-over is switched on (the policy tick copies the setting from the configuration), or the user picks *Update*. No failure count, history entry, cloud event or toast. |
| Removed, still to be installed again | The take-over (`WingetReplaceOnMismatch`) uninstalled the application and the new version did not install. It removes nothing before `winget show` named the new installer and that installer was downloaded (MSIX: its server was asked). Right before the uninstall the provider reports it (`ProviderOptions.ReinstallOwedChanged`; from the tray `UserInstallProgressMessage.RemovingInstall`) and the service saves `PendingUpdate.ReinstallOwed`, so a stop or crash in between is covered; a failed result says it again (`InstallResult.ReinstallOwed`). While it stands (`OwedReinstalls`): a scan that finds nothing installed keeps the update; it installs by itself even without `AutoInstall` (a deferral and the holds above still apply), with the usual retry interval and limit, and *Install* on the card always tries; the attempt is a plain `winget install` in the update's own scope, asks nobody to close the configured processes, and skips the mislabeled check. It ends when the application is installed (at any version), when a scan begun afterwards finds it, when it leaves the configuration, or 7 days after the removal. The device report shows no installed version and says so in the error. |
| Partial upgrade | winget exited with success and the version read back is above the one before but below the target (it installs the latest version that has an installer of the installed copy's type: PowerShell 7.6.9 -> 7.6.10 MSI while 7.7.0 is MSIX only; `InstallResult.PartialUpgrade`). Recorded as an install of the version reached (history, cloud event, toast); `PolicyEngine.MarkPartiallyInstalled` keeps the update for the target `Available` with the new installed version - no `InstalledAtUtc`, so no post-install grace, and no failure counted. |

Pending state is persisted to `state.json` so deferrals, deadlines and deferral counts survive a
service restart or reboot. The same file also holds `AppPresence` - what the last check concluded about
each configured application on this device - which is what "Monitored applications" in the tray is built
from; see [Monitored applications are per session](#monitored-applications-are-per-session).
It also keeps `InstallHistory`: every finished install attempt (app, from/to version, success, time,
context, user SID, a short failure message), newest first, capped at 50. Installed updates are purged
after the retention period, the history is not. Each state message carries the 10 newest entries the
receiving client may see (machine-wide installs for everyone, per-user installs only for their own user)
as `RecentInstalls`, which the tray shows on its "Recent" tab.

The update cards and the "Recent" rows show each application's own icon. The winget catalog carries no icons, so
they come from the device: the scan passes the matched uninstall entry's `DisplayIcon` (or an MSI product's registered
icon, or the only executable in `InstallLocation`) along as `PendingUpdate.IconPath`, which the history keeps too; when
that gives nothing the tray tries the configured process names in App Paths, then an MSIX package with the same display
name, and otherwise shows a monogram tile. Resolved icons are also cached per user as PNGs for the toasts' app logo.

### Closing blocking applications
**Only right before the install.** Installs run one at a time (`UpdateCoordinator.InstallAsync` holds an
install lock), and the blocking check, the close-apps prompt and any forced close - after **Close apps
and update** or by deadline enforcement - happen only once an update holds that lock, immediately before
its installer starts (`PolicyEngine.DecideAtTurn`). A blocked update whose turn comes while another
queued install could start right away gives its turn up and stays `Scheduled` ("Queued for
installation"); it asks once nothing is ahead of it. Waiting for the user never holds the lock: the
update is parked in `WaitingForClose`, the others go ahead, and closing the application queues it again.
The policy tick likewise holds its own close prompt (an `AutoInstall` or mandatory update found blocked)
while an install is running or ready to start (`PolicyEngine.HoldPromptForTurn`). So "Update all" no
longer asks for every application at once and then keeps the user waiting, application closed, while the
other installs run, and nothing is killed long before its install begins.

**Windows Installer first.** Before anything else at its turn - before the blocking check, so nobody is asked
to close an application only to wait - the update looks whether Windows Installer is busy with someone else's
installation (Windows Update, Intune): Windows Installer holds the mutex `Global\_MSIExecute` while an
installation's transaction runs, and an MSI-based installer started meanwhile is refused with 1618. Any
program can create a mutex of that name, without any rights, so it counts only while an `msiexec.exe` from
the Windows system folder runs in session 0, where the Windows Installer service does its work
(`WindowsInstallerActivity.IsBusy`; processes that cannot be read count as busy), and only when its owner is
SYSTEM or BUILTIN\Administrators (`MayBeInstallers`), which a program without administrator rights cannot give
an object. A mutex a user's program made first stays that user's, also when Windows Installer then uses it: the
check says "free", and an installer that is refused is handled as described below. A mutex whose owner SYSTEM may
not read is not the system's either; an agent in test mode, which may not look, counts it. While it is busy the update keeps the turn (the installs behind it would hit the same wall), looks again every 10 s
for up to 15 min (`WindowsInstallerWait`), and carries `WaitingForInstallerSinceUtc`, so the tray's card and
banner say "Waiting for another installation to finish". The service logs the msiexec.exe processes other
than the Windows Installer service (`msiexec.exe /V`) with session, command line and parent. No "Installing"
toast and no install clock during the wait. Still busy after 15 min: the turn is handed on and the update is
put back for about 10 minutes (the "Windows Installer busy" rule above). The check cannot catch everything
(an installation that starts right after it, a bootstrapper exe that starts msiexec later), so a 1618
refusal is classified the same way: the providers mark it `InstallerBusy` (and stop: no other id or fallback
is tried), the tray carries the flag back in `UserInstallResultMessage`, and the service records no failure,
history entry, cloud event or "failed" toast. The check runs before every install, since winget's installer
type is not known up front.

**Download first, then ask.** When an application of the update is running at its turn and the turn would ask
the user to close it (`TurnAction.PromptClose`) or close it itself (`CloseAndInstall`), the installer is
downloaded first, while the application keeps running, and the user is asked only once it is on disk
(`PolicyEngine.ShouldPrefetchAtTurn`). A turn that yields to the installs ahead downloads nothing yet, and a
turn with nothing to close runs one `winget upgrade` as before. The turn in full: mislabeled-package check ->
Windows Installer wait -> blocking check -> (download ahead -> Windows Installer wait again) -> blocking check
-> prompt / close / install. The policy tick's own close prompt (an `AutoInstall` or mandatory update found
blocked) goes to the turn instead while the installer is not on disk (`PolicyEngine.RoutesPromptToTurn`), and
the turn then installs only an update that installs by itself once unblocked (`InstallsWhenUnblocked`), as the
tick would. The mechanism is winget's own (`Workflows/DownloadFlow.cpp`): before every download, for install,
upgrade and download alike, `CheckForExistingInstaller` looks in `<temp>\WinGet[\defaultState]\<id>.<version>`
for a file named by the selected installer's SHA-256 and uses it when the hash matches ("Existing installer
file hash matches. Will use existing installer." in winget's log). `WingetProvider.PrefetchInstallerAsync`
runs `winget show` for the same selection as the install (first candidate id, the available version, source,
`--scope machine` as SYSTEM / `--scope user` in the tray, and `--installer-type`/`--architecture`/`--locale`
from `WingetExtraArgs`, never `--custom`/`--override`), skips MSIX and Store installers (winget streams those),
runs `winget download --skip-dependencies` into a folder of its own, checks the hash, and moves the installer
into winget's `<id>.<version>` folder (the one the download just wrote, `WingetPrefetch.ResolveTempFolder`)
under its SHA-256. A machine-wide update is downloaded by the service, a per-user one by the user's tray
(`RunUserPrefetchMessage`, acknowledged at once; an agent that does not acknowledge within 30 s is asked
first, as before). Web-source updates are not downloaded ahead: `WebProvider.InstallAsync` downloads inside
the install. While it downloads the update carries `PrefetchingSinceUtc` (the card: "Downloading · 312 of
825 MB · you'll be asked to close Git when it's ready"; nothing is closed, the turn is held), then
`PrefetchedVersion`/`PrefetchedInstallerPath`/`PrefetchedAtUtc`; the turn after "Close apps and update" or a
forced close finds the file and downloads nothing. A download that the network refused is a network hold;
any other failure (or an MSIX installer) sets `PrefetchSkippedVersion` and the turn asks first, as before.
After the install the file is gone (winget renamed and removed it) or, when the upgrade selected another
installer (it prefers the installed copy's type, which `download` does not know), deleted; a download whose
update is superseded, installed, dropped or older than 7 days is deleted at the next scan. Only the agent's
own hash-named file is ever deleted.

**Shortest first.** The install lock is a turn gate (`InstallTurnGate`): when an install ends, the waiting
one with the highest priority goes next - an update the user picked on its own first (the *Update* pill on
its tray card, a toast's *Install now*, *Close apps and update*: `InstallNowMessage.Prioritize`, kept as
`PendingUpdate.PrioritizedUtc` until the install ends, earlier picks first; *Update all* picks none), then a
mandatory update past its deadline, then the one whose installs have taken the least time on this device
(the median of its last three successful, timed installs in the history; never timed counts as two
minutes), then the one queued first. A pick never interrupts the install that is running; on a card that is
already queued the pill reads *Update next*. The installs of one policy tick are queued in that order too,
so the first of them is already the right one.

**Progress.** While an install runs the tracked update carries its phase (`Starting`, `Downloading`,
`Verifying`, `Installing`, `Checking`), the downloaded and total bytes when they can be seen, the start time
and the expected duration from the history. winget prints no progress bar with redirected output, but one
line per step; `InstallProgressTracker` maps those lines and, while downloading, reads Delivery
Optimization's job for the download once a second (CIM `MSFT_DeliveryOptimizationFile`: size and bytes so
far; matched by the printed URL, else - a redirect - by the size the URL announces over HTTP HEAD, else as the
only new unfinished winget job). Without DO it falls back to the installer file in winget's download folder
(`%TEMP%\WinGet\<id>.<version>` for a user's winget, `C:\Windows\Temp\WinGet\defaultState\<id>.<version>` for
SYSTEM's), which DO only fills at the end. With `WingetDownloader = wininet` (the default) the service sets SYSTEM's
winget to download over plain HTTP: there is no DO job then, DO is not asked at all (so no other job can be taken
for the download), and the progress comes from that download folder, where winget writes the installer
progressively under its SHA-256 name and renames it after the hash check. The service runs the tracker for its own installs; the tray
runs it for per-user installs and reports through `UserInstallProgressMessage`. Progress is kept in memory only
and broadcast at once on a phase change, otherwise at most every two seconds; the log gets one line per phase,
and the "Installed" line and the cloud event the duration ("installed in 3 min 27 s").

**Only interactive sessions count.** A process in session 0 - a scheduled task, a management agent's
script, a service's helper - never blocks an update and is never closed by the agent: no user can save
work there, and the installer itself handles files in use the way MSI installers do (typically by
finishing with a reboot-required result). Per-user installs look only at that user's session;
machine-wide installs at every interactive session.

Window handles are session-bound and a medium-integrity process cannot touch an elevated one, so the
two halves of the agent can close different things:

| Who | Can close |
| --- | --- |
| Tray agent (per user, medium integrity) | Windowed processes of that user, in that user's own session: `WM_CLOSE` first, then `Process.Kill` |
| Service (LocalSystem) | Everything: console processes with no window, elevated processes, scheduled tasks, other users' sessions, session 0 |

The flow when the user presses **Close apps and update** (on the prompt, or on the update's card):

1. The tray sends `WM_CLOSE` to every blocking process in its own session and waits 30 seconds, so an
   application with unsaved work still gets its say.
2. Whatever ignored that is killed: the very processes that were asked, not others of the same name
   (`ProcessHelper.CloseAsync` does both steps on the instances it found at the start; an update that waits
   for `C:\Program Files\Git\usr\bin\bash.exe` leaves MSYS2's `bash` alone). The button says what it does,
   and the prompt warns beforehand that unsaved changes may be lost. A console process such as `pwsh` in Windows Terminal has no main
   window at all, so this is the only step that ever ends it.
3. The tray sends `installNow` with `CloseBlockingProcesses = true` and `CloseRequestedUtc`, the time of the
   click; the prompt is already gone. It does not ask again for something it can never close.
4. The service records the click's time as `PendingUpdate.ForceCloseRequestedUtc`. On its blocking re-check just before the
   install (`UpdateCoordinator.InstallAsync`), `PolicyEngine.MayServiceForceClose` is now true, so it
   terminates the remaining processes with their process trees - in every session for a machine-wide
   update - logs each one as `Terminated pwsh (pid 4242, session 3, H-SURFACELAP5\bob, elevated)`,
   records a `ForcedClose` event for the cloud report, and installs.
5. If something cannot be terminated at all, the install **fails** with a message naming the process,
   its session, its owner, **the executable behind it and why the kill failed** - the exception type,
   its message and, for a `Win32Exception`, the Win32 error code:
   `Could not close pwsh (pid 9, session 0, NT AUTHORITY\SYSTEM, elevated, C:\Program Files\PowerShell\7\pwsh.exe): Win32Exception: Access is denied (Win32 error 5 / 0x00000005); PowerShell 7 was not updated.`
   It never prompts again for the same thing: that is what used to make the prompt reappear forever for
   an elevated or cross-session `pwsh`.
6. After the settle wait the service looks again, in the same scope. A process with the same name but a
   **new pid** means something restarted it - a service, a scheduled task, an RMM agent - and the install
   fails with `pwsh (pid 4711, …, C:\rmm\pwsh.exe): restarted (pid 4711) started again` rather than
   proceeding into files that are still held. The executable path is there so an owner can see whose
   `pwsh` it actually is.

`MayServiceForceClose` is the single decision point and only two things satisfy it: a user request
that is less than `PolicyEngine.ForceCloseRequestWindow` (one hour) old and covers everything that is in
the way, or deadline enforcement with `ForceCloseAtDeadline = 1` whose grace period has expired. Deferring or dismissing withdraws the
request, and it is cleared when the install finishes or fails. Both belong to one update cycle: a new
cycle, or a newer version superseding a pending one, clears `ForceCloseRequestedUtc` and
`ForceCloseAtUtc`, and a timestamp older than `FirstDetectedUtc` (a state file from an older agent) is
never honoured.

**What a click covers** (`CloseRequestScope`). An install can wait many minutes for its turn, and the user may
open the application again meanwhile. The click covers the processes that started no later than it, and the
descendants of those (the tabs of a browser the tray could not close). A process started later, or whose start
time cannot be read, is not covered: nothing is closed, and the user is asked again (`TurnAction.PromptClose`),
which ends the old request. A new click covers what runs then. When that second click within the hour is
overtaken as well (`PendingUpdate.CloseAskedAgainUtc`), something starts the application by itself, and the
install fails with the "started again" message of step 6 (`TurnAction.StartedAgain`) instead of asking forever;
nothing is killed. The tray applies the same rule when it closes. A request dated in the future (the clock was
set back) is void. Deadline enforcement, which announces its time, still covers whatever runs when it ends.

`PendingUpdate.BlockingDetails` carries what the service could read about each running instance - pid,
session, start time, parent pid, owner, elevation - so the tray's prompt can mark the ones it cannot close itself
("pwsh (elevated)", "pwsh (another session (H-SURFACELAP5\bob))") and explain that the service will
close those. `BlockingProcessInfo` also has an optional `ExecutablePath` and `Reason`, filled in only
for processes that survived or restarted a forced close. All of these are optional and additive: an
older tray or an older service simply does not see them.

**The grace period is time the device was awake.** A countdown to a forced close promises the user time to save
their work, so it only counts while the service runs. `ServiceHeartbeat` beats every 5 seconds on a timer of its
own (the policy tick is configured in minutes and stands still during a scan) and takes more than 30 seconds
between two beats for a break: the device slept, or its clock was set forward, which looks the same. A countdown
announced before the last break (`ForceCloseSinceUtc`, `PolicyEngine.ClearLostCountdown`) is dropped, by the policy
tick and by an install turn that was waiting meanwhile, and the user is asked again with a whole new grace period.
A restarted service drops every countdown it loads, and one whose prompt reached no tray agent does not run at
all. This has no upper limit, on purpose: a device that is never awake for one whole `CloseGracePeriodMinutes` is
asked each time and never closes anything by force. The update still installs as soon as the application is closed.

**The turn looks again before it closes.** A turn belongs to the version it was queued for. Between the start of a
turn and its close prompt lie the package check, the wait for Windows Installer and the download, any of which can
take minutes; after each of them, and last right before it decides, the turn reads the update again
(`UpdateCoordinator.ReadAtTurnAsync`). When a scan has dropped the update, or found another version, or the user has
deferred it, the turn ends there: nothing is asked or closed, and a newer version is evaluated as an update of its
own. Only when the update changes while its application is already being closed does the turn go on, with the version
offered by then, rather than ask for the same application to be closed twice.

#### The close-apps prompt is a toast

The service's `promptClose` is shown by the tray (`CloseAppsCoordinator`, rules in `CloseAppsPrompt`)
as a toast, not a window: "Close apps to update X", the blocking applications with their markers, the
save-your-work warning, the forced-close time when one is scheduled ("Your apps will be closed
automatically at 14:32") and the service hint when something is out of the agent's reach. Its buttons are
**Close apps and update**, the deferral (one option: a "Defer 1 hour" button; several: a selection box
with up to five of them and a **Defer** button) when the update can still be deferred, and **Not now**
unless a mandatory update is past its deadline. It uses the reminder scenario, so it stays on screen
rather than sliding into the notification centre after a few seconds. It is shown whether or not
notifications are switched on in the agent's settings: it is a question, not a notification.

The tray waits **30 seconds** (`CloseAppsPrompt.AnswerTimeout`, measured by the tray; the toast's own
expiry is only a backstop) and then removes the toast and answers **Not now**. Every way out that is not a
button is the same **Not now**: the timeout, the toast's **X** and a toast Windows refuses to show
(notifications for the agent switched off in Windows). A click on the toast body opens the main window and
takes the prompt down without an answer: the update keeps waiting, still `WaitingForClose` and still
queued, and its card offers **Close apps and update** (before 1.1.57 it counted as "Not now", which
dismissed an optional update, so the card offered **Update** and the same prompt came back at the turn).
"Not now" sends `dismiss` for an optional update and nothing for a mandatory one, exactly as the dialog's
button did, so the service learns the user declined instead of leaving the update parked in
`WaitingForClose`, and the next prompt comes at the notification interval as before. The tray log says
which it was (`No answer to the close-apps prompt for X within 30 s; taking it as Not now`, `User closed
the close-apps prompt …`, `User chose Not now …`).

A forced close is never weakened by this: it is only scheduled for a mandatory update past its deadline,
for which "Not now" sends nothing, and `PolicyEngine.Dismiss` keeps `ForceCloseAtUtc` past the deadline
anyway. When such a prompt times out, the tray leaves a silent notice in the notification centre ("Your
apps will be closed automatically at 14:32", with **Close apps and update**) that expires at the close,
and when the service starts the forced close the tray shows "Your apps are being closed now."

A prompt whose update moves on while it is on screen (installing, installed, gone, or deferred from the
main window) is taken down without an answer, and so is every prompt when the agent stops. While an
update is waiting, its card in the main window offers **Close apps and update**, which is the prompt's
own answer carried out at once through `ICloseAppsLauncher.CloseAndUpdate` (`CloseAppsPromptEnd.Card`):
an open prompt is taken down as answered (timer stopped, toast removed), and with none open - it timed
out into "Not now", or the service has not sent one - the apps are closed and the update installed all
the same (`CloseAppsPrompt.CarriesOutWithoutPrompt`). It never asks a second time; the card's status
carries the prompt's "save your work first" instead, with the same "elevated" / "another session (user)"
markers and the line that the service closes those (`CloseAppsPrompt.CardWaitingText`), and reads
"Closing apps…" while it works and until the service's state shows the install request (at most 15 s).
A forced-close notice a timed-out prompt left in the notification centre is removed then. Up to
1.1.56 the button only showed the prompt again, which then had to be answered as well. The
"Close apps and update" button of an older `CloseApplications` update toast is handled the same way.

## IPC

Transport: named pipe `Arkimentum.AppMonitor.Agent`, message-per-line UTF-8 JSON, `System.Text.Json`
polymorphism with a `$type` discriminator (`Core\Ipc\IpcMessages.cs`). The service is the server and
accepts multiple concurrent clients; every tray agent is a client that reconnects with back-off.

Security: the pipe ACL grants `Authenticated Users` read/write, denies network logons, and grants full
control to `LocalSystem` and `BUILTIN\Administrators` (in console mode as an ordinary user, to that user
as well); only the service's own account can create instances of the pipe. The service creates the pipe
as its first instance; when the name is taken it logs an error and keeps trying. The server does **not**
trust the identity in the message: it reads the SID and user name from the token of the client process
and the session id from the pipe handle, so one user cannot act on another user's updates. `ClientKind`
`Admin` only counts for a client that runs elevated (or, when the service itself runs in console mode,
as the same user); any other client claiming it is treated as an `Observer`: it reads state like a tray
agent, but is not taken for the user's tray and has no admin rights.

Limits: a message that a client does not take within 10 seconds ends its connection (a broadcast sends
to all clients side by side, so nobody waits for the slowest); a client must send its first message
within 30 seconds; a line may have 4 million characters; a user may have 16 connections, after which the
oldest is closed.

The client checks whom it has reached before it sends anything: the server must be the registered
service (its process id), or the pipe object must belong to `SYSTEM`, `Administrators` or the current
user. Only a pipe that belongs to another account is refused; a check that cannot be made is logged and
the client carries on.

### Client → server

| `$type` | Class | Payload | Meaning |
| --- | --- | --- | --- |
| `hello` | `HelloMessage` | `SessionId`, `UserSid`, `UserName`, `AgentVersion`, `ClientKind` | Sent on every (re)connect. The server uses the values it read from the client process for identity. |
| `getState` | `GetStateMessage` | - | Ask for a fresh snapshot. |
| `requestScan` | `RequestScanMessage` | - | User pressed "Check for updates". |
| `installNow` | `InstallNowMessage` | `UpdateKey`, `CloseBlockingProcesses` (optional), `CloseRequestedUtc` (optional: when the user clicked; without it the time the message arrives counts) | Install this update now. `CloseBlockingProcesses` is set by the close-apps prompt's **Close apps and update**: the tray has already closed and killed what it could reach in its own session, so the service may terminate the rest (elevated processes, other sessions). An older tray omits it and the service keeps prompting. |
| `defer` | `DeferMessage` | `UpdateKey`, `Minutes` | Postpone by the chosen number of minutes. |
| `dismiss` | `DismissMessage` | `UpdateKey` | Hide a non-mandatory update until the next notification interval. |
| `userInstallProgress` | `UserInstallProgressMessage` | `UpdateKey`, `Status`, `StillRunningRequestId` (optional) | Progress text from a user-context install. With `StillRunningRequestId`: sent after a reconnect for an install that still runs, so the service waits for its result instead of going by a scan in the middle of it. |
| `userInstallResult` | `UserInstallResultMessage` | `UpdateKey`, `Result` (`InstallResult`), `RequestId` (optional) | Outcome of a user-context install. `RequestId` repeats the one of the `runUserInstall` it answers; without it (an older tray) the result only counts for the install waiting on this very connection. |
| `userScanResult` | `UserScanResultMessage` | `ScanId`, `Results` (`UpdateCheckResult[]`) | Outcome of a user-context scan. |
| `userPackageListResult` | `UserPackageListResultMessage` | `ListId`, `Rows` (`UserPackageRow[]`: `Name`, `Id`, `Version`, `Available`, `Source`, `IsTruncated`), `Error` (optional) | The packages `winget list --scope user` knows about in that user's session. `Rows` is empty and `Error` set when winget is missing or failed. |
| `processesClosed` | `ProcessesClosedMessage` | `UpdateKey`, `StillRunning`, `Declined` | Result of a close request. |
| `repairPrerequisites` | `RepairPrerequisitesMessage` | - | Admin console only: check and repair winget now. |
| `updateAgent` | `UpdateAgentMessage` | `CheckOnly` | Check the release feed for a newer agent and, unless `CheckOnly`, install it. Tray and admin console. Refused when `AgentAutoUpdate` is off, while an application install runs, or while another agent update runs; the answer is the `ack` text. |
| `requestSystemInstall` | `RequestSystemInstallMessage` | `UpdateKey`, `WingetId`, `PackageFamilyName`, `UserPackageVersion` (optional) | During a `runUserInstall`, hand the install to the service: the package is installed for the user as MSIX and winget offers the user no installer it may run. Accepted only for the pending install of that connection, once, for one of the update's own winget ids and a well-formed family name; acknowledged with `ack`, answered with `systemInstallResult` (a refusal only with the latter). An older service never answers; the tray gives up after 60 seconds. See [Context resolution](#context-resolution). |

### Server → client

| `$type` | Class | Payload | Meaning |
| --- | --- | --- | --- |
| `state` | `StateMessage` | `Updates`, `LastScanUtc`, `NextScanUtc`, `ScanInProgress`, `ServiceVersion`, `Settings` (`SettingsSummary`, including `CloudConfigured`, `CloudEnrolled` and `OrganizationName` so the tray can show which organization manages the device; `MonitoredApps`/`MonitoredAppCount`, which are **per session** - see below - and the optional `ConfiguredAppCount`, the whole enabled set, 0 from a service older than 1.2), `AgentUpdate` (optional `AgentUpdateStatus`: `RunningVersion`, `LatestVersion`, `UpdateAvailable`, `InProgress`, `LastCheckUtc`, `LastError`, `Enabled`; null from a service that predates client-initiated self-update) | Snapshot of the updates relevant to that session: machine-wide updates plus that user's own. |
| `notify` | `NotifyMessage` | `Kind` (`NotificationKind`), `Title`, `Body`, `Update` | Show a toast. |
| `promptClose` | `PromptCloseMessage` | `Update` (including the optional `BlockingDetails`: pid, session, owner and elevation per running instance) | Blocking processes are running; ask the user to close them (with the forced-close countdown when one applies). |
| `runUserInstall` | `RunUserInstallMessage` | `Update`, `TimeoutMinutes`, `ProxyUrl`, `WingetGlobalArgs`, `WingetIncludeUnknown`, `DetectDisplayNameRegex`, `DetectPublisherRegex` (optional), `RequestId` (optional) | Install this update in the user's session. The detection rule is used to verify an install winget cannot see (`Update.WingetUncorrelated`) against the user's Uninstall entries; an older service leaves it out. |
| `runUserScan` | `RunUserScanMessage` | `ScanId`, `Apps`, `WingetEnabled`, `WebSourcesEnabled`, `ProxyUrl`, `WingetGlobalArgs`, `WingetIncludeUnknown` | Check these applications in user context. |
| `runUserPackageList` | `RunUserPackageListMessage` | `ListId`, `WingetPath` (optional) | Run `winget list --scope user` in the user's session and answer with `userPackageListResult`. An older tray does not know the discriminator, logs the line as a bad message and never answers; the service falls back to its timeout. |
| `closeProcesses` | `CloseProcessesMessage` | `UpdateKey`, `ProcessNames`, `Force`, `GracefulWaitSeconds` | Close (or with `Force`, kill) those processes in the user's session. |
| `ack` | `AckMessage` | `InReplyTo`, `Ok`, `Message` | Acknowledgement / error text. |
| `systemInstallResult` | `SystemInstallResultMessage` | `InReplyTo`, `UpdateKey`, `Ok`, `Message`, `ExitCode`, `MachinePackageVersion` | The outcome of a `requestSystemInstall`: winget's exit code and the package family's registrations after and before (the `Message`), and the highest package version of the family on the machine afterwards. |

Every message carries a `MessageId` and `SentUtc`.

### Installs and the tray's connection

An install in the user's session outlives the connection it was asked for on, so each `runUserInstall` carries a
`RequestId` (saved as `PendingUpdate.UserInstallRequestId`) and its result comes back with it:

- **The connection drops:** the service stops waiting at once and holds the update as *Interrupted* (see the rules
  above). The tray agent goes on installing.
- **The agent is back while the install runs:** it says so (`StillRunningRequestId`), scans leave that update alone,
  and the result settles it. Asked again for the version it is installing, the agent does not run it twice; both
  requests get the one result.
- **The agent is back with a result it could not send:** it sends it then, and the service records it as if nothing
  had happened - for exactly that request. A result of an attempt that has been replaced or recorded settles nothing;
  a success among those only starts a scan.
- **The agent itself was gone** (sign-out): the scan at its return shows whether the install finished.
- **An install the service does for all users** (`requestSystemInstall`) goes on without the agent; the update is held
  until it is done, and a scan begun afterwards settles it.

An older tray sends no id: its results count only on the connection the install was sent to, and late ones are left to
the scan. An older service sends none: the tray then does not keep a result it cannot deliver, since that service
would take it for the outcome of whatever attempt it is waiting for by then.

### Monitored applications are per session

`SettingsSummary.MonitoredApps` is not the configuration - it is the part of the configuration that applies to the
device and the user receiving the snapshot. The service remembers, per configured application and context, what the
last completed check concluded (`ServiceState.AppPresence` in `state.json`: app id, context, user SID, installed,
installed version, when). `BuildState` then lists the enabled applications that were found installed for that
connection: **machine-wide installs for every user, per-user installs only for that connection's own SID**.
`MonitoredAppCount` is the length of that list; `ConfiguredAppCount` is the whole enabled set, so the tray can say
"3 of 12 monitored applications apply to this device".

Three rules keep it honest:

- Before the first scan has produced any result, and after a check that failed, the previous answer stands - and with
  no answers at all the service falls back to listing everything enabled, so the panel is never mysteriously empty.
- Entries for applications that are no longer configured (or no longer enabled) are dropped at the end of every scan.
- An **admin** client gets the full enabled list instead: the console is looking at the policy, not at one device.
  An older service sends every enabled application and no `ConfiguredAppCount`, which every client reads as
  "all of them apply" - exactly the pre-1.2 behaviour.

### Client kinds

`HelloMessage.ClientKind` (`IpcClientKind`) tells the server what the connection is for. The kind is
advertised by the client and only ever **narrows** what it gets - identity and session are still taken
from the impersonated pipe handle, never from the message.

| Kind | Who | Gets | Does not get |
| --- | --- | --- | --- |
| `Tray` (0) | The per-session tray agent | `state`, `notify`, `promptClose`, `runUserInstall`, `runUserScan`, `closeProcesses` | - |
| `Admin` (1) | The admin console (and diagnostic clients) | `state` snapshots, `ack`; may send `getState` and `requestScan` | Never receives notifications, close prompts or user-context work - `notify`, `promptClose`, `runUserInstall`, `runUserScan` and `closeProcesses` are only sent to tray clients. |

So an elevated admin console connected in a session where the user is also signed in does not steal
that user's toasts or installs: the tray agent remains the only client that acts on behalf of the
user, and the console is a read-and-request observer that happens to have write access to the
registry instead.

### Admin console command line

`Arkimentum.AppMonitor.Admin.exe` opens its window on the organization pages with no arguments, as a
standard user and without a UAC prompt. `--local` (deprecated) adds the per-machine "This machine"
group after them and elevates. It otherwise runs headless, also deprecated and also elevating:
`--export <file>` (`.json`, `.reg` or `.ps1`, with `--policy` and `--no-replace-apps`) and
`--import <file.json> [--merge]`. `--user-config` binds everything to HKCU for unprivileged lab use.
Exit code 0 on success, 1 on failure. Details: [AdminConsole.md](AdminConsole.md).

## Context resolution

`Context` decides **who** checks and installs an application.

| Configured | Resolved to | Who does the work |
| --- | --- | --- |
| `system` | System | The service, as LocalSystem. |
| `user` | User (per user SID) | The tray agent in that user's session. |
| `auto` | System if the application is found in the machine hive (HKLM Uninstall keys, 64- and 32-bit); User if it is only found in a user hive (`HKU\<SID>`) | Whichever matches. |

Notes:

- Running as LocalSystem the inventory scanner sees HKLM **and** every loaded user hive, so per-user
  installs of all logged-on users are visible to the service - but installing them still has to
  happen in the user's own session, which is why the work is delegated over IPC.
- A user hive that is not loaded (the user is not logged on) is invisible; that user's per-user
  applications are checked the next time they log on and the tray agent connects.
- Per-user applications produce one pending update **per user** (`AppId|User|<SID>`); a machine-wide
  application produces exactly one (`AppId|System|-`).
- If a user-context update is pending but no tray agent is connected for that user, nothing is
  installed for them until they log on again.
- One exception runs a user-context update as SYSTEM: an MSIX package registered for the user whose
  winget manifest offers no installer the user may run (`Microsoft.WindowsAppRuntime.1.6`, an elevated
  exe without a declared scope). The tray hands it to the service (`requestSystemInstall`), which runs
  an unscoped `winget install` in session 0 and reports the family's `Get-AppxPackage -AllUsers`
  registrations before and after; the service's `InstallAsync` for that update keeps waiting (its
  timeout is pushed out, the install lock stays with it), and the tray judges and reports the result
  as usual - installed, or installed with a restart pending when only the user's next sign-in moves
  their registration. The same hand-over follows an MSIX installer that Windows refused in the user's
  session for want of administrator rights (0x80073D28; `Anthropic.Claude`, whose package brings a
  Windows service); the service then provisions it with `--scope machine --installer-type msix`. See
  Troubleshooting, *An MSIX package whose manifest only has an elevated installer*.
- An MSIX **bundle** is updated in the user context only. In SYSTEM's machine-scope listing a provisioned msixbundle
  appears with the bundle's own version (PowerShell 7.7: 2026.1110.418.0 for the package 7.7.0.0); the
  service resolves such a row to the family's highest package version from one `Get-AppxPackage
  -AllUsers` enumeration per scan and never offers an update for it in the machine scope (see
  Troubleshooting, *The service reports an MSIX application at a strange version*).
- A plain MSIX **package** (no bundle: Oh My Posh, Claude, Teams, Outlook) that is provisioned for all users
  is offered in both contexts, and the machine-wide install moves the users' registrations too. So the
  service installs it once, as SYSTEM, and does not track it for a user whose registered version of that
  package family is the one their own scan found (`PolicyEngine.CoveredBySystemUpdate`; the family and the
  registrations come from the same enumeration). The user's update is offered after all when the
  machine-wide one failed or was refused, or when the scan after it still finds the user's copy outdated.
  Separate copies - a classic per-user install next to a machine-wide one - are still updated each on
  their own.

## Files and paths

| Path | Written by | Content |
| --- | --- | --- |
| `%ProgramFiles%\Arkimentum\AppMonitor\Service\` | installer | Service binaries and `catalog.json`. |
| `%ProgramFiles%\Arkimentum\AppMonitor\Tray\` | installer | Tray agent binaries. The service finds them through `TrayPath`, its own folder, then `..\Tray\`. |
| `%ProgramFiles%\Arkimentum\AppMonitor\Admin\` | installer | Admin console binaries. Started from the all-users Start Menu shortcut `Programs\Arkimentum\Arkimentum AppMonitor Admin`. |
| `%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Admin_yyyyMMdd.log` | admin console | What the console changed. When it runs elevated (`--local`, headless export/import) the log is in `%ProgramData%\Arkimentum\AppMonitor\Logs`. |
| `%ProgramData%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Service_yyyyMMdd.log` | service | Service log, rolled daily and at `MaxLogFileSizeMB` (`..._1.log`, `..._2.log`), pruned after `LogRetentionDays`. |
| `%ProgramData%\Arkimentum\AppMonitor\Logs\Installers\<AppId>_<WingetId>_<yyyyMMdd-HHmmss>[_<step>].log` | winget / installers (service) | Installer logs of the service's winget runs (`--log`); pruned before each install to 14 days and 50 files. |
| `%ProgramData%\Arkimentum\AppMonitor\state.json` | service | Pending updates, deferrals, deadlines, failure counts, application presence, install history. |
| `%ProgramData%\Arkimentum\AppMonitor\Downloads\` | service | Installers downloaded from web sources (`StateDirectory\Downloads`). |
| `%ProgramData%\Arkimentum\AppMonitor\device.credential` | service | The per-device cloud key, DPAPI-protected (LocalMachine) with the ACL replaced: `SYSTEM` and `BUILTIN\Administrators` only. Machine-bound - never put it in a reference image. |
| `%ProgramData%\Arkimentum\AppMonitor\cloud-config.json` | service | The last organization configuration fetched, with its `configVersion`. Read on every configuration resolve, so it keeps working offline. Used only while the configured server and organization, the device credential and this file agree. |
| `%ProgramData%\Arkimentum\AppMonitor\cloud-status.json` | service | `serverUrl`, `organizationName`, `deviceId`, `enrolledUtc`, `lastConfigVersion`, `lastConfigUtc`, `lastReportUtc`, `lastError`. Also printed by `--cloud-status`. |
| `%ProgramData%\Arkimentum\AppMonitor\AgentUpdates\<version>-<random>\` | service | The downloaded release package, the extracted payload, and `install.log` from the installer run. The two most recent versions are kept. |
| `%ProgramData%\Arkimentum\AppMonitor\update-pending.json` | service | Written before the self-updater hands over; read on the next start, and while the service runs, to report the outcome. |
| `%ProgramData%\Arkimentum\AppMonitor\update-failure.json` | service | The agent release that last failed to install here, how often and when; the schedule waits accordingly. Removed by a successful update. |
| `%ProgramData%\Arkimentum\AppMonitor\cloud-commands.json` | service | Ids of the cloud commands already received, so none runs twice. |
| `%ProgramData%\Arkimentum\AppMonitor\cloud-update-command.json` | service | An *Update agent* command that waits until the device can carry it out. |
| `%ProgramData%\Arkimentum\AppMonitor\SetAside\` | service, installer | What was in the data folder but had, or could have, been written by another account (see below). Administrators only. |
| `%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Arkimentum.AppMonitor.Tray_yyyyMMdd.log` | tray agent | One log per user. |
| `%LOCALAPPDATA%\Arkimentum\AppMonitor\Logs\Installers\` | winget / installers (tray) | Installer logs of the user-context winget runs; same names and retention as the service's. |
| `%LOCALAPPDATA%\Arkimentum\AppMonitor\Icons\<AppId>.png` | tray agent | Application icons found on this device, used as the toasts' app logo. Safe to delete; rebuilt as needed. |
| `HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor` | Group Policy / Intune | Policy configuration (wins). |
| `HKLM\SOFTWARE\Arkimentum\AppMonitor` | installer / admin | Local preference configuration. |
| `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\ArkimentumAppMonitorTray` | installer | Logon fallback that starts the tray agent. |
| Application event log, source `Arkimentum AppMonitor` | service | Service lifecycle and severe errors. |

Log line format: `2026-09-14 15:59:01.123 +02:00 [INF] Category: message`.

### Permissions of the data folder

`%ProgramData%\Arkimentum\AppMonitor` and the `Arkimentum` folder above it do not inherit from `%ProgramData%`:
`SYSTEM` and `Administrators` have full control, `Users` may read. `Core\Security\DataFolderProtection.cs`
sees to it, called by the installer (`Arkimentum.AppMonitor.Service.exe --protect-data`) and by the service at every start,
before it reads anything there. A failure is logged as a warning and never keeps the service from starting.

- What was there before is kept when it has a trusted owner (`SYSTEM`, `Administrators`, `TrustedInstaller`) and nobody else
  may write to it. Anything else is not used: it is moved to `SetAside\` and the log names it. The organization
  configuration is then downloaded again and the device enrolls again with its enrollment key; a `state.json` that was
  moved takes deferrals and deadlines with it and can be put back by an administrator (stop the service first, and copy the
  file rather than move it, so that it gets the folder's permissions).
- With the Windows policy *System objects: Default owner for objects created by members of the Administrators group* set to
  *Object creator*, files made by an administrator in person belong to that account and are treated like any other
  account's.
- Links (junctions, symbolic links, extra hard links) are removed; their targets are not touched.
- `AgentUpdates\` is corrected in place and nothing in it is moved, because the installer runs from there.
- `device.credential` keeps its content when its owner is trusted, and gets its own list: `SYSTEM` and `Administrators`.
- A `StateDirectory` configured elsewhere keeps the permissions its administrator gave it; the service warns when others
  can write to it. Nothing is changed in `--user-config` mode or when the service does not run as `SYSTEM`.

## Identifiers

| Name | Value |
| --- | --- |
| Service name | `ArkimentumAppMonitor` |
| Service display name | `Arkimentum AppMonitor Agent` |
| Pipe | `Arkimentum.AppMonitor.Agent` |
| Event log source | `Arkimentum AppMonitor` (Application log) |
| Tray single-instance mutex | `Local\Arkimentum.AppMonitor.Tray` |
| Toast AppUserModelID | `Arkimentum.AppMonitor.Tray` |
