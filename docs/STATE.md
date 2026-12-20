# SplashDown State

## Current Status
- Project: SplashDown (Rebuild of Wakey)
- Phase: HUD Correctness + Interactivity + Professional Polish Complete
- Build Status: Passing (`dotnet build` 0 warnings, 0 errors; `dotnet test` 66/66 passed across 6 test projects)
- HUD mode: two-mode (collapsed standby + expanded interactive). S-007b's "non-interactive by design" stance is SUPERSEDED.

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
- S-007e: HUD correctness + interactivity + professional polish

## Next Task
- TBD