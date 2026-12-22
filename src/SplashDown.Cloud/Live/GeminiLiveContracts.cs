using System.Text.Json;

namespace SplashDown.Cloud.Live;

public sealed record LiveFunctionDeclaration(
    string Name,
    string Description,
    object? ParametersSchema = null);

public sealed record LiveToolCall(
    string Id,
    string Name,
    JsonElement Args);

public sealed record LiveToolResult(
    string Id,
    string Name,
    object Response);

public sealed class GeminiLiveOptions
{
    public const string DefaultModel = "gemini-4-live";

    public static readonly Uri DefaultEndpoint = new(
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");

    public string Model { get; init; } = DefaultModel;

    public Uri Endpoint { get; init; } = DefaultEndpoint;

    public string? SystemInstruction { get; init; }

    public IReadOnlyList<LiveFunctionDeclaration> Tools { get; init; } =
        Array.Empty<LiveFunctionDeclaration>();

    /// <summary>
    /// Response modalities. gemini-4-live closes with 1007 if "TEXT" is sent,
    /// so the default is audio only.
    /// </summary>
    public IReadOnlyList<string> ResponseModalities { get; init; } = new[] { "AUDIO" };

    public bool EnableOutputTranscription { get; init; } = true;

    public bool EnableInputTranscription { get; init; } = true;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

public abstract record LiveServerEvent;
public sealed record LiveSetupComplete() : LiveServerEvent;

public sealed record LiveToolCallEvent(IReadOnlyList<LiveToolCall> Calls) : LiveServerEvent;

public sealed record LiveToolCallCancellationEvent(IReadOnlyList<string> Ids) : LiveServerEvent;

public sealed record LiveServerContentEvent(
    string? OutputTranscript,
    string? Text,
    bool HasAudioChunk,
    bool TurnComplete,
    bool Interrupted,
    string? InteractionStatus,
    string? InputTranscript = null,
    byte[]? AudioPcmBytes = null) : LiveServerEvent;

public sealed record LiveGoAwayEvent(string? TimeLeft) : LiveServerEvent;

public sealed record LiveUnknownEvent(string RawJson) : LiveServerEvent;

/// <summary>
/// A bidirectional Live session. Implementations own their transport and must
/// never expose credentials in URIs or logs.
/// </summary>
public interface ILiveSession : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken ct = default);

    Task SendClientTextAsync(string text, bool turnComplete = true, CancellationToken ct = default);

    Task SendRealtimeTextAsync(string text, CancellationToken ct = default);

    Task SendImageFrameAsync(byte[] imageBytes, string mimeType = "image/jpeg", CancellationToken ct = default);

    Task SendAudioChunkAsync(
        byte[] pcmBytes,
        string mimeType = "audio/pcm;rate=16000",
        CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    Task SendAudioStreamEndAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    Task SendToolResponsesAsync(IEnumerable<LiveToolResult> results, CancellationToken ct = default);

    Task<LiveServerEvent?> ReceiveEventAsync(CancellationToken ct = default);

    Task CloseAsync(CancellationToken ct = default);
}

public interface IGeminiLiveSessionFactory
{
    ILiveSession Create(GeminiLiveOptions options);
}
