# SplashDown Tasks

## S-000: Scaffold Solution
- **Goal:** Create the base .NET solution and project structure.
- **Allowed:** Creating `SplashDown.sln`, adding empty class libraries and test projects (`SplashDown.Core`, `SplashDown.Safety`, `SplashDown.Screen`, `SplashDown.SettleWatcher`, `SplashDown.Automation`, `SplashDown.Cloud`, `SplashDown.App`), and setting up project references.
- **Forbidden:** Implementing any actual logic, UI, API keys, or external dependencies.
- **Done When:** `dotnet build` succeeds on the empty solution.

## S-001: Core Contracts
- **Goal:** Define the shared interfaces and models (ActionReceipt, PolicyResult, etc.).
- **Allowed:** Modifying `SplashDown.Core`.
- **Done When:** All other projects compile against these interfaces.

## S-006: Cloud Planner / Gemini Client
- **Allowed:** `src/SplashDown.Cloud`, `tests/SplashDown.Cloud.Tests`

## S-007: Runtime HUD shell
- Goal: Create compact bottom-left WinUI 3 HUD.
- Allowed: src/SplashDown.App only.
- Forbidden: engine modules, cloud logic, safety logic.
- Done when: HUD positions above taskbar, topmost, DPI-aware, shows status text/color.

## S-007c: HUD window behavior state machine + global hotkey
- **Allowed:** `src/SplashDown.App` only.

## S-007d: HUD interactive controls + events
- **Allowed:** `src/SplashDown.App` only.

S-007e: HUD correctness + reference layout + light/dark + interactivity (supersedes S-007d placeholder). Allowed: src/SplashDown.App only.

S-007f: HUD visual refinement (logo, remove status dot, glass translucency, purple glow animation, light+dark themes). Allowed: src/SplashDown.App only.

S-007g: HUD rebuilt to single-pill reference look (blue tint, traveling border line, inline input, settings gear, REAL rocket.png logo, light+dark). Supersedes S-007f glow/glass and the separate expanded card and the vector-rocket seed. Allowed: src/SplashDown.App only.
S-007h: HUD visual refinement pass 2 (rocket disc-crop, gear pin-right, remove stray close, icon buttons, larger pill, in-pill running state, white dark-mode text, collapsed-static border line). Allowed: src/SplashDown.App only.

S-007i: HUD micro-fix (settings drawn 2x2 grid, icon cutoff fix, pure-white primary). Allowed: src/SplashDown.App only.

S-007j: HUD micro-fix — remove settings button from pill (supersedes/cancels S-007i). Settings access relocated to a future system-tray + main-window task. Allowed: src/SplashDown.App only.

S-007k: HUD settings-in-pill redesign (equalizer toggle, scrollable placeholder panel, Enter-submits replaces send button, upward expansion clamp). Allowed: src/SplashDown.App only.

S-007l: HUD micro-fix — vertical centering of status/input/icons/medallion (alignment only, no sizing/behavior change). Allowed: src/SplashDown.App only.

S-007m: HUD micro-fix — vertical-align input TextBox content internally (one property, no layout changes). Allowed: src/SplashDown.App only.

S-007n: HUD micro-fix — custom minimal TextBox template so placeholder/typed text center vertically (default template top-aligns presenters). Allowed: src/SplashDown.App only.

S-008 provider adapters+capability flags (NOW); S-008b hybrid executor; S-008c real capture+grounding; S-009 orchestrator; S-010 settings+tray (deferred). Prior S-008/S-009 settings/tray placeholders are superseded by S-010.

S-008b: hybrid executor complete (SafeCatalog structured intents, direct-first mechanism ladder API/COM -> vetted launch -> UIA -> Win32 -> synthesized input/clipboard -> vision coords, DPI/canvas-relative mapping, multi-step drag); next S-008c real capture+grounding. Allowed: src/SplashDown.Automation + tests/SplashDown.Automation.Tests only.

S-008c: per-window capture + measurement-only grounding complete (Win32WindowProvider per-HWND Windows.Graphics.Capture with PrintWindow fallback, ExclusionList for terminals/IDEs/OpenCode/own HUD, UIA raw measurements + OCR confidence merge, GroundingService orchestration); next S-009 orchestrator. Allowed: src/SplashDown.Screen + tests/SplashDown.Screen.Tests only.

S-009: orchestrator loop complete (HUD events -> per-window capture -> grounding -> planner -> SafetyPolicy gate -> executor -> settle -> re-capture + diff/UIA verification; stop cancels current execution); next S-010 settings+tray (deferred). Allowed: src/SplashDown.Orchestration + tests/SplashDown.Orchestration.Tests + solution/docs only.

