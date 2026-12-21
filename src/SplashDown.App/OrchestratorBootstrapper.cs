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
/// Result of saving the "Your AI" sub-form.
/// </summary>
public sealed record AiSaveResult(bool Success, bool PlannerAvailable, string Message);

/// <summary>
/// Friendly result of the live provider smoke test.
/// </summary>
public sealed record AiTestResult(bool Success, string Message);

/// <summary>
/// Planner proxy whose inner planner can be swapped atomically at runtime
/// (for example after the user saves a new API key) without restarting the
/// orchestrator or the app.
/// </summary>
public sealed class SwitchablePlanner : ICloudPlanner, IPlannerAvailability
{
    private volatile ICloudPlanner _current;
    private readonly Func<CapturedFrame?>? _latestFrame;

    public SwitchablePlanner(ICloudPlanner initial, Func<CapturedFrame?>? latestFrame = null)
    {
        _current = initial ?? throw new ArgumentNullException(nameof(initial));
        _latestFrame = latestFrame;
    }

    public ICloudPlanner Current => _current;

    public bool IsAvailable =>
        _current is not IPlannerAvailability availability || availability.IsAvailable;

    public void Swap(ICloudPlanner planner)
    {
        ArgumentNullException.ThrowIfNull(planner);
        _current = planner;
    }

    public async Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        var current = _current;

        // Orchestrator passes captured screenshots only when the planner is the
        // concrete CloudPlanner/ProviderRouter; preserve that behavior through
        // this proxy so grounded planning keeps its per-window image context.
        if (current is CloudPlanner cloud && _latestFrame?.Invoke() is { PngBytes: { Length: > 0 } } frame)
        {
            var request = new PlannerRequest(
                userCommand,
                context,
                new[] { frame.PngBytes },
                null);
            var response = await cloud.Router
                .PlanDetailedAsync(request, CancellationToken.None)
                .ConfigureAwait(false);
            return response?.Intents is { Count: > 0 } intents
                ? intents[0]
                : CreateNoopIntent();
        }

        return await current.PlanAsync(userCommand, context).ConfigureAwait(false);
    }

    private static ActionIntent CreateNoopIntent()
    {
        return new ActionIntent
        {
            ActionType = "noop",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>()
        };
    }
}

/// <summary>
/// Wraps the real window provider to retain the last captured target frame for
/// the switchable planner proxy. Never captures anything itself; all capture,
/// exclusion and per-window scoping stay in <see cref="Win32WindowProvider"/>.
/// </summary>
internal sealed class CapturingWindowProvider : IWindowProvider, IForegroundWindowSource
{
    private readonly IWindowProvider _inner;
    private readonly IForegroundWindowSource? _foreground;
    private volatile CapturedFrame? _lastCapturedFrame;

    public CapturingWindowProvider(IWindowProvider inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _foreground = inner as IForegroundWindowSource;
    }

    public CapturedFrame? LastCapturedFrame => _lastCapturedFrame;

    public IReadOnlyList<CapturedWindow> Enumerate()
    {
        return _inner.Enumerate();
    }

    public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
    {
        var frame = _inner.CaptureTarget(filter);
        if (frame is not null)
        {
            _lastCapturedFrame = frame;
        }

        return frame;
    }

    public IntPtr GetForegroundHwnd()
    {
        return _foreground?.GetForegroundHwnd() ?? IntPtr.Zero;
    }
}

/// <summary>
/// Graceful degradation while no API key is configured for the selected
/// provider: cloud calls return a safe no-op and the orchestrator fails fast
/// with friendly copy. SafeCatalog rejects the unknown noop action safely.
/// </summary>
public sealed class NoApiKeyPlanner : ICloudPlanner, IPlannerAvailability
{
    public bool IsAvailable => false;

    public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        Debug.WriteLine(
            "SplashDown: planner requested without an API key; returning safe no-op.");

        var noop = new ActionIntent
        {
            ActionType = "noop",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>()
        };

        return Task.FromResult(noop);
    }
}

/// <summary>
/// Composition root for the orchestrator. Builds the production dependency
/// graph against the real HUD window and reloads the real cloud planner
/// whenever the selected provider's API key changes in Settings.
/// </summary>
public sealed class OrchestratorBootstrapper : IOrchestrator
{
    private const string TestPrompt = "reply ok";
    private const string ConnectedMessage = "Connected.";
    private const string ConnectionFailedMessage = "Couldn't connect. Check the key/provider.";

