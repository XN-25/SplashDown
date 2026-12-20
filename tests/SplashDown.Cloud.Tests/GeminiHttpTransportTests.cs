using System.Net;
using System.Text;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests;

public class GeminiHttpTransportTests
{
    private const string ExpectedModelText =
        """{"actionType":"noop","target":"","parameters":{}}""";

    private const string SuccessEnvelope =
        """{"candidates":[{"content":{"parts":[{"text":"{\"actionType\":\"noop\",\"target\":\"\",\"parameters\":{}}"}]}}]}""";

    [Fact]
    public async Task SendAsync_ReadsApiKeyAtCallTime_AndUsesConfiguredEndpointAndModel()
    {
        var secretStore = new FakeSecretStore("first-key");
        var handler = new MockHttpMessageHandler(_ => CreateJsonResponse(HttpStatusCode.OK, SuccessEnvelope));
        using var httpClient = new HttpClient(handler);
        var settings = new GeminiSettings
        {
            Endpoint = "https://example.test/v1beta/models/",
            Model = "custom-model"
        };
        var transport = new GeminiHttpTransport(httpClient, secretStore, settings);

        var firstResult = await transport.SendAsync("""{"contents":[]}""", CancellationToken.None);
        secretStore.SetKey("second-key");
        var secondResult = await transport.SendAsync(
            """{"contents":[{"role":"user"}]}""",
            CancellationToken.None);

        Assert.Equal(ExpectedModelText, firstResult);
        Assert.Equal(ExpectedModelText, secondResult);
        Assert.Equal(2, secretStore.ReadCount);
        Assert.Equal(
            "https://example.test/v1beta/models/custom-model:generateContent?key=first-key",
            handler.RequestUris[0]);
        Assert.Equal(
            "https://example.test/v1beta/models/custom-model:generateContent?key=second-key",
            handler.RequestUris[1]);
        Assert.DoesNotContain("first-key", handler.RequestBodies[0]);
        Assert.DoesNotContain("second-key", handler.RequestBodies[1]);
        Assert.All(handler.ContentTypes, contentType => Assert.Equal("application/json", contentType));
    }

    [Fact]
    public async Task SendAsync_NonSuccessStatus_ThrowsCloudPlannerException()
    {
        var secretStore = new FakeSecretStore("test-key");
        var handler = new MockHttpMessageHandler(
            _ => CreateJsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"quota"}}"""));
        using var httpClient = new HttpClient(handler);
        var transport = new GeminiHttpTransport(httpClient, secretStore);

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => transport.SendAsync("{}", CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_MissingApiKey_ThrowsWithoutSendingRequest()
    {
        var secretStore = new FakeSecretStore("   ");
        var handler = new MockHttpMessageHandler(_ => CreateJsonResponse(HttpStatusCode.OK, SuccessEnvelope));
        using var httpClient = new HttpClient(handler);
        var transport = new GeminiHttpTransport(httpClient, secretStore);

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => transport.SendAsync("{}", CancellationToken.None));
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task SendAsync_ResponseWithoutModelText_ThrowsCloudPlannerException()
    {
        var secretStore = new FakeSecretStore("test-key");
        var handler = new MockHttpMessageHandler(
            _ => CreateJsonResponse(HttpStatusCode.OK, """{"candidates":[]}"""));
        using var httpClient = new HttpClient(handler);
        var transport = new GeminiHttpTransport(httpClient, secretStore);

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => transport.SendAsync("{}", CancellationToken.None));
    }

    private static HttpResponseMessage CreateJsonResponse(HttpStatusCode statusCode, string content)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private string _apiKey;

        public FakeSecretStore(string apiKey)
        {
            _apiKey = apiKey;
        }

        public int ReadCount { get; private set; }

        public void SetKey(string apiKey)
        {
            _apiKey = apiKey;
        }

        public string GetApiKey()
        {
            ReadCount++;
            return _apiKey;
        }
    }

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> RequestUris { get; } = [];
        public List<string> RequestBodies { get; } = [];
        public List<string?> ContentTypes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri?.AbsoluteUri ?? string.Empty);
            ContentTypes.Add(request.Content?.Headers.ContentType?.MediaType);
            RequestBodies.Add(
                request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken));
            return _responder(request);
        }
    }
}