S-009b orchestrator wired to HUD; next S-010 settings+tray+live-key.

S-009c complete; next S-010 settings+tray+live-key.

S-010 complete; tray deferred (S-011 optional).

S-010b complete.

S-010c complete.

S-010d complete.

S-010e complete.

S-010f complete (combined resilience + settings dropdowns).

S-010h complete.

S-010i complete.

S-010j complete; next S-011 voice.

S-013 M1 complete: Gemini 4 Live WebSocket client (ILiveWebSocket/ClientWebSocketTransport, GeminiLiveProtocol, GeminiLiveClient, offline fakes + opt-in live smoke) and Gemini catalog upgrade (gemini-3.8-flash default, gemma-4-31b-it backup/auto-fallback, model-specific thinking normalization, legacy gemini-helium migration).

S-013 M2 complete: Gemini 4 Live hybrid actor + REST head + safe executor, 5-minute sticky provider fallback cooldown, Live session abstraction/tool bridge, and offline hybrid/cooldown tests.

S-013b complete: Live chunk turn-counting + accumulated transcript, grounding cap/filter/rounding and JPEG screenshot compression, key-combo target focus + post-action settle floor, Live visual verification semantics + fresh frame/note, click_element coordinate validation, and HUD immediate running state / stale outcome reset / Esc stop.

