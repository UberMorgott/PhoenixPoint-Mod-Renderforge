using System;
using HarmonyLib;
using I2.Loc;
using PhoenixPoint.Common.View.ViewModules;
using PhoenixPoint.Geoscape.View.ViewControllers;
using UnityEngine;
using UnityEngine.UI;

namespace Renderforge
{
    /// <summary>Native "DLSS" picker in the game's Graphics options panel: a clone of the TextureQuality
    /// ArrowPickerController (UIModuleGraphicsOptionsPanel.cs:25), rebuilt/re-synced by the panel's own
    /// parameterless Init() (:86, called by Init(bool, Action) :69 on every options open). Immediate apply
    /// (no Apply-button flow: the panel's _onChanged/HasChanges track only the graphics preset).</summary>
    [HarmonyPatch(typeof(UIModuleGraphicsOptionsPanel), "Init", new Type[0])]
    internal static class GraphicsPanel
    {
        private const string Name = "DlssPicker";
        private const string SliderName = "DlssSharpness";
        // Provider-dependent: DLSS calls the 1.0x ratio "DLAA", FSR/XeSS call it "Native AA".
        private static string[] Labels { get { return Upscalers.QualityLabels; } }
        private static readonly Action<int> OnQualityChanged = OnChanged;
        private static readonly UnityEngine.Events.UnityAction<float> OnSharpAction = OnSharp;
        private static bool loggedError;
        private static ArrowPickerController picker;
        private static Slider sharp;
        private static Transform sharpValue;
        private static Transform content;

        static void Postfix(UIModuleGraphicsOptionsPanel __instance)
        {
            try
            {
                var mod = RenderforgeMod.Instance;
                var src = __instance.TextureQualityPicker;
                if (mod == null || src == null) return;
                content = src.transform.parent;
                var existing = content.Find(Name);
                if (!mod.Cfg.ShowInGraphicsOptions)
                {
                    Pickers.Reset();
                    HideAll(content);
                    return;
                }
                mod.Cfg.Normalize();
                // RENDERER / UPSCALER / FRAME GENERATION first; our quality row goes after the last of them.
                Transform after = Pickers.Build(__instance);
                if (existing != null) picker = existing.GetComponent<ArrowPickerController>();
                else
                {
                    var go = UnityEngine.Object.Instantiate(src.gameObject, content);
                    go.name = Name;
                    picker = go.GetComponent<ArrowPickerController>();
                }
                SetRaw(picker.Title, null, DlssConfig.Loc("Quality", "Качество").ToUpperInvariant());
                picker.transform.SetSiblingIndex(after.GetSiblingIndex() + 1);
                picker.gameObject.SetActive(true);
                var labels = Labels;
                int idx = LabelIndex(mod.Cfg.Mode, labels.Length);
                picker.Init(labels.Length, idx, OnQualityChanged);
                BuildSlider(__instance, picker.transform, mod.Cfg);
                after = LutPanel.Build(__instance, sharp != null ? sharp.transform.parent : picker.transform, mod.Cfg);
                after = ColorVisionPanel.Build(__instance, after, mod.Cfg);
                after = GradePanel.Build(__instance, after, mod.Cfg);
                after = SceneStylePanel.Build(__instance, after, mod.Cfg);
                after = QualityPanel.Build(__instance, after, mod.Cfg);
                GradePanel.BuildReset(__instance, after);   // the reset row is the LAST Renderforge row
                SyncQuality();
            }
            catch (Exception ex)
            {
                if (!loggedError) RenderforgeMod.Instance?.Logger.LogError("Renderforge graphics-panel picker failed: " + ex);
                loggedError = true;
            }
        }

        private static void HideAll(Transform parent)
        {
            if (parent == null) return;
            Pickers.Hide(parent);
            var existing = parent.Find(Name);
            if (existing != null) existing.gameObject.SetActive(false);
            var hidden = parent.Find(SliderName);
            if (hidden != null) hidden.gameObject.SetActive(false);
            LutPanel.Hide(parent);
            ColorVisionPanel.Hide(parent);
            GradePanel.Hide(parent);
            SceneStylePanel.Hide(parent);
            QualityPanel.Hide(parent);
        }

        internal static void Detach(ArrowPickerController p)
        {
            if (p == null) return;
            p.Deinit();
            p.gameObject.SetActive(false);
        }

        internal static void Detach(Slider s)
        {
            if (s == null) return;
            s.onValueChanged.RemoveAllListeners();
            if (s.transform.parent != null) s.transform.parent.gameObject.SetActive(false);
        }

        /// <summary>Detach listeners, hide added rows, and drop cached UI references on mod disable; the next panel Init rebuilds them.</summary>
        internal static void Reset()
        {
            Detach(picker);
            Detach(sharp);
            if (content != null) HideAll(content);
            picker = null;
            sharp = null;
            sharpValue = null;
            content = null;
            loggedError = false;
        }

