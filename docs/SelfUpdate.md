# Agent self-update

The service can update **itself**: it reads a release manifest, compares the published version with the one it is
running, downloads and verifies the release package and hands over to that release's own
`Install-ArkimentumAppMonitor.ps1`, which stops the service, replaces the binaries and starts it again. Nothing else
in the fleet has to be scripted.

Self-update is on by default and reads the official releases through `https://github.com/woodyard/AppMonitor/releases/latest/download/manifest.json` (GitHub's download link for the latest release's manifest; before 1.1.46 the releases API, whose 60 unauthenticated requests an hour per IP shared networks such as Cloudflare WARP can use up - a configured API URL now falls back to the download link when the API refuses); set `AgentAutoUpdate=0` to turn it off, or point `AgentUpdateFeedUrl` at your own manifest, or at the keyword `cloud` to use the cloud API's mirror.


## Configuration

Registry values under `HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor` (or the preference key) - see
[`Registry.md`](Registry.md):

| Value | Meaning |
| --- | --- |
| `AgentAutoUpdate` | `1` (default) lets the service update itself on a timer. `0` = only on request. |
| `AgentUpdateFeedUrl` | Where the manifest comes from (see below). Default: `https://github.com/woodyard/AppMonitor/releases/latest/download/manifest.json`. The keyword `cloud` asks the cloud API's mirror instead. An empty value means the default. |
| `AgentUpdateChannel` | `stable` (default) or `preview`. A manifest from another channel is ignored. |
| `AgentUpdateCheckIntervalHours` | How often the check runs (default 12, clamped to 1-720). |
| `AgentTargetVersion` | Pins this device: a manifest **newer** than this version is skipped. Empty = always the latest. |

## Feed URL forms

| Form | Example | What happens |
| --- | --- | --- |
| A `manifest.json` URL | `https://downloads.example.com/appmonitor/manifest.json` | The URL is fetched and parsed as a release manifest. |
| A GitHub releases API URL | `https://api.github.com/repos/<owner>/<repo>/releases/latest`<br>`https://api.github.com/repos/<owner>/<repo>/releases/tags/v1.2.0` | The release is fetched with `Accept: application/vnd.github+json`, its `manifest.json` asset is downloaded, and the manifest's `packageUrl` (the zip asset's `browser_download_url`) is used. |
| The keyword `cloud` | `cloud` | `GET /api/v1/device/release?channel=<channel>` on the cloud API returns the same manifest shape. The device must be enrolled, and `CloudServerUrl` must be `https`. The mirror holds the *manifest* only, one per channel, stored by an Arkimentum administrator (`PUT /api/v1/admin/organizations/{id}/release`); the package comes from its `packageUrl`, which the device must be able to reach. While nothing is stored there, no update is found. (Up to 1.1.60 the keyword found no feed at all.) |
| Anything else | `https://github.com/<owner>/<repo>/releases/latest` (the HTML page), any `http://` address | Logged as unsupported; nothing happens. |

The feed must be `https`: the manifest names the package and its hash, and the package runs as SYSTEM. A redirect from
`https` to `http` is not followed.

Only **public** repositories are supported: no token is ever sent. For a private repository, put the package
and its manifest at an `https` URL of your own that needs no sign-in and point `AgentUpdateFeedUrl` at the manifest (or
store the manifest in the cloud API and use `cloud`). Token support
is a possible follow-up.

## The manifest

`manifest.json` is the JSON form of `ReleaseManifest` (`Core/Cloud/CloudContracts.cs`), published next to the release
zip. `.github/workflows/release.yml` writes it on every `v*` tag:

```json
{
  "version": "1.2.0",
  "channel": "stable",
  "packageUrl": "https://github.com/<owner>/<repo>/releases/download/v1.2.0/Arkimentum.AppMonitor-1.2.0.zip",
  "sha256": "9f2c…",
  "sizeBytes": 177187637,
  "publishedUtc": "2026-01-02T03:04:05Z",
  "minimumSupportedVersion": "1.0.0",
  "releaseNotesUrl": "https://github.com/<owner>/<repo>/releases/tag/v1.2.0"
}
```

