#Requires -Version 5.1
<#
.SYNOPSIS
    Deploys the Arkimentum AppMonitor cloud backend: Entra ID app registrations, Azure resources, database schema,
    the Functions package, the browser admin console (Static Web App) and the first organization.

.DESCRIPTION
    The script is idempotent - run it again to update an existing environment. What is already deployed is read first and
    kept: a value changes only when its parameter is given, or when an administrator changed it in the portal meanwhile.
    It does the following, in order:

      1. Checks the prerequisites (az CLI, .NET SDK), selects the subscription, and reads the values of the deployed
         environment (SQL tier and size, retention, CORS origins, app settings, ...). It prints what is kept and what
         changes. A value that cannot be read stops the script before anything is changed, unless its parameter is given.
      2. Creates the resource group when it is not there.
      3. Creates or updates two Entra ID app registrations in the operator tenant:
           - the API: multi-tenant, identifierUri api://{appId}, delegated scope AppMonitor.Access,
             app roles AppMonitor.Admin and AppMonitor.GlobalAdmin, access token version 2;
           - the admin console: multi-tenant public client, redirect http://localhost, pre-authorised for the scope.
         The Azure CLI is pre-authorised for the same scope so New-Organization.ps1 and Rotate-EnrollmentKey.ps1
         can call the admin API with `az account get-access-token`.
      4. Assigns AppMonitor.GlobalAdmin to the signed-in operator.
      5. Deploys cloud/infra/main.bicep (Function App, SQL, Storage, and the Static Web App that hosts the
         browser admin console).
      6. Adds the browser console's SPA redirect URIs to the admin console app registration - the Static Web App
         hostname is only known once step 5 has run. The desktop console's public-client redirect is left alone.
      7. Creates the Function App's managed identity as a database user (db_datareader + db_datawriter).
      8. Applies the EF Core migrations (see -MigrationMode).
      9. Publishes the Functions project and zip-deploys it.
     10. Publishes the Blazor WebAssembly admin console, writes its one deployment-time setting
         (wwwroot/appsettings.json -> ApiBaseUrl) and uploads it to the Static Web App with the SWA CLI
         (npx @azure/static-web-apps-cli, an exact version: see $SwaCliVersion). The deployment token is read with
         `az staticwebapp secrets list`, handed to the CLI in an environment variable and never printed.
     11. Creates the first organization and prints the three registry values the agent needs.

    Nothing is deployed from a machine without Azure credentials: every step goes through the signed-in az CLI.

.PARAMETER SubscriptionId
    Azure subscription to deploy into.

.PARAMETER ResourceGroup
    Resource group name. Created when it does not exist.

.PARAMETER Location
    Azure region, e.g. westeurope.

.PARAMETER Environment
    Environment moniker used in every resource name: dev, test, prod.

.PARAMETER OperatorTenantId
    Arkimentum's own Entra tenant. AppMonitor.GlobalAdmin is only honoured for tokens issued by this tenant.

.PARAMETER OrganizationName
    Name of the first customer organization to create. Skipped when empty.

.PARAMETER CustomerTenantId
    Entra tenant id of that first organization. Optional; can be set later with New-Organization.ps1.

.PARAMETER MigrationMode
    Auto     - run `dotnet ef database update` from this machine (needs the .NET SDK and line-of-sight to Azure SQL).
    Bundle   - build a self-contained efbundle.exe and leave it in the output folder for an operator to run.
    Skip     - do nothing; apply the schema yourself.

.PARAMETER SqlAdminObjectId
    Object id of the Entra user or group that owns the SQL server, together with -SqlAdminLogin (its name) and
    -SqlAdminPrincipalType. Without it the owner stays who it is; a new server is owned by the signed-in user.

.PARAMETER SqlSkuName
    Database tier: Basic, S0, S1, S2 or GP_S_Gen5 (serverless). First deployment: Basic. Afterwards: as deployed.

.PARAMETER SqlMaxSizeBytes
    Maximum size of the database, for every tier but Basic. First deployment: 32 GB. Afterwards: as deployed.

.PARAMETER SqlMaxVCores
    Serverless only: 2, 4 or 8. First deployment: 2. Afterwards: as deployed.