        private static string QualityReason(DlssConfig cfg)
        {
            if (cfg.Upscaler == UpscalerKind.Off)
                return DlssConfig.Loc("Turn an upscaler on first", "Сначала включите апскейлер");
            string reason = Availability.Reason(Upscalers.ActiveFeature);
            if (reason != null) return reason;
            if (Upscalers.Resolve(cfg.Upscaler) == UpscalerKind.Off)
                return DlssConfig.Loc("Turn an upscaler on first", "Сначала включите апскейлер");
            return null;
        }

        /// <summary>Repaints the quality row's label + grey from the config and Availability. Called after our own
        /// changes and by Pickers when the UPSCALER row moves.</summary>
        internal static void SyncQuality()
        {
            var mod = RenderforgeMod.Instance;
            if (picker == null || mod == null) return;
            var labels = Labels;
            int idx = LabelIndex(mod.Cfg.Mode, labels.Length);
            string reason = QualityReason(mod.Cfg);
            Pickers.ReInit(picker, labels.Length, idx, OnQualityChanged);
            SetRaw(picker.CurrentItem, picker.CurrentItemText, labels[idx]);
            Grey(picker.CurrentItem.gameObject, reason != null);
            Tip(picker.CentralButton.gameObject, reason);
            SetSliderEnabled(RenderforgeMod.Available);   // NIS sharpen runs in every generation, Mode Off and post-only included
        }

        /// <summary>Row index for a config mode. UltraQuality/UltraQualityPlus exist only in XeSS's label set; on
        /// DLSS/FSR the shim runs them as Quality (ToNgxQuality / ToFfxQuality `default`), so the label says so too.</summary>
        private static int LabelIndex(RenderforgeMode mode, int labelCount)
        {
            int idx = (int)mode;
            if (idx < 0) return 0;
            if (idx >= labelCount)
                return idx <= (int)RenderforgeMode.UltraQualityPlus ? (int)RenderforgeMode.Quality : 0;
            return idx;
        }

        private static string ModeName(RenderforgeMode mode)
        {
            switch (mode)
            {
                case RenderforgeMode.Off: return "Off";
                case RenderforgeMode.Auto: return "Auto";
                case RenderforgeMode.DLAA: return "DLAA";
                case RenderforgeMode.Quality: return "Quality";
                case RenderforgeMode.Balanced: return "Balanced";
                case RenderforgeMode.Performance: return "Performance";
                case RenderforgeMode.UltraPerformance: return "UltraPerformance";
                case RenderforgeMode.UltraQuality: return "UltraQuality";
                case RenderforgeMode.UltraQualityPlus: return "UltraQualityPlus";
                default: return "Off";
            }
        }

        private static string DebugViewName(DebugView view)
        {
            switch (view)
            {
                case DebugView.Passthrough: return "Passthrough";
                case DebugView.Depth: return "Depth";
                case DebugView.MotionVectors: return "MotionVectors";
                default: return "None";
            }
        }

        private static void OnChanged(int i)
        {
            try
            {
                var mod = RenderforgeMod.Instance;
                var target = picker;
                if (mod == null || target == null) return;
                var labels = Labels;
                int safe = DlssConfig.ClampIndex(i, labels.Length, 0);
                string reason = QualityReason(mod.Cfg);
                if (reason != null)
                {
                    // Not usable on this API/GPU (or Upscaler == Off): show the choice greyed, write nothing.
                    SetRaw(target.CurrentItem, target.CurrentItemText, labels[safe]);
                    Grey(target.CurrentItem.gameObject, true);
                    Tip(target.CentralButton.gameObject, reason);
                    return;
                }
                RenderforgeMod.SetMode(ModeName((RenderforgeMode)safe), DebugViewName(Diagnostics.View));
                RenderforgeMod.SaveConfig();
                SyncQuality();
            }
            catch (Exception ex)
            {
                if (!loggedError) RenderforgeMod.Instance?.Logger.LogError("Renderforge picker change failed: " + ex);
                loggedError = true;
            }
        }

