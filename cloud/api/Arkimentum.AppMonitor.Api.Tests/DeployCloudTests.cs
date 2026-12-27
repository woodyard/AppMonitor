using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>
/// What a second run of <c>Deploy-Cloud.ps1</c> keeps. The script itself is never started here: its decisions are functions in
/// <c>DeployedValues.ps1</c>, run in Windows PowerShell 5.1 with a function called <c>az</c> that answers with sample data.
/// The real az cannot be reached: PATH holds nothing but the PowerShell folder.
/// </summary>
public sealed partial class DeployCloudTests
{
    private static readonly string Cloud = FindCloud();
    private static readonly string Functions = Path.Combine(Cloud, "deploy", "DeployedValues.ps1");
    private static readonly string Script = File.ReadAllText(Path.Combine(Cloud, "deploy", "Deploy-Cloud.ps1"));
    private static readonly string Bicep = File.ReadAllText(Path.Combine(Cloud, "infra", "main.bicep")).ReplaceLineEndings("\n");

    /// <summary>An environment in which every value was changed after the first deployment.</summary>
    private const string Deployed = """
        $user = [pscustomobject]@{ id = 'me'; userPrincipalName = 'me@example.com' }
        $given = @{}
        $exists = 'true'
        $types = @{
            'appmon-prod-sql-abc123'  = 'Microsoft.Sql/servers'
            'appmon-prod-law'         = 'Microsoft.OperationalInsights/workspaces'
            'appmonprodstabc123'      = 'Microsoft.Storage/storageAccounts'
            'appmon-prod-plan'        = 'Microsoft.Web/serverfarms'
            'appmon-prod-func-abc123' = 'Microsoft.Web/sites'
            'appmon-prod-web-abc123'  = 'Microsoft.Web/staticSites'
            'appmon-test-func-abc123' = 'Microsoft.Web/sites'
        }
        $answers = @{
            'appmon-prod-sql-abc123' = '{"properties":{"administrators":{"administratorType":"ActiveDirectory","principalType":"Group","login":"Drift & \u00c6r\u00f8","sid":"group-id"}}}'
            'databases' = '{"value":[{"id":"/db/master","name":"master","sku":{"name":"System0"},"properties":{}},
                {"id":"/db/appmon-prod-db","name":"appmon-prod-db","sku":{"name":"Standard","tier":"Standard","capacity":20},"properties":{"currentServiceObjectiveName":"S1","maxSizeBytes":107374182400,"requestedBackupStorageRedundancy":"Geo","zoneRedundant":false,"readScale":"Disabled"}}]}'
            'default?api-version=2023-08-01-preview' = '{"properties":{"retentionDays":35}}'
            'appmon-prod-law' = '{"properties":{"retentionInDays":180}}'
            'blobServices/default' = '{"properties":{"deleteRetentionPolicy":{"enabled":true,"days":30}}}'
            'managementPolicies/default' = '{"properties":{"policy":{"rules":[{"name":"delete-old-device-reports","enabled":true,"definition":{"actions":{"baseBlob":{"delete":{"daysAfterModificationGreaterThan":30.0}}}}}]}}}'
            'appmon-prod-plan' = '{"sku":{"name":"FC1","tier":"FlexConsumption"}}'
            'appmon-prod-func-abc123' = '{"properties":{"functionAppConfig":{"scaleAndConcurrency":{"alwaysReady":[],"maximumInstanceCount":100,"instanceMemoryMB":4096,"triggers":null}}}}'
            'config/web' = '{"properties":{"cors":{"allowedOrigins":["https://site.example","https://localhost:7200"],"supportCredentials":false}}}'
            'appsettings/list' = '{"properties":{"SqlConnection":"theirs","PollIntervalSeconds":"600","AzureAd__TenantIdMode":"a-tenant","MaxEventsPerDevice":"1000","Greeting":"\u00c6r\u00f8 & \"co\""}}'
            'appmon-prod-web-abc123' = '{"properties":{"defaultHostname":"site.example"}}'
        }

        function az {
            $global:LASTEXITCODE = 0
            $line = $args -join ' '
            $global:calls += $line
            if ($line -like 'group exists*') {
                if ($exists -like 'FAIL*') { Write-Error $exists; $global:LASTEXITCODE = 1; return }
                return $exists
            }
            if ($line -like 'resource list*') {
                if ($null -eq $types) { Write-Error 'FAIL AuthorizationFailed'; $global:LASTEXITCODE = 1; return }
                return ConvertTo-Json @($types.Keys | ForEach-Object { @{ id = "/r/$_"; name = $_; type = $types[$_]; location = 'West Europe'; tags = @{ product = 'x' } } })
            }
            if ($line -notlike 'rest *') { throw "az $line is not expected here" }
            $url = [string] $args[4]
            $key = @($answers.Keys | Where-Object { $url -like ('*/' + $_) -or $url -like ('*/' + $_ + '?api-version=*') })
            if ($key.Count -ne 1) { throw "no single answer for $url" }
            $answer = $answers[$key[0]]
            if ($answer -like 'FAIL*') { Write-Error $answer; $global:LASTEXITCODE = 1; return }
            Write-Error 'WARNING: something az says on stderr'
            # UTF-8 into the file, as az does: nothing goes through the console.
            [System.IO.File]::WriteAllText([string] $args[6], [regex]::Unescape($answer.Replace('\"', '\\"')), (New-Object System.Text.UTF8Encoding($false)))
        }

        function Resolve-All {
            $state = Read-DeployedValues -SubscriptionId 's' -ResourceGroup 'rg' -Environment 'prod'
            $administrator = Resolve-SqlAdministrator -Deployed $state.Values.sqlAdministrator -Given $given -SignedInUser $user
            $entries = Resolve-DeploymentValues -Deployed $state -Given $given
            $lines = @($entries | ForEach-Object { $_.Text })
            $file = New-DeploymentParameterFile -Entries $entries -SqlAdministrator $administrator
            return @{ parameters = $file.parameters; lines = [string[]] $lines; warnings = [string[]] $state.Warnings; missing = [string[]] $state.Missing; calls = [string[]] $global:calls }
        }
        """;