.PARAMETER SqlMinVCores
    Serverless only, e.g. '0.5' (the first deployment's value). Afterwards: as deployed.

.PARAMETER SqlAutoPauseDelayMinutes
    Serverless only; -1 never pauses. First deployment: 60. Afterwards: as deployed.

.PARAMETER SqlBackupRetentionDays
    Days of point-in-time restore (1-35, Basic at most 7). First deployment: 7. Afterwards: as deployed.

.PARAMETER SqlBackupStorageRedundancy
    Local, Zone, Geo or GeoZone. First deployment: Local. Afterwards: as deployed.

.PARAMETER LogRetentionDays
    Days of Log Analytics retention (30-730). First deployment: 90. Afterwards: as deployed.

.PARAMETER BlobSoftDeleteDays
    Days a deleted blob can be recovered (1-365). First deployment: 7. Afterwards: as deployed.

.PARAMETER MaximumInstanceCount
    Flex Consumption: the instances the API may scale to. First deployment: 40. Afterwards: as deployed.

.PARAMETER InstanceMemoryMB
    Flex Consumption: 512, 2048 or 4096. First deployment: 2048. Afterwards: as deployed.

.PARAMETER PollIntervalSeconds
    Seconds between device configuration polls (60-86400). First deployment: 900. Afterwards: as deployed.

.PARAMETER TenantIdMode
    'organizations' (first deployment) or one tenant id: who may sign in to the consoles. Afterwards: as deployed.

.PARAMETER AdditionalAppSettings
    App settings of the Function App besides the ones main.bicep sets, e.g. @{ MaxEventsPerDevice = '1000' }. The list
    given replaces the deployed one, @{} removes them all. Without it the ones added by hand stay; only their names are
    printed.

.PARAMETER SkipAppRegistrations
    Reuse existing app registrations without patching them.

.PARAMETER SkipPublish
    Do not build or deploy the Functions package (this also skips the web admin console).

.PARAMETER SkipWebPublish
    Deploy the Static Web App resource but do not build or upload the browser admin console into it.

.PARAMETER StaticWebAppLocation
    Region for the Static Web App. The Free SKU only exists in westus2, centralus, eastus2, westeurope and
    eastasia, so this is deliberately separate from -Location. First deployment: westeurope. Afterwards: as deployed.

.PARAMETER AdditionalWebOrigins
    Extra browser origins allowed to call the API and registered as SPA redirect URIs on the admin console app
    registration, e.g. https://localhost:7200 for local development of the web console. Full origins, no
    trailing slash; the /authentication/login-callback path is appended for you.
    The list given replaces the deployed one: name every origin, or @() for none. Without it the deployed origins and
    redirect URIs stay.

.PARAMETER UseFlexConsumption
    Deploy on a Flex Consumption (FC1, Linux) plan. Use -UseFlexConsumption:$false for classic Consumption (Y1).
    First deployment: Flex Consumption. Afterwards: as deployed.

.PARAMETER ReportRetentionDays
    Days an archived device report stays in Blob Storage (7-730). First deployment: 90. Afterwards: as deployed. The
    storage account then deletes it by itself; the first deployment with this rule, or one with a lower value, also
    removes the reports that are already older. A deleted report can be recovered for as long as blob soft delete says
    (7 days, see -BlobSoftDeleteDays).

.PARAMETER WhatIfDeployment
    Run the Bicep deployment in what-if mode and stop.

.EXAMPLE
    .\Deploy-Cloud.ps1 -SubscriptionId 00000000-... -ResourceGroup appmon-prod-rg -Location westeurope `
                       -Environment prod -OperatorTenantId 11111111-... -OrganizationName "Contoso A/S"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $SubscriptionId,
    [Parameter(Mandatory = $true)][string] $ResourceGroup,
    [Parameter(Mandatory = $true)][string] $Location,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-z0-9]{2,8}$')][string] $Environment,
    [Parameter(Mandatory = $true)][string] $OperatorTenantId,

    [string] $OrganizationName = '',
    [string] $CustomerTenantId = '',

    [ValidateSet('Auto', 'Bundle', 'Skip')]
    [string] $MigrationMode = 'Auto',

    [string] $SqlAdminObjectId = '',
    [string] $SqlAdminLogin = '',
    [ValidateSet('User', 'Group', 'Application')][string] $SqlAdminPrincipalType = 'User',

    # No defaults from here on where one would be misread: what is not given stays as deployed. The defaults of a first
    # deployment are in DeployedValues.ps1.
    [ValidateSet('Basic', 'S0', 'S1', 'S2', 'GP_S_Gen5')][string] $SqlSkuName,
    [ValidateRange(1, [long]::MaxValue)][long] $SqlMaxSizeBytes,
    [ValidateSet(2, 4, 8)][int] $SqlMaxVCores,
    [string] $SqlMinVCores,
    [int] $SqlAutoPauseDelayMinutes,
    [ValidateRange(1, 35)][int] $SqlBackupRetentionDays,
    [ValidateSet('Local', 'Zone', 'Geo', 'GeoZone')][string] $SqlBackupStorageRedundancy,
    [ValidateRange(30, 730)][int] $LogRetentionDays,
    [ValidateRange(1, 365)][int] $BlobSoftDeleteDays,
    [ValidateRange(1, 1000)][int] $MaximumInstanceCount,
    [ValidateSet(512, 2048, 4096)][int] $InstanceMemoryMB,
    [ValidateRange(60, 86400)][int] $PollIntervalSeconds,
    [ValidateNotNullOrEmpty()][string] $TenantIdMode,
    [ValidateNotNull()][hashtable] $AdditionalAppSettings,

    [switch] $SkipAppRegistrations,
    [switch] $SkipPublish,
    [switch] $SkipWebPublish,
    [ValidateNotNullOrEmpty()][string] $StaticWebAppLocation,
    [AllowEmptyCollection()][string[]] $AdditionalWebOrigins = @(),
    [bool]   $UseFlexConsumption,
    [ValidateRange(7, 730)][int] $ReportRetentionDays,
    [switch] $WhatIfDeployment
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# How the deployed values are read and what becomes of them; its functions are tested without Azure.
. (Join-Path $PSScriptRoot 'DeployedValues.ps1')

# Stable identifiers for the scope and the two app roles. They must never change once a tenant has consented.
$ScopeId          = 'a1f0c2e4-8b3d-4f7a-9c2e-5d6b7a8c9e01'
$RoleAdminId      = 'b2e1d3f5-9c4e-4a8b-8d3f-6e7c8b9d0f12'
$RoleGlobalAdminId= 'c3d2e4a6-0d5f-4b9c-9e4a-7f8d9c0e1a23'
$AzureCliClientId = '04b07795-8ddb-461a-bbee-02f9e1bf7b46'   # well-known Microsoft Azure CLI client

$CloudRoot  = Split-Path -Parent $PSScriptRoot                                              # <repo>\cloud
$ApiProject = Join-Path $CloudRoot 'api\Arkimentum.AppMonitor.Api\Arkimentum.AppMonitor.Api.csproj'
$WebProject = Join-Path $CloudRoot 'web\Arkimentum.AppMonitor.Web\Arkimentum.AppMonitor.Web.csproj'
$BicepFile  = Join-Path $CloudRoot 'infra\main.bicep'
$LoginCallbackPath = '/authentication/login-callback'          # MSAL.NET/Blazor WebAssembly convention

# npx runs whatever this names with the site's deployment token in its environment, so it is an exact version and never
# "latest". Raise it deliberately, here and in cloud/README.md (npm view @azure/static-web-apps-cli version). The pin covers
# the CLI's own package: npm still resolves its dependencies within the ranges it declares, and the CLI downloads
# Microsoft's current upload program (StaticSitesClient) when it runs.
$SwaCliVersion = '2.1.0'
$SwaCliPackage = '@azure/static-web-apps-cli@' + $SwaCliVersion
$OutputRoot = Join-Path (Split-Path -Parent $CloudRoot) ('artifacts\cloud\' + $Environment)   # <repo>\artifacts\cloud\{env}

# ---------------------------------------------------------------------------------------------------- helpers

function Write-Step([string] $Message) {
    Write-Host ''
    Write-Host ('==> ' + $Message) -ForegroundColor Cyan
}

function Write-Detail([string] $Message) {
    Write-Host ('    ' + $Message) -ForegroundColor DarkGray
}

function Invoke-Az {
    <# Runs az and returns the parsed JSON. Throws with the raw output when az fails. #>
    param([Parameter(Mandatory = $true)][string[]] $Arguments, [switch] $AllowFailure)

    # Windows PowerShell 5.1 turns anything a native command writes to stderr into a terminating error when the
    # stream is merged and $ErrorActionPreference is Stop - and az writes its WARNING lines to stderr. Relax it
    # for the call itself; the exit code decides success.
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $raw = & az @Arguments 2>&1 }
    finally { $ErrorActionPreference = $previousPreference }
    $exit = $LASTEXITCODE
    if ($exit -ne 0) {
        if ($AllowFailure) { return $null }
        throw ("az " + ($Arguments -join ' ') + " failed with exit code $exit`n" + ($raw -join "`n"))
    }
    $text = ($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n"
    if ([string]::IsNullOrWhiteSpace($text)) { return $null }
    try { return $text | ConvertFrom-Json } catch { return $text }
}

function Write-TempJson([object] $Object) {
    $path = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), ([System.Guid]::NewGuid().ToString() + '.json'))
    $json = $Object | ConvertTo-Json -Depth 20
    [System.IO.File]::WriteAllText($path, $json, (New-Object System.Text.UTF8Encoding($false)))
    return $path
}

function Invoke-Graph {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('GET', 'POST', 'PATCH', 'DELETE')][string] $Method,
        [Parameter(Mandatory = $true)][string] $Uri,
        [object] $Body,
        [switch] $AllowFailure
    )

    $arguments = @('rest', '--method', $Method, '--uri', $Uri, '--headers', 'Content-Type=application/json')
    $file = $null
    if ($null -ne $Body) {
        $file = Write-TempJson $Body
        $arguments += @('--body', ('@' + $file))
    }
    try {
        return Invoke-Az -Arguments $arguments -AllowFailure:$AllowFailure
    }
    finally {
        if ($file -and (Test-Path $file)) { Remove-Item $file -Force }
    }
}

function Test-Command([string] $Name) {
    return [bool] (Get-Command $Name -ErrorAction SilentlyContinue)
}

function Get-OptionalProperty([object] $Object, [string] $Name) {
    <# Reads a property that may not exist. Set-StrictMode would throw on plain dotted access. #>
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Get-DeploymentOutput([object] $Outputs, [string] $Name) {
    <# Deployment outputs are {"name": {"type": ..., "value": ...}}; missing ones come back as ''. #>
    $entry = Get-OptionalProperty $Outputs $Name
    $value = Get-OptionalProperty $entry 'value'
    if ($null -eq $value) { return '' }
    return [string] $value
}

# ---------------------------------------------------------------------------------------------------- 1. preflight

Write-Step 'Checking prerequisites'

if (-not (Test-Command 'az')) { throw 'The Azure CLI (az) is required. See https://aka.ms/azure-cli.' }
if (-not $SkipPublish -and -not (Test-Command 'dotnet')) {
    throw 'The .NET SDK is required to publish the Functions project. See BUILD-ENV.md, or pass -SkipPublish.'
}

$account = Invoke-Az -Arguments @('account', 'show', '-o', 'json') -AllowFailure
if ($null -eq $account) { throw 'Not signed in. Run "az login --tenant <operator tenant>" first.' }

if ($account.tenantId -ne $OperatorTenantId) {
    Write-Warning ("The signed-in tenant ({0}) is not the operator tenant ({1}). The app registrations are created " +
        "in the signed-in tenant - sign in to the operator tenant unless that is what you want." -f $account.tenantId, $OperatorTenantId)
}

Invoke-Az -Arguments @('account', 'set', '--subscription', $SubscriptionId) | Out-Null
Write-Detail ("Subscription: {0}" -f $SubscriptionId)

$signedInUser = Invoke-Az -Arguments @('ad', 'signed-in-user', 'show', '-o', 'json') -AllowFailure
if ($null -eq $signedInUser) { throw 'Could not read the signed-in user from Microsoft Graph. Sign in as a user, not a service principal.' }
Write-Detail ("Operator:     {0}" -f $signedInUser.userPrincipalName)

# Before anything is changed, and before the what-if: a deployment sets every value, so what is not passed on is reset.
Write-Step 'Reading what is deployed'

$deployedState = Read-DeployedValues -SubscriptionId $SubscriptionId -ResourceGroup $ResourceGroup -Environment $Environment
if ($deployedState.Resources.Count -eq 0) {
    Write-Detail ("Nothing of the environment '{0}' is deployed in {1} yet: a first deployment." -f $Environment, $ResourceGroup)
}
elseif ($deployedState.Missing.Count -gt 0) {
    Write-Warning ("Not there yet, and created with the values below: {0}" -f ($deployedState.Missing -join ', '))
}

$sqlAdministrator = Resolve-SqlAdministrator -Deployed $deployedState.Values.sqlAdministrator -Given $PSBoundParameters -SignedInUser $signedInUser
$valuesToDeploy = Resolve-DeploymentValues -Deployed $deployedState -Given $PSBoundParameters

Write-Detail ("{0,-29}{1}, {2} ({3})" -f 'SQL administrator:', $sqlAdministrator.Login, $sqlAdministrator.Type, $sqlAdministrator.Note)
foreach ($entry in $valuesToDeploy) {
    if ($entry.Changes) { Write-Host ('    ' + $entry.Text) -ForegroundColor Yellow } else { Write-Detail $entry.Text }
}
foreach ($warning in $deployedState.Warnings) { Write-Warning $warning }
if ($sqlAdministrator.ObjectId -ne $signedInUser.id) {
    Write-Detail 'You are not the SQL administrator yourself: the database steps need you to be in that group.'
}

# ---------------------------------------------------------------------------------------------- 2. resource group

if ($deployedState.GroupExists) {
    Write-Step ("Using resource group {0}" -f $ResourceGroup)      # creating it again would replace its tags
}
else {
    Write-Step ("Creating resource group {0} in {1}" -f $ResourceGroup, $Location)
    Invoke-Az -Arguments @('group', 'create', '-n', $ResourceGroup, '-l', $Location, '-o', 'json') | Out-Null
}

# ------------------------------------------------------------------------------------------ 3. app registrations

function Get-AppByDisplayName([string] $DisplayName) {
    $apps = Invoke-Graph -Method GET -Uri ("https://graph.microsoft.com/v1.0/applications?`$filter=displayName eq '{0}'" -f $DisplayName)
    if ($null -ne $apps -and $apps.value.Count -gt 0) { return $apps.value[0] }
    return $null
}