        /// <summary>"SHARPNESS" slider row right under the picker: a clone of the panel's own ShadowDistance row (same
        /// TextAndSlider prefab family as VideoPanel's rows: "Slider", label "UITextGeneric_Medium (1)", readout
        /// "UITextGeneric_Medium"). Immediate apply like the picker; greyed while the picker is Off.</summary>
        private static void BuildSlider(UIModuleGraphicsOptionsPanel panel, Transform picker, DlssConfig cfg)
        {
            var srcSlider = panel.ShadowDistanceSlider;
            if (srcSlider == null) return;
            var content = picker.parent;
            var row = content.Find(SliderName);
            if (row == null)
            {
                var go = UnityEngine.Object.Instantiate(srcSlider.transform.parent.gameObject, content);
                go.name = SliderName;
                row = go.transform;
            }
            row.SetSiblingIndex(picker.GetSiblingIndex() + 1);
            row.gameObject.SetActive(true);
            sharp = row.GetComponentInChildren<Slider>(true);
            sharpValue = row.Find("UITextGeneric_Medium");
            var label = row.Find("UITextGeneric_Medium (1)");
            if (label != null) SetRaw(label.GetComponent<Localize>(), label.GetComponent<Text>(), DlssConfig.Loc("Sharpness", "Резкость").ToUpperInvariant());
            if (sharpValue != null) sharpValue.gameObject.SetActive(true);
            sharp.gameObject.SetActive(true);
            sharp.wholeNumbers = true;
            sharp.minValue = 0;
            sharp.maxValue = 100;
            sharp.SetValueWithoutNotify(Mathf.Clamp(cfg.Sharpness, 0, 100));
            ShowSharp((int)sharp.value);
            sharp.onValueChanged.RemoveAllListeners();
            sharp.onValueChanged.AddListener(OnSharpAction);
            Tip(sharp.gameObject, DlssConfig.Loc("RCAS sharpening after reconstruction; 0 = off. Default: 40.",
                                                 "Резкость RCAS после реконструкции; 0 = выкл. По умолчанию: 40."));
            SetSliderEnabled(RenderforgeMod.Available);
        }

        /// <summary>Slider position + readout from the config (GradePanel.ResetAll writes Sharpness behind the slider).</summary>
        internal static void SyncSharpness()
        {
            var cfg = RenderforgeMod.Instance?.Cfg;
            if (sharp == null || cfg == null) return;
            int v = Mathf.Clamp(cfg.Sharpness, 0, 100);
            sharp.SetValueWithoutNotify(v);
            ShowSharp(v);
        }

        private static void OnSharp(float v)
        {
            try
            {
                var mod = RenderforgeMod.Instance;
                if (mod == null) return;
                mod.Cfg.Sharpness = (int)v;      // the driver reads it every frame: live
                ShowSharp((int)v);
                RenderforgeMod.SaveConfig();
            }
            catch (Exception ex)
            {
                if (!loggedError) RenderforgeMod.Instance?.Logger.LogError("Renderforge sharpness change failed: " + ex);
                loggedError = true;
            }
        }

        private static void ShowSharp(int v)
        {
            if (sharpValue != null) SetRaw(sharpValue.GetComponent<Localize>(), sharpValue.GetComponent<Text>(), v.ToString());
        }

        // Same grey as VideoPanel.SetSliderEnabled: interactable alone shows nothing on this prefab, a CanvasGroup does.
        private static void SetSliderEnabled(bool on)
        {
            if (sharp == null) return;
            sharp.interactable = on;
            Grey(sharp.gameObject, !on);
            if (sharpValue != null) Grey(sharpValue.gameObject, !on);
        }

        /// <summary>I2 Localize (Localize.cs:122 OnEnable / :336 SetTerm) overwrites the Text with a term lookup, and a
        /// missing term leaves the old text (:154,:169); so disable the bind and write the raw string.</summary>
        internal static void SetRaw(Localize bind, Text text, string value)
        {
            if (bind != null)
            {
                bind.enabled = false;
                if (text == null) text = bind.GetComponent<Text>() ?? bind.GetComponentInChildren<Text>(true);
            }
            if (text != null) text.text = value;
        }

        /// <summary>Same grey as SetSliderEnabled: interactable alone shows nothing on these prefabs, a CanvasGroup does.</summary>
        internal static void Grey(GameObject go, bool grey)
        {
            if (go == null) return;
            var cg = go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>();
            cg.alpha = grey ? 0.35f : 1f;
        }

        /// <summary>The game's OWN tooltip (UITooltipText.cs:7, IPointerEnterHandler at :99) - it clones the
        /// game's "Interface/UI_Prefabs/UI_Tooltip" prefab (:52). Attach it to something that receives pointer
        /// events (a picker's CentralButton). tip == null/empty disables it.</summary>
        internal static void Tip(GameObject go, string tip)
        {
            if (go == null) return;
            var t = go.GetComponent<UITooltipText>();
            if (string.IsNullOrEmpty(tip))
            {
                if (t != null) t.Enabled = false;
                return;
            }
            if (t == null)
            {
                t = go.AddComponent<UITooltipText>();
                t.Position = UITooltip.Position.RightMiddle;
                t.MaxWidth = 300;
                t.AppearTime = 0.3f;
                t.FadeInTime = 8f;
                t.FadeOutTime = 8f;
            }
            t.Enabled = true;
            t.TipText = tip;
            t.UpdateText(tip);
        }
    }
}
