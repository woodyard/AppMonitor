<#
    What Deploy-Cloud.ps1 needs to know about an environment that is already deployed, so that running it again changes
    only what it is asked to change. Functions only: dot-sourced by the script, and by its tests
    (Arkimentum.AppMonitor.Api.Tests\DeployCloudTests.cs), which run them with sample az answers.

    An Azure deployment sets every value of main.bicep, so a value that is not passed goes back to the template's default:
    a database that was moved to S1 falls back to Basic. For each value there are three cases, and they are never mixed up:

      Absent - the resource is not there (a first deployment, or one that stopped half-way): the default applies.
      Found  - the value is there: it is passed on again, unless a parameter of the script says otherwise.
      Failed - the resource is there but its value could not be read or cannot be expressed in main.bicep: the script
               stops, unless a parameter of the script gives the value. A default would be the very reset this prevents.

    Windows PowerShell 5.1, ASCII only.
#>

# The values of main.bicep that are carried forward. Name is the parameter of main.bicep, and of Deploy-Cloud.ps1 unless
# Parameter says otherwise; Default is main.bicep's own (a test compares them). Min and Max are main.bicep's limits.
$DeploymentValues = @(
    @{ Name = 'sqlSkuName';                 Label = 'SQL tier';                      Default = 'Basic' }
    @{ Name = 'sqlMaxSizeBytes';            Label = 'SQL maximum size (bytes)';      Default = 0; Zero = 'default of the tier' }
    @{ Name = 'sqlMaxVCores';               Label = 'SQL serverless max vCores';     Default = 2; Serverless = $true }
    @{ Name = 'sqlMinVCores';               Label = 'SQL serverless min vCores';     Default = '0.5'; Serverless = $true }
    @{ Name = 'sqlAutoPauseDelayMinutes';   Label = 'SQL auto-pause (minutes)';      Default = 60; Serverless = $true }
    @{ Name = 'sqlBackupRetentionDays';     Label = 'SQL backup retention (days)';   Default = 7; Min = 1; Max = 35 }
    @{ Name = 'sqlBackupStorageRedundancy'; Label = 'SQL backup redundancy';         Default = 'Local' }
    @{ Name = 'logRetentionDays';           Label = 'Log retention (days)';          Default = 90; Min = 30; Max = 730 }
    @{ Name = 'reportRetentionDays';        Label = 'Report retention (days)';       Default = 90; Min = 7; Max = 730 }
    @{ Name = 'blobSoftDeleteDays';         Label = 'Blob soft delete (days)';       Default = 7; Min = 1; Max = 365 }
    @{ Name = 'useFlexConsumption';         Label = 'Flex Consumption plan';         Default = $true }
    @{ Name = 'maximumInstanceCount';       Label = 'Function App max instances';    Default = 40; Flex = $true }
    @{ Name = 'instanceMemoryMB';           Label = 'Function App memory (MB)';      Default = 2048; Flex = $true }
    @{ Name = 'pollIntervalSeconds';        Label = 'Device poll interval (s)';      Default = 900; Min = 60; Max = 86400 }
    @{ Name = 'tenantIdMode';               Label = 'Sign-in tenant mode';           Default = 'organizations' }
    @{ Name = 'staticWebAppLocation';       Label = 'Static Web App region';         Default = 'westeurope' }
    @{ Name = 'additionalCorsOrigins';      Label = 'Extra CORS origins';            Default = @(); Parameter = 'AdditionalWebOrigins' }
    @{ Name = 'additionalAppSettings';      Label = 'Extra app settings';            Default = @{} }
)

