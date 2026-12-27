using System;
using Base.Cameras;
using Base.Core;
using Base.Levels;
using HarmonyLib;
using PhoenixPoint.Common.Core;
using PhoenixPoint.Modding;
using PhoenixPoint.Tactical.Levels;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Renderforge
{
    public class RenderforgeMod : ModMain
    {
        // `new`: hides ModMain.Instance (the loader's ModInstance), which we reach via base.Instance.
        public static new RenderforgeMod Instance { get; private set; }
        public static bool Available { get; private set; }
        /// <summary>The shim came up WITHOUT an upscaler: Dlss_Init answered DLSS_OK_POST_ONLY. Available is true,
        /// the mode is forced Off and every generation is a passthrough one carrying the analytic post pass.</summary>
        public static bool PostOnly { get; private set; }
        public static int InitCode { get; private set; } = -1;
        /// <summary>ModEntry.Directory (ModEntry.cs:13). The loader uses Assembly.Load(byte[]) (ModSDKContext.cs:63),
        /// so Assembly.Location is empty and this is the only source of the mod folder.</summary>
        public static string ModDir { get; private set; }
        public DlssConfig Cfg => (DlssConfig)Config;

        // Kept alive for the life of the mod: NGX holds the D3D11/D3D12 device it was taken from.
        private static Texture2D probeTex;
        private bool patched;

        private static void NormalizeConfig(DlssConfig cfg)
        {
            if (cfg == null) return;
            cfg.Normalize();
            if (cfg.Upscaler == UpscalerKind.Off) cfg.Mode = RenderforgeMode.Off;
        }

        public override void OnModEnabled()
        {
            Instance = this;
            ModDir = base.Instance?.Entry?.Directory ?? ".";
            Available = false;
            PostOnly = false;
            NormalizeConfig(Cfg);
            Diagnostics.Reset();
            PerfFixes.Enabled = false;
            PerfFixes.Mask = Diagnostics.PerfMask;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            RendererSwitch.SelfTest();   // [Conditional("DEBUG")]: compiled out of Release
            DlssConfig.LoadStrings(s => Logger.LogInfo("Renderforge " + s));
            ApplyFrameRate();
            // Every API: harmless under D3D11, and the switch to D3D12 always goes through a restart, so the copy is there by then.
            Native.EnsureStaged(ModDir, s => Logger.LogInfo(s));
            // D3D11 and D3D12 both go through the native shim; it picks its backend from the resource we hand it.
            if (Availability.IsD3D11 || Availability.IsD3D12)
            {
                try
                {
                    if (!Native.Load(ModDir, s => Logger.LogWarning(s)))
                    {
                        InitCode = Native.DLSS_ERR_INIT_FAILED;
                        Logger.LogInfo("DLSS unavailable (code " + InitCode + "): RenderforgeNative.dll failed to load from " + ModDir);
                    }
                    else
                    {
                        Logger.LogInfo(BuildInfo());
                        if (probeTex == null) probeTex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                        Native.SetBiasMaskMode(0);   // after Load: the shim keeps its own copy; a re-enable must land on production values
                        if (DlssDriver.Instance != null && DlssDriver.Instance.HasPendingShutdown)
                        {
                            // Previous disable's async Dlss_Shutdown is still retiring on the render thread: route
                            // re-init through SwitchProvider so it waits for clean retirement instead of racing S.dev.
                            Available = true;
                            InitCode = Native.DLSS_OK;
                            DlssDriver.Create().Resume();
                            DlssDriver.Instance.SwitchProvider(Cfg.Upscaler);
                            Logger.LogInfo("re-enable during async shutdown: queued native re-init for " + Cfg.Upscaler);
                        }
                        else InitNative(Cfg.Upscaler);
                    }
                }
                catch (Exception ex)
                {
                    InitCode = Native.DLSS_ERR_INIT_FAILED;
                    Logger.LogError("Renderforge init THREW " + ex.Message);
                }
                if (!Available && Upscalers.Failed == UpscalerKind.Off)   // DLL never loaded / threw: the row still says why
                { Upscalers.Failed = Upscalers.Resolve(Cfg.Upscaler); Upscalers.FailedCode = InitCode; }
                Logger.LogInfo((Available ? (PostOnly ? "post pass only (no upscaler, code " + Native.PostOnlyReason() + ")" : "upscaler available")
                                          : "upscaler unavailable (code " + InitCode + "): " + Reason(InitCode))
                               + " provider=" + Upscalers.Running + " version=" + Native.ProviderVersion()
                               + " api=" + Native.Api() + " unityIface=" + Native.UnityIface() + " renderer=" + Availability.ApiName + " unity=" + Application.unityVersion);
            }
            else
            {
                InitCode = Native.DLSS_ERR_NOT_AVAILABLE;
                Logger.LogInfo("Renderforge: " + Availability.Api + " - native DLSS init skipped ("
                               + Availability.Reason(Feature.Dlss) + ")");
            }
            try
            {
                if (Available) DlssDriver.Create().Resume();   // a re-enable in a running level: lift a leftover suspension
                ((Harmony)HarmonyInstance).PatchAll(typeof(RenderforgeMod).Assembly);
                patched = true;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
                PerfFixes.Enabled = Cfg.PerformanceFixes;
                PerfFixes.Reset();
                if (Cfg.CrispFonts) Logger.LogInfo("crisp fonts was removed in 1.5.0; the setting is ignored");
                PixelPerfectUi.Apply(Cfg.PixelPerfectUi);
                if (RendererSwitch.Wants12(Cfg) && !Availability.IsD3D12) RendererSwitch.ArmStartupRestart();
                AttachAndApply();
                QualityKnobs.ApplyAll();   // re-enable without a settings change: Disable() cleared the snapshot, ApplyScalars re-takes it
            }
            catch (Exception ex)
            {
                if (!patched)
                {
                    SceneManager.sceneUnloaded -= OnSceneUnloaded;
                    PerfFixes.Enabled = false;
                    PerfFixes.Reset();
                    try { var h = (Harmony)HarmonyInstance; h?.UnpatchAll(h.Id); }
                    catch (Exception) { }
                }
                Logger.LogError("Renderforge enable THREW " + ex);
            }
        }

        /// <summary>Dlss_Shutdown before a re-Init. 0 = the shim retained its backend (a frame-generation chain or a
        /// vendor context is still pending retirement), so the Init that follows runs over a device that was not
        /// released: say so in the log instead of dropping the answer. Init/switch path only, never per frame.</summary>
        private static void ShutdownNative()
        {
            if (Native.Dlss_Shutdown() == 0)
                Instance?.Logger.LogWarning("native shutdown refused (backend retained, " + Upscalers.Running + "): the next init runs over the retained backend");
        }

        /// <summary>Stand the shim up on `want` (SetProvider + Dlss_Init on the probe texture). Auto under D3D12: a provider
        /// that fails Init (GTX without DLSS, old driver, no DP4a) falls through to the next one - FSR, then XeSS
        /// (Upscalers.NextFallback); Dlss_Shutdown clears the latch, so a second Init with another provider is allowed.
        /// Sets Available / InitCode / Upscalers.Running (+ Failed on a miss).</summary>
        private static bool InitNative(UpscalerKind want)
        {
            var m = Instance;
            Upscalers.ResetTried();
            // Explicit Upscaler = Off: stand NGX up only as the D3D device carrier for the analytic post pass
            // (sharpen/LUT/grade/style/colour vision); Running stays Off so DLSS never activates.
            if (want == UpscalerKind.Off)
            {
                Native.SetProvider(Native.PROVIDER_DLSS);
                InitCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                PostOnly = InitCode == Native.DLSS_OK_POST_ONLY;
                Available = InitCode == Native.DLSS_OK || PostOnly;
                Upscalers.Running = UpscalerKind.Off;
                Upscalers.PostCarrier = Available ? UpscalerKind.DLSS : UpscalerKind.Off;
                if (PostOnly) { Upscalers.Failed = UpscalerKind.DLSS; Upscalers.FailedCode = Native.PostOnlyReason(); }
                else if (Available) { Upscalers.Failed = UpscalerKind.Off; Upscalers.FailedCode = 0; }
                else { Upscalers.Failed = UpscalerKind.DLSS; Upscalers.FailedCode = InitCode; }
                Upscalers.InvalidateRunningName();
                return Available;
            }

            UpscalerKind first = Upscalers.Running = Upscalers.Resolve(want);
            UpscalerKind postCarrier = UpscalerKind.Off;      // first provider whose device survived its failure
            UpscalerKind failedPin = UpscalerKind.Off;
            int failedPinCode = 0;

            if (first == UpscalerKind.Off)
            {
                // Resolve(Auto) (or a D3D11 FSR/XeSS pin) found no hardware/DLL upscaler: probe NGX once as post carrier.
                Native.SetProvider(Native.PROVIDER_DLSS);
                InitCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                if (InitCode == Native.DLSS_OK) Upscalers.Running = UpscalerKind.DLSS;
                else if (InitCode == Native.DLSS_OK_POST_ONLY) postCarrier = UpscalerKind.DLSS;
            }
            else
            {
                Native.SetProvider(Upscalers.ProviderOf(first));
                InitCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                while (InitCode != Native.DLSS_OK && want == UpscalerKind.Auto)
                {
                    if (InitCode == Native.DLSS_OK_POST_ONLY && postCarrier == UpscalerKind.Off) postCarrier = Upscalers.Running;
                    UpscalerKind next = Upscalers.NextFallback(Upscalers.Running);
                    if (next == UpscalerKind.Off) break;
                    m.Logger.LogInfo(Upscalers.Running + " init failed (code " + InitCode + "): Auto falls back to " + next);
                    ShutdownNative();
                    Upscalers.Running = next;
                    Native.SetProvider(Upscalers.ProviderOf(next));
                    InitCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                }
                // Auto chain that started on FSR/XeSS, OR a pinned non-DLSS provider whose DLL/init failed:
                // probe NGX once as post-only carrier so sharpen/LUT/grade/style/colour vision and hotkeys stay alive,
                // while keeping the failed provider's code for the UI.
                if (InitCode != Native.DLSS_OK && InitCode != Native.DLSS_OK_POST_ONLY
                    && postCarrier == UpscalerKind.Off && first != UpscalerKind.DLSS)
                {
                    UpscalerKind lastFailed = Upscalers.Running; int lastCode = InitCode;
                    ShutdownNative();
                    Native.SetProvider(Native.PROVIDER_DLSS);
                    int carrierCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                    if (carrierCode == Native.DLSS_OK_POST_ONLY || (carrierCode == Native.DLSS_OK && want != UpscalerKind.Auto))
                    {
                        postCarrier = UpscalerKind.DLSS;
                        failedPin = lastFailed; failedPinCode = lastCode;
                        InitCode = Native.DLSS_OK_POST_ONLY;
                        m.Logger.LogInfo(lastFailed + " unavailable (code " + lastCode + "): NGX stands in as post-only carrier");
                    }
                    else if (carrierCode == Native.DLSS_OK)
                    {
                        Upscalers.Running = UpscalerKind.DLSS;
                        InitCode = Native.DLSS_OK;
                    }
                    else
                    {
                        m.Logger.LogInfo("no upscaler available: NGX probe failed too (code " + carrierCode + "); " + lastFailed + " keeps code " + lastCode);
                        Upscalers.Running = lastFailed; InitCode = lastCode;
                    }
                }
                // Every alternative upscaler is gone too: stand the post-only carrier back up so the LUT, the scene
                // styles, the colour-vision correction and NIS sharpen still have a live device to run on.
                if (InitCode != Native.DLSS_OK && InitCode != Native.DLSS_OK_POST_ONLY && postCarrier != UpscalerKind.Off)
                {
                    ShutdownNative();
                    Upscalers.Running = postCarrier;
                    Native.SetProvider(Upscalers.ProviderOf(postCarrier));
                    InitCode = Native.Init(probeTex.GetNativeTexturePtr(), ModDir, ModDir);
                    m.Logger.LogInfo("no upscaler available: post pass only, on " + postCarrier + " (code " + InitCode + ")");
                }
            }

            PostOnly = InitCode == Native.DLSS_OK_POST_ONLY;
            Available = InitCode == Native.DLSS_OK || PostOnly;
            UpscalerKind carrier = postCarrier != UpscalerKind.Off ? postCarrier
                                 : Upscalers.Running == UpscalerKind.Off ? UpscalerKind.DLSS : Upscalers.Running;
            Upscalers.PostCarrier = PostOnly ? carrier : UpscalerKind.Off;
            if (PostOnly)
            {
                Upscalers.Failed = failedPin != UpscalerKind.Off ? failedPin : carrier;
                Upscalers.FailedCode = failedPin != UpscalerKind.Off ? failedPinCode : Native.PostOnlyReason();
                Upscalers.Running = UpscalerKind.Off;
            }
            else if (Available) { Upscalers.Failed = UpscalerKind.Off; Upscalers.FailedCode = 0; }
            else { Upscalers.Failed = Upscalers.Running == UpscalerKind.Off ? UpscalerKind.DLSS : Upscalers.Running; Upscalers.FailedCode = InitCode; Upscalers.Running = UpscalerKind.Off; }
            Upscalers.InvalidateRunningName();
            return Available;
        }

        /// <summary>Live provider switch, called by DlssDriver once nothing is generating (or directly when there is no
        /// driver): tear the shim's backend down and stand it up again on `want`. A failed Init falls back to the
        /// provider that was running (Upscalers.Failed keeps the reason for the picker).</summary>
        internal static void ReinitNative(UpscalerKind want)
        {
            var m = Instance;
            if (m == null || probeTex == null) return;
            UpscalerKind prev = Upscalers.Running;
            // In post-only Running is Off and the live carrier sits in Upscalers.PostCarrier (6.2b). Read it from
            // THERE: Upscalers.Failed is about to be overwritten with the provider this switch is trying, so a
            // carrier derived from Failed would be correct for the first rollback and wrong for every one after it.
            UpscalerKind prevCarrier = Upscalers.PostCarrier;
            ShutdownNative();
            // Post-only is a good answer when nothing was running; it is a regression when it replaces a live
            // provider, so treat that exactly as a hard failure and roll back.
            if (InitNative(want) && !(PostOnly && prev != UpscalerKind.Off))
            {
                m.Logger.LogInfo("upscaler switched to " + Upscalers.Running + (PostOnly ? " (post pass only)" : " version=" + Native.ProviderVersion()));
                return;
            }
            m.Logger.LogWarning(Upscalers.Failed + " init failed (code " + (InitCode == Native.DLSS_OK_POST_ONLY ? Native.PostOnlyReason() + ", post pass only" : InitCode.ToString()) + "): back to "
                                + (prev != UpscalerKind.Off ? prev.ToString() : prevCarrier + " (post pass only)"));
            UpscalerKind failed = Upscalers.Failed; int code = Upscalers.FailedCode;
            ShutdownNative();
            UpscalerKind back = prev != UpscalerKind.Off ? prev : prevCarrier;
            // Restoring the carrier lands on POST_ONLY again, which is a SUCCESS for this call: InitNative sets
            // PostOnly/Available and re-latches Upscalers.PostCarrier itself, so the NEXT failed switch still finds
            // it; only Failed/FailedCode are put back by hand, to keep the reason of the provider the user asked for.
            if (back != UpscalerKind.Off && InitNative(back)) { Upscalers.Failed = failed; Upscalers.FailedCode = code; }
        }

        public override void OnModDisabled()
        {
            FlushConfig();   // a deferred slider write must not die with the ticker
            if (saver != null) UnityEngine.Object.Destroy(saver.gameObject);
            saver = null;
            try
            {
                FrameGen.Reset();
                // Keep one persistent owner pumping render-thread retirement after unpatch/disable.
                if (DlssDriver.Instance != null) DlssDriver.Instance.RequestShutdown();
                else if (Available) DlssDriver.Create().RequestShutdown();
                Overlay.Destroy();
                Pickers.Clear();
                GraphicsPanel.Reset();
                VideoPanel.Reset();
                D3D12Fix.ClearCache();
                QualityKnobs.Disable();   // vanilla aniso / LOD bias / shadow res / vignette back before the UsePreset patch goes
                PixelPerfectUi.Apply(false);
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                PerfFixes.Enabled = false;
                PerfFixes.Reset();
                var harmony = (Harmony)HarmonyInstance;
                if (harmony != null) harmony.UnpatchAll(harmony.Id);
                patched = false;
            }
            catch (Exception ex) { Logger.LogError("Renderforge disable THREW " + ex); }
            Application.targetFrameRate = 60;   // the game's own value (OptionsManager.cs:505)
            Available = false;
            PostOnly = false;
            Upscalers.Reset();
            InitCode = -1;
            Instance = null;
        }

        public override void OnLevelStart(Level level)
        {
            PerfFixes.OnSceneChange();
            GeoMarkerOverlay.ResetFailure();
            Overlay.RefreshFont();
            DlssDriver.Instance?.Resume();
            AttachAndApply();
            var d = DlssDriver.Instance;
            if (d != null && !d.IsLive && d.WillRun) d.MarkLevelSweep();
            else MipBias.Reapply();   // covers a level that starts already Live or without a driver generation
            D3D12Fix.Apply();
            QualityKnobs.ApplyAll();
        }

        /// <summary>Release before the level's camera goes away (also a passthrough generation kept alive by sharpen/LUT/grade);
        /// the next OnLevelStart lifts the suspension (Resume) and re-attaches.</summary>
        public override void OnLevelEnd(Level level) { FlushConfig(); PerfFixes.OnSceneChange(); DlssDriver.Instance?.Suspend(); }   // flush: a debounced write must not straddle the level switch

        private static void OnSceneUnloaded(Scene scene) => PerfFixes.OnSceneChange();

        public override void OnConfigChanged()
        {
            NormalizeConfig(Cfg);
            Logger.LogInfo("DLSS mode = " + Cfg.Mode + " view = " + Diagnostics.View + " upscaler = " + Cfg.Upscaler);
            bool wantPerf = patched && Cfg.PerformanceFixes;
            bool perfChanged = PerfFixes.Enabled != wantPerf;
            PerfFixes.Enabled = wantPerf;
            if (perfChanged) PerfFixes.Reset();
            PixelPerfectUi.Apply(Cfg.PixelPerfectUi);
            ApplyFrameRate();
            QualityKnobs.ApplyAll();
            ApplyUpscaler();
            AttachAndApply();
        }

        /// <summary>Config's Upscaler differs from the running provider and is usable right now -> switch live. Null =
        /// nothing to do or the switch is under way; otherwise the Availability reason the row is greyed with.</summary>
        private string ApplyUpscaler()
        {
            UpscalerKind kind = Upscalers.Resolve(Cfg.Upscaler);
            if (kind == UpscalerKind.Off || kind == Upscalers.Running)
            {
                DlssDriver.Instance?.CancelSwitch();
                return null;
            }
            string reason = Availability.Reason(Upscalers.FeatureOf(kind));
            if (reason != null)
            {
                DlssDriver.Instance?.CancelSwitch();
                return reason;
            }
            if (DlssDriver.Instance != null) DlssDriver.Instance.SwitchProvider(kind);
            else { ReinitNative(kind); if (Available) DlssDriver.Create(); }
            return null;
        }

        /// <summary>The UPSCALER row and PPCLI: {"member":"SetUpscaler","args":["FSR"]} - Off / Auto / DLSS / FSR / XeSS.
        /// Applies live (DlssDriver releases the generation, re-inits the shim, re-creates) and saves. Off means "no
        /// upscaling at all", so the quality mode follows it; leaving Off turns the mode back to Auto. An unavailable
        /// choice is saved (the next launch under the right renderer picks it up) but refused now, with the reason.</summary>
        public static string SetUpscaler(string name)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            UpscalerKind want;
            if (!Enum.TryParse(name, true, out want) || !Enum.IsDefined(typeof(UpscalerKind), want))
                return "bad upscaler '" + name + "' (Off / Auto / DLSS / FSR / XeSS)";
            m.Cfg.Upscaler = want;
            if (want == UpscalerKind.Off) m.Cfg.Mode = RenderforgeMode.Off;
            else if (m.Cfg.Mode == RenderforgeMode.Off) m.Cfg.Mode = RenderforgeMode.Auto;
            string refused = m.ApplyUpscaler();
            m.AttachAndApply();
            SaveConfig();
            return (refused != null ? "refused: " + refused : "upscaler=" + want) + " | " + GetStatus();
        }

        /// <summary>The setting is the final presented-FPS ceiling. With a live 2x/3x/4x frame-generation
        /// chain, cap Unity's rendered frames to floor(ceiling / multiplier), so generated frames stay inside
        /// the requested total. If FG is unavailable or tears down, FrameGen immediately reapplies the full cap.
        /// ONE pacer at a time (docs\DESIGN.md "FG pacing"). While frames FLOW through the chain (FrameGen.Flowing) a
        /// provider with a latency SDK owns the cap - XeSS-FG: XeLL minimumIntervalUs, DLSS-G: Reflex frameLimitUs, both
        /// set through Fg_SetFrameLimit and enforced by the sleep at the start of the frame - and Unity's limiter is off
        /// (both guides want every other limiter off). FSR-FG has no latency SDK: Unity caps the rendered frames at
        /// floor(ceiling / multiplier). A live chain nothing is fed to (main menu, loading, a camera-less screen)
        /// generates nothing and sleeps nowhere, so there Unity caps at the full ceiling and the provider's cap is cleared.
        /// Also the InitVideoOptions postfix (Patches.cs), after the game's own SetFrameRateLimit(60).</summary>
        public static void ApplyFrameRate()
        {
            var cfg = Instance?.Cfg;
            if (cfg == null) return;
            int presented = Mathf.Clamp(cfg.FrameRateLimit, 30, 300);
            bool flowing = FrameGen.Flowing;
            // ONE PACER AT EVERY INSTANT (docs\DESIGN.md): the provider's SDK paces only while it has ACCEPTED this cap
            // (FG_PACER_HELD) - a cap that is asked for, pending, refused or backed off is not held, and Unity's
            // limiter keeps the user's limit until the SDK's answer arrives. FrameGen.FrameStart polls Fg_PacerState and
            // comes back here whenever it changes. While Unity paces a chain that generates nothing (the SDK did not
            // accept "on", or the feed is gated by a refusal), rendered = presented: the ceiling applies undivided.
            int pacer = FrameGen.Live ? Native.Fg_SetFrameLimit(cfg.LimitFrameRate && flowing ? (uint)presented : 0u) : 0;
            FrameGen.NotePacer(pacer);
            bool providerPaces = flowing && (pacer & Native.FG_PACER_HELD) != 0;
            bool generating = flowing && (pacer & Native.FG_PACER_GENERATING) != 0;
            if (cfg.LimitFrameRate) DisableVSync();
            Application.targetFrameRate = cfg.LimitFrameRate && !providerPaces
                ? NativeFrameRateFor(presented, generating ? FrameGen.OutputMultiplier : 1)
                : -1;
        }

        /// <summary>Unity ignores Application.targetFrameRate whenever QualitySettings.vSyncCount != 0: enforce mutual
        /// exclusivity here (startup, InitVideoOptions, OnConfigChanged, SetFrameLimit, VideoPanel.Apply) as well as UI.</summary>
        private static void DisableVSync()
        {
            if (QualitySettings.vSyncCount != 0) QualitySettings.vSyncCount = 0;
            try
            {
                var opts = GameUtl.GameComponent<OptionsManager>();
                if (opts != null && opts.CurrentVideoOptions.VSync && opts.CurrentVideoOptions.ScreenWidth > 0)
                {
                    var v = opts.CurrentVideoOptions;
                    v.VSync = false;
                    opts.CurrentVideoOptions = v;
                }
            }
            catch (Exception) { }
        }

        internal static int NativeFrameRateFor(int presentedLimit, int multiplier)
        {
            return Math.Max(1, presentedLimit / Math.Max(1, multiplier));
        }

        /// <summary>ModManager.SaveModConfig (ModManager.cs:120): the same path the mod-manager screen uses (UIStateModManagment.cs:137).
        /// Debounced: every slider row calls this from onValueChanged, i.e. once per frame while dragging, and the game's
        /// SaveModConfig serialises EVERY mod's config - so the write waits until no change came for SaveDebounce seconds
        /// (ConfigSaver.LateUpdate): one disk write per drag. FlushConfig writes now: OnModDisabled, OnLevelEnd and the
        /// ticker's OnApplicationQuit.</summary>
        public static void SaveConfig()
        {
            configDirty = true;
            lastConfigChange = Time.unscaledTime;
            if (saver != null) { saver.enabled = true; return; }
            var go = new GameObject("RenderforgeConfigSaver") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            saver = go.AddComponent<ConfigSaver>();
        }

        internal static void FlushConfig()
        {
            if (!configDirty) return;
            configDirty = false;
            if (saver != null) saver.enabled = false;
            ConfigWrites++;
            try { ModManager.GetInstance().SaveModConfig(); }
            catch (Exception ex) { Instance?.Logger.LogError("Renderforge config save failed: " + ex.Message); }
        }

        /// <summary>ConfigSaver.LateUpdate: write once the last change is SaveDebounce old.</summary>
        internal static void FlushConfigIfIdle()
        {
            if (configDirty && Time.unscaledTime - lastConfigChange >= SaveDebounce) FlushConfig();
        }

        /// <summary>SaveModConfig calls this session (PPCLI: a slider drag must add 1, not one per frame).</summary>
        public static int ConfigWrites { get; private set; }
        private const float SaveDebounce = 0.5f;   // s wall time after the last change
        private static bool configDirty;
        private static float lastConfigChange;
        private static ConfigSaver saver;

        // ---- hotkey handlers (also the PPCLI keypress substitute: {"op":"invoke","type":"Renderforge.RenderforgeMod","assembly":"Renderforge","member":"Toggle"})
        private static RenderforgeMode lastOn = RenderforgeMode.Auto;   // ponytail: not persisted; after a restart in Off, F11 restores Auto

        public static string Toggle()
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            if (m.Cfg.Upscaler == UpscalerKind.Off)
            {
                m.Cfg.Mode = RenderforgeMode.Off;
                m.Logger.LogInfo("DLSS hotkey ignored: upscaler is Off");
                return "upscaler is Off | " + GetStatus();
            }
            if (m.Cfg.Mode == RenderforgeMode.Off) m.Cfg.Mode = lastOn;
            else { lastOn = m.Cfg.Mode; m.Cfg.Mode = RenderforgeMode.Off; }
            m.Logger.LogInfo("DLSS hotkey: mode = " + m.Cfg.Mode);
            m.AttachAndApply();
            SaveConfig();
            return GetStatus();
        }

        public static string ToggleOverlay()
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            m.Cfg.ShowOverlay = !m.Cfg.ShowOverlay;
            Overlay.Apply(m.Cfg);
            SaveConfig();
            return "overlay=" + m.Cfg.ShowOverlay + " at " + m.Cfg.OverlayPosition;
        }

        public static string SetOverlay(string corner)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            OverlayCorner c;
            if (!Enum.TryParse(corner, true, out c) || !Enum.IsDefined(typeof(OverlayCorner), c))
                return "bad overlay corner '" + corner + "'";
            m.Cfg.OverlayPosition = c;
            m.Cfg.ShowOverlay = true;
            Overlay.Apply(m.Cfg);
            return "overlay=" + m.Cfg.ShowOverlay + " at " + m.Cfg.OverlayPosition;
        }

        private void AttachAndApply()
        {
            Overlay.Apply(Cfg);               // before the driver check: no driver exists while the shim is unavailable
            FrameGen.Apply(Cfg);              // also reached from OnConfigChanged through this method
            var d = DlssDriver.Instance;
            if (d == null) return;
            if (Cfg.Mode != RenderforgeMode.Off) lastOn = Cfg.Mode;
            var cam = GameUtl.GameComponent<CameraManager>()?.Camera;
            // No camera yet (main menu without CameraManager, or it binds later): still record the mode, so the late
            // Attach (SetOverrideCamera postfix) finds it - Suspend left wantMode Off. Idle waits for a camera anyway.
            if (cam != null) d.Attach(cam);
            d.Apply(Cfg.Mode, Diagnostics.View);
        }

        // ---- PPCLI `connect call` surface: {"op":"invoke","type":"Renderforge.RenderforgeMod","assembly":"Renderforge","member":"SetMode","args":["DLAA","None"]}
        public static string SetMode(string mode, string view)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            RenderforgeMode rm;
            DebugView dv;
            if (!Enum.TryParse(mode, true, out rm) || !Enum.IsDefined(typeof(RenderforgeMode), rm))
                return "bad mode '" + mode + "'";
            if (!Enum.TryParse(view, true, out dv) || !Enum.IsDefined(typeof(DebugView), dv))
                return "bad view '" + view + "'";
            m.Cfg.Mode = m.Cfg.Upscaler == UpscalerKind.Off ? RenderforgeMode.Off : rm;
            Diagnostics.View = dv;
            m.AttachAndApply();
            return GetStatus();
        }

        /// <summary>PPCLI substitute for the slider: {"member":"SetSharpness","args":[100]}. Live next frame + saved.</summary>
        public static string SetSharpness(int value)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            m.Cfg.Sharpness = Mathf.Clamp(value, 0, 100);
            SaveConfig();
            return "sharpness=" + m.Cfg.Sharpness;
        }

        /// <summary>The DLSS MODEL row and PPCLI: {"member":"SetDlssModel","args":["E"]} - Auto / K / J / M / L / E / F.
        /// Saved; while DLSS runs the driver sees the new preset next frame and re-creates the NGX feature on it
        /// (DlssDriver Live check). No effect on FSR/XeSS.</summary>
        public static string SetDlssModel(string name)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            DlssModel want;
            if (!Enum.TryParse(name, true, out want) || !Enum.IsDefined(typeof(DlssModel), want))
                return "bad DLSS model '" + name + "' (Auto / K / J / M / L / E / F)";
            m.Cfg.DlssModel = want;
            SaveConfig();
            return "dlssModel=" + want + " ngxPreset=" + DlssConfig.NgxPreset(want);
        }

        internal static void ApplyLutSettings()
        {
            var m = Instance;
            if (m != null) m.AttachAndApply();
        }

        /// <summary>Live scene style: Off/Cartoon/PixelArt. No temporal-feature recreation.</summary>
        public static string SetSceneStyle(string style, int strength, int pixelSize)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            SceneStyle value;
            if (!Enum.TryParse(style, true, out value) || !Enum.IsDefined(typeof(SceneStyle), value))
                return "bad scene style '" + style + "'";
            m.Cfg.SceneStyle = value;
            m.Cfg.SceneStyleStrength = Mathf.Clamp(strength, 0, 100);
            m.Cfg.PixelSize = Mathf.Clamp(pixelSize, 2, 16);
            SaveConfig();
            SceneStylePanel.Sync();
            return "sceneStyle=" + value + " strength=" + m.Cfg.SceneStyleStrength + " pixelSize=" + m.Cfg.PixelSize;
        }

        /// <summary>PPCLI/live A-B surface: preset = Off/RealisticDesaturated/Neutral/CinematicBleach/Vivid.</summary>
        public static string SetLut(string preset, int strength)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            LutPreset value;
            if (!Enum.TryParse(preset, true, out value) || !Enum.IsDefined(typeof(LutPreset), value))
                return "bad LUT preset '" + preset + "'";
            m.Cfg.Lut = value;
            m.Cfg.LutStrength = Mathf.Clamp(strength, 0, 100);
            m.AttachAndApply();
            SaveConfig();
            LutPanel.Sync();
            return "lut=" + value + " strength=" + m.Cfg.LutStrength + " | " + GetStatus();
        }

        /// <summary>PPCLI/live A-B surface: mode = None/Deuteranopia/Protanopia/Tritanopia. No AttachAndApply: the
        /// driver reads the value every frame and no temporal feature is recreated.</summary>
        public static string SetColorVision(string mode)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            ColorVisionMode value;
            if (!Enum.TryParse(mode, true, out value) || !Enum.IsDefined(typeof(ColorVisionMode), value))
                return "bad colour vision mode '" + mode + "'";
            m.Cfg.ColorVision = value;
            SaveConfig();
            ColorVisionPanel.Sync();
            return "colorVision=" + value;
        }

        /// <summary>PPCLI/live A-B surface for the Levels / Contrast / Clarity sliders: black 0..40, white 215..255,
        /// contrast 50..150, clarity 0..100 (defaults 0 / 255 / 100 / 0 = off). -1 for any argument keeps its current
        /// value, so one knob can be A/B'd alone: {"member":"SetGrade","args":[-1,-1,-1,100]}. Read every frame like colour vision.</summary>
        public static string SetGrade(int black, int white, int contrast, int clarity)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            if (black >= 0) m.Cfg.LevelsBlack = Mathf.Clamp(black, 0, 40);
            if (white >= 0) m.Cfg.LevelsWhite = Mathf.Clamp(white, 215, 255);
            if (contrast >= 0) m.Cfg.Contrast = Mathf.Clamp(contrast, 50, 150);
            if (clarity >= 0) m.Cfg.Clarity = Mathf.Clamp(clarity, 0, 100);
            SaveConfig();
            GradePanel.Sync();
            return "black=" + m.Cfg.LevelsBlack + " white=" + m.Cfg.LevelsWhite + " contrast=" + m.Cfg.Contrast + " clarity=" + m.Cfg.Clarity;
        }

        /// <summary>PPCLI/live A-B surface for the 1.6.0 sliders: exposure -40..40 (tenths of EV), brightness -100..100,
        /// saturation 0..200, vibrance -100..100 (defaults 0 / 0 / 100 / 0 = off). All four are written (negative values
        /// are legal here, so there is no "keep" sentinel): {"member":"SetImage","args":[20,0,100,0]}.</summary>
        public static string SetImage(int exposure, int brightness, int saturation, int vibrance)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            m.Cfg.Exposure = Mathf.Clamp(exposure, -40, 40);
            m.Cfg.Brightness = Mathf.Clamp(brightness, -100, 100);
            m.Cfg.Saturation = Mathf.Clamp(saturation, 0, 200);
            m.Cfg.Vibrance = Mathf.Clamp(vibrance, -100, 100);
            SaveConfig();
            GradePanel.Sync();
            return "exposure=" + m.Cfg.Exposure + " brightness=" + m.Cfg.Brightness + " saturation=" + m.Cfg.Saturation + " vibrance=" + m.Cfg.Vibrance;
        }

        /// <summary>PPCLI: {"member":"ResetImage"} - the Graphics panel's "Reset image settings" button (GradePanel.ResetAll).</summary>
        public static string ResetImage()
        {
            if (Instance == null) return "mod not enabled";
            GradePanel.ResetAll();
            return "image settings reset";
        }

        /// <summary>PPCLI: {"member":"SetFrameGen","args":["X2"]} - Off / X2 / X3 / X4. Live next frame + saved.</summary>
        public static string SetFrameGen(string mode)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            FrameGenMode fg;
            if (!Enum.TryParse(mode, true, out fg) || !Enum.IsDefined(typeof(FrameGenMode), fg))
                return "bad mode '" + mode + "' (Off / X2 / X3 / X4)";
            m.Cfg.FrameGen = fg;
            FrameGen.Apply(m.Cfg);
            SaveConfig();
            return "frameGen=" + m.Cfg.FrameGen + " " + FrameGen.Status();
        }

        /// <summary>PPCLI: {"member":"SetFgProvider","args":["Fsr"]} - Auto / None / Fsr / Xess / Dlss. Test lever:
        /// the RTX in this machine can run all three, and only a forced pick proves the cross-vendor paths.</summary>
        public static string SetFgProvider(string name)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            int id;
            switch (name.ToLowerInvariant())
            {
                case "none": id = Native.FG_PROVIDER_NONE; break;
                case "fsr": id = Native.FG_PROVIDER_FSR; break;
                case "xess": id = Native.FG_PROVIDER_XESS; break;
                case "dlss": id = Native.FG_PROVIDER_DLSS; break;
                default: id = -1; break;
            }
            FrameGen.Force(id);
            FrameGen.Apply(m.Cfg);
            return "fgProvider=" + name + " " + FrameGen.Status();
        }

        /// <summary>PPCLI: {"member":"SetFrameLimit","args":[true,120]} - the FPS limit row (presented ceiling 30..300). Live + saved.</summary>
        public static string SetFrameLimit(bool on, int fps)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            m.Cfg.LimitFrameRate = on;
            m.Cfg.FrameRateLimit = Mathf.Clamp(fps, 30, 300);
            ApplyFrameRate();
            SaveConfig();
            return FgCaps();
        }

        /// <summary>PPCLI diagnostic: {"member":"FgCapture","args":["C:\\Temp\\cap"]} - one frame exactly as the FG provider is
        /// fed it (Native.Fg_Capture: fgcap.txt + raw fgcap.*.bin in memory row order) into an existing folder. Returns the
        /// pacing caps of that moment; poll FgCaptureStatus until 3.</summary>
        public static string FgCapture(string absDir)
        {
            if (!FrameGen.Live) return "fg not live";
            return "armed=" + Native.Fg_Capture(absDir) + " " + FgCaps();
        }

        public static string FgCaptureStatus() => "capture=" + Native.Fg_CaptureStatus() + " " + FgCaps();

        /// <summary>PPCLI diagnostic: every cap that bounds a frame-rate measurement, plus base and presented fps.</summary>
        /// <summary>PPCLI: {"member":"BuildInfo"} - which tree the two loaded binaries were built from. One line, also
        /// logged at mod load: "build stamp: managed=&lt;commit12&gt;[+dirty] src=&lt;hash&gt; native=... [MISMATCH]".
        /// A test run is only about HEAD when both commits are HEAD and neither is dirty (docs\OPERATIONS.md).</summary>
        public static string BuildInfo()
        {
            // The managed stamp is an assembly attribute written by build\stamp.ps1 (csproj target RfBuildStamp): read
            // through reflection, so the sources compile without the generated file (analysers, the test project).
            string m = "";
            foreach (System.Reflection.AssemblyMetadataAttribute a in typeof(RenderforgeMod).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
                if (a.Key == "RfStamp") m = a.Value;
            string n = Native.BuildStamp();
            string mc = StampField(m, "commit"), nc = StampField(n, "commit");
            return "build stamp: managed=" + ShortStamp(m) + " native=" + ShortStamp(n)
                 + (mc.Length == 0 || mc != nc || StampField(m, "dirty") != StampField(n, "dirty") ? " MISMATCH (the two DLLs are not one build)" : "");
        }

        private static string StampField(string stamp, string key)
        {
            foreach (var part in (stamp ?? "").Split('|'))
                if (part.StartsWith(key + "=", StringComparison.Ordinal)) return part.Substring(key.Length + 1);
            return "";
        }

        private static string ShortStamp(string stamp)
        {
            string c = StampField(stamp, "commit");
            if (c.Length == 0) return "unstamped";
            return (c.Length > 12 ? c.Substring(0, 12) : c) + (StampField(stamp, "dirty") == "1" ? "+dirty" : "") + " src=" + StampField(stamp, "src");
        }

        public static string FgCaps()
        {
            var cfg = Instance?.Cfg;
            return "targetFrameRate=" + Application.targetFrameRate + " vSyncCount=" + QualitySettings.vSyncCount
                 + " limiter=" + (cfg != null && cfg.LimitFrameRate ? cfg.FrameRateLimit.ToString() : "off")
                 + " fgMultiplier=" + FrameGen.OutputMultiplier + " flowing=" + FrameGen.Flowing
                 + " baseFps=" + Mathf.RoundToInt(1f / Mathf.Max(Time.smoothDeltaTime, 1e-5f))
                 + " presentedFps=" + (FrameGen.Live ? Native.Fg_PresentedFps() : 0) + " frame=" + Time.frameCount
                 + " dupPreCull=" + FrameGen.DupPreCull + " dupFeeds=" + FrameGen.DupFeeds
                 + " hudless=" + (FrameGen.Live ? Native.Fg_Hudless() : -1);
        }

        /// <summary>PPCLI diagnostic: {"member":"FrameStats","args":[true]} starts the base-frame sampler, [false] stops it and
        /// returns frames / fps / p50 / p99 / max frame time (ms) + the caps of that moment.</summary>
        public static string FrameStats(bool start) => Diagnostics.FrameStats(start) + (start ? "" : " | " + FgCaps());

        /// <summary>PPCLI A/B lever: {"member":"SetPerformanceFixes","args":[false]} - toggles verified engine/UI perf patches live.</summary>
        public static string SetPerformanceFixes(bool on)
        {
            var m = Instance;
            if (m != null) m.Cfg.PerformanceFixes = on;
            PerfFixes.Enabled = on && (m == null || m.patched);
            PerfFixes.Reset();
            return PerfFixes.GetStats();
        }

        /// <summary>PPCLI A/B lever: {"member":"SetPerfMask","args":[2]} - selects individual PerfFixes bits for attribution.</summary>
        public static string SetPerfMask(int mask)
        {
            Diagnostics.PerfMask = mask;
            PerfFixes.Mask = mask;
            PerfFixes.Reset();
            return PerfFixes.GetStats();
        }

        /// <summary>PPCLI diagnostic: {"member":"GetPerfStats"} - live PerfFixes toggle state, bitmask and hit counters.</summary>
        public static string GetPerfStats() => PerfFixes.GetStats();

        /// <summary>PPCLI diagnostic: the live provider's latency-SDK statistics (Reflex / XeLL frame reports), "" = none.</summary>
        public static string FgLatency() => FrameGen.Live ? Native.Fg_Latency() : "fg not live";

        /// <summary>PPCLI A/B lever: {"member":"SetFgMainPacing","args":[false]} - false = the latency SDK sleeps on the render
        /// thread inside the prepare event (the placement before 2026-10-12) instead of at the start of the main thread's
        /// frame. Rebuilds the chain. Runtime-only.</summary>
        public static string SetFgMainPacing(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            FrameGen.SetMainPacing(on);
            FrameGen.Apply(m.Cfg);
            return "fgMainPacing=" + on + " " + FrameGen.Status();
        }

        /// <summary>PPCLI test knob: {"member":"SetFgFailPrepare","args":[true]} - the shim treats every provider Prepare as
        /// failed while the driver keeps feeding: FrameGen's starvation watchdog must tear the chain down. Runtime-only.</summary>
        public static string SetFgFailPrepare(bool on) { Native.Fg_TestFailPrepare(on ? 1 : 0); return "fgFailPrepare=" + on + " " + FrameGen.Status(); }

        /// <summary>PPCLI test knob: {"member":"ResetPlayerLoop","args":[]} - what a mod calling PlayerLoop.SetPlayerLoop does
        /// to the FG pacing systems: Unity's default loop goes back in, FrameGen must restore its systems in that frame.</summary>
        public static string ResetPlayerLoop()
        {
            UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(UnityEngine.LowLevel.PlayerLoop.GetDefaultPlayerLoop());
            return "player loop reset at frame " + Time.frameCount + " " + FrameGen.Status();
        }

        /// <summary>PPCLI test knob: {"member":"SetHoldPrepare","args":[true]} - the driver stops feeding FG frames while the chain stays live.</summary>
        public static string SetHoldPrepare(bool on) { FrameGen.HoldPrepare = on; return "holdPrepare=" + on + " " + FrameGen.Status(); }

        /// <summary>PPCLI diagnostic: {"member":"SetMvJittered","args":[true]} - DLSS_F_MV_JITTERED in the create flags
        /// (NGX MVJittered / FSR jitter cancellation / XeSS JITTERED_MV). The driver re-creates the feature next frame. Runtime-only.</summary>
        public static string SetMvJittered(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.MvJittered = on;
            return GetStatus();
        }

        /// <summary>PPCLI diagnostic: {"member":"SetD3D12SrgbViews","args":[true]} - DLSS_F_SRGB_VIEWS in the create flags
        /// (D3D12: sRGB colour-in view for the SDK + sRGB-tagged outRT, see DlssDriver.StartGeneration). Re-creates next frame. Runtime-only.</summary>
        public static string SetD3D12SrgbViews(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.D3D12SrgbViews = on;
            return GetStatus();
        }

        /// <summary>PPCLI diagnostic: {"member":"SetD3D12ColorDesc","args":[true]} - colorRT from an explicit R8G8B8A8_SRGB
        /// RenderTextureDescriptor (D3D12: sRGB RTV for PPv2's final encode). Re-creates next frame. Runtime-only.</summary>
        public static string SetD3D12ColorDesc(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.D3D12ColorDesc = on;
            return GetStatus();
        }

        /// <summary>PPCLI diagnostic: {"member":"SetD3D12HalfColor","args":[true]} - colorRT + outRT as linear ARGBHalf and
        /// DLSS_F_HDR in the create flags (D3D12: no 8-bit sRGB storage anywhere, see DlssDriver.StartGeneration). Re-creates next frame. Runtime-only.</summary>
        public static string SetD3D12HalfColor(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.D3D12HalfColor = on;
            return GetStatus();
        }

        /// <summary>PPCLI diagnostic: {"member":"SetPostProcessEnabled","args":[false]} - toggles the bound camera's
        /// PostProcessLayer.enabled ("is the final PP pass the writer" experiment). Not saved.</summary>
        public static string SetPostProcessEnabled(bool on)
        {
            var l = DlssDriver.Instance?.Layer;
            if (l == null) return "no PostProcessLayer";
            l.enabled = on;
            return "postProcessEnabled=" + l.enabled;
        }

        /// <summary>PPCLI diagnostic: {"member":"ProbeMv","args":[640,360]} - see DlssDriver.ProbeMv.</summary>
        public static string ProbeMv(int x, int y) => DlssDriver.Instance?.ProbeMv(x, y) ?? "no driver";

        // ---- jitter diagnostics (D3D12 detail-loss hunt). Applied next frame, no feature re-create, runtime-only.
        /// <summary>{"member":"SetJitterReportSign","args":[1,-1]} - ±1 each; multiplies ONLY the offset reported to the SDK.</summary>
        public static string SetJitterReportSign(int x, int y)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.JitterReportSignX = x < 0 ? -1 : 1;
            Diagnostics.JitterReportSignY = y < 0 ? -1 : 1;
            return GetStatus();
        }

        /// <summary>{"member":"SetJitterScale","args":[0.5]} - scales the rendered projection jitter AND the reported offset; 0 = no jitter.</summary>
        public static string SetJitterScale(float s)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.JitterScale = s;
            return GetStatus();
        }

        /// <summary>{"member":"SetJitterReportSwapXY","args":[true]} - swap x/y of the reported offset only.</summary>
        public static string SetJitterReportSwapXY(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.JitterReportSwapXY = on;
            return GetStatus();
        }

        /// <summary>{"member":"SetJitterConst","args":[true,0.25,-0.25]} - replace the Halton sample with a constant (render-res pixels) every frame; rendered AND reported.</summary>
        public static string SetJitterConst(bool on, float x, float y)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.JitterConstEnabled = on; Diagnostics.JitterConstX = x; Diagnostics.JitterConstY = y;
            return GetStatus();
        }

        /// <summary>{"member":"SetForceReset","args":[true]} - pass the history-reset flag every frame (NGX InReset / FSR reset / XeSS resetHistory).</summary>
        public static string SetForceReset(bool on)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            Diagnostics.ForceReset = on;
            return GetStatus();
        }

        /// <summary>{"member":"SetBiasMaskMode","args":[2]} - D3D11 NGX only: bind a shim-owned R8 bias-current-colour mask every
        /// evaluate, 0 = unbound (production), 1 = all-zero, 2 = all-one (no history anywhere). Applied next frame, runtime-only.</summary>
        public static string SetBiasMaskMode(int mode)
        {
            var m = Instance;
            if (m == null) return "mod not enabled";
            mode = Mathf.Clamp(mode, 0, 2);
            Diagnostics.BiasMaskMode = mode;
            Native.SetBiasMaskMode(mode);
            m.Logger.LogInfo("DLSS bias mask mode = " + mode);
            return GetStatus();
        }

        /// <summary>{"member":"DumpOut","args":["C:\\Temp\\out.png"]} - outRT (SDK output, before the present Blit) to PNG.</summary>
        public static string DumpOut(string absPath) => DlssDriver.Instance?.DumpOut(absPath) ?? "no driver";

        /// <summary>{"member":"GetMarkerOverlayStatus"} - GeoMarkerOverlay: sites, aircraft, globe markers, lights, layers, canvas count, present camera settings.</summary>
        public static string GetMarkerOverlayStatus() => GeoMarkerOverlay.Status();

        /// <summary>{"member":"ProbeMarkerClick"} - a near site's pivot projected through RenderforgeMarkerCam, picked back through GeoscapeCamera.</summary>
        public static string ProbeMarkerClick() => GeoMarkerOverlay.ProbeClick();

        /// <summary>{"member":"SetMarkerOverlay","args":[false]} - A/B lever: false hands the geoscape markers back to the upscaler
        /// (GeoMarkerOverlay.Restore), true re-takes them on the live generation. Runtime-only.</summary>
        public static string SetMarkerOverlay(bool on)
        {
            Diagnostics.MarkerOverlay = on;
            GeoMarkerOverlay.ResetFailure();   // an explicit choice outranks this level's failure lock; the choice itself survives level starts
            var d = DlssDriver.Instance;
            if (!on) GeoMarkerOverlay.Restore();
            else if (d != null && d.IsLive) GeoMarkerOverlay.Tick(d.SceneCamera, d.Passthrough);   // arm now (same gates as the driver's Tick), not next frame
            return "markerOverlay=" + on + " " + GeoMarkerOverlay.Status();
        }

        /// <summary>{"member":"ProbeMarkerReparent"} - a renderer parented under a near-side aircraft and then under a far-side one
        /// (what the vehicle selection quads do): its layer after each step.</summary>
        public static string ProbeMarkerReparent() => GeoMarkerOverlay.ProbeReparent();

        /// <summary>{"member":"ProbeCraftClick"} - every shown near-side aircraft projected through the present camera, picked back through GeoscapeCamera.</summary>
        public static string ProbeCraftClick() => GeoMarkerOverlay.ProbeCraftClick();

        /// <summary>{"member":"SetMarkerOverlayOptions","args":[true,-1]} - A/B levers: aircraft in the overlay, and the pose the
        /// present camera draws with (-1 = by API, 0 = this frame's, 1 = the previous frame's). Re-arms the overlay. Runtime-only.</summary>
        public static string SetMarkerOverlayOptions(bool aircraft, int poseDelay)
        {
            GeoMarkerOverlay.Restore();
            Diagnostics.MarkerCraft = aircraft; Diagnostics.MarkerPoseDelay = poseDelay;
            var d = DlssDriver.Instance;
            if (d != null && d.IsLive) GeoMarkerOverlay.Tick(d.SceneCamera, d.Passthrough);
            return "aircraft=" + aircraft + " poseDelay=" + poseDelay + " " + GeoMarkerOverlay.Status();
        }

        /// <summary>{"member":"SetMarkerOverlayLights","args":[7]} - A/B lever, bits: 1 = marker layer lit by the lights of Default,
        /// 2 = directional lights per pixel on the present camera, 4 = with shadows. Re-arms the overlay. Runtime-only.</summary>
        public static string SetMarkerOverlayLights(int mask)
        {
            GeoMarkerOverlay.Restore();
            Diagnostics.MarkerLights = mask;
            var d = DlssDriver.Instance;
            if (d != null && d.IsLive) GeoMarkerOverlay.Tick(d.SceneCamera, d.Passthrough);
            return "lights=" + mask + " " + GeoMarkerOverlay.Status();
        }

        /// <summary>{"member":"DumpScreen","args":["C:\\Temp\\s.png"]} - the backbuffer at the end of this frame + a .txt sidecar (frame, base marker screen pos).</summary>
        public static string DumpScreen(string absPath) => GeoMarkerOverlay.DumpScreen(absPath);

        /// <summary>{"member":"SetDumpAnchor","args":["UI_GS_Site (196)"]} - DumpScreen's `base` = that site ("" = nearest the screen centre again).</summary>
        public static string SetDumpAnchor(string siteName) { GeoMarkerOverlay.DumpAnchor = string.IsNullOrEmpty(siteName) ? null : siteName; return "dumpAnchor=" + (GeoMarkerOverlay.DumpAnchor ?? "-"); }

        /// <summary>{"member":"DumpHierarchy","args":["UI_GS_Site (191)","C:\\Temp\\h.txt"]} - scene hierarchy under a named object with renderers/canvases.</summary>
        public static string DumpHierarchy(string rootName, string absPath) => GeoMarkerOverlay.DumpHierarchy(rootName, absPath);

        /// <summary>Diagnostic: range / centre / expected value of the depth the SDKs are fed (DlssDriver.DepthStats).</summary>
        public static string DepthStats() => DlssDriver.Instance?.DepthStats() ?? "no driver";

        /// <summary>Diagnostic: depth copy source, see Diagnostics.DepthSource. Applies to the live generation at once.</summary>
        /// <summary>Diagnostic: colorRT and outRT read back in the SAME frame (frame-pairing check under camera motion).</summary>
        public static string DumpPair(string inPath, string outPath) => (DlssDriver.Instance?.DumpColorIn(inPath) ?? "no driver") + " | " + (DlssDriver.Instance?.DumpOut(outPath) ?? "no driver") + " frame=" + Time.frameCount;

        public static string SetJitterReportDelay(int frames) { Diagnostics.JitterReportDelay = frames; return "jitterReportDelay=" + frames; }

        /// <summary>Diagnostic: depth copy source, see Diagnostics.DepthSource. Applies to the live generation at once.</summary>
        public static string SetDepthSource(int source)
        {
            Diagnostics.DepthSource = source;
            DlssDriver.Instance?.RebuildCopy();
            return "depthSource=" + source;
        }

        /// <summary>{"member":"DumpColorIn","args":["C:\\Temp\\in.png"]} - colorRT (SDK colour input) to PNG.</summary>
        public static string DumpColorIn(string absPath) => DlssDriver.Instance?.DumpColorIn(absPath) ?? "no driver";

        /// <summary>{"member":"MvStats","args":[""]} - whole-frame motion-field statistics (+ PNG when a path is given), see DlssDriver.MvStats.</summary>
        public static string MvStats(string absPath) => DlssDriver.Instance?.MvStats(absPath) ?? "no driver";

        /// <summary>{"member":"SurveyMovers","args":["C:\\Temp\\movers.txt",3]} - renderers whose transform moves on a still picture, see MotionVectorFilter.Survey.</summary>
        public static string SurveyMovers(string absPath, int frames) => DlssDriver.Instance?.SurveyMovers(absPath, frames) ?? "no driver";

        /// <summary>{"member":"GetMvFilterStatus"} - MotionVectorFilter: armed, seams, saved renderers and their original modes.</summary>
        public static string GetMvFilterStatus() => MotionVectorFilter.Status();

        /// <summary>{"member":"AuditMvModes"} - current motionVectorGenerationMode of every decal volume / rotator renderer in the loaded scenes.</summary>
        public static string AuditMvModes() => MotionVectorFilter.Audit();

        /// <summary>{"member":"SetMvFilter","args":[false]} - A/B lever: false restores every renderer's own motion-vector mode,
        /// true re-arms on the live generation next frame. Runtime-only.</summary>
        public static string SetMvFilter(bool on)
        {
            Diagnostics.MvFilter = on;
            if (!on) MotionVectorFilter.Restore();
            return MotionVectorFilter.Status();
        }

        private static string JitterKnobs() =>
            " jitterSign=" + Diagnostics.JitterReportSignX + "," + Diagnostics.JitterReportSignY + " jitterScale=" + Diagnostics.JitterScale.ToString("R") + " jitterSwapXY=" + Diagnostics.JitterReportSwapXY
            + " jitterConst=" + Diagnostics.JitterConstEnabled + "," + Diagnostics.JitterConstX.ToString("R") + "," + Diagnostics.JitterConstY.ToString("R") + " forceReset=" + Diagnostics.ForceReset
            + " biasMask=" + Diagnostics.BiasMaskMode;

        public static string GetStatus() => "provider=" + Upscalers.Running + " postOnly=" + PostOnly + " postOnlyReason=" + Native.PostOnlyReason() + " postCarrier=" + Upscalers.PostCarrier + " lut=" + (Instance?.Cfg?.Lut ?? LutPreset.Off) + " lutStrength=" + (Instance?.Cfg?.LutStrength ?? 0) + " unity=" + Application.unityVersion + " mvJittered=" + Diagnostics.MvJittered + " d3d12SrgbViews=" + Diagnostics.D3D12SrgbViews + " d3d12ColorDesc=" + Diagnostics.D3D12ColorDesc + " d3d12HalfColor=" + Diagnostics.D3D12HalfColor + JitterKnobs() + " "
                                          + (DlssDriver.Instance?.Status ?? ("no driver; available=" + Available + " init=" + InitCode))
                                          + " sceneStyle=" + (Instance?.Cfg?.SceneStyle ?? SceneStyle.Off)
                                          + " styleStrength=" + (Instance?.Cfg?.SceneStyleStrength ?? 0) + " pixelSize=" + (Instance?.Cfg?.PixelSize ?? 2)
                                          + " | fg=" + FrameGen.Status();

        private static string Reason(int code)
        {
            switch (code)
            {
                case Native.DLSS_ERR_NO_DEVICE: return "no D3D11/D3D12 device behind the probe texture";
                case Native.DLSS_ERR_INIT_FAILED: return "NGX init failed (see nvsdk_ngx.log in the mod folder)";
                case Native.DLSS_ERR_NOT_AVAILABLE: return "DLSS not supported on this GPU";
                case Native.DLSS_ERR_NEEDS_DRIVER: return "NVIDIA driver too old for this DLSS";
                case Native.DLSS_ERR_NO_UNITY_IFACE: return "Unity never handed the plugin its D3D12 interface (UnityPluginLoad did not run)";
                case Native.DLSS_ERR_NO_PROVIDER_DLL: return "amd_fidelityfx_*_dx12.dll missing from the mod folder";
                case Native.DLSS_ERR_PROVIDER_UNSUPPORTED: return "this upscaler needs DirectX 12 (or is not implemented yet)";
                case Native.DLSS_OK_POST_ONLY: return "no upscaler on this GPU; post pass only";
                default: return "unknown";
            }
        }
    }

    /// <summary>End-of-frame ticker for RenderforgeMod.SaveConfig: one SaveModConfig once the changes stop (debounce), and a
    /// flush on quit so a config changed mid-drag is never lost. Created on the first SaveConfig, destroyed by OnModDisabled.</summary>
    internal sealed class ConfigSaver : MonoBehaviour
    {
        private void LateUpdate() => RenderforgeMod.FlushConfigIfIdle();
        private void OnApplicationQuit() => RenderforgeMod.FlushConfig();
    }
}
