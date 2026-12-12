# TSDynamicFoV

> **Vibecoded**

| Before / До | After / После |
| :---: | :---: |
| ![Before — Vanilla TaleSpire](https://raw.githubusercontent.com/G4ndja/TSDynamicFoV/main/docs/before.jpg) | ![After — TSDynamicFoV](https://raw.githubusercontent.com/G4ndja/TSDynamicFoV/main/docs/after.jpg) |

**I recommend using this mod with my other mods!**

**Рекомендую использовать с другими моими модами!**

- [TSDynamicWeatherEffects](https://thunderstore.io/c/talespire/p/TSModding/TSDynamicWeatherEffects/)
- [TSCustomLut](https://thunderstore.io/c/talespire/p/TSModding/TSCustomLut/)
- [TSTerrainGenerator](https://thunderstore.io/c/talespire/p/TSModding/TSTerrainGenerator/)

## English

**TSDynamicFoV** dims the parts of a TaleSpire board your miniatures can't see. Open a door to reveal the room beyond it, or move around a pillar to see what's on the other side.

### Features

- **Party vision.** Combine the view from up to 12 miniatures. Choose **Auto**, **Selected**, **Owned** or **Party**.
- **Vision range.** Use TaleSpire's **Toggle Vision Limit** for individual miniatures or set a custom range and soften the edge.
- **Atmosphere.** Adjust darkness, desaturation and cool tint in three editable presets, **Dungeon**, **City** and **Exploration**. Players on the board who have the mod receive the GM's active preset. Each player controls their own graphics settings.
- **Shadows.** Under **Graphics**, choose **Shadow Map / PCSS** with a map size of 256, 512 or 1024 and PCSS quality of 50% or 100%. **Native** uses the game's **Soft** or **Hard** shadows. If those shadows are unavailable, the mod falls back to shadow maps.
- **Movement and doors.** Update vision when you drop a miniature (**Stop**), while dragging at 15, 30 or 60 Hz, or on every move (**Instant**). Opening and closing doors also updates the view.

### Controls

- **Home** toggles the effect. **End** opens or closes the settings window. **Esc** closes it.
- Rebind both hotkeys under **End → Controls**. Use **EN / RU** in the window header to switch languages.

### Installation

Install **BepInExPack** in your TaleSpire profile in **Gale** or **r2modman**. Download the `TSDynamicFoV-<version>.zip` package from [GitHub Releases](https://github.com/G4ndja/TSDynamicFoV/releases) and import it as a local mod in the same profile.

---

## Русский

**TSDynamicFoV** затемняет участки доски TaleSpire, которые не видны вашим миниатюрам. Откройте дверь, чтобы заглянуть в комнату, или обойдите колонну, чтобы увидеть, кто за ней стоит.

### Возможности

- **Обзор партии.** Объедините поля зрения до 12 миниатюр. Доступны режимы **Авто**, **Выбранная**, **Мои** и **Партия**.
- **Дальность зрения.** Используйте **Toggle Vision Limit** в TaleSpire для отдельных миниатюр или задайте свою дальность и плавность перехода на границе обзора.
- **Атмосфера.** Настройте затемнение, обесцвечивание и холодный оттенок в трёх пресетах **Dungeon**, **City** и **Exploration**. Игроки с модом на той же доске получают активный пресет мастера. Графику каждый настраивает у себя.
- **Тени.** Во вкладке **Графика** выберите **Карта / PCSS**, разрешение карты 256, 512 или 1024 и качество PCSS 50% или 100%. В режиме **Нативный** используются игровые тени **Мягкие** или **Жёсткие**. Если они недоступны, мод переключится на карты теней.
- **Движение и двери.** Обновляйте обзор после перемещения миниатюры (**Стоп**), при перетаскивании с частотой 15, 30 или 60 Гц или при каждом движении (**Сразу**). Открытие и закрытие дверей тоже меняет обзор.

### Управление

- **Home** включает и выключает эффект. **End** открывает и закрывает настройки. **Esc** закрывает окно.
- Переназначить обе клавиши можно в **End → Управление**. Кнопка **EN / RU** в шапке окна переключает язык.

### Установка

Установите **BepInExPack** в профиль TaleSpire в **Gale** или **r2modman**. Скачайте пакет `TSDynamicFoV-<версия>.zip` из [GitHub Releases](https://github.com/G4ndja/TSDynamicFoV/releases) и импортируйте его как локальный мод в тот же профиль.

---

### Credits, Open-Source Algorithms & License

- The modding flag and login badge are adapted from [SetInjectionFlag](https://github.com/TaleSpire-Modding/SetInjectionFlag) by Barry Coding and HolloFox (MIT).
- Soft shadow filtering is based on Percentage-Closer Soft Shadows (PCSS) by Randima Fernando, NVIDIA.

[Third-party notices](https://github.com/G4ndja/TSDynamicFoV/blob/main/THIRD-PARTY-NOTICES.md) · [MIT License](https://github.com/G4ndja/TSDynamicFoV/blob/main/LICENSE)
