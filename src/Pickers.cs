using System;
using System.Reflection;
using HarmonyLib;
using PhoenixPoint.Common.View.ViewModules;
using PhoenixPoint.Geoscape.View.ViewControllers;
using UnityEngine;

namespace Renderforge
{
    /// <summary>The Renderforge rows in Options -> Graphics, all clones of the panel's own TextureQualityPicker
    /// (UIModuleGraphicsOptionsPanel.cs:25) placed directly under it, in this order:
    /// RENDERER, UPSCALER, DLSS MODEL, FRAME GENERATION. GraphicsPanel then places its DLSS quality picker + sharpness
    /// slider after the row this returns, so the order is decided in ONE place.
    /// RENDERER is deferred like the panel's own settings (HasChanges lights Apply, Apply commits + asks);
    /// UPSCALER switches the provider live (RenderforgeMod.SetUpscaler), and an unavailable entry just stays
    /// greyed with the tooltip (saved for the next launch under the right renderer, nothing switches now).</summary>
    internal static class Pickers
    {
        internal const string RendererName = "RenderforgeRenderer";
        internal const string UpscalerName = "RenderforgeUpscaler";
        internal const string FrameGenName = "RenderforgeFrameGen";
        internal const string ModelName = "RenderforgeDlssModel";

        private static readonly FieldInfo OnChangedField = AccessTools.Field(typeof(UIModuleGraphicsOptionsPanel), "_onChanged");
        private static readonly string[] RowNames = { RendererName, UpscalerName, ModelName, FrameGenName };
        private static bool loggedError;
        private static ArrowPickerController renderer, upscaler, model, frameGen;
        private static RendererMode pendingRenderer;
        private static bool rendererTouched;   // the user moved the RENDERER row since the panel opened
        private static int pendingUpscaler, pendingModel, pendingFrameGen;
        private static Action onChanged;

        private static readonly Action<int> OnRendererAction = OnRenderer;
        private static readonly Action<int> OnUpscalerAction = OnUpscaler;
        private static readonly Action<int> OnModelAction = OnModel;
        private static readonly Action<int> OnFrameGenAction = OnFrameGen;
        private static readonly Action ShowRendererAction = ShowRenderer;

        private static string cachedLabelsLang;
        private static string[] rendererLabels, upscalerLabels, modelLabels, frameGenLabels;

        private static void EnsureLabels()
        {
            string lang = DlssConfig.Language;
            if (rendererLabels != null && string.Equals(cachedLabelsLang, lang, StringComparison.Ordinal)) return;
            cachedLabelsLang = lang;
            rendererLabels = new[] { "DirectX 11", DlssConfig.Loc("DirectX 12 (experimental)", "DirectX 12 (экспериментально)") };
            // Index == UpscalerKind (declared Off, Auto, DLSS, FSR, XeSS).
            upscalerLabels = new[] { DlssConfig.Loc("Off", "Выкл"), DlssConfig.Loc("Auto", "Авто"), "DLSS", "FSR", "XeSS" };
            // Index == DlssModel (declared Auto, K, J, M, L, E, F).
            modelLabels = new[] { DlssConfig.Loc("Auto", "Авто"), "K", "J", "M", "L", "E (CNN)", "F (CNN)" };
            frameGenLabels = new[] { DlssConfig.Loc("Off", "Выкл"), "2x", "3x", "4x" };
        }

        private static string[] RendererLabels { get { EnsureLabels(); return rendererLabels; } }
        private static string[] UpscalerLabels { get { EnsureLabels(); return upscalerLabels; } }
        private static string[] ModelLabels { get { EnsureLabels(); return modelLabels; } }
        private static string[] FrameGenLabels { get { EnsureLabels(); return frameGenLabels; } }

        private static string UpscalerNameOf(UpscalerKind k)
        {
            switch (k)
            {
                case UpscalerKind.Off: return "Off";
                case UpscalerKind.Auto: return "Auto";
                case UpscalerKind.DLSS: return "DLSS";
                case UpscalerKind.FSR: return "FSR";
                case UpscalerKind.XeSS: return "XeSS";
                default: return "Auto";
            }
        }

