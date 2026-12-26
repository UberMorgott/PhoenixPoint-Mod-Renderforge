using System.IO;

namespace Renderforge
{
    /// <summary>Everything that depends on WHICH upscaler is active: the Auto order, the provider id handed to the
    /// shim, the quality labels and the display name. One place, so the pickers, the overlay and the driver agree.
    /// Switching provider is live: DlssDriver.SwitchProvider releases the generation, RenderforgeMod.ReinitNative
    /// does Dlss_Shutdown + SetProvider + Init, and the next generation is created on the new backend.</summary>
    internal static class Upscalers
    {
        /// <summary>The upscaler the shim is actually initialised with right now; Off before init / after a total failure.</summary>
        internal static UpscalerKind Running = UpscalerKind.Off;
        /// <summary>The last concrete provider whose Dlss_Init failed (+ its code), Off once one succeeds again: the picker's
        /// "init failed" reason after a live switch fell back to the previous provider.</summary>
        internal static UpscalerKind Failed = UpscalerKind.Off;
        internal static int FailedCode;
        /// <summary>In a post-only session, the provider whose D3D device is carrying the post pass; Running is Off
        /// then and Failed holds the picker's reason, which the NEXT failed switch overwrites - so the rollback in
        /// RenderforgeMod.ReinitNative reads THIS field, never Failed. Off whenever PostOnly is false.</summary>
        internal static UpscalerKind PostCarrier = UpscalerKind.Off;

        internal static UpscalerKind Wanted
        {
            get
            {
                var cfg = RenderforgeMod.Instance != null ? RenderforgeMod.Instance.Cfg : null;
                return cfg == null ? UpscalerKind.Auto : cfg.Upscaler;
            }
        }

        /// <summary>Auto order (spec, D3D12): NVIDIA -> DLSS, Intel -> XeSS, else FSR, else XeSS (cross-vendor DP4a
        /// fallback), else off. D3D11: DLSS or off. Decided from HARDWARE facts only (vendor, API, DLLs on disk)
        /// because it runs BEFORE Dlss_Init, when Availability.Reason still says "init failed"; once the shim is up,
        /// Running is the answer. A concrete choice is returned as-is even when unavailable — the picker greys it —
        /// EXCEPT a D3D12-only vendor pinned under D3D11, which resolves like Auto (the picker still greys the pin).</summary>
        internal static UpscalerKind Resolve(UpscalerKind want)
        {
            // FSR/XeSS cannot init on D3D11: Dlss_Init returns DLSS_ERR_PROVIDER_UNSUPPORTED, Available stays false and
            // DlssDriver never starts a pipeline — LUT, scene style and colour vision die with it, not just the upscaler.
            if (Availability.IsD3D11 && (want == UpscalerKind.FSR || want == UpscalerKind.XeSS)) want = UpscalerKind.Auto;
            if (want != UpscalerKind.Auto) return want;
            if (Running != UpscalerKind.Off) return Running;
            if (Availability.IsD3D11) return Availability.IsNvidia ? UpscalerKind.DLSS : UpscalerKind.Off;
            if (!Availability.IsD3D12) return UpscalerKind.Off;
            if (Availability.IsNvidia && NgxDllPresent) return UpscalerKind.DLSS;
            if (Availability.IsIntel && XessDllPresent) return UpscalerKind.XeSS;
            return FsrDllsPresent ? UpscalerKind.FSR : XessDllPresent ? UpscalerKind.XeSS : UpscalerKind.Off;
        }

        /// <summary>What Auto tries next when the provider it resolved to fails Dlss_Init (D3D12 only): the fixed
        /// chain FSR, then XeSS, minus every provider already tried this session (so Intel's XeSS -> FSR -> XeSS
        /// cannot loop) and anything whose DLLs are absent.</summary>
        internal static UpscalerKind NextFallback(UpscalerKind failed)
        {
            tried |= 1 << (int)failed;
            if (!Availability.IsD3D12) return UpscalerKind.Off;
            if ((tried & (1 << (int)UpscalerKind.FSR)) == 0 && FsrDllsPresent) return UpscalerKind.FSR;
            if ((tried & (1 << (int)UpscalerKind.XeSS)) == 0 && XessDllPresent) return UpscalerKind.XeSS;
            return UpscalerKind.Off;
        }

