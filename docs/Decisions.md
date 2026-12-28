# SplashDown Decisions

## Project Identity
- Name: SplashDown (Rebuild of Wakey)

## AI & Cloud
- AI Provider: Gemini 4 Helium (Cloud)
- No local LLMs. "Local" means offline macro bot + SettleWatcher + Screen Mapper.
- Removed Hugging Face auditor (caused delays).

## Architecture Rules
- Stack: WinUI 3 + .NET 8
- No raw shell execution from the model (use structured actions).
- Use SettleWatcher to prevent screenshot spam.
- API keys entered in-app, not in .env files.

## UI Modes

SplashDown has two UI modes:

1. SetupWindow
   - Normal WinUI 3 window.
   - Used for first-run, settings, API keys, model selection, privacy, personas, logs, diagnostics.

2. RuntimeHud
   - Compact floating pill/card.
   - Anchored bottom-left, just above the Windows taskbar.
   - Topmost during standby and task execution.
   - Uses screen work area, not full screen bounds.
   - Must respect DPI scaling and multi-monitor setups.
   - Expands only for confirmations, errors, or detailed status.
   - Should not behave like a normal full app during runtime.

Runtime flow:
- Standby: compact HUD.
- Listening/processing: HUD changes color/status.
- Risky action: HUD expands with Confirm/Cancel.
- Setup/settings: normal app window.
## Provider & Execution Decisions (S-008)
- Planner is PROVIDER-AGNOSTIC: Gemini Helium (default), OpenRouter (gateway to Nemotron/DeepSeek/etc.), Nemotron direct. No paid Gemini Neon. Fallback chain on rate-limit/error.
- Video is CAPABILITY-GATED: only Gemini adapters may send video; non-Gemini adapters NEVER send video (use stills). Core pipeline runs on screenshots everywhere.
- Executor is DIRECT-FIRST HYBRID: prefer API/protocol/COM, then vetted parameterized launch/command, then UIA, then Win32, then SendInput/clipboard, then vision coords. Commands come from a SAFE CATALOG of structured intents; NEVER raw model shell.
- Voice = native Gemini 4 Live audio (push-to-talk 16 kHz mono PCM in, `inputAudioTranscription`, 24 kHz mono PCM replies out). Reply playback is conditional on SpeakReplies (`Always` / `When spoken to` / `Off`); typed prompts stay silent by default. Win32 `waveIn`/`waveOut` only, no new packages.
- Capture hygiene: per-window capture of target app only; exclude OpenCode/terminal/IDE/own HUD; redact sensitive regions.
- Orchestrator owns subagent/parallel structure; model fills turns. SafetyPolicy + SettleWatcher + verification stay deterministic authority.

## Hybrid Core & Fallback Cooldown (S-013 M2)
- Hybrid actor: Gemini 4 Live drives the desktop one safe tool call at a time; every action still passes ISafetyPolicy, SafeCatalog/ActionExecutor, SettleWatcher and IVerificationService. Live may consult the REST planner ("head") for complex screens; it never bypasses the deterministic execution authority.
- Live is preferred for Gemini/free-auto when a Gemini key exists. Any Live transport/setup failure sets a 5-minute Live cooldown and immediately falls back to the REST loop.
- Provider routing uses a 5-minute sticky cooldown per provider/model after a retryable failure followed by a successful fallback. Expired entries restore primary ordering; diagnostic pings bypass it; an all-cooled-down state clears the map rather than locking the user out.