    // ------------------------------------------------------------------------------------------------- carried forward

    [Fact]
    public async Task Everything_changed_after_the_first_deployment_is_deployed_again()
    {
        using var result = await RunAsync("");
        var p = result.RootElement.GetProperty("parameters");

        Assert.Equal("S1", Value(p, "sqlSkuName").GetString());
        Assert.Equal(107374182400, Value(p, "sqlMaxSizeBytes").GetInt64());
        Assert.Equal("Geo", Value(p, "sqlBackupStorageRedundancy").GetString());
        Assert.Equal(35, Value(p, "sqlBackupRetentionDays").GetInt32());
        Assert.Equal(180, Value(p, "logRetentionDays").GetInt32());
        Assert.Equal(30, Value(p, "reportRetentionDays").GetInt32());
        Assert.Equal(30, Value(p, "blobSoftDeleteDays").GetInt32());
        Assert.True(Value(p, "useFlexConsumption").GetBoolean());
        Assert.Equal(100, Value(p, "maximumInstanceCount").GetInt32());
        Assert.Equal(4096, Value(p, "instanceMemoryMB").GetInt32());
        Assert.Equal(600, Value(p, "pollIntervalSeconds").GetInt32());
        Assert.Equal("a-tenant", Value(p, "tenantIdMode").GetString());
        Assert.Equal("westeurope", Value(p, "staticWebAppLocation").GetString());
        Assert.Equal(["https://localhost:7200"], Value(p, "additionalCorsOrigins").EnumerateArray().Select(o => o.GetString()));   // the console's own is the template's
        Assert.Equal("""{"Greeting":"Ærø & \"co\"","MaxEventsPerDevice":"1000"}""", Compact(Value(p, "additionalAppSettings")));
        Assert.Equal("group-id", Value(p, "sqlAdminObjectId").GetString());
        Assert.Equal("Drift & Ærø", Value(p, "sqlAdminLogin").GetString());
        Assert.Equal("Group", Value(p, "sqlAdminPrincipalType").GetString());

        var lines = Lines(result);
        Assert.All(lines, line => Assert.EndsWith("(kept as deployed)", line));
        Assert.Contains(lines, l => l.Contains("Greeting, MaxEventsPerDevice"));
        Assert.DoesNotContain(lines, l => l.Contains("1000"));   // names only, a setting can be a secret
        Assert.False(p.TryGetProperty("sqlMaxVCores", out _));
    }

