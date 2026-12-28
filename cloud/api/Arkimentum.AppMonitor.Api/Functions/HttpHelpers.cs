using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Arkimentum.AppMonitor.Api.Functions;

/// <summary>
/// The only place that touches HttpRequest/HttpResponse. It turns an <see cref="ApiOutcome{T}"/> into an
/// <see cref="IActionResult"/>, serialising with <see cref="CloudJson.Options"/> so the wire format is exactly what
/// Core's CloudClient expects, and rendering every failure as an <see cref="ApiError"/>.
/// </summary>
internal static class HttpHelpers
{
    public const string JsonContentType = "application/json; charset=utf-8";

    /// <summary>
    /// POST /device/enroll, which anyone can call. A real request is well under 1 KB; every field at its longest, with every
    /// character escaped in the JSON, is about 5 KB.
    /// </summary>
    public const int MaxEnrollBytes = 8 * 1024;

    /// <summary>
    /// A device report (after authentication). A usual one is around 30 KB; one that reaches every count limit in
    /// DeviceService (5000 applications, 2000 updates, 1000 events) with long texts stays below 10 MB.
    /// </summary>
    public const int MaxReportBytes = 16 * 1024 * 1024;

    /// <summary>The body of an admin request (after authentication); the largest is an organization configuration, some 100 KB.</summary>
    public const int MaxAdminBytes = 4 * 1024 * 1024;

    public static string TraceId(this HttpRequest request) =>
        Activity.Current?.Id ?? request.HttpContext.TraceIdentifier;

    public static string? Authorization(this HttpRequest request) =>
        request.Headers.TryGetValue(HeaderNames.Authorization, out var values) ? values.ToString() : null;