function New-OrGetApp([string] $DisplayName) {
    $existing = Get-AppByDisplayName $DisplayName
    if ($null -ne $existing) {
        Write-Detail ("Reusing '{0}' (appId {1})" -f $DisplayName, $existing.appId)
        return $existing
    }
    Write-Detail ("Creating '{0}'" -f $DisplayName)
    return Invoke-Graph -Method POST -Uri 'https://graph.microsoft.com/v1.0/applications' -Body @{
        displayName    = $DisplayName
        signInAudience = 'AzureADMultipleOrgs'
    }
}

function Ensure-ServicePrincipal([string] $AppId) {
    $existing = Invoke-Graph -Method GET -Uri ("https://graph.microsoft.com/v1.0/servicePrincipals?`$filter=appId eq '{0}'" -f $AppId)
    if ($null -ne $existing -and $existing.value.Count -gt 0) { return $existing.value[0] }
    return Invoke-Graph -Method POST -Uri 'https://graph.microsoft.com/v1.0/servicePrincipals' -Body @{ appId = $AppId }
}

$apiAppName   = "Arkimentum AppMonitor API ($Environment)"
$adminAppName = "Arkimentum AppMonitor Admin Console ($Environment)"

Write-Step 'Ensuring the Entra ID app registrations'

$apiApp   = New-OrGetApp $apiAppName
$adminApp = New-OrGetApp $adminAppName
$apiClientId   = $apiApp.appId
$adminClientId = $adminApp.appId