- `version`, `packageUrl` and `sha256` are required; a manifest without them is rejected.
- `packageUrl` must be `https`; a manifest with any other address is refused (`NoManifest`), also one from the cloud API.
- `sha256` is the lower-case hex SHA-256 of the zip. A mismatch is an error: the download is deleted and the update
  is abandoned.
- `channel` must match `AgentUpdateChannel` (an empty value means `stable` on both sides).
- `minimumSupportedVersion` is advisory: an agent below it logs a warning and updates.
- Versions are compared with the same lenient comparer the application updates use, so `1.0.10` > `1.0.9`.

## The update flow

1. **Check** - every `AgentUpdateCheckIntervalHours` (and on the `UpdateAgent` cloud command or the CLI switches), the
   manifest is resolved and the decision is logged: `UpToDate`, `ChannelMismatch`, `PinnedByTargetVersion`,
   `NoManifest` or `UpdateAvailable`.
2. **Guard** - an update is postponed while an application install has begun (checked again right before the installer
   is started), or while the installer of an earlier agent update still runs. An application update that is only
   waiting - for its install turn, or for another installation (Intune, Windows Update) to release Windows Installer -
   does not count: it cannot begin while the agent is replaced, stays queued and is installed by the new release. A
   scheduled check that was postponed by an install is tried again after 5 minutes instead of at the next interval. The
   schedule also leaves a release alone that has just failed on this device (see *When an update fails*).
