# SplashDown State

## Current Status
- Project: SplashDown (Rebuild of Wakey)
- Phase: Runtime UX Correctness + Human Status + Fail-Fast + Local-First Routing (S-009c) Complete
- Build Status: Passing (`dotnet build` 0 warnings, 0 errors; `dotnet test` 299/299 passed across 7 test projects)
- HUD mode: single morphing pill (collapsed idle + expanded inline input/running + expanded confirm). S-007b's "non-interactive by design" stance is SUPERSEDED.
- Brand mark: REAL raster `Assets/rocket.png` (white glyph on solid black) inside a fixed black 36x36 disc (CornerRadius 18), visible in light and dark. The S-007f vector-rocket seed and the S-007f glow/glass/expanded-card are superseded.
- HUD surface: single translucent blue-tinted pill with hairline border, faint top inner highlight, traveling blue border line (animated only in expanded/running/confirm states; frozen while collapsed), and a soft outer shadow. No status dot; status conveyed by text color only.

## Locked Decisions
- Stack: WinUI 3 + .NET 8
- AI: Gemini 4 Helium (Cloud)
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
- S-007i: HUD micro-fix (settings drawn 2x2 grid, icon cutoff fix, pure-white primary) [CANCELLED — superseded by S-007j; the settings control was deleted so the grid/cutoff work was not needed]
- S-007j: HUD micro-fix — remove settings button from pill (settings move to system tray / main window) [superseded by S-007k: settings reintroduced inside the pill with a redesign]
- S-007k: HUD settings-in-pill redesign (equalizer toggle, scrollable placeholder panel, Enter-submits replaces send button, upward expansion clamp)
- S-007l: HUD micro-fix — vertical centering of status/input/icons/medallion (alignment only, no sizing/behavior change)
- S-007m: HUD micro-fix - vertical-align input TextBox content internally (verified: VerticalContentAlignment="Center" and VerticalAlignment="Center" were already present since S-007h/S-007l; no overriding transforms in code-behind; no source change required)
- S-007n: HUD micro-fix - custom minimal TextBox template so placeholder/typed text center vertically (TEMPLATE path; BorderElement, ContentElement, PlaceholderTextContentPresenter part names exact; no FALLBACK)
- S-008: Provider-agnostic planner adapters + capability flags (Gemini/OpenRouter/Nemotron adapters, video gated to Gemini only, ProviderRouter fallback chain on rate-limit/error, all-fail -> noop; ICloudPlanner facade kept)
- S-008b: Hybrid ActionExecutor — SafeCatalog structured intents (no free-form shell), direct-first mechanism ladder (API/COM -> vetted launch -> UIA -> Win32 message -> synthesized input/clipboard -> vision coords), DPI-scaled canvas-relative mapping, multi-step drag, clipboard-restoring paste; blocked/unknown intents return failed receipts without invoking
- S-008c: Real per-window capture + measurement-only grounding — target-HWND-only capture (Windows.Graphics.Capture with PrintWindow fallback, positive per-window bounds, no desktop capture), ExclusionList (terminals/editors/OpenCode/own HUD never captured), UIA raw measurements (raw ControlType, no role guessing, no pressable set) + OCR via existing ScreenMapper, UIA-first IoU merge preserving boxes/confidence/provenance, GroundingService orchestration
- S-009: Orchestrator loop — HUD events (PromptSubmitted/StopRequested/ConfirmationDecided/SettingsRequested) wire per-window capture -> grounding -> provider-router planning -> mandatory SafetyPolicy gate (Blocked stops, NeedsConfirmation awaits HUD decision) -> executor -> SettleWatcher -> target-window re-capture + diff/UIA-state verification; stop cancels current execution cleanly; all tests use in-memory fakes (no network/keys)
- S-009b: Orchestrator wired to live HUD — OrchestratorBootstrapper composes real Win32WindowProvider/GroundingService/SafetyPolicy/ActionExecutor/SettleWatcher/SettleVerificationService + HudOrchestratorAdapter bridging HudWindow events/status; App.OnLaunched starts orchestrator and stops on exit; missing API key degrades to safe no-op planner (no crash)
- S-009c: Runtime UX correctness + human-facing status + fail-fast + local-first routing — single running step text with fixed-track clipped bar below it, fixed pill size while running (TranslateTransform highlight, no layout animation); StatusNarrator friendly phase map only in HUD/StatusChanged; no-key fails fast once with idle nudge, transient planner errors bounded to 2 attempts; anchored LocalIntentRouter (local intents skip cloud but still pass SafetyPolicy + execute/settle/verify); tests cover router, fail-fast, status copy

## Planned
- Tray icon + app lifecycle (app starts to tray; tray opens main settings window) — DEFERRED indefinitely: settings are now self-contained in the pill (S-007k).

## Next Task
- S-010: settings + system tray + live API key entry (deferred; HUD/App wiring)
- S-009c (runtime UX + human status + fail-fast + local-first routing) completed in this pass; see Completed Tasks