        internal static void ResetTried() { tried = 0; }

        /// <summary>Clear all session state on mod disable so a later re-enable starts clean.</summary>
        internal static void Reset()
        {
            Running = UpscalerKind.Off;
            Failed = UpscalerKind.Off;
            FailedCode = 0;
            PostCarrier = UpscalerKind.Off;
            tried = 0;
            InvalidateRunningName();
            cachedQualityLabels = null;
            cachedQualityLang = null;
            cachedQualityKind = (UpscalerKind)(-1);
            fsrDlls = xessDll = ngxDll = fsrFgDll = xessFgDlls = slDlls = 0;
        }

        private static int tried;      // bitmask of UpscalerKind values that already failed Dlss_Init

        internal static int ProviderOf(UpscalerKind k)
        {
            switch (k)
            {
                case UpscalerKind.DLSS: return Native.PROVIDER_DLSS;
                case UpscalerKind.FSR: return Native.PROVIDER_FSR;
                case UpscalerKind.XeSS: return Native.PROVIDER_XESS;
                default: return -1;
            }
        }

        internal static Feature FeatureOf(UpscalerKind k)
        {
            return k == UpscalerKind.FSR ? Feature.Fsr : k == UpscalerKind.XeSS ? Feature.Xess : Feature.Dlss;
        }

        /// <summary>The feature the quality row and the overlay should ask Availability about.</summary>
        internal static Feature ActiveFeature { get { return FeatureOf(Resolve(Wanted)); } }

        private static string cachedQualityLang;
        private static UpscalerKind cachedQualityKind = (UpscalerKind)(-1);
        private static string[] cachedQualityLabels;

        /// <summary>Quality-row labels. Index order is RenderforgeMode: Off, Auto, then the ratios. FSR and XeSS call
        /// the 1.0x ratio "Native AA"; NVIDIA calls it "DLAA" (super-resolution-ml.md:59). XeSS alone appends its
        /// Ultra Quality (1.5x) and Ultra Quality Plus (1.3x) presets (XESS_QUALITY_SETTING_ULTRA_QUALITY[_PLUS]).</summary>
        internal static string[] QualityLabels
        {
            get
            {
                UpscalerKind k = Resolve(Wanted);
                string lang = DlssConfig.Language;
                if (cachedQualityLabels != null && cachedQualityKind == k && string.Equals(cachedQualityLang, lang, System.StringComparison.Ordinal))
                    return cachedQualityLabels;
                cachedQualityLang = lang;
                cachedQualityKind = k;
                string native = k == UpscalerKind.DLSS ? "DLAA" : DlssConfig.Loc("Native AA", null);
                if (k == UpscalerKind.XeSS)
                {
                    cachedQualityLabels = new[]
                    {
                        DlssConfig.Loc("Off", "Выкл"), DlssConfig.Loc("Auto", "Авто"), native,
                        DlssConfig.Loc("Quality", null), DlssConfig.Loc("Balanced", null),
                        DlssConfig.Loc("Performance", null), DlssConfig.Loc("Ultra Performance", null),
                        DlssConfig.Loc("Ultra Quality", null), DlssConfig.Loc("Ultra Quality Plus", null)
                    };
                }
                else
                {
                    cachedQualityLabels = new[]
                    {
                        DlssConfig.Loc("Off", "Выкл"), DlssConfig.Loc("Auto", "Авто"), native,
                        DlssConfig.Loc("Quality", null), DlssConfig.Loc("Balanced", null),
                        DlssConfig.Loc("Performance", null), DlssConfig.Loc("Ultra Performance", null)
                    };
                }
                return cachedQualityLabels;
            }
        }

        private static UpscalerKind cachedNameKind = (UpscalerKind)(-1);
        private static string cachedNameNgx;
        private static string cachedRunningName;

        internal static void InvalidateRunningName() { cachedNameKind = (UpscalerKind)(-1); cachedRunningName = null; }