if (-not $SkipAppRegistrations) {
    # Read before the first PATCH, because Graph replaces a list of redirect URIs as a whole.
    $desktopRedirects = Resolve-RedirectUris -Existing (Get-RedirectUris $adminApp 'publicClient') -Required @('http://localhost')
    $spaRedirectsBefore = Get-RedirectUris $adminApp 'spa'

    # Two PATCH calls, not one: Graph validates api.preAuthorizedApplications against the scopes the application
    # already has, so the scope must be stored before anything may be pre-authorised for it.
    Write-Detail 'Patching the API application (scope, app roles, token version)'
    Invoke-Graph -Method PATCH -Uri ("https://graph.microsoft.com/v1.0/applications/{0}" -f $apiApp.id) -Body @{
        signInAudience = 'AzureADMultipleOrgs'
        identifierUris = @("api://$apiClientId")
        api = @{
            requestedAccessTokenVersion = 2
            oauth2PermissionScopes = @(
                @{
                    id    = $ScopeId
                    value = 'AppMonitor.Access'
                    type  = 'User'
                    isEnabled = $true
                    adminConsentDisplayName = 'Manage Arkimentum AppMonitor'
                    adminConsentDescription = 'Allows the signed-in administrator to manage the organization''s AppMonitor configuration, devices and inventory.'
                    userConsentDisplayName  = 'Manage Arkimentum AppMonitor'
                    userConsentDescription  = 'Allows you to manage your organization''s AppMonitor configuration, devices and inventory.'
                }
            )
        }
        appRoles = @(
            @{
                id = $RoleAdminId
                value = 'AppMonitor.Admin'
                displayName = 'AppMonitor Administrator'
                description = 'May manage the AppMonitor organization mapped to the caller''s Entra tenant.'
                allowedMemberTypes = @('User')
                isEnabled = $true
            }
            @{
                id = $RoleGlobalAdminId
                value = 'AppMonitor.GlobalAdmin'
                displayName = 'AppMonitor Global Administrator'
                description = 'Arkimentum staff: may manage every organization. Only honoured for tokens from the operator tenant.'
                allowedMemberTypes = @('User')
                isEnabled = $true
            }
        )
    } | Out-Null

    Write-Detail 'Pre-authorising the admin console and the Azure CLI for the AppMonitor.Access scope'
    Invoke-Graph -Method PATCH -Uri ("https://graph.microsoft.com/v1.0/applications/{0}" -f $apiApp.id) -Body @{
        api = @{
            preAuthorizedApplications = @(
                @{ appId = $adminClientId;   delegatedPermissionIds = @($ScopeId) }
                @{ appId = $AzureCliClientId; delegatedPermissionIds = @($ScopeId) }
            )
        }
    } | Out-Null

    Write-Detail 'Patching the admin console application (public client)'
    Invoke-Graph -Method PATCH -Uri ("https://graph.microsoft.com/v1.0/applications/{0}" -f $adminApp.id) -Body @{
        signInAudience = 'AzureADMultipleOrgs'
        isFallbackPublicClient = $true
        publicClient = @{ redirectUris = $desktopRedirects.Uris }
        requiredResourceAccess = @(
            @{
                resourceAppId = $apiClientId
                resourceAccess = @(@{ id = $ScopeId; type = 'Scope' })
            }
        )
    } | Out-Null
}

