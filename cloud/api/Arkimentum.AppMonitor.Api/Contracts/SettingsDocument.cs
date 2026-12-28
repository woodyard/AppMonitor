using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Arkimentum.AppMonitor.Api.Contracts;

// =====================================================================================================================
// Ported from src/Arkimentum.AppMonitor.Core/Configuration/SettingsDocument.cs. This is the ONE place in the API where
// organization configuration is validated: every write path (PUT /admin/organizations/{id}/config and the seeding done
// by the deploy script) goes through SettingsDocument.Validate(). The rules are asserted against Core's implementation
// in SettingsValidationTests using the same sample values.
// =====================================================================================================================

/// <summary>
/// A distributable settings profile: the raw values of one registry layer, without defaults.
/// Values are stored in natural JSON types (bool, number, string, string[]) and validated against
/// <see cref="SettingsSchema"/>.
/// </summary>
public sealed class SettingsDocument
{
    public const string CurrentSchema = "arkimentum-appmonitor-settings/1";

    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = CurrentSchema;
    public string? Description { get; set; }
    public DateTimeOffset? ExportedUtc { get; set; }
    public string? ExportedBy { get; set; }
    public string? ExportedFrom { get; set; }
    public string? ProductVersion { get; set; }

    /// <summary>Global values by registry value name.</summary>
    public SortedDictionary<string, SettingValue> Global { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-application values by AppId, then by registry value name.</summary>
    public SortedDictionary<string, SortedDictionary<string, SettingValue>> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public SortedDictionary<string, SettingValue> GetOrAddApp(string appId)
    {
        if (!Apps.TryGetValue(appId, out var values)) Apps[appId] = values = new SortedDictionary<string, SettingValue>(StringComparer.OrdinalIgnoreCase);
        return values;
    }

    [JsonIgnore]
    public bool IsEmpty => Global.Count == 0 && Apps.Count == 0;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new SettingValueJsonConverter() },
    };

    /// <summary>Compact form used for storage and for hashing into a ConfigVersion (stable, sorted key order).</summary>
    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.General)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new SettingValueJsonConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public string ToCompactJson() => JsonSerializer.Serialize(this, Compact);

    public static SettingsDocument FromJson(string json)
    {
        var doc = JsonSerializer.Deserialize<SettingsDocument>(json, Json) ?? throw new InvalidDataException("Empty settings document.");
        if (!string.Equals(doc.Schema, CurrentSchema, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported settings document schema '{doc.Schema}' (expected '{CurrentSchema}').");
        doc.Normalize();
        return doc;
    }

    /// <summary>
    /// Re-creates the dictionaries with the case-insensitive comparer (the JSON serializer loses it) and leaves out what
    /// cannot be used: values and applications that are null, and names that occur twice in different spellings (the first
    /// one counts). Never throws; what was left out is reported by <see cref="Validate"/>.
    /// </summary>
    public void Normalize()
    {
        var global = new SortedDictionary<string, SettingValue>(StringComparer.OrdinalIgnoreCase);
        Copy(Global, global, string.Empty);

        var apps = new SortedDictionary<string, SortedDictionary<string, SettingValue>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (appId, values) in Apps ?? [])
        {
            if (values is null) { _dropped.Add(NoSettings(appId)); continue; }
            var app = new SortedDictionary<string, SettingValue>(StringComparer.OrdinalIgnoreCase);
            Copy(values, app, appId + "\\");
            if (!apps.TryAdd(appId, app)) _dropped.Add($"App '{appId}' is listed more than once (upper and lower case are the same).");
        }
        Global = global;
        Apps = apps;

        void Copy(SortedDictionary<string, SettingValue>? from, SortedDictionary<string, SettingValue> to, string prefix)
        {
            foreach (var (name, value) in from ?? [])
            {
                if (value is null) _dropped.Add(NoValue(prefix + name));
                else if (!to.TryAdd(name, value)) _dropped.Add($"'{prefix}{name}' is set more than once (upper and lower case are the same).");
            }
        }
    }

    /// <summary>What <see cref="Normalize"/> left out; it survives a second call, which finds nothing more to leave out.</summary>
    private readonly List<string> _dropped = [];

    private static string NoValue(string label) => $"'{label}' has no value (null).";
    private static string NoSettings(string appId) => $"App '{appId}' has no settings (null).";

    /// <summary>Returns validation problems (unknown names, null values, out-of-range numbers, invalid choices, patterns and addresses). Empty = valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>(_dropped);
        foreach (var (name, value) in Global ?? [])
        {
            var def = SettingsSchema.FindGlobal(name);
            if (def is null) { problems.Add($"Unknown global setting '{name}'."); continue; }
            problems.AddRange(ValidateValue(def, value, name));
        }
        foreach (var (appId, values) in Apps ?? [])
        {
            if (values is null) { problems.Add(NoSettings(appId)); continue; }
            if (string.IsNullOrWhiteSpace(appId) || appId.IndexOfAny(['\\', '/']) >= 0) problems.Add($"Invalid AppId '{appId}'.");
            foreach (var (name, value) in values)
            {
                var def = SettingsSchema.FindApp(name);
                if (def is null) { problems.Add($"Unknown setting '{name}' for app '{appId}'."); continue; }
                problems.AddRange(ValidateValue(def, value, $"{appId}\\{name}"));
            }
        }
        return problems;
    }

    private static IEnumerable<string> ValidateValue(SettingDefinition def, SettingValue? value, string label)
    {
        if (value is null) { yield return NoValue(label); yield break; }
        switch (def.Kind)
        {
            case SettingKind.String when def.Name.EndsWith("Regex", StringComparison.Ordinal):
                if (PatternProblem(value.AsString()) is { } problem) yield return $"'{label}' {problem}";
                break;
            case SettingKind.String when def.Name == "ProxyUrl":
                if (ProxyProblem(value.AsString()) is { } proxyProblem) yield return $"'{label}' {proxyProblem}";
                break;
            case SettingKind.String when def.Name == "AgentUpdateFeedUrl":
                if (FeedProblem(value.AsString()) is { } feedProblem) yield return $"'{label}' {feedProblem}";
                break;
            case SettingKind.Int:
                if (value.AsInt() is not { } i) yield return $"'{label}' must be a whole number.";
                else if (i < def.Min || i > def.Max) yield return $"'{label}' must be between {def.Min} and {def.Max}.";
                break;
            case SettingKind.Bool:
                if (value.AsBool() is null) yield return $"'{label}' must be true or false.";
                break;
            case SettingKind.Choice:
                if (def.Choices is not null && !def.Choices.Contains(value.AsString() ?? "", StringComparer.OrdinalIgnoreCase))
                    yield return $"'{label}' must be one of: {string.Join(", ", def.Choices)}.";
                break;
            case SettingKind.IntList:
                if (value.AsIntList().Count == 0) yield return $"'{label}' must be a list of positive whole numbers.";
                break;
        }
    }

    /// <summary>
    /// Whether the agent can use a pattern: it is only compiled here (trimmed, like the agent reads it), never run. An
    /// invalid one matches nothing on the device, so the application would silently not be detected. Blank = not set.
    /// </summary>
    private static string? PatternProblem(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;
        try
        {
            _ = new Regex(pattern.Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return null;
        }
        catch (RegexParseException ex) { return $"is not a valid regular expression (see position {ex.Offset})."; }
        catch (ArgumentException) { return "is not a valid regular expression."; }
    }

    /// <summary>
    /// Whether the agent can use a proxy address; it ignores one it cannot use. The value is not repeated, because it may
    /// contain a password. Blank = the system proxy.
    /// </summary>
    private static string? ProxyProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsUsableProxy(value) ? null
            : "is not a usable proxy address: enter one proxy, for example http://proxy.contoso.com:8080 (not a list, and not the form http=proxy:8080), or leave it empty for the system proxy.";

    /// <summary>Copy of Core's ProxyAddress.Parse (Networking/ProxyAddress.cs): the addresses the agent's HTTP client accepts for a proxy.</summary>
    private static bool IsUsableProxy(string value)
    {
        var text = value.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
               && uri.Host.Length > 0 && uri.Port > 0;   // socks has no default port
    }

    /// <summary>
    /// The agent reads its update feed over https only: the manifest names the package and its hash, and the package runs as
    /// SYSTEM. Blank or "cloud" = the cloud API's release mirror.
    /// </summary>
    private static string? FeedProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("cloud", StringComparison.OrdinalIgnoreCase)
        || (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps) ? null
            : "must be an https address (a manifest.json or a GitHub releases API URL), 'cloud', or empty.";
}