# The app settings main.bicep sets itself (a test compares them). Everything else on the Function App was added by hand.
$TemplateAppSettings = @(
    'APPLICATIONINSIGHTS_CONNECTION_STRING', 'AzureWebJobsStorage__accountName', 'AzureWebJobsStorage__credential',
    'SqlConnection', 'SqlProvider', 'BlobServiceUri', 'ReportContainer', 'AzureAd__ClientId', 'AzureAd__Audience',
    'AzureAd__TenantIdMode', 'AdminClientId', 'OperatorTenantId', 'PublicServerUrl', 'PublicWebAdminUrl',
    'PollIntervalSeconds', 'FUNCTIONS_EXTENSION_VERSION', 'FUNCTIONS_WORKER_RUNTIME', 'WEBSITE_RUN_FROM_PACKAGE'
)

$ReportRuleName = 'delete-old-device-reports'

# ------------------------------------------------------------------------------------------------------- reading

function Invoke-AzText([string[]] $Arguments) {
    <# Runs az and returns its output as text; throws when az fails. Unlike Invoke-Az -AllowFailure it never turns a
       failure into an empty answer. #>
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'      # az writes warnings to stderr, see Invoke-Az
    try { $raw = & az @Arguments 2>&1; $exit = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previousPreference }
    if ($exit -ne 0) { throw ("az " + ($Arguments -join ' ') + " failed with exit code $exit`: " + ($raw -join "`n")) }
    return (@($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n").Trim()
}

function Read-Arm([string] $Path, [string] $ApiVersion, [string] $Method = 'get') {
    <# One request to Azure Resource Manager. The answer goes through a file and not through the console: Windows PowerShell
       reads az's output in the console's code page, and a login or setting with a letter outside ASCII would come back
       changed - and be deployed that way. The file can hold app settings, so it never outlives the call. #>
    $file = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), ([System.Guid]::NewGuid().ToString() + '.json'))
    try {
        Invoke-AzText @('rest', '--method', $Method, '--url', ("https://management.azure.com{0}?api-version={1}" -f $Path, $ApiVersion),
            '--output-file', $file) | Out-Null
        if (-not (Test-Path $file)) { throw ("az gave no answer for {0}" -f $Path) }
        $text = [System.IO.File]::ReadAllText($file, [System.Text.Encoding]::UTF8)
    }
    finally { if (Test-Path $file) { Remove-Item $file -Force } }
    $answer = $null
    try { $answer = $text | ConvertFrom-Json } catch { throw ("the answer for {0} is not JSON" -f $Path) }
    if ($null -eq $answer) { throw ("the answer for {0} is empty" -f $Path) }
    return $answer
}

function Get-Answer([object] $Object, [string] $Path, [switch] $AllowNull) {
    <# Reads a property like 'properties.retentionDays'. One that is missing is an error with a name, never a silent $null. #>
    $value = $Object
    foreach ($name in $Path.Split('.')) {
        $property = $null
        if ($null -ne $value) { $property = $value.PSObject.Properties[$name] }
        if ($null -eq $property) { throw ("Azure's answer has no '{0}'" -f $Path) }
        $value = $property.Value
    }
    if ($null -eq $value -and -not $AllowNull) { throw ("Azure's answer has no value for '{0}'" -f $Path) }
    return , $value
}

function New-Absent { return [pscustomobject]@{ Status = 'Absent'; Value = $null; Reason = '' } }

function Read-Value([scriptblock] $Read) {
    <# Found with what the block returns, Absent when it returns New-Absent, Failed when it throws. #>
    try {
        $value = & $Read
        if ($null -eq $value) { throw 'no value' }
        if ($null -ne $value.PSObject.Properties['Status'] -and $value.Status -eq 'Absent') { return $value }
        return [pscustomobject]@{ Status = 'Found'; Value = $value; Reason = '' }
    }
    catch { return [pscustomobject]@{ Status = 'Failed'; Value = $null; Reason = $_.Exception.Message } }
}

function Find-Resource([object[]] $Resources, [string] $Type, [string] $Pattern) {
    $found = @($Resources | Where-Object { $null -ne $_ -and $_.type -eq $Type -and $_.name -match $Pattern })
    if ($found.Count -gt 1) {
        throw ("More than one {0} of this environment: {1}. Remove the one that is not in use first." -f $Type, (($found | ForEach-Object { $_.name }) -join ', '))
    }
    if ($found.Count -eq 0) { return $null }
    return $found[0]
}