    [Fact]
    public async Task A_serverless_database_keeps_its_cores_and_pause_whatever_the_language_of_the_machine()
    {
        using var result = await RunAsync("""
            [System.Threading.Thread]::CurrentThread.CurrentCulture = 'da-DK'
            $answers['databases'] = '{"value":[{"id":"/db/appmon-prod-db","name":"appmon-prod-db","sku":{"name":"GP_S_Gen5","capacity":4},"properties":{"currentServiceObjectiveName":"GP_S_Gen5_4","maxSizeBytes":34359738368,"requestedBackupStorageRedundancy":"Local","minCapacity":0.75,"autoPauseDelay":-1}}]}'
            """);
        var p = result.RootElement.GetProperty("parameters");

        Assert.Equal("GP_S_Gen5", Value(p, "sqlSkuName").GetString());
        Assert.Equal(4, Value(p, "sqlMaxVCores").GetInt32());
        Assert.Equal("0.75", Value(p, "sqlMinVCores").GetString());
        Assert.Equal(-1, Value(p, "sqlAutoPauseDelayMinutes").GetInt32());
    }

    [Fact]
    public async Task A_parameter_wins_and_says_what_it_changes()
    {
        using var result = await RunAsync("""
            $given = @{ SqlSkuName = 'Basic'; LogRetentionDays = 180; ReportRetentionDays = 14; AdditionalWebOrigins = [string[]] @(); AdditionalAppSettings = @{ MaxEventsPerDevice = 2000 } }
            """);
        var p = result.RootElement.GetProperty("parameters");
        var lines = Lines(result);

        Assert.Equal("Basic", Value(p, "sqlSkuName").GetString());
        Assert.Contains(lines, l => l.StartsWith("SQL tier:") && l.Contains("CHANGES from S1, given with -SqlSkuName"));
        Assert.False(p.TryGetProperty("sqlMaxSizeBytes", out _));
        Assert.Equal(7, Value(p, "sqlBackupRetentionDays").GetInt32());
        Assert.Contains(lines, l => l.Contains("CHANGES from 35, the most Basic allows"));
        Assert.Contains(lines, l => l.StartsWith("Log retention") && l.Contains("as deployed"));
        Assert.Contains(lines, l => l.StartsWith("Report retention") && l.Contains("CHANGES from 30"));
        Assert.Empty(Value(p, "additionalCorsOrigins").EnumerateArray());
        Assert.Contains(lines, l => l.StartsWith("Extra CORS origins:") && l.Contains("none") && l.Contains("CHANGES from https://localhost:7200"));
        Assert.Equal("""{"MaxEventsPerDevice":"2000"}""", Compact(Value(p, "additionalAppSettings")));
    }

    // ---------------------------------------------------------------------------------------------------- not there yet