    public static string? IfNoneMatch(this HttpRequest request) =>
        request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var values) ? values.ToString() : null;

    public static string? IfMatch(this HttpRequest request) =>
        request.Headers.TryGetValue(HeaderNames.IfMatch, out var values) ? values.ToString() : null;

    /// <summary>The caller's address, for the enrollment rate limit and the logs. See <see cref="ClientAddress"/>.</summary>
    public static string ClientIp(this HttpRequest request) => ClientAddress(
        request.Headers.TryGetValue("X-Forwarded-For", out StringValues forwarded) ? forwarded.ToString() : null,
        request.HttpContext.Connection.RemoteIpAddress);

    /// <summary>
    /// The address closest to the service that is not one of the platform's own. Each proxy appends the address it was
    /// called from, so only the right-hand end of X-Forwarded-For comes from Azure's front end; everything before it is
    /// whatever the caller sent. The Functions ASP.NET Core integration has already moved the last entry into the connection's
    /// remote address, so that counts as the last hop here; loopback and private addresses (the Functions host in front of
    /// the worker) are skipped, and used only when there is nothing else.
    /// </summary>
    internal static string ClientAddress(string? forwardedFor, IPAddress? remote)
    {
        IPAddress? inside = null;
        if (remote is not null)
        {
            if (!IsInside(remote)) return Text(remote);
            inside = remote;
        }
        foreach (var hop in (forwardedFor ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            // Azure appends the source port: "13.37.1.2:51234", "[2001:db8::1]:51234".
            if (!IPEndPoint.TryParse(hop, out var endPoint)) break;
            if (!IsInside(endPoint.Address)) return Text(endPoint.Address);
            if (inside is null || IPAddress.IsLoopback(inside)) inside = endPoint.Address;
        }
        return inside is null ? "unknown" : Text(inside);

        static string Text(IPAddress address) => (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    private static bool IsInside(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    public static string? Query(this HttpRequest request, string name) =>
        request.Query.TryGetValue(name, out var values) && values.Count > 0 ? values[0] : null;

    public static int QueryInt(this HttpRequest request, string name, int fallback) =>
        int.TryParse(request.Query(name), out var value) ? value : fallback;

    public static bool QueryBool(this HttpRequest request, string name)
    {
        var raw = request.Query(name);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return bool.TryParse(raw, out var b) ? b : raw is "1" or "yes" or "on";
    }

    public static DateTimeOffset? QueryDate(this HttpRequest request, string name) =>
        DateTimeOffset.TryParse(request.Query(name), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;

    /// <summary>
    /// Reads a JSON body of at most <paramref name="maxBytes"/> bytes: the value and the text it came from, or the failure
    /// to answer with (413 too large, 400 not JSON).
    /// </summary>
    public static async Task<(ApiOutcome<T> Body, string Raw)> ReadJsonAsync<T>(this HttpRequest request, int maxBytes, CancellationToken ct)
    {
        if (await request.ReadBodyAsync(maxBytes, ct) is not { } raw)
            return (ApiOutcome<T>.Failure(HttpStatusCode.RequestEntityTooLarge, ErrorCodes.PayloadTooLarge,
                $"The request body is too large; at most {(maxBytes >= 1024 * 1024 ? $"{maxBytes / (1024 * 1024)} MB" : $"{maxBytes / 1024} KB")} is accepted here."), string.Empty);
        return TryDeserialize<T>(raw, out var value, out var problem)
            ? (ApiOutcome<T>.Ok(value!), raw)
            : (ApiOutcome<T>.BadRequest(problem!), raw);
    }

    /// <summary>
    /// The body as text, or null when it is larger than <paramref name="maxBytes"/>. Content-Length only saves reading: it is
    /// absent on a chunked request, so the bytes are counted as they arrive and reading stops at the limit.
    /// </summary>
    internal static async Task<string?> ReadBodyAsync(this HttpRequest request, int maxBytes, CancellationToken ct)
    {
        if (request.ContentLength > maxBytes) return null;

        using var body = new MemoryStream();
        var buffer = new byte[Math.Min(maxBytes, 64 * 1024)];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > maxBytes) return null;
            body.Write(buffer, 0, read);
        }

        body.Position = 0;
        using var reader = new StreamReader(body, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    /// <summary>Deserialises the body; returns default and sets <paramref name="raw"/> when the JSON is malformed.</summary>
    public static bool TryDeserialize<T>(string raw, out T? value, out string? problem)
    {
        value = default;
        problem = null;
        if (string.IsNullOrWhiteSpace(raw)) { problem = "A JSON body is required."; return false; }
        try
        {
            value = JsonSerializer.Deserialize<T>(raw, CloudJson.Options);
            if (value is null) { problem = "A JSON body is required."; return false; }
            return true;
        }
        catch (JsonException ex)
        {
            problem = $"The JSON body could not be read: {ex.Message}";
            return false;
        }
    }

    public static IActionResult ToResult<T>(this ApiOutcome<T> outcome, HttpRequest request)
    {
        var response = request.HttpContext.Response;
        if (!string.IsNullOrEmpty(outcome.ETag)) response.Headers.ETag = $"\"{outcome.ETag}\"";
        if (outcome.RetryAfterSeconds is { } retryAfter) response.Headers.RetryAfter = retryAfter.ToString();

        if (outcome.Status == StatusCodes.Status304NotModified) return new StatusCodeResult(StatusCodes.Status304NotModified);
        if (outcome.Status == StatusCodes.Status204NoContent) return new NoContentResult();

        if (outcome.Error is { } error)
        {
            error.TraceId ??= request.TraceId();
            return Json(error, outcome.Status);
        }

        return outcome.Value is null ? new StatusCodeResult(outcome.Status) : Json(outcome.Value, outcome.Status);
    }

    public static IActionResult Error(this HttpRequest request, int status, string code, string message) =>
        Json(new ApiError { Code = code, Message = message, TraceId = request.TraceId() }, status);

    public static IActionResult BadRequest(this HttpRequest request, string message) =>
        request.Error(StatusCodes.Status400BadRequest, ErrorCodes.BadRequest, message);

    public static IActionResult Unauthorized(this HttpRequest request, string message, string scheme)
    {
        request.HttpContext.Response.Headers.WWWAuthenticate = scheme;
        return request.Error(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthorized, message);
    }

    private static IActionResult Json(object value, int status) => new ContentResult
    {
        Content = JsonSerializer.Serialize(value, value.GetType(), CloudJson.Options),
        ContentType = JsonContentType,
        StatusCode = status,
    };
}