        /// <summary>Overlay/log name of the RUNNING provider, with its real version: "FSR 4.1.1", "FSR 3.1.5",
        /// "DLSS SR (nvngx 310.7.129.0)". Cached per active provider so Overlay ticks allocate nothing.</summary>
        internal static string RunningName(string nvngxVersion)
        {
            if (cachedNameKind == Running && cachedRunningName != null
                && (Running != UpscalerKind.DLSS || cachedNameNgx == nvngxVersion))
                return cachedRunningName;
            cachedNameKind = Running;
            cachedNameNgx = nvngxVersion;
            switch (Running)
            {
                case UpscalerKind.FSR:
                    {
                        string v = Native.ProviderVersion();
                        cachedRunningName = v.Length > 0 ? "FSR " + v : "FSR";
                        break;
                    }
                case UpscalerKind.XeSS:
                    {
                        string v = Native.ProviderVersion();      // "2.0.2 DP4a" / "2.0.2 XMX" = version + execution path
                        cachedRunningName = v.Length > 0 ? "XeSS " + v : "XeSS";
                        break;
                    }
                case UpscalerKind.DLSS:
                    cachedRunningName = "DLSS SR (nvngx " + nvngxVersion + ")";
                    break;
                default:
                    cachedRunningName = "off";
                    break;
            }
            return cachedRunningName;
        }

        /// <summary>Both AMD DLLs present next to the mod? Cheap, cached — it is asked on every options repaint.</summary>
        internal static bool FsrDllsPresent
        {
            get
            {
                if (fsrDlls == 0)
                {
                    string dir = RenderforgeMod.ModDir ?? ".";
                    bool ok = File.Exists(Path.Combine(dir, "amd_fidelityfx_loader_dx12.dll"))
                           && File.Exists(Path.Combine(dir, "amd_fidelityfx_upscaler_dx12.dll"));
                    fsrDlls = ok ? 1 : -1;
                }
                return fsrDlls == 1;
            }
        }

        /// <summary>libxess.dll next to the mod? Cached like FsrDllsPresent.</summary>
        internal static bool XessDllPresent
        {
            get
            {
                if (xessDll == 0)
                    xessDll = File.Exists(Path.Combine(RenderforgeMod.ModDir ?? ".", "libxess.dll")) ? 1 : -1;
                return xessDll == 1;
            }
        }

        /// <summary>nvngx_dlss.dll next to the mod? Absent = the NVIDIA pack was never extracted.</summary>
        internal static bool NgxDllPresent
        {
            get
            {
                if (ngxDll == 0)
                    ngxDll = File.Exists(Path.Combine(RenderforgeMod.ModDir ?? ".", "nvngx_dlss.dll")) ? 1 : -1;
                return ngxDll == 1;
            }
        }

        /// <summary>amd_fidelityfx_framegeneration_dx12.dll (FSR-FG) next to the mod?</summary>
        internal static bool FsrFgDllPresent
        {
            get
            {
                if (fsrFgDll == 0)
                    fsrFgDll = FsrDllsPresent && File.Exists(Path.Combine(RenderforgeMod.ModDir ?? ".", "amd_fidelityfx_framegeneration_dx12.dll")) ? 1 : -1;
                return fsrFgDll == 1;
            }
        }

        /// <summary>libxess_fg.dll + libxell.dll (XeSS-FG) next to the mod?</summary>
        internal static bool XessFgDllsPresent
        {
            get
            {
                if (xessFgDlls == 0)
                {
                    string dir = RenderforgeMod.ModDir ?? ".";
                    xessFgDlls = File.Exists(Path.Combine(dir, "libxess_fg.dll")) && File.Exists(Path.Combine(dir, "libxell.dll")) ? 1 : -1;
                }
                return xessFgDlls == 1;
            }
        }

        private static readonly string[] SlDllNames =
        {
            "sl.interposer.dll", "sl.common.dll", "sl.dlss_g.dll", "sl.reflex.dll", "sl.pcl.dll", "nvngx_dlssg.dll"
        };

        /// <summary>The Streamline set FgStreamline.cpp loads (DLSS-G): interposer, common, dlss_g, reflex, pcl + nvngx_dlssg.dll.</summary>
        internal static bool SlDllsPresent
        {
            get
            {
                if (slDlls == 0)
                {
                    string dir = RenderforgeMod.ModDir ?? ".";
                    bool ok = true;
                    for (int i = 0; i < SlDllNames.Length; i++)
                        ok &= File.Exists(Path.Combine(dir, SlDllNames[i]));
                    slDlls = ok ? 1 : -1;
                }
                return slDlls == 1;
            }
        }

        private static int fsrDlls, xessDll, ngxDll, fsrFgDll, xessFgDlls, slDlls;
    }
}
