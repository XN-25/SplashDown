using System.Diagnostics;
using System.Net.Http;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Cloud.Adapters;
using SplashDown.Cloud.Decisions;
using SplashDown.Cloud.Live;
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
public sealed class SwitchablePlanner : ICloudPlanner, IPlannerAvailability, IDetailedCloudPlanner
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
        var response = await PlanDetailedAsync(
                new PlannerRequest(userCommand, context, Array.Empty<byte[]>(), null),
                CancellationToken.None)
            .ConfigureAwait(false);
        return response.Intents.Count > 0
            ? response.Intents[0]
            : CreateNoopIntent();
    }

    /// <summary>
    /// Preserves the full planner response (including raw model text) through
    /// the live-swap proxy so the orchestrator can surface it as the last
    /// answer. Screenshot capture stays gated on the latest captured frame.
    /// </summary>
    public async Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
    {
        var current = _current;

        if (current is IDetailedCloudPlanner detailed)
        {
            var effective = request;
            if (request.Screenshots.Count == 0 &&
                _latestFrame?.Invoke() is { PngBytes: { Length: > 0 } } frame)
            {
                effective = request with { Screenshots = new[] { frame.PngBytes } };
            }

            var response = await detailed.PlanDetailedAsync(effective, ct).ConfigureAwait(false);
            return response ?? new PlannerResponse(
                new[] { CreateNoopIntent() },
                false,
                null);
        }

        var intent = await current
            .PlanAsync(request.UserCommand, request.Grounding.ToList())
            .ConfigureAwait(false);
        var intents = intent is null
            ? Array.Empty<ActionIntent>()
            : new[] { intent };
        return new PlannerResponse(intents, false, null);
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
internal sealed class CapturingWindowProvider : IWindowProvider, IForegroundWindowSource, IWindowFocuser
{
    private readonly IWindowProvider _inner;
    private readonly IForegroundWindowSource? _foreground;
    private readonly IWindowFocuser? _focuser;
    private readonly Func<IDisposable>? _suppressForCapture;
    private volatile CapturedFrame? _lastCapturedFrame;

    public CapturingWindowProvider(
        IWindowProvider inner,
        Func<IDisposable>? suppressForCapture = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _foreground = inner as IForegroundWindowSource;
        _focuser = inner as IWindowFocuser;
        _suppressForCapture = suppressForCapture;
    }

    public CapturedFrame? LastCapturedFrame => _lastCapturedFrame;

    public IReadOnlyList<CapturedWindow> Enumerate()
    {
        return _inner.Enumerate();
    }

    public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
    {
        using var suppression = _suppressForCapture?.Invoke();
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

    public bool EnsureForeground(IntPtr hwnd)
    {
        return _focuser?.EnsureForeground(hwnd) ?? false;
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

    private static string? ProviderKeyMismatchMessage(string provider, string? trimmedKey)
    {
        if (string.IsNullOrWhiteSpace(trimmedKey))
        {
            return null;
        }

        if (string.Equals(provider, AiProviderCatalog.Gemini, StringComparison.OrdinalIgnoreCase) &&
            trimmedKey.StartsWith("gsk_", StringComparison.OrdinalIgnoreCase))
        {
            return "That looks like a Groq key (gsk_...), not a Gemini key (AIza...).";
        }

        if (string.Equals(provider, AiProviderCatalog.Groq, StringComparison.OrdinalIgnoreCase) &&
            trimmedKey.StartsWith("AIza", StringComparison.OrdinalIgnoreCase))
        {
            return "That looks like a Gemini key (AIza...), not a Groq key (gsk_...).";
        }

        return null;
    }

    private readonly IOrchestrator? _inner;
    private readonly SwitchablePlanner _planner;
    private readonly IProviderSecretStore _secretStore;
    private readonly SettingsStore _settingsStore;
    private readonly string? _explicitApiKey;
    private readonly ICloudTransport? _transportOverride;
    private readonly HttpClient _httpClient;
    private readonly IRunLog _runLog;
    private readonly AiCursorOverlay? _overlay;

    private OrchestratorBootstrapper(
        IOrchestrator? inner,
        SwitchablePlanner planner,
        IProviderSecretStore secretStore,
        SettingsStore settingsStore,
        string? explicitApiKey,
        ICloudTransport? transportOverride,
        HttpClient httpClient,
        IRunLog runLog,
        AiCursorOverlay? overlay = null)
    {
        _inner = inner;
        _planner = planner;
        _secretStore = secretStore;
        _settingsStore = settingsStore;
        _explicitApiKey = explicitApiKey;
        _transportOverride = transportOverride;
        _httpClient = httpClient;
        _runLog = runLog;
        _overlay = overlay;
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

    /// <summary>Diagnostics sink shared by the orchestrator and cloud layer.</summary>
    public IRunLog RunLog => _runLog;

    /// <summary>True when the credential vault holds a key for the provider.</summary>
    public bool HasKeyForProvider(string providerId)
    {
        if (!AiProviderCatalog.IsKnown(providerId))
        {
            return false;
        }

        try
        {
            return _secretStore.TryRead(
                       AiProviderCatalog.Normalize(providerId),
                       out var stored) &&
                   !string.IsNullOrWhiteSpace(stored);
        }
        catch
        {
            return false;
        }
    }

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
        ICloudTransport? transport = null,
        IRunLog? runLog = null,
        IGeminiLiveSessionFactory? liveSessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(hudWindow);

        var settings = settingsStore ?? new SettingsStore();
        var secrets = secretStore ?? new CredentialVaultSecretStore();
        var diagnostics = runLog ?? new FileRunLog();
        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        var liveFactory = liveSessionFactory ?? (transport is null
            ? new GeminiLiveSessionFactory(
                new ProviderScopedSecretStore(secrets, AiProviderCatalog.Gemini),
                diagnostics)
            : null);

        // Click-through AI cursor feedback for synthesized pointer actions.
        var overlay = new AiCursorOverlay(
            enableNativeWindow: true,
            diagLog: message => diagnostics.Log("overlay", message));

        var exclusion = new ExclusionList();
        var baseWindowProvider = new Win32WindowProvider(exclusion);
        var windowProvider = new CapturingWindowProvider(
            baseWindowProvider,
            overlay.SuppressForCapture);

        var planner = new SwitchablePlanner(
            CreatePlanner(secrets, settings.Settings, apiKey, transport, httpClient, diagnostics),
            () => windowProvider.LastCapturedFrame);

        var ocrProcessor = new WindowsOcrProcessor();
        var uiaSource = new Win32UiaSource();
        var groundingService = new GroundingService(
            windowProvider,
            uiaSource,
            ocrProcessor,
            exclusion);
        var grounding = new ScreenGroundingServiceAdapter(groundingService);
        var uiElementFinder = new UiaGrounder(uiaSource, ocrProcessor);

        var safetyPolicy = new SafetyPolicy();

        // Real Win32 UIA bridge for clickable controls, with automatic
        // synthesized-input fallback inside ActionExecutor when UIA fails.
        var uiaBridge = new Win32UiaBridge();
        var executor = new ActionExecutor(
            new DefaultProcessLauncher(),
            overlay.ShowAction,
            uiaProbe: uiaBridge,
            uiaBridge: uiaBridge);

        // TODO(S-004 follow-up): Replace the placeholder frame source with real
        // target-window sampling when available.
        var settleWatcher = new SplashDown.SettleWatcher.SettleWatcher(new NoopFrameSource());
        var verification = new SettleVerificationService(
            uiaStateProbe: new UiaStateProbe(),
            uiaTextReader: new UiaTextReader());
        var hud = new HudOrchestratorAdapter(hudWindow);

        IGoalJudge? judge = null;
        ISecretStore? judgeKeyStore = null;
        if (secrets.TryRead(AiProviderCatalog.Gemini, out var storedGeminiKey) &&
            !string.IsNullOrWhiteSpace(storedGeminiKey))
        {
            judgeKeyStore = new ProviderScopedSecretStore(secrets, AiProviderCatalog.Gemini);
        }
        else if (!string.IsNullOrWhiteSpace(apiKey) &&
                 string.Equals(
                     AiProviderCatalog.Normalize(settings.Settings.SelectedProvider),
                     AiProviderCatalog.Gemini,
                     StringComparison.OrdinalIgnoreCase))
        {
            judgeKeyStore = new StaticSecretStore(apiKey.Trim());
        }

        if (judgeKeyStore is not null)
        {
            var judgeTransport = transport ?? new HttpCloudTransport(httpClient, diagnostics);
            judge = new GeminiDecisionClient(
                judgeTransport,
                judgeKeyStore,
                diagnostics);
        }

        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>>? judgeTiebreaker = null;
        if (judgeKeyStore is not null)
        {
            var tiebreakTransport = transport ?? new HttpCloudTransport(httpClient, diagnostics);
            var tiebreakAdapter = new GeminiProviderAdapter(
                tiebreakTransport,
                new ProviderEndpoint(
                    AiProviderCatalog.Gemini,
                    GeminiProviderAdapter.TiebreakModelId,
                    ProviderConfig.Default.Get(AiProviderCatalog.Gemini).BaseUrl),
                judgeKeyStore,
                diagnostics,
                thinkingLevel: "low");
            judgeTiebreaker = (goal, after, history, answer, ct) =>
                tiebreakAdapter.VerifyGoalTiebreakAsync(
                    goal,
                    after?.PngBytes ?? Array.Empty<byte>(),
                    history,
                    answer,
                    ct);
        }

        var rescuePlanner = judgeKeyStore is null
            ? null
            : new HydrogenRescuePlanner(
                transport ?? new HttpCloudTransport(httpClient, diagnostics),
                judgeKeyStore,
                diagnostics);

        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? discoverShortcuts = null;
        if (judgeKeyStore is not null)
        {
            var shortcutTransport = transport ?? new HttpCloudTransport(httpClient, diagnostics);
            var shortcutAdapter = new GeminiProviderAdapter(
                shortcutTransport,
                new ProviderEndpoint(
                    AiProviderCatalog.Gemini,
                    GeminiProviderAdapter.TiebreakModelId,
                    ProviderConfig.Default.Get(AiProviderCatalog.Gemini).BaseUrl),
                judgeKeyStore,
                diagnostics,
                thinkingLevel: "low");
            discoverShortcuts = async (processName, ct) =>
            {
                try
                {
                    var prompt =
                        $"List up to 8 safe, common keyboard shortcuts for the Windows app '{processName}'. " +
                        "Reply ONLY as a compact JSON object mapping short action label to lowercase shortcut " +
                        "(e.g. {\"Save\":\"ctrl+s\",\"Find\":\"ctrl+f\"}). Exclude alt+f4, ctrl+w, and delete.";
                    var response = await shortcutAdapter
                        .PlanAsync(
                            new PlannerRequest(prompt, Array.Empty<UIElement>(), Array.Empty<byte[]>(), null)
                            {
                                IsDiagnosticPing = true
                            },
                            ct)
                        .ConfigureAwait(false);
                    var text = response.AnswerText ?? response.RawText;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }

                    var start = text.IndexOf('{');
                    var end = text.LastIndexOf('}');
                    if (start < 0 || end <= start)
                    {
                        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }

                    var json = text[start..(end + 1)];
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    return parsed ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
            };
        }

        var shortcutCatalog = new FileShortcutCatalog(
            discoverAsync: discoverShortcuts,
            backgroundDiscovery: true);

        var audioPlayer = new Audio.Win32AudioPlayer();
        var orchestrator = new Orchestrator(
            hud,
            grounding,
            planner,
            safetyPolicy,
            executor,
            settleWatcher,
            verification,
            windowProvider,
            exclusion,
            runLog: diagnostics,
            liveSessionFactory: liveFactory,
            isLivePreferred: () =>
            {
                var selected = AiProviderCatalog.Normalize(settings.Settings.SelectedProvider);
                if (selected != AiProviderCatalog.Gemini)
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    return true;
                }

                return secrets.TryRead(AiProviderCatalog.Gemini, out var geminiKey) &&
                       !string.IsNullOrWhiteSpace(geminiKey);
            },
            minPostActionSettle: TimeSpan.FromMilliseconds(350),
            judge: judge,
            rescuePlanner: rescuePlanner,
            audioPlayer: audioPlayer,
            getSpeakRepliesMode: () => settings.Settings.SpeakReplies,
            judgeTiebreaker: judgeTiebreaker,
            uiElementFinder: uiElementFinder,
            shortcutCatalog: shortcutCatalog);
        hudWindow.VoiceAudioSubmitted += pcm => orchestrator.SubmitVoiceAudio(pcm);

        return new OrchestratorBootstrapper(
            orchestrator,
            planner,
            secrets,
            settings,
            apiKey,
            transport,
            httpClient,
            diagnostics,
            overlay);
    }

    /// <summary>
    /// Creates the planner/reload portion without a HUD or orchestrator graph
    /// so tests can verify provider selection and live planner swapping.
    /// </summary>
    public static OrchestratorBootstrapper CreateForTesting(
        IProviderSecretStore secretStore,
        SettingsStore settingsStore,
        string? explicitApiKey = null,
        ICloudTransport? transport = null,
        IRunLog? runLog = null)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(settingsStore);

        var diagnostics = runLog ?? new NullRunLog();
        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        var planner = new SwitchablePlanner(
            CreatePlanner(
                secretStore,
                settingsStore.Settings,
                explicitApiKey,
                transport,
                httpClient,
                diagnostics));

        return new OrchestratorBootstrapper(
            null,
            planner,
            secretStore,
            settingsStore,
            explicitApiKey,
            transport,
            httpClient,
            diagnostics);
    }

    public Task StartAsync(CancellationToken ct)
    {
        return _inner is null ? Task.CompletedTask : _inner.StartAsync(ct);
    }

    public async Task StopAsync()
    {
        try
        {
            if (_inner is not null)
            {
                await _inner.StopAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            var overlay = _overlay;
            if (overlay is not null)
            {
                overlay.Hide();
                overlay.Dispose();
            }
        }
    }

    /// <summary>
    /// Rebuilds the planner from the current settings and stored key and swaps
    /// it into the running orchestrator atomically.
    /// </summary>
    public void ReloadPlanner()
    {
        var settings = _settingsStore.Settings;
        var selected = AiProviderCatalog.Normalize(settings.SelectedProvider);
        _runLog.Log(
            "planner",
            $"reload selected={selected} model=\"{settings.GetModelId(selected)}\" " +
            $"thinking=\"{settings.ThinkingLevel}\" " +
            $"keyPresent={HasKeyForProvider(selected)}");
        var next = CreatePlanner(
            _secretStore,
            settings,
            _explicitApiKey,
            _transportOverride,
            _httpClient,
            _runLog);
        _planner.Swap(next);
        if (_inner is Orchestrator orchestrator)
        {
            orchestrator.ResetLiveCooldown();
            orchestrator.ResetLiveSession();
        }

        _runLog.Log(
            "planner",
            $"reloaded available={_planner.IsAvailable} " +
            $"planner={next.GetType().Name}");
    }

    /// <summary>
    /// Persists provider/model preferences, stores any non-empty API key in the
    /// credential vault, and reloads the planner.
    /// </summary>
    public AiSaveResult SaveAiSettings(
        string providerId,
        string modelId,
        string? apiKey,
        string? thinkingLevel = null,
        bool? allowCrossProviderFallback = null)
    {
        if (!AiProviderCatalog.IsKnown(providerId))
        {
            _runLog.Log("settings", $"save rejected provider={providerId ?? "null"} reason=unknown-provider");
            return new AiSaveResult(false, IsPlannerAvailable, "Choose a provider.");
        }

        var provider = AiProviderCatalog.Normalize(providerId);
        var model = modelId?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            _runLog.Log("settings", $"save rejected provider={provider} reason=empty-model");
            return new AiSaveResult(false, IsPlannerAvailable, "Enter a model id.");
        }

        var trimmedKey = apiKey?.Trim();
        var keyMismatch = ProviderKeyMismatchMessage(provider, trimmedKey);
        if (keyMismatch is not null)
        {
            _runLog.Log("settings", $"save rejected provider={provider} reason=key-prefix-mismatch");
            return new AiSaveResult(false, IsPlannerAvailable, keyMismatch);
        }

        _runLog.RegisterSecret(trimmedKey);

        var hasExistingKey = false;
        string? existingKey = null;
        if (_secretStore.TryRead(provider, out existingKey) &&
            !string.IsNullOrWhiteSpace(existingKey))
        {
            hasExistingKey = true;
            _runLog.RegisterSecret(existingKey);
        }

        if (string.IsNullOrWhiteSpace(trimmedKey) && !hasExistingKey)
        {
            _runLog.Log("settings", $"save rejected provider={provider} model=\"{model}\" reason=empty-key");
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

            if (!string.IsNullOrWhiteSpace(thinkingLevel))
            {
                settings.ThinkingLevel = ModelCatalog.NormalizeThinkingLevel(thinkingLevel);
            }

            if (allowCrossProviderFallback.HasValue)
            {
                settings.AllowCrossProviderFallback = allowCrossProviderFallback.Value;
            }

            _settingsStore.Save();
        }
        catch (Exception ex)
        {
            // Never log key material.
            _runLog.LogException("settings", ex, $"provider={provider} model=\"{model}\"");
            Debug.WriteLine($"SplashDown settings save failed: {ex.GetType().Name}");
            return new AiSaveResult(false, IsPlannerAvailable, "Couldn't save your settings. Try again.");
        }

        _runLog.Log(
            "settings",
            $"saved provider={provider} model=\"{model}\" " +
            $"thinking=\"{_settingsStore.Settings.ThinkingLevel}\" " +
            $"keyUpdated={!string.IsNullOrWhiteSpace(trimmedKey)}");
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
            _runLog.Log("test", $"rejected provider={providerId ?? "null"} reason=unknown-provider");
            return new AiTestResult(false, ConnectionFailedMessage);
        }

        var provider = AiProviderCatalog.Normalize(providerId);
        var key = apiKey?.Trim();
        var keyMismatch = ProviderKeyMismatchMessage(provider, key);
        if (keyMismatch is not null)
        {
            _runLog.Log("test", $"provider={provider} rejected reason=key-prefix-mismatch");
            return new AiTestResult(false, keyMismatch);
        }

        _runLog.RegisterSecret(key);
        if (string.IsNullOrWhiteSpace(key))
        {
            if (!_secretStore.TryRead(provider, out var storedKey) ||
                string.IsNullOrWhiteSpace(storedKey))
            {
                _runLog.Log("test", $"provider={provider} skipped reason=no-key");
                return new AiTestResult(false, ConnectionFailedMessage);
            }

            key = storedKey!.Trim();
            _runLog.RegisterSecret(key);
            var storedKeyMismatch = ProviderKeyMismatchMessage(provider, key);
            if (storedKeyMismatch is not null)
            {
                _runLog.Log("test", $"provider={provider} rejected reason=key-prefix-mismatch");
                return new AiTestResult(false, storedKeyMismatch);
            }
        }

        var model = modelId?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            _runLog.Log("test", $"provider={provider} rejected reason=empty-model");
            return new AiTestResult(false, ConnectionFailedMessage);
        }

        _runLog.Log("test", $"provider={provider} model=\"{model}\" keyPresent=true");
        var transport = _transportOverride ??
                        new HttpCloudTransport(
                            new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
                            _runLog);
        var tracking = new TrackingTransport(transport);
        var pingThinkingLevel =
            string.Equals(provider, AiProviderCatalog.Gemini, StringComparison.OrdinalIgnoreCase)
                ? "low"
                : _settingsStore.Settings.ThinkingLevel;
        var adapter = CreateAdapter(
            provider,
            tracking,
            BuildEndpoint(provider, model),
            new StaticSecretStore(key),
            _runLog,
            pingThinkingLevel);

        try
        {
            var request = new PlannerRequest(
                TestPrompt,
                Array.Empty<UIElement>(),
                Array.Empty<byte[]>(),
                null)
            {
                IsDiagnosticPing = true
            };
            await adapter.PlanAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Internal detail only; the UI receives friendly copy.
            _runLog.LogException("test", ex, $"provider={provider} model=\"{model}\"");
            Debug.WriteLine(
                $"SplashDown connection test failed for provider '{provider}': {ex.GetType().Name}");
        }

        var connected = tracking.ReceivedResponse;
        _runLog.Log("test", $"provider={provider} model=\"{model}\" result={(connected ? "connected" : "failed")}");
        return connected
            ? new AiTestResult(true, ConnectedMessage)
            : new AiTestResult(false, ConnectionFailedMessage);
    }

    private static ICloudPlanner CreatePlanner(
        IProviderSecretStore secretStore,
        AppSettings settings,
        string? explicitApiKey,
        ICloudTransport? transportOverride,
        HttpClient httpClient,
        IRunLog runLog)
    {
        var selected = AiProviderCatalog.Normalize(settings.SelectedProvider);
        var explicitKey = string.IsNullOrWhiteSpace(explicitApiKey) ? null : explicitApiKey.Trim();
        runLog.RegisterSecret(explicitKey);
        var allowCrossProvider = settings.AllowCrossProviderFallback;

        var hasUsableKey = false;
        var hasGroqKey = false;
        foreach (var provider in ModelCatalog.ProviderIds)
        {
            if (secretStore.TryRead(provider, out var stored) &&
                !string.IsNullOrWhiteSpace(stored))
            {
                hasUsableKey = true;
                if (string.Equals(provider, AiProviderCatalog.Groq, StringComparison.OrdinalIgnoreCase))
                {
                    hasGroqKey = true;
                }

                runLog.RegisterSecret(stored);
            }
        }

        if (!hasGroqKey &&
            explicitKey is not null &&
            string.Equals(selected, AiProviderCatalog.Groq, StringComparison.OrdinalIgnoreCase))
        {
            hasGroqKey = true;
        }

        if (!hasUsableKey && explicitKey is null)
        {
            runLog.Log(
                "planner",
                $"selected={selected} model=\"{settings.GetModelId(selected)}\" keyPresent=false " +
                "planner=NoApiKeyPlanner");
            return new NoApiKeyPlanner();
        }

        var transport = transportOverride ?? new HttpCloudTransport(httpClient, runLog);
        var adapters = new List<IProviderAdapter>();
        var adapterSummary = new List<string>();

        ISecretStore? ResolveKeyStore(string providerId)
        {
            if (secretStore.TryRead(providerId, out var candidate) &&
                !string.IsNullOrWhiteSpace(candidate))
            {
                runLog.RegisterSecret(candidate);
                return new ProviderScopedSecretStore(secretStore, providerId);
            }

            if (string.Equals(providerId, selected, StringComparison.OrdinalIgnoreCase) &&
                explicitKey is not null)
            {
                return new StaticSecretStore(explicitKey);
            }

            return null;
        }

        void AddModelsForProvider(string providerId, IEnumerable<string> models)
        {
            var keyStore = ResolveKeyStore(providerId);
            if (keyStore is null)
            {
                return;
            }

            foreach (var freeModel in models)
            {
                adapters.Add(
                    CreateAdapter(
                        providerId,
                        transport,
                        BuildEndpoint(providerId, freeModel),
                        keyStore,
                        runLog,
                        settings.ThinkingLevel));
                adapterSummary.Add($"{providerId}:{freeModel}");
            }
        }

        if (allowCrossProvider && hasGroqKey)
        {
            // When Groq is keyed, Qwen vision is the fast first fallback and
            // consult_planner escalation target, followed by Gemini's vision
            // chain, with text-only gpt-oss last.
            var groqModels = FreeModelsInOrder(
                AiProviderCatalog.Groq,
                settings.GetModelId(AiProviderCatalog.Groq));
            var qwenModel = groqModels.FirstOrDefault(model =>
                string.Equals(model, EndpointPairing.QwenModel, StringComparison.OrdinalIgnoreCase));
            if (qwenModel is not null)
            {
                AddModelsForProvider(AiProviderCatalog.Groq, [qwenModel]);
            }

            AddModelsForProvider(
                AiProviderCatalog.Gemini,
                FreeModelsInOrder(AiProviderCatalog.Gemini, settings.GetModelId(AiProviderCatalog.Gemini)));

            AddModelsForProvider(
                AiProviderCatalog.Groq,
                groqModels.Where(model =>
                    !string.Equals(model, qwenModel, StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            // No keyed Groq fallback: preserve the exact existing order
            // (selected provider's free models first, then other keyed
            // providers), or only the selected provider when fallback is off.
            var providerOrder = new List<string> { selected };
            foreach (var provider in ModelCatalog.ProviderIds)
            {
                if (!providerOrder.Contains(provider, StringComparer.OrdinalIgnoreCase))
                {
                    providerOrder.Add(provider);
                }
            }

            if (!allowCrossProvider)
            {
                providerOrder = new List<string> { selected };
            }

            foreach (var providerId in providerOrder)
            {
                AddModelsForProvider(
                    providerId,
                    FreeModelsInOrder(providerId, settings.GetModelId(providerId)));
            }
        }

        if (adapters.Count == 0)
        {
            runLog.Log("planner", "no adapters available; planner=NoApiKeyPlanner");
            return new NoApiKeyPlanner();
        }

        runLog.Log(
            "planner",
            $"selected={selected} model=\"{settings.GetModelId(selected)}\" " +
            $"thinking=\"{settings.ThinkingLevel}\" keyPresent=true " +
            $"crossProvider={allowCrossProvider} " +
            $"adapters=[{string.Join(",", adapterSummary)}]");
        return new CloudPlanner(new ProviderRouter(adapters, runLog: runLog));
    }

    /// <summary>
    /// Free models for a provider, with the user's saved model promoted first
    /// only when it is itself a curated free id. Paid or unknown ids are
    /// ignored so routing can never cost money.
    /// </summary>
    private static IReadOnlyList<string> FreeModelsInOrder(
        string providerId,
        string? savedModel)
    {
        var models = ModelCatalog.ModelsFor(providerId);
        if (models.Count == 0)
        {
            return models;
        }

        var saved = savedModel?.Trim();
        if (string.IsNullOrEmpty(saved) ||
            !models.Contains(saved, StringComparer.OrdinalIgnoreCase))
        {
            return models;
        }

        return new[] { saved }
            .Concat(models.Where(model =>
                !string.Equals(model, saved, StringComparison.OrdinalIgnoreCase)))
            .ToList();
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
        ISecretStore keyStore,
        IRunLog runLog,
        string thinkingLevel)
    {
        return providerId switch
        {
            AiProviderCatalog.Gemini => new GeminiProviderAdapter(
                transport,
                endpoint,
                keyStore,
                runLog,
                thinkingLevel),
            AiProviderCatalog.Groq => new GroqProviderAdapter(transport, endpoint, keyStore, runLog),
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
    /// No-op diagnostics sink used when a test bootstrapper is created without
    /// an explicit run log, so tests never touch the real LocalAppData log.
    /// </summary>
    private sealed class NullRunLog : IRunLog
    {
        public void RegisterSecret(string? secret)
        {
        }

        public void Log(string phase, string message)
        {
        }

        public void LogException(string phase, Exception exception, string? context = null)
        {
        }

        public void LogRawResponse(string provider, string model, string? rawText)
        {
        }

        public string ReadTail(int maxLines = 50) => string.Empty;

        public string? LastRawResponse => null;

        public string? LastError => null;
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
