using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PhoenixPoint.Modding;
using Renderforge.Localization;
using UnityEngine;

namespace Renderforge
{
    /// <summary>Passthrough = native CopyResource instead of NGX (pipeline proof); Depth/MotionVectors = the present
    /// camera shows depthRT/mvRT (stretched, raw values) instead of the DLSS output.</summary>
    public enum DebugView { None, Passthrough, Depth, MotionVectors }

    public enum OverlayCorner { TopLeft, TopCenter, TopRight, BottomCenter }

    /// <summary>Which graphics API the game should be launched with. Auto == DirectX11 (the game's own default);
    /// DirectX12 needs "-force-d3d12" on the command line, i.e. a restart (RendererSwitch).</summary>
    public enum RendererMode { Auto, DirectX11, DirectX12 }

    /// <summary>Frame generation multiplier. Off = the game presents every rendered frame and nothing else.
    /// 3x/4x exist only on DLSS-G with an RTX 50 GPU; the picker greys what Fg_Caps does not report.</summary>
    public enum FrameGenMode { Off, X2, X3, X4 }

    /// <summary>Original analytic colour grades. Ordinals cross the managed/native ABI; append only.</summary>
    public enum LutPreset { Off, RealisticDesaturated, Neutral, CinematicBleach, Vivid, BlackAndWhiteCinema, Noir, AmberFilm, Arctic, VintageSepia }

    /// <summary>Colour-vision correction (daltonization). Ordinals cross the managed/native ABI; append only.</summary>
    public enum ColorVisionMode { None, Deuteranopia, Protanopia, Tritanopia }

    /// <summary>Tactical vignette. Vanilla = whatever the level's volume shipped with (captured per volume);
    /// Off = the mod writes enabled.value = false on the runtime profile.</summary>
    public enum VignetteMode { Vanilla, Off }

    /// <summary>QualitySettings.shadowResolution. Vanilla = the captured preset value (High at Ultra);
    /// VeryHigh is Unity's top tier - the engine still caps the map at 4096 dir / 2048 spot / 1024 point.</summary>
    public enum ShadowResolutionMode { Vanilla, VeryHigh }

    /// <summary>Vanilla never writes anisotropic filtering at all. Force16 = ForceEnable +
    /// Texture.SetGlobalAnisotropicFilteringLimits(16, 16); the restore is the snapshot + limits (-1, -1).</summary>
    public enum AnisotropicMode { Vanilla, Force16 }

    /// <summary>QualitySettings.shadowCascades. Vanilla = the captured preset value (4 on High/Ultra);
    /// Two caps directional cascades to 2 (opt-in 4K/heavy-GPU knob, zero change on Vanilla).</summary>
    public enum ShadowCascadesMode { Vanilla, Two }

    /// <summary>DLSS SR model (NGX render preset). Auto = the shim's per-mode defaults: K for DLAA/Quality/Balanced,
    /// M for Performance, L for Ultra Performance. Any other value pins that preset for EVERY mode. Only presets the
    /// SDK 310.9 header still lists: J/K/L/M transformer, E/F CNN (deprecated by NVIDIA, about half the GPU cost of K).
    /// Ordinals are persisted in ModConfig.json; append only. The NGX value is DlssConfig.NgxPreset.</summary>
    public enum DlssModel { Auto, K, J, M, L, E, F }

