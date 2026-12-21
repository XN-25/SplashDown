using System.Diagnostics;
using System.Net.Http;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Safety;
using SplashDown.Screen;
using SplashDown.SettleWatcher;

namespace SplashDown.App;

/// <summary>
/// Composition root for the orchestrator. Builds the production dependency
/// graph against the real HUD window and degrades to a safe no-op planner when
/// no cloud provider API key is configured yet.
/// </summary>
public static class OrchestratorBootstrapper
{
    private const string GenericApiKeyEnv = "SPLASHDOWN_API_KEY";
    private const string GeminiApiKeyEnv = "GEMINI_API_KEY";
    private const string OpenRouterApiKeyEnv = "OPENROUTER_API_KEY";
    private const string NemotronApiKeyEnv = "NEMOTRON_API_KEY";
    private const string NvidiaApiKeyEnv = "NVIDIA_API_KEY";

    /// <summary>
    /// Creates the configured orchestrator ready for <c>StartAsync</c>.
    /// </summary>
    /// <param name="hudWindow">Real HUD window created by App.OnLaunched.</param>
    /// <param name="apiKey">
    /// Optional explicit key (treated as Gemini). When omitted, provider keys
    /// are read from environment variables. No key is read from disk.
    /// </param>
    public static IOrchestrator Boot(HudWindow hudWindow, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(hudWindow);

        var exclusion = new ExclusionList();
        var windowProvider = new Win32WindowProvider(exclusion);

        // TODO(S-008c follow-up): Inject a real OCR processor when one lands;
        // UIA grounding still works with this no-op fallback.
        var ocrProcessor = new NoopOcrProcessor();
        var groundingService = new GroundingService(
            windowProvider,
            new Win32UiaSource(),
            ocrProcessor,
            exclusion);
        var grounding = new ScreenGroundingServiceAdapter(groundingService);

        var planner = CreatePlanner(apiKey);
        var safetyPolicy = new SafetyPolicy();

        // TODO(S-008b follow-up): Inject production bridge implementations as
        // they become available; the default executor remains safe-fail closed.
        var executor = new ActionExecutor(new DefaultProcessLauncher());

        // TODO(S-004 follow-up): Replace the placeholder frame source with real
        // target-window sampling when available.
        var settleWatcher = new SplashDown.SettleWatcher.SettleWatcher(new NoopFrameSource());
        var verification = new SettleVerificationService();
        var hud = new HudOrchestratorAdapter(hudWindow);

        return new Orchestrator(
            hud,
            grounding,
            planner,
            safetyPolicy,
            executor,
            settleWatcher,
            verification,
            windowProvider,
            exclusion);
    }

    private static ICloudPlanner CreatePlanner(string? explicitApiKey)
    {
        var geminiKey = FirstNonEmpty(
            explicitApiKey,
            Environment.GetEnvironmentVariable(GenericApiKeyEnv),
            Environment.GetEnvironmentVariable(GeminiApiKeyEnv));
        var openRouterKey = FirstNonEmpty(Environment.GetEnvironmentVariable(OpenRouterApiKeyEnv));
        var nemotronKey = FirstNonEmpty(
            Environment.GetEnvironmentVariable(NemotronApiKeyEnv),
            Environment.GetEnvironmentVariable(NvidiaApiKeyEnv));

        if (geminiKey is null && openRouterKey is null && nemotronKey is null)
        {
            Debug.WriteLine(
                "SplashDown: no cloud API key configured; using safe no-op planner. " +
                "Configure a key in settings (S-010).");

            // TODO(S-010): Replace FakePlanner with real CloudPlanner once S-010
            // settings window provides API key entry.
            // (NoApiKeyPlanner is the local placeholder used while no key is set.)
            return new NoApiKeyPlanner();
        }

        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        var transport = new HttpCloudTransport(httpClient);
        var adapters = new List<IProviderAdapter>();

        if (geminiKey is not null)
        {
            adapters.Add(new GeminiProviderAdapter(
                transport,
                ProviderConfig.Default.Get("gemini"),
                new StaticSecretStore(geminiKey)));
        }

        if (openRouterKey is not null)
        {
            adapters.Add(new OpenRouterProviderAdapter(
                transport,
                ProviderConfig.Default.Get("openrouter"),
                new StaticSecretStore(openRouterKey)));
        }

        if (nemotronKey is not null)
        {
            adapters.Add(new NemotronProviderAdapter(
                transport,
                ProviderConfig.Default.Get("nemotron"),
                new StaticSecretStore(nemotronKey)));
        }

        return new CloudPlanner(new ProviderRouter(adapters));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private sealed class StaticSecretStore : ISecretStore
    {
        private readonly string _apiKey;

        public StaticSecretStore(string apiKey)
        {
            _apiKey = apiKey;
        }

        public string GetApiKey() => _apiKey;
    }

    /// <summary>
    /// Graceful degradation until S-010 adds in-app API key entry: cloud calls
    /// return a safe no-op ActionIntent instead of throwing. The orchestrator
    /// still runs its mandatory safety gate; SafeCatalog rejects the unknown
    /// noop action safely without executing anything.
    /// </summary>
    private sealed class NoApiKeyPlanner : ICloudPlanner, IPlannerAvailability
    {
        public bool IsAvailable => false;

        public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
        {
            Debug.WriteLine(
                "SplashDown: planner requested without an API key; returning safe no-op. " +
                "Please configure an API key in settings.");

            var noop = new ActionIntent
            {
                ActionType = "noop",
                Target = string.Empty,
                Parameters = new Dictionary<string, string>()
            };

            return Task.FromResult(noop);
        }
    }

    private sealed class NoopOcrProcessor : IOcrProcessor
    {
        public Task<List<OcrResult>> ProcessAsync(byte[] imageBytes)
        {
            return Task.FromResult(new List<OcrResult>());
        }
    }

    private sealed class NoopFrameSource : IFrameSource
    {
        public Task<FrameSample> CaptureAsync()
        {
            return Task.FromResult(new FrameSample
            {
                TimestampMs = Environment.TickCount64,
                MotionScore = 0d,
                MotionAreaFraction = 0d,
                IsSystemBusy = false
            });
        }
    }
}
