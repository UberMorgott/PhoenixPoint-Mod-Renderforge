using UnityEngine;
using UnityEngine.Rendering;

namespace Renderforge
{
    /// <summary>Everything the pickers, the tooltips and the overlay can be greyed for.</summary>
    internal enum Feature { Dlss, Fsr, Xess, FrameGen }

    /// <summary>The single "can this run right now, and if not why" oracle. Reason(f) == null means available.
    /// DLSS is live on D3D11 and D3D12, FSR and XeSS on D3D12; FG arrives in Phase 5 and adds its
    /// "DLL missing" / "SDK init failed" reasons here and nowhere else.</summary>
    internal static class Availability
    {
        private const int VendorNvidia = 0x10DE;   // PCI vendor ids, SystemInfo.graphicsDeviceVendorID
        private const int VendorIntel = 0x8086;

        internal static readonly GraphicsDeviceType Api = SystemInfo.graphicsDeviceType;
        internal static readonly bool IsD3D11 = Api == GraphicsDeviceType.Direct3D11;
        internal static readonly bool IsD3D12 = Api == GraphicsDeviceType.Direct3D12;
        internal static readonly bool IsNvidia = SystemInfo.graphicsDeviceVendorID == VendorNvidia;
        internal static readonly bool IsIntel = SystemInfo.graphicsDeviceVendorID == VendorIntel;

        /// <summary>Short name for the overlay: "D3D11" / "D3D12" / whatever Unity reports otherwise.</summary>
        internal static readonly string ApiName = IsD3D11 ? "D3D11" : IsD3D12 ? "D3D12" : Api.ToString();

        private static string cachedExhaustedLang, cachedExhaustedReason, cachedExhaustedText;

        /// <summary>D3D12 but Unity never called UnityPluginLoad (bit0 of Dlss_UnityIface): the shim was loaded from the mod
        /// folder, not from Plugins\x86_64 — Native.EnsureStaged has copied it there and a restart picks it up.</summary>
        internal static bool NeedsRestart { get { return IsD3D12 && Native.Handle != System.IntPtr.Zero && Native.UnityIface() == 0; } }

        private static string RestartReason
        {
            get { return DlssConfig.Loc("Native plugin staged — restart the game", "Плагин установлен — перезапустите игру"); }
        }

        internal static string Reason(Feature feature)
        {
            switch (feature)
            {
                case Feature.Dlss:
                    if (!IsD3D11 && !IsD3D12)
                        return DlssConfig.Loc("Requires DirectX 11 or DirectX 12", "Требуется DirectX 11 или DirectX 12");
                    if (!IsNvidia)
                        return DlssConfig.Loc("Requires an NVIDIA RTX GPU", "Требуется видеокарта NVIDIA RTX");
                    if (NeedsRestart) return RestartReason;
                    if (!Upscalers.NgxDllPresent)
                        return DlssConfig.Loc("DLL missing: nvngx_dlss.dll — install the NVIDIA pack",
                                              "Нет файла: nvngx_dlss.dll — установите пакет NVIDIA");
                    if (Upscalers.Failed != UpscalerKind.DLSS) return null;
                    return Upscalers.FailedCode == Native.DLSS_ERR_NOT_AVAILABLE   // NVIDIA without tensor cores (GTX)
                        ? DlssConfig.Loc("Requires an NVIDIA RTX GPU", "Требуется NVIDIA RTX")
                        : DlssConfig.Loc("DLSS init failed — see the log", "Не удалось инициализировать DLSS — смотрите лог");
                case Feature.Fsr:
                    if (!IsD3D12)
                        return DlssConfig.Loc("Requires DirectX 12 — switch Renderer", "Требуется DirectX 12 — переключите рендерер");
                    if (NeedsRestart) return RestartReason;
                    if (!Upscalers.FsrDllsPresent)
                        return DlssConfig.Loc("DLL missing: amd_fidelityfx_upscaler_dx12.dll — install the AMD pack",
                                              "Нет файла: amd_fidelityfx_upscaler_dx12.dll — установите пакет AMD");
                    if (Upscalers.Failed == UpscalerKind.FSR)
                        return DlssConfig.Loc("FSR init failed — see the log", "Не удалось инициализировать FSR — смотрите лог");
                    return null;
                case Feature.Xess:
                    if (!IsD3D12)
                        return DlssConfig.Loc("Requires DirectX 12 — switch Renderer", "Требуется DirectX 12 — переключите рендерер");
                    if (NeedsRestart) return RestartReason;
                    if (!Upscalers.XessDllPresent)
                        return DlssConfig.Loc("DLL missing: libxess.dll — install the Intel pack",
                                              "Нет файла: libxess.dll — установите пакет Intel");
                    if (Upscalers.Failed == UpscalerKind.XeSS)
                        return Upscalers.FailedCode == Native.DLSS_ERR_NOT_AVAILABLE
                            ? DlssConfig.Loc("Not supported by this GPU (needs Shader Model 6.4 + DP4a)", "Не поддерживается этой видеокартой (нужны Shader Model 6.4 и DP4a)")
                            : Upscalers.FailedCode == Native.DLSS_ERR_NEEDS_DRIVER
                            ? DlssConfig.Loc("Graphics driver too old for XeSS", "Драйвер видеокарты слишком старый для XeSS")
                            : DlssConfig.Loc("XeSS init failed — see the log", "Не удалось инициализировать XeSS — смотрите лог");
                    return null;
                case Feature.FrameGen:
                    if (!IsD3D12)
                        return DlssConfig.Loc("Requires DirectX 12 — switch Renderer", "Требуется DirectX 12 — переключите рендерер");
                    if (NeedsRestart) return RestartReason;
                    // Post-only or Upscaler Off forces the EFFECTIVE mode Off whatever Cfg.Mode says (DlssDriver.Apply): no upscaler, no FG.
                    if (RenderforgeMod.Instance == null || RenderforgeMod.Instance.Cfg.Upscaler == UpscalerKind.Off
                        || RenderforgeMod.Instance.Cfg.Mode == RenderforgeMode.Off || RenderforgeMod.PostOnly)
                        return DlssConfig.Loc("Turn an upscaler on first", "Сначала включите апскейлер");
                    if (!Upscalers.FsrFgDllPresent && !Upscalers.XessFgDllsPresent && !Upscalers.SlDllsPresent)
                        return DlssConfig.Loc("DLL missing: no frame-generation runtime (AMD / Intel / NVIDIA pack)",
                                              "Нет файла: ни одного рантайма генерации кадров (пакет AMD / Intel / NVIDIA)");
                    // Every provider Auto could try failed this session: the shim's own reason (vendor DLLs, SDK init) is the tooltip.
                    if (FrameGen.Exhausted)
                    {
                        string lang = DlssConfig.Language;
                        string last = FrameGen.LastReason;
                        if (cachedExhaustedText == null
                            || !string.Equals(cachedExhaustedLang, lang, System.StringComparison.Ordinal)
                            || !string.Equals(cachedExhaustedReason, last, System.StringComparison.Ordinal))
                        {
                            cachedExhaustedLang = lang;
                            cachedExhaustedReason = last;
                            cachedExhaustedText = DlssConfig.Loc("Frame generation failed: ", "Генерация кадров не запустилась: ") + last;
                        }
                        return cachedExhaustedText;
                    }
                    return null;
                default:
                    return null;
            }
        }
    }
}
