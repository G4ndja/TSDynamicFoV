# Changelog

## v1.2.6

### English

- Closing a door now refreshes shadows even when you switch back to a previously selected miniature. Small final movements also update the view.
- **Selected** no longer reveals a hidden miniature's view to a player. Preset sync checks the sending client's GM role and retries failed requests when the GM changes.
- Party changes preserve existing shadow maps. Two miniatures now need half the space for the main shadow map array. Switching to PCSS spreads the work across frames.
- Turning the effect off releases its rendering resources after the fade. If native shadows are unavailable, the mod switches to shadow maps.

### Русский

- После закрытия двери тени обновляются и при возврате к ранее выбранной миниатюре. Обзор учитывает даже небольшое смещение в конце движения.
- В режиме **Выбранная** игрок больше не видит поле зрения скрытой миниатюры. При синхронизации пресетов мод проверяет роль мастера у отправителя и повторяет запросы при смене мастера.
- При изменении состава партии сохраняются готовые карты теней. Для двух миниатюр основной массив карт занимает вдвое меньше памяти. При переходе на PCSS работа распределяется по нескольким кадрам.
- При отключении эффекта мод освобождает ресурсы отрисовки после плавного затухания. Если игровые тени недоступны, мод переходит на карты теней.

## v1.2.5

### English
- **Bug Fixes (Final Code & Shader Audit)**:
  - Fixed `1024` PCSS wide-penumbra light leaks behind thin pillars, doorframes, and wall corners standing in front of partial sky or depth breaks (`fragLowCube`).
  - Fixed multiplayer GM preset snapshots being dropped when a solo GM briefly toggled Player Mode preview and changed presets within the 0.5s roster poll window.
  - Fixed miniature eye height freezing on mid-drag hop/tilt poses after dropping a miniature (added post-drop landing settle resample) and added detection for in-place Knockdown / Prone height changes.
  - Fixed a potential `NullReferenceException` fallback on boards containing occluder-only assets (`Mesh == null, OccluderMesh != null`).
  - Fixed `50%` PCSS FP16 depth-quantization banding when zoomed far out, silhouette false full-res fallbacks, `RenderTexture.active` restoration after cubemap downsampling, UV orientation consistency across composite passes, and OOM exception safety during party resize.
- **CPU, GPU & VRAM Performance Optimizations**:
  - Eliminated full-party cubemap recapture storms when distant board zones stream in (spatial bounds filtering) and when adjusting the Vision Range slider (asymmetric recapture + 8-tile quantized growth).
  - Double-buffered temporal shadow history (eliminating temporary history RT + `CopyTexture`) and enabled zero-copy direct-multiply compositing for `50%` PCSS (`Desaturation = 0%` or `Darkness = 100%`), saving up to `~88 MB/frame` bandwidth at 1440p (`~199 MB/frame` at 4K).
  - Added early squared-distance rejection and `clip()` pixel discard in Native mode (`Pass 6`) to skip ROP `Max` blending on out-of-range and occluded pixels.
  - Shared transient indirect-draw `GraphicsBuffer` + culling `ComputeShader` across all 12 capture slots (~22 MB VRAM saved), cached `IndirectInstancingArgs` per asset renderer (eliminating thousands of `Mesh` icalls on zone crossings), deferred PCSS auxiliary cube allocation when using Basic/Soft PCF (~21 MB VRAM saved), upgraded coarse seam padding to `2x2` `Gather` (~4x fewer fetches), and released duplicate CPU roof-proxy buffers.

### Русский
- **Исправления ошибок (финальный аудит кода и шейдеров)**:
  - Исправлены засветы широкой полутени `1024` PCSS за тонкими колоннами, дверными проёмами и углами стен на фоне частичного неба или перепада глубины (`fragLowCube`).
  - Исправлена потеря мультиплеерной синхронизации пресетов ГМ при быстром переключении из предпросмотра игрока обратно в режим ГМ внутри 0.5-секундного окна опроса комнаты.
  - Исправлено «залипание» высоты глаз миниатюры в позе прыжка/наклона после её установки на тайл (добавлен повторный замер после приземления) и добавлено отслеживание смены высоты при опрокидывании (Knockdown / Prone) на месте.
  - Исправлен возможный `NullReferenceException` (откат на медленный режим захвата) на досках с occluder-only ассетами (`Mesh == null, OccluderMesh != null`).
  - Исправлен FP16-бандинг глубины в `50%` PCSS на дальнем зуме, ложные переключения на полный проход у силуэтов, восстановление `RenderTexture.active` после даунсемплинга кубмап, единая ориентация UV во всех проходах и защита от `UnityException` при нехватке VRAM.
- **Оптимизация производительности (CPU, GPU и VRAM)**:
  - Убраны лишние перезахваты всей партии при подгрузке далёких зон доски (фильтрация по границам зоны) и при движении ползунка дальности зрения (асимметричный перезахват + квантование роста по 8 тайлов).
  - Внедрена двойная буферизация истории (`ping-pong`, без временного RT и `CopyTexture`) и прямой проход умножения для `50%` PCSS (`Обесцвечивание = 0%` или `Затемнение = 100%`) — экономия до `~88 МБ/кадр` пропускной способности в 1440p (`~199 МБ/кадр` в 4K).
  - В Нативном режиме (`Pass 6`) добавлены ранние проверки квадрата расстояния и `clip()` для отбрасывания невидимых и дальних пикселей без лишних операций ROP `Max`.
  - Временный буфер аргументов и вычислительный шейдер отсечения теперь общие для всех 12 слотов (~22 МБ VRAM), метаданные `IndirectInstancingArgs` кэшируются на рендерер (убраны тысячи icall-вызовов при пересечении зон), вспомогательные кубмапы PCSS выделяются лениво (~21 МБ VRAM экономии в режимах PCF), обработка швов грубой кубмапы ускорена в ~4 раза через `2×2 Gather`, а CPU-копия буфера прокси-крыш освобождается после загрузки на GPU.

---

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
