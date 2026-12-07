# Changelog

## v1.2.4

### English
- **Fixed Native Mode Miniature Self-Shadowing**: Excluded miniature, selection, dice, and floating UI layers from Native FoV shadow casters so miniatures no longer cast self-shadows onto the ground (matching Shadow Map / PCSS mode).
- **Fixed Simultaneous UI Crash with TSCustomLut**: Assigned a unique IMGUI window ID and added layout-pass state snapshotting so opening `TSDynamicFoV` alongside `TSCustomLut` never throws `ArgumentException` or breaks either window.
- **Refreshed Dark-Slate UI**: Updated the settings window to match the unified `TSCustomLut` suite aesthetic — 1px bordered cards and buttons, crisp `Segoe UI` typography, compact single-button `EN / RU` header toggle, top `FoV: ON/OFF` + `Refresh` bar, sleek custom sliders with RMB reset to default, and adaptive per-tab window height.

### Русский
- **Исправлены тени от самих миниатюр в Нативном режиме**: слои миниатюр, выделения, кубиков и плавающего UI исключены из источников теней Нативного режима — миниатюры больше не отбрасывают тень сами от себя (как и в режиме Карта / PCSS).
- **Исправлен краш при одновременном открытии с TSCustomLut**: выдан уникальный IMGUI `WindowId` и добавлен снимок состояния на проходе `Layout`, благодаря чему одновременное открытие окон `TSDynamicFoV` и `TSCustomLut` больше не спамит `ArgumentException` и не ломает интерфейс.
- **Обновлён интерфейс в стиле `TSCustomLut`**: карточки и кнопки с тонкой обводкой `1px`, чёткий шрифт `Segoe UI`, компактный переключатель `EN / RU` в шапке, верхняя панель `FoV: ВКЛ/ВЫКЛ` + `Обновить`, аккуратные слайдеры со сбросом по ПКМ и адаптивная высота окна под каждую вкладку.

---

## v1.2.3

### English
- **New Mod Icon & EN / RU UI**: Added a new custom vector icon and a full **EN / RU** language switcher in the settings window header (English by default, saved automatically).
- **Fixed Shadow Quality Bugs**:
  - Fixed corrupted surface normals and roof/floor self-shadowing when using 100% PCSS mode with pure darkness (`Darkness = 100%`) or `Desaturation = 0%`.
  - Fixed Native shadow mode unexpectedly disabling FoV and revealing the whole board when panning the camera far away from active miniatures.
  - Fixed large (`2x2+`) miniature eye placement snapping back to base center when standing still and ignoring in-place rotation.
  - Fixed thin distant pillars and wall edges (beyond ~11 tiles) occasionally leaking light at `1024` PCSS resolution.
  - Fixed brief black shadow flashes when switching to PCSS or adding new party miniatures, and reduced shimmer on sloped floors in `50%` PCSS mode.
- **CPU, GPU & VRAM Optimizations**:
  - Shared transient capture memory across party sources and automatically freed unused multi-source video memory when fewer miniatures are active (saving up to ~100–300 MB VRAM on large boards).
  - Accelerated shadow rendering across cubemap seams, overlapping multi-source areas, and Native mode (`Desaturation = 0%` / `Darkness = 100%` fast path + smoother soft-shadow sampling).
  - Eliminated idle UI overhead and per-frame allocations when the settings window is closed or on crowded boards, and hardened startup config saving and co-GM multiplayer preset sync.

### Русский
- **Новая иконка и интерфейс `EN / RU`**: обновлена векторная иконка мода и добавлен переключатель языка **EN / RU** в шапке окна настроек (по умолчанию английский, выбор сохраняется).
- **Исправлены ошибки качества теней**:
  - Исправлено искажение нормалей и самозатенение крыш/полов в режиме PCSS 100% при `Затемнение = 100%` или `Обесцвечивание = 0%`.
  - Исправлен баг в Нативном режиме, из-за которого при отведении камеры далеко от миниатюр FoV полностью отключался и открывал всю карту.
  - Исправлено смещение точки глаз у крупных (`2×2+`) миниатюр: позиция больше не сбрасывается в центр подставки в покое и корректно обновляется при повороте на месте.
  - Исправлены редкие засветы сквозь тонкие дальние колонны и края стен (дальше ~11 тайлов) в режиме `1024` PCSS.
  - Устранены кратковременные чёрные вспышки при переключении на PCSS или добавлении новых миниатюр в партию, а также уменьшено мерцание на наклонных поверхностях в режиме `50%` PCSS.
- **Оптимизация CPU, GPU и видеопамяти**:
  - Временные буферы захвата теперь общие для всех источников зрения, а лишняя видеопамять от неиспользуемых слотов партии автоматически освобождается (экономия до ~100–300 МБ VRAM на крупных досках).
  - Ускорен рендер теней на стыках граней карт, в зонах перекрытия нескольких источников и в Нативном режиме (быстрый проход без копирования экрана при `Обесцвечивание = 0%` / `Затемнение = 100%` + более ровные мягкие тени).
  - Убрана фоновая нагрузка интерфейса при закрытом меню и лишние аллокации на загруженных досках, улучшена защита сохранения конфига на старте и синхронизация пресетов при нескольких ГМ.

---

## v1.2.2

### English
- Major PCSS performance overhaul for `512` and `1024` shadow maps, removing idle miniature breathing re-captures and optimizing GPU shadow evaluation.
- Added Native TaleSpire / Unity shadow render mode (**Soft** / **Hard**) alongside **Shadow Map / PCSS**.

### Русский
- Крупная оптимизация производительности PCSS в режимах `512` и `1024`, устранение лишних пересчётов теней от анимации дыхания миниатюр.
- Добавлен Нативный режим рендера теней TaleSpire / Unity (**Мягкие** / **Жёсткие**) наряду с **Картой / PCSS**.