3. **Download** - to a new folder `<StateDirectory>\AgentUpdates\<version>-<random>\`
   (`%ProgramData%\Arkimentum\AppMonitor\AgentUpdates`) that only `SYSTEM` and administrators can open; a folder that is
   already there is never used. Then the SHA-256 of the file on disk is verified and the zip extracted into the same
   folder, both through one open handle that keeps the file from being changed in between. An attempt that ends without
   starting the installer deletes its folder again. The package must contain
   `Install-ArkimentumAppMonitor.ps1` and `Service\Arkimentum.AppMonitor.Service.exe`, or the update is abandoned.
4. **Hand over** - `update-pending.json` (from/to version, start time, and the installer's process once it runs) is written in the state directory and the
   installer is started **detached** and not waited for:

   ```text
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<dir>\Install-ArkimentumAppMonitor.ps1"
                  -SourceRoot "<dir>" -NoSampleApps -SkipPrerequisites        > <dir>\install.log 2>&1
   ```

   (Agents up to 1.1.58 also pass `-Force`; since 1.1.59 that only concerns the sample applications.) The installer keeps
   the preferences that exist on the device, `ScanIntervalMinutes`, `NotificationIntervalMinutes`, `LogLevel` and
   `LaunchTrayAgent` included, and reconfigures the existing service in place; it never deletes it.

   The script first copies the new binaries next to the installed ones (`Tray.new`, `Admin.new`, `Service.new` in
   `%ProgramFiles%\Arkimentum\AppMonitor`) while the agent is still running, so a full disk or an interrupted copy
   changes nothing. Then it stops the service and the tray/admin processes, puts the new folders in place by renaming
   (Tray, Admin, then Service; the replaced ones become `*.old` and are deleted once the service runs) and starts the
   service again; the tray agent's Run value and the Start Menu shortcut are handled by that same script. A folder with
   files still in use (a tray agent that has not exited yet, or one started again by a click on one of its notifications)
   is retried up to four times, stopping the holding processes again in between. A folder that cannot be renamed at all,
   or a disk without room for a second copy (about 400 MB, plus 200 MB to spare), gets the files copied into the
   installed folder instead, as up to 1.1.60. Should the script fail anyway after it stopped the service, it starts the
   service again with whatever binaries are in place - putting back a folder whose replacement stopped halfway, and
   registering the service first, should it be missing - before it exits
   with the error, so a device is never left without its agent until the next reboot.
5. **Confirm** - on its next start the service reads `update-pending.json`: a changed version is logged as
   *Agent updated* and reported to the cloud as an `AgentUpdated` event; an unchanged version once the installer has
   ended is a failed update. The service also looks for that while it runs, because an installer can give up before it
   stops the service. An installer that hangs counts as failed after 24 hours. Without a known installer process (a file
   written by an agent up to 1.1.60) the update counts as failed after 30 minutes, and a start time in the future (more than
   5 minutes: the clock was wrong) counts as over. The two most recent package folders are kept.

### When an update fails

Every failed attempt is counted and reported once, as an `AgentUpdated` event: *Agent update to 1.1.61 failed (2 times):
the installer did not finish; see …\install.log; still running 1.1.60. The schedule tries it again after …*. A package
that does not match its SHA-256, is not a complete release, or whose installer cannot be started counts as well; a feed
that cannot be read or a download that breaks off does not, it is simply tried again after 30 minutes.

The schedule then waits 1 hour after the first failure, 4 hours after the second, 12 after the third and 24 after every
further one (log: `BackedOff`). The count is in `update-failure.json` in the state directory, because every attempt
restarts the service. The wait concerns only that release on that version of the agent: a newer release is tried at once,
and so is the repair below. **Update now** in the tray, the console's **Update agent** and `--update-now` do not wait
either. A successful update removes the file; deleting it by hand ends the wait.

### Cut off in the middle

| Power is lost while | The next start runs |
| --- | --- |
| the new binaries are being copied | the installed release, untouched. The attempt counts as failed; the next one deletes `*.new` first. |
| Tray or Admin is being replaced | the installed service. A missing `Tray` or `Admin` folder is put back by the next attempt. |
| Service is being replaced, between its two renames | no service: `Service` is missing and `Service.old` and `Service.new` are both complete. This takes milliseconds, but nothing on the device repairs it: run the installer again (Intune does, its detection script finds no service executable), or rename `Service.old` to `Service`. |
| after that | the new release. `*.old` is deleted by the next installation. |

### Repair: a tray agent left on another release

The check also compares the installed tray agent (`<InstallDir>\Tray\Arkimentum.AppMonitor.Tray.dll`) with the
service. When the feed offers exactly the release the service runs but the tray's files are another version, the
verdict `UpToDate` becomes `UpdateAvailable` ("The tray agent's files are 1.1.49 but the service runs 1.1.51; 1.1.51
is installed again to repair them") and the same release goes through steps 2-5. The repair is confirmed at the next
start once the tray's files match (*Agent files repaired*, also an `AgentUpdated` event). This catches an update whose
installer replaced the service but not the tray, which otherwise left the device on mixed versions for good: the
service considered itself current. A device pinned below the running version (`AgentTargetVersion`) is never
"repaired" with the older release.

In `--user-config` testing mode everything up to step 4 runs, but the installer is never started: the log says exactly
what would have been executed.

### Agent updates and application scans never overlap

- An agent update check (scheduled, cloud command, tray or admin console) waits for a running application scan to
  finish, and no scan starts while the check runs. The scheduled check is simply not started during a scan; it runs at
  the next cloud sync tick (15 s).
- Once a newer release is being downloaded, and until the installer has replaced the service (at most 30 minutes after
  it was started, or until the installer has given up), no scan runs and no application install, close prompt or forced close starts. Scheduled installs
  stay scheduled and run in the restarted service, and so does one that was already queued for its turn or waiting for
  Windows Installer when the download began (*not installing now, the agent update to ... is being downloaded; it stays
  queued*).
- At service start the first scan, and every application install, close prompt and notification, waits for the first
  agent update check (it runs about 10 seconds after the start, right after the configuration poll; at most 10
  minutes). Installs matter as much as scans here: updates found before the device was switched off are still queued
  in the state file. A device that is behind therefore updates the agent first and looks for and installs application
  updates with the new one. Due or requested scans are postponed, never dropped, and the log says why
  (`Scan (scheduled) postponed: ...`).
- A first check that cannot read the feed (right after boot the network is often not up yet) does not end that wait;
  it is tried again every minute until it succeeds or the 10 minutes are over. Any later check that cannot read the
  feed or download the release is tried again after 30 minutes rather than at the next `AgentUpdateCheckIntervalHours`.

## Command line

```powershell
& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --check-update
# 0 = up to date / nothing to do, 2 = an update is available, 1 = the feed could not be read