    /// <summary>Public fields = the in-game mod settings UI + ModConfig.json (ModConfig.GetConfigFields).
    /// [ConfigField] = the English label; GetConfigFields routes label + description through Loc, so the embedded
    /// strings.csv translates them like every other string and the Ru dictionary stays the fallback.</summary>
    public class DlssConfig : ModConfig
    {
        // These values stay in GetConfigFields for the loader's serializer. ModSettingsFilter marks only the
        // call that is building Mods -> Renderforge, where duplicate normal Graphics/Screen rows are hidden.
        private static readonly HashSet<string> HiddenFromModSettings = new HashSet<string>
        {
            nameof(Mode), nameof(Sharpness), nameof(Renderer), nameof(Upscaler), nameof(DlssModel), nameof(FrameGen),
            nameof(LimitFrameRate), nameof(FrameRateLimit), nameof(Lut), nameof(LutStrength),
            nameof(SceneStyle), nameof(SceneStyleStrength), nameof(PixelSize), nameof(CrispFonts), nameof(PixelPerfectUi),
            nameof(Vignette), nameof(ShadowResolution), nameof(Anisotropic), nameof(LodBias),
            nameof(ColorVision), nameof(LevelsBlack), nameof(LevelsWhite), nameof(Contrast), nameof(Clarity),
            nameof(Exposure), nameof(Brightness), nameof(Saturation), nameof(Vibrance)
        };

