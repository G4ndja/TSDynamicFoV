# TSDynamicFoV

> ⚠️ **Vibecoded Mod** — Built with AI in Google Antigravity (MIT).  
> ⚠️ **Vibecoded мод** — создан с ИИ в Google Antigravity (MIT).

| Before (Vanilla) | After (TSDynamicFoV) |
| :---: | :---: |
| ![Before — Vanilla TaleSpire](https://raw.githubusercontent.com/G4ndja/TSDynamicFoV/main/docs/before.jpg) | ![After — TSDynamicFoV](https://raw.githubusercontent.com/G4ndja/TSDynamicFoV/main/docs/after.jpg) |

---

## English

Dynamic Field of View (Foundry VTT–style line of sight) for **TaleSpire** (BepInEx 5 + Photon).  
**Walls, pillars, doors, and cover cast soft dynamic shadows from your miniatures' eyes** — hiding blocked rooms while keeping explored areas stylishly dimmed, with **smooth, low-overhead performance** and an optional Native shadow mode for lighter GPUs. Works great right out of the box.

### Features
- **Soft PCSS or Fast Native Shadows (`Graphics → Render Method`)**: Switch live between **Shadow Map / PCSS** (`256` / `512` / `1024`, soft contact-hardening shadows with smooth roofs and textured floors) and **Native** (TaleSpire's built-in Unity shadows with **Soft** or **Hard** filtering — zero extra shadow maps).
- **3 Editable Atmosphere Presets with Automatic Multiplayer Sync**: Customize **Dungeon**, **City**, and **Exploration** slots (darkness, desaturation, and cool tint, plus custom preset names). The GM's active preset automatically syncs to every player on the current board over Photon.
- **Flexible Multi-Source Vision (Up to 12 Miniatures)**: Choose **Auto**, **Selected**, **Owned**, or **Party** sources, with automatic support for TaleSpire's built-in **Toggle Vision Limit** or your own custom vision range and soft edge fade.
- **Smooth Movement & Interactive Doors**: Configure live shadow update cadence while dragging miniatures (**On Stop**, **15 Hz**, **30 Hz**, **60 Hz**, or **Instant**), with automatic shadow updates when doors and interactive props animate.
- **Clean EN / RU Menu**: Compact dark in-game settings panel with personal local graphics options for every player and an instant **EN / RU** language switcher in the header.

### Controls
- **`Home`** — Toggle Field of View on / off.
- **`End`** — Open / close the `TSDynamicFoV` settings window (`Esc` closes the menu).
- Both hotkeys can be rebound directly in **`End → Controls`**.

### Installation
- Install via **Gale** or **r2modman** directly from Thunderstore, or import the `.zip` from [GitHub Releases](https://github.com/G4ndja/TSDynamicFoV/releases) as a local mod.

---

## Русский

Мод динамического поля зрения (Field of View в стиле Foundry VTT) для **TaleSpire** (BepInEx 5 + Photon).  
**Стены, колонны, двери и укрытия отбрасывают мягкие динамические тени от глаз миниатюр** — скрывая обзор за препятствиями и оставляя настраиваемое затемнение вне прямой видимости, с **высокой производительностью** и альтернативным Нативным режимом для слабых видеокарт. Всё готово к работе сразу после установки.

### Возможности
- **Мягкие тени PCSS или быстрый Нативный режим (`Графика → Метод рендера`)**: мгновенное переключение между **Картой / PCSS** (`256` / `512` / `1024`, мягкие тени с контактным упрочнением и аккуратной работой на крышах и рельефных полах) и **Нативным** режимом (штатные тени TaleSpire / Unity с выбором **Мягкие** или **Жёсткие** без дополнительных карт теней).
- **3 редактируемых пресета атмосферы с сетевой синхронизацией**: настраивайте слоты **Dungeon**, **City** и **Exploration** (затемнение, обесцвечивание, холодный оттенок и собственные названия). Выбранный мастером (ГМ) пресет автоматически синхронизируется со всеми игроками на текущей доске через Photon.
- **Гибкие источники зрения (до 12 миниатюр)**: режимы **Авто**, **Выбранная**, **Мои** и **Партия**, с автоматической поддержкой встроенного **Toggle Vision Limit** TaleSpire либо собственной дальности зрения и плавного затухания границы.
- **Плавное движение и интерактивные двери**: выбор частоты обновления при перетаскивании миниатюр (**При стопе**, **15 Гц**, **30 Гц**, **60 Гц**, **Сразу**) и автоматический пересчёт теней при открытии дверей и других интерактивных объектов.
- **Удобный интерфейс `EN / RU`**: компактное тёмное меню с личными настройками графики у каждого игрока и мгновенным переключателем языка **EN / RU** в шапке окна.

### Управление
- **`Home`** — включить / выключить поле зрения.
- **`End`** — открыть / закрыть окно настроек `TSDynamicFoV` (`Esc` закрывает окно).
- Обе горячие клавиши можно переназначить прямо в меню **`End → Управление`**.

### Установка
- Установите через **Gale** или **r2modman** из Thunderstore либо импортируйте `.zip` из [GitHub Releases](https://github.com/G4ndja/TSDynamicFoV/releases) как локальный мод.

---

### Credits, Open-Source Algorithms & License
- **Modding Flag & Login Badge**: Adapted from [SetInjectionFlag](https://github.com/TaleSpire-Modding/SetInjectionFlag) (`Barry Coding`, `HolloFox`, MIT).
- **Soft Shadow Filtering (PCSS)**: Based on Percentage-Closer Soft Shadows (Randima Fernando, NVIDIA).

Full legal notices: [THIRD-PARTY-NOTICES.md](https://github.com/G4ndja/TSDynamicFoV/blob/main/THIRD-PARTY-NOTICES.md) · Licensed under the **[MIT License](https://github.com/G4ndja/TSDynamicFoV/blob/main/LICENSE)**.