    [Theory]
    [InlineData("$exists = 'false'", 1)]
    [InlineData("$types = @{}", 2)]
    [InlineData("$types = @{ 'appmon-test-func-abc123' = 'Microsoft.Web/sites'; 'appmonprodtoolong' = 'Microsoft.Storage/storageAccounts' }", 2)]
    public async Task A_first_deployment_gets_the_defaults(string change, int calls)
    {
        using var result = await RunAsync(change);
        var p = result.RootElement.GetProperty("parameters");

        Assert.Equal("Basic", Value(p, "sqlSkuName").GetString());
        Assert.Equal(7, Value(p, "sqlBackupRetentionDays").GetInt32());
        Assert.Equal(90, Value(p, "reportRetentionDays").GetInt32());
        Assert.Empty(Value(p, "additionalCorsOrigins").EnumerateArray());
        Assert.Equal("{}", Compact(Value(p, "additionalAppSettings")));
        Assert.Equal("me", Value(p, "sqlAdminObjectId").GetString());
        Assert.Equal(calls, result.RootElement.GetProperty("calls").GetArrayLength());
    }

    [Fact]
    public async Task A_deployment_that_stopped_half_way_keeps_what_is_there_and_defaults_the_rest()
    {
        using var result = await RunAsync("""
            $types.Remove('appmon-prod-func-abc123'); $types.Remove('appmon-prod-plan')
            $answers['databases'] = '{"value":[{"id":"/db/master","name":"master","properties":{}}]}'
            """);
        var p = result.RootElement.GetProperty("parameters");

        Assert.Equal(180, Value(p, "logRetentionDays").GetInt32());
        Assert.Equal("Basic", Value(p, "sqlSkuName").GetString());
        Assert.Equal(900, Value(p, "pollIntervalSeconds").GetInt32());
        Assert.Equal(["hosting plan", "Function App", "SQL database"], result.RootElement.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
    }

    [Fact]
    public async Task An_account_without_a_lifecycle_policy_gets_the_default_and_says_that_reports_are_deleted()
    {
        using var result = await RunAsync("""$answers['managementPolicies/default'] = 'FAIL Not Found({"error":{"code":"ManagementPolicyNotFound","message":"No ManagementPolicy found for account appmonprodstabc123"}})'""");

        Assert.Equal(90, Value(result.RootElement.GetProperty("parameters"), "reportRetentionDays").GetInt32());
        Assert.Contains(Lines(result), l => l.StartsWith("Report retention") && l.Contains("reports older than this are deleted"));
    }

    // ------------------------------------------------------------------------------------------------- could not be read

    [Theory]
    [InlineData("databases", "SqlSkuName", "'S0'")]
    [InlineData("default?api-version=2023-08-01-preview", "SqlBackupRetentionDays", "14")]
    [InlineData("appmon-prod-law", "LogRetentionDays", "90")]
    [InlineData("blobServices/default", "BlobSoftDeleteDays", "7")]
    [InlineData("managementPolicies/default", "ReportRetentionDays", "90")]
    [InlineData("appmon-prod-plan", "UseFlexConsumption", "$true")]
    [InlineData("appmon-prod-func-abc123", "MaximumInstanceCount", "40")]
    [InlineData("config/web", "AdditionalWebOrigins", "@()")]
    [InlineData("appmon-prod-web-abc123", "AdditionalWebOrigins", "@()")]
    [InlineData("appsettings/list", "AdditionalAppSettings", "@{}")]
    [InlineData("appmon-prod-sql-abc123", "SqlAdminObjectId", "'x'")]
    public async Task A_value_that_cannot_be_read_stops_the_script_and_a_parameter_answers_it(string answer, string parameter, string value)
    {
        var others = answer switch
        {
            "databases" => "$given.SqlMaxSizeBytes = 34359738368; $given.SqlBackupRetentionDays = 7; $given.SqlBackupStorageRedundancy = 'Local'",
            "appmon-prod-func-abc123" => "$given.InstanceMemoryMB = 2048",
            "appsettings/list" => "$given.PollIntervalSeconds = 900; $given.TenantIdMode = 'organizations'",
            "appmon-prod-sql-abc123" => "$given.SqlAdminLogin = 'x'",
            _ => "",
        };
        // A 404 as well: the resource was listed a moment ago, so this is not a first deployment. One process for all of it.
        var output = await RunRawAsync("", $$"""
            foreach ($failure in @('FAIL Forbidden(AuthorizationFailed)', 'FAIL Not Found({"error":{"code":"ResourceNotFound"} })', '{}')) {
                $answers['{{answer}}'] = $failure
                try { $null = Resolve-All; 'went on' } catch { $_.Exception.Message -replace '\s+', ' ' }
            }
            $answers['{{answer}}'] = 'FAIL'; $given.{{parameter}} = {{value}}; {{others}}
            $null = Resolve-All; 'answered'
            """);
        var lines = output.Split('\n', StringSplitOptions.TrimEntries);

        Assert.Equal(4, lines.Length);
        Assert.All(lines[..3], line => { Assert.Contains("Nothing was changed", line); Assert.Contains("-" + parameter, line); });
        Assert.Equal("answered", lines[3]);
    }

    [Theory]
    [InlineData("$exists = 'FAIL not signed in'", "not signed in")]
    [InlineData("$exists = ''", "unexpected answer")]
    [InlineData("$types = $null", "AuthorizationFailed")]
    [InlineData("$types['appmon-prod-func-xyz789'] = 'Microsoft.Web/sites'", "More than one")]
    [InlineData("$answers['databases'] = $answers['databases'].Replace('\"S1\"', '\"S3\"')", "S3, which main.bicep does not offer")]
    [InlineData("$answers['appmon-prod-plan'] = '{\"sku\":{\"name\":\"EP1\"}}'", "EP1, which main.bicep does not offer")]
    [InlineData("$answers['managementPolicies/default'] = $answers['managementPolicies/default'].Replace('\"enabled\":true', '\"enabled\":false')", "is turned off")]
    [InlineData("$answers['managementPolicies/default'] = $answers['managementPolicies/default'].Replace('30.0', '3')", "main.bicep allows 7 to 730")]
    [InlineData("$given = @{ SqlAdminLogin = 'x' }", "Give -SqlAdminObjectId")]
    [InlineData("$given = @{ AdditionalAppSettings = @{ SqlConnection = 'x' } }", "is set by main.bicep")]
    public async Task What_would_be_guessed_stops_the_script_too(string change, string reason)
    {
        var output = await RunRawAsync(change);
        Assert.StartsWith("STOPPED", output);
        Assert.Contains(reason, output);
    }

    [Fact]
    public async Task What_the_template_cannot_keep_is_said()
    {
        using var result = await RunAsync("""
            $answers['managementPolicies/default'] = $answers['managementPolicies/default'].Replace('"rules":[', '"rules":[{"name":"theirs","enabled":true},')
            $answers['databases'] = $answers['databases'].Replace('"zoneRedundant":false', '"zoneRedundant":true')
            """);
        var warnings = result.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("theirs"));
        Assert.Contains(warnings, w => w.Contains("zone redundant"));
        Assert.Equal(30, Value(result.RootElement.GetProperty("parameters"), "reportRetentionDays").GetInt32());
    }

