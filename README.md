ДАННЫЙ ПРОЕКТ БЫЛ ПОЛНОСТЬЮ НАПИСАН НЕЙРОСЕТЬЮ

# PulseOverlay — Универсальный музыкальный оверлей для Windows

Прозрачный 60–120 FPS оверлей поверх окон (на базе `.NET 6 + Edge WebView2 + Windows SMTC + WASAPI + shazamio`), который подключается к **Яндекс Музыке**, **YouTube Music** (плейлистам, очередям и Джем-комнатам), **YouTube**, **Spotify**, **VK Музыке**, **SoundCloud** и другим плеерам.

---

## Структура репозитория

- `Program.cs`, `OverlayForm.cs`, `Services/` — основной код приложения на C# (`.NET 6 WinForms` + `WebView2`).
- `ui/` — фронтенд оверлея и верхней панели встроенного плеера (`PulseHub`).
- `browser-extension/` — расширение для Firefox / Chrome / Edge (`pulseoverlay.xpi`, `pulseoverlay-chrome.zip` и исходники).
- `shazam_worker.py` — вспомогательный распознаватель звука на базе `shazamio`.
- `publish_release.ps1` и `start_overlay.bat` — скрипты локального запуска и сборки автономного релиза.

---

## Быстрый запуск и сборка из исходников

- **Готовая сборка:** скачайте архив из раздела **Releases** и запустите `PulseOverlay.exe` (требуется только стандартный **Microsoft Edge WebView2 Runtime** в Windows 10/11).
- **Сборка и запуск из исходников:**
  1. Установите **.NET 6 SDK** (Windows x64) и **Microsoft Edge WebView2 Runtime**.
  2. *(Опционально, для распознавания Shazam)* Установите **Python 3.10+** и пакет `shazamio` (`pip install shazamio`, либо `pip install shazamio pyinstaller` для сборки автономного `shazam_worker.exe` через `.\publish_release.ps1`).
  3. Запустите `start_overlay.bat` или выполните `dotnet build -c Release`.

---

## Возможности

- **Любые площадки автоматически (Windows SMTC):** десктопная Яндекс Музыка, Spotify, Apple Music и вкладки браузеров (Firefox, Chrome, Edge) подхватываются автоматически.
- **Плавный интерфейс без ряби:** GPU-композитная шкала прогресса, защита от микродёрганий таймкода и точечное обновление DOM.
- **Плавное раскрытие при наведении:** в покое — компактная пилюля с живым 20-полосным WASAPI FFT-спектром; при наведении — полное **название**, **исполнитель**, **альбом**, **площадка**, **длительность**, громкость и перемотка.
- **🎛 5-полосный Эквалайзер:** реальный WASAPI-анализатор спектра + 5-полосный Web Audio эквалайзер (`60 Гц`, `230 Гц`, `910 Гц`, `3.6 кГц`, `14 кГц`, предусилитель и пресеты *Flat / Bass Boost / Vocal / Rock / Electronic*), работающий во встроенном плеере PulseHub и в браузере через расширение.
- **🔍 Шазам (распознавание музыки):** захватывает ~5 секунд системного звука (WASAPI Loopback) без API-ключей и распознаёт трек с обложкой, альбомом и кнопками быстрого поиска в YTM или загрузки текста.
- **💬 Анимированные субтитры и вкладка «Субтитры+»:**
  - Автопоиск синхронизированных `.lrc` текстов в **LRCLIB** и захват нативных субтитров **YouTube** (`captionTracks` JSON3).
  - Ручной поиск в **LRCLIB** с отображением длительности каждого варианта (удобно выбирать нужную версию клипа/ремикса).
  - Загрузка субтитров со сторонних сайтов по **URL** (`.lrc`, `.srt`, `.vtt`, YouTube JSON3 или текст песни со страницы), из **локального файла** или вставкой текста.
  - Кнопка **«🎯 Привязать к сек»** — моментально сдвигает первую строку текста под текущую секунду воспроизведения (идеально для клипов с долгим вступлением), плюс тонкий сдвиг `±0.2с` / `±1с`.
- **⚡ Джем-комната по локальной сети, Cloudflare или FRP:**
  - Вкладка **«Джем»** позволяет создать общую комнату (`http://localhost:38451/jam`).
  - Поддерживается встроенный проброс через ваш **`frpc.exe` / `frpc.toml`** (создаёт изолированный `%AppData%\PulseOverlay\frpc_pulse.toml`, не трогая основной конфиг Minecraft/других сервисов), а также через Cloudflare Quick Tunnel и `localhost.run`.
- **⌨ Настраиваемые глобальные горячие клавиши:** любые комбинации можно переназначить прямо во вкладке настроек **«⌨ Хоткеи»** или в `%AppData%\PulseOverlay\settings.json`.

---

