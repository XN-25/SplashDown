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