S-014 complete: Set-of-Marks numbered visual tags [1]..[50] on Live screenshots (pure-C# cyan 2px border + dark [N] badge glyphs, giant-wrapper filtering, IoU dedupe, 50-tag cap, safe original-PNG fallback) plus click_tag/type_into_tag routed through SafetyPolicy -> ActionExecutor -> SettleWatcher -> verification; whole-word SafetyPolicy confirmation matching (ActionType excluded, bank/banking/transfer added, blocked substring scan and script/.exe checks preserved); ICanvasAwareActionExecutor injects the real captured-window CanvasRect (dpiScale 1.0); Gemini catalog fallback chain is gemini-3.8-flash -> gemini-3.5-flash-lite -> gemma-4-31b-it; normalized 0..1 or 0..1000 coordinates; honest Live completion gating (nudge once after failed/no-success actions then ExecuteFailed, never false Success/Done, pure Q&A still completes); 25-action Live cap and 25-step REST cap; offline regression tests; locked 5-step Skydive architecture recorded: Live Voice/Eyes, Decision 1 Judge, 3.8-Flash Doer/Planner, 3.5-Flash-Lite / gemma-4 / gpt-oss-120b fallbacks, Hydrogen Rescue, Recipe Memory.

S-015 complete: Gemini Decision 2 Judge gate (IGoalJudge + GeminiDecisionClient over /v1beta/decisions with x-goog-api-key header only, gemini-decision-2 -> gemini-decision-1 404/unavailable fallback, goal_achieved noul question threshold 0.65, Simple/Hard choice difficulty, >350KB JPEG compression, safe WasEvaluated=false on missing key/transport/parse errors, no secret or image blob logging), wired into Live done (rejects with ok=false/achieved=false plus fresh annotated frame up to 2 times, third rejection ends VerifyFailed and never Success/Done) and REST completion/repeat/legacy completion (judge rejection adds 'Judge check: goal not yet visibly achieved' and replans; step-25 rejection ends VerifyFailed); Live plain TurnComplete after any action never completes early (exact next-tool/done nudge up to 3 times then ExecuteFailed; pure Q&A still completes); Live re-grounds and refreshes [1]..[50] tags plus updatedTags and fresh annotated frame after every action; built-in Windows OCR (WindowsOcrProcessor via Windows.Media.Ocr with safe empty fallback) wired into bootstrapper; REST Doer batches 1-5 sequential intents with per-step re-capture/re-ground and immediate mid-batch bailout on failure or target-window disappearance, Set-of-Marks annotated planning screenshot, and judge-gated completion; Live instructions add fullscreen button/F11 and multi-step visual confirmation rules; adapter schemas maxItems=5 with 1-5-step guidance; synthesized click focus settle delay 150ms; offline tests added (GeminiDecisionClient wire/fallback/errors, WindowsOcrProcessor safe fallbacks, REST batching/judge/caps, Live premature-exit/judge/re-grounding); build 0 warnings/0 errors; tests 569/569 passed; no new NuGet packages.
S-016 complete: Live nudge reset + atomic type_at_coords + editable-only caret click + Live-to-Doer handoff + Groq gpt-oss-120b adapter with router capability gate + Decision 2 difficulty routing + Hydrogen rescue - Live plain-text nudge budget resets on every tool call; type_at_coords(text, x, y, press_enter) clicks normalized canvas coordinates and types atomically (type_text also accepts an optional x/y pair); SynthesizedInputInvoker only auto-clicks editable/text controls (Edit/Document/TextBox/RichEdit/ComboBox, never Pane/Window/Group) and prefers explicit canvas coordinates over element bounds. Live now hands off to the REST Doer instead of aborting on cannot_do, plain-text nudge limit, 3 consecutive action failures (2 for Hard goals), unverified done, or 3 Judge rejections (logged '[live] escalate=doer reason=...'), while SafetyPolicy Blocked, user denial/cancellation and CannotSeeWindow stay terminal; the 5-minute Live cooldown is limited to transport/connection/socket/goAway/quota/timeout reasons. Groq (api.groq.com, bigram 'openai/gpt-oss-120b') is a text-only OpenAI-compatible adapter (SupportsImages=false): ProviderRouter logs '[router] skip groq/openai/gpt-oss-120b reason=no-grounding-for-text-only-model' when grounding is empty, otherwise strips screenshots/video, and EndpointPairing rejects Gemini-native ids on Groq and the Groq id on other providers. Decision 2 classifies Simple/Hard before Live, logs '[judge] difficulty=...', appends '[Planner Strategy: complex multi-step goal - check tabs systematically and scroll down before switching]' and lowers the Live failure threshold to 2 for Hard. Hydrogen Rescue ('gemini-4-hydrogen', rescue-only in EndpointPairing, never in ModelCatalog) runs once per goal after 2 Doer failures with a fresh annotated frame, grounding, history and failure reasons, and its intents still pass SafetyPolicy -> ActionExecutor -> SettleWatcher -> Judge. Offline tests cover Live tool mapping/coords, catalog coercion, invoker click guards and canvas typing, router skip/strip, Groq adapter/pairing/catalog, difficulty guidance/threshold, nudge reset, cannot_do escalation and rescue execution; build 0 warnings/0 errors; tests 595/595 passed; no new NuGet packages.
S-016b complete: Decisions API v1beta wire format fix + unverified done guard + Set-of-Marks interactive priority - GeminiDecisionClient now serializes every input text as {type:'text',text} and every image as {type:'image',data,mime_type} (never bare strings or generateContent inlineData/mimeType), and the difficulty choice question uses a criteria map instead of a choices array, fixing the HTTP 400s logged by the Decision 2 judge. The Live done path now tracks anyActionVerified and refuses to report live-done when the judge returned WasEvaluated=false while no action succeeded/verified, the last action failed, or no action was taken, escalating with reason=judge-unavailable; DecideRestCompletionAsync applies the same rule using per-goal restHadFailure/restAnyVerifiedSuccess instead of silently reporting Done. Set-of-Marks now caps at 80 tags and scores UIA text inputs +6, other interactive UIA controls +4, names +1, and OCR elements only +1 so tiny OCR labels can no longer displace real textboxes/buttons; badge font scale is 2/1. Added opt-in SPLASHDOWN_DECISION_SMOKE smoke test (skipped by default) and offline wire-shape/priority/cap/unverified-done tests; build 0 warnings/0 errors; tests 598/598 passed; no new NuGet packages.
S-017 complete: native Gemini 4 Live voice mode (Ctrl+Alt+V, mic button, 24kHz playback, SpeakReplies) - Live protocol now sends inputAudioTranscription in setup, realtime 16kHz PCM audio chunks plus audioStreamEnd, parses inputTranscription text and decodes inline audio base64 into AudioPcmBytes (malformed base64 safely null), and GeminiLiveClient logs only chunk byte counts. New Orchestration voice contracts (IAudioRecorder/IAudioPlayer/SpeakRepliesMode) are implemented by Win32 winmm backends: a 16kHz mono 16-bit waveIn recorder capped at 30s with a friendly no-microphone failure, and a queued 24kHz mono waveOut player whose Stop() resets the device immediately and whose failures degrade silently. Orchestrator queues voice PCM on the same prompt queue as text (SubmitVoiceAudio), streams 32KB chunks to Live, accumulates input transcription so the transcript drives the Judge/escalation/log, plays 24kHz replies only when SpeakReplies allows (Always / When spoken to / Off, typed prompts silent by default), and stops playback on cancel. HUD adds a Voice mic button and Speak replies settings row, registers Ctrl+Alt+V when voice is enabled, toggles recording with Listening/Thinking states, cancels on Esc, and the bootstrapper wires Win32AudioPlayer plus VoiceAudioSubmitted -> SubmitVoiceAudio. Offline tests cover setup/audio wire shapes, transcript/PCM parsing, malformed base64, voice chunking/transcript-to-judge/playback modes and settings persistence; build 0 warnings/0 errors; tests 606/606 passed; no new NuGet packages.
S-017b complete: retarget window on app/URL launch + voice fallback empty-goal fix + Live caps - Orchestrator now detects launch-style actions (launch_app/open_url/web_search, plus key_combo enter/win+r) and re-resolves the capture target after a successful action in ProcessIntentAsync (with a >=700ms launch settle before verification), in the Live RunLiveIntentAsync loop (before grounding/tag refresh), and in the REST batch loop (before the next step/Judge); key combos only retarget when the foreground HWND actually changed. Voice-to-Doer handoff now always carries a non-empty goal: EffectiveVoiceGoal() feeds EscalateToDoer and every FallbackToRest path (timeout/socket/goAway/turn/event/catch), ProcessCloudGoalAsync guards the REST goal for voice prompts, and IsRetryable treats ArgumentException as non-retryable so an empty command can no longer burn three attempts. MaxLiveTurns is 25 and MaxLiveEvents is 800, and the Live instruction tells the model to call launch_app directly instead of Win+R/Start-menu searching. Offline tests cover Live and REST launch retargeting (new foreground window vs pinned old HWND) and voice fallbacks with and without a transcript; build 0 warnings/0 errors; tests 610/610 passed; no new NuGet packages.
S-018 complete: UI cleanup + real controls (hide mic when voice off, remove placeholder rows, real shortcut editor, open-at-login, Gemini/Groq labels) - VoiceButton is visible only in ExpandedInput while idle and Voice-enabled (HudOutcome.ShouldShowMicButton), and toggling Voice immediately refreshes visibility plus the Ctrl+Alt+V registration. Removed the non-functional Ask before, Access and Show SplashDown in rows/chips/handlers and their AppSettings fields (old settings.json fields are ignored on load), and padded SettingsRowsPanel so the scrollbar cannot clip row chevrons. HotkeySettings.TryParse parses canonical Ctrl/Alt/Shift/Win + key combos (Space, A-Z, 0-9, F1-F12, Tab, Enter) and the new Shortcut sub-panel offers presets, direct key capture, Save with conflict rollback (friendly 'already in use' copy) and Reset defaults; startup registration parses the persisted summon and voice shortcuts. StartupRegistration adds IStartupRegistration/WindowsStartupRegistration over HKCU Run with a quoted executable path, and the Open-at-login toggle applies it with rollback on failure (in-memory fakes in tests, never the real registry). Provider labels now read Gemini (Required), Groq (Optional Â· Recommended) and Free auto (Recommended), with required/optional key-status copy and a Gemini reminder after saving another provider. Offline tests cover hotkey parsing, startup quoting/toggle rollback, mic visibility and settings persistence; build 0 warnings/0 errors; tests 629/629 passed; no new NuGet packages.
S-019 complete: REST repeat-to-Hydrogen rescue loop fix + Gemini/Groq-only providers - In ProcessRestGoalAsync a repeated action rejected by the Judge now increments restFailures, records a repeat-failure reason in history, and either continues before rescue, invokes the one-shot Hydrogen rescue at 2 repeats, or terminates honestly with VerifyFailed at 3 (never loops the same click); Gemini REST instructions now allow click_coords as a fallback after a failed/repeated element id and tell read/review/summarize goals to answer once the content is visible. OpenRouter and Nemotron are removed everywhere: ModelCatalog.ProviderIds is ['gemini','groq'] (Groq = openai/gpt-oss-120b), ProviderConfig/EndpointPairing only know Gemini (incl. gemma-4-31b-it and rescue-only gemini-4-hydrogen) and Groq, their adapters are deleted, AiProviderCatalog is [Gemini, Groq] with legacy openrouter/nemotron/free-auto selections migrating to Gemini and unknown model keys dropped, the HUD provider dropdown has only Gemini (Required) and Groq (Optional Â· Recommended), and bootstrap/save/free-auto special-casing is gone while AllowCrossProviderFallback still lets Gemini fail over to Groq when grounding exists. Offline tests cover repeat->rescue->VerifyFailed, Gemini->Groq fallback, provider-id strictness, legacy settings migration and bootstrapper chains; build 0 warnings/0 errors; tests 627/627 passed; no new NuGet packages.