## Подключение браузерного расширения

Базовый захват работает и без расширения, но расширение добавляет **очереди/плейлисты**, **переключение треков**, **YouTube-субтитры** и **браузерный эквалайзер**.

### Firefox / Firefox Developer Edition
1. Откройте `about:addons` (`Ctrl+Shift+A`) → шестерёнка ⚙ → **«Установить дополнение из файла…»**.
2. Выберите **`browser-extension\pulseoverlay.xpi`**.
   *(Для неподписанного `.xpi` в Developer Edition / Nightly / Zen: `about:config` → `xpinstall.signatures.required` = `false`.)*

### Chrome / Edge / Brave
1. Откройте `chrome://extensions` (`edge://extensions`), включите **Режим разработчика** и нажмите **«Загрузить распакованное расширение»**, указав папку `browser-extension` (либо предварительно выполните `.\switch-browser.ps1 -Target chrome`).

---

## Горячие клавиши по умолчанию (переназначаются в настройках)

- `Ctrl + Alt + O` — Показать / скрыть оверлей
- `Ctrl + Alt + G` — Вкл / выкл игровой режим (сквозные клики)
- `Ctrl + Alt + L` — Вкл / выкл субтитры
- `Ctrl + Alt + P` — Закрепить оверлей раскрытым
- `Ctrl + Alt + S` — Шазам — распознать текущий звук
- `Ctrl + Alt + Space` — Пауза / Воспроизведение
- `Ctrl + Alt + Right` / `Ctrl + Alt + Left` — Следующий / Предыдущий трек
- `Ctrl + Alt + Up` / `Ctrl + Alt + Down` — Громкость ±5%
- **Колесо мыши** над оверлеем — регулировка громкости
- **Перетаскивание** за пустое место карточки — свободное перемещение по экрану

░░░░░░░░░░░░░░░░░░░░░▄▀░░▌
░░░░░░░░░░░░░░░░░░░▄▀▐░░░▌
░░░░░░░░░░░░░░░░▄▀▀▒▐▒░░░▌
░░░░░▄▀▀▄░░░▄▄▀▀▒▒▒▒▌▒▒░░▌
░░░░▐▒░░░▀▄▀▒▒▒▒▒▒▒▒▒▒▒▒▒█
░░░░▌▒░░░░▒▀▄▒▒▒▒▒▒▒▒▒▒▒▒▒▀▄
░░░░▐▒░░░░░▒▒▒▒▒▒▒▒▒▌▒▐▒▒▒▒▒▀▄
░░░░▌▀▄░░▒▒▒▒▒▒▒▒▐▒▒▒▌▒▌▒▄▄▒▒▐
░░░▌▌▒▒▀▒▒▒▒▒▒▒▒▒▒▐▒▒▒▒▒█▄█▌▒▒▌
░▄▀▒▐▒▒▒▒▒▒▒▒▒▒▒▄▀█▌▒▒▒▒▒▀▀▒▒▐░░░▄
▀▒▒▒▒▌▒▒▒▒▒▒▒▄▒▐███▌▄▒▒▒▒▒▒▒▄▀▀▀▀
▒▒▒▒▒▐▒▒▒▒▒▄▀▒▒▒▀▀▀▒▒▒▒▄█▀░░▒▌▀▀▄▄
▒▒▒▒▒▒█▒▄▄▀▒▒▒▒▒▒▒▒▒▒▒░░▐▒▀▄▀▄░░░░▀
▒▒▒▒▒▒▒█▒▒▒▒▒▒▒▒▒▄▒▒▒▒▄▀▒▒▒▌░░▀▄
▒▒▒▒▒▒▒▒▀▄▒▒▒▒▒▒▒▒▀▀▀▀▒▒▒▄▀

> **THIS PROJECT WAS WRITTEN ENTIRELY BY AI**

# PulseOverlay — Universal Music Overlay for Windows

A transparent 60–120 FPS always-on-top music overlay for Windows (built with `.NET 6 + Edge WebView2 + Windows SMTC + WASAPI + shazamio`) that connects to **Yandex Music**, **YouTube Music** (playlists, queues, and Jam rooms), **YouTube**, **Spotify**, **VK Music**, **SoundCloud**, and other players.

---

## Repository Structure

- `Program.cs`, `OverlayForm.cs`, `Services/` — main C# application code (`.NET 6 WinForms` + `WebView2`).
- `ui/` — frontend for the overlay and the built-in player's top control bar (`PulseHub`).
- `browser-extension/` — browser companion extension for Firefox / Chrome / Edge (`pulseoverlay.xpi`, `pulseoverlay-chrome.zip`, and source files).
- `shazam_worker.py` — helper audio recognition worker powered by `shazamio`.
- `publish_release.ps1` and `start_overlay.bat` — scripts for local launch and building a standalone release.

