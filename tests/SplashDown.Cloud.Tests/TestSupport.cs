using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

internal static class TestSupport
{
    public static readonly ProviderEndpoint GeminiEndpoint =
        new("gemini", "test-gemini", "https://generativelanguage.googleapis.com/v1beta/models");

    public static readonly ProviderEndpoint OpenRouterEndpoint =
        new("openrouter", "test/openrouter-model", "https://openrouter.ai/api/v1");

    public static readonly ProviderEndpoint NemotronEndpoint =
        new("nemotron", "test/nemotron-model", "https://integrate.api.nvidia.com/v1");

    public static readonly ProviderEndpoint GroqEndpoint =
        new("groq", EndpointPairing.GroqModel, "https://api.groq.com/openai/v1");

    public static readonly byte[] ScreenshotBytes =
        [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];

    public static readonly byte[] VideoBytes =
        [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF, 0x10, 0x32, 0x54, 0x76];

    public const string PlanJson =
        """{"intents":[{"actionType":"click_element","target":"btn-submit","parameters":{"reason":"user requested"}}]}""";

    public static List<UIElement> Grounding()
    {
        return
        [
            new UIElement
            {
                Id = "btn-submit",
                Name = "Submit",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 30 }
            }
        ];
    }

    public static PlannerRequest Request(byte[]? video = null)
    {
        return new PlannerRequest(
            "Click the submit button",
            Grounding(),
            [ScreenshotBytes],
            video);
    }

    public static string OpenAiToolCallResponse(string arguments)
    {
        return JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                function = new
                                {
                                    name = "splashdown_plan",
                                    arguments
                                }
                            }
                        }
                    }
                }
            }
        });
    }

    public static string OpenAiContentResponse(string content)
    {
        return JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content }
                }
            }
        });
    }
}

internal sealed class RecordingTransport : ICloudTransport
{
    private readonly string? _response;
    private readonly Exception? _exception;

    public RecordingTransport(string response)
    {
        _response = response;
    }

    public RecordingTransport(Exception exception)
    {
        _exception = exception;
    }

    public List<ProviderHttpRequest> Requests { get; } = [];

    public int CallCount => Requests.Count;

    public ProviderHttpRequest? LastRequest => Requests.Count > 0 ? Requests[^1] : null;

    public string? LastRequestBody => LastRequest?.Body;

    public Task<string> SendAsync(string requestBody, CancellationToken ct)
    {
        throw new InvalidOperationException("Adapters must send routed provider requests.");
    }

    public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
    {
        Requests.Add(request);

        return _exception is not null
            ? Task.FromException<string>(_exception)
            : Task.FromResult(_response!);
    }
}

internal sealed class FakeSecretStore : ISecretStore
{
    private string _apiKey;

    public FakeSecretStore(string apiKey = "test-key")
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

internal sealed class FakeProviderAdapter : IProviderAdapter, IProviderModel
{
    private readonly Func<PlannerRequest, PlannerResponse>? _handler;
    private readonly Exception? _exception;

    private FakeProviderAdapter(
        string providerId,
        ProviderCapabilities capabilities,
        Func<PlannerRequest, PlannerResponse>? handler,
        Exception? exception)
    {
        ProviderId = providerId;
        Capabilities = capabilities;
        _handler = handler;
        _exception = exception;
    }

    public string ProviderId { get; }

    public string Model => string.Equals(ProviderId, "groq", StringComparison.OrdinalIgnoreCase)
        ? EndpointPairing.GroqModel
        : ProviderId + "-model";

    public ProviderCapabilities Capabilities { get; }

    public int CallCount { get; private set; }

    public List<PlannerRequest> Requests { get; } = [];

    public static FakeProviderAdapter Success(string providerId, string target = "btn-submit")
    {
        return new FakeProviderAdapter(
            providerId,
            CapabilitiesFor(providerId),
            _ => new PlannerResponse(
                new[]
                {
                    new ActionIntent
                    {
                        ActionType = "click_element",
                        Target = target,
                        Parameters = new Dictionary<string, string>()
                    }
                },
                false,
                null),
            null);
    }

    public static FakeProviderAdapter Failure(string providerId, Exception exception)
    {
        return new FakeProviderAdapter(providerId, CapabilitiesFor(providerId), null, exception);
    }

    public static FakeProviderAdapter Capture(
        string providerId,
        Func<PlannerRequest, PlannerResponse> handler)
    {
        return new FakeProviderAdapter(providerId, CapabilitiesFor(providerId), handler, null);
    }

    public Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct)
    {
        CallCount++;
        Requests.Add(request);

        return _exception is not null
            ? Task.FromException<PlannerResponse>(_exception)
            : Task.FromResult(_handler!(request));
    }

    private static ProviderCapabilities CapabilitiesFor(string providerId)
    {
        if (string.Equals(providerId, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderCapabilities(true, true, false, true, true, true);
        }

        if (string.Equals(providerId, "groq", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderCapabilities(false, false, false, true, true);
        }

        return new ProviderCapabilities(true, false, false, true, true);
    }
}

internal sealed class RecordingRunLog : IRunLogSink
{
    public List<string> Lines { get; } = [];

    public string? LastRawResponse => null;

    public string? LastError => null;

    public void RegisterSecret(string? secret)
    {
    }

    public void Log(string phase, string message)
    {
        Lines.Add($"[{phase}] {message}");
    }

    public void LogException(string phase, Exception exception, string? context = null)
    {
        Lines.Add($"[{phase}] exception: {exception.GetType().Name}: {exception.Message} ({context})");
    }

    public void LogRawResponse(string provider, string model, string? rawText)
    {
        Lines.Add($"[response] provider={provider} model={model} raw={rawText}");
    }

    public string ReadTail(int maxLines = 50)
    {
        var start = Math.Max(0, Lines.Count - maxLines);
        return string.Join(Environment.NewLine, Lines.Skip(start));
    }
}