        [ConfigField("DLSS mode", "Off, Auto (by resolution), DLAA, Quality, Balanced, Performance, Ultra Performance. Needs an active upscaler.")]
        public RenderforgeMode Mode = RenderforgeMode.Auto;
        [ConfigField("Sharpness", "RCAS sharpening after reconstruction; 0 = off. Default: 40.")]
        public int Sharpness = 40;                      // 0..100 -> RCAS 0..1, applied every frame, live
        [ConfigField("LUT filter", "Original colour grade applied after temporal reconstruction. Scene only; the HUD stays unchanged. Also in Options → Graphics.")]
        public LutPreset Lut = LutPreset.Off;
        [ConfigField("LUT strength", "0 = original image … 100 = full grade. Applied live. Default: 100.")]
        public int LutStrength = 100;
        [ConfigField("Scene style", "Off, Cartoon or PixelArt. Code-only scene filtering after reconstruction. Scene only; the HUD stays unchanged.")]
        public SceneStyle SceneStyle = SceneStyle.Off;
        [ConfigField("Style strength", "0 = original image, 100 = full style. Applied live.")]
        public int SceneStyleStrength = 100;
        [ConfigField("Pixel block size", "PixelArt: default 4 actual output pixels. Adjust from 2 to 16 for finer or stronger pixelation.")]
        public int PixelSize = 4;
        [ConfigField("Colour vision", "Off, Deuteranopia, Protanopia or Tritanopia. Redistributes colours the eye cannot separate onto channels it can. Scene only; the HUD stays unchanged. Also in Options → Graphics.")]
        public ColorVisionMode ColorVision = ColorVisionMode.None;
        // ReShade-style image sliders in the same post pass (GradePanel rows, live every frame). Chain order:
        // Exposure -> Levels -> Brightness -> Contrast -> Clarity -> Vibrance -> Saturation.
        [ConfigField("Exposure", "Exposure in tenths of a stop: 10 = +1 EV (twice the light), -10 = half. Applied first in the chain. Scene only; the HUD stays unchanged. Default: 0.")]
        public int Exposure = 0;                        // -40..40 = -4..4 EV
        [ConfigField("Black point", "Pixels darker than this become black and the rest stretch — deeper shadows. 0 = off. Default: 0.")]
        public int LevelsBlack = 0;                     // 0..40
        [ConfigField("White point", "Pixels brighter than this become white — brighter highlights. 255 = off. Default: 255.")]
        public int LevelsWhite = 255;                   // 215..255
        [ConfigField("Brightness", "Midtone brightness (gamma): black and white stay put, above 0 lifts the mids, below 0 sinks them. Scene only; the HUD stays unchanged. Default: 0.")]
        public int Brightness = 0;                      // -100..100
        [ConfigField("Contrast", "Pivots at mid-grey: 100 = off, below flattens, above deepens (dark scenes get darker). Default: 100.")]
        public int Contrast = 100;                      // 50..150
        [ConfigField("Clarity", "Local contrast on fine detail; 0 = off. Scene only; the HUD stays unchanged. Default: 0.")]
        public int Clarity = 0;                         // 0..100
        [ConfigField("Vibrance", "Saturation boost for muted colours only; vivid ones barely change. Below 0 mutes them. Scene only; the HUD stays unchanged. Default: 0.")]
        public int Vibrance = 0;                        // -100..100
        [ConfigField("Saturation", "Colour intensity of everything: 0 = greyscale, 100 = as rendered, 200 = double. Scene only; the HUD stays unchanged. Default: 100.")]
        public int Saturation = 100;                    // 0..200
        // Legacy (feature removed in 1.5.0): kept so an old ModConfig.json still round-trips; no UI, ignored at runtime
        // (OnModEnabled logs once when it is true).
        public bool CrispFonts = false;
        // Canvas.pixelPerfect on root overlay canvases + UI textures pinned to mip 0 (PixelPerfectUi / MipBias.UiPin).
        // On by default since 1.6.1: it is what removes the 1 px edge line on mod icons. Caveat: animated panels step by whole pixels.
        [ConfigField("Pixel-perfect UI", "Snaps interface elements to the pixel grid and keeps interface textures at full resolution: sharper text at non-native UI scales, no 1-pixel edge lines on mod icons; animated panels may move in whole-pixel steps. Applies live, no restart.")]
        public bool PixelPerfectUi = true;
        [ConfigField("Show DLSS in Graphics options")]
        public bool ShowInGraphicsOptions = true;
        // Pressed together with Ctrl+Alt (fixed chord, like ContentTool's fit bench Ctrl+Alt+B). No F-keys/Insert/End:
        // the user's keyboard has none, and F4/F5/F9/F10 are the game's quicksave/quickload/report keys anyway.
        // Letters free in the live PhoenixInput map (2026-09-02): b h j k l o p u. D is "Camera Right" - not usable.
        [ConfigField("DLSS on/off key (with Ctrl+Alt)", "Press Ctrl+Alt+<key>")]
        public KeyCode ToggleHotkey = KeyCode.U;        // Ctrl+Alt+U: DLSS (upscaler) on/off (Off <-> the last non-Off mode)
        [ConfigField("Overlay key (with Ctrl+Alt)", "Press Ctrl+Alt+<key>")]
        public KeyCode OverlayHotkey = KeyCode.O;       // Ctrl+Alt+O: benchmark overlay show/hide
        [ConfigField("Show benchmark overlay")]
        public bool ShowOverlay = false;
        [ConfigField("Overlay position")]
        public OverlayCorner OverlayPosition = OverlayCorner.TopCenter;
        [ConfigField("Overlay scale", "0.5 … 3")]
        public float OverlayScale = 1.0f;               // Overlay text size multiplier, 0.5..3
        [ConfigField("Frame rate limit", "Final presented FPS, including generated frames. Off = uncapped; turning it on disables VSync. Also in Options → Screen.")]
        public bool LimitFrameRate = false;             // off = uncapped (the game itself pins 60). VSync still caps at the monitor rate.
        [ConfigField("Max presented FPS", "30 … 300, including generated frames; used when the limit is on")]
        public int FrameRateLimit = 60;                 // final presented ceiling; native cap is floor(this / live FG multiplier)
        [ConfigField("Renderer", "Auto = DirectX 11. DirectX 12 is experimental. Changing it requires a restart.")]
        public RendererMode Renderer = RendererMode.Auto;
        [ConfigField("Upscaler", "Auto picks by GPU: NVIDIA → DLSS, Intel → XeSS, otherwise FSR (XeSS if the AMD DLLs are missing). DLSS needs an NVIDIA RTX GPU; FSR/XeSS need DirectX 12. Switches live.")]
        public UpscalerKind Upscaler = UpscalerKind.Auto;
        [ConfigField("DLSS model", "Auto = K (transformer) for DLAA/Quality/Balanced, M for Performance, L for Ultra Performance. K/J = transformer, best quality; M/L = newer transformer, sharper with less ghosting, L the most expensive; E/F = older CNN model, about half the GPU cost of K (deprecated by NVIDIA). DLSS only. Switches live.")]
        public DlssModel DlssModel = DlssModel.Auto;
        [ConfigField("Frame generation", "Off / 2x / 3x / 4x. DirectX 12 with an upscaler active; 3x and 4x need DLSS-G on an RTX 50 GPU.")]
        public FrameGenMode FrameGen = FrameGenMode.Off;
        [ConfigField("Vignette", "Vanilla keeps the game's own vignette; Off removes the darkened frame edges. Also in Options → Graphics.")]
        public VignetteMode Vignette = VignetteMode.Vanilla;
        [ConfigField("Shadow resolution", "Vanilla keeps the graphics preset's value; Very High raises the shadow map size. Also in Options → Graphics.")]
        public ShadowResolutionMode ShadowResolution = ShadowResolutionMode.Vanilla;
        [ConfigField("Anisotropic filtering", "Vanilla leaves per-texture filtering alone; 16x forces 16 samples on every texture. Also in Options → Graphics.")]
        public AnisotropicMode Anisotropic = AnisotropicMode.Vanilla;
        [ConfigField("LOD detail", "0 = the graphics preset's own value. 1.0 … 4.0 keeps higher-detail models at distance (below the preset's value = less detail); costs GPU time and VRAM. Also in Options → Graphics.")]
        public float LodBias = 0f;             // 0 = vanilla (write the captured baseline back); otherwise clamped to 1..4
        [ConfigField("Shadow cascades", "Vanilla keeps the graphics preset's cascade count (4 on Ultra); Two caps directional shadow cascades to 2 for higher FPS at 4K or in heavy scenes.")]
        public ShadowCascadesMode ShadowCascades = ShadowCascadesMode.Vanilla;
        [ConfigField("Fast bloom", "Off keeps the vanilla 13-tap bloom filter; On switches Bloom to Unity's faster 4-tap box filter (slightly wider glow, higher FPS at 4K).")]
        public bool BloomFastMode = false;
        [ConfigField("Performance fixes", "Enables verified engine and UI performance optimizations (render, tactical and Geoscape hot paths). Applies live, no restart.")]
        public bool PerformanceFixes = true;
        [ConfigField("Skip intro movies", "Skips the startup logo video and home screen intro cinematic on launch. Applies on next launch; defers to TFTV if enabled.")]
        public bool SkipIntroMovies = true;