    // ---------------------------------------------------------------------------------------------------- redirect URIs

    [Theory]
    // Not given: all stay, and the console's own is there.
    [InlineData("'https://old/authentication/login-callback','https://x/other'", "@()", false, "https://web/authentication/login-callback|https://old/authentication/login-callback|https://x/other")]
    [InlineData("", "@()", false, "https://web/authentication/login-callback")]
    [InlineData("'https://web/authentication/login-callback'", "@()", false, "https://web/authentication/login-callback")]
    // Given: it decides over the ones it registers, and over no others.
    [InlineData("'https://old/authentication/login-callback','https://x/other'", "@('https://new/')", true, "https://web/authentication/login-callback|https://new/authentication/login-callback|https://x/other")]
    [InlineData("'https://old/authentication/login-callback'", "@()", true, "https://web/authentication/login-callback")]
    public async Task Redirect_uris_stay_unless_the_parameter_decides(string existing, string origins, bool given, string expected)
    {
        var output = await RunRawAsync("", $$"""
            $app = [pscustomobject]@{ spa = [pscustomobject]@{ redirectUris = @({{existing}}) } }
            $r = Resolve-SpaRedirectUris -Existing (Get-RedirectUris $app 'spa') -ConsoleUrl 'https://web/' -Origins {{origins}} -OriginsGiven ${{given}} -CallbackPath '/authentication/login-callback'
            $r.Uris -join '|'
            """);
        Assert.Equal(expected, output);
    }