function ConvertTo-SqlSkuName([object] $Database) {
    <# The tier under the name main.bicep has for it. sku.name is only 'Standard' for S0 to S12, the service objective has
       the size. A tier main.bicep does not offer is an error: anything else would move the database. #>
    $objective = [string] (Get-Answer $Database 'properties.currentServiceObjectiveName')
    if ($objective -in @('Basic', 'S0', 'S1', 'S2')) { return $objective }
    if ($objective -match '^GP_S_Gen5_\d+$') { return 'GP_S_Gen5' }
    throw ("the database runs on {0}, which main.bicep does not offer; add it there first" -f $objective)
}

function Read-DeployedValues([string] $SubscriptionId, [string] $ResourceGroup, [string] $Environment) {
    <# Reads what is deployed. Values: main.bicep parameter name -> Absent/Found/Failed. Throws only when it cannot even be
       told which resources there are. #>
    $values = @{ sqlAdministrator = (New-Absent) }
    foreach ($definition in $DeploymentValues) { $values[$definition.Name] = New-Absent }
    $state = @{ Values = $values; GroupExists = $false; Resources = @(); Missing = @(); Warnings = @() }

    # Whether something exists is asked with calls that answer "no" with success, so that an error is always an error.
    $exists = Invoke-AzText @('group', 'exists', '-n', $ResourceGroup, '--subscription', $SubscriptionId)
    if ($exists -eq 'false') { return $state }
    if ($exists -ne 'true') { throw ("az group exists gave an unexpected answer: '{0}'" -f $exists) }
    $state.GroupExists = $true

    $listed = Invoke-AzText @('resource', 'list', '-g', $ResourceGroup, '--subscription', $SubscriptionId, '-o', 'json')
    if (-not $listed.StartsWith('[')) { throw 'az resource list gave an unexpected answer.' }
    $resources = @($listed | ConvertFrom-Json | ForEach-Object { $_ })

    # The names of main.bicep; the suffix is the six characters it derives from the resource group.
    $prefix = 'appmon-' + $Environment
    $sqlServer = Find-Resource $resources 'Microsoft.Sql/servers'                    "^$prefix-sql-[a-z0-9]{6}$"
    $workspace = Find-Resource $resources 'Microsoft.OperationalInsights/workspaces' "^$prefix-law$"
    $storage   = Find-Resource $resources 'Microsoft.Storage/storageAccounts'        ("^appmon{0}st[a-z0-9]{{6}}$" -f $Environment)
    $plan      = Find-Resource $resources 'Microsoft.Web/serverfarms'                "^$prefix-plan$"
    $function  = Find-Resource $resources 'Microsoft.Web/sites'                      "^$prefix-func-[a-z0-9]{6}$"
    $webApp    = Find-Resource $resources 'Microsoft.Web/staticSites'                "^$prefix-web-[a-z0-9]{6}$"

    $expected = [ordered]@{ 'SQL server' = $sqlServer; 'Log Analytics workspace' = $workspace; 'storage account' = $storage
                            'hosting plan' = $plan; 'Function App' = $function; 'Static Web App' = $webApp }
    foreach ($name in $expected.Keys) {
        if ($null -eq $expected[$name]) { $state.Missing += $name; continue }
        $state.Resources += $expected[$name].name
        $tags = $expected[$name].PSObject.Properties['tags']
        if ($null -ne $tags -and $null -ne $tags.Value) {
            $extra = @($tags.Value.PSObject.Properties | ForEach-Object { $_.Name } | Where-Object { $_ -notin @('product', 'environment') })
            if ($extra.Count -gt 0) { $state.Warnings += ("Tags of {0} that main.bicep does not set are removed: {1}" -f $expected[$name].name, ($extra -join ', ')) }
        }
    }

    if ($null -ne $sqlServer) {
        $values.sqlAdministrator = Read-Value {
            $administrator = Get-Answer (Read-Arm $sqlServer.id '2023-08-01-preview') 'properties.administrators'
            [pscustomobject]@{
                ObjectId = [string] (Get-Answer $administrator 'sid')
                Login    = [string] (Get-Answer $administrator 'login')
                Type     = [string] (Get-Answer $administrator 'principalType')
            }
        }

        $databases = Read-Value { , @((Get-Answer (Read-Arm ($sqlServer.id + '/databases') '2023-08-01-preview') 'value') | Where-Object { $_.name -eq "$prefix-db" }) }
        if ($databases.Status -eq 'Failed') {
            foreach ($name in @($DeploymentValues | ForEach-Object { $_.Name } | Where-Object { $_ -like 'sql*' })) { $values[$name] = $databases }
        }
        elseif (@($databases.Value).Count -gt 0) {
            $database = @($databases.Value)[0]
            $values.sqlSkuName = Read-Value { ConvertTo-SqlSkuName $database }
            $tier = [string] $values.sqlSkuName.Value
            # Basic has one size only, and the template knows it.
            if ($tier -ne 'Basic') { $values.sqlMaxSizeBytes = Read-Value { [long] (Get-Answer $database 'properties.maxSizeBytes') } }
            $values.sqlBackupStorageRedundancy = Read-Value { [string] (Get-Answer $database 'properties.requestedBackupStorageRedundancy') }
            $values.sqlBackupRetentionDays = Read-Value {
                [int] (Get-Answer (Read-Arm ($database.id + '/backupShortTermRetentionPolicies/default') '2023-08-01-preview') 'properties.retentionDays')
            }
            if ($tier -eq 'GP_S_Gen5') {
                $values.sqlMaxVCores = Read-Value {
                    $capacity = [int] (Get-Answer $database 'sku.capacity')
                    if ($capacity -notin @(2, 4, 8)) { throw ("the database has {0} vCores; main.bicep offers 2, 4 and 8" -f $capacity) }
                    $capacity
                }
                # A string in the template, with a point in it whatever the language of this machine.
                $values.sqlMinVCores = Read-Value { [System.Convert]::ToString((Get-Answer $database 'properties.minCapacity'), [System.Globalization.CultureInfo]::InvariantCulture) }
                $values.sqlAutoPauseDelayMinutes = Read-Value { [int] (Get-Answer $database 'properties.autoPauseDelay') }
            }
            $zone = $database.properties.PSObject.Properties['zoneRedundant']
            if ($null -ne $zone -and $zone.Value -eq $true) { $state.Warnings += 'The database is zone redundant; main.bicep turns that off.' }
            $scale = $database.properties.PSObject.Properties['readScale']
            if ($null -ne $scale -and $scale.Value -eq 'Enabled') { $state.Warnings += 'The database has read scale-out enabled; main.bicep turns that off.' }
        }
        else { $state.Missing += 'SQL database' }
    }

    if ($null -ne $workspace) {
        $values.logRetentionDays = Read-Value { [int] (Get-Answer (Read-Arm $workspace.id '2023-09-01') 'properties.retentionInDays') }
    }

    if ($null -ne $storage) {
        $values.blobSoftDeleteDays = Read-Value {
            $policy = Get-Answer (Read-Arm ($storage.id + '/blobServices/default') '2023-05-01') 'properties.deleteRetentionPolicy'
            if (-not (Get-Answer $policy 'enabled')) { throw 'blob soft delete is turned off, which main.bicep does not offer' }
            [int] (Get-Answer $policy 'days')
        }
        # Asked once: the rule's days, and rules of others the template would remove.
        $rules = Read-Value {
            try { $policy = Read-Arm ($storage.id + '/managementPolicies/default') '2023-05-01' }
            catch {
                # The one thing that is asked for without knowing that it is there: an account can only be asked for its
                # policy. This code says there is none; a missing account or anything else is still a failure.
                if ($_.Exception.Message -match '"code"\s*:\s*"ManagementPolicyNotFound"') { return New-Absent }
                throw
            }
            , @(Get-Answer $policy 'properties.policy.rules' | ForEach-Object { $_ })
        }
        $values.reportRetentionDays = $rules
        if ($rules.Status -eq 'Found') {
            $ours = @($rules.Value | Where-Object { $_.name -eq $ReportRuleName })
            $others = @($rules.Value | Where-Object { $_.name -ne $ReportRuleName } | ForEach-Object { $_.name })
            if ($others.Count -gt 0) { $state.Warnings += ("Lifecycle rules of the storage account that main.bicep does not have are removed: {0}" -f ($others -join ', ')) }
            $values.reportRetentionDays = Read-Value {
                if ($ours.Count -eq 0) { return New-Absent }
                # Deploying turns the rule on again, and the reports kept meanwhile are deleted. That is for a person to say.
                if ((Get-Answer $ours[0] 'enabled') -ne $true) { throw ("the rule {0} is turned off" -f $ReportRuleName) }
                $days = [double] (Get-Answer $ours[0] 'definition.actions.baseBlob.delete.daysAfterModificationGreaterThan')
                if ($days -ne [math]::Floor($days)) { throw ("the rule {0} has {1} days" -f $ReportRuleName, $days) }
                [int] $days
            }
        }
        elseif ($rules.Status -eq 'Failed') { $state.Warnings += 'It could not be read whether the storage account has other lifecycle rules; main.bicep would remove them.' }
    }

    if ($null -ne $plan) {
        $values.useFlexConsumption = Read-Value {
            $sku = [string] (Get-Answer (Read-Arm $plan.id '2023-12-01') 'sku.name')
            if ($sku -eq 'FC1') { return $true }
            if ($sku -eq 'Y1') { return $false }
            throw ("the hosting plan is {0}, which main.bicep does not offer; add it there first" -f $sku)
        }
    }

    if ($null -ne $function) {
        if ($values.useFlexConsumption.Value -eq $true) {
            $scale = Read-Value { Get-Answer (Read-Arm $function.id '2023-12-01') 'properties.functionAppConfig.scaleAndConcurrency' }
            $values.maximumInstanceCount = $scale
            $values.instanceMemoryMB = $scale
            if ($scale.Status -eq 'Found') {
                $values.maximumInstanceCount = Read-Value { [int] (Get-Answer $scale.Value 'maximumInstanceCount') }
                $values.instanceMemoryMB = Read-Value {
                    $memory = [int] (Get-Answer $scale.Value 'instanceMemoryMB')
                    if ($memory -notin @(512, 2048, 4096)) { throw ("the instances have {0} MB; main.bicep offers 512, 2048 and 4096" -f $memory) }
                    $memory
                }
                $ready = $scale.Value.PSObject.Properties['alwaysReady']
                if ($null -ne $ready -and @($ready.Value | Where-Object { $null -ne $_ }).Count -gt 0) { $state.Warnings += 'The Function App has always-ready instances; main.bicep removes them.' }
            }
        }

        $values.additionalCorsOrigins = Read-Value {
            $cors = Get-Answer (Read-Arm ($function.id + '/config/web') '2023-12-01') 'properties.cors' -AllowNull
            $origins = @()
            if ($null -ne $cors) { $origins = @(Get-Answer $cors 'allowedOrigins' -AllowNull | ForEach-Object { $_ } | Where-Object { $null -ne $_ }) }
            # The console's own origin is the template's to add, from the site as it is after the deployment.
            if ($null -ne $webApp) {
                $own = 'https://' + [string] (Get-Answer (Read-Arm $webApp.id '2023-12-01') 'properties.defaultHostname')
                $origins = @($origins | Where-Object { $_.TrimEnd('/') -ne $own })
            }
            , $origins
        }

        $settings = Read-Value { Get-Answer (Read-Arm ($function.id + '/config/appsettings/list') '2023-12-01' 'post') 'properties' }
        foreach ($name in @('additionalAppSettings', 'pollIntervalSeconds', 'tenantIdMode')) { $values[$name] = $settings }
        if ($settings.Status -eq 'Found') {
            $values.additionalAppSettings = Read-Value {
                $extra = @{}
                foreach ($setting in $settings.Value.PSObject.Properties) {
                    if ($setting.Name -in $TemplateAppSettings) { continue }
                    if ($setting.Value -isnot [string]) { throw ("the app setting {0} is not a text" -f $setting.Name) }
                    $extra[$setting.Name] = $setting.Value
                }
                $extra
            }
            # A setting that is not there came with a later version of the template than the one deployed.
            $values.pollIntervalSeconds = Read-Value {
                $setting = $settings.Value.PSObject.Properties['PollIntervalSeconds']
                if ($null -eq $setting) { return New-Absent }
                $seconds = 0
                if (-not [int]::TryParse([string] $setting.Value, [ref] $seconds)) { throw ("PollIntervalSeconds is '{0}'" -f $setting.Value) }
                $seconds
            }
            $values.tenantIdMode = Read-Value {
                $setting = $settings.Value.PSObject.Properties['AzureAd__TenantIdMode']
                if ($null -eq $setting) { return New-Absent }
                [string] $setting.Value
            }
        }
    }

    if ($null -ne $webApp) {
        $values.staticWebAppLocation = Read-Value { ([string] (Get-Answer $webApp 'location')).Replace(' ', '').ToLowerInvariant() }
    }
    return $state
}

