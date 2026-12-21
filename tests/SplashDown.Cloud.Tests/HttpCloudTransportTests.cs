using System.Net;
using System.Text;

namespace SplashDown.Cloud.Tests;

public class HttpCloudTransportTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StubHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static ProviderHttpRequest Request()
    {
        return new ProviderHttpRequest(
            "gemini",
            new Uri("https://example.test/v1/models/test:generateContent"),
            "{}",
            new Dictionary<string, string>());
    }

    private static HttpCloudTransport Transport(HttpStatusCode status)
    {
        return new HttpCloudTransport(new HttpClient(new StubHandler(status, "{}")));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task ClientErrors_ThrowNonRetryableHttpException(int status)
    {
        var ex = await Assert.ThrowsAsync<CloudPlannerHttpException>(
            () => Transport((HttpStatusCode)status).SendAsync(Request(), CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.False(ex.IsRetryable);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public async Task ServerErrors_ThrowRetryableHttpException(int status)
    {
        var ex = await Assert.ThrowsAsync<CloudPlannerHttpException>(
            () => Transport((HttpStatusCode)status).SendAsync(Request(), CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.True(ex.IsRetryable);
    }

    [Fact]
    public async Task TooManyRequests_ThrowsRateLimitException()
    {
        await Assert.ThrowsAsync<CloudPlannerRateLimitException>(
            () => Transport(HttpStatusCode.TooManyRequests)
                .SendAsync(Request(), CancellationToken.None));
    }
}
