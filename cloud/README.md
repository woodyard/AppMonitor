# Arkimentum AppMonitor - cloud backend

The multi-tenant SaaS side of AppMonitor: Windows agents enrol, poll their organization's configuration and report
what is installed; Arkimentum staff and the customers' own IT administrators manage it through the admin console.

Everything here is deployable code and infrastructure-as-code. Nothing in this folder has been deployed - the
machine it was written on has no Azure credentials.

```
cloud/
  api/Arkimentum.AppMonitor.Api          Azure Functions (.NET 10 isolated worker)
  api/Arkimentum.AppMonitor.Api.Tests    xunit: contract, validation, handler and auth tests
  web/Arkimentum.AppMonitor.Web          the browser admin console (Blazor WebAssembly, static site)
  infra/main.bicep                       resource-group scoped infrastructure
  deploy/Deploy-Cloud.ps1                one-shot, idempotent deployment
  deploy/DeployedValues.ps1              its functions that read what is deployed and keep it (tested without Azure)
  deploy/New-Organization.ps1            create a customer organization
  deploy/Rotate-EnrollmentKey.ps1        rotate an organization's enrollment key
  docs/openapi.yaml                      the wire contract as OpenAPI 3.0.3
```

---

## 1. Architecture

```mermaid
flowchart LR
    subgraph Fleet["Customer fleet"]
        SVC["Arkimentum.AppMonitor.Service<br/>(LocalSystem)"]
    end
    subgraph Operator["Administrators"]
        BROWSER["Browser<br/>web admin console"]
        WPF["WPF admin console<br/>(organization mode)"]
        OPS["Arkimentum staff<br/>az CLI + scripts"]
    end
    subgraph Azure["Azure - appmon-{env}-..."]
        SWA["Static Web App<br/>appmon-{env}-web-{suffix}<br/>Blazor WebAssembly, Free SKU"]
        FUNC["Function App<br/>Flex Consumption, .NET 10 isolated"]
        SQL[("Azure SQL<br/>Basic, 5 DTU")]
        BLOB[("Blob Storage<br/>raw report archive")]
        AI["Application Insights<br/>+ Log Analytics"]
    end
    ENTRA["Entra ID<br/>multi-tenant app registration"]

    SVC -- "Authorization: Device {id}:{key}" --> FUNC
    BROWSER -- "GET the site (static files)" --> SWA
    BROWSER -- "Bearer, cross-origin (CORS)" --> FUNC
    WPF -- "Bearer (AppMonitor.Access scope + AppMonitor.Admin role)" --> FUNC
    OPS -- "Bearer (AppMonitor.GlobalAdmin)" --> FUNC
    BROWSER -. "MSAL sign-in" .-> ENTRA
    WPF -. "sign in" .-> ENTRA
    FUNC -. "validate JWT (OIDC metadata)" .-> ENTRA
    FUNC -- "managed identity" --> SQL
    FUNC -- "managed identity" --> BLOB
    FUNC --> AI
```