# ------------------------------------------------------------------------------------------------------ deciding

function Format-DeploymentValue([object] $Definition, [object] $Value) {
    <# App settings by name only: their values may be secrets. #>
    if ($Value -is [System.Collections.IDictionary]) { $Value = @($Value.Keys | Sort-Object) }
    elseif ($Definition.ContainsKey('Zero') -and $Value -eq 0) { return $Definition.Zero }
    if ($Value -is [array]) {
        if ($Value.Count -eq 0) { return 'none' }
        return ($Value -join ', ')
    }
    return [string] $Value
}

function Test-SameValue([object] $Left, [object] $Right) {
    if ($Left -is [System.Collections.IDictionary]) {
        if ($Left.Count -ne $Right.Count) { return $false }
        foreach ($key in $Left.Keys) { if (-not $Right.Contains($key) -or $Left[$key] -cne $Right[$key]) { return $false } }
        return $true
    }
    return (@($Left | Sort-Object) -join "`n") -ceq (@($Right | Sort-Object) -join "`n")
}

function Resolve-DeploymentValues([hashtable] $Deployed, [object] $Given) {
    <# One entry per value to deploy: Name, Value, Changes and the line that is printed. Given holds the parameters the
       script was started with. Throws, naming all of them, when a value is neither readable nor given. #>
    $entries = @()
    $problems = @()
    $chosen = @{}
    foreach ($definition in $DeploymentValues) {
        $name = $definition.Name
        $parameter = $name.Substring(0, 1).ToUpperInvariant() + $name.Substring(1)
        if ($definition.ContainsKey('Parameter')) { $parameter = $definition.Parameter }
        $current = $Deployed.Values[$name]
        $isGiven = $Given.ContainsKey($parameter)

        # Values that mean nothing on the chosen tier or plan are left to the template, and cannot stop the script.
        if (-not $isGiven) {
            if ($definition.ContainsKey('Serverless') -and $chosen['sqlSkuName'] -ne 'GP_S_Gen5') { continue }
            if ($definition.ContainsKey('Flex') -and $chosen['useFlexConsumption'] -ne $true) { continue }
            if ($name -eq 'sqlMaxSizeBytes' -and $chosen['sqlSkuName'] -eq 'Basic') { continue }
        }

        $changes = $false
        if ($isGiven) {
            $value = $Given[$parameter]
            if ($name -eq 'additionalCorsOrigins') { $value = @($value | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) }
            if ($name -eq 'additionalAppSettings') {
                $texts = @{}
                foreach ($key in $value.Keys) {
                    if ($key -in $TemplateAppSettings) { throw ("-AdditionalAppSettings: {0} is set by main.bicep." -f $key) }
                    $texts[$key] = [string] $value[$key]
                }
                $value = $texts
            }
            if ($current.Status -eq 'Failed') { $note = "given with -$parameter; what is deployed could not be read: " + $current.Reason; $changes = $true }
            elseif ($current.Status -eq 'Absent') { $note = "given with -$parameter" }
            elseif (Test-SameValue $current.Value $value) { $note = "given with -$parameter, as deployed" }
            else { $note = "CHANGES from {0}, given with -$parameter" -f (Format-DeploymentValue $definition $current.Value); $changes = $true }
        }
        elseif ($current.Status -eq 'Found') { $value = $current.Value; $note = 'kept as deployed' }
        elseif ($current.Status -eq 'Absent') { $value = $definition.Default; $note = 'default' }
        else {
            $problems += ("{0}: {1}. Fix that, or say what it should be with -{2}." -f $definition.Label, $current.Reason, $parameter)
            continue
        }

        # The template caps Basic at seven days; say so rather than letting it happen in silence.
        if ($name -eq 'sqlBackupRetentionDays' -and $chosen['sqlSkuName'] -eq 'Basic' -and $value -gt 7) {
            $note = "CHANGES from $value, the most Basic allows"; $value = 7; $changes = $true
        }
        if ($definition.ContainsKey('Min') -and ($value -lt $definition.Min -or $value -gt $definition.Max)) {
            $problems += ("{0}: {1} is deployed, and main.bicep allows {2} to {3}. Say what it should be with -{4}." -f $definition.Label, $value, $definition.Min, $definition.Max, $parameter)
            continue
        }
        if ($name -eq 'reportRetentionDays' -and $current.Status -ne 'Found') { $note += '; reports older than this are deleted' }

        $chosen[$name] = $value
        $entries += [pscustomobject]@{ Name = $name; Value = $value; Changes = $changes
            Text = ("{0,-29}{1} ({2})" -f ($definition.Label + ':'), (Format-DeploymentValue $definition $value), $note) }
    }
    if ($problems.Count -gt 0) {
        throw ("What is deployed could not be read completely. Nothing was changed: going on would reset these values to the defaults.`n  " + ($problems -join "`n  "))
    }
    return , $entries
}