/// <summary>A single setting value with lenient conversions between the JSON and text representations.</summary>
public sealed class SettingValue : IEquatable<SettingValue>
{
    public object Raw { get; }

    public SettingValue(object raw)
    {
        Raw = raw switch
        {
            int i => (long)i,
            uint u => (long)u,
            long or bool or string or string[] => raw,
            IEnumerable<string> e => e.ToArray(),
            null => throw new ArgumentNullException(nameof(raw)),
            _ => raw.ToString() ?? string.Empty,
        };
    }

    public static SettingValue From(bool b) => new(b);
    public static SettingValue From(long n) => new(n);
    public static SettingValue From(string s) => new(s);
    public static SettingValue From(IEnumerable<string> list) => new(list.ToArray());
    public static SettingValue From(IEnumerable<int> list) => new(string.Join(",", list));

    public bool? AsBool() => Raw switch
    {
        bool b => b,
        long n => n != 0,
        string s when bool.TryParse(s, out var b) => b,
        string s when long.TryParse(s, out var n) => n != 0,
        _ => null,
    };

    public long? AsInt() => Raw switch
    {
        long n => n,
        bool b => b ? 1 : 0,
        string s when long.TryParse(s.Trim(), out var n) => n,
        _ => null,
    };

    public string? AsString() => Raw switch
    {
        string s => s,
        string[] a => string.Join(",", a),
        bool b => b ? "1" : "0",
        long n => n.ToString(),
        _ => null,
    };