        private static string ModelNameOf(DlssModel m)
        {
            switch (m)
            {
                case DlssModel.K: return "K";
                case DlssModel.J: return "J";
                case DlssModel.M: return "M";
                case DlssModel.L: return "L";
                case DlssModel.E: return "E";
                case DlssModel.F: return "F";
                default: return "Auto";
            }
        }

        private static string FrameGenNameOf(FrameGenMode m)
        {
            switch (m)
            {
                case FrameGenMode.X2: return "X2";
                case FrameGenMode.X3: return "X3";
                case FrameGenMode.X4: return "X4";
                default: return "Off";
            }
        }

        private static UpscalerKind UpscalerAt(int index)
        {
            return index >= 0 && index <= 4 ? (UpscalerKind)index : UpscalerKind.Auto;
        }

        /// <summary>Builds/re-syncs the three rows and returns the LAST one, for the caller to place after.</summary>
        internal static Transform Build(UIModuleGraphicsOptionsPanel panel)
        {
            var src = panel.TextureQualityPicker;
            var cfg = RenderforgeMod.Instance.Cfg;
            onChanged = OnChangedField != null ? (Action)OnChangedField.GetValue(panel) : null;

            Reset();
            EnsureLabels();
            renderer = Row(src, RendererName, DlssConfig.Loc("Renderer", "Рендерер"), src.transform.GetSiblingIndex() + 1);
            renderer.Init(rendererLabels.Length, pendingRenderer == RendererMode.DirectX12 ? 1 : 0, OnRendererAction);
            ShowRenderer();

            pendingUpscaler = (int)UpscalerAt((int)cfg.Upscaler);
            upscaler = Row(src, UpscalerName, DlssConfig.Loc("Upscaler", "Апскейлер"), renderer.transform.GetSiblingIndex() + 1);
            upscaler.Init(upscalerLabels.Length, pendingUpscaler, OnUpscalerAction);
            ShowUpscaler();

            pendingModel = DlssConfig.ClampIndex((int)cfg.DlssModel, modelLabels.Length, (int)DlssModel.Auto);
            model = Row(src, ModelName, DlssConfig.Loc("DLSS model", "Модель DLSS"), upscaler.transform.GetSiblingIndex() + 1);
            model.Init(modelLabels.Length, pendingModel, OnModelAction);
            ShowModel();

            pendingFrameGen = DlssConfig.ClampIndex((int)cfg.FrameGen, frameGenLabels.Length, (int)FrameGenMode.Off);
            frameGen = Row(src, FrameGenName, DlssConfig.Loc("Frame generation", "Генерация кадров"), model.transform.GetSiblingIndex() + 1);
            frameGen.Init(frameGenLabels.Length, pendingFrameGen, OnFrameGenAction);
            ShowFrameGen();

            return frameGen.transform;
        }

        /// <summary>Forget an uncommitted RENDERER choice: called on panel Init AND Deinit (UIModuleGraphicsOptionsPanel.cs:86,:107)
        /// so a change the user backed out of can never be committed by a later Apply.</summary>
        internal static void Reset()
        {
            var cfg = RenderforgeMod.Instance != null ? RenderforgeMod.Instance.Cfg : null;
            pendingRenderer = cfg != null ? RendererSwitch.Effective(cfg.Renderer) : RendererSwitch.Running;
            rendererTouched = false;
        }

        /// <summary>Drop the scene references on mod disable; the next panel Init rebuilds them.</summary>
        internal static void Clear()
        {
            GraphicsPanel.Detach(renderer);
            GraphicsPanel.Detach(upscaler);
            GraphicsPanel.Detach(model);
            GraphicsPanel.Detach(frameGen);
            renderer = upscaler = model = frameGen = null;
            rendererTouched = false;
            onChanged = null;
            loggedError = false;
            LutPanel.Clear();
            ColorVisionPanel.Clear();
            GradePanel.Clear();
            SceneStylePanel.Clear();
            QualityPanel.Clear();
        }