    private readonly IOrchestrator? _inner;
    private readonly SwitchablePlanner _planner;
    private readonly IProviderSecretStore _secretStore;
    private readonly SettingsStore _settingsStore;
    private readonly string? _explicitApiKey;
    private readonly ICloudTransport? _transportOverride;
    private readonly HttpClient _httpClient;

    private OrchestratorBootstrapper(
        IOrchestrator? inner,
        SwitchablePlanner planner,
        IProviderSecretStore secretStore,
        SettingsStore settingsStore,
        string? explicitApiKey,
        ICloudTransport? transportOverride,
        HttpClient httpClient)
    {
        _inner = inner;
        _planner = planner;
        _secretStore = secretStore;
        _settingsStore = settingsStore;
        _explicitApiKey = explicitApiKey;
        _transportOverride = transportOverride;
        _httpClient = httpClient;
    }

    public event Action<string>? StatusChanged
    {
        add
        {
            if (_inner is not null)
            {
                _inner.StatusChanged += value;
            }
        }
        remove
        {
            if (_inner is not null)
            {
                _inner.StatusChanged -= value;
            }
        }
    }

    /// <summary>Current active planner (real cloud planner or no-key noop).</summary>
    public ICloudPlanner CurrentPlanner => _planner.Current;

    /// <summary>True when a real planner is active for the selected provider.</summary>
    public bool IsPlannerAvailable => _planner.IsAvailable;

    public SettingsStore SettingsStore => _settingsStore;

    /// <summary>
    /// Creates the configured orchestrator ready for <c>StartAsync</c>.
    /// </summary>
    /// <param name="hudWindow">Real HUD window created by App.OnLaunched.</param>
    /// <param name="apiKey">
    /// Optional explicit fallback key for the selected provider (not persisted).
    /// Otherwise keys are read from Windows Credential Manager via
    /// <see cref="IProviderSecretStore"/>.
    /// </param>
    /// <param name="settingsStore">Loaded non-secret preferences store.</param>
    /// <param name="secretStore">Secret store; defaults to Credential Manager.</param>
    /// <param name="transport">Optional transport override (used by tests).</param>
    public static OrchestratorBootstrapper Boot(
        HudWindow hudWindow,
        string? apiKey = null,
        SettingsStore? settingsStore = null,
        IProviderSecretStore? secretStore = null,
        ICloudTransport? transport = null)
    {
        ArgumentNullException.ThrowIfNull(hudWindow);

        var settings = settingsStore ?? new SettingsStore();
        var secrets = secretStore ?? new CredentialVaultSecretStore();
        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        var exclusion = new ExclusionList();
        var baseWindowProvider = new Win32WindowProvider(exclusion);
        var windowProvider = new CapturingWindowProvider(baseWindowProvider);

        var planner = new SwitchablePlanner(
            CreatePlanner(secrets, settings.Settings, apiKey, transport, httpClient),
            () => windowProvider.LastCapturedFrame);

        // TODO(S-008c follow-up): Inject a real OCR processor when one lands;
        // UIA grounding still works with this no-op fallback.
        var ocrProcessor = new NoopOcrProcessor();
        var groundingService = new GroundingService(
            windowProvider,
            new Win32UiaSource(),
            ocrProcessor,
            exclusion);
        var grounding = new ScreenGroundingServiceAdapter(groundingService);

        var safetyPolicy = new SafetyPolicy();

        // TODO(S-008b follow-up): Inject production bridge implementations as
        // they become available; the default executor remains safe-fail closed.
        var executor = new ActionExecutor(new DefaultProcessLauncher());

        // TODO(S-004 follow-up): Replace the placeholder frame source with real
        // target-window sampling when available.
        var settleWatcher = new SplashDown.SettleWatcher.SettleWatcher(new NoopFrameSource());
        var verification = new SettleVerificationService();
        var hud = new HudOrchestratorAdapter(hudWindow);

        var orchestrator = new Orchestrator(
            hud,
            grounding,
            planner,
            safetyPolicy,
            executor,
            settleWatcher,
            verification,
            windowProvider,
            exclusion);

        return new OrchestratorBootstrapper(
            orchestrator,
            planner,
            secrets,
            settings,
            apiKey,
            transport,
            httpClient);
    }