$apiSp   = Ensure-ServicePrincipal $apiClientId
$adminSp = Ensure-ServicePrincipal $adminClientId
Write-Detail ("API app:           {0}" -f $apiClientId)
Write-Detail ("Admin console app: {0}" -f $adminClientId)

# ------------------------------------------------------------------------------------- 4. grant the operator role

Write-Step 'Assigning AppMonitor.GlobalAdmin to the operator'

$assignments = Invoke-Graph -Method GET -Uri ("https://graph.microsoft.com/v1.0/servicePrincipals/{0}/appRoleAssignedTo" -f $apiSp.id)
$already = $false
if ($null -ne $assignments) {
    foreach ($assignment in $assignments.value) {
        if ($assignment.principalId -eq $signedInUser.id -and $assignment.appRoleId -eq $RoleGlobalAdminId) { $already = $true }
    }
}
if ($already) {
    Write-Detail 'Already assigned.'
}
else {
    Invoke-Graph -Method POST -Uri ("https://graph.microsoft.com/v1.0/servicePrincipals/{0}/appRoleAssignedTo" -f $apiSp.id) -Body @{
        principalId = $signedInUser.id
        resourceId  = $apiSp.id
        appRoleId   = $RoleGlobalAdminId
    } | Out-Null
    Write-Detail ("Assigned to {0}." -f $signedInUser.userPrincipalName)
}

# ------------------------------------------------------------------------------------------------ 5. deploy Bicep

Write-Step 'Deploying the Azure resources'

$deploymentName = "appmon-$Environment-" + (Get-Date -Format 'yyyyMMddHHmmss')
$bicepParameters = @(
    "environmentName=$Environment",
    "location=$Location",
    "apiClientId=$apiClientId",
    "apiAudience=api://$apiClientId",
    "adminClientId=$adminClientId",
    "operatorTenantId=$OperatorTenantId",
    "deployWebAdmin=true"
)

# Everything that was read or given goes through a parameter file (see New-DeploymentParameterFile); az merges it with the
# key=value ones, and later --parameters arguments win. It can hold app settings, so it is removed right after.
$parameterFile = $null
try {
    $parameterFile = Write-TempJson (New-DeploymentParameterFile -Entries $valuesToDeploy -SqlAdministrator $sqlAdministrator)
    $extraDeploymentArguments = @('-p', ('@' + $parameterFile))

    if ($WhatIfDeployment) {
        & az deployment group what-if -g $ResourceGroup -f $BicepFile @extraDeploymentArguments -p $bicepParameters
        Write-Host 'What-if only; stopping here.' -ForegroundColor Yellow
        return
    }

    $deployment = Invoke-Az -Arguments (@('deployment', 'group', 'create', '-g', $ResourceGroup, '-n', $deploymentName,
        '-f', $BicepFile, '-o', 'json') + $extraDeploymentArguments + @('-p') + $bicepParameters)
}
finally {
    if ($parameterFile -and (Test-Path $parameterFile)) { Remove-Item $parameterFile -Force }
}

$outputs = $deployment.properties.outputs
$functionAppName = $outputs.functionAppName.value
$serverUrl       = $outputs.serverUrl.value
$sqlServerFqdn   = $outputs.sqlServerFqdn.value
$sqlDatabaseName = $outputs.sqlDatabaseName.value
$sqlConnection   = $outputs.sqlConnectionString.value
$webAdminUrl      = Get-DeploymentOutput $outputs 'webAdminUrl'
$staticWebAppName = Get-DeploymentOutput $outputs 'staticWebAppName'

Write-Detail ("Function App: {0}" -f $functionAppName)
Write-Detail ("Plan:         {0}" -f $outputs.hostingPlanKind.value)
Write-Detail ("SQL:          {0} / {1}" -f $sqlServerFqdn, $sqlDatabaseName)
Write-Detail ("Server URL:   {0}" -f $serverUrl)
if (-not [string]::IsNullOrWhiteSpace($webAdminUrl)) {
    Write-Detail ("Web admin:    {0} ({1}, {2})" -f $webAdminUrl, $staticWebAppName,
        ($valuesToDeploy | Where-Object { $_.Name -eq 'staticWebAppLocation' }).Value)
}

# ------------------------------------------------------------------------- 6. SPA redirect URIs for the console