        internal static void Hide(Transform content)
        {
            if (content == null) return;
            foreach (string n in RowNames)
            {
                var t = content.Find(n);
                if (t != null) t.gameObject.SetActive(false);
            }
        }

        /// <summary>Re-index a built row without un-hiding it: Init() ends in SetEnabled(true), which does
        /// gameObject.SetActive(true) (ArrowPickerController.cs:59, :65). A row hidden by GraphicsPanel.Postfix
        /// (ShowInGraphicsOptions off) must stay hidden when a PPCLI/console setter re-syncs it. CurrentIndex's setter
        /// is private, so Init is the only writer; it is idempotent.</summary>
        internal static void ReInit(ArrowPickerController p, int range, int index, Action<int> onChanged)
        {
            bool shown = p.gameObject.activeSelf;
            p.Init(range, index, onChanged);
            p.gameObject.SetActive(shown);
        }

        private static ArrowPickerController Row(ArrowPickerController src, string name, string title, int siblingIndex)
        {
            var found = src.transform.parent.Find(name);
            ArrowPickerController p;
            if (found != null) p = found.GetComponent<ArrowPickerController>();
            else
            {
                var go = UnityEngine.Object.Instantiate(src.gameObject, src.transform.parent);
                go.name = name;
                p = go.GetComponent<ArrowPickerController>();
            }
            GraphicsPanel.SetRaw(p.Title, null, title.ToUpperInvariant());
            p.transform.SetSiblingIndex(siblingIndex);
            p.gameObject.SetActive(true);
            return p;
        }

        private static void ShowRenderer()
        {
            string label = RendererLabels[pendingRenderer == RendererMode.DirectX12 ? 1 : 0];
            if (pendingRenderer != RendererSwitch.Running)
                label += DlssConfig.Loc(" (restart pending)", " (нужен перезапуск)");
            GraphicsPanel.SetRaw(renderer.CurrentItem, renderer.CurrentItemText, label);
            GraphicsPanel.Grey(renderer.CurrentItem.gameObject, false);
            GraphicsPanel.Tip(renderer.CentralButton.gameObject,
                DlssConfig.Loc("DirectX 12 unlocks FSR, XeSS and frame generation. Changing it restarts the game.",
                               "DirectX 12 открывает FSR, XeSS и генерацию кадров. Смена требует перезапуска игры."));
        }

        private static void ShowUpscaler()
        {
            UpscalerKind want = UpscalerAt(pendingUpscaler);
            UpscalerKind resolved = Upscalers.Resolve(want);
            UpscalerKind ask = want == UpscalerKind.Auto ? resolved : want;   // grey the PIN (FSR on D3D11), not what it resolves to
            string reason = ask == UpscalerKind.Off ? null : Availability.Reason(Upscalers.FeatureOf(ask));
            UpscalerKind running = Upscalers.Running;   // the provider actually up, not Resolve's hardware guess: Off in post-only / after a failed init
            if (reason != null && want != UpscalerKind.Auto && running != want && running != UpscalerKind.Off)   // D3D11 FSR/XeSS pin: Auto's provider runs instead
                reason += string.Format(DlssConfig.Loc(" ({0} runs instead)", " (вместо него работает {0})"), UpscalerNameOf(running));
            string label = UpscalerLabels[(int)want];
            if (want == UpscalerKind.Auto && resolved != UpscalerKind.Off) label += " (" + UpscalerNameOf(resolved) + ")";
            GraphicsPanel.SetRaw(upscaler.CurrentItem, upscaler.CurrentItemText, label);
            GraphicsPanel.Grey(upscaler.CurrentItem.gameObject, reason != null);
            GraphicsPanel.Tip(upscaler.CentralButton.gameObject, reason ?? DlssConfig.Loc(
                "DLSS needs an NVIDIA RTX GPU; FSR and XeSS need DirectX 12. Switches live.",
                "DLSS требует видеокарту NVIDIA RTX; FSR и XeSS требуют DirectX 12. Переключается без перезапуска."));
        }