    /// <summary>
    /// Creates the planner/reload portion without a HUD or orchestrator graph
    /// so tests can verify provider selection and live planner swapping.
    /// </summary>
    public static OrchestratorBootstrapper CreateForTesting(
        IProviderSecretStore secretStore,
        SettingsStore settingsStore,
        string? explicitApiKey = null,
        ICloudTransport? transport = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(settingsStore);

        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        var planner = new SwitchablePlanner(
            CreatePlanner(secretStore, settingsStore.Settings, explicitApiKey, transport, httpClient));

        return new OrchestratorBootstrapper(
            null,
            planner,
            secretStore,
            settingsStore,
            explicitApiKey,
            transport,
            httpClient);
    }

    public Task StartAsync(CancellationToken ct)
    {
        return _inner is null ? Task.CompletedTask : _inner.StartAsync(ct);
    }

    public Task StopAsync()
    {
        return _inner is null ? Task.CompletedTask : _inner.StopAsync();
    }

    /// <summary>
    /// Rebuilds the planner from the current settings and stored key and swaps
    /// it into the running orchestrator atomically.
    /// </summary>
    public void ReloadPlanner()
    {
        var next = CreatePlanner(
            _secretStore,
            _settingsStore.Settings,
            _explicitApiKey,
            _transportOverride,
            _httpClient);
        _planner.Swap(next);
    }

    /// <summary>
    /// Persists provider/model preferences, stores any non-empty API key in the
    /// credential vault, and reloads the planner.
    /// </summary>
    public AiSaveResult SaveAiSettings(string providerId, string modelId, string? apiKey)
    {
        if (!AiProviderCatalog.IsKnown(providerId))
        {
            return new AiSaveResult(false, IsPlannerAvailable, "Choose a provider.");
        }

        var provider = AiProviderCatalog.Normalize(providerId);
        var model = modelId?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            return new AiSaveResult(false, IsPlannerAvailable, "Enter a model id.");
        }

        var trimmedKey = apiKey?.Trim();
        var hasExistingKey = _secretStore.TryRead(provider, out var existingKey) &&
                             !string.IsNullOrWhiteSpace(existingKey);

        if (string.IsNullOrWhiteSpace(trimmedKey) && !hasExistingKey)
        {
            return new AiSaveResult(false, IsPlannerAvailable, "Enter an API key.");
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(trimmedKey))
            {
                _secretStore.Save(provider, trimmedKey);
            }

