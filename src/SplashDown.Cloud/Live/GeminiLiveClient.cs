using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Live;

/// <summary>
/// Gemini 4 Live (BidiGenerateContent) client over <see cref="ILiveWebSocket"/>.
/// The API key is sent only in the <c>x-goog-api-key</c> header and is never
/// logged. Audio/image payloads are never logged either.
/// </summary>
public sealed class GeminiLiveClient : ILiveSession, IAsyncDisposable
{
    private readonly ISecretStore _secretStore;
    private readonly GeminiLiveOptions _options;
    private readonly Func<ILiveWebSocket> _socketFactory;
    private readonly IRunLogSink? _runLog;
    private ILiveWebSocket? _socket;
    private bool _connected;

    public GeminiLiveClient(
        ISecretStore secretStore,
        GeminiLiveOptions? options = null,
        Func<ILiveWebSocket>? socketFactory = null,
        IRunLogSink? runLog = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _options = options ?? new GeminiLiveOptions();
        _socketFactory = socketFactory ?? (() => new ClientWebSocketTransport());
        _runLog = runLog;
    }

    public bool IsConnected => _connected;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        var apiKey = _secretStore.GetApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new CloudPlannerException("Gemini API key is missing.");
        }

        var key = apiKey.Trim();
        _runLog?.RegisterSecret(key);

        _socket = _socketFactory();
        _socket.SetRequestHeader("x-goog-api-key", key);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.ConnectTimeout);
        try
        {
            await _socket.ConnectAsync(_options.Endpoint, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CloudPlannerException(
                $"Gemini Live connection timed out after {_options.ConnectTimeout.TotalSeconds:0}s.");
        }

        _runLog?.Log(
            "live",
            $"host={_options.Endpoint.Host} model={_options.Model} " +
            $"modalities={string.Join(',', _options.ResponseModalities)}");

        await _socket
            .SendTextAsync(GeminiLiveProtocol.BuildSetupMessage(_options), ct)
            .ConfigureAwait(false);

        while (true)
        {
            var message = await _socket.ReceiveTextAsync(ct).ConfigureAwait(false);
            if (message is null)
            {
                throw ClosedBeforeSetup();
            }

            if (GeminiLiveProtocol.ParseServerEvent(message) is LiveSetupComplete)
            {
                _connected = true;
                return;
            }
        }
    }

    public Task SendClientTextAsync(
        string text,
        bool turnComplete = true,
        CancellationToken ct = default)
    {
        return SendAsync(GeminiLiveProtocol.BuildClientTextMessage(text, turnComplete), ct);
    }

    public Task SendRealtimeTextAsync(string text, CancellationToken ct = default)
    {
        return SendAsync(GeminiLiveProtocol.BuildRealtimeTextMessage(text), ct);
    }

    public Task SendImageFrameAsync(
        byte[] imageBytes,
        string mimeType = "image/jpeg",
        CancellationToken ct = default)
    {
        return SendAsync(GeminiLiveProtocol.BuildVideoFrameMessage(imageBytes, mimeType), ct);
    }

    public Task SendAudioChunkAsync(
        byte[] pcmBytes,
        string mimeType = "audio/pcm;rate=16000",
        CancellationToken ct = default)
    {
        // Byte length only: never log the PCM bytes or their base64 form.
        _runLog?.Log("live", $"audio-input bytes={pcmBytes?.Length ?? 0} mime={mimeType}");
        return SendAsync(GeminiLiveProtocol.BuildAudioInputMessage(pcmBytes!, mimeType), ct);
    }

    public Task SendAudioStreamEndAsync(CancellationToken ct = default)
    {
        _runLog?.Log("live", "audio-input stream-end");
        return SendAsync(GeminiLiveProtocol.BuildAudioStreamEndMessage(), ct);
    }

    public Task SendToolResponsesAsync(
        IEnumerable<LiveToolResult> results,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        return SendAsync(GeminiLiveProtocol.BuildToolResponseMessage(results), ct);
    }

    public async Task<LiveServerEvent?> ReceiveEventAsync(CancellationToken ct = default)
    {
        if (_socket is null)
        {
            return null;
        }

        var message = await _socket.ReceiveTextAsync(ct).ConfigureAwait(false);
        return message is null ? null : GeminiLiveProtocol.ParseServerEvent(message);
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        _connected = false;
        if (_socket is null)
        {
            return;
        }

        await _socket.CloseAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch
        {
            // Disposal is best-effort.
        }

        if (_socket is not null)
        {
            await _socket.DisposeAsync().ConfigureAwait(false);
            _socket = null;
        }

        _connected = false;
    }

    private async Task SendAsync(string message, CancellationToken ct)
    {
        if (_socket is null || !_connected)
        {
            throw new InvalidOperationException("Gemini Live is not connected.");
        }

        await _socket.SendTextAsync(message, ct).ConfigureAwait(false);
    }

    private CloudPlannerException ClosedBeforeSetup()
    {
        var status = _socket?.CloseStatus?.ToString() ?? "unknown";
        var description = _socket?.CloseStatusDescription ?? string.Empty;
        return new CloudPlannerException(
            $"Gemini Live closed before setup completed " +
            $"(status={status}, description=\"{description}\").");
    }
}

/// <summary>Creates Live sessions bound to the saved Gemini key and run log.</summary>
public sealed class GeminiLiveSessionFactory : IGeminiLiveSessionFactory
{
    private readonly ISecretStore _secretStore;
    private readonly IRunLogSink? _runLog;
    private readonly Func<ILiveWebSocket>? _socketFactory;

    public GeminiLiveSessionFactory(
        ISecretStore secretStore,
        IRunLogSink? runLog = null,
        Func<ILiveWebSocket>? socketFactory = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _runLog = runLog;
        _socketFactory = socketFactory;
    }

    public ILiveSession Create(GeminiLiveOptions options)
    {
        return new GeminiLiveClient(_secretStore, options, _socketFactory, _runLog);
    }
}
