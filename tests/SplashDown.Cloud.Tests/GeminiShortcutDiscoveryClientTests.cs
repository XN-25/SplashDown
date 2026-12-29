using System.Text.Json;
using System.Net;
using System.Net.Http;
using SplashDown.Cloud.Adapters;

namespace SplashDown.Cloud.Tests;

public sealed class GeminiShortcutDiscoveryClientTests
{
    private const string GeminiResponse =
        """{"candidates":[{"content":{"parts":[{"text":"{\"Save\":\"ctrl+s\",\"Find\":\"ctrl+f\"}"}]}}]}""";

    private sealed class RecordingHandler(HttpStatusCode statusCode, string responseText) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        public string? ApiKey { get; private set; }
        public Uri? RequestUri { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            RequestUri = request.RequestUri;
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKey = request.Headers.GetValues("x-goog-api-key").Single();
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseText)
            };
        }
    }

    [Fact]
    public async Task DiscoverAsync_SendsLightweightJsonRequest_AndParsesFlatMap()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, GeminiResponse);
        using var httpClient = new HttpClient(handler);
        var client = new GeminiShortcutDiscoveryClient(httpClient, new FakeSecretStore("gemini-key"));

        var shortcuts = await client.DiscoverAsync("notepad.exe");

        Assert.Equal("ctrl+s", shortcuts["Save"]);
        Assert.Equal("ctrl+f", shortcuts["Find"]);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent", handler.RequestUri!.AbsoluteUri);
        Assert.Equal("gemini-key", handler.ApiKey);
        using var document = JsonDocument.Parse(handler.RequestBody!);
        var root = document.RootElement;
        Assert.Equal("application/json", root.GetProperty("generationConfig").GetProperty("responseMimeType").GetString());
        Assert.Equal(256, root.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("low", root.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.False(root.GetProperty("generationConfig").TryGetProperty("responseSchema", out _));
        Assert.Equal(
            GeminiShortcutDiscoveryClient.SystemInstruction,
            root.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("not json")]
    public async Task DiscoverAsync_InvalidOrMalformedResponse_ReturnsEmpty(string response)
    {
        using var httpClient = new HttpClient(new RecordingHandler(HttpStatusCode.OK, response));
        var client = new GeminiShortcutDiscoveryClient(httpClient, new FakeSecretStore("gemini-key"));

        Assert.Empty(await client.DiscoverAsync("notepad"));
    }

    [Fact]
    public async Task DiscoverAsync_FencedJson_IgnoresMalformedEntries()
    {
        using var httpClient = new HttpClient(
            new RecordingHandler(HttpStatusCode.OK, "```json\n{\"Save\":\"ctrl+s\",\"Skip\":3}\n```"));
        var client = new GeminiShortcutDiscoveryClient(httpClient, new FakeSecretStore("gemini-key"));

        var shortcuts = await client.DiscoverAsync("notepad");

        Assert.Equal("ctrl+s", shortcuts["Save"]);
        Assert.False(shortcuts.ContainsKey("Skip"));
    }

    [Fact]
    public async Task DiscoverAsync_RateLimited_ReturnsEmpty()
    {
        var handler = new RecordingHandler(HttpStatusCode.TooManyRequests, "rate limited");
        using var httpClient = new HttpClient(handler);
        var client = new GeminiShortcutDiscoveryClient(httpClient, new FakeSecretStore("gemini-key"));

        Assert.Empty(await client.DiscoverAsync("notepad"));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task DiscoverAsync_MissingKey_ReturnsEmptyWithoutRequest()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, GeminiResponse);
        using var httpClient = new HttpClient(handler);
        var client = new GeminiShortcutDiscoveryClient(httpClient, new FakeSecretStore("  "));

        Assert.Empty(await client.DiscoverAsync("notepad"));
        Assert.Equal(0, handler.Calls);
    }
}