# The Static Web App hostname only exists after the deployment above, so this cannot be folded into step 3.
# Only the "spa" block is patched: publicClient.redirectUris (http://localhost, used by the WPF console's
# interactive MSAL flow) and isFallbackPublicClient stay exactly as step 3 left them. The URIs already registered stay too,
# except that -AdditionalWebOrigins, when given, decides over the ones it registers.
if ($SkipAppRegistrations) { $spaRedirectsBefore = Get-RedirectUris $adminApp 'spa' }
$spaRedirects = Resolve-SpaRedirectUris -Existing $spaRedirectsBefore -ConsoleUrl $webAdminUrl -Origins $AdditionalWebOrigins `
    -OriginsGiven $PSBoundParameters.ContainsKey('AdditionalWebOrigins') -CallbackPath $LoginCallbackPath

if ($SkipAppRegistrations) {
    Write-Step 'Skipping the SPA redirect URIs (-SkipAppRegistrations)'
    foreach ($uri in $spaRedirects.Added) { Write-Detail ("Register by hand: {0}" -f $uri) }
}
elseif ($spaRedirects.Uris.Count -eq 0) {
    Write-Step 'No SPA redirect URI to register (no Static Web App and no additional origins)'
}
else {
    Write-Step 'Registering the browser console''s SPA redirect URIs'
    Invoke-Graph -Method PATCH -Uri ("https://graph.microsoft.com/v1.0/applications/{0}" -f $adminApp.id) -Body @{
        spa = @{ redirectUris = $spaRedirects.Uris }
    } | Out-Null
    foreach ($uri in $spaRedirects.Uris) {
        if ($uri -in $spaRedirects.Added) { Write-Detail ("{0} (added)" -f $uri) } else { Write-Detail ("{0} (kept)" -f $uri) }
    }
    foreach ($uri in $spaRedirects.Removed) { Write-Host ("    {0} (REMOVED: not in -AdditionalWebOrigins)" -f $uri) -ForegroundColor Yellow }
}

# --------------------------------------------------------------------- 7. the managed identity as a database user

Write-Step 'Granting the Function App managed identity access to the database'

$grantSql = @"
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$functionAppName')
    CREATE USER [$functionAppName] FROM EXTERNAL PROVIDER;
IF IS_ROLEMEMBER('db_datareader', N'$functionAppName') = 0 ALTER ROLE db_datareader ADD MEMBER [$functionAppName];
IF IS_ROLEMEMBER('db_datawriter', N'$functionAppName') = 0 ALTER ROLE db_datawriter ADD MEMBER [$functionAppName];
"@

$sqlScriptPath = Join-Path $OutputRoot 'grant-managed-identity.sql'
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
Set-Content -Path $sqlScriptPath -Value $grantSql -Encoding UTF8

function Invoke-AzureSql([string] $ServerFqdn, [string] $Database, [string] $Sql) {
    <#
        Runs T-SQL against Azure SQL as the signed-in operator. Three ways, in order of preference:
          1. Invoke-Sqlcmd from the SqlServer module (works in Windows PowerShell 5.1 and pwsh 7);
          2. System.Data.SqlClient with an access token (Windows PowerShell 5.1 - the type is in the GAC);
          3. give up and tell the operator to run the generated script.
    #>
    $token = (Invoke-Az -Arguments @('account', 'get-access-token', '--resource', 'https://database.windows.net/', '-o', 'json')).accessToken

    if (Get-Command Invoke-Sqlcmd -ErrorAction SilentlyContinue) {
        Invoke-Sqlcmd -ServerInstance $ServerFqdn -Database $Database -AccessToken $token -Query $Sql -ErrorAction Stop
        return $true
    }

    try {
        $connection = New-Object System.Data.SqlClient.SqlConnection
        $connection.ConnectionString = "Server=tcp:$ServerFqdn,1433;Initial Catalog=$Database;Encrypt=True;TrustServerCertificate=False;Connection Timeout=60;"
        $connection.AccessToken = $token
        $connection.Open()
        try {
            $command = $connection.CreateCommand()
            $command.CommandText = $Sql
            $command.CommandTimeout = 120
            $command.ExecuteNonQuery() | Out-Null
        }
        finally { $connection.Close() }
        return $true
    }
    catch {
        Write-Warning ("Could not run the SQL directly: {0}" -f $_.Exception.Message)
        return $false
    }
}

if (Invoke-AzureSql -ServerFqdn $sqlServerFqdn -Database $sqlDatabaseName -Sql $grantSql) {
    Write-Detail ("{0} is now db_datareader + db_datawriter." -f $functionAppName)
}
else {
    Write-Warning ("Run {0} against {1}/{2} yourself (Azure Portal query editor, or sqlcmd -G)." -f $sqlScriptPath, $sqlServerFqdn, $sqlDatabaseName)
}

# ------------------------------------------------------------------------------------------------ 8. EF migrations

Write-Step ("Applying the database schema (mode: {0})" -f $MigrationMode)

if ($MigrationMode -eq 'Skip') {
    Write-Detail 'Skipped by request.'
}
elseif ($MigrationMode -eq 'Bundle') {
    # A migration bundle is a self-contained executable an operator can run from a machine that has no .NET SDK.
    $bundlePath = Join-Path $OutputRoot 'efbundle.exe'
    Push-Location (Split-Path -Parent $ApiProject)
    try {
        & dotnet tool restore
        & dotnet dotnet-ef migrations bundle --self-contained -r win-x64 --force -o $bundlePath --project $ApiProject
        if ($LASTEXITCODE -ne 0) { throw 'dotnet ef migrations bundle failed.' }
    }
    finally { Pop-Location }
    Write-Host ''
    Write-Host 'Run the bundle from a machine that is signed in to Azure:' -ForegroundColor Yellow
    Write-Host ("  {0} --connection `"{1}`"" -f $bundlePath, $sqlConnection) -ForegroundColor Yellow
}
else {
    # "Active Directory Default" makes Microsoft.Data.SqlClient use DefaultAzureCredential, which picks up az login.
    Push-Location (Split-Path -Parent $ApiProject)
    try {
        & dotnet tool restore
        & dotnet dotnet-ef database update --project $ApiProject --connection $sqlConnection
        if ($LASTEXITCODE -ne 0) {
            throw ("dotnet ef database update failed. Re-run with -MigrationMode Bundle, or apply the schema by hand. " +
                   "Check that your IP address is allowed on the SQL server firewall.")
        }
    }
    finally { Pop-Location }
    Write-Detail 'Schema is up to date.'
}

# ------------------------------------------------------------------------------------------------- 9. publish code

