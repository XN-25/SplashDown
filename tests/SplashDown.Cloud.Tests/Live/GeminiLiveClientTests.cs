using System.Net.WebSockets;
using System.Text.Json;
using SplashDown.Cloud;
using SplashDown.Cloud.Live;

namespace SplashDown.Cloud.Tests.Live;

public class GeminiLiveClientTests
{
    private const string ApiKey = "sk-live-secret-never-log";

    private sealed class FakeLiveWebSocket : ILiveWebSocket
    {
        private readonly Queue<string?> _incoming = new();

        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Uri? ConnectedUri { get; private set; }
        public List<string> Sent { get; } = [];
        public WebSocketState State { get; set; } = WebSocketState.None;
        public WebSocketCloseStatus? CloseStatus { get; set; }
        public string? CloseStatusDescription { get; set; }
        public bool Closed { get; private set; }

        public void Enqueue(params string?[] messages)
        {
            foreach (var message in messages)
            {
                _incoming.Enqueue(message);
            }
        }

        public void SetRequestHeader(string name, string value) => Headers[name] = value;

        public Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            ConnectedUri = uri;
            State = WebSocketState.Open;
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            Sent.Add(text);
            return Task.CompletedTask;
        }

        public Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            return Task.FromResult(_incoming.Count > 0 ? _incoming.Dequeue() : null);
        }

        public Task CloseAsync(CancellationToken ct)
        {
            Closed = true;
            State = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static GeminiLiveClient CreateConnectedClient(
        FakeLiveWebSocket socket,
        RecordingRunLog runLog,
        GeminiLiveOptions? options = null)
    {
        socket.Enqueue("""{"setupComplete":{}}""");
        var client = new GeminiLiveClient(
            new FakeSecretStore(ApiKey),
            options,
            () => socket,
            runLog);
        client.ConnectAsync().GetAwaiter().GetResult();
        return client;
    }

    [Fact]
    public async Task Connect_MissingApiKey_FailsFastWithoutConnecting()
    {
        var created = false;
        var client = new GeminiLiveClient(
            new FakeSecretStore("   "),
            socketFactory: () =>
            {
                created = true;
                return new FakeLiveWebSocket();
            });

        var ex = await Assert.ThrowsAsync<CloudPlannerException>(() => client.ConnectAsync());

        Assert.Contains("API key is missing", ex.Message, StringComparison.Ordinal);
        Assert.False(created);
    }

    [Fact]
    public async Task Connect_SetsApiKeyHeader_NeverInUri_AndSendsValidAudioSetup()
    {
        var socket = new FakeLiveWebSocket();
        socket.Enqueue("""{"setupComplete":{}}""");
        var runLog = new RecordingRunLog();
        await using var client = new GeminiLiveClient(
            new FakeSecretStore(ApiKey),
            new GeminiLiveOptions
            {
                Model = "gemini-4-live",
                SystemInstruction = "Be brief.",
                Tools = [new LiveFunctionDeclaration("click", "Clicks", new { type = "object" })]
            },
            () => socket,
            runLog);

        await client.ConnectAsync();

        Assert.Equal(ApiKey, socket.Headers["x-goog-api-key"]);
        Assert.NotNull(socket.ConnectedUri);
        Assert.DoesNotContain(ApiKey, socket.ConnectedUri!.ToString(), StringComparison.Ordinal);
        Assert.Equal(GeminiLiveOptions.DefaultEndpoint, socket.ConnectedUri);

        using var setup = JsonDocument.Parse(Assert.Single(socket.Sent));
        var setupRoot = setup.RootElement.GetProperty("setup");
        Assert.Equal("models/gemini-4-live", setupRoot.GetProperty("model").GetString());
        var modalities = setupRoot
            .GetProperty("generationConfig")
            .GetProperty("responseModalities")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ToArray();
        Assert.Equal(["AUDIO"], modalities);
        Assert.False(setupRoot.GetProperty("generationConfig").TryGetProperty("thinkingConfig", out _));
        Assert.True(setupRoot.TryGetProperty("outputAudioTranscription", out _));
        Assert.Equal("Be brief.", setupRoot.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(
            "click",
            setupRoot.GetProperty("tools")[0].GetProperty("functionDeclarations")[0].GetProperty("name").GetString());
        Assert.DoesNotContain("\"TEXT\"", socket.Sent[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logging_NeverContainsApiKey()
    {
        var socket = new FakeLiveWebSocket();
        var runLog = new RecordingRunLog();
        await using var client = CreateConnectedClient(socket, runLog);

        Assert.NotEmpty(runLog.Lines);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("host=generativelanguage.googleapis.com", StringComparison.Ordinal) &&
                    line.Contains("model=gemini-4-live", StringComparison.Ordinal) &&
                    line.Contains("modalities=AUDIO", StringComparison.Ordinal));
        Assert.DoesNotContain(ApiKey, string.Join(Environment.NewLine, runLog.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_PrematureCloseBeforeSetupComplete_ThrowsWithCloseDetails_WithoutKey()
    {
        var socket = new FakeLiveWebSocket
        {
            CloseStatus = WebSocketCloseStatus.InvalidPayloadData,
            CloseStatusDescription = "bad setup"
        };
        socket.Enqueue((string?)null);
        var client = new GeminiLiveClient(
            new FakeSecretStore(ApiKey),
            socketFactory: () => socket);

        var ex = await Assert.ThrowsAsync<CloudPlannerException>(() => client.ConnectAsync());

        Assert.Contains("InvalidPayloadData", ex.Message, StringComparison.Ordinal);
        Assert.Contains("bad setup", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReceiveEvent_ParsesToolCall_ToolCallCancellation_OutputTranscript_AndGoAway()
    {
        var socket = new FakeLiveWebSocket();
        await using var client = CreateConnectedClient(socket, new RecordingRunLog());
        socket.Enqueue(
            """{"toolCall":{"functionCalls":[{"id":"call-1","name":"click","args":{"x":120,"y":240}}]}}""",
            """{"toolCallCancellation":{"ids":["call-1"]}}""",
            """{"serverContent":{"outputTranscription":{"text":"hello"},"modelTurn":{"parts":[{"text":"world"},{"inlineData":{"mimeType":"audio/pcm","data":"AAAA"}}]},"turnComplete":true,"interrupted":false,"interactionStatus":"ACTIVE"}}""",
            """{"goAway":{"timeLeft":"30s"}}""");

        var toolCall = Assert.IsType<LiveToolCallEvent>(await client.ReceiveEventAsync());
        var call = Assert.Single(toolCall.Calls);
        Assert.Equal("call-1", call.Id);
        Assert.Equal("click", call.Name);
        Assert.Equal(120, call.Args.GetProperty("x").GetInt32());

        var cancellation = Assert.IsType<LiveToolCallCancellationEvent>(await client.ReceiveEventAsync());
        Assert.Equal(["call-1"], cancellation.Ids);

        var content = Assert.IsType<LiveServerContentEvent>(await client.ReceiveEventAsync());
        Assert.Equal("hello", content.OutputTranscript);
        Assert.Equal("world", content.Text);
        Assert.True(content.HasAudioChunk);
        Assert.True(content.TurnComplete);
        Assert.False(content.Interrupted);
        Assert.Equal("ACTIVE", content.InteractionStatus);

        var goAway = Assert.IsType<LiveGoAwayEvent>(await client.ReceiveEventAsync());
        Assert.Equal("30s", goAway.TimeLeft);
    }

    [Fact]
    public async Task SendToolResponses_SerializesFunctionResponsesWithMatchingIdAndName()
    {
        var socket = new FakeLiveWebSocket();
        await using var client = CreateConnectedClient(socket, new RecordingRunLog());

        await client.SendToolResponsesAsync(
        [
            new LiveToolResult("call-1", "click", new { ok = true }),
            new LiveToolResult("call-2", "type", new { ok = false })
        ]);

        using var sent = JsonDocument.Parse(socket.Sent[^1]);
        var responses = sent.RootElement
            .GetProperty("toolResponse")
            .GetProperty("functionResponses");
        Assert.Equal(2, responses.GetArrayLength());
        Assert.Equal("call-1", responses[0].GetProperty("id").GetString());
        Assert.Equal("click", responses[0].GetProperty("name").GetString());
        Assert.True(responses[0].GetProperty("response").GetProperty("ok").GetBoolean());
        Assert.Equal("call-2", responses[1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task BuildSetupMessage_IncludesInputAudioTranscription_ByDefault()
    {
        var socket = new FakeLiveWebSocket();
        await using var client = CreateConnectedClient(socket, new RecordingRunLog());

        using var setup = JsonDocument.Parse(Assert.Single(socket.Sent));
        var root = setup.RootElement.GetProperty("setup");
        Assert.True(root.TryGetProperty("inputAudioTranscription", out _));
        Assert.True(root.TryGetProperty("outputAudioTranscription", out _));
    }

    [Fact]
    public async Task BuildAudioInputMessage_And_StreamEnd_SerializeExpectedRealtimeInput()
    {
        var socket = new FakeLiveWebSocket();
        var runLog = new RecordingRunLog();
        await using var client = CreateConnectedClient(socket, runLog);
        var pcm = new byte[] { 1, 2, 3, 4 };

        await client.SendAudioChunkAsync(pcm);

        using var audio = JsonDocument.Parse(socket.Sent[^1]);
        var input = audio.RootElement.GetProperty("realtimeInput").GetProperty("audio");
        Assert.Equal("audio/pcm;rate=16000", input.GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(pcm), input.GetProperty("data").GetString());

        await client.SendAudioStreamEndAsync();
        using var end = JsonDocument.Parse(socket.Sent[^1]);
        Assert.True(
            end.RootElement
                .GetProperty("realtimeInput")
                .GetProperty("audioStreamEnd")
                .GetBoolean());

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SendAudioChunkAsync(Array.Empty<byte>()));

        var logs = string.Join("\n", runLog.Lines);
        Assert.DoesNotContain(Convert.ToBase64String(pcm), logs, StringComparison.Ordinal);
        Assert.Contains(logs.Split('\n'), line => line.Contains("bytes=4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParseServerContent_ExtractsInputTranscript_And_AudioPcmBytes()
    {
        var socket = new FakeLiveWebSocket();
        await using var client = CreateConnectedClient(socket, new RecordingRunLog());
        socket.Enqueue(
            """{"serverContent":{"inputTranscription":{"text":"open notepad"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQIDBA=="}}]},"turnComplete":true}}""",
            """{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm","data":"not-base64!!"}}]}}}""");

        var content = Assert.IsType<LiveServerContentEvent>(await client.ReceiveEventAsync());
        Assert.Equal("open notepad", content.InputTranscript);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, content.AudioPcmBytes);

        var malformed = Assert.IsType<LiveServerContentEvent>(await client.ReceiveEventAsync());
        Assert.True(malformed.HasAudioChunk);
        Assert.Null(malformed.AudioPcmBytes);
    }

    [Fact]
    public async Task SendImageFrame_SerializesRealtimeInputVideoBase64_AndRejectsEmptyBytes()
    {
        var socket = new FakeLiveWebSocket();
        await using var client = CreateConnectedClient(socket, new RecordingRunLog());
        var image = new byte[] { 1, 2, 3, 4 };

        await client.SendImageFrameAsync(image, "image/png");

        using var sent = JsonDocument.Parse(socket.Sent[^1]);
        var video = sent.RootElement.GetProperty("realtimeInput").GetProperty("video");
        Assert.Equal("image/png", video.GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(image), video.GetProperty("data").GetString());

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SendImageFrameAsync(Array.Empty<byte>()));
    }
}
