using System.Net;
using System.Text;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Service.Cloud;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>Which answers mean "this device credential is not valid", and how long the server's Retry-After is honoured.</summary>
public sealed class CloudClientAnswerTests
{
    [Theory]
    [InlineData(401, """{"code":"unauthorized","message":"A valid device credential is required."}""", "application/json", true)]
    [InlineData(401, """{"code":"invalid_enrollment_key","message":"no"}""", "application/json", false)]
    [InlineData(401, "", "application/json", false)]
    [InlineData(401, "<html>Sign in to the guest network</html>", "text/html", false)]
    [InlineData(403, "<html>Web app is stopped</html>", "text/html", false)]
    [InlineData(403, """{"code":"organization_inactive","message":"no"}""", "application/json", false)]
    [InlineData(403, """{"code":"unauthorized","message":"no"}""", "application/json", false)]
    [InlineData(407, "", "text/plain", false)]
    [InlineData(500, """{"code":"internal_error","message":"no"}""", "application/json", false)]
    public async Task Only_the_APIs_own_401_is_about_the_credential(int status, string body, string contentType, bool expected)
    {
        var ex = await FailureAsync(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, contentType) });
        Assert.Equal(status, (int)ex.Status!);
        Assert.Equal(expected, ex.IsUnauthorized);
    }

    [Fact]
    public async Task Retry_After_is_passed_on()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("""{"code":"rate_limited","message":"later"}""", Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("Retry-After", "420");
        Assert.Equal(TimeSpan.FromSeconds(420), (await FailureAsync(response)).RetryAfter);
        Assert.Null((await FailureAsync(new HttpResponseMessage(HttpStatusCode.TooManyRequests))).RetryAfter);
    }

    [Fact]
    public void The_wait_grows_and_is_at_least_what_the_server_asked_for()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), CloudSyncService.BackoffDelay(1, null));
        Assert.Equal(TimeSpan.FromMinutes(2), CloudSyncService.BackoffDelay(3, null));
        Assert.Equal(TimeSpan.FromHours(1), CloudSyncService.BackoffDelay(50, null));
        Assert.Equal(TimeSpan.FromMinutes(7), CloudSyncService.BackoffDelay(1, TimeSpan.FromMinutes(7)));
        Assert.Equal(TimeSpan.FromMinutes(2), CloudSyncService.BackoffDelay(3, TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromHours(1), CloudSyncService.BackoffDelay(1, TimeSpan.FromDays(3)));
    }

    private static async Task<CloudException> FailureAsync(HttpResponseMessage response)
    {
        using var client = new CloudClient(NullLogger<CloudClient>.Instance, "https://api.example", handler: new Answer(response));
        var credential = new DeviceCredential { OrganizationId = Guid.NewGuid(), DeviceId = Guid.NewGuid(), DeviceKey = "k", ServerUrl = "https://api.example" };
        return await Assert.ThrowsAsync<CloudException>(() => client.GetConfigAsync(credential, null, default));
    }

    private sealed class Answer(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(response);
    }
}