function Resolve-SqlAdministrator([object] $Deployed, [object] $Given, [object] $SignedInUser) {
    <# Who owns the SQL server: the parameters, else who owns it now, else (a new server) the person deploying. #>
    $hasId = $Given.ContainsKey('SqlAdminObjectId') -and -not [string]::IsNullOrWhiteSpace($Given['SqlAdminObjectId'])
    if (-not $hasId -and ($Given.ContainsKey('SqlAdminLogin') -or $Given.ContainsKey('SqlAdminPrincipalType'))) {
        throw 'Give -SqlAdminObjectId together with -SqlAdminLogin and -SqlAdminPrincipalType.'
    }
    if ($hasId) {
        if (-not $Given.ContainsKey('SqlAdminLogin') -or [string]::IsNullOrWhiteSpace($Given['SqlAdminLogin'])) { throw 'Give -SqlAdminLogin, the name of the administrator, together with -SqlAdminObjectId.' }
        $type = 'User'
        if ($Given.ContainsKey('SqlAdminPrincipalType')) { $type = $Given['SqlAdminPrincipalType'] }
        $result = @{ ObjectId = $Given['SqlAdminObjectId']; Login = $Given['SqlAdminLogin']; Type = $type; Note = 'given with -SqlAdminObjectId' }
        if ($Deployed.Status -eq 'Found' -and $Deployed.Value.ObjectId -ne $result.ObjectId) { $result.Note = "CHANGES from {0}, given with -SqlAdminObjectId" -f $Deployed.Value.Login }
        elseif ($Deployed.Status -eq 'Failed') { $result.Note += '; what is deployed could not be read: ' + $Deployed.Reason }
    }
    elseif ($Deployed.Status -eq 'Found') {
        $result = @{ ObjectId = $Deployed.Value.ObjectId; Login = $Deployed.Value.Login; Type = $Deployed.Value.Type; Note = 'kept as deployed' }
    }
    elseif ($Deployed.Status -eq 'Absent') {
        $result = @{ ObjectId = $SignedInUser.id; Login = $SignedInUser.userPrincipalName; Type = 'User'; Note = 'the signed-in user, nothing deployed yet' }
    }
    else {
        throw ("SQL administrator: {0}. Nothing was changed. Fix that, or give -SqlAdminObjectId, -SqlAdminLogin and -SqlAdminPrincipalType." -f $Deployed.Reason)
    }
    return [pscustomobject] $result
}

function New-DeploymentParameterFile([object[]] $Entries, [object] $SqlAdministrator) {
    <# The content of an ARM parameter file. A file, because Windows PowerShell and az.cmd mangle quotes, arrays and an
       ampersand in a name on the command line - and app settings do not belong on one. #>
    $parameters = @{
        sqlAdminObjectId      = @{ value = [string] $SqlAdministrator.ObjectId }
        sqlAdminLogin         = @{ value = [string] $SqlAdministrator.Login }
        sqlAdminPrincipalType = @{ value = [string] $SqlAdministrator.Type }
    }
    foreach ($entry in $Entries) {
        $value = $entry.Value
        if ($entry.Name -eq 'additionalCorsOrigins') { $value = [string[]] @($value) }
        $parameters[$entry.Name] = @{ value = $value }
    }
    return @{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = $parameters
    }
}

# ------------------------------------------------------------------------------------------------- redirect URIs

function Get-RedirectUris([object] $Application, [string] $Platform) {
    <# The redirect URIs an app registration has for 'spa', 'publicClient' or 'web'. Graph always returns them, so an answer
       without them was not understood, and writing the list would wipe it. #>
    return , [string[]] @(Get-Answer $Application ($Platform + '.redirectUris') | ForEach-Object { $_ } | Where-Object { $null -ne $_ })
}