if ($SkipPublish) {
    Write-Step 'Skipping the Functions deployment (-SkipPublish)'
}
else {
    Write-Step 'Publishing the Functions project'

    $publishDir = Join-Path $OutputRoot 'publish'
    $zipPath    = Join-Path $OutputRoot 'Arkimentum.AppMonitor.Api.zip'
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    if (Test-Path $zipPath)    { Remove-Item $zipPath -Force }

    & dotnet publish $ApiProject -c Release -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    # Not Compress-Archive, and not ZipFile.CreateFromDirectory either: under Windows PowerShell 5.1 both write
    # backslashes into the entry names (powershell.exe runs the .NET Framework in its pre-4.6.1 compatibility
    # mode). The Linux Functions host then sees flat files instead of directories and rejects the package with
    # "Cannot find required .azurefunctions directory at root level". Naming every entry explicitly with forward
    # slashes behaves the same on every runtime.
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $publishRoot = (Resolve-Path $publishDir).Path.TrimEnd('\') + '\'
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -Path $publishDir -Recurse -File -Force) {
            $entryName = $file.FullName.Substring($publishRoot.Length).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $file.FullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally { $archive.Dispose() }
    Write-Detail ("Package: {0}" -f $zipPath)

    $deployed = Invoke-Az -Arguments @('functionapp', 'deployment', 'source', 'config-zip',
        '-g', $ResourceGroup, '-n', $functionAppName, '--src', $zipPath, '-o', 'json') -AllowFailure
    if ($null -eq $deployed) {
        Write-Detail 'config-zip failed; falling back to "az functionapp deploy".'
        Invoke-Az -Arguments @('functionapp', 'deploy', '-g', $ResourceGroup, '-n', $functionAppName,
            '--src-path', $zipPath, '--type', 'zip', '-o', 'json') | Out-Null
    }
    Write-Detail 'Deployed.'
}

# --------------------------------------------------------------------------------------- 10. web admin console

function Get-NpxPath {
    <# npm ships npx.cmd on Windows and npx elsewhere; either is fine, we only need a launchable path. #>
    foreach ($candidate in @('npx.cmd', 'npx')) {
        $command = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($null -ne $command) {
            if ([string]::IsNullOrWhiteSpace($command.Source)) { return $command.Name }
            return $command.Source
        }
    }
    return ''
}

function Write-ManualSwaInstructions([string] $Folder, [string] $SiteName, [string] $Group) {
    Write-Host ''
    Write-Host '  Upload the site yourself with Node.js 18+ installed:' -ForegroundColor Yellow
    # The token goes into the variable the CLI reads, not onto the command line, where other programs could see it.
    Write-Host ("    `$env:SWA_CLI_DEPLOYMENT_TOKEN = az staticwebapp secrets list -n {0} -g {1} --query properties.apiKey -o tsv" -f $SiteName, $Group) -ForegroundColor Yellow
    Write-Host ("    npx --yes `"{0}`" deploy `"{1}`" --env production" -f $SwaCliPackage, $Folder) -ForegroundColor Yellow
    Write-Host '    Remove-Item Env:SWA_CLI_DEPLOYMENT_TOKEN' -ForegroundColor Yellow
    Write-Host ''
}

if ($SkipPublish -or $SkipWebPublish) {
    Write-Step 'Skipping the web admin console (-SkipPublish/-SkipWebPublish)'
}
elseif ([string]::IsNullOrWhiteSpace($staticWebAppName)) {
    Write-Step 'Skipping the web admin console (no Static Web App in this deployment)'
}
elseif (-not (Test-Path $WebProject)) {
    Write-Step 'Skipping the web admin console'
    Write-Warning ("The project {0} does not exist; the Static Web App was created but nothing was uploaded." -f $WebProject)
}
else {
    Write-Step 'Publishing the web admin console'

    $webPublishDir = Join-Path $OutputRoot 'web'
    if (Test-Path $webPublishDir) { Remove-Item $webPublishDir -Recurse -Force }

    & dotnet publish $WebProject -c Release -o $webPublishDir --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the web admin console failed.' }

    $webRoot = Join-Path $webPublishDir 'wwwroot'
    if (-not (Test-Path $webRoot)) { throw ("The published site has no wwwroot: {0}" -f $webRoot) }

    # The site's only deployment-time configuration. Client id, authority and scope are fetched at start-up from
    # GET /api/v1/public/auth-config, so this one value is all that differs between environments.
    $webSettingsPath = Join-Path $webRoot 'appsettings.json'
    $webSettingsJson = @{ ApiBaseUrl = $serverUrl.TrimEnd('/') } | ConvertTo-Json
    [System.IO.File]::WriteAllText($webSettingsPath, $webSettingsJson, (New-Object System.Text.UTF8Encoding($false)))
    # dotnet publish precompresses every static asset; the .br/.gz twins of the placeholder must not outlive the rewrite.
    foreach ($twin in @("$webSettingsPath.br", "$webSettingsPath.gz")) { if (Test-Path $twin) { Remove-Item $twin -Force } }
    Write-Detail ("ApiBaseUrl: {0}" -f $serverUrl.TrimEnd('/'))
    Write-Detail ("Site:       {0}" -f $webRoot)

    $secrets = Invoke-Az -Arguments @('staticwebapp', 'secrets', 'list', '-n', $staticWebAppName,
        '-g', $ResourceGroup, '-o', 'json') -AllowFailure
    $deploymentToken = [string] (Get-OptionalProperty (Get-OptionalProperty $secrets 'properties') 'apiKey')

    $npx = Get-NpxPath

    if ([string]::IsNullOrWhiteSpace($deploymentToken)) {
        Write-Warning ("Could not read the deployment token for {0}. The site was built but not uploaded." -f $staticWebAppName)
        Write-ManualSwaInstructions $webRoot $staticWebAppName $ResourceGroup
    }
    elseif ([string]::IsNullOrWhiteSpace($npx)) {
        Write-Warning 'npx was not found on PATH (install Node.js 18+). The site was built but not uploaded.'
        Write-ManualSwaInstructions $webRoot $staticWebAppName $ResourceGroup
    }
    else {
        # The SWA CLI uploads a pre-built folder; the deployment token authenticates it, so no az context is used and
        # nothing about the token is printed here. It travels in SWA_CLI_DEPLOYMENT_TOKEN, which the CLI reads when there
        # is no --deployment-token: a command line can be read by every program of this user and ends up in process logs.
        Write-Detail ("Uploading with the Static Web Apps CLI (npx {0})" -f $SwaCliPackage)
        $previousPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        # npm prints "deprecated" notices for the CLI's own transitive dependencies (Microsoft's to fix, not ours, and
        # nothing of the CLI ships to the site). Errors only, so a routine run stays readable.
        $previousNpmLogLevel = $env:npm_config_loglevel
        $env:npm_config_loglevel = 'error'
        $previousSwaToken = $env:SWA_CLI_DEPLOYMENT_TOKEN
        $env:SWA_CLI_DEPLOYMENT_TOKEN = $deploymentToken
        try {
            & $npx --yes $SwaCliPackage deploy $webRoot --env production
        }
        finally {
            $ErrorActionPreference = $previousPreference
            $env:npm_config_loglevel = $previousNpmLogLevel
            $env:SWA_CLI_DEPLOYMENT_TOKEN = $previousSwaToken
        }

        if ($LASTEXITCODE -ne 0) {
            Write-Warning ("The Static Web Apps CLI exited with code {0}; the site may not be up to date." -f $LASTEXITCODE)
            Write-ManualSwaInstructions $webRoot $staticWebAppName $ResourceGroup
        }
        else {
            Write-Detail ("Deployed to {0}" -f $webAdminUrl)
        }
    }
}

# ------------------------------------------------------------------------------------------- 11. first organization

function Get-AdminToken([string] $ApiAppId) {
    $token = Invoke-Az -Arguments @('account', 'get-access-token', '--resource', ("api://" + $ApiAppId), '-o', 'json') -AllowFailure
    if ($null -eq $token) {
        throw ("Could not get a token for api://{0}. The Azure CLI must be pre-authorised for the AppMonitor.Access " +
               "scope (this script does that) and you may need to sign out and in again: az logout; az login --tenant {1}" -f $ApiAppId, $OperatorTenantId)
    }
    return $token.accessToken
}

function Wait-ForApi([string] $BaseUrl) {
    for ($attempt = 1; $attempt -le 30; $attempt++) {
        try {
            $response = Invoke-RestMethod -Uri ($BaseUrl.TrimEnd('/') + '/api/v1/public/health') -Method Get -TimeoutSec 20
            if ($response.status -eq 'ok') { return $true }
        }
        catch { }
        Start-Sleep -Seconds 10
    }
    return $false
}

$organizationId = ''
$enrollmentKey  = ''

if (-not [string]::IsNullOrWhiteSpace($OrganizationName) -and -not $SkipPublish) {
    Write-Step ("Creating the first organization: {0}" -f $OrganizationName)

    if (-not (Wait-ForApi $serverUrl)) {
        Write-Warning ("{0}/api/v1/public/health did not answer. Create the organization later with New-Organization.ps1." -f $serverUrl)
    }
    else {
        $accessToken = Get-AdminToken $apiClientId
        $headers = @{ Authorization = "Bearer $accessToken"; 'Content-Type' = 'application/json' }
        $body = @{ name = $OrganizationName }
        if (-not [string]::IsNullOrWhiteSpace($CustomerTenantId)) { $body['entraTenantId'] = $CustomerTenantId }

        try {
            $created = Invoke-RestMethod -Uri ($serverUrl + '/api/v1/admin/organizations') -Method Post `
                -Headers $headers -Body ($body | ConvertTo-Json) -TimeoutSec 60
            $organizationId = $created.organization.organizationId
            $enrollmentKey  = $created.enrollment.enrollmentKey
        }
        catch {
            Write-Warning ("Could not create the organization: {0}" -f $_.Exception.Message)
            Write-Warning 'Run New-Organization.ps1 once the app role assignment has propagated (this can take a few minutes).'
        }
    }
}

# ------------------------------------------------------------------------------------------------------- summary

Write-Host ''
Write-Host '================================================================================' -ForegroundColor Green
Write-Host ' Arkimentum AppMonitor cloud backend' -ForegroundColor Green
Write-Host '================================================================================' -ForegroundColor Green
Write-Host ("  Environment          : {0}" -f $Environment)
Write-Host ("  Resource group       : {0}" -f $ResourceGroup)
Write-Host ("  Server URL           : {0}" -f $serverUrl)
if (-not [string]::IsNullOrWhiteSpace($webAdminUrl)) {
    Write-Host ("  Web admin console    : {0}" -f $webAdminUrl)
}
Write-Host ("  API app id           : {0}" -f $apiClientId)
Write-Host ("  Admin console app id : {0}" -f $adminClientId)
Write-Host ("  Admin scope          : api://{0}/AppMonitor.Access" -f $apiClientId)
Write-Host ''
Write-Host '  Admin consent URL for a customer tenant (send this to the customer''s Global Administrator):' -ForegroundColor Yellow
Write-Host ("    https://login.microsoftonline.com/common/adminconsent?client_id={0}" -f $apiClientId)
Write-Host ("    https://login.microsoftonline.com/common/adminconsent?client_id={0}" -f $adminClientId)
Write-Host ''

if (-not [string]::IsNullOrWhiteSpace($organizationId)) {
    Write-Host '  The three registry values for the agent' -ForegroundColor Green
    Write-Host '  (HKLM\SOFTWARE\Policies\Arkimentum\AppMonitor, or the preferences key):' -ForegroundColor Green
    Write-Host ("    CloudServerUrl      = {0}" -f $serverUrl)
    Write-Host ("    CloudOrganizationId = {0}" -f $organizationId)
    Write-Host ("    CloudEnrollmentKey  = {0}" -f $enrollmentKey)
    Write-Host ''
    Write-Host '  The enrollment key is shown once. Store it in your secret store; rotate it with Rotate-EnrollmentKey.ps1.' -ForegroundColor Yellow
}
else {
    Write-Host '  No organization was created. Run:' -ForegroundColor Yellow
    Write-Host ("    .\New-Organization.ps1 -ServerUrl {0} -ApiClientId {1} -Name ""Contoso A/S"" -EntraTenantId <customer tenant>" -f $serverUrl, $apiClientId)
}
Write-Host '================================================================================' -ForegroundColor Green
