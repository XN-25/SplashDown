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
- Voice = push-to-talk via ON-DEVICE STT -> text (works with every provider). Gemini Live/Duplex optional premium path only.
- Capture hygiene: per-window capture of target app only; exclude OpenCode/terminal/IDE/own HUD; redact sensitive regions.
- Orchestrator owns subagent/parallel structure; model fills turns. SafetyPolicy + SettleWatcher + verification stay deterministic authority.