function Resolve-RedirectUris([string[]] $Existing, [string[]] $Required, [string[]] $Removable = @()) {
    <# The list to write: what is required, and what is there already except Removable. Graph replaces the whole list. #>
    $uris = @($Required) + @($Existing | Where-Object { $_ -notin $Removable })
    $uris = @($uris | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    return [pscustomobject]@{
        Uris    = [string[]] $uris
        Added   = [string[]] @($uris | Where-Object { $_ -notin $Existing })
        Removed = [string[]] @($Existing | Where-Object { $_ -notin $uris })
    }
}

function Resolve-SpaRedirectUris([string[]] $Existing, [string] $ConsoleUrl, [string[]] $Origins, [bool] $OriginsGiven, [string] $CallbackPath) {
    <# -AdditionalWebOrigins decides over the URIs it registers, the ones with the sign-in path. Without it all stay. #>
    $required = @()
    if (-not [string]::IsNullOrWhiteSpace($ConsoleUrl)) { $required += ($ConsoleUrl.TrimEnd('/') + $CallbackPath) }
    $removable = @()
    if ($OriginsGiven) {
        foreach ($origin in $Origins) { if (-not [string]::IsNullOrWhiteSpace($origin)) { $required += ($origin.TrimEnd('/') + $CallbackPath) } }
        $removable = @($Existing | Where-Object { $null -ne $_ -and $_.EndsWith($CallbackPath) })
    }
    return Resolve-RedirectUris -Existing $Existing -Required $required -Removable $removable
}