            var settings = _settingsStore.Settings;
            settings.SelectedProvider = provider;
            settings.SetModelId(provider, model);
            _settingsStore.Save();
        }
        catch (Exception ex)
        {
            // Never log key material.
            Debug.WriteLine($"SplashDown settings save failed: {ex.GetType().Name}");
            return new AiSaveResult(false, IsPlannerAvailable, "Couldn't save your settings. Try again.");
        }

        ReloadPlanner();
        return new AiSaveResult(true, IsPlannerAvailable, "Saved.");
    }

    /// <summary>
    /// Live smoke test against the selected provider: sends the trivial prompt
    /// "reply ok" through the real adapter using the entered (or stored) key and
    /// reports only friendly wording.
    /// </summary>
    public async Task<AiTestResult> TestConnectionAsync(
        string providerId,
        string modelId,
        string? apiKey,
        CancellationToken ct = default)
    {
        if (!AiProviderCatalog.IsKnown(providerId))
        {
            return new AiTestResult(false, ConnectionFailedMessage);
        }

        var provider = AiProviderCatalog.Normalize(providerId);
        var key = apiKey?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            if (!_secretStore.TryRead(provider, out var storedKey) ||
                string.IsNullOrWhiteSpace(storedKey))
            {
                return new AiTestResult(false, ConnectionFailedMessage);
            }

            key = storedKey!.Trim();
        }

        var model = modelId?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            return new AiTestResult(false, ConnectionFailedMessage);
        }

        var transport = _transportOverride ??
                        new HttpCloudTransport(
                            new HttpClient { Timeout = TimeSpan.FromSeconds(20) });
        var tracking = new TrackingTransport(transport);
        var adapter = CreateAdapter(
            provider,
            tracking,
            BuildEndpoint(provider, model),
            new StaticSecretStore(key));

        try
        {
            var request = new PlannerRequest(
                TestPrompt,
                Array.Empty<UIElement>(),
                Array.Empty<byte[]>(),
                null);
            await adapter.PlanAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Internal detail only; the UI receives friendly copy.
            Debug.WriteLine(
                $"SplashDown connection test failed for provider '{provider}': {ex.GetType().Name}");
        }

        return tracking.ReceivedResponse
            ? new AiTestResult(true, ConnectedMessage)
            : new AiTestResult(false, ConnectionFailedMessage);
    }

    private static ICloudPlanner CreatePlanner(
        IProviderSecretStore secretStore,
        AppSettings settings,
        string? explicitApiKey,
        ICloudTransport? transportOverride,
        HttpClient httpClient)
    {
        var selected = AiProviderCatalog.Normalize(settings.SelectedProvider);
        var explicitKey = string.IsNullOrWhiteSpace(explicitApiKey) ? null : explicitApiKey.Trim();
        var selectedKey = explicitKey;
        if (selectedKey is null)
        {
            if (!secretStore.TryRead(selected, out var stored) || string.IsNullOrWhiteSpace(stored))
            {
                return new NoApiKeyPlanner();
            }

            selectedKey = stored.Trim();
        }

        var transport = transportOverride ?? new HttpCloudTransport(httpClient);
        var adapters = new List<IProviderAdapter>();

        // Selected provider first, then any other provider that also has a key
        // stored as a fallback chain.
        foreach (var providerId in OrderedProviders(selected))
        {
            string? key;
            ISecretStore keyStore;
            if (providerId == selected && explicitKey is not null)
            {
                key = explicitKey;
                keyStore = new StaticSecretStore(explicitKey);
            }
            else if (secretStore.TryRead(providerId, out var candidate) &&
                     !string.IsNullOrWhiteSpace(candidate))
            {
                key = candidate.Trim();
                keyStore = new ProviderScopedSecretStore(secretStore, providerId);
            }
            else
            {
                continue;
            }

            if (key is null)
            {
                continue;
            }

            var endpoint = BuildEndpoint(providerId, settings.GetModelId(providerId));
            adapters.Add(CreateAdapter(providerId, transport, endpoint, keyStore));
        }

        if (adapters.Count == 0)
        {
            return new NoApiKeyPlanner();
        }

        return new CloudPlanner(new ProviderRouter(adapters));
    }

    private static IEnumerable<string> OrderedProviders(string selected)
    {
        yield return selected;
        foreach (var provider in AiProviderCatalog.All)
        {
            if (!string.Equals(provider, selected, StringComparison.OrdinalIgnoreCase))
            {
                yield return provider;
            }
        }
    }

    private static ProviderEndpoint BuildEndpoint(string providerId, string? modelId)
    {
        var endpoint = ProviderConfig.Default.Get(providerId);
        return string.IsNullOrWhiteSpace(modelId)
            ? endpoint
            : endpoint with { Model = modelId.Trim() };
    }

    private static IProviderAdapter CreateAdapter(
        string providerId,
        ICloudTransport transport,
        ProviderEndpoint endpoint,
        ISecretStore keyStore)
    {
        return providerId switch
        {
            AiProviderCatalog.Gemini => new GeminiProviderAdapter(transport, endpoint, keyStore),
            AiProviderCatalog.OpenRouter => new OpenRouterProviderAdapter(transport, endpoint, keyStore),
            AiProviderCatalog.Nemotron => new NemotronProviderAdapter(transport, endpoint, keyStore),
            _ => throw new ArgumentException($"Unknown provider '{providerId}'.", nameof(providerId))
        };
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
    /// Records whether the underlying provider transport returned a successful
    /// response. The connection test treats a successful HTTP exchange as
    /// "connected" even if the model's reply cannot be parsed into an intent.
    /// </summary>
    private sealed class TrackingTransport : ICloudTransport
    {
        private readonly ICloudTransport _inner;

        public TrackingTransport(ICloudTransport inner)
        {
            _inner = inner;
        }

        public bool ReceivedResponse { get; private set; }

        public async Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            var response = await _inner.SendAsync(request, ct).ConfigureAwait(false);
            ReceivedResponse = true;
            return response;
        }

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            return _inner.SendAsync(requestBody, ct);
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
