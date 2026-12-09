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
  <img src="https://img.shields.io/badge/⬇_Download_CheetingBar_v1.0.0_(Windows_x64)-0284c7?style=for-the-badge&labelColor=0f172a" alt="Download CheetingBar v1.0.0" height="42" />
</a>

<sub>Built by <a href="https://github.com/Vadim-Dudar"><strong>Vadim Dudar (@Vadim-Dudar)</strong></a></sub>

</div>

---

## ✨ Key Features

- **⚡ Instant Cloud API Streaming (No Browser Extensions):**
  - **Groq LPU** *(default)* — sub-second first token (~0.2s, 500–1000+ tok/s) with a free tier; a single API key powers both LLM streaming (`llama-3.3-70b-versatile`, `llama-3.1-8b-instant`, `qwen/qwen3-32b`, `openai/gpt-oss-120b` + dynamic catalog) and Whisper speech recognition.
  - **OpenRouter API** — hundreds of models with a **`:free` filter**, search, latency-optimized routing (`provider.sort = "latency"`), and **Reasoning Effort** control (`Auto`, `None`, `Low`, `Medium`, `High`) with automatic HTTP 400 fallback and `<think>` tag stripping.
  - Switch between **Groq ⚡** and **OpenRouter** in **1 click** from the top bar or system tray.
- **🎙 Dual-Channel WASAPI Audio + Local VAD & Anti-Echo:**
  - Captures system loopback audio (`[Speaker]`) and your microphone (`[Me]`) simultaneously.
  - Pure managed C# energy-adaptive VAD, segment batching, default-ON half-duplex echo gate + bidirectional echo deduplication — only clean speech segments reach the cloud.
  - Supports **Groq Whisper** (`whisper-large-v3-turbo` / `whisper-large-v3`) and **OpenRouter Audio/STT**, with strict language locking (`uk` + English technical terms, or `en`) and hallucination filtering.
- **👻 Capture-Excluded Stealth Overlay:**
  - Invisible to screen sharing and screen recording (`WDA_EXCLUDEFROMCAPTURE` — Zoom, Google Meet, Microsoft Teams, Discord, OBS).
  - Hidden from the Windows Taskbar and `Alt+Tab` (`WS_EX_TOOLWINDOW`).
  - Toggleable **Click-Through** mode (`WS_EX_TRANSPARENT`) and focus-safe global **Numpad hotkeys** so the active meeting or IDE window never loses focus.
- **📝 Built-In Session Prep Drawer:**
  - Paste your topic, project notes, expected questions, or preferred answer style before a call (supports importing `.txt`, `.md`, or source files).
- **🔒 Privacy by Design:**
  - Transcripts, audio clips, and chat history live **strictly in RAM** and are purged immediately on **New Chat** or app exit.
  - API keys stored in `%APPDATA%\CheetingBar\settings.json` are encrypted at rest via **Windows DPAPI (`CurrentUser`)**.

---

## 🚀 Quick Start (2 Minutes)

1. **Download the latest release** from [**GitHub Releases**](https://github.com/Vadim-Dudar/CheetingBar/releases/latest) (`CheetingBar.App.exe` or `CheetingBar-v1.0.0-win-x64.zip`).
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
| `NumPad 5` *(center)* | **Ask Now** — force-flushes pending speech and streams an answer |
| `NumPad 8` / `NumPad 2` | Scroll teleprompter up / down without stealing window focus |
| `NumPad 4` | Pause / resume audio listening |
| `NumPad 6` | Cycle answer mode: `Short` → `Detailed` → `Code` |
| `NumPad 0` | Show / hide overlay (listening continues in the background) |
| `NumPad .` | Toggle **Click-Through** (mouse clicks pass right through the overlay) |
| `NumPad *` | **New Chat** (immediately purges RAM transcript & chat history) |

---

## 🏗 Project Structure

```text
src/
├── CheetingBar.Core/   # Pure .NET 8 domain logic (WASAPI, VAD, STT/LLM clients, DPAPI, orchestrator — zero UI deps)
└── CheetingBar.App/    # WPF stealth overlay, Settings UI, Win32 hooks, Markdown renderer, System Tray
tests/
└── CheetingBar.Tests/  # 295 offline xUnit unit, cloud-mock, adversarial & performance tests
scripts/
└── publish-release.ps1 # Self-contained single-file win-x64 build & ZIP packager
```

---

## 🛠 Building from Source

Requirements: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64.

```powershell
# Clone the repository
git clone https://github.com/Vadim-Dudar/CheetingBar.git
cd CheetingBar

# Build and run the full test suite
dotnet build CheetingBar.slnx -c Release
dotnet test CheetingBar.slnx -c Release

# Publish standalone single-file CheetingBar.App.exe + ZIP archive
.\scripts\publish-release.ps1
```

The standalone executable will be generated at `dist\CheetingBar-v1.0.0-win-x64\CheetingBar.App.exe`.

---

## 👨‍💻 Author

Created by **[Vadim Dudar](https://github.com/Vadim-Dudar)**

If you find this project useful, consider leaving a **⭐ Star** and checking out my other projects at [github.com/Vadim-Dudar](https://github.com/Vadim-Dudar)!