## S-014: Set-of-Marks + Honest Live Completion + Skydive Architecture Lock
- Visual tags: Set-of-Marks overlays select up to 50 visible elements (`[1]..[N]`), skip tiny/non-finite boxes and >70% giant wrappers (except Edit/Document/TextBox), prioritize named interactive controls, dedupe IoU >= 0.90, and draw cyan 2px borders with dark `[N]` badges on RGBA pixels. Annotated PNG frames are sent to Live separately; original frames stay authoritative for settle verification. UIA boxes are screen physical pixels while OCR boxes are frame-local.
- Tag tools: `click_tag(tag)` and `type_into_tag(tag, text, press_enter)` resolve the tag center from the latest screenshot and still go through `ISafetyPolicy` -> `SafeCatalog`/`ActionExecutor` -> `SettleWatcher` -> `IVerificationService`; unknown tags return a tool error and never execute.
- Safety: blocked substrings scan all fields conservatively; confirmation keywords add `bank`, `banking`, `transfer`, do not scan `ActionType`, and match whole words only in Target and parameter keys/values (`coords`/`word`/`order`/`record` stay allowed, `rd c:\\temp` still requires confirmation). Script extension and `.exe`+args confirmation checks remain.
- Canvas mapping: `ICanvasAwareActionExecutor` injects the captured window's real physical-pixel `CanvasRect` (dpiScale 1.0) so canvas-relative click/drag/vision targets resolve against the target window, falling back to the default resolver for null/invalid rects.
- Models: Gemini chain is `gemini-3.8-flash` (primary) -> `gemini-3.5-flash-lite` (fast vision fallback) -> `gemma-4-31b-it` (third fallback); free-auto routing keeps the same ordering across keyed providers.
- Coordinates: `click_coords`, `drag`, and `click_element` accept pairs in 0..1 or 0..1000 (normalized by /1000 when either component is outside 0..1), reject negative/>1000, preserve strict non-finite rejection for `click_element`/`drag`, and keep legacy `click_coords` NaN/Infinity sanitization to `"0"`.
- Honest completion + caps: Live tracks attempted/successful actions and the last failure; `done` or text completion after failed/no-success actions is nudged once, then ends with `StatusPhase.ExecuteFailed` (never false Success/"Done."); pure Q&A still completes. Live action cap is 25 and REST step cap is 25.

## Locked 5-Step Skydive Architecture (S-014)
1. **Live Voice/Eyes** - Gemini Live audio/vision perception with annotated screenshots.
2. **Decision 1 Judge** - deterministic safety/verification authority for risky actions and goal confirmation.
3. **3.8-Flash Doer/Planner** - `gemini-3.8-flash` primary Doer and planner.
4. **3.5-Flash-Lite / gemma-4 / gpt-oss-120b fallbacks** - `gemini-3.5-flash-lite`, `gemma-4-31b-it`, and `gpt-oss-120b` free fallback chain.
5. **Hydrogen Rescue + Recipe Memory** - recovery path plus reusable verified action recipes.

## S-015: Decision 2 Judge Gate + Live Re-Grounding + Windows OCR + Batched REST Doer
- Decision 2 Judge: `IGoalJudge`/`GeminiDecisionClient` posts to `https://generativelanguage.googleapis.com/v1beta/decisions` with `x-goog-api-key` as the only key carrier; primary `gemini-decision-2` falls back to `gemini-decision-1` on 404/unavailable; `goal_achieved` is a `noul` question scored against the 0.65 threshold; difficulty is a `choice` Simple/Hard question; >350KB screenshots are JPEG-compressed; missing key, transport errors and malformed responses return `WasEvaluated=false` and API keys/base64 images are never logged.
- Live judge gate: `done` without any successful action is still nudged/failed as before; with a judge, the latest frame is verified and a rejection returns `ok=false, achieved=false` plus the explicit not-achieved error and a fresh annotated screenshot up to 2 times; the 3rd rejection terminates `StatusPhase.VerifyFailed` and never reports Success or "Done.".
- Live premature-exit fix + re-grounding: plain spoken `TurnComplete` after any action never completes; the model is nudged with the exact "Tool step completed. Inspect the new screenshot and updated tags..." guidance up to 3 times then fails honestly (`ExecuteFailed`), while text-only Q&A still completes on the second turn. After every Live tool action the orchestrator re-captures the target window, calls `GroundAsync`, re-annotates fresh Set-of-Marks tags (`[1]..[50]`), sends the new annotated frame, and includes both `tags` and `updatedTags` in the action response.
- Windows OCR: `WindowsOcrProcessor` decodes frames to Bgra8, runs `OcrEngine.TryCreateFromUserProfileLanguages()` and emits per-line OCR results with union box bounds; empty/invalid inputs and codec/engine failures return an empty list safely. The app bootstrapper injects it in place of the no-op processor and also injects `GeminiDecisionClient` when a Gemini key is available.
- Batched REST Doer + judge: a REST plan may contain 1-5 sequential intents; each later step re-captures and re-grounds before executing, execution/verification failure or target-window disappearance bails out mid-batch immediately, and planning screenshots are Set-of-Marks annotated. REST completion/repeat/legacy completion paths are judge-gated: rejection appends `"Judge check: goal not yet visibly achieved"` and replans; rejection on step 25 terminates `VerifyFailed`.
- Prompts/adapters: Live system instruction covers fullscreen button tags and `f` vs browser-chrome `F11`, complete multi-step flows, and visual confirmation before `done`; provider planner instructions request 1-5 sequential steps with fresh screenshots per step and schemas set `maxItems=5`; synthesized click focus delay is 150ms.
- Verification: `dotnet build SplashDown.sln` 0 warnings / 0 errors; `dotnet test SplashDown.sln --no-build` 569/569 passed across 8 projects (Core 2, Safety 34, Automation 107, Screen 78, Cloud 167, SettleWatcher 11, App 48, Orchestration 122); no new NuGet packages.

