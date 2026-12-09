<div align="center">

# ⚡ CheetingBar

**Ультрашвидкий автономний AI-суфлер для Windows (Pure Cloud API Edition)**  
Слухає діалог у реальному часі та миттєво стрімить підказки прямо під вебкамерою — без браузерних розширень, локальних моделей чи встановлення `.NET`.

[![Latest Release](https://img.shields.io/github/v/release/Vadim-Dudar/CheetingBar?style=for-the-badge&logo=github&color=0ea5e9)](https://github.com/Vadim-Dudar/CheetingBar/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?style=for-the-badge&logo=windows)](https://github.com/Vadim-Dudar/CheetingBar/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20Self--Contained-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e?style=for-the-badge)](LICENSE)

<br />

<a href="https://github.com/Vadim-Dudar/CheetingBar/releases/latest">
  <img src="https://img.shields.io/badge/⬇_Завантажити_CheetingBar_v1.0.0_(Windows_x64)-0284c7?style=for-the-badge&labelColor=0f172a" alt="Download CheetingBar" height="42" />
</a>

<sub>Створено <a href="https://github.com/Vadim-Dudar"><strong>Vadim Dudar (@Vadim-Dudar)</strong></a></sub>

</div>

---

## ✨ Основні можливості

- **⚡ Миттєвий стрімінг через Cloud API (без розширень браузера):**
  - **Groq LPU** *(за замовчуванням)* — старт відповіді за ~0.2 с (500–1000+ токенів/с), безкоштовний ліміт, один API-ключ одразу для LLM (`llama-3.3-70b-versatile`, `llama-3.1-8b-instant`, `qwen/qwen3-32b`, `openai/gpt-oss-120b` + динамічний каталог) і для розпізнавання мовлення.
  - **OpenRouter API** — сотні моделей із фільтром **«Тільки безкоштовні (`:free`)»**, пошуком, маршрутизацією `provider.sort = "latency"` та керуванням **Reasoning Effort** (`Auto`, `None`, `Low`, `Medium`, `High`).
  - Перемикання між **Groq ⚡** та **OpenRouter** у **1 клік** угорі суфлера.
- **🎙 Подвійний аудіозахват (WASAPI) + локальний VAD та Анти-ехо:**
  - Одночасно слухає звук комп'ютера (`[Викладач]`) і твій мікрофон (`[Я]`), локально відсікає тишу та speaker-to-mic ехо й надсилає в хмару тільки реальні фрази.
  - Підтримує **Groq Whisper** (`whisper-large-v3-turbo` / `whisper-large-v3`) або **OpenRouter Audio/STT** із жорстким блокуванням сторонніх мов (`uk` + англійські терміни або `en`) та фільтром галюцинацій.
- **👻 Невидимий Stealth-оверлей:**
  - Прихований від демонстрації та запису екрана (`WDA_EXCLUDEFROMCAPTURE` — Zoom, Google Meet, Teams, Discord, OBS).
  - Не відображається в панелі задач і в `Alt+Tab` (`WS_EX_TOOLWINDOW`).
  - Режим **Click-Through** (`WS_EX_TRANSPARENT`) + керування однією рукою на **Numpad** без втрати фокусу.
- **📝 Панель підготовки до здачі:**
  - Встав опис роботи/лаби, очікувані питання й стиль викладача прямо перед дзвінком (підтримується імпорт із `.txt` / `.md` / файлів коду).
- **🔒 Приватність за замовчуванням:**
  - Транскрипти, аудіо й історія чату живуть **виключно в RAM** і миттєво очищаються при натисканні **«Новий чат»** або закритті програми.
  - API-ключі на диску шифруються через **Windows DPAPI (`CurrentUser`)**.

---

## 🚀 Швидкий старт за 2 хвилини

1. **Завантаж останню версію** зі сторінки [**Releases**](https://github.com/Vadim-Dudar/CheetingBar/releases/latest) (`CheetingBar.App.exe` або `.zip`).
2. **Запусти `CheetingBar.App.exe`** — один автономний файл, не потребує встановлення `.NET`, Python чи драйверів.
3. Натисни **⚙** у правому верхньому куті суфлера → **Налаштування**:
   - Отримай безкоштовний **Groq API Key** на [console.groq.com/keys](https://console.groq.com/keys) та встав його → натисни **«Перевірити»**. Один ключ одразу живить і швидкі відповіді **Groq LPU**, і транскрибацію **Groq Whisper**.
   - *(Опційно)* додай **OpenRouter API Key** ([openrouter.ai/keys](https://openrouter.ai/keys)), якщо хочеш перемикатись на інші моделі з каталогу OpenRouter.
   - Натисни **Зберегти**.
4. Коли індикатор угорі стане **зеленим**, просто слухай співрозмовника й натискай **`NumPad 5`**!

---

## ⌨️ Гарячі клавіші (одна рука на Numpad)

> Тримай `NumLock` увімкненим. Усі клавіші можна перепризначити в **⚙ Налаштуваннях**.

| Клавіша | Дія |
|---|---|
| `NumPad 5` *(центр)* | **Відповісти зараз** — миттєво дообробляє поточну фразу й стрімить відповідь |
| `NumPad 8` / `NumPad 2` | Прокрутка тексту суфлера вгору / вниз без втрати фокусу |
| `NumPad 4` | Пауза / продовження прослуховування аудіо |
| `NumPad 6` | Перемкнути режим відповіді: `Коротко` → `Детально` → `Код` |
| `NumPad 0` | Показати / сховати оверлей (слухання продовжується у фоні) |
| `NumPad .` | Увімкнути / вимкнути **Click-Through** (кліки проходять крізь вікно) |
| `NumPad *` | **Новий чат** (повне очищення RAM-буфера та історії) |

---

## 🛠 Збірка з вихідного коду

Вимоги: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) на Windows x64.

```powershell
# Клонування репозиторію
git clone https://github.com/Vadim-Dudar/CheetingBar.git
cd CheetingBar

# Збірка та запуск тестів
dotnet build CheetingBar.slnx -c Release
dotnet test CheetingBar.slnx -c Release

# Збірка автономного single-file CheetingBar.App.exe та ZIP-архіву
.\scripts\publish-release.ps1
```

Готовий файл з'явиться в `dist\CheetingBar-v1.0.0-win-x64\CheetingBar.App.exe`.

---

## 👨‍💻 Автор

Розроблено **[Vadim Dudar](https://github.com/Vadim-Dudar)**

Якщо проєкт став у пригоді — постав **⭐ Star** цьому репозиторію та зазирай у мій профіль: [github.com/Vadim-Dudar](https://github.com/Vadim-Dudar)!