& "$env:ProgramFiles\Arkimentum\AppMonitor\Service\Arkimentum.AppMonitor.Service.exe" --update-now
# 0 = installer started (or nothing to do), 1 = download, verification or start failed
```

An administrator can also queue the `UpdateAgent` command for a device in the cloud console; its optional argument is
a target version, applied like `AgentTargetVersion` for that one run. While an application install or another agent
update stands in its way, the command waits on the device (`cloud-update-command.json`, also across a restart), is tried
every 5 minutes, and stays *pending* in the console. After 24 hours it is given up. When it ends without an update the
device reports why, as an `AgentUpdated` event. The latest command replaces one that still waits.

## From the client

The user does not have to wait for the 12-hour check. The tray agent's Details tab and its About dialog show the
agent version with what the last check concluded ("1.1.3 · up to date (checked 16:22)") and offer **Check for
updates**; when a newer release is known they also offer **Update now**. The tray icon's menu has *Check for
AppMonitor update* (*Update AppMonitor to 1.1.4* once a newer release is known): one click checks and, when there is a
newer release, installs it, and the service's answer ("Up to date: 1.1.4", "Updating to 1.1.5 - the agent will
restart", or why not now) appears as a toast, because the window is usually closed when the menu is used. The admin
console's Overview page has an **Update agent** button next to *Install or repair prerequisites*.

All of them send one `updateAgent` IPC message (`CheckOnly` = true for a check) to the service, which does exactly
what the scheduled check does - as SYSTEM, without a UAC prompt, ending in the shipped installer that stops the
service, replaces the binaries and starts it again. Clients never touch a file.

The service refuses the request, with the reason in its acknowledgement, when:

| Refused because | The client is told |
| --- | --- |
| `AgentAutoUpdate` is `0` | *Agent updates are disabled by policy* - Intune, an RMM or a GPO owns the binaries, and a user must not overrule that. |
| An application update is installing (not merely waiting) | *TeamViewer is being installed; try the agent update again when it has finished.* |
| An agent update is already running | *An agent update is already running.* |
| The process has no self-updater (the CLI entry points) | *Agent updates are not available in this mode.* |

Otherwise the answer is the outcome of the check: *Up to date: 1.1.3*, *Update 1.1.4 available*, *Updating to 1.1.4 -
the agent will restart*, or *Check failed: …*. The result is broadcast to every tray agent, so a check started in one
session updates the version row in all of them, and `StateMessage.AgentUpdate` keeps `InProgress` up while the agent
replaces itself.

## Publishing a release

`.github/workflows/release.yml` runs on a `v*` tag (or `workflow_dispatch` with a version):
`deploy/Build-Release.ps1 -Version <tag without v>` builds and tests, the zip's SHA-256 is computed, `manifest.json`
is written, and both files are attached to the GitHub release. The actions it uses are pinned to commits (the version is
in the comment behind each), and runs for the same version wait for each other, whether started by the tag or by hand. A tag containing `-preview` publishes on the `preview`
channel and marks the release as a pre-release.

## Where to look when it does not work

| What | Where |
| --- | --- |
| Decisions and download/verification | Service log, lines starting with `Agent update` |
| Installer output | `<StateDirectory>\AgentUpdates\<version>-<random>\install.log` (elevated) |
| An update that is still in flight | `<StateDirectory>\update-pending.json` |
| The release that failed last, how often and when | `<StateDirectory>\update-failure.json` |
| An *Update agent* command that waits | `<StateDirectory>\cloud-update-command.json` |
| Downloaded packages (last two kept) | `<StateDirectory>\AgentUpdates\` |