    [Fact]
    public async Task An_app_registration_without_its_lists_is_not_taken_for_an_empty_one()
    {
        Assert.StartsWith("STOPPED", await RunRawAsync("", "Get-RedirectUris ('{\"id\":\"x\"}' | ConvertFrom-Json) 'spa'"));
    }

    // ---------------------------------------------------------------------------------------- the script and the template

    /// <summary>A parameter of the template that the script does not pass is reset at every deployment. That was the defect.</summary>
    [Fact]
    public async Task Every_parameter_of_the_template_is_passed_or_known_not_to_be()
    {
        var declared = BicepParameter().Matches(Bicep).Select(m => m.Groups["name"].Value).ToList();
        var passed = Regex.Matches(Script, @"^\s+""(\w+)=", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();
        passed.UnionWith(["sqlAdminObjectId", "sqlAdminLogin", "sqlAdminPrincipalType"]);
        passed.UnionWith((await RunRawAsync("", "($DeploymentValues | ForEach-Object { $_.Name }) -join ','")).Split(','));

        Assert.True(declared.Count > 25);
        // The suffix is derived from the resource group; tags added by hand are named in a warning.
        Assert.Equal(["nameSuffix", "tags"], declared.Except(passed).Order(StringComparer.Ordinal));
        Assert.Empty(passed.Except(declared));
    }

    /// <summary>A resource the script does not recognise counts as not there yet, and would get the defaults.</summary>
    [Theory]
    [InlineData("sqlServer", "sqlServerName", "Microsoft.Sql/servers")]
    [InlineData("workspace", "workspaceName", "Microsoft.OperationalInsights/workspaces")]
    [InlineData("storage", "storageAccountName", "Microsoft.Storage/storageAccounts")]
    [InlineData("plan", "planName", "Microsoft.Web/serverfarms")]
    [InlineData("function", "functionAppName", "Microsoft.Web/sites")]
    [InlineData("webApp", "staticWebAppName", "Microsoft.Web/staticSites")]
    public void The_resources_are_found_under_the_names_of_the_template(string variable, string bicepName, string type)
    {
        var values = File.ReadAllText(Path.Combine(Cloud, "deploy", "DeployedValues.ps1"));
        var line = Regex.Match(values, $@"^    \${variable}\s+= Find-Resource \$resources '{Regex.Escape(type)}'\s+(.*?)\r?$", RegexOptions.Multiline).Groups[1].Value;
        var pattern = line.StartsWith('(')
            ? Regex.Match(line, "\"(.*)\"").Groups[1].Value.Replace("{0}", "prod").Replace("{{", "{").Replace("}}", "}")
            : line.Trim('"').Replace("$prefix", "appmon-prod");
        var name = Regex.Match(Bicep, $@"^var {bicepName} = .*?'(.*?)'", RegexOptions.Multiline).Groups[1].Value
            .Replace("${prefix}", "appmon-prod").Replace("${environmentName}", "prod").Replace("${nameSuffix}", "ab12cd");

        Assert.StartsWith("^appmon", pattern);
        Assert.Matches(pattern, name);
        Assert.Contains($"'{type}@", Bicep);
    }

    [Fact]
    public async Task The_defaults_and_limits_are_those_of_the_template()
    {
        var output = await RunRawAsync("", """
            $DeploymentValues | ForEach-Object {
                $d = $_.Default
                if ($d -is [bool]) { $d = $d.ToString().ToLowerInvariant() } elseif ($d -is [array]) { $d = '[]' } elseif ($d -is [hashtable]) { $d = '{}' } elseif ($d -is [string]) { $d = "'$d'" }
                '{0}={1};{2};{3}' -f $_.Name, $d, $_['Min'], $_['Max']
            }
            """);
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parameter = BicepParameter().Matches(Bicep).Single(m => m.Groups["name"].Value == line[..line.IndexOf('=')]);
            var min = Regex.Match(parameter.Groups["decorators"].Value, @"@minValue\((\d+)\)").Groups[1].Value;
            var max = Regex.Match(parameter.Groups["decorators"].Value, @"@maxValue\((\d+)\)").Groups[1].Value;
            if (parameter.Groups["name"].Value == "sqlMaxSizeBytes") min = "";   // 0 is only ever the default
            Assert.Equal($"{parameter.Groups["name"].Value}={parameter.Groups["default"].Value.Trim()};{min};{max}", line);
        }
    }