    public IReadOnlyList<string> AsStringList() => Raw switch
    {
        string[] a => a,
        string s => s.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        _ => [],
    };

    public IReadOnlyList<int> AsIntList() => AsStringList()
        .Select(p => int.TryParse(p, out var i) ? i : -1).Where(i => i > 0).Distinct().OrderBy(i => i).ToList();

    public override string ToString() => AsString() ?? string.Empty;

    public bool Equals(SettingValue? other)
    {
        if (other is null) return false;
        if (Raw is string[] a && other.Raw is string[] b) return a.SequenceEqual(b, StringComparer.Ordinal);
        return Equals(Raw, other.Raw);
    }

    public override bool Equals(object? obj) => Equals(obj as SettingValue);
    public override int GetHashCode() => Raw is string[] a ? string.Join("", a).GetHashCode() : Raw.GetHashCode();
}

public sealed class SettingValueJsonConverter : JsonConverter<SettingValue>
{
    public override SettingValue? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(ref reader);
        return node switch
        {
            null => null,
            JsonArray arr => new SettingValue(arr.Select(n => n?.ToString() ?? string.Empty).ToArray()),
            JsonValue v when v.TryGetValue<bool>(out var b) => new SettingValue(b),
            JsonValue v when v.TryGetValue<long>(out var n) => new SettingValue(n),
            JsonValue v when v.TryGetValue<double>(out var d) => new SettingValue((long)d),
            JsonValue v when v.TryGetValue<string>(out var s) => new SettingValue(s),
            _ => new SettingValue(node.ToJsonString()),
        };
    }

    public override void Write(Utf8JsonWriter writer, SettingValue value, JsonSerializerOptions options)
    {
        switch (value.Raw)
        {
            case bool b: writer.WriteBooleanValue(b); break;
            case long n: writer.WriteNumberValue(n); break;
            case string[] a:
                writer.WriteStartArray();
                foreach (var s in a) writer.WriteStringValue(s);
                writer.WriteEndArray();
                break;
            default: writer.WriteStringValue(value.AsString()); break;
        }
    }
}
