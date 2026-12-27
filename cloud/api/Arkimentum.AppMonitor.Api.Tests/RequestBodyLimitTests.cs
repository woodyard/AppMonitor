using System.Net;
using System.Text;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Functions;
using Arkimentum.AppMonitor.Api.Security;
using Arkimentum.AppMonitor.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>An anonymous enrollment is counted before its body is read, and no body is read past its limit.</summary>
public sealed class RequestBodyLimitTests
{
    [Fact]
    public async Task Malformed_and_oversized_enrollments_use_up_the_addresss_budget()
    {
        using var harness = new TestHarness(new ServerOptions { EnrollLimitPerIp = 3 });
        var functions = new DeviceFunctions(harness.Devices, harness.Authenticator);

        AssertError(await functions.EnrollAsync(Request("{ not json"), default), 400, ErrorCodes.BadRequest);
        AssertError(await functions.EnrollAsync(Request(""), default), 400, ErrorCodes.BadRequest);
        AssertError(await functions.EnrollAsync(Request(new string(' ', HttpHelpers.MaxEnrollBytes + 1)), default), 413, ErrorCodes.PayloadTooLarge);

        // The next one is refused without a look at its body.
        var body = new CountingStream(100);
        var request = Request(body);
        AssertError(await functions.EnrollAsync(request, default), 429, ErrorCodes.RateLimited);
        Assert.Equal(0, body.BytesRead);
        Assert.False(string.IsNullOrEmpty(request.HttpContext.Response.Headers.RetryAfter));

        // Another address is not affected.
        AssertError(await functions.EnrollAsync(Request("{}", "198.51.100.9"), default), 400, ErrorCodes.BadRequest);
    }

    [Fact]
    public async Task A_good_enrollment_counts_once()
    {
        using var harness = new TestHarness(new ServerOptions { EnrollLimitPerIp = 2 });
        var (organization, key) = await harness.SeedOrganizationAsync();
        var functions = new DeviceFunctions(harness.Devices, harness.Authenticator);
        string Json(string guid) => System.Text.Json.JsonSerializer.Serialize(new EnrollRequest
        {
            OrganizationId = organization.Id, EnrollmentKey = key, DeviceName = "PC", MachineGuid = guid,
        }, CloudJson.Options);

        Assert.Equal(200, Assert.IsType<ContentResult>(await functions.EnrollAsync(Request(Json("a")), default)).StatusCode);
        Assert.Equal(200, Assert.IsType<ContentResult>(await functions.EnrollAsync(Request(Json("b")), default)).StatusCode);
        Assert.Equal(429, Assert.IsType<ContentResult>(await functions.EnrollAsync(Request(Json("c")), default)).StatusCode);
    }

    [Fact]
    public void The_longest_possible_enrollment_fits()
    {
        // Every field at the length the API keeps (or a little more), each character escaped to six bytes.
        string Long(int length) => new('\u00e6', length);
        var json = System.Text.Json.JsonSerializer.Serialize(new EnrollRequest
        {
            OrganizationId = Guid.NewGuid(), EnrollmentKey = Secrets.NewEnrollmentKey(), DeviceName = Long(256), MachineGuid = Long(64),
            EntraTenantId = Long(64), EntraDeviceId = Long(64), OsVersion = Long(128), AgentVersion = Long(64),
        });
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 3000, HttpHelpers.MaxEnrollBytes);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    [InlineData(5_000_000, false)]
    public async Task Without_a_content_length_the_bytes_are_counted_while_reading(int length, bool accepted)
    {
        var body = new CountingStream(length);
        var read = await Request(body).ReadBodyAsync(1000, default);
        Assert.Equal(accepted, read is not null);
        Assert.True(body.BytesRead <= 2000);
        if (accepted) Assert.Equal(length, read!.Length);
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_is_refused_unread()
    {
        var body = new CountingStream(5000);
        var request = Request(body);
        request.ContentLength = 5000;
        Assert.Null(await request.ReadBodyAsync(1000, default));
        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task Text_arrives_as_it_was_sent()
    {
        var text = string.Concat(Enumerable.Repeat("æøå€😀", 20_000)); // longer than one read, characters across its edge
        Assert.Equal(text, await Request(text).ReadBodyAsync(HttpHelpers.MaxAdminBytes, default));
        Assert.Equal("{}", await Request("\uFEFF{}").ReadBodyAsync(1000, default));
    }

    [Fact]
    public async Task The_refusal_names_the_limit()
    {
        var (body, _) = await Request(new CountingStream(HttpHelpers.MaxReportBytes + 1)).ReadJsonAsync<DeviceReport>(HttpHelpers.MaxReportBytes, default);
        Assert.Equal(413, body.Status);
        Assert.Contains("16 MB", body.Error!.Message);
    }

    private static HttpRequest Request(string body, string address = "203.0.113.5") => Request(new MemoryStream(Encoding.UTF8.GetBytes(body)), address);

    private static HttpRequest Request(Stream body, string address = "203.0.113.5")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        context.Request.Method = "POST";
        context.Request.Body = body;
        return context.Request;
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal(status, content.StatusCode);
        Assert.Contains($"\"{code}\"", content.Content);
    }

    /// <summary>A body of spaces that says how much of it was read.</summary>
    private sealed class CountingStream(int length) : Stream
    {
        public int BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, length - BytesRead);
            buffer.AsSpan(offset, read).Fill((byte)' ');
            BytesRead += read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
