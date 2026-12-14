<div align="center">

# ⚡ CheetingBar

**Ultra-fast standalone AI teleprompter for Windows (Pure Cloud API Edition)**  
Listens to live dialogue via dual-channel WASAPI audio and streams real-time answers right beneath your webcam — with zero browser extensions, zero local ML runtimes, and zero `.NET` installation required.

[![Latest Release](https://img.shields.io/github/v/release/Vadim-Dudar/CheetingBar?style=for-the-badge&logo=github&color=0ea5e9)](https://github.com/Vadim-Dudar/CheetingBar/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?style=for-the-badge&logo=windows)](https://github.com/Vadim-Dudar/CheetingBar/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20Self--Contained-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e?style=for-the-badge)](LICENSE)

<br />

<a href="https://github.com/Vadim-Dudar/CheetingBar/releases/latest">
  <img src="https://img.shields.io/badge/⬇_Download_CheetingBar_v1.1.0_(Windows_x64)-0284c7?style=for-the-badge&labelColor=0f172a" alt="Download CheetingBar v1.1.0" height="42" />
</a>

<sub>Built by <a href="https://github.com/Vadim-Dudar"><strong>Vadim Dudar (@Vadim-Dudar)</strong></a></sub>

</div>

---

## ✨ Key Features

- **⚡ Instant Cloud API Streaming (No Browser Extensions):**
  - **Groq LPU** *(default)* — sub-second first token (~0.2s, 500–1000+ tok/s) with a free tier; a single API key powers both LLM streaming (`llama-3.3-70b-versatile`, `llama-3.1-8b-instant`, `qwen/qwen3-32b`, `openai/gpt-oss-120b`, `[Vision]` Llama 4 Scout/Maverick + dynamic catalog) and Whisper speech recognition.
  - **OpenRouter API** — hundreds of models with **`[Vision]` badges**, latency-optimized routing (`provider.sort = "latency"`), and **Reasoning Effort** control (`Auto`, `None`, `Low`, `Medium`, `High`) with automatic HTTP 400 fallback and `<think>` tag stripping.
  - Switch between **Groq ⚡** and **OpenRouter** in **1 click** from the top bar or system tray.
- **📸 Code-Mode Direct Screen Capture (Vision):**
  - In **Code** mode (`NumPad 6`), pressing **`NumPad 5`** automatically takes a **RAM-only screenshot** of the monitor under your mouse cursor (with CheetingBar's stealth overlay excluded via `WDA_EXCLUDEFROMCAPTURE`) and sends it directly to any `[Vision]`-capable **Groq** or **OpenRouter** model.
  - Reads coding tasks, IDE code, stack traces, and test errors directly off your screen — even without spoken audio — or combines the screenshot with live spoken context (`[Speaker]` / `[Me]`) to stream the exact solution.
  - Screenshots are never written to disk, never logged, and never retained in multi-turn chat history.
- **🎙 Dual-Channel WASAPI Audio + Local VAD, Anti-Echo & Custom Terms:**
  - Captures system loopback audio (`[Speaker]`) and your microphone (`[Me]`) simultaneously.
  - Pure managed C# energy-adaptive VAD, segment batching, default-ON half-duplex echo gate + bidirectional echo deduplication — only clean speech segments reach the cloud.
  - Supports **Groq Whisper** (`whisper-large-v3` default / `whisper-large-v3-turbo`) and **OpenRouter Audio/STT**, with strict language locking (`uk` + English technical terms, or `en`), custom technical vocabulary (`SttCustomTerms`), and hallucination filtering.
- **👻 Capture-Excluded Stealth Overlay & Top-Down Manual Scrolling:**
  - Invisible to screen sharing and screen recording (`WDA_EXCLUDEFROMCAPTURE` — Zoom, Google Meet, Microsoft Teams, Discord, OBS).
  - Hidden from the Windows Taskbar and `Alt+Tab` (`WS_EX_TOOLWINDOW`).
  - Toggleable **Click-Through** mode (`WS_EX_TRANSPARENT`) and focus-safe global **Numpad hotkeys** so the active meeting or IDE window never loses focus.
  - **Top-Down Manual Scroll:** Long streaming answers start at the top and never jump to the bottom — tokens stream in below while you read from line 1 and scroll down at your own pace with **`NumPad 2`** / **`NumPad 8`**.
- **📝 Built-In Session Prep Drawer & Voice Prep Interview:**
  - Paste your topic, project notes, expected questions, teacher preferences, or custom Whisper terms before a call (supports importing `.txt`, `.md`, or source files).
  - Or click **🎙 Голосом** to run a capture-excluded **Voice Exam Prep Interview** (`VoicePrepWindow`) where the AI asks 2–3 quick follow-up questions and synthesizes all 4 prep fields automatically.
- **🔒 Privacy & Security by Design:**
  - Transcripts, audio clips, screenshots, and chat history live **strictly in RAM** and are purged immediately on **New Chat** or app exit.
  - Both API keys (`GroqApiKey`, `OpenRouterApiKey`) and all preparation fields (`SessionContext`, `PrepExpectedQuestions`, `PrepTeacherPreferences`, `SttCustomTerms`) stored in `%APPDATA%\CheetingBar\settings.json` are encrypted at rest via **fail-closed Windows DPAPI (`CurrentUser`)** — saving aborts rather than ever falling back to plaintext.
  - Releases are built deterministically with pinned NuGet lock files (`packages.lock.json`, `--locked-mode`), `SHA256SUMS.txt` checksums, GitHub Build Provenance Attestations, and Authenticode signing support.

---

## 🚀 Quick Start (2 Minutes)

1. **Download the latest release** from [**GitHub Releases**](https://github.com/Vadim-Dudar/CheetingBar/releases/latest) (`CheetingBar.App.exe` or `CheetingBar-v1.1.0-win-x64.zip`, plus `SHA256SUMS.txt`).
2. **Run `CheetingBar.App.exe`** — single self-contained executable, no `.NET`, Python, or driver setup needed.
3. Click **⚙** in the top-right corner of the overlay to open **Settings**:
   - Get a free **Groq API Key** at [console.groq.com/keys](https://console.groq.com/keys), paste it in, and click **Verify**. One key powers both **Groq LPU** answers and **Groq Whisper** speech-to-text.
   - *(Optional)* Add an **OpenRouter API Key** from [openrouter.ai/keys](https://openrouter.ai/keys) to access hundreds of additional free and paid models.
   - Click **Save**.
4. Once the status indicator turns **green**, listen to the conversation and press **`NumPad 5`** whenever you want an answer!

---

## ⌨️ One-Hand Numpad Hotkeys

> Keep `NumLock` enabled. All hotkeys can be customized in **⚙ Settings**.

| Hotkey | Action |
|---|---|
| `NumPad 5` *(center)* | **Ask Now** — force-flushes pending speech and streams an answer (in **Code** mode, also captures a RAM-only screenshot for `[Vision]` models) |
| `NumPad 8` / `NumPad 2` | Scroll teleprompter up / down manually without stealing window focus (no auto-jump to bottom) |
| `NumPad 4` | Pause / resume audio listening |
| `NumPad 6` | Cycle answer mode: `Short` → `Detailed` → `Code` *(screenshot Vision)* |
| `NumPad 0` | Show / hide overlay (listening continues in the background) |
| `NumPad .` | Toggle **Click-Through** (mouse clicks pass right through the overlay) |
| `NumPad *` | **New Chat** (immediately purges RAM transcript & chat history) |

---

## 🔐 Verifying Release Integrity

Every GitHub Release ships a **`SHA256SUMS.txt`** checksum manifest and a **GitHub SLSA Build Provenance Attestation**:

```powershell
# 1. Verify SHA-256 checksum against SHA256SUMS.txt from the GitHub Release
(Get-FileHash .\CheetingBar.App.exe -Algorithm SHA256).Hash.ToLowerInvariant()

# 2. (Optional) Verify cryptographic GitHub Actions build provenance via GitHub CLI
gh attestation verify .\CheetingBar.App.exe --owner Vadim-Dudar
```

---

## 🏗 Project Structure

```text
src/
├── CheetingBar.Core/   # Pure .NET 8 domain logic (WASAPI, VAD, STT/LLM clients, fail-closed DPAPI, orchestrator)
└── CheetingBar.App/    # WPF stealth overlay, Settings UI, Win32 hooks, Markdown renderer, System Tray
tests/
└── CheetingBar.Tests/  # 339 offline xUnit unit, cloud-mock, security, adversarial & performance tests
scripts/
└── publish-release.ps1 # Locked-mode single-file win-x64 packager, Authenticode signing & SHA256SUMS generator
```

---

## 🛠 Building from Source

Requirements: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64.

```powershell
# Clone the repository
git clone https://github.com/Vadim-Dudar/CheetingBar.git
cd CheetingBar

# Restore pinned NuGet dependencies (packages.lock.json), build, and run tests
dotnet restore CheetingBar.slnx --locked-mode
dotnet build CheetingBar.slnx -c Release --no-restore
dotnet test CheetingBar.slnx -c Release --no-build

# Publish standalone single-file CheetingBar.App.exe + ZIP archive + SHA256SUMS.txt
.\scripts\publish-release.ps1

# Optional: sign with an Authenticode certificate (.pfx or Windows certificate store thumbprint)
.\scripts\publish-release.ps1 -SignCertPath ".\cert.pfx" -SignCertPassword "<password>" -RequireSigned
```

Artifacts are generated in `dist\CheetingBar-v1.1.0-win-x64\CheetingBar.App.exe`, `dist\CheetingBar-v1.1.0-win-x64.zip`, and `dist\SHA256SUMS.txt`.

---

## 👨‍💻 Author

Created by **[Vadim Dudar](https://github.com/Vadim-Dudar)**

If you find this project useful, consider leaving a **⭐ Star** and checking out my other projects at [github.com/Vadim-Dudar](https://github.com/Vadim-Dudar)!