        // field ID -> (RU label, RU description); English comes from the attribute above.
        private static readonly Dictionary<string, string[]> Ru = new Dictionary<string, string[]>
        {
            { nameof(Mode), new[] { "Режим DLSS", "Выкл, Авто (по разрешению), DLAA, Quality, Balanced, Performance, Ultra Performance. Нужен работающий апскейлер." } },
            { nameof(Sharpness), new[] { "Резкость", "Резкость RCAS после реконструкции; 0 = выкл. По умолчанию: 40." } },
            { nameof(Lut), new[] { "LUT-фильтр", "Оригинальная цветокоррекция тактических миссий после темпоральной реконструкции. Только тактические миссии; только сцена, интерфейс не меняется. Также в Настройки → Графика." } },
            { nameof(LutStrength), new[] { "Сила LUT", "0 = оригинал … 100 = полный эффект. Применяется сразу. По умолчанию: 100." } },
            { nameof(SceneStyle), new[] { "Стиль сцены", "Выкл, мультфильм или пиксель-арт. Стилизация кодом после реконструкции. Только сцена, интерфейс не меняется." } },
            { nameof(SceneStyleStrength), new[] { "Сила стилизации", "0 = оригинал, 100 = полный эффект. Применяется сразу." } },
            { nameof(PixelSize), new[] { "Размер пикселя", "По умолчанию 4 пикселя экрана. Диапазон 2–16: от мелкой до крупной пикселизации." } },
            { nameof(ColorVision), new[] { "Цветовое зрение", "Выкл, дейтеранопия, протанопия или тританопия. Перераспределяет неразличимые цвета на различимые каналы. Только тактические миссии; только сцена, интерфейс рисуется после этого прохода. Также в Настройки → Графика." } },
            { nameof(Exposure), new[] { "Экспозиция", "Экспозиция в десятых долях ступени: 10 = +1 EV (вдвое больше света), -10 = вдвое меньше. Применяется первой в цепочке. Только сцена, интерфейс не меняется. По умолчанию: 0." } },
            { nameof(LevelsBlack), new[] { "Точка чёрного", "Пиксели темнее этого значения становятся чёрными, остальные растягиваются — тени глубже. 0 = выкл. По умолчанию: 0." } },
            { nameof(LevelsWhite), new[] { "Точка белого", "Пиксели ярче этого значения становятся белыми — светлые участки ярче. 255 = выкл. По умолчанию: 255." } },
            { nameof(Brightness), new[] { "Яркость", "Яркость средних тонов (гамма): чёрный и белый остаются на месте, выше 0 средние тона светлее, ниже 0 — темнее. Только сцена, интерфейс не меняется. По умолчанию: 0." } },
            { nameof(Contrast), new[] { "Контраст", "Опорная точка — средний серый: 100 = выкл, ниже — мягче, выше — контрастнее (тёмные сцены темнеют). По умолчанию: 100." } },
            { nameof(Clarity), new[] { "Чёткость", "Локальный контраст мелких деталей; 0 = выкл. Только сцена, интерфейс не меняется. По умолчанию: 0." } },
            { nameof(Vibrance), new[] { "Красочность", "Усиление насыщенности только приглушённых цветов; яркие почти не меняются. Ниже 0 — приглушает. Только сцена, интерфейс не меняется. По умолчанию: 0." } },
            { nameof(Saturation), new[] { "Насыщенность", "Интенсивность всех цветов: 0 = чёрно-белое, 100 = как отрисовано, 200 = вдвое сильнее. Только сцена, интерфейс не меняется. По умолчанию: 100." } },
            { nameof(PixelPerfectUi), new[] { "Пиксельная точность интерфейса", "Привязывает элементы интерфейса к пиксельной сетке и держит текстуры интерфейса в полном разрешении: текст чётче при ненативном масштабе интерфейса, нет линий в 1 пиксель по краям иконок модов; анимированные панели могут двигаться шагами в целый пиксель. Применяется сразу, без перезапуска." } },
            { nameof(ShowInGraphicsOptions), new[] { "Показывать DLSS в настройках графики", null } },
            { nameof(ToggleHotkey), new[] { "Клавиша DLSS вкл/выкл (с Ctrl+Alt)", "Нажимайте Ctrl+Alt+<клавиша>" } },
            { nameof(OverlayHotkey), new[] { "Клавиша оверлея (с Ctrl+Alt)", "Нажимайте Ctrl+Alt+<клавиша>" } },
            { nameof(ShowOverlay), new[] { "Показывать оверлей (бенчмарк)", null } },
            { nameof(OverlayPosition), new[] { "Положение оверлея", null } },
            { nameof(OverlayScale), new[] { "Масштаб оверлея", "0.5 … 3" } },
            { nameof(LimitFrameRate), new[] { "Ограничение частоты кадров", "Итоговые FPS с учётом сгенерированных кадров. Выкл = без ограничения; при включении VSync выключается. Также в Настройки → Экран." } },
            { nameof(FrameRateLimit), new[] { "Макс. итоговых FPS", "30 … 300 с учётом сгенерированных кадров; действует при включённом ограничении" } },
            { nameof(Renderer), new[] { "Рендерер", "Авто = DirectX 11. DirectX 12 — экспериментальный. Смена требует перезапуска." } },
            { nameof(Upscaler), new[] { "Апскейлер", "Авто выбирает по видеокарте: NVIDIA → DLSS, Intel → XeSS, иначе FSR (XeSS, если нет DLL AMD). DLSS требует видеокарту NVIDIA RTX; FSR/XeSS требуют DirectX 12. Переключается без перезапуска." } },
            { nameof(DlssModel), new[] { "Модель DLSS", "Авто = K (трансформер) для DLAA/Quality/Balanced, M для Performance, L для Ultra Performance. K/J — трансформер, лучшее качество; M/L — новый трансформер, резче и меньше шлейфов, L самая тяжёлая; E/F — старая CNN-модель, примерно вдвое дешевле K по GPU (NVIDIA пометила устаревшей). Только DLSS. Переключается без перезапуска." } },
            { nameof(FrameGen), new[] { "Генерация кадров", "Выкл / 2x / 3x / 4x. Только DirectX 12 при включённом апскейлере; 3x и 4x — DLSS-G на видеокарте RTX 50." } },
            { nameof(Vignette), new[] { "Виньетка", "Только тактические миссии. «Как в игре» сохраняет виньетку миссии; «Выкл» убирает затемнение по краям кадра. Также в Настройки → Графика." } },
            { nameof(ShadowResolution), new[] { "Разрешение теней", "«Как в игре» — значение выбранного пресета; «Очень высокое» увеличивает размер карты теней. Также в Настройки → Графика." } },
            { nameof(Anisotropic), new[] { "Анизотропная фильтрация", "«Как в игре» ничего не меняет; «16x» включает 16 выборок для всех текстур. Также в Настройки → Графика." } },
            { nameof(LodBias), new[] { "Детализация LOD", "0 = значение выбранного пресета. 1.0 … 4.0 — модели дольше остаются детальными вдали (ниже значения пресета — меньше деталей); расход GPU и видеопамяти растёт. Также в Настройки → Графика." } },
            { nameof(ShadowCascades), new[] { "Каскады теней", "«Как в игре» сохраняет число каскадов выбранного пресета (4 на Ультра); «Two» ограничивает каскады направленных теней до 2 для более высокого FPS в 4K и тяжёлых сценах." } },
            { nameof(BloomFastMode), new[] { "Быстрый Bloom", "Выкл — стандартный 13-точечный фильтр свечения; Вкл — более быстрый 4-точечный фильтр Unity (чуть шире ореол, выше FPS в 4K)." } },
            { nameof(PerformanceFixes), new[] { "Исправления производительности", "Включает проверенные оптимизации производительности движка и интерфейса (рендер, тактика и геоскейп). Применяется сразу, без перезапуска." } },
            { nameof(SkipIntroMovies), new[] { "Пропуск вступительных роликов", "Пропускает логотип при запуске и вступительный ролик на главном экране. Применяется при следующем запуске; уступает TFTV, если он включён." } },
        };