The **web admin console** is the primary console: a Blazor WebAssembly site served as static files from an
Azure Static Web App (Free SKU), with no server side of its own. It signs in with MSAL in the browser and calls
the Function App **cross-origin** with the same bearer token the WPF console uses - so the API's CORS list has
to contain exactly that origin, and nothing else has to change on the API. Its only deployment-time
configuration is `wwwroot/appsettings.json` (`{ "ApiBaseUrl": "<function app url>" }`); client id, authority,
scope and its own public URL come from `GET /api/v1/public/auth-config` at start-up. See
[§8 Web admin console](#8-web-admin-console).

The WPF console (`src/Arkimentum.AppMonitor.Admin`) keeps its organization mode; its local "This machine" pages
are deprecated in favour of the browser console for everything that belongs to an organization (see
[`docs/AdminConsole.md`](../docs/AdminConsole.md)).

The agent itself is unchanged: it still reads its configuration from the registry. The cloud simply supplies a
**third configuration layer** - the organization configuration - and a place to report to. Three registry values
switch it on:

| Value | Example | Meaning |
| --- | --- | --- |
| `CloudServerUrl` | `https://appmon-prod-func-ab12cd.azurewebsites.net` | base URL of the API |
| `CloudOrganizationId` | `7b6b2b1e-1f0e-4a1a-8b1e-0f0e1a2b3c4d` | the organization GUID |
| `CloudEnrollmentKey` | `ek_live_kQ7fZ2x1Tn8sV4bR6mJpL9wC3yA0dE5uH7gK2iN1oQs` | the enrollment secret, used once per device |

### Target framework

**`net10.0`.** `Microsoft.Azure.Functions.Worker` 2.52.0 ships a `lib/net10.0` asset, and
`Microsoft.Azure.Functions.Worker.Sdk` 2.1.0 recognises `.NETCoreApp v10.0` as the `net10-isolated` tooling
target, so the Functions v4 host supports it. The Bicep template asks the Flex Consumption plan for
`runtime: { name: 'dotnet-isolated', version: '10.0' }`.

The API project does **not** reference `Arkimentum.AppMonitor.Core`: Core targets `net10.0-windows`, which a
portable `net10.0` assembly cannot reference, and the Function App runs on Linux. The contracts, the settings
schema, the settings validation and the version comparer are therefore *ported* into
`api/Arkimentum.AppMonitor.Api/Contracts/` and `.../Services/VersionComparer.cs`. The test project - which is
`net10.0-windows` - references **both** and asserts they agree; see
[§6 Tests](#6-tests). That is the mechanism that keeps the duplication honest, and it already earned its
keep once: it caught a `SettingsSchema` edit in Core (the `AgentTargetVersion` title) that landed while this
backend was being written.

---

## 2. Security model

### What is stored, and how

| Secret | At rest | Returned |
| --- | --- | --- |
| Organization enrollment key | SHA-256 only (`Organizations.EnrollmentKeyHash`) | once, at creation and at rotation; newly issued keys are prefixed `ek_live_` |
| Per-device key | SHA-256 only (`Devices.DeviceKeyHash`) | once, in the enrollment response |
| SQL credentials | none exist - Entra-only authentication, managed identity | - |
| Storage keys | none exist - `allowSharedKeyAccess: false` | - |

Both keys are 256 random bits from `RandomNumberGenerator`, rendered as base64url (43 characters). Verification
is `CryptographicOperations.FixedTimeEquals` on the SHA-256, so response timing reveals nothing about the key.
There is no Key Vault in the template because there is no secret that needs one.

Enrollment keys additionally carry the literal prefix **`ek_live_`** (so 51 characters in total, e.g.
`ek_live_kQ7fZ2x1Tn8sV4bR6mJpL9wC3yA0dE5uH7gK2iN1oQs`). The prefix has no meaning to the API - `Secrets.Hash`
hashes the string exactly as presented, prefix included - but it makes the value recognisable to secret scanners
and to whoever finds it in a GPO, a ticket or a deployment script. Keys issued before the prefix existed keep
working unchanged; rotating an organization hands out a prefixed one. Device keys are not prefixed: they never
leave the machine that owns them.

### Device authentication

`Authorization: Device {deviceId}:{deviceKey}`. The device row is looked up by id, the key is compared in fixed
time, and the request is rejected if the device is soft-deleted or its organization is inactive. Every subsequent
query is scoped by the `OrganizationId` that came out of that lookup - never by anything in the request body.

Enrollment matches on `(OrganizationId, MachineGuid)`, so a re-imaged machine re-attaches to its own record
instead of becoming a duplicate (after a deletion: the same device id, but an empty history, see §12). Every enrollment issues a **new** device key and invalidates the old one, which
is also how key rotation works: re-enrol. The match rests on the enrollment key and the `MachineGuid` alone, so
whoever knows both can re-attach as that device; the audit log records every `device.reenrolled` and says whether
the device was still active when its key was replaced.

`POST /device/enroll` is rate-limited in memory: per source address before the body is read (default 100 per
10 minutes, enough for a site whose devices share one public address; malformed and oversized requests count too), and per organization once the enrollment key
has been verified (default 200 per 10 minutes), so failed attempts do not use up an organization's budget. The source
address is the last public one in `X-Forwarded-For` - the one the platform appends - not what a client may have put
in front of it. To see what the platform delivers, read the `from ...` part of the `device.enrolled` audit entries: it
should be the sites' public addresses. The limiter is per worker instance - it is a brute-force brake, not a
quota. Guessing a key is a 2^256 problem; the limiter exists so that a leaked *organization id* cannot be used to
hammer the endpoint cheaply.

Request bodies are read up to a limit and refused with `413 payload_too_large` beyond it, counted while reading:
8 KB for an enrollment, 16 MB for a report (a usual one is ~30 KB), 4 MB for an admin request. The constants are in
`Functions/HttpHelpers.cs`.

### Administrator authentication

The API is a **multi-tenant** Entra ID app registration exposing one delegated scope, `AppMonitor.Access`, and two
app roles:

| App role | Who | What |
| --- | --- | --- |
| `AppMonitor.Admin` | the customer's IT staff | manage the one organization mapped to the caller's `tid` |
| `AppMonitor.GlobalAdmin` | Arkimentum staff | manage every organization |

Tokens are validated with `Microsoft.IdentityModel` against the v2.0 OIDC metadata: signature, lifetime, audience
pinned to the API application id, and a custom issuer validator that requires the issuer to be
`https://login.microsoftonline.com/{tid}/v2.0` for the token's **own** `tid` claim - a multi-tenant API cannot
pin a single issuer, and accepting any issuer would be the classic multi-tenant hole. The `scp` claim must
contain `AppMonitor.Access`.

`AppMonitor.GlobalAdmin` is honoured **only** when `tid` equals the configured `OperatorTenantId`. A customer
administrator who assigns themselves a role called `AppMonitor.GlobalAdmin` in their own tenant gains nothing;
there is a test for exactly that (`GlobalAdminRole_FromAnotherTenant_IsIgnored`).

### Tenant isolation

Every table carries an `OrganizationId`, and every admin request funnels through one method,
`AdminService.ResolveAsync`, which is the only place that decides what a caller may reach. It returns **403, not
404**, for an organization that does not exist, so an id cannot be confirmed by probing. `AdminServiceTests`
covers the cross-tenant cases directly.

### Threat notes

| Threat | Mitigation | Residual risk |
| --- | --- | --- |
| **Enrollment key leaks** (a script, a ticket, an escaped image) | The key allows enrolling into this one organization. It cannot read inventory and cannot reach the admin API. Every re-enrollment of a known device is in the audit log, active devices marked. Rotate with `Rotate-EnrollmentKey.ps1`; enrolled devices are unaffected. | The key sits in `HKLM` on every device, readable by local users. Until it is rotated, a holder can register a device, or re-attach as an existing one whose `MachineGuid` they know (the real device then re-enrolls), and read the organization's configuration (application list, deadlines, URLs). Treat the organization configuration as "confidential to the customer", not as a secret. |
| **Device key leaks** (a stolen disk) | The key is DPAPI-protected per machine by the agent. It is scoped to one device: it reads configuration and posts reports for that device only. Deleting the device in the console ends the key at once. | Whoever has the key can post false inventory for that one device. A deleted device enrolls again by itself while its enrollment key is valid: rotate that key too to keep the machine out. |
| **Cross-tenant access** | `tid` -> `Organizations.EntraTenantId`, checked on every call; `GlobalAdmin` gated on the operator tenant. | A customer administrator who is deliberately given the role by Arkimentum. |
| **Config poisoning** | The configuration drives installs that run as SYSTEM, so writes require the `AppMonitor.Admin` role and are validated against `SettingsSchema` before being stored. Every write is versioned and kept in `OrganizationConfigHistory` with who/when/comment. | A compromised customer administrator account. Enable Conditional Access / PIM on the role assignment. |
| **Report flooding** | Reports are capped (16 MB, 5000 apps, 2000 updates, 1000 events, 200 acknowledgements) and per-device events are pruned to the newest 500. | A device can still post often; the Flex Consumption plan absorbs it and Application Insights shows it. |
| **SQL injection** | EF Core parameterises everything; there is no raw SQL in the API. | - |
| **Secret sprawl** | No connection strings, no storage keys, no client secrets anywhere - managed identity throughout. | The `sqlAdminObjectId` principal owns the database; make it a PIM-eligible group. |

### Transport and network

HTTPS only, minimum TLS 1.2, FTPS disabled. Azure SQL is reached through the "allow Azure services" firewall
rule because a Consumption-plan Function App has no stable outbound address; move to VNet integration plus a
private endpoint when a customer requires it.

**CORS.** The API's allowed-origin list is not empty any more, because the web admin console is a browser
application on a different origin. Bicep builds the list from exactly two things:

| Source | Value |
| --- | --- |
| The Static Web App in this deployment | `https://{staticWebApp.defaultHostname}` - computed, never typed in |
| `additionalCorsOrigins` (`-AdditionalWebOrigins`) | whatever you add, e.g. `https://localhost:7200` for local development, or a custom domain. Without the parameter the script passes on every origin the Function App has, also one added in the portal, and prints them |

The template adds no wildcard, and `supportCredentials` stays **false** on purpose: the console authenticates with an
`Authorization: Bearer` header that it attaches itself, never with cookies, so no credentialed cross-origin
request is needed. Keeping it false also keeps `Access-Control-Allow-Origin: *` semantics off the table and
means a hostile page cannot ride on an ambient session - there is none. The token lives in MSAL's browser
storage and is only sent by code that the console itself runs.

Setting `deployWebAdmin: false` deploys no Static Web App, leaves the origin list empty (or with just your
extras) and leaves `PublicWebAdminUrl` empty, so `/public/auth-config` omits `webAdminUrl` - the pre-web
behaviour, unchanged.

---

## 3. Data model

EF Core with the SQL Server provider; the migration is in `api/Arkimentum.AppMonitor.Api/Data/Migrations`.

| Table | Key | Notes |
| --- | --- | --- |
| `Organizations` | `Id` | `EntraTenantId` unique (filtered on `IS NOT NULL`), `EnrollmentKeyHash` |
| `OrganizationConfigs` | `OrganizationId` | current `ConfigVersion` + `SettingsJson` |
| `OrganizationConfigHistory` | `Id` | one row per save: version, json, who, when, comment |
| `Devices` | `Id` | a deleted device keeps its row, blanked (§12); unique `(OrganizationId, MachineGuid)`; indexes on `(OrganizationId, IsDeleted, DeviceName)` and `(OrganizationId, LastSeenUtc)` |
| `DeviceApps` | `Id` | latest snapshot, replaced per report; indexes on `DeviceId`, `(OrganizationId, WingetId)`, `(OrganizationId, DisplayName)` |
| `DeviceUpdates` | `Id` | latest snapshot, replaced per report |
| `DeviceEvents` | `Id` | appended per report, pruned to the newest 500 per device (`MaxEventsPerDevice`); indexes on `(OrganizationId, OccurredUtc)` and `(DeviceId, OccurredUtc)` |
| `DeviceCommands` | `Id` | `DeliveredUtc` + `AcknowledgedUtc`; index on `(DeviceId, AcknowledgedUtc)` |
| `ReleaseManifests` | `Channel` | the agent-release mirror |
| `AuditLog` | `Id` | every mutating admin call; index on `(OrganizationId, Utc)` |

`ConfigVersion` is `{n}-{shorthash}`: a monotonically increasing counter so a human can see which is newer, and
the first four bytes of the SHA-256 of the stored JSON so an identical document keeps an identical tail.

---

## 4. Endpoints

Full detail, including every schema, in [`docs/openapi.yaml`](docs/openapi.yaml). Errors are always
`ApiError { code, message, traceId }`.

### Device (`Authorization: Device {deviceId}:{deviceKey}`)

| Method | Path | Notes |
| --- | --- | --- |
| POST | `/api/v1/device/enroll` | anonymous; rate-limited; returns the device key once |
| GET | `/api/v1/device/config` | ETag = `ConfigVersion`; honours `If-None-Match` |
| POST | `/api/v1/device/report` | replaces the snapshot, appends events, archives the raw body to Blob |
| GET | `/api/v1/device/release?channel=` | 404 when nothing is published |

**Commands and the 304.** Commands ride on the configuration response, so a plain "ETag matches -> 304" would
hide a queued command until somebody happened to change the configuration. The rule is therefore: **304 only when
the ETag matches *and* the device has no unacknowledged commands.** Otherwise a full 200 is returned with the same
`ConfigVersion` and the commands included. A command is stamped `DeliveredUtc` the first time it goes out, and
`AcknowledgedUtc` when the device lists it in `DeviceReport.acknowledgedCommands`; until then it is re-delivered
on every 200, at most 20 at a time.

### Public

| Method | Path | Notes |
| --- | --- | --- |
| GET | `/api/v1/public/auth-config` | client id, authority, scope, and `webAdminUrl` (from the `PublicWebAdminUrl` app setting) - a console only needs the server URL to bootstrap |
| GET | `/api/v1/public/health` | liveness, used by the deploy script |

### Admin (`Authorization: Bearer <Entra ID token>`)

| Method | Path |
| --- | --- |
| GET | `/api/v1/admin/me` |
| GET, POST | `/api/v1/admin/organizations` |
| GET | `/api/v1/admin/organizations/{id}/devices?search=&page=&pageSize=` |
| GET, DELETE | `/api/v1/admin/organizations/{id}/devices/{deviceId}` |
| POST | `/api/v1/admin/organizations/{id}/devices/{deviceId}/commands` |
| GET | `/api/v1/admin/organizations/{id}/inventory?search=&onlyUnmonitored=` |
| GET, PUT | `/api/v1/admin/organizations/{id}/config` |
| GET | `/api/v1/admin/organizations/{id}/config/history` |
| GET | `/api/v1/admin/organizations/{id}/config/history/{historyId}` |
| GET | `/api/v1/admin/organizations/{id}/enrollment` |
| POST | `/api/v1/admin/organizations/{id}/enrollment/rotate` |
| GET, PUT | `/api/v1/admin/organizations/{id}/release?channel=` (PUT is global-admin only) |
| GET | `/api/v1/admin/organizations/{id}/events?since=&page=&pageSize=` |

---

## 5. Local development

Nothing here needs Azure. The API runs against SQLite and skips the Blob archive.

### Prerequisites

```powershell
# the user-local .NET 10 SDK (see BUILD-ENV.md)
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"; $env:PATH = "$env:DOTNET_ROOT;$env:PATH"

# Azure Functions Core Tools v4 - needed only for `func start`
npm install -g azure-functions-core-tools@4 --unsafe-perm true      # or winget install Microsoft.Azure.FunctionsCoreTools
func --version

# Azurite - needed only because the Functions host wants a storage account for its own bookkeeping
npm install -g azurite
azurite --silent --location .azurite
```

`api/Arkimentum.AppMonitor.Api/local.settings.json` is already set up for this: `SqlProvider=Sqlite` (the schema
is created from the model at start-up by `LocalDatabaseInitializer`), `BlobServiceUri` empty (no archive), and
`DevBypassAdminAuth=true` together with `AZURE_FUNCTIONS_ENVIRONMENT=Development`, which registers
`DevelopmentAdminTokenValidator` instead of the real one. It accepts

```
Authorization: Bearer dev:{tenantId}:{upn}:{role,role}
```

so the admin API can be exercised without an Entra tenant. **Both** settings are required, and neither exists in
Azure, so the bypass cannot be switched on by accident in a deployed environment.

### Run it

```powershell
cd cloud\api\Arkimentum.AppMonitor.Api
func start
# Functions:
#   DeviceEnroll: [POST] http://localhost:7071/api/v1/device/enroll
#   ...
```

### Walk through the whole flow

```powershell
$base = 'http://localhost:7071'
$operatorTenant = '11111111-1111-1111-1111-111111111111'   # matches OperatorTenantId in local.settings.json
$customerTenant = '22222222-2222-2222-2222-222222222222'
$globalAdmin = @{ Authorization = "Bearer dev:${operatorTenant}:ops@arkimentum.dk:AppMonitor.GlobalAdmin"; 'Content-Type' = 'application/json' }
$customerAdmin = @{ Authorization = "Bearer dev:${customerTenant}:it@contoso.com:AppMonitor.Admin"; 'Content-Type' = 'application/json' }

# 1. the console's bootstrap call
Invoke-RestMethod "$base/api/v1/public/auth-config"

# 2. create an organization (global admin only) - the enrollment key comes back once
$org = Invoke-RestMethod "$base/api/v1/admin/organizations" -Method Post -Headers $globalAdmin -Body (@{
    name = 'Contoso A/S'; entraTenantId = $customerTenant
} | ConvertTo-Json)
$orgId = $org.organization.organizationId
$enrollmentKey = $org.enrollment.enrollmentKey
"$orgId / $enrollmentKey"

# 3. publish a configuration (validated against SettingsSchema)
$settings = @{
    '$schema' = 'arkimentum-appmonitor-settings/1'
    global = @{ ScanIntervalMinutes = 240; NotificationsEnabled = $true; LogLevel = 'Information' }
    apps = @{ chrome = @{ Source = 'winget'; WingetId = 'Google.Chrome'; Mandatory = $true; DeadlineHours = 72; ProcessNames = @('chrome','chrome_proxy') } }
}
$saved = Invoke-RestMethod "$base/api/v1/admin/organizations/$orgId/config" -Method Put -Headers $customerAdmin `
    -Body (@{ settings = $settings; comment = 'Chrome, 72 h deadline' } | ConvertTo-Json -Depth 10)
$saved.configVersion        # e.g. 2-3f9a1c04

# 4. enrol a fake device
$enrolled = Invoke-RestMethod "$base/api/v1/device/enroll" -Method Post -ContentType 'application/json' -Body (@{
    organizationId = $orgId
    enrollmentKey  = $enrollmentKey
    deviceName     = 'CONTOSO-LT-0041'
    machineGuid    = '3f2504e0-4f89-11d3-9a0c-0305e82c3301'
    osVersion      = '10.0.26100.2314'
    agentVersion   = '1.0.0'
} | ConvertTo-Json)
$device = @{ Authorization = "Device $($enrolled.deviceId):$($enrolled.deviceKey)"; 'Content-Type' = 'application/json' }

# 5. poll the configuration, then poll again with the ETag -> 304
$config = Invoke-RestMethod "$base/api/v1/device/config" -Headers $device
$config.configVersion; $config.pollIntervalSeconds
(Invoke-WebRequest "$base/api/v1/device/config" -Headers ($device + @{ 'If-None-Match' = "`"$($config.configVersion)`"" }) -SkipHttpErrorCheck).StatusCode   # 304

# 6. queue a command, poll again -> 200 with the command even though the configuration is unchanged
$cmd = Invoke-RestMethod "$base/api/v1/admin/organizations/$orgId/devices/$($enrolled.deviceId)/commands" `
    -Method Post -Headers $customerAdmin -Body (@{ kind = 'scanNow' } | ConvertTo-Json)
(Invoke-RestMethod "$base/api/v1/device/config" -Headers ($device + @{ 'If-None-Match' = "`"$($config.configVersion)`"" })).commands

# 7. post a report that acknowledges it
Invoke-RestMethod "$base/api/v1/device/report" -Method Post -Headers $device -Body (@{
    reportedUtc          = (Get-Date).ToUniversalTime().ToString('o')
    agentVersion         = '1.0.0'
    osVersion            = '10.0.26100.2314'
    deviceName           = 'CONTOSO-LT-0041'
    lastLogonUser        = 'CONTOSO\hsk'
    lastScanUtc          = (Get-Date).ToUniversalTime().ToString('o')
    configVersionApplied = $config.configVersion
    prerequisites        = @{ wingetAvailable = $true; wingetMeetsMinimum = $true; wingetVersion = '1.9.25180' }
    installedApps        = @(
        @{ displayName = 'Google Chrome'; version = '131.0.6778.86'; publisher = 'Google LLC'; wingetId = 'Google.Chrome'; availableVersion = '132.0.6834.83'; context = 'system' },
        @{ displayName = '7-Zip 24.09 (x64)'; version = '24.09'; publisher = 'Igor Pavlov'; wingetId = '7zip.7zip'; context = 'system' }
    )
    updates              = @(@{ appId = 'chrome'; state = 'available'; installedVersion = '131.0.6778.86'; availableVersion = '132.0.6834.83'; mandatory = $true; firstDetectedUtc = (Get-Date).ToUniversalTime().ToString('o') })
    events               = @(@{ occurredUtc = (Get-Date).ToUniversalTime().ToString('o'); kind = 'updateDetected'; appId = 'chrome'; fromVersion = '131.0.6778.86'; toVersion = '132.0.6834.83' })
    acknowledgedCommands = @($cmd.commandId)
} | ConvertTo-Json -Depth 10)

# 8. see it in the admin API
Invoke-RestMethod "$base/api/v1/admin/organizations/$orgId/devices" -Headers $customerAdmin | Select-Object -ExpandProperty items
Invoke-RestMethod "$base/api/v1/admin/organizations/$orgId/inventory?onlyUnmonitored=true" -Headers $customerAdmin
Invoke-RestMethod "$base/api/v1/admin/me" -Headers $customerAdmin
```

The same with curl:

```bash
BASE=http://localhost:7071
ADMIN="Authorization: Bearer dev:22222222-2222-2222-2222-222222222222:it@contoso.com:AppMonitor.Admin"

curl -s $BASE/api/v1/public/auth-config
curl -s -X POST $BASE/api/v1/device/enroll -H 'Content-Type: application/json' \
  -d '{"organizationId":"<org>","enrollmentKey":"ek_live_<key>","deviceName":"PC-1","machineGuid":"abc"}'
curl -s -i $BASE/api/v1/device/config -H "Authorization: Device <deviceId>:<deviceKey>"
curl -s -i $BASE/api/v1/device/config -H "Authorization: Device <deviceId>:<deviceKey>" -H 'If-None-Match: "2-3f9a1c04"'
curl -s "$BASE/api/v1/admin/organizations/<org>/inventory" -H "$ADMIN"
```

### Tests

```powershell
dotnet test cloud\api\Arkimentum.AppMonitor.Api.Tests
```

---

## 6. Tests

376 tests in six groups. `ci.yml` runs them, and the web console's, on every push and pull request, `release.yml` before a
release is published, and `cloud-web.yml` before the console is deployed.

| Group | What it proves |
| --- | --- |
| `ContractRoundTripTests` | Every DTO serialised with the API's converters, read back with **Core's** converters, re-serialised and compared byte for byte - in both directions. Also route constants, enum names *and numeric values*, camelCase enum strings, and null omission. |
| `SettingsValidationTests` | 37 sample values run through both `SettingsDocument.Validate()` implementations; the problem lists must match message for message. Plus a realistic complete document, every schema default, and the schema-version guard. |
| `SettingsSchemaParityTests` | Name, kind, category, title, description, min, max, choices, default and the `Advanced` flag of all 75 setting definitions, against Core. |
| `DeviceServiceTests`, `AdminServiceTests`, `InventoryTests` | Handlers against a real relational store (in-memory SQLite, not the InMemory provider, so unique indexes, foreign keys and `ExecuteDelete`/`ExecuteUpdate` behave as they will against Azure SQL). |
| `AdminAuthTests`, `VersioningTests` | Authentication and authorisation through a fake token validator, claim mapping through the real one, the global-admin gate, device-header parsing, key generation, and the version comparer against Core's, in results and in code. |
| `DeployCloudTests` | The functions of `deploy/DeployedValues.ps1` in Windows PowerShell 5.1, with sample `az` answers and no way to reach Azure: what a second deployment keeps, what stops it, and that the script passes every parameter of `main.bicep`. The script itself is not run. |

---

## 7. Deploying

### One command

```powershell
cd cloud\deploy
.\Deploy-Cloud.ps1 `
    -SubscriptionId    00000000-0000-0000-0000-000000000000 `
    -ResourceGroup     appmon-prod-rg `
    -Location          westeurope `
    -Environment       prod `
    -OperatorTenantId  11111111-1111-1111-1111-111111111111 `
    -OrganizationName  "Contoso A/S" `
    -CustomerTenantId  22222222-2222-2222-2222-222222222222
```

The script is idempotent; run it again to update, with the mandatory parameters only: what is deployed stays (see
"Running it again" below). It prints the three registry values and the web admin console
URL at the end. Useful switches: `-WhatIfDeployment`, `-SkipAppRegistrations`, `-SkipPublish`,
`-SkipWebPublish` (create the Static Web App but do not build or upload the console into it),
`-MigrationMode Bundle|Skip`, `-UseFlexConsumption:$false`.

Two parameters belong to the web console: `-StaticWebAppLocation` (`westeurope` at the first deployment) and
`-AdditionalWebOrigins` (a string array). The Free Static Web Apps SKU only exists in **westus2, centralus,
eastus2, westeurope and eastasia**, so the site normally lives in a different region from the rest of the
environment - that is why it has its own parameter instead of following `-Location`. Every additional origin
becomes both a CORS origin on the Function App and a SPA redirect URI on the admin console app registration:

```powershell
.\Deploy-Cloud.ps1 ... -AdditionalWebOrigins 'https://localhost:7200'
```

It is written for **Windows PowerShell 5.1** and works unchanged in pwsh 7, with one caveat: the step that makes
the Function App's managed identity a database user uses `System.Data.SqlClient` with an access token, which is
only in the GAC on Windows PowerShell. In pwsh 7, install the `SqlServer` module first
(`Install-Module SqlServer -Scope CurrentUser`) and the script uses `Invoke-Sqlcmd` instead. If neither is
available it writes `artifacts/cloud/{env}/grant-managed-identity.sql` and tells you to run it yourself.

### Running it again

A Bicep deployment sets every value of the template, so a value that is not passed goes back to the template's default.
The script therefore reads the deployed values first and passes them on. It prints one line per value - kept, default, or
`CHANGES from ...` in yellow - before anything is changed, also with `-WhatIfDeployment`.

| Value | Parameter that changes it | First deployment |
| --- | --- | --- |
| SQL tier | `-SqlSkuName` | Basic |
| SQL maximum size, backup redundancy | `-SqlMaxSizeBytes`, `-SqlBackupStorageRedundancy` | 2 GB for Basic, else 32 GB; Local |
| Serverless vCores and auto-pause | `-SqlMaxVCores`, `-SqlMinVCores`, `-SqlAutoPauseDelayMinutes` | 2, 0.5, 60 |
| SQL backup retention | `-SqlBackupRetentionDays` | 7 (Basic allows no more) |
| SQL administrator | `-SqlAdminObjectId` with `-SqlAdminLogin` and `-SqlAdminPrincipalType` | the signed-in user |
| Log, report and soft-delete retention | `-LogRetentionDays`, `-ReportRetentionDays`, `-BlobSoftDeleteDays` | 90, 90, 7 |
| Plan, instances and memory | `-UseFlexConsumption`, `-MaximumInstanceCount`, `-InstanceMemoryMB` | Flex, 40, 2048 |
| Poll interval, sign-in tenant mode | `-PollIntervalSeconds`, `-TenantIdMode` | 900, `organizations` |
| App settings added by hand (names are printed, values never) | `-AdditionalAppSettings @{...}`, replaces them all | none |
| Extra CORS origins and SPA redirect URIs | `-AdditionalWebOrigins`, replaces them all; `@()` for none | none |
| Static Web App region | `-StaticWebAppLocation` | westeurope |

- **A resource that is not there** gets the first deployment's values; one that is missing among others is named in a
  warning. **A value that cannot be read**, or that `main.bicep` does not offer (tier S3, plan EP1, 3 days of reports, a
  lifecycle rule that was turned off), **stops the script** before anything is changed. The message names the parameter
  that settles it.
- **What the template owns goes back to the template:** the app settings listed below, `supportCredentials`, zone
  redundancy and read scale-out, always-ready instances, lifecycle rules and tags added by hand. The script warns about
  the ones of these it finds, except a changed app setting or `supportCredentials`. Anything else changed in the portal
  that `main.bicep` does not mention (a daily cap on Log Analytics, for example) is not looked at.
- **The app registrations** keep their redirect URIs. The scope, the app roles, the identifier URI, the pre-authorised
  applications and the console's API permissions are written as in §9.
- **The SQL administrator stays who it is.** Someone else who runs the script must be a member of that group for steps 7
  and 8, or take over with `-SqlAdminObjectId`.

### What it does

1. Checks `az` and `dotnet`, selects the subscription, reads the signed-in operator and what is deployed.
2. Creates the resource group when it is not there.
3. Creates or patches the two app registrations (see §9).
4. Assigns `AppMonitor.GlobalAdmin` to the signed-in operator.
5. Deploys `infra/main.bicep` - including the Static Web App - and reads the `webAdminUrl` and
   `staticWebAppName` outputs.
6. Patches the admin console app registration with the SPA redirect URIs
   (`{webAdminUrl}/authentication/login-callback`, plus one per `-AdditionalWebOrigins`; without that parameter the
   registered ones stay). This cannot happen in
   step 3: the Static Web App hostname does not exist until step 5. Only the `spa` block is touched -
   `publicClient.redirectUris` (`http://localhost`, the WPF console's interactive flow) is left as it is.
   Skipped by `-SkipAppRegistrations`, which then prints the URIs to register by hand.
7. `CREATE USER [<function app>] FROM EXTERNAL PROVIDER` + `db_datareader` + `db_datawriter`.
8. Applies the EF migrations.
9. `dotnet publish` -> zip -> `az functionapp deployment source config-zip` (falling back to `az functionapp deploy`).
10. Publishes the web console to `artifacts/cloud/{env}/web`, writes `wwwroot/appsettings.json` with the
    `ApiBaseUrl`, reads the deployment token with `az staticwebapp secrets list` and uploads the folder with
    `npx --yes @azure/static-web-apps-cli@2.1.0 deploy ... --env production` (an exact version, `$SwaCliVersion` in the
    script). The token travels in the `SWA_CLI_DEPLOYMENT_TOKEN` environment variable and is never printed. Without
    `npx` on PATH (or without a token) the script warns and prints the exact manual command instead. Skipped by
    `-SkipPublish` or `-SkipWebPublish`.
11. Creates the first organization through the admin API and prints `CloudServerUrl`, `CloudOrganizationId`,
    `CloudEnrollmentKey`.

### Database migrations - both ways

**From an operator workstation with the .NET SDK** (the default, `-MigrationMode Auto`):

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"; $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
cd cloud\api\Arkimentum.AppMonitor.Api
dotnet tool restore                      # restores dotnet-ef from cloud/.config/dotnet-tools.json
dotnet dotnet-ef database update --connection `
  "Server=tcp:appmon-prod-sql-ab12cd.database.windows.net,1433;Initial Catalog=appmon-prod-db;Authentication=Active Directory Default;Encrypt=True;"
```

`Authentication=Active Directory Default` makes `Microsoft.Data.SqlClient` use `DefaultAzureCredential`, which
picks up your `az login`. Your own IP must be allowed on the SQL server firewall
(`az sql server firewall-rule create -g <rg> -s <server> -n me --start-ip-address <ip> --end-ip-address <ip>`).

**As a migration bundle** (`-MigrationMode Bundle`), for a release pipeline or an operator without the SDK:

```powershell
cd cloud\api\Arkimentum.AppMonitor.Api
dotnet dotnet-ef migrations bundle --self-contained -r win-x64 -o ..\..\..\artifacts\cloud\prod\efbundle.exe
..\..\..\artifacts\cloud\prod\efbundle.exe --connection "Server=tcp:...;Authentication=Active Directory Default;Encrypt=True;"
```

The bundle is a single executable containing the migrations; it needs no SDK and no source.

Whoever runs the migration must be the SQL Entra administrator (or a member of the administrator group) - the
Function App's identity deliberately has no DDL rights.

### Resources created

| Resource | Name | Notes |
| --- | --- | --- |
| Function App | `appmon-{env}-func-{suffix}` | Flex Consumption FC1 (Linux), dotnet-isolated 10.0, system-assigned identity, HTTPS only, TLS 1.2, CORS = the Static Web App origin + `additionalCorsOrigins` |
| Plan | `appmon-{env}-plan` | FC1, or Y1 with `-UseFlexConsumption:$false` |
| Static Web App | `appmon-{env}-web-{suffix}` | Free SKU, **`staticWebAppLocation`** (default westeurope - the Free SKU has only five regions), no repository link, staging environments disabled, `allowConfigFileUpdates`. Skipped entirely with `deployWebAdmin: false` |
| Storage | `appmon{env}st{suffix}` | `reports` + `function-releases` containers, shared keys disabled, no public blob access; blob soft delete **`blobSoftDeleteDays`** (default 7); a lifecycle rule deletes reports after **`reportRetentionDays`** (default 90) |
| Azure SQL | `appmon-{env}-sql-{suffix}` / `appmon-{env}-db` | **`sqlSkuName`** (default Basic: 5 DTU, 2 GB; S0-S2 for headroom; GP_S_Gen5 serverless still available), Entra-only auth |
| App Insights | `appmon-{env}-ai` | workspace-based |
| Log Analytics | `appmon-{env}-law` | 30 days (dev) / 90 days (prod) |

App settings written by the template: `AzureAd__ClientId`, `AzureAd__Audience`, `AzureAd__TenantIdMode`,
`AdminClientId`, `OperatorTenantId`, `SqlConnection` (managed identity, no password), `SqlProvider`,
`BlobServiceUri`, `ReportContainer`, `PublicServerUrl`, **`PublicWebAdminUrl`** (the Static Web App URL, empty
when `deployWebAdmin: false`; returned as `webAdminUrl` from `/api/v1/public/auth-config`),
`PollIntervalSeconds`, `APPLICATIONINSIGHTS_CONNECTION_STRING`, `AzureWebJobsStorage__accountName` +
`__credential=managedidentity`. Others go through `additionalAppSettings`.

Template outputs used by the deploy script: `functionAppName`, `serverUrl`, **`webAdminUrl`**,
**`staticWebAppName`**, `sqlServerFqdn`, `sqlDatabaseName`, `sqlConnectionString`, `storageAccountName`,
`blobServiceUri`, `reportContainerName`, `appInsightsName`, `logAnalyticsWorkspaceName`, `hostingPlanKind`.

Role assignments: Storage Blob Data Owner, Storage Queue Data Contributor and Storage Table Data Contributor on
the storage account (the Functions host needs blob, queue and table for its own bookkeeping, and the API needs
blob for the report archive), and Monitoring Metrics Publisher on Application Insights.

---

## 8. Web admin console

`cloud/web/Arkimentum.AppMonitor.Web` is a **Blazor WebAssembly** application: it compiles to static files and
is served by the Static Web App with no server of its own. Everything it does, it does from the browser -
sign-in with MSAL, and calls to the Function App with the resulting bearer token.

### Where it lives

| | |
| --- | --- |
| URL | `https://appmon-{env}-web-{suffix}.azurestaticapps.net` - printed by `Deploy-Cloud.ps1`, and in the `webAdminUrl` template output |
| Resource | `Microsoft.Web/staticSites`, Free SKU, region `staticWebAppLocation` |
| Also reachable from | `GET /api/v1/public/auth-config` -> `webAdminUrl` (the API knows it through the `PublicWebAdminUrl` app setting), so the WPF console and scripts can link to it |

### How it is configured

Exactly one file, written at deployment time, not at build time:

```json
wwwroot/appsettings.json
{ "ApiBaseUrl": "https://appmon-prod-func-ab12cd.azurewebsites.net" }
```

No trailing slash. Everything else - client id, authority, scope - the site fetches at start-up from
`GET {ApiBaseUrl}/api/v1/public/auth-config`, so one build of the site can be pointed at any environment, and
rotating the app registration needs no redeploy of the console.

One thing must come from the **site's own payload**, not from here: a `wwwroot/staticwebapp.config.json` with a
navigation fallback to `/index.html` (excluding `/_framework/*`, `/css/*` and the other static folders). A
single-page application is one HTML file and client-side routes; without the fallback, every deep link 404s -
including `/authentication/login-callback`, which is where Entra ID sends the browser back after sign-in, so
sign-in itself fails. `allowConfigFileUpdates: true` in the Bicep template is what lets that file take effect
on each upload.

### Deploying it with the script

`Deploy-Cloud.ps1` does it as step 10, right after the Functions deployment (see §7). Nothing extra is needed
beyond Node.js on the operator machine: the script publishes the project, writes `appsettings.json`, reads the
deployment token with `az staticwebapp secrets list` and uploads with the SWA CLI through `npx`. Use
`-SkipWebPublish` to leave the site alone while redeploying the backend.

To upload a build by hand:

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"; $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet publish cloud\web\Arkimentum.AppMonitor.Web\Arkimentum.AppMonitor.Web.csproj -c Release -o out
'{ "ApiBaseUrl": "https://appmon-prod-func-ab12cd.azurewebsites.net" }' | Set-Content out\wwwroot\appsettings.json -Encoding UTF8

$env:SWA_CLI_DEPLOYMENT_TOKEN = az staticwebapp secrets list -n appmon-prod-web-ab12cd -g appmon-prod-rg --query properties.apiKey -o tsv
npx --yes "@azure/static-web-apps-cli@2.1.0" deploy out\wwwroot --env production
Remove-Item Env:SWA_CLI_DEPLOYMENT_TOKEN
```

The version is pinned because `npx` would otherwise run whatever was published last, with the token at hand. The pin
does not reach the CLI's own dependencies or the upload program it downloads from Microsoft when it runs. The GitHub
workflow is in the same position: its actions are pinned to commits, but `Azure/static-web-apps-deploy` runs inside
Microsoft's `staticappsclient:stable` image, which moves.

The deployment token is a **write credential for the site**. Do not echo it, do not commit it; regenerate it
with `az staticwebapp secrets reset-api-key -n <name> -g <rg>` if it leaks.

### Deploying it from GitHub

`.github/workflows/cloud-web.yml` runs on a push to `main` that touches `cloud/web/**`, the API contracts or
`catalog/catalog.json`, and on `workflow_dispatch`. It publishes the project, writes `appsettings.json` and
uploads with `Azure/static-web-apps-deploy@v1` (`action: upload`, `skip_app_build: true`, so the .NET SDK on the
runner does the building, not Oryx). It needs two repository settings, and **skips the deploy step with a
warning** when either is missing - the build still runs, so the workflow is useful as CI even before the
secrets exist:

| Kind | Name | Value |
| --- | --- | --- |
| Variable | `APPMON_API_BASE_URL` | the Function App URL, no trailing slash |
| Secret | `AZURE_STATIC_WEB_APPS_API_TOKEN` | the Static Web App deployment token |

Set them in the GitHub UI: **Settings -> Secrets and variables -> Actions**, then the *Variables* tab for the
first and the *Secrets* tab for the second. Get the token with:

```powershell
az staticwebapp secrets list -n appmon-prod-web-ab12cd -g appmon-prod-rg --query properties.apiKey -o tsv
```

### Custom domain

Static Web Apps includes free custom domains with managed TLS certificates. Add `console.arkimentum.dk` in the
portal (or `az staticwebapp hostname set`), point a CNAME at the default hostname, and then **add the new
origin to the deployment**: re-run `Deploy-Cloud.ps1 -AdditionalWebOrigins 'https://console.arkimentum.dk'` (the list
replaces the deployed one, so name the other extra origins too), so it becomes both an allowed CORS origin on the API and a SPA redirect URI on the app registration. The site
itself needs no change - it discovers everything from `auth-config`.

### Local development

Run the API and the site side by side. The dev origin is `https://localhost:7200`, which is what the
`--cors` flag and the redirect URI below both refer to:

```powershell
# terminal 1 - the API against SQLite (see §5), with the console's origin allowed
cd cloud\api\Arkimentum.AppMonitor.Api
func start --cors https://localhost:7200      # http://localhost:7071

# terminal 2 - the console
cd cloud\web\Arkimentum.AppMonitor.Web
dotnet run                                    # https://localhost:7200
```

`func start` allows no cross-origin call by default, which looks exactly like a broken API from the browser -
pass `--cors` (or add a `Host.CORS` entry to `local.settings.json`) before you start debugging anything else.
Use whatever origin the web project's `Properties/launchSettings.json` actually listens on; `https://localhost:7200`
is the one registered by `-AdditionalWebOrigins` in the examples here, so keep the two in step.
Point the site at the local API with its own `ApiBaseUrl` (`http://localhost:7071`); with
`DevBypassAdminAuth=true` the local API accepts `Authorization: Bearer dev:{tenantId}:{upn}:{roles}` and no
Entra tenant is involved at all.

To sign in for real from `https://localhost:7200` against a **deployed** API, that origin has to be both an
allowed CORS origin on the Function App and a SPA redirect URI on the app registration - which is what
`-AdditionalWebOrigins 'https://localhost:7200'` does in one go.

### Which console to use

| | Web console | WPF console |
| --- | --- | --- |
| Organization: devices, inventory, configuration, enrollment | **yes** - this is where it happens | still works, deprecated for new work |
| This machine: local settings, local applications, discovery, export/import | - | yes, but **deprecated** |
| Needs an install | no, any browser | yes, elevated, on Windows |

The WPF console remains for organization mode and for the local, machine-scoped pages; those local pages are
being retired in favour of the browser console plus registry/policy provisioning. See
[`docs/AdminConsole.md`](../docs/AdminConsole.md).

---

## 9. Entra ID setup

### In the operator (Arkimentum) tenant - done by `Deploy-Cloud.ps1`

**API app registration** - "Arkimentum AppMonitor API ({env})"

- `signInAudience`: `AzureADMultipleOrgs` (multi-tenant)
- Identifier URI: `api://{apiAppId}`
- `api.requestedAccessTokenVersion`: `2`
- Delegated scope `AppMonitor.Access` (admin- and user-consentable)
- App roles `AppMonitor.Admin` and `AppMonitor.GlobalAdmin`, `User` member type only (the API requires the delegated scope, so app-only tokens are never accepted). The scope and the roles must not share a value: Graph rejects an application whose `oauth2PermissionScopes` and `appRoles` contain the same `value` (`DuplicateValue`), which is why the scope is `AppMonitor.Access` rather than `AppMonitor.Admin`.
- Pre-authorised applications for the scope: the admin console client, and the Microsoft Azure CLI
  (`04b07795-8ddb-461a-bbee-02f9e1bf7b46`) so `New-Organization.ps1` and `Rotate-EnrollmentKey.ps1` can call the
  admin API with `az account get-access-token`. Pre-authorisation only removes the consent prompt - the caller
  still needs an app role assignment.

**Admin console app registration** - "Arkimentum AppMonitor Admin Console ({env})"

One registration serves both consoles, because they are the same client to Entra ID - only the platform
differs:

- `signInAudience`: `AzureADMultipleOrgs`
- Public client (`isFallbackPublicClient: true`), `publicClient.redirectUris` = `http://localhost` - the WPF
  console's interactive MSAL flow - and whatever else is registered there
- `spa.redirectUris` - the **browser** console, written in step 6 of `Deploy-Cloud.ps1` because the Static Web
  App hostname is only known after the Bicep deployment:
  - `https://appmon-{env}-web-{suffix}.azurestaticapps.net/authentication/login-callback`
  - one per `-AdditionalWebOrigins`, e.g. `https://localhost:7200/authentication/login-callback` for local
    development and `https://console.arkimentum.dk/authentication/login-callback` for a custom domain
- Requires the `AppMonitor.Access` scope on the API

The two blocks are independent: a redirect URI registered under `spa` gets the authorization-code + PKCE flow
with CORS on the token endpoint (what a browser needs), and one registered under `publicClient` gets the
desktop flow. The script PATCHes `spa` on its own and never removes a URI from `publicClient`, so
running it again cannot break the desktop console. With `-SkipAppRegistrations` it prints the URIs instead, for
someone to add under **Authentication -> Add a platform -> Single-page application**.

The scope and app-role GUIDs are constants at the top of `Deploy-Cloud.ps1`. **Never change them** once a customer
tenant has consented - a new id means a new consent.

### In a customer tenant

1. **Admin consent.** Send the customer's Global Administrator:

   ```
   https://login.microsoftonline.com/{customerTenantId}/adminconsent?client_id={apiAppId}
   https://login.microsoftonline.com/{customerTenantId}/adminconsent?client_id={adminConsoleAppId}
   ```

   Consenting creates service principals ("enterprise applications") for both in their tenant. Nothing is granted
   to anyone yet.

2. **Require assignment** (recommended). Entra admin center -> Enterprise applications ->
   *Arkimentum AppMonitor API* -> Properties -> **Assignment required? Yes**. Now only people who are explicitly
   assigned can get a token at all.

3. **Assign `AppMonitor.Admin` to the IT staff.** Enterprise applications -> *Arkimentum AppMonitor API* ->
   Users and groups -> Add user/group -> pick a group (e.g. "AppMonitor Administrators") -> Role:
   **AppMonitor Administrator**. Or with the CLI, in the customer tenant:

   ```powershell
   $apiSp = az ad sp list --filter "appId eq '$apiAppId'" --query "[0].id" -o tsv
   $role  = az ad sp show --id $apiSp --query "appRoles[?value=='AppMonitor.Admin'].id | [0]" -o tsv
   $group = az ad group show --group "AppMonitor Administrators" --query id -o tsv
   az rest --method POST --uri "https://graph.microsoft.com/v1.0/servicePrincipals/$apiSp/appRoleAssignedTo" `
           --headers Content-Type=application/json `
           --body "{\"principalId\":\"$group\",\"resourceId\":\"$apiSp\",\"appRoleId\":\"$role\"}"
   ```

4. **Tell Arkimentum the tenant id**, so the organization can be mapped:

   ```powershell
   .\New-Organization.ps1 -ServerUrl https://appmon-prod-func-ab12cd.azurewebsites.net `
                          -ApiClientId <apiAppId> -Name "Contoso A/S" -EntraTenantId <customerTenantId>
   ```

5. **Hand over the three registry values** and deploy them by Group Policy or Intune. Prefer the Policies key -
   standard users cannot write it at all.

Assigning `AppMonitor.GlobalAdmin` in a customer tenant has no effect: the API only honours that role for tokens
whose `tid` is the configured `OperatorTenantId`.

---

## 10. Cost estimate

West Europe, pay-as-you-go list prices, EUR, per month. A "small" tenancy is ~500 devices reporting every 15
minutes across all organizations; "medium" is ~5 000.

| Component | Small (500 devices) | Medium (5 000 devices) | Driver |
| --- | --- | --- | --- |
| Function App (Flex Consumption) | 0 - 3 | 15 - 30 | ~1.5 M requests/month at 5 000 devices; the free grant covers most of the small case |
| Azure SQL (Basic, 5 DTU / Standard S0, 10 DTU) | ~5 | ~15 (S0) | Flat price, no cold start. Basic holds 2 GB; 500 devices use well under 1 GB. Move to S0/S1 when the admin console gets slow or the data outgrows 2 GB (online change, a few seconds of disconnect) |
| Blob Storage (raw report archive) | 1 - 2 | 8 - 15 | ~30 KB per report -> ~1 GB/month at 500 devices, ~10 GB at 5 000; 90 days are kept (`reportRetentionDays`) |
| Application Insights + Log Analytics | 2 - 5 | 10 - 25 | ~2.30/GB ingested after the 5 GB free grant; sampling is on in `host.json` |
| Static Web App (web admin console) | **0** | **0** | Free SKU: 100 GB bandwidth/month, free managed TLS and custom domains, no per-request charge. The console is a few MB of static files loaded once and cached |
| **Total** | **~8 - 15** | **~50 - 85** | |

Levers, in order of effect:

1. **Database tier.** Do not use serverless (`sqlSkuName: GP_S_Gen5`) for a live fleet. It pauses only after
   `sqlAutoPauseDelayMinutes` without a single request, which never happens while devices poll every 15 minutes, so
   it bills its 0.5 vCore floor around the clock: ~200 EUR/month measured on the first production deployment
   (3 devices, 30 MB of data, CPU peak 1 %). Basic does the same job for ~5 EUR.
2. **Polling interval.** `CloudSyncIntervalMinutes` drives the Function App and log volume.
3. **Report archive retention.** The archive is for forensics, not for queries - lower `reportRetentionDays`
   (`-ReportRetentionDays`) if you do not need three months of it.
4. **Log Analytics retention.** 30 days is plenty for an API this size.

Not included: the Entra ID app registrations (free) and egress (negligible). The release mirror holds one small manifest per
channel in the database; the packages stay where the manifest points.

---

## 11. Recommended contract additions

`src/Arkimentum.AppMonitor.Core/Cloud/CloudContracts.cs` is the source of truth and was treated as read-only while
this backend was written. Five shapes the admin console needs were missing from it; they have since been added to
Core and are now covered by the round-trip tests like everything else:

| Shape | Used by | Why |
| --- | --- | --- |
| `PagedResult<T> { items, total, page, pageSize }` | `GET .../devices`, `.../config/history`, `.../events` | The brief asks for "list + total"; a bare array cannot carry the total. |
| `CreateOrganizationRequest { name, entraTenantId? }` | `POST /admin/organizations` | The brief specifies the body `{name, entraTenantId}`. |
| `CreateOrganizationResponse { organization, enrollment }` | `POST /admin/organizations` | The brief asks for `OrganizationSummary` **and** `EnrollmentInfoResponse` in one response. |
| `ConfigHistoryEntry`, `OrganizationEvent` | `GET .../config/history`, `GET .../events` | `ReportedEvent` has no device identity, so the organization-wide event feed cannot use it as-is. |

### Viewing and restoring an old configuration revision

`ConfigHistoryEntry` deliberately carries no `settings`: the history list would otherwise ship the full
configuration JSON for every revision on every page load. One revision is fetched on demand instead:

```
GET /api/v1/admin/organizations/{id}/config/history/{historyId}   ->  OrganizationConfigResponse
```

`configVersion`, `updatedUtc` and `updatedBy` in that response are the **historical** values. The endpoint
returns **no ETag**, on purpose: restoring is a normal

```
PUT /api/v1/admin/organizations/{id}/config
If-Match: "<the CURRENT ConfigVersion>"
{ "settings": <the settings from the revision>, "comment": "Restored 4-1a2b3c4d" }
```

which creates a *new* revision on top rather than rewinding the history, and keeps the audit trail intact. If the
console were to send the historical version as `If-Match` it would always get a 409 - which is why the ETag is
withheld rather than left to be misread.

A `historyId` belonging to a different organization is a 404, not a cross-tenant read; the organization id is part
of the query predicate.

One behavioural clarification worth writing into the XML comment on `DeviceConfigResponse.Commands`: **a 304 is
returned only when the ETag matches and there are no unacknowledged commands** (see §4). An agent that treats 304
as "nothing to do" is correct; an agent that stops sending `If-None-Match` because it is waiting for a command is
not necessary.

Two smaller observations, no change required:

- `PrerequisiteStatus.IsHealthy` and `.Summary` are computed, get-only properties without `[JsonIgnore]`, so
  `System.Text.Json` **writes** them. The API's copy reproduces them deliberately so the two serialisations stay
  byte-identical. If you ever add `[JsonIgnore]` to them in Core, do it in both places in the same commit -
  `ContractRoundTripTests.PrerequisiteStatus_RoundTrips` will fail otherwise.
- The keys inside `SettingsDocument.global` / `.apps` are **not** camelCased (the serializer options set
  `PropertyNamingPolicy` but not `DictionaryKeyPolicy`), which is right - they are registry value names. Worth a
  sentence in the contract so nobody "fixes" it.

---

## 12. Operations

| Task | How |
| --- | --- |
| Rotate an enrollment key | `.\Rotate-EnrollmentKey.ps1 -ServerUrl ... -ApiClientId ... -OrganizationId ...` |
| Add an organization | `.\New-Organization.ps1 -ServerUrl ... -ApiClientId ... -Name ... -EntraTenantId ...` |
| Revoke one device | `DELETE /api/v1/admin/organizations/{id}/devices/{deviceId}` (or Delete on the Devices page) - ends its key and deletes its data, see Retention below. The device enrolls again by itself as long as the enrollment key it has is valid; rotate the enrollment key as well to keep it out |
| Finish or repeat a deletion | Send the same `DELETE` again. It answers 204 also for a device that is already deleted, and cleans what is left. Device ids are in the `device.deleted` audit entries |
| Deactivate an organization | set `Organizations.IsActive = 0`; enrollment is refused and every device credential stops working. Its data stays; there is no organization delete in the API |
| See who changed what | `AuditLog`, and `GET .../config/history` for configuration |
| Find a device's raw reports | Blob `reports/{organizationId}/{deviceId}/{yyyy}/{MM}/*.json` |
| Trace a failing call | The `traceId` in every `ApiError` is the Application Insights operation id |
| Publish an agent release | `PUT /api/v1/admin/organizations/{any}/release?channel=stable` as a global admin; devices read it from `GET /api/v1/device/release` |
| Redeploy the web console only | Push to `main` (or run `cloud-web.yml` by hand), or publish and upload it yourself with the SWA CLI - both in §8 |
| Rotate the Static Web App deployment token | `az staticwebapp secrets reset-api-key -n <swa> -g <rg>`, then update the `AZURE_STATIC_WEB_APPS_API_TOKEN` repository secret |

### Retention

| Data | Kept | Set by |
| --- | --- | --- |
| Device snapshot (applications, updates, prerequisites, last user) | until the next report replaces it or the device is deleted | - |
| Events | the newest 500 per device, or until the device is deleted | app setting `MaxEventsPerDevice` (at least 50): `-AdditionalAppSettings`, or by hand; a deployment keeps it |
| Archived raw reports | 90 days after they were written, or until the device is deleted | `reportRetentionDays` / `-ReportRetentionDays`, 7-730 |
| Row of a deleted device | not removed: `Id`, `OrganizationId`, `MachineGuid`, `EnrolledUtc`; everything else is blank | - |
| `OrganizationConfigHistory` | not removed | - |
| `AuditLog` | not removed. `device.deleted` holds the administrator, the time, the device id and its name; `device.enrolled` / `device.reenrolled` the `MachineGuid`, the device name and the source address | - |
| Application and request logs | 30 days (dev) / 90 days (prod) | `logRetentionDays` / `-LogRetentionDays`, 30-730 |

**Deleting a device** first ends its key, then deletes its reports from Blob Storage, then deletes its snapshot, events and
commands and blanks the row in one transaction. When Blob Storage fails, the answer is `503 deletion_incomplete`, the audit
log gets `device.delete_incomplete`, and the device stays in the list until deleting it again succeeds. If
`BlobServiceUri` is not set the archive is off, and reports written before it was switched off are left to the lifecycle
rule. Devices deleted before this existed (their events, reports and last user were kept) are cleaned by the same call.

**The lifecycle rule** (`delete-old-device-reports`) covers the `reports` container only. Azure runs it about once a day,
and a new or changed rule can take a day or two to have an effect; the first run also deletes everything that is already
older. A storage account has one policy, so a rule added in the portal is replaced at the next deployment: add it to
`main.bicep` instead.

Backups outlive a deletion: blob soft delete keeps a deleted report for 7 more days (`blobSoftDeleteDays`; versioning is off, so there are no
other copies), and the database has 7 days of point-in-time restore (`sqlBackupRetentionDays`; Basic allows no more).