        /// <summary>Greyed with this tooltip while the running upscaler is not DLSS: the choice is still saved and applies
        /// the next time DLSS runs (FSR/XeSS have no NGX presets).</summary>
        private static void ShowModel()
        {
            if (model == null) return;
            // A live provider switch lands a few frames later (DlssDriver Idle -> ReinitNative): show the provider it lands
            // on, not the one still running. Same test RenderforgeMod.ApplyUpscaler uses to start the switch.
            UpscalerKind target = Upscalers.Resolve(Upscalers.Wanted);
            bool switching = target != UpscalerKind.Off && target != Upscalers.Running && Availability.Reason(Upscalers.FeatureOf(target)) == null;
            bool dlss = (switching ? target : Upscalers.Running) == UpscalerKind.DLSS;
            var labels = ModelLabels;
            int modelIdx = DlssConfig.ClampIndex(pendingModel, labels.Length, (int)DlssModel.Auto);
            GraphicsPanel.SetRaw(model.CurrentItem, model.CurrentItemText, labels[modelIdx]);
            GraphicsPanel.Grey(model.CurrentItem.gameObject, !dlss);
            GraphicsPanel.Tip(model.CentralButton.gameObject, dlss
                ? DlssConfig.Loc("Auto = K for DLAA/Quality/Balanced, M for Performance, L for Ultra Performance. K/J: transformer, best quality. M/L: newer transformer, sharper with less ghosting, L the most expensive. E/F: older CNN model, about half the GPU cost of K (deprecated by NVIDIA). Switches live.",
                                 "Авто = K для DLAA/Quality/Balanced, M для Performance, L для Ultra Performance. K/J: трансформер, лучшее качество. M/L: новый трансформер, резче и меньше шлейфов, L самая тяжёлая. E/F: старая CNN-модель, примерно вдвое дешевле K по GPU (NVIDIA пометила устаревшей). Переключается без перезапуска.")
                : DlssConfig.Loc("DLSS only: applies when the DLSS upscaler runs.", "Только для DLSS: применится, когда работает апскейлер DLSS."));
        }

        private static readonly int[] FrameGenCaps = { 0, Native.FG_CAP_2X, Native.FG_CAP_3X, Native.FG_CAP_4X };

        /// <summary>Null = selectable. Otherwise the row stays VISIBLE, greyed, with this as the tooltip - never hidden,
        /// never snapped back.</summary>
        private static string FrameGenReason(int index)
        {
            if (index <= 0 || index >= FrameGenCaps.Length) return null;
            string r = Availability.Reason(Feature.FrameGen);
            if (r != null) return r;
            uint caps = FrameGen.Caps;
            // Caps are 0 until a provider Create has run once (live or refused); only grey a multiplier we KNOW is unsupported.
            if (caps != 0 && (caps & (uint)FrameGenCaps[index]) == 0)
                return DlssConfig.Loc("Not supported by this GPU", "Не поддерживается этой видеокартой");
            return null;
        }

        private static void ShowFrameGen()
        {
            var labels = FrameGenLabels;
            int fgIdx = DlssConfig.ClampIndex(pendingFrameGen, labels.Length, (int)FrameGenMode.Off);
            string reason = FrameGenReason(fgIdx);
            GraphicsPanel.SetRaw(frameGen.CurrentItem, frameGen.CurrentItemText, labels[fgIdx]);
            GraphicsPanel.Grey(frameGen.CurrentItem.gameObject, reason != null);
            GraphicsPanel.Tip(frameGen.CentralButton.gameObject, reason ?? DlssConfig.Loc(
                "DirectX 12 with an upscaler active; 3x and 4x need DLSS-G on an RTX 50 GPU.",
                "Только DirectX 12 при включённом апскейлере; 3x и 4x — DLSS-G на видеокарте RTX 50."));
        }

        private static void OnRenderer(int index)
        {
            try
            {
                pendingRenderer = index == 1 ? RendererMode.DirectX12 : RendererMode.DirectX11;
                rendererTouched = true;
                ShowRenderer();
                if (onChanged != null) onChanged();   // lights the panel's Apply button
            }
            catch (Exception ex) { Log("renderer picker change failed", ex); }
        }