        // ---- Language table: src\Localization\strings.csv, embedded as "Renderforge.strings.csv". Key = the English
        // string exactly as written at the call site; the other columns carry TFTV's language names. A missing file,
        // a bad header or an empty cell fall back to the inline EN/RU pair at the call site.
        private static StringTable table;
        private static string loadedLang;
        private static bool loadFailed;
        private static Action<string> stringLog;

        /// <summary>I2 language code: "en", "ru", "zh-CN", … (LocalizationManager.cs:82, a field read after
        /// InitializeIfNeeded). "en" before I2 is up or on any failure.</summary>
        internal static string Language
        {
            get { try { return I2.Loc.LocalizationManager.CurrentLanguageCode ?? "en"; } catch { return "en"; } }
        }

        private static bool IsEnglish(string lang)
        {
            return lang == null || lang == "en"
                || (lang.Length > 2 && lang[0] == 'e' && lang[1] == 'n' && lang[2] == '-');
        }

        private static bool IsRussian(string lang)
        {
            return lang != null && (lang == "ru"
                || (lang.Length > 2 && lang[0] == 'r' && lang[1] == 'u' && lang[2] == '-'));
        }

        /// <summary>The table's cell for the current language when it has one; else the inline RU while the game
        /// runs in Russian; else EN. Lazy-loads only the active language on first non-EN call.</summary>
        internal static string Loc(string en, string ru)
        {
            string lang = Language;
            if (IsEnglish(lang)) return en;
            EnsureStringsLoaded(lang);
            string hit = table != null ? table.Lookup(en, lang) : null;
            if (hit != null) return hit;
            return ru != null && IsRussian(lang) ? ru : en;
        }