    [Fact]
    public async Task The_app_settings_taken_for_the_templates_are_the_templates()
    {
        var known = (await RunRawAsync("", "$TemplateAppSettings -join ','")).Split(',');
        var settings = new[] { "commonAppSettings", "consumptionOnlySettings" }
            .SelectMany(list => Regex.Matches(Regex.Match(Bicep, $@"var {list} = \[(.*?)^\]", RegexOptions.Singleline | RegexOptions.Multiline).Groups[1].Value, @"name: '(\w+)'"))
            .Select(m => m.Groups[1].Value);
        Assert.Equal(settings.Order(StringComparer.Ordinal), known.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_carried_value_has_a_parameter_of_the_script_and_no_default_hides_in_it()
    {
        var output = await RunRawAsync("", $$"""
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{Path.Combine(Cloud, "deploy", "Deploy-Cloud.ps1")}}', [ref] $null, [ref] $null)
            $parameters = @{}
            foreach ($p in $ast.ParamBlock.Parameters) { $parameters[$p.Name.VariablePath.UserPath] = $null -ne $p.DefaultValue }
            # Asking for the command builds every attribute of its parameters, and runs nothing.
            $command = Get-Command '{{Path.Combine(Cloud, "deploy", "Deploy-Cloud.ps1")}}'
            foreach ($name in $parameters.Keys) { if (-not $command.Parameters.ContainsKey($name)) { "$name does not bind" } }
            foreach ($v in $DeploymentValues) {
                $name = $v.Name; if ($v.ContainsKey('Parameter')) { $name = $v.Parameter }
                if (-not $parameters.ContainsKey($name)) { "$name is missing" }
                elseif ($parameters[$name] -and $name -ne 'AdditionalWebOrigins') { "$name has a default" }
            }
            'checked'
            """);
        Assert.Equal("checked", output);
    }

    [Fact]
    public void The_script_reads_before_it_changes_anything()
    {
        var read = Script.IndexOf("Read-DeployedValues -", StringComparison.Ordinal);
        var resolved = Script.IndexOf("= Resolve-DeploymentValues -", StringComparison.Ordinal);
        Assert.True(read > 0 && resolved > read);
        foreach (var change in new[] { "'group', 'create'", "= New-OrGetApp ", "-Method PATCH", "'what-if'", "group what-if", "'deployment', 'group', 'create'" })
        {
            var at = Script.IndexOf(change, StringComparison.Ordinal);
            Assert.True(at < 0 || at > resolved, change);
        }
        Assert.DoesNotContain("redirectUris = @(", Script);   // a list written without looking at the one that is there
    }

    /// <summary>Read from the source, as the script is not run: what was resolved is what both deployments are given.</summary>
    [Fact]
    public void What_was_resolved_goes_into_the_deployment_and_its_what_if()
    {
        Assert.Contains("$parameterFile = Write-TempJson (New-DeploymentParameterFile -Entries $valuesToDeploy -SqlAdministrator $sqlAdministrator)", Script);
        Assert.Contains("$extraDeploymentArguments = @('-p', ('@' + $parameterFile))", Script);
        Assert.Matches(@"& az deployment group what-if [^\r\n]*@extraDeploymentArguments ", Script);
        Assert.Matches(@"'deployment', 'group', 'create',[^=]*\+ \$extraDeploymentArguments \+", Script);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("'https://a'", "\"https://a\"")]
    [InlineData("'https://a','https://b'", "\"https://a\",\"https://b\"")]
    public async Task The_body_sent_to_graph_has_a_list_whatever_its_length(string uris, string json)
    {
        var output = await RunRawAsync("", $$"""
            $r = Resolve-RedirectUris -Existing ([string[]] @({{uris}})) -Required @()
            @{ spa = @{ redirectUris = $r.Uris } } | ConvertTo-Json -Depth 20
            """);
        Assert.Equal($"{{\"spa\":{{\"redirectUris\":[{json}]}}}}", Regex.Replace(output, @"\s", ""));
    }

    [Fact]
    public void The_scripts_are_ascii()
    {
        // Windows PowerShell reads a file without a byte order mark in the code page of the machine.
        Assert.All(Directory.GetFiles(Path.Combine(Cloud, "deploy"), "*.ps1"), file => Assert.DoesNotContain(File.ReadAllBytes(file), b => b > 127));
    }

    // ---------------------------------------------------------------------------------------------------------- running

    [GeneratedRegex(@"(?<decorators>(?:^(?:@|  |\])[^\n]*\n)*)^param (?<name>\w+) \w+(?: = (?<default>.*))?", RegexOptions.Multiline)]
    private static partial Regex BicepParameter();

    private static JsonElement Value(JsonElement parameters, string name) => parameters.GetProperty(name).GetProperty("value");

    private static string Compact(JsonElement value) =>
        "{" + string.Join(",", value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"\"{p.Name}\":\"{p.Value.GetString()!.Replace("\"", "\\\"")}\"")) + "}";

    private static List<string> Lines(JsonDocument result) => [.. result.RootElement.GetProperty("lines").EnumerateArray().Select(l => l.GetString()!)];

    private static async Task<JsonDocument> RunAsync(string change)
    {
        var output = await RunRawAsync(change);
        Assert.StartsWith("{", output);
        return JsonDocument.Parse(output);
    }

    private static async Task<string> RunRawAsync(string change, string run = "Resolve-All | ConvertTo-Json -Depth 20")
    {
        var folder = Directory.CreateTempSubdirectory("appmon-deploy-");
        try
        {
            var file = Path.Combine(folder.FullName, "Run.ps1");
            await File.WriteAllTextAsync(file, $$"""
                $ErrorActionPreference = 'Stop'
                $ProgressPreference = 'SilentlyContinue'   # "Preparing modules" would arrive on stderr
                Set-StrictMode -Version Latest
                [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
                $global:calls = @()
                . '{{Functions.Replace("'", "''")}}'
                {{Deployed}}
                {{change}}
                try { & { {{run}} } } catch { 'STOPPED ' + $_.Exception.Message }
                """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
            var start = new ProcessStartInfo(Path.Combine(powerShell, "powershell.exe"))
            {
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }) start.ArgumentList.Add(argument);
            start.Environment["PATH"] = powerShell;   // no az, whatever happens above
            start.Environment["TEMP"] = start.Environment["TMP"] = folder.FullName;

            using var process = Process.Start(start)!;
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                Assert.Equal("", (await errors).Trim());
                Assert.Empty(folder.GetFiles("*.json"));   // the answers can hold app settings
                return (await output).Trim();
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static string FindCloud()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Arkimentum.AppMonitor.slnx"))) return Path.Combine(folder.FullName, "cloud");
        throw new DirectoryNotFoundException("The repository was not found above the tests.");
    }
}