## S-016: Live-to-Doer Handoff + Groq Adapter + Difficulty Router + Hydrogen Rescue
- Live failure policy: only `SafetyPolicy.Blocked`, user denial/cancellation (`Stopped`), and `CannotSeeWindow` are terminal. `cannot_do`, the plain-text nudge limit, consecutive action failures (3 normally, 2 for Hard goals), an unverified `done`, and the Judge rejection limit escalate to the REST Doer with `[live] escalate=doer reason=...`. The five-minute Live cooldown is reserved for transport/connection/socket/`goAway`/quota/timeout failures, so a capability escalation does not bench Live for the next goal.
- Live nudge + typing: the plain-text nudge budget resets at the start of every tool-call event. `type_at_coords(text, x, y, press_enter)` performs one atomic click+type (plus optional Enter) through SafetyPolicy -> ActionExecutor -> SettleWatcher -> verification; `type_text` accepts an optional normalized x/y pair. `SynthesizedInputInvoker` prefers explicit canvas coordinates over element bounds and only auto-clicks editable/text controls (Edit, Document, TextBox, RichEdit, ComboBox) before pasting, never a Pane/Window/Group container.
- Groq: `openai/gpt-oss-120b` is a text-only OpenAI-compatible adapter on `https://api.groq.com/openai/v1` (`SupportsImages=false`). `ProviderRouter` skips a text-only adapter when grounding is empty (`[router] skip groq/openai/gpt-oss-120b reason=no-grounding-for-text-only-model`) and otherwise sends a copy with no screenshots or video. `EndpointPairing` rejects Gemini-native ids on Groq and the Groq id on any other provider.
- Decision 2 difficulty routing: before Live, the Judge classifies the goal (`Simple`/`Hard`) and the result is logged as `[judge] difficulty=...`. Hard goals receive `[Planner Strategy: complex multi-step goal - check tabs systematically and scroll down before switching]` and a two-failure Live budget; if Live is unavailable or cooling down the REST Doer handles the goal directly.
- Hydrogen Rescue: `IRescuePlanner` is a one-shot recovery boundary. After two Doer failures (once per goal) the orchestrator logs `[rescue] invoking gemini-4-hydrogen after failures=2` and passes a fresh annotated frame, grounding, history and failure reasons. Returned intents still flow through SafetyPolicy -> ActionExecutor -> SettleWatcher -> verification and the Judge re-checks completion. `gemini-4-hydrogen` is accepted by `EndpointPairing` only with the rescue flag, is absent from `ModelCatalog`, and never enters provider rotation.
## S-017: Native Gemini 4 Live Voice Mode
- Audio input: the Live setup enables `inputAudioTranscription`; captured 16 kHz mono 16-bit PCM is streamed as `realtimeInput.audio` chunks (32 KB) followed by `realtimeInput.audioStreamEnd`. `GeminiLiveClient` logs only chunk byte counts, never PCM or base64.
- Input transcript: `serverContent.inputTranscription.text` accumulates into the active goal, so the Decision 2 Judge, Live-to-Doer escalation and run log all use the spoken command instead of a placeholder.
- Output audio: inline `audio/*` base64 is decoded into `AudioPcmBytes` (malformed base64 is dropped, never surfaced). Playback uses winmm `waveOut` at 24 kHz mono 16-bit through a background drain queue with immediate `waveOutReset` on stop.
- Playback policy: `SpeakReplies` is `Always`, `When spoken to` (default; typed prompts stay silent) or `Off`. The setting persists in settings.json and is normalized on load.
- Capture/UI: Ctrl+Alt+V (registered when Voice is enabled) or the HUD mic button starts/stops `waveIn` capture at 16 kHz; a second press sends the PCM, and Esc cancels. Missing microphones show a friendly message and never crash.
- Privacy: API keys, audio bytes and base64 audio never reach the run log.
## S-019: Provider Consolidation (Gemini + Groq) & Repeat Rescue Policy
- Supersedes the S-008 provider list: the only cloud providers are **Gemini** (`gemini-3.8-flash` -> `gemini-3.5-flash-lite` -> `gemma-4-31b-it`, plus rescue-only `gemini-4-hydrogen`) and **Groq** (`openai/gpt-oss-120b`, text-only). OpenRouter, Nemotron and the `free-auto` virtual provider are removed from the catalog, config, pairing, adapters, HUD and settings.
- `AllowCrossProviderFallback` still works: with grounding available the router may fail over from Gemini to Groq; a text-only Groq request is skipped when there is no grounding and always has screenshots/video stripped.
- Legacy persisted selections (`openrouter`, `nemotron`, `free-auto`) migrate to `gemini`; unknown per-provider model keys are dropped on load.
- REST repeat policy: a repeated action rejected by the Judge counts as a failure. Two repeats invoke the Hydrogen rescue once; a third terminates with `StatusPhase.VerifyFailed` rather than re-clicking the same element forever.

