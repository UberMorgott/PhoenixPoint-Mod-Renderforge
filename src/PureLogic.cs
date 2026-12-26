using System;
using System.Text;

namespace Renderforge
{
    // Unity-free pure logic compiled by both Renderforge.csproj (net472) and Renderforge.Tests.csproj (net8.0)
    // so unit tests exercise the real production methods directly.
    public partial class DlssDriver
    {
        internal static int JitterPhaseCount(int outWidth, int renderWidth, UpscalerKind provider)
        {
            if (renderWidth <= 0 || outWidth <= 0) return 8;
            float ratio = (float)outWidth / renderWidth;
            float phases = 8f * ratio * ratio;
            // XeSS requires at least ceil(8 * (outW / renderW)^2) jitter phases (e.g. 1920 -> 1130 = 23.096 -> 24).
            return Math.Max(8, provider == UpscalerKind.XeSS ? (int)Math.Ceiling(phases) : (int)Math.Round(phases));
        }
    }

    internal static partial class GeoMarkerOverlay
    {
        internal static int HorizonBatchSize(int count) => (count + 3) / 4;
    }

    public partial class Overlay
    {
        [ThreadStatic] private static char[] intDigits;

        internal static void AppendInt(StringBuilder dst, int v)
        {
            if (v == 0) { dst.Append('0'); return; }
            uint u;
            if (v < 0)
            {
                dst.Append('-');
                u = unchecked((uint)(-(long)v));
            }
            else
            {
                u = (uint)v;
            }
            if (u < 10u) { dst.Append((char)('0' + u)); return; }
            char[] buf = intDigits ?? (intDigits = new char[10]);
            int n = 0;
            while (u > 0u)
            {
                uint q = u / 10u;
                buf[n++] = (char)('0' + (u - q * 10u));
                u = q;
            }
            for (int i = n - 1; i >= 0; i--) dst.Append(buf[i]);
        }

        internal static void AppendFixed(StringBuilder dst, float v, int decimals)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) { dst.Append('0'); return; }
            int scale = decimals == 1 ? 10 : 100;
            int scaled = (int)Math.Round(v * scale);
            if (scaled < 0) { dst.Append('-'); scaled = -scaled; }
            int whole = scaled / scale;
            AppendInt(dst, whole);
            dst.Append('.');
            int frac = scaled % scale;
            if (decimals == 2) dst.Append((char)('0' + frac / 10)).Append((char)('0' + frac % 10));
            else dst.Append((char)('0' + frac));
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

        internal static void AppendFgState(StringBuilder dst, bool flowing, bool providerGenerating, int builtMultiplier, int baseFps, int presentedFps)
        {
            if (!flowing || !providerGenerating) { dst.Append("paused"); return; }
            if (baseFps <= 0 || presentedFps < (int)Math.Round(baseFps * 1.25f) || presentedFps <= baseFps + 2)
            {
                dst.Append("armed");
                return;
            }
            float ratio = (float)presentedFps / baseFps;
            bool known = builtMultiplier >= 2 && builtMultiplier <= 4;
            if (known && ratio >= builtMultiplier - 0.35f)
            {
                dst.Append(builtMultiplier == 2 ? "2x" : builtMultiplier == 3 ? "3x" : "4x");
                return;
            }
            if (known) dst.Append(builtMultiplier == 2 ? "2x (" : builtMultiplier == 3 ? "3x (" : "4x (");
            AppendFixed(dst, ratio, 1);
            dst.Append(known ? "x)" : "x");
        }

        internal static string FgStateLabel(bool flowing, bool providerGenerating, int builtMultiplier, int baseFps, int presentedFps)
        {
            var sb = new StringBuilder(16);
            AppendFgState(sb, flowing, providerGenerating, builtMultiplier, baseFps, presentedFps);
            return sb.ToString();
        }
    }
}
