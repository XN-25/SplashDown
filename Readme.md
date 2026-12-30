<div align="center">

<img src="docs/images/rocket-squircle.png" alt="SplashDown Logo" width="84" height="84" />

# SplashDown

**A native Windows AI computer-use agent built with WinUI 3 & .NET 8.**  
*Type or speak a command from anywhere — SplashDown sees your active window, grounds UI controls, verifies every step, and operates real desktop apps safely on free-tier APIs.*

[![Platform](https://img.shields.io/badge/Windows-10%20%7C%2011%20(x64)-0078D4?logo=windows)](https://github.com/XN-25/SplashDown/releases)
[![Framework](https://img.shields.io/badge/.NET-8.0%20%7C%20WinUI%203-512BD4)](https://dotnet.microsoft.com/)
[![Release](https://img.shields.io/github/v/release/XN-25/SplashDown?label=Release&color=2ea44f)](https://github.com/XN-25/SplashDown/releases/latest)
[![Tests](https://img.shields.io/badge/Offline%20Tests-1%2C263%20passing-2ea44f)](#building--testing-from-source)

> **Wakey is now SplashDown.** What began as Wakey has been rebuilt from the ground up as a full native WinUI 3 desktop application.  

</div>

<p align="center">
  <img src="docs/images/hero-notch.png" alt="SplashDown Top-Center Dynamic Island Notch HUD" width="90%" />
</p>

---

## Why SplashDown?

- **$0 Running Cost:** Designed exclusively around free-tier cloud APIs (Gemini + Groq) — no paid subscriptions or heavy local LLMs required.
- **Built for Everyday Hardware:** Fast per-window capture, GPU-composited HUD animations, and low memory overhead tuned for modest laptops (reference target: 7th-gen Intel Core i5, 8 GB RAM).
- **Deterministic Safety First:** The AI model only emits structured, vetted intents (`SafeCatalog`) — **never** raw shell commands. Risky actions require explicit user confirmation.
- **Zero-Clutter Native UX:** Lives discreetly as a top-center Dynamic Island notch that expands downward only when needed.

---

## Features

### Dynamic Island Notch HUD & Controls
- **Top-Center Notch UI:** Anchored flush at the top edge of your screen with concave ears, GPU-only smooth expand/contract morphing, downward expansion, and **Light / Dark / System** themes.
- **Global Hotkeys:**
  - `Ctrl+Alt+Space` — Summon & type a command *(customizable in Settings)*.
  - `Ctrl+Alt+V` — Push-to-talk native voice capture (`16 kHz` mono PCM in, gapless `24 kHz` audio replies out with `Always` / `When spoken to` / `Off` modes).
  - `Esc` — Global physical cancel key active while a task or voice recording is running (passes through SplashDown's own automated `Esc` inputs and leaves `Esc` untouched when idle).
- **AI Cursor Ripple Overlay:** Subtle click/drag/scroll visual feedback on screen (automatically suppressed during screenshots).

### Multi-Model Cloud Brain
- **Primary Loop (`gemini-4-live`):** Fresh WebSocket session per prompt with streaming audio/vision perception and 18 structured tools (`click`, `type`, `hover`, `scroll`, `find_ui`, `focus_window`, `open_url`, `open_file`, `save_note`, `system_power`, `consult_planner`, etc.).
- **Fast Fallback & Escalation (Groq + Gemini REST):** Token-optimized **Groq** (`qwen/qwen3.8-27b` vision & `openai/gpt-oss-120b` text-only) and **Gemini REST** (`gemini-3.8-flash` → `gemini-3.5-flash-lite` → `gemma-4-31b-it`), plus `gemini-4-hydrogen` rescue after repeated failures.
- **Independent Visual Goal Judge:** **Gemini Decision 2** (`gemini-decision-2`, fallback `gemini-decision-1`) + `gemini-3.5-flash-lite` tiebreaker independently verify completion against before/after and cross-app milestone screenshots.
- **Local Fast-Path (`LocalIntentRouter`):** Simple whole commands (such as vetted system power actions) resolve locally without cloud latency while still enforcing `SafetyPolicy`.

### Accurate Screen Grounding & Execution
- **Per-Window Capture & Dual Grounding:** `Windows.Graphics.Capture` (with `PrintWindow` fallback) combined with **UI Automation** (`Name`, `HelpText`, `StateSummary`, `AcceleratorKey`, disambiguated duplicate IDs) + built-in **Windows OCR** (`Windows.Media.Ocr`).
- **Set-of-Marks & `find_ui`:** Interactive visual `[N]` tags with goal/popup/diff prioritization, plus on-demand parallel multi-keyword `find_ui` across UIA and OCR.
- **Direct-First Mechanism Ladder:** `API/COM` → `Vetted Launch` (Windows App Paths + Start Menu `.lnk` + vetted URIs) → `UIA` (disabled for execution on browsers) → `Win32 Messages` → `Synthesized Input` (clipboard-preserving paste, hardware scan codes, `KEYEVENTF_EXTENDEDKEY`) → `Vision Coords`.
- **Settle & Verification:** `SettleWatcher` + post-action pixel diff and UIA focus/text verification, plus window-pinning (`TaskContext`) and automatic restoration of minimized launched windows.

### Installer, Setup & Auto-Updater
- **Mica Start Guide:** First-run setup wizard for Gemini & Groq keys, voice preferences, shortcuts, and **Launch at Login**.
- **Per-User Installer & Portable Zip:** Installs cleanly to `%LOCALAPPDATA%\Programs\SplashDown` without admin privileges.
- **SHA-256 Verified Auto-Updater:** Silently checks GitHub Releases on launch, displays live download percentage, verifies SHA-256 checksums + Zip Slip path safety, and restarts cleanly.

---

## Screenshots

| Expanded Notch | Task in Progress |
| :---: | :---: |
| ![Expanded Notch](docs/images/expanded-notch.png) | ![Task in Progress](docs/images/process-running.png) |

---

## Architecture

```
HudWindow / StartGuideWindow (SplashDown.App)
        │
        ▼
Orchestrator (SplashDown.Orchestration)
  ├── LocalIntentRouter ──────────────────────────────┐
  ├── Screen Capture, UIA & Windows OCR (Screen)      │
  ├── Live Loop & REST Router (Cloud)                 │
  │     ├── Gemini 4 Live (WebSocket)                 │
  │     ├── Groq Qwen / GPT-OSS & Gemini REST         │
  │     └── Decision 2 Goal Judge                     │
  └── Mandatory Gate ──► SafetyPolicy (Safety) ◄──────┘
                              │
                              ▼
                        ActionExecutor (Automation)
                              │
                              ▼
                        SettleWatcher & Verification
```

### Solution Layout

| Project | Responsibility |
| :--- | :--- |
| `SplashDown.Core` | Shared domain models, bounding boxes, receipts, and core service interfaces |
| `SplashDown.Safety` | Deterministic `SafetyPolicy` keyword, shortcut, dialog, and extension gates |
| `SplashDown.Screen` | Per-HWND capture, `ExclusionList`, UIA + Windows OCR grounding, Set-of-Marks |
| `SplashDown.SettleWatcher` | Frame-stability state machine between actions |
| `SplashDown.Automation` | `SafeCatalog`, `ActionExecutor` mechanism ladder, `AppPathResolver`, Win32 input |
| `SplashDown.Cloud` | Gemini Live WebSocket client, Gemini/Groq REST adapters, `ProviderRouter`, Decision 2 client, `CredentialVaultSecretStore` |
| `SplashDown.Orchestration` | `Orchestrator`, `TaskContext`, `LocalIntentRouter`, verification, shortcut catalog, voice contracts |
| `SplashDown.App` | WinUI 3 notch HUD, Mica Start Guide, audio I/O, cursor ripple overlay, updater, bootstrapper |

---

## Safety & Privacy Guarantees

- **No Raw Shell Execution:** The model cannot invoke `cmd`, `powershell`, or arbitrary shell strings — only vetted, schema-validated `SafeCatalog` intents.
- **Per-Window Privacy:** Only the active target application window is captured. Terminals, IDEs, coding agents, and SplashDown's own UI are strictly excluded via `ExclusionList`.
- **Mandatory Confirmation Gates:** Destructive/high-impact actions (`system_power`, close shortcuts/buttons, top-right `×` clicks, quiz/exam submission, executable/script `open_file`, `edge://`/`chrome://` internal pages, and unrequested AI chat inputs) pause and expand a Confirm/Cancel prompt.
- **Secure Secret Storage:** API keys are stored exclusively in **Windows Credential Manager** (`PasswordVault`), never written to `.env` or `settings.json`, and redacted from `%LOCALAPPDATA%\SplashDown\logs\run.log`.

---

## Getting Started

### Option 1: Install Prebuilt Release (Recommended)
1. Download the latest release from [**GitHub Releases**](https://github.com/XN-25/SplashDown/releases/latest):
   - **`SplashDown-Setup-v<version>.exe`** — Per-user Windows installer (no admin rights required), **or**
   - **`SplashDown-v<version>-win-x64.zip`** — Portable zip (extract anywhere and run `SplashDown.exe`).
2. *(Optional)* Verify checksums against `SHA256SUMS.txt`:
   ```powershell
   Get-FileHash .\SplashDown-Setup-v2.0.1.exe -Algorithm SHA256
   ```
   *(On unsigned open-source builds, click **More info → Run anyway** if Windows SmartScreen prompts after verifying the hash.)*
3. On first launch, enter your free **Gemini** and **Groq** API keys in the **Start Guide**:
   - **Gemini API Key:** Get a free key from [Google AI Studio](https://aistudio.google.com/).
   - **Groq API Key:** Get a free key from [Groq Console](https://console.groq.com/) *(Tip: sign in with **Continue with Google** or **GitHub**).*

### Quick Controls

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+Alt+Space` | Open/close notch input (customizable) |
| `Ctrl+Alt+V` | Start/stop push-to-talk voice capture (customizable) |
| `Esc` | Cancel active task or voice recording globally |

---

## Building & Testing from Source

Requires **Windows 10/11 (x64)** and the **.NET 8 SDK** (see [`docs/INSTALL.md`](docs/INSTALL.md) for full details and Inno Setup 6 packaging).

```powershell
git clone https://github.com/XN-25/SplashDown.git
cd SplashDown

dotnet restore SplashDown.sln
dotnet build SplashDown.sln --no-restore -m:1
dotnet test SplashDown.sln --no-build -m:1
```

- All **1,263** unit tests across 8 test projects run **100% offline** (mocked transports, fake window providers, zero network calls or real keystrokes).
- Build a local self-contained executable (`dist\local\SplashDown.exe`):
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\scripts\build-local.ps1 -Launch
  ```
- Package portable `.zip`, Inno Setup `.exe`, `SHA256SUMS.txt`, and `latest.json`:
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
  ```

---

## Documentation

- [`docs/INSTALL.md`](docs/INSTALL.md) — Installation, local build, and GitHub Actions release guide
- [`docs/Decisions.md`](docs/Decisions.md) — Architectural & safety decisions
- [`docs/STATE.md`](docs/STATE.md) & [`docs/TASKS.md`](docs/TASKS.md) — Development history (`S-000` through `S-048`)
- [`docs/AGENT_RULES.md`](docs/AGENT_RULES.md) — Contributor & coding-agent rules
```