        /// <summary>Record the logger and reset cached strings (OnModEnabled). Actual CSV parsing is deferred
        /// until the first non-English Loc() call, loading only the active language column.</summary>
        internal static void LoadStrings(Action<string> log)
        {
            table = null;
            loadedLang = null;
            loadFailed = false;
            stringLog = log;
        }

        private static void EnsureStringsLoaded(string lang)
        {
            if (loadFailed || string.Equals(loadedLang, lang, StringComparison.Ordinal)) return;
            if (table != null && table.HasLanguage(lang)) { loadedLang = lang; return; }
            loadedLang = lang;
            table = null;
            var log = stringLog;
            try
            {
                using (var stream = typeof(DlssConfig).Assembly.GetManifestResourceStream("Renderforge.strings.csv"))
                {
                    if (stream == null) { loadFailed = true; log?.Invoke("strings.csv missing from the assembly - EN/RU fallback"); return; }
                    string text;
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true)) text = reader.ReadToEnd();   // BOM dropped
                    string error;
                    var parsed = StringTable.ParseLanguage(text, lang, out error);
                    if (parsed == null) { loadFailed = true; log?.Invoke("strings.csv " + error + " - EN/RU fallback"); return; }
                    table = parsed;
                    log?.Invoke("strings.csv: " + parsed.KeyCount + " keys for '" + lang + "'");
                }
            }
            catch (Exception ex) { loadFailed = true; table = null; log?.Invoke("strings.csv parse failed - EN/RU fallback: " + ex.Message); }
        }

        private static readonly Predicate<ModConfigField> IsHiddenField = field => HiddenFromModSettings.Contains(field.ID);

        internal static int ClampIndex(int index, int length, int fallback = 0)
        {
            if (length <= 0) return 0;
            return index >= 0 && index < length ? index : (fallback >= 0 && fallback < length ? fallback : 0);
        }

        /// <summary>Validate enums and clamp numeric ranges deserialized from ModConfig.json so out-of-range
        /// values never throw IndexOutOfRangeException in UI pickers or sliders.</summary>
        internal void Normalize()
        {
            Mode = Mode >= RenderforgeMode.Off && Mode <= RenderforgeMode.UltraQualityPlus ? Mode : RenderforgeMode.Auto;
            Sharpness = Mathf.Clamp(Sharpness, 0, 100);
            Lut = Lut >= LutPreset.Off && Lut <= LutPreset.VintageSepia ? Lut : LutPreset.Off;
            LutStrength = Mathf.Clamp(LutStrength, 0, 100);
            SceneStyle = SceneStyle >= SceneStyle.Off && SceneStyle <= SceneStyle.PixelArt ? SceneStyle : SceneStyle.Off;
            SceneStyleStrength = Mathf.Clamp(SceneStyleStrength, 0, 100);
            PixelSize = Mathf.Clamp(PixelSize, 2, 16);
            ColorVision = ColorVision >= ColorVisionMode.None && ColorVision <= ColorVisionMode.Tritanopia ? ColorVision : ColorVisionMode.None;
            Exposure = Mathf.Clamp(Exposure, -40, 40);
            LevelsBlack = Mathf.Clamp(LevelsBlack, 0, 40);
            LevelsWhite = Mathf.Clamp(LevelsWhite, 215, 255);
            Brightness = Mathf.Clamp(Brightness, -100, 100);
            Contrast = Mathf.Clamp(Contrast, 50, 150);
            Clarity = Mathf.Clamp(Clarity, 0, 100);
            Vibrance = Mathf.Clamp(Vibrance, -100, 100);
            Saturation = Mathf.Clamp(Saturation, 0, 200);
            OverlayPosition = OverlayPosition >= OverlayCorner.TopLeft && OverlayPosition <= OverlayCorner.BottomCenter ? OverlayPosition : OverlayCorner.TopCenter;
            OverlayScale = float.IsNaN(OverlayScale) || float.IsInfinity(OverlayScale) ? 1.0f : Mathf.Clamp(OverlayScale, 0.5f, 3.0f);
            FrameRateLimit = Mathf.Clamp(FrameRateLimit, 30, 300);
            Renderer = Renderer >= RendererMode.Auto && Renderer <= RendererMode.DirectX12 ? Renderer : RendererMode.Auto;
            Upscaler = Upscaler >= UpscalerKind.Off && Upscaler <= UpscalerKind.XeSS ? Upscaler : UpscalerKind.Auto;
            DlssModel = DlssModel >= DlssModel.Auto && DlssModel <= DlssModel.F ? DlssModel : DlssModel.Auto;
            FrameGen = FrameGen >= FrameGenMode.Off && FrameGen <= FrameGenMode.X4 ? FrameGen : FrameGenMode.Off;
            Vignette = Vignette >= VignetteMode.Vanilla && Vignette <= VignetteMode.Off ? Vignette : VignetteMode.Vanilla;
            ShadowResolution = ShadowResolution >= ShadowResolutionMode.Vanilla && ShadowResolution <= ShadowResolutionMode.VeryHigh ? ShadowResolution : ShadowResolutionMode.Vanilla;
            Anisotropic = Anisotropic >= AnisotropicMode.Vanilla && Anisotropic <= AnisotropicMode.Force16 ? Anisotropic : AnisotropicMode.Vanilla;
            LodBias = !float.IsNaN(LodBias) && !float.IsInfinity(LodBias) && LodBias > 0f ? Mathf.Clamp(LodBias, 1f, 4f) : 0f;
            ShadowCascades = Enum.IsDefined(typeof(ShadowCascadesMode), ShadowCascades) ? ShadowCascades : ShadowCascadesMode.Vanilla;
        }

        /// <summary>NVSDK_NGX_DLSS_Hint_Render_Preset value for Dlss_SetDlssPreset; 0 = the shim's per-mode defaults.</summary>
        internal static int NgxPreset(DlssModel m)
        {
            switch (m)
            {
                case DlssModel.E: return 5;
                case DlssModel.F: return 6;
                case DlssModel.J: return 10;
                case DlssModel.K: return 11;
                case DlssModel.L: return 12;
                case DlssModel.M: return 13;
                default: return 0;
            }
        }

        public override List<ModConfigField> GetConfigFields()
        {
            List<ModConfigField> fields = base.GetConfigFields();
            if (!ModSettingsFilter.Building) return fields;
            fields.RemoveAll(IsHiddenField);
            for (int i = 0; i < fields.Count; i++)
            {
                ModConfigField field = fields[i];
                if (!Ru.TryGetValue(field.ID, out var ru)) continue;
                var en = field.GetText; var enDesc = field.GetDescription;   // the [ConfigField] delegates
                field.GetText = () => Loc(en?.Invoke(), ru[0]);
                field.GetDescription = () => Loc(enDesc?.Invoke(), ru[1]);
            }
            return fields;
        }
    }
}