        private static void OnUpscaler(int index)
        {
            try
            {
                UpscalerKind kind = UpscalerAt(index);
                pendingUpscaler = (int)kind;
                if (RenderforgeMod.Instance == null) return;
                RenderforgeMod.SetUpscaler(UpscalerNameOf(kind));   // live switch (or refused with the row's reason) + save
                ShowUpscaler();
                ShowModel();                   // greyed unless DLSS runs
                GraphicsPanel.SyncQuality();   // the quality row's labels depend on the provider
            }
            catch (Exception ex) { Log("upscaler picker change failed", ex); }
        }

        private static void OnModel(int index)
        {
            try
            {
                pendingModel = DlssConfig.ClampIndex(index, ModelLabels.Length, (int)DlssModel.Auto);
                if (RenderforgeMod.Instance != null) RenderforgeMod.SetDlssModel(ModelNameOf((DlssModel)pendingModel));   // saved; the driver re-creates DLSS on it
                ShowModel();
            }
            catch (Exception ex) { Log("DLSS model picker change failed", ex); }
        }

        private static void OnFrameGen(int index)
        {
            try
            {
                pendingFrameGen = DlssConfig.ClampIndex(index, FrameGenLabels.Length, (int)FrameGenMode.Off);
                ShowFrameGen();
                if (RenderforgeMod.Instance == null || FrameGenReason(pendingFrameGen) != null) return;   // unavailable: greyed + tooltip, write nothing
                RenderforgeMod.SetFrameGen(FrameGenNameOf((FrameGenMode)pendingFrameGen));
            }
            catch (Exception ex) { Log("frame-generation picker change failed", ex); }
        }

        /// <summary>Picker differs from the config (must be written), OR the user moved it and it differs from the
        /// RUNNING API (config may already say so after a "No" to the restart dialog - Apply must still light
        /// so the dialog can be asked again).</summary>
        internal static bool RendererChanged
        {
            get
            {
                var cfg = RenderforgeMod.Instance != null ? RenderforgeMod.Instance.Cfg : null;
                return cfg != null && renderer != null
                    && (pendingRenderer != RendererSwitch.Effective(cfg.Renderer)
                        || (rendererTouched && pendingRenderer != RendererSwitch.Running));
            }
        }

        internal static void ApplyRenderer()
        {
            try
            {
                var cfg = RenderforgeMod.Instance != null ? RenderforgeMod.Instance.Cfg : null;
                if (cfg == null || renderer == null || !RendererChanged) return;
                bool ask = rendererTouched && pendingRenderer != RendererSwitch.Running;
                cfg.Renderer = pendingRenderer;
                rendererTouched = false;
                RenderforgeMod.SaveConfig();
                ShowRenderer();
                if (ask) RendererSwitch.Confirm(pendingRenderer == RendererMode.DirectX12, ShowRendererAction);
            }
            catch (Exception ex) { Log("renderer apply failed", ex); }
        }

        private static void Log(string what, Exception ex)
        {
            if (!loggedError && RenderforgeMod.Instance != null)
                RenderforgeMod.Instance.Logger.LogError("Renderforge " + what + ": " + ex);
            loggedError = true;
        }
    }

    /// <summary>RENDERER is a deferred setting: the panel's own Apply button commits it
    /// (UIModuleGraphicsOptionsPanel.cs:124 HasChanges, :137 Apply) - same shape as VideoPanel.</summary>
    [HarmonyPatch(typeof(UIModuleGraphicsOptionsPanel))]
    internal static class GraphicsPanelApply
    {
        [HarmonyPostfix, HarmonyPatch("HasChanges")]
        static void HasChanges(ref bool __result)
        {
            __result |= Pickers.RendererChanged;
        }

        [HarmonyPostfix, HarmonyPatch("Apply")]
        static void Apply()
        {
            Pickers.ApplyRenderer();
        }

        [HarmonyPostfix, HarmonyPatch("Deinit")]
        static void Deinit()
        {
            Pickers.Reset();
        }
    }
}