## S-020: App Paths Launch, Running-Pill Cancel, Cooled-Down Retry, and Speed Pass
- App Paths launch: `AppPathResolver` maps friendly aliases (`word` -> `WINWORD.EXE`, `excel` -> `EXCEL.EXE`, `powerpoint`/`ppt`, `outlook`, etc.) and bare executable names through the Windows App Paths registry (HKCU, HKLM, and WOW6432Node). Rooted existing `.exe` paths pass through unchanged. `DefaultProcessLauncher` resolves the name and starts the executable directly with `UseShellExecute = false` and discrete `ArgumentList` entries; no raw shell command strings are ever constructed. Shell activation (`UseShellExecute = true`) is allowed only for vetted `ms-settings:` and absolute `http(s)://` protocol URIs with no arguments. Registry reads and file-existence checks are injectable and offline tests use fakes only.
- Running-pill Cancel: the Close/Stop button stays visible while a run or voice recording is active even when the pill is collapsed, and exposes UI Automation name/tooltip `Stop` while active (`Close` when idle). Clicking it cancels an active recording first; otherwise it raises `StopRequested` to cancel the active run, clears the running state, and restores the ready status.
- Cooled-down retry: when every active provider fails retryably, `ProviderRouter` retries cooled-down providers once as a last resort, logs `all active failed; last-resort retry of cooled-down ...`, and clears the cooldown on success. Non-retryable failures still propagate, cancellation rethrows, diagnostic pings bypass cooldown, and an all-cooled-down state still clears cooldowns as before.
- Warm Live session: `Orchestrator` keeps the Live WebSocket warm across prompts for up to 4 idle minutes and logs `[live] session=reused` on reuse. The session is kept after normal completion and capability escalation, and discarded on goAway, cooldown fallback, transport failure, cancellation, `StopAsync`, and `ResetLiveSession()` (called by `ReloadPlanner` along with cooldown reset). A reused session that fails before an action is attempted reconnects once; a fresh session failure falls back directly.
- Parallel startup + JPEG frames: startup captures once and overlaps grounding, Decision 2 difficulty classification, and Live session acquisition. Annotated frames are encoded to JPEG (max 1280px wide, quality 72) via `AnnotateToJpegAsync` with MIME tracked and passed to compression/Live sends; decode failures fall back to annotated PNG then original bytes. Decision 2 evidence uses max-1280 quality-72 JPEG with `resolution: "medium"` and PNG fallback.
- Grounding + settle: `GroundingService` runs UIA and OCR concurrently against one captured frame and merges UIA-first. Post-action settle polls in ~100ms slices only when a positive `minPostActionSettle` is configured and the screen is not already settled, using a 700ms cap for launch-style actions and stopping early when a launch opens a new foreground window.
- Verification: `dotnet build SplashDown.sln` 0 warnings / 0 errors; `dotnet test SplashDown.sln --no-build` 670/670 passed across 8 projects (Core 2, Safety 34, Automation 128, Screen 84, Cloud 181, SettleWatcher 11, App 85, Orchestration 145); no new NuGet packages.

