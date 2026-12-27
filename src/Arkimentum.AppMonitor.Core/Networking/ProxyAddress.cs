using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Networking;

/// <summary>
/// The one place the <c>ProxyUrl</c> setting is turned into a proxy. <c>new WebProxy(string)</c> throws for a list
/// ("proxy1:8080;proxy2:8080"), the Internet Options form ("http=proxy1:8080") and a bare "http://", and that exception
/// failed every scan and install and kept the cloud client from being created, so the device could not even fetch the
/// corrected configuration. An unusable value is therefore no proxy at all: the system proxy applies, and the log says why.
/// </summary>
public static class ProxyAddress
{
    /// <summary>The schemes .NET's HTTP handler accepts for a proxy; it refuses every request through any other.</summary>
    private static readonly string[] Schemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>Unusable values already warned about: a client is created for every scan and install, the setting changes rarely.</summary>
    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.Ordinal);

    /// <summary>
    /// The proxy <paramref name="value"/> names, read as <see cref="WebProxy"/> reads it ("proxy1:8080" = http), or null when it
    /// is blank or no single usable address. Pure. <c>SettingsDocument</c> refuses the same values at publishing; the cloud API
    /// has its own copy of the rule there.
    /// </summary>
    public static Uri? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && Schemes.Contains(uri.Scheme, StringComparer.Ordinal)
               && uri.Host.Length > 0 && uri.Port > 0   // socks has no default port
            ? uri : null;
    }

    /// <summary>
    /// The proxy for <paramref name="value"/>, or null for the system proxy: when nothing is configured, and when the value
    /// is unusable, which <paramref name="logger"/> gets one warning about per value. Never throws.
    /// </summary>
    public static WebProxy? Create(string? value, ILogger? logger = null, bool useDefaultCredentials = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (Parse(value) is { } uri) return new WebProxy(uri) { UseDefaultCredentials = useDefaultCredentials };
        if (logger is not null && Warned.TryAdd(value.Trim(), true))
            logger.LogWarning("The setting ProxyUrl ({Value}) is not a usable proxy address and is ignored; the system proxy is used instead. " +
                              "Enter one proxy, for example http://proxy.contoso.com:8080", Describe(value));
        return null;
    }

    /// <summary>
    /// <paramref name="value"/> for a log line, without a user name or password it may carry: scheme, host and port of a
    /// usable address; an unusable one as it was entered, unless it contains an "@", because where the credentials end in
    /// such a value cannot be told. Pure.
    /// </summary>
    public static string Describe(string? value)
    {
        if (Parse(value) is { } uri) return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var text = (value ?? string.Empty).Trim();
        return text.Contains('@') ? "value not shown, it may contain credentials" : $"'{text}'";
    }
}
