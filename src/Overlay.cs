using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Renderforge
{
    /// <summary>Benchmark overlay: one ScreenSpaceOverlay canvas (sortingOrder 30000, no raycaster, nothing is a raycast
    /// target) with a translucent box and four lines refreshed 4x/s. Font = the first HUD Text's font, else Arial.</summary>
    public class Overlay : MonoBehaviour
    {
        private const float Margin = 6f, Pad = 6f, Refresh = 0.25f, Window = 0.5f;
        private static Overlay inst;
        private static string nvngxVersion;
        private static string NvngxVersion
        {
            get
            {
                if (nvngxVersion == null) nvngxVersion = NativeFileVersion(Path.Combine(RenderforgeMod.ModDir, "nvngx_dlss.dll"));
                return nvngxVersion;
            }
        }

        /// <summary>Presented (frame-generated) fps. 0 = frame generation off, which is every Phase-1 build;
        /// Phase 5's FG provider writes it and the FPS line turns into "real / presented".</summary>
        public static int FgFps;

        private RectTransform box;
        private Text text;
        private bool usedFallbackFont;
        private OverlayCorner corner;
        private float scale = 1f;
        private int placedH;
        private float sinceRefresh;
        private readonly Queue<float> dts = new Queue<float>(256);
        private float dtSum;
        private readonly System.Text.StringBuilder sb = new System.Text.StringBuilder(256);

        public static void Apply(DlssConfig cfg)
        {
            if (!cfg.ShowOverlay) { if (inst != null) inst.gameObject.SetActive(false); return; }
            if (inst == null) Create();
            else if (inst.usedFallbackFont) inst.TryUpgradeFont();
            inst.corner = cfg.OverlayPosition;
            inst.scale = Mathf.Clamp(cfg.OverlayScale, 0.5f, 3f);
            inst.placedH = 0;                // re-place on next Update
            inst.gameObject.SetActive(true);
        }

        internal static void RefreshFont()
        {
            if (inst != null && inst.usedFallbackFont) inst.TryUpgradeFont();
        }

        public static void Destroy()
        {
            if (inst != null) UnityEngine.Object.Destroy(inst.gameObject);
            inst = null;
        }

        private static void Create()
        {
            var go = new GameObject("DlssOverlay") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            inst = go.AddComponent<Overlay>();

            var boxGo = new GameObject("Box", typeof(RectTransform), typeof(Image));
            boxGo.transform.SetParent(go.transform, false);
            var img = boxGo.GetComponent<Image>();
            img.color = new Color(0f, 0f, 0f, 0.55f);
            img.raycastTarget = false;
            inst.box = boxGo.GetComponent<RectTransform>();

            var textGo = new GameObject("Text", typeof(RectTransform), typeof(Text));
            textGo.transform.SetParent(boxGo.transform, false);
            var rt = textGo.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(Pad, Pad); rt.offsetMax = new Vector2(-Pad, -Pad);
            inst.text = textGo.GetComponent<Text>();
            inst.text.raycastTarget = false;
            inst.text.color = Color.white;
            inst.text.alignment = TextAnchor.UpperLeft;
            inst.text.horizontalOverflow = HorizontalWrapMode.Overflow;
            inst.text.verticalOverflow = VerticalWrapMode.Overflow;
            var font = FindHudFont(inst.text);
            if (font != null) inst.text.font = font;
            else
            {
                inst.text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                inst.usedFallbackFont = true;
                SceneManager.sceneLoaded += inst.OnSceneLoaded;
            }
        }

        private void OnDestroy()
        {
            if (usedFallbackFont) SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => TryUpgradeFont();

        private void TryUpgradeFont()
        {
            if (!usedFallbackFont || text == null) return;
            var font = FindHudFont(text);
            if (font == null) return;
            text.font = font;
            usedFallbackFont = false;
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        // Mono's FileVersionInfo returns an empty FileVersion for a native DLL (seen live), so read VERSIONINFO via version.dll.
        [DllImport("version.dll", CharSet = CharSet.Unicode)] static extern int GetFileVersionInfoSizeW(string file, out int handle);
        [DllImport("version.dll", CharSet = CharSet.Unicode)] static extern bool GetFileVersionInfoW(string file, int handle, int len, byte[] data);
        [DllImport("version.dll", CharSet = CharSet.Unicode)] static extern bool VerQueryValueW(System.IntPtr data, string sub, out System.IntPtr value, out uint len);

        private static string NativeFileVersion(string path)
        {
            GCHandle pin = default(GCHandle);
            try
            {
                int size = GetFileVersionInfoSizeW(path, out _);
                if (size <= 0) return "?";
                var data = new byte[size];
                if (!GetFileVersionInfoW(path, 0, size, data)) return "?";
                pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                if (!VerQueryValueW(pin.AddrOfPinnedObject(), "\\", out var p, out uint len) || p == System.IntPtr.Zero || len < 16) return "?";
                // VS_FIXEDFILEINFO: dwFileVersionMS at +8, dwFileVersionLS at +12.
                uint ms = (uint)Marshal.ReadInt32(p, 8), ls = (uint)Marshal.ReadInt32(p, 12);
                return (ms >> 16) + "." + (ms & 0xFFFF) + "." + (ls >> 16) + "." + (ls & 0xFFFF);
            }
            catch { return "?"; }
            finally { if (pin.IsAllocated) pin.Free(); }
        }

        private static Font FindHudFont(Text ignore)
        {
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Text>())
                if (t != ignore && t.font != null) return t.font;
            return null;
        }

        private void Place()
        {
            placedH = Screen.height;
            text.fontSize = Mathf.RoundToInt(14f * scale * Screen.height / 1080f);
            Vector2 a;
            switch (corner)
            {
                case OverlayCorner.TopLeft: a = new Vector2(0f, 1f); break;
                case OverlayCorner.TopRight: a = new Vector2(1f, 1f); break;
                case OverlayCorner.BottomCenter: a = new Vector2(0.5f, 0f); break;
                default: a = new Vector2(0.5f, 1f); break;
            }
            box.anchorMin = box.anchorMax = box.pivot = a;
            box.anchoredPosition = new Vector2(a.x == 0f ? Margin : a.x == 1f ? -Margin : 0f, a.y == 1f ? -Margin : Margin);
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            dts.Enqueue(dt); dtSum += dt;
            while (dtSum - dts.Peek() >= Window && dts.Count > 1) dtSum -= dts.Dequeue();
            sinceRefresh += dt;
            if (placedH != Screen.height) Place();
            if (sinceRefresh < Refresh && text.text.Length > 0) return;
            sinceRefresh = 0f;

            var d = DlssDriver.Instance;
            bool live = d != null && d.IsLive && !d.Passthrough;
            FgFps = FrameGen.Live ? Native.Fg_PresentedFps() : 0;
            float avg = dtSum / dts.Count;
            int baseFps = avg > 1e-5f ? Mathf.RoundToInt(1f / avg) : 0;
            string dlssReason = live || Availability.NeedsRestart || Upscalers.Wanted == UpscalerKind.Off
                ? null : Availability.Reason(Upscalers.ActiveFeature);
            string fgReason = FrameGen.Live ? null : Availability.Reason(Feature.FrameGen);

            sb.Length = 0;
            sb.Append("Renderer: ").Append(Availability.ApiName);
            sb.Append("\nUpscaler: ");
            if (live) sb.Append(Upscalers.RunningName(NvngxVersion));
            else if (Availability.NeedsRestart) sb.Append("off (restart required)");
            else
            {
                sb.Append("off");
                if (dlssReason != null) sb.Append(" (").Append(dlssReason).Append(')');
            }
            sb.Append("\nMode: ");
            if (live)
            {
                sb.Append(EffectiveModeName(d.LiveMode, Upscalers.Running));
                if (d.LiveMode == RenderforgeMode.Auto) sb.Append('/').Append(QualityName(d.Quality));
                sb.Append(" (");
                if (d.RenderW != d.OutW || d.RenderH != d.OutH) sb.Append(d.RenderW).Append('x').Append(d.RenderH).Append(" -> ");
                sb.Append(d.OutW).Append('x').Append(d.OutH).Append(')');
            }
            else sb.Append("Off");
            sb.Append("\nAA: ");
            if (live) sb.Append(Upscalers.Running == UpscalerKind.FSR ? "FSR" : Upscalers.Running == UpscalerKind.XeSS ? "XeSS" : "DLSS");
            else sb.Append(AaName(d != null ? d.Layer : null));
            sb.Append("\nFG: ");
            if (FrameGen.Live)
            {
                sb.Append(FrameGen.ProviderName(FrameGen.Provider)).Append(' ');
                bool providerGenerating = (Native.Fg_PacerState() & Native.FG_PACER_GENERATING) != 0;
                int mult = Native.Fg_Caps() != 0 ? FrameGen.OutputMultiplier : 0;
                sb.Append(FgStateLabel(FrameGen.Flowing, providerGenerating, mult, baseFps, FgFps));
            }
            else
            {
                sb.Append("off");
                if (fgReason != null) sb.Append(" (").Append(fgReason).Append(')');
            }
            sb.Append("\nFPS: ").Append(baseFps);
            if (FgFps > 0) sb.Append(" / ").Append(FgFps);
            sb.Append(" (");
            AppendFixed(sb, avg * 1000f, 1);
            sb.Append(" ms)");
            if (live && Availability.IsD3D12 && RenderforgeMod.Available)
            {
                sb.Append("\nGPU: ");
                AppendGpuLine(sb);
            }
            text.text = sb.ToString();
            box.sizeDelta = new Vector2(text.preferredWidth + 2f * Pad, text.preferredHeight + 2f * Pad);
        }

        /// <summary>D3D12 evaluate-list timings (Dlss_Timings, ~60-frame averages): "in 0.12 eval 0.85 out 0.10 ms, wait 0.03 ms".</summary>
        private static void AppendGpuLine(System.Text.StringBuilder dst)
        {
            float ci, ev, co, rw; Native.Dlss_Timings(out ci, out ev, out co, out rw);
            dst.Append("in "); AppendFixed(dst, ci, 2);
            dst.Append(" eval "); AppendFixed(dst, ev, 2);
            dst.Append(" out "); AppendFixed(dst, co, 2);
            dst.Append(" ms, wait "); AppendFixed(dst, rw, 2);
            dst.Append(" ms");
        }

        private static void AppendFixed(System.Text.StringBuilder dst, float v, int decimals)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) { dst.Append('0'); return; }
            int scale = decimals == 1 ? 10 : 100;
            int scaled = Mathf.RoundToInt(v * scale);
            if (scaled < 0) { dst.Append('-'); scaled = -scaled; }
            dst.Append(scaled / scale).Append('.');
            int frac = scaled % scale;
            if (decimals == 2 && frac < 10) dst.Append('0');
            dst.Append(frac);
        }

        internal static string EffectiveModeName(RenderforgeMode m, UpscalerKind running)
        {
            switch (m)
            {
                case RenderforgeMode.Off: return "Off";
                case RenderforgeMode.Auto: return "Auto";
                case RenderforgeMode.DLAA: return running == UpscalerKind.DLSS ? "DLAA" : "NativeAA";
                case RenderforgeMode.Quality: return "Quality";
                case RenderforgeMode.Balanced: return "Balanced";
                case RenderforgeMode.Performance: return "Performance";
                case RenderforgeMode.UltraPerformance: return "UltraPerformance";
                case RenderforgeMode.UltraQuality: return running == UpscalerKind.XeSS ? "UltraQuality" : "Quality";
                case RenderforgeMode.UltraQualityPlus: return running == UpscalerKind.XeSS ? "UltraQualityPlus" : "Quality";
                default: return "Off";
            }
        }

        internal static string FgStateLabel(bool flowing, bool providerGenerating, int builtMultiplier, int baseFps, int presentedFps)
        {
            if (!flowing || !providerGenerating) return "paused";
            if (baseFps > 0 && presentedFps >= Mathf.RoundToInt(baseFps * 1.25f) && presentedFps > baseFps + 2)
                return builtMultiplier == 2 ? "2x" : builtMultiplier == 3 ? "3x" : builtMultiplier == 4 ? "4x" : "?";
            return "armed";
        }

        private static string AaName(PostProcessLayer l)
        {
            if (l == null) return "none";
            switch (l.antialiasingMode)
            {
                case PostProcessLayer.Antialiasing.None: return "none";
                case PostProcessLayer.Antialiasing.SubpixelMorphologicalAntialiasing: return "SMAA";
                case PostProcessLayer.Antialiasing.FastApproximateAntialiasing: return "FXAA";
                case PostProcessLayer.Antialiasing.TemporalAntialiasing: return "TAA";
                default: return "none";
            }
        }

        private static string QualityName(int q)
        {
            switch (q)
            {
                case Native.DLSS_Q_QUALITY: return "Quality";
                case Native.DLSS_Q_BALANCED: return "Balanced";
                case Native.DLSS_Q_PERFORMANCE: return "Performance";
                case Native.DLSS_Q_ULTRA_PERFORMANCE: return "UltraPerformance";
                case Native.DLSS_Q_ULTRA_QUALITY: return Upscalers.Running == UpscalerKind.XeSS ? "UltraQuality" : "Quality";
                case Native.DLSS_Q_ULTRA_QUALITY_PLUS: return Upscalers.Running == UpscalerKind.XeSS ? "UltraQualityPlus" : "Quality";
                default: return Upscalers.Running == UpscalerKind.DLSS ? "DLAA" : "NativeAA";
            }
        }
    }
}