## S-035: Fix "format" False Block + Groq Qwen Vision Fallback + Key-Mixup Guard + 60s Same-Host Throttle
- `SafetyPolicy` keeps "format" contextual: an exact "format" ActionType or Target, real disk commands (`format c:`, `format /q`, `format-volume`) and format executable/script names (`format.ps1`) stay Blocked, while ordinary text ("cbse format", "make it cbse format", "format paragraph", "formatting") is Allowed.
- Gemini 4 Live stays the primary hybrid driver; Voice I/O, Live loop, Decision 2 Judge and `judgeTiebreaker` are untouched, while Live fallback/escalation (`consult_planner`) prioritizes Groq when keyed. The same-host non-search `open_url` throttle is 60s (was 15s) with `window=60s` in the blocked log and error; search-engine URLs keep the 2-per-8s cap.
- Groq catalog order is `qwen/qwen3.8-27b` (default) -> `openai/gpt-oss-120b`; `EndpointPairing` accepts `qwen/qwen3.8-27b` only on provider `groq` (`api.groq.com`) and rejects it elsewhere.
- `GroqProviderAdapter` enables vision for `qwen/qwen3.8-27b` (`SupportsImages=true`, `SupportsVideo=false`, at most 1 screenshot) and sends `reasoning_effort` `"none"` by default and `"low"` when `PlannerRequest.EnableThinking` is set (`restFailures > 0 || attempt > 1` on REST retries). `openai/gpt-oss-120b` stays text-only (`SupportsImages=false`), strips screenshots/video, and is skipped when grounding is empty. Groq omits `tools`/`tool_choice` when using strict `response_format` `json_schema`; item `required` is `["actionType", "target", "parameters"]` and root `required` is `["intents"]` with `additionalProperties=false`.
- With `AllowCrossProviderFallback == true` and a saved Groq key, the bootstrapper chain is `groq/qwen/qwen3.8-27b` -> `gemini-3.8-flash` -> `gemini-3.5-flash-lite` -> `gemma-4-31b-it` -> `groq/openai/gpt-oss-120b` (even when Gemini is selected); with fallback disabled only the selected provider is used, and without a Groq key the prior Gemini-first order is unchanged.
- `SaveAiSettings`/`TestConnectionAsync` reject `gsk_` Gemini keys and `AIza` Groq keys with friendly messages before storing/testing and without overwriting stored keys; the Gemini diagnostic ping uses `thinkingLevel: "low"`; the HUD clears the API key box on provider switch and Groq copy mentions `qwen/qwen3.8-27b`.

## S-036: Required Groq Setup Guide + Simplified Settings + Ignored Release Artifacts
- Release artifacts are never tracked: `.gitignore` ignores `dist/` and `temp.md`.
- Setup Guide requires both Gemini and Groq keys. The Groq card uses the same accent `Required` pill as Gemini, explains that Groq powers instant fallback and escalation when Google is busy, and shows a compact info-glyph tip to sign in with Google/GitHub because email-only signup can fail. Readiness is computed by the pure `StartGuideWindow.ComputeReadiness(...)` helper (both saved-or-entered keys required) and Finish & Launch rejects missing keys and `gsk_`/`AIza` prefix mix-ups with friendly errors before saving.
- HUD Settings keeps user choice simple: the raw Model picker and Backup toggle are removed. Saving always uses `ModelCatalog.DefaultModel(provider)` and compulsory cross-provider backup (`allowCrossProviderFallback = true`); connection tests use the curated default model. The Provider labels are `Gemini (Primary Voice & Screen)` and `Groq (Fast Fallback & Escalation)`, key indicators mark both `(Required)`, and `YourAiValueText` shows `Gemini + Groq` when both keys are stored without exposing raw model IDs.
- The backend `AllowCrossProviderFallback` flag remains intact (default `true`) so existing Bootstrapper/SettingsStore behavior and tests continue to work; only the UI fixes it to `true`.
