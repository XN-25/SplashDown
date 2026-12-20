# SplashDown State

## Current Status
- Project: SplashDown (Rebuild of Wakey)
- Phase: HUD Visual Refinement (logo, remove status dot, glass translucency, purple glow animation, light+dark themes) Complete
- Build Status: Passing (`dotnet build` 0 warnings, 0 errors; `dotnet test` 66/66 passed across 6 test projects)
- HUD mode: three-state (collapsed pill + expanded input + expanded confirm). S-007b's "non-interactive by design" stance is SUPERSEDED.
- Brand mark: monochrome upright solid ROCKET silhouette with porthole drawn in XAML inside a circular chip; the full detailed B&W logo is DEFERRED to packaging (S-008+) and will be derived from this locked mark. Do NOT generate raster assets now.
- HUD surface: translucent glass with hairline border, subtle top inner highlight, and a slow animated purple glow bloom (no status dot; status conveyed by text color only).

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
- S-007f: HUD visual refinement (logo, remove status dot, glass translucency, purple glow animation, light+dark themes)

## Next Task
- S-007g