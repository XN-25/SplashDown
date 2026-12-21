# SplashDown State

## Current Status
- Project: SplashDown (Rebuild of Wakey)
- Phase: Robust Response Parsing + Clean Surfacing + Fail-Fast Latency (S-010d) Complete
- Build Status: Passing (`dotnet build` 0 warnings, 0 errors; `dotnet test` 396/396 passed across 8 test projects)
- HUD mode: single morphing pill (collapsed idle + expanded inline input/running + expanded confirm). S-007b's "non-interactive by design" stance is SUPERSEDED.
- Brand mark: REAL raster `Assets/rocket.png` (white glyph on solid black) inside a fixed black 36x36 disc (CornerRadius 18), visible in light and dark. The S-007f vector-rocket seed and the S-007f glow/glass/expanded-card are superseded.
- HUD surface: single translucent blue-tinted pill with hairline border, faint top inner highlight, traveling blue border line (animated only in expanded/running/confirm states; frozen while collapsed), and a soft outer shadow. No status dot; status conveyed by text color only.

## Locked Decisions
- Stack: WinUI 3 + .NET 8
- AI: Gemini Helium (Cloud)
- No local LLMs
- No Hugging Face auditor
- No raw shell execution from model

## Completed Tasks
- S-000: Scaffold solution
- S-001: Core Contracts
- S-001b: UIElement BoundingBox patch
- S-002: SettleWatcher core state machine
- S-003: SafetyPolicy core engine
- S-004: Screen Mapper core
- S-005: Action Executor core
- S-006: Cloud Planner / Gemini Client
- S-007: Runtime HUD shell
- S-007b: HUD polish + non-activatable tool window
- S-007c: HUD window behavior state machine + global hotkey
- S-007d: HUD interactive controls + events
- S-007e: HUD correctness + reference layout + light/dark + interactivity
- S-007f: HUD visual refinement (logo, remove status dot, glass translucency, purple glow animation, light+dark themes) [superseded by S-007g/S-007h]
- S-007g: HUD rebuilt to single-pill reference look (blue tint, traveling border line, inline input, settings gear, REAL rocket.png logo, light+dark)
- S-007h: HUD visual refinement pass 2 (rocket disc-crop, gear pin-right, remove stray close, icon buttons, larger pill, in-pill running state, white dark-mode text, collapsed-static border line)
- S-007i: HUD micro-fix (settings drawn 2x2 grid, icon cutoff fix, pure-white primary) [CANCELLED â€” superseded by S-007j; the settings control was deleted so the grid/cutoff work was not needed]
- S-007j: HUD micro-fix â€” remove settings button from pill (settings move to system tray / main window) [superseded by S-007k: settings reintroduced inside the pill with a redesign]
- S-007k: HUD settings-in-pill redesign (equalizer toggle, scrollable placeholder panel, Enter-submits replaces send button, upward expansion clamp)
- S-007l: HUD micro-fix â€” vertical centering of status/input/icons/medallion (alignment only, no sizing/behavior change)
- S-007m: HUD micro-fix - vertical-align input TextBox content internally (verified: VerticalContentAlignment="Center" and VerticalAlignment="Center" were already present since S-007h/S-007l; no overriding transforms in code-behind; no source change required)
- S-007n: HUD micro-fix - custom minimal TextBox template so placeholder/typed text center vertically (TEMPLATE path; BorderElement, ContentElement, PlaceholderTextContentPresenter part names exact; no FALLBACK)
- S-008: Provider-agnostic planner adapters + capability flags (Gemini/OpenRouter/Nemotron adapters, video gated to Gemini only, ProviderRouter fallback chain on rate-limit/error, all-fail -> noop; ICloudPlanner facade kept)
- S-008b: Hybrid ActionExecutor â€” SafeCatalog structured intents (no free-form shell), direct-first mechanism ladder (API/COM -> vetted launch -> UIA -> Win32 message -> synthesized input/clipboard -> vision coords), DPI-scaled canvas-relative mapping, multi-step drag, clipboard-restoring paste; blocked/unknown intents return failed receipts without invoking
- S-008c: Real per-window capture + measurement-only grounding â€” target-HWND-only capture (Windows.Graphics.Capture with PrintWindow fallback, positive per-window bounds, no desktop capture), ExclusionList (terminals/editors/OpenCode/own HUD never captured), UIA raw measurements (raw ControlType, no role guessing, no pressable set) + OCR via existing ScreenMapper, UIA-first IoU merge preserving boxes/confidence/provenance, GroundingService orchestration
- S-009: Orchestrator loop â€” HUD events (PromptSubmitted/StopRequested/ConfirmationDecided/SettingsRequested) wire per-window capture -> grounding -> provider-router planning -> mandatory SafetyPolicy gate (Blocked stops, NeedsConfirmation awaits HUD decision) -> executor -> SettleWatcher -> target-window re-capture + diff/UIA-state verification; stop cancels current execution cleanly; all tests use in-memory fakes (no network/keys)
- S-009b: Orchestrator wired to live HUD â€” OrchestratorBootstrapper composes real Win32WindowProvider/GroundingService/SafetyPolicy/ActionExecutor/SettleWatcher/SettleVerificationService + HudOrchestratorAdapter bridging HudWindow events/status; App.OnLaunched starts orchestrator and stops on exit; missing API key degrades to safe no-op planner (no crash)
- S-009c: Runtime UX correctness + human-facing status + fail-fast + local-first routing â€” single running step text with fixed-track clipped bar below it, fixed pill size while running (TranslateTransform highlight, no layout animation); StatusNarrator friendly phase map only in HUD/StatusChanged; no-key fails fast once with idle nudge, transient planner errors bounded to 2 attempts; anchored LocalIntentRouter (local intents skip cloud but still pass SafetyPolicy + execute/settle/verify); tests cover router, fail-fast, status copy
- S-010: Settings + real provider/key wiring + live planner reload - non-secret preferences persisted to %LOCALAPPDATA%/SplashDown/settings.json (selected provider, per-provider model id, theme, shortcut, show-in, open-at-login, voice, ask-before, access; API keys never written to disk/settings/code); API keys stored only in Windows Credential Manager via PasswordVault (SplashDown.<provider> resource, provider user name); in-pill "Your AI" sub-form (provider/model/API key, Save, Test connection, Back) with friendly result text; Save stores key, persists prefs, reloads the running planner thread-safely without restart, collapses the sub-form and clears the no-key nudge when a key is present; Test connection sends live "reply ok" through the selected provider and reports "Connected." or "Couldn't connect. Check the key/provider."; other settings rows persist toggles/cycles; tray deferred to optional S-011; unit tests use fake vault/secret store/transport (no network, no real keys)
- S-010b: Failures observable via run diagnostics + responses/errors surfaced + provider/model/key correctness — `IRunLog` (Orchestration) over `IRunLogSink` (Cloud) with `FileRunLog` appending timestamped phase lines to `%LOCALAPPDATA%/SplashDown/logs/run.log` (phase, provider, model, HTTP status, exception type+message, truncated ~2000-char raw response, parsed intent count+types, safety decision, mechanism, receipt status, verification result; registered secrets + patterns redacted, API key never logged); injected through Orchestrator, ProviderRouter, adapters, transport and OrchestratorBootstrapper; `PlannerResponse.RawText` surfaced via `IHud.ShowResult` and stored as `HudWindow.LastAnswer`, while failures keep friendly status copy plus a subtle `Details` affordance revealing the real logged error; Settings diagnostics viewer shows last ~50 log lines, last raw response and last error with `Copy` and `Open log folder`; Gemini default model is `gemini-helium`, OpenRouter/Nemotron have no guessed default and require a non-empty model id validated on Save; adapters use each provider's saved model and `ReloadPlanner` rebuilds from selected provider + saved model + saved key; key saved under `SplashDown.<selected provider>` and provider combo switches load that provider's saved model and key-saved indicator (never echoing the key); tests added for defaults, persistence, run log redaction/tail/failures, and response surfacing; bounded A-N regression sweep run after commit
- S-010c: Non-finite JSON crash fix + divide-by-zero guards - `SafeJson` (Cloud) is now the only serializer for provider request bodies: `Finite` maps NaN/Infinity to a fallback, `Serialize<T>` registers finite double/float converters so non-finite values are written as finite numbers and never throw, and `Sanitize` walks `PlannerRequest`/grounding elements to clamp boxes before serialization; Gemini and OpenAI-compatible adapters plus the grounding element map all route through it. Guards added at the sources: `GroundingMerger.ComputeIoU` returns 0 for non-finite/zero-union boxes (clamped [0,1]), `ScreenMapper` emits finite non-negative boxes and confidence clamped to [0,1], `SettleVerificationService.ComputeDifferenceRatio` returns finite 0 for zero total, and `CanvasRect.MapNormalized` returns a finite origin for zero/non-finite/huge rects. Tests cover NaN/Infinity serialization, zero-area IoU, zero-total diff, zero-size canvas and the live NaN-grounding adapter regression
- S-010d: Robust response parsing + clean error/result surfacing + fail-fast latency - provider payloads are now parsed from the real shapes: Gemini candidate parts (text, functionCall args, thought parts skipped), OpenAI tool_call arguments first then message content, with intent envelopes, bare arrays, JSON string literals, markdown fences and nested wrappers unwrapped; intent mapping tolerates missing optional fields, alias names (`action_type`/`elementId`) and top-level optional arguments. A reply with no intents that is natural language becomes an answer (`PlannerResponse.IsAnswer`/`AnswerText`) instead of a failure, and `PlannerText` guarantees raw JSON is never surfaced. The orchestrator calls `ShowResult` only for answers, never for plan JSON, and the HUD suppresses JSON as a final defense; details keep showing the readable exception summary from the run log, while raw response text stays in `IRunLog`. Latency is bounded: HTTP 400/401/403/404 raise a non-retryable `CloudPlannerHttpException`, the router stops the fallback chain immediately, and the orchestrator retries only 429/5xx/transient failures (max 2 attempts) with a 20s per-attempt timeout so timeouts cannot stack; Thinking… is shown immediately. Tests cover Gemini/OpenAI fixtures, natural-language answers, malformed replies, JSON never reaching ShowResult, 404 single-attempt and 429 bounded retry

## Planned
- Tray icon + app lifecycle (app starts to tray; tray opens main settings window) - DEFERRED to optional S-011: settings are self-contained in the pill (S-007k/S-010).

## Next Task
- S-010d complete; tray deferred (S-011 optional).