---

## Quick Start & Building from Source

- **Prebuilt release:** download the archive from the **Releases** section and run `PulseOverlay.exe` (only the standard **Microsoft Edge WebView2 Runtime** on Windows 10/11 is required).
- **Build & run from source:**
  1. Install the **.NET 6 SDK** (Windows x64) and **Microsoft Edge WebView2 Runtime**.
  2. *(Optional, for Shazam recognition)* Install **Python 3.10+** and the `shazamio` package (`pip install shazamio`, or `pip install shazamio pyinstaller` to compile a standalone `shazam_worker.exe` via `.\publish_release.ps1`).
  3. Run `start_overlay.bat` or execute `dotnet build -c Release`.

---

## Features

- **Automatic support for any player (Windows SMTC):** desktop Yandex Music, Spotify, Apple Music, and browser tabs (Firefox, Chrome, Edge) are detected automatically.
- **Flicker-free UI:** GPU-composited progress bar, micro-jitter protection on playback timecodes, and targeted DOM updates.
- **Smooth hover expansion:** at rest, a compact pill with a live 20-band WASAPI FFT spectrum; on hover, full **title**, **artist**, **album**, **platform**, **duration**, volume control, and seeking.
- **🎛 5-Band Equalizer:** real-time WASAPI spectrum analyzer + 5-band Web Audio equalizer (`60 Hz`, `230 Hz`, `910 Hz`, `3.6 kHz`, `14 kHz`, preamp, and *Flat / Bass Boost / Vocal / Rock / Electronic* presets) working both in the built-in PulseHub player and in browsers via the extension.
- **🔍 Shazam (Music Recognition):** captures ~5 seconds of system audio (WASAPI Loopback) with no API keys required and identifies the track with cover art, album info, and quick buttons to open in YTM or search lyrics.
- **💬 Animated Lyrics & "Subtitles+" Tab:**
  - Automatic lookup of synced `.lrc` lyrics via **LRCLIB** and capture of native **YouTube** captions (`captionTracks` JSON3).
  - Manual **LRCLIB** search displaying each candidate's duration (handy for picking the right clip or remix version).
  - Load subtitles from third-party websites by **URL** (`.lrc`, `.srt`, `.vtt`, YouTube JSON3, or lyrics scraped from a web page), from a **local file**, or by pasting text directly.
  - **"Snap to Current Second"** button (`🎯 Привязать к сек`) — instantly shifts the first lyric line to the current playback timestamp (ideal for music videos with long intros), plus fine offset nudges of `±0.2s` / `±1s`.
- **⚡ Jam Room over LAN, Cloudflare, or FRP:**
  - The **"Jam"** tab lets you host a shared listening room (`http://localhost:38451/jam`).
  - Supports built-in tunneling through your own **`frpc.exe` / `frpc.toml`** (generates an isolated `%AppData%\PulseOverlay\frpc_pulse.toml` without touching your main Minecraft or other service config), as well as Cloudflare Quick Tunnel and `localhost.run`.
- **⌨ Customizable Global Hotkeys:** any key combination can be rebound directly in Settings → **"Hotkeys"** (`⌨ Хоткеи`) or in `%AppData%\PulseOverlay\settings.json`.

---

## Browser Extension Setup

Basic track capture works without the extension, while installing the extension adds **queues/playlists**, **track switching**, **YouTube subtitles**, and the **browser equalizer**.

### Firefox / Firefox Developer Edition
1. Open `about:addons` (`Ctrl+Shift+A`) → gear icon ⚙ → **"Install Add-on From File…"**.
2. Select **`browser-extension\pulseoverlay.xpi`**.  
   *(For unsigned `.xpi` files in Developer Edition / Nightly / Zen: open `about:config` → set `xpinstall.signatures.required` = `false`.)*

### Chrome / Edge / Brave
1. Open `chrome://extensions` (`edge://extensions`), enable **Developer mode**, and click **"Load unpacked"**, selecting the `browser-extension` folder (or run `.\switch-browser.ps1 -Target chrome` beforehand).

---

## Default Hotkeys (Rebindable in Settings)

- `Ctrl + Alt + O` — Show / hide overlay
- `Ctrl + Alt + G` — Toggle Game Mode (click-through)
- `Ctrl + Alt + L` — Toggle lyrics / subtitles
- `Ctrl + Alt + P` — Pin overlay expanded
- `Ctrl + Alt + S` — Shazam — recognize currently playing audio
- `Ctrl + Alt + Space` — Play / Pause
- `Ctrl + Alt + Right` / `Ctrl + Alt + Left` — Next / Previous track
- `Ctrl + Alt + Up` / `Ctrl + Alt + Down` — Volume ±5%
- **Mouse wheel** over the overlay — adjust volume
- **Drag** empty area of the card — move freely anywhere on screen
