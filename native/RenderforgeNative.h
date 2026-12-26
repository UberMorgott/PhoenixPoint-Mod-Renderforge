// RenderforgeNative.h - flat C ABI of the NGX D3D11 shim consumed by the managed mod via P/Invoke.
#pragma once

#ifdef __cplusplus
extern "C" {
#endif

#ifdef DLSSNATIVE_EXPORTS
#define DLSS_API __declspec(dllexport)
#else
#define DLSS_API __declspec(dllimport)
#endif

// Dlss_Init return codes. DLSS_OK_POST_ONLY: the upscaler is NOT available, but the D3D device survived the
// failure, so the analytic post pass (Sharpen.cpp: NIS/RCAS, LUT grades, scene styles, colour vision) still runs
// through the passthrough path. Dlss_PostOnlyReason() carries the original DLSS_ERR_* for diagnostics.
enum { DLSS_OK = 0, DLSS_ERR_NO_DEVICE = 1, DLSS_ERR_INIT_FAILED = 2, DLSS_ERR_NOT_AVAILABLE = 3, DLSS_ERR_NEEDS_DRIVER = 4,
       DLSS_ERR_NO_UNITY_IFACE = 5, DLSS_ERR_NO_PROVIDER_DLL = 6, DLSS_ERR_PROVIDER_UNSUPPORTED = 7,
       DLSS_OK_POST_ONLY = 8 };

// Upscaler provider chosen by Dlss_SetProvider BEFORE Dlss_Init. 0 = the default (NVIDIA NGX).
enum { DLSS_PROVIDER_DLSS = 0, DLSS_PROVIDER_FSR = 1, DLSS_PROVIDER_XESS = 2 };

// Quality enum (ours), mapped to NVSDK_NGX_PerfQuality_Value inside. 5/6 exist only on XeSS
// (XESS_QUALITY_SETTING_ULTRA_QUALITY 1.5x / _PLUS 1.3x); DLSS and FSR treat them as Quality.
enum { DLSS_Q_DLAA = 0, DLSS_Q_QUALITY = 1, DLSS_Q_BALANCED = 2, DLSS_Q_PERFORMANCE = 3, DLSS_Q_ULTRA_PERFORMANCE = 4,
       DLSS_Q_ULTRA_QUALITY = 5, DLSS_Q_ULTRA_QUALITY_PLUS = 6 };

// Dlss_SetCreateParams flags bitmask (ours).
// DLSS_F_HDR: informational only - the colour input is FP16 linear (D3D12HalfColor), but it holds display-referred
// LDR 0..1 values, so NO provider maps it: NGX stays IsHDR=0 (RenderforgeNative.cpp Dlss_SetCreateParams), FSR never
// sets FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE (Fsr12.cpp), XeSS always sets XESS_INIT_FLAG_LDR_INPUT_COLOR (Xess12.cpp).
// Linear LDR FP16 is the same thing D3D11's sRGB SRV feeds with IsHDR=0; HDR mode would need an exposure source we lack.
// The sharpen pass follows the OUTPUT format instead (Sharpen.h SharpenIsHdr).
// DLSS_F_SRGB_VIEWS (D3D12 only, diagnostic): the colour input is sRGB-encoded - the owned colour twin is created
// as *_UNORM_SRGB so every SDK's SRV decodes it to linear (D3D12Owned.h). Output stays UNORM (no sRGB UAV in D3D12).
enum { DLSS_F_HDR = 1, DLSS_F_DEPTH_INVERTED = 2, DLSS_F_MV_LOW_RES = 4, DLSS_F_MV_JITTERED = 8, DLSS_F_AUTO_EXPOSURE = 16, DLSS_F_SRGB_VIEWS = 32 };

// Render event ids for the callbacks returned by Dlss_GetRenderEventFunc / Dlss_GetRenderEventAndDataFunc.
enum { DLSS_EV_CREATE = 1, DLSS_EV_EVALUATE = 2, DLSS_EV_RELEASE = 3 };

// Dlss_LastError codes that are not NVSDK_NGX_Result values.
enum { DLSS_ERR_PASSTHROUGH_SIZE = -1, DLSS_ERR_NO_CONTEXT = -2, DLSS_ERR_SHARPEN = -3,
       DLSS_ERR_FENCE_TIMEOUT = -4,     // D3D12: a ring slot's fence never retired (hung GPU / dead Unity fence); frame skipped
       DLSS_ERR_FFX = -5,               // FSR: an ffx-api call failed (Dlss_Status's create/eval result carries the mapped code)
       DLSS_ERR_XESS = -6 };            // XeSS: a xess* call failed (same convention; the raw xess_result_t goes to the debug log)

// Dlss_Sharpener: which sharpen shader is active. 0 = not compiled yet (first non-zero sharpness compiles it).
enum { DLSS_SHARPEN_NONE = 0, DLSS_SHARPEN_NIS = 1, DLSS_SHARPEN_RCAS = 2, DLSS_SHARPEN_FAILED = -1 };

// Original analytic color grades evaluated in the native post-pass; no external LUT assets are used.
enum { DLSS_LUT_OFF = 0, DLSS_LUT_REALISTIC_DESATURATED = 1, DLSS_LUT_NEUTRAL = 2,
       DLSS_LUT_CINEMATIC_BLEACH = 3, DLSS_LUT_VIVID = 4, DLSS_LUT_BW_CINEMA = 5,
       DLSS_LUT_NOIR = 6, DLSS_LUT_AMBER_FILM = 7, DLSS_LUT_ARCTIC = 8, DLSS_LUT_VINTAGE_SEPIA = 9 };

// Colour-vision correction (daltonization) applied after the grade and the scene style. Ordinals cross the ABI.
enum { DLSS_CV_OFF = 0, DLSS_CV_DEUTERANOPIA = 1, DLSS_CV_PROTANOPIA = 2, DLSS_CV_TRITANOPIA = 3 };

// Main thread. anyNativeResource = ID3D11Resource* or ID3D12Resource* (Unity GetNativeTexturePtr); the API is
// chosen by QueryInterface. Idempotent once it returned DLSS_OK.
DLSS_API int __cdecl Dlss_Init(void* anyNativeResource, const wchar_t* dllDir, const wchar_t* logDir);
// Main thread. Optimal render res + dynamic range for the mode. Returns NVSDK_NGX_Result (0x1 = success).
DLSS_API int __cdecl Dlss_GetOptimal(unsigned outW, unsigned outH, int quality,
                                     unsigned* renderW, unsigned* renderH,
                                     unsigned* minW, unsigned* minH, unsigned* maxW, unsigned* maxH);
// Main thread. Stored, consumed by DLSS_EV_CREATE.
DLSS_API void __cdecl Dlss_SetCreateParams(unsigned w, unsigned h, unsigned outW, unsigned outH, int quality, int flags);
// Main thread. Next slot of a 4-deep ring of per-frame parameter blocks (round-robin). Fill it with
// Dlss_SetFrame and pass the same pointer as the `data` of DLSS_EV_EVALUATE (AndData callback).
DLSS_API void* __cdecl Dlss_GetFrameSlot(void);
// Main thread. Fills `slot` (from Dlss_GetFrameSlot). All resources = ID3D11Resource*.
// sharpness 0..1 = our sharpen compute pass on `output` after NGX (NIS sharpen-only, precompiled at build time; 0 = skipped);
// NGX's own InSharpness is deprecated and stays 0. A failed setup sets Dlss_LastError() = DLSS_ERR_SHARPEN and disables the
// pass; the DLSS frame is unaffected. lutPreset = DLSS_LUT_*, lutStrength = 0..1; invalid values disable/clamp.
DLSS_API void __cdecl Dlss_SetFrame(void* slot, void* color, void* depth, void* mv, void* output,
                                    float jitterX, float jitterY, float mvScaleX, float mvScaleY,
                                    int reset, float dtMs, unsigned renderW, unsigned renderH,
                                    float preExposure, float sharpness, int lutPreset, float lutStrength);
// Main thread, after SetFrame and before queuing its event. mode: 0 Off, 1 Cartoon, 2 PixelArt.
// Existing SetFrame ABI stays unchanged. Each slot owns its values, so sliders never race a global render setting.
DLSS_API void __cdecl Dlss_SetSceneStyle(void* slot, int mode, float strength, int pixelSize);
// Main thread, after SetFrame (which clears the slot) and before queuing its event - same contract as
// Dlss_SetSceneStyle. mode = DLSS_CV_*; out-of-range values disable the stage. Unlike the LUT and the style,
// this stage alone is enough to make the post pass run: LUT Off + style Off + sharpness 0 still corrects.
DLSS_API void __cdecl Dlss_SetColorVision(void* slot, int mode);
// Main thread, same slot contract as Dlss_SetColorVision. Exposure / Levels / Brightness / Contrast / Clarity /
// Vibrance / Saturation stages of the post pass, all already normalised: black 0..40/255, white 215/255..1,
// contrast 0.5..1.5, clarity 0..1, exposure -4..4 EV, brightness -1..1, saturation 0..2 (1 = off), vibrance -1..1
// (out of range / NaN = that knob's Off). Like colour vision, any non-default knob alone makes the post pass run.
DLSS_API void __cdecl Dlss_SetGrade(void* slot, float black, float white, float contrast, float clarity,
                                    float exposure, float brightness, float saturation, float vibrance);
// Unity UnityRenderingEvent: void (__stdcall*)(int eventId). Event 2 here evaluates the LAST filled slot.
DLSS_API void* __cdecl Dlss_GetRenderEventFunc(void);
// Unity UnityRenderingEventAndData: void (__stdcall*)(int eventId, void* data). Event 2 reads the slot in `data`; 1/3 ignore it.
DLSS_API void* __cdecl Dlss_GetRenderEventAndDataFunc(void);
// When on, DLSS_EV_EVALUATE does CopyResource(output, color) (sizes must match) instead of NGX. Returns previous value.
// Latched into each slot by Dlss_SetFrame (call it BEFORE SetFrame): a slot already queued keeps the mode it was filled with.
DLSS_API int __cdecl Dlss_Passthrough(int on);
// Last failure: an NVSDK_NGX_Result, or one of the DLSS_ERR_* negatives above. 0 = none.
DLSS_API int __cdecl Dlss_LastError(void);
// Active sharpen shader: DLSS_SHARPEN_* (NIS / RCAS fallback / FAILED / NONE = not needed yet).
DLSS_API int __cdecl Dlss_Sharpener(void);
// Returns Dlss_Init code; fills last NGX results (as NVSDK_NGX_Result ints) and feature liveness.
DLSS_API int __cdecl Dlss_Status(int* lastCreateResult, int* lastEvalResult, int* featureAlive);
// The DLSS_ERR_* the provider actually returned when Dlss_Init answered DLSS_OK_POST_ONLY; 0 otherwise.
// The picker greys the upscaler row with THIS code, not with DLSS_OK_POST_ONLY.
DLSS_API int __cdecl Dlss_PostOnlyReason(void);
// D3D12 only, ~60-frame averages of the evaluate list: GPU ms of copy-in (Unity RTs -> twins), the
// upscale (+ sharpen), copy-out (owned out -> Unity outRT), and the CPU ms the render thread waited for a ring slot's
// fences. All 0 under D3D11 / before the first frame.
DLSS_API void __cdecl Dlss_Timings(float* copyInMs, float* evalMs, float* copyOutMs, float* ringWaitMs);
// NVSDK_NGX_Result -> narrow string (static buffer, not thread-safe).
DLSS_API const char* __cdecl Dlss_ResultString(int ngxResult);
// Releases the feature immediately. ONLY when the render thread is idle (prefer DLSS_EV_RELEASE).
DLSS_API int __cdecl Dlss_ReleaseNow(void);
// Call BeginRelease before queuing DLSS_EV_RELEASE; Status is 0 until that event executes,
// -1 if resources remain in flight (queue a retry), and 1 only after all references are safe to free.
DLSS_API void __cdecl Dlss_BeginRelease(void);
DLSS_API int __cdecl Dlss_ReleaseStatus(void);
// Releases feature (if alive), params, NGX for this device, device ref. Main thread, render idle.
DLSS_API int __cdecl Dlss_Shutdown(void); // 0 = retained, retry; 1 = fully shut down

// Graphics API the shim bound to: 0 = none/not initialised, 11 = D3D11, 12 = D3D12. Main thread, always safe.
DLSS_API int __cdecl Dlss_Api(void);
// Diagnostics: bit0 = UnityPluginLoad ran, bit1 = IUnityGraphicsD3D12v5 acquired. 0 under D3D11 is expected.
DLSS_API int __cdecl Dlss_UnityIface(void);
// TEST ONLY (dlss_probe): injects a stand-in IUnityGraphicsD3D12v5 so the D3D12 backend can run without Unity.
// Never called by the mod.
DLSS_API void __cdecl Dlss_TestSetUnityD3D12(void* iface);

// Main thread, BEFORE Dlss_Init (ignored afterwards). DLSS_PROVIDER_*; unknown values fall back to DLSS.
DLSS_API void __cdecl Dlss_SetProvider(int provider);
// Provider actually in use: DLSS_PROVIDER_*. -1 before Dlss_Init.
DLSS_API int __cdecl Dlss_Provider(void);
// Human-readable version of the live provider ("4.1.1" / "3.1.5" for FSR; "2.0.2 DP4a" / "2.0.2 XMX" for XeSS, the
// suffix = execution path; empty for NGX, whose runtime version the managed side reads off nvngx_dlss.dll),
// NUL-terminated into `buf` (at most `cap` bytes incl. NUL). Returns the number of bytes written, 0 when unknown.
DLSS_API int __cdecl Dlss_ProviderVersion(char* buf, int cap);
// Build stamp of this DLL: "RFSTAMP|kind=native|commit=<40 hex>|dirty=<0|1>|src=<16 hex>|END" (build\stamp.ps1). The
// literal is what deploy.ps1 / build\release.ps1 read back out of the file to prove which tree it was built from.
DLSS_API const char* __cdecl Rf_BuildStamp(void);
// Main thread. Camera parameters FSR/XeSS need and NGX does not; cached and copied into every later frame slot.
// fovYRadians = vertical field of view in RADIANS. Defaults: 0.1 / 1000 / 60 degrees.
DLSS_API void __cdecl Dlss_SetCamera(float nearZ, float farZ, float fovYRadians);
// DIAG, main thread, D3D11 NGX only (D3D12/FSR/XeSS ignore it). Binds a shim-owned R8_UNORM render-res texture as
// NVSDK_NGX_Parameter_DLSS_Input_Bias_Current_Color_Mask on every evaluate: 0 = not bound (production), 1 = bound
// and cleared to 0, 2 = bound and cleared to 1 (= "prefer current frame" everywhere). Tests whether the DLL honours it.
DLSS_API void __cdecl Dlss_SetBiasMaskMode(int mode);
// Main thread, BEFORE Dlss_SetCreateParams (NGX reads render-preset hints only at feature creation, so a change needs
// a new feature). ngxPreset = an NVSDK_NGX_DLSS_Hint_Render_Preset value applied to EVERY quality mode:
// 5 E / 6 F (CNN, deprecated), 10 J / 11 K / 12 L / 13 M (transformer). 0 or anything else = the shim's per-mode
// defaults (K for DLAA/Quality/Balanced, M for Performance, L for Ultra Performance). NGX providers only.
DLSS_API void __cdecl Dlss_SetDlssPreset(int ngxPreset);
// The preset latched into the last Dlss_SetCreateParams (what the next/current NGX feature was created with); 0 = defaults.
DLSS_API int __cdecl Dlss_DlssPreset(void);

// Render event id for the frame-generation prepare/tag pass (records into the shim's own command list,
// submitted through IUnityGraphicsD3D12v5::ExecuteCommandList exactly like DLSS_EV_EVALUATE).
enum { DLSS_EV_FG_PREPARE = 4 };

// Fg_Init return codes.
enum { FG_OK = 0, FG_ERR_NOT_D3D12 = 1, FG_ERR_NO_HOOK = 2, FG_ERR_NO_SWAPCHAIN = 3,
       FG_ERR_NO_PROVIDER = 4, FG_ERR_PROVIDER_FAILED = 5, FG_ERR_UNSUPPORTED_MULTIPLIER = 6 };

// Fg_Caps bitmask: which multipliers the active provider can do on this GPU.
enum { FG_CAP_2X = 1, FG_CAP_3X = 2, FG_CAP_4X = 4 };

// Provider ids (Fg_Init / Fg_Provider).
enum { FG_PROVIDER_NONE = 0, FG_PROVIDER_FSR = 1, FG_PROVIDER_XESS = 2, FG_PROVIDER_DLSS = 3 };

// Presented frames per second counted in the Present hook (includes generated frames). 0 = no data yet.
DLSS_API int __cdecl Fg_PresentedFps(void);
// Main thread. Fg_SetFrameLimit records the frame-rate ceiling in PRESENTED frames per second (0 = none) for the live
// chain; both calls return what the provider's SDK holds NOW (Fg.h FG_PACER_*, 0 = no live chain):
//   bit 0 (1) HELD        the cap is ACCEPTED by the provider's latency SDK (XeSS-FG: XeLL minimumIntervalUs, DLSS-G:
//                         Reflex frameLimitUs) and its sleep enforces it: only then the caller's own limiter goes off
//   bit 1 (2) GENERATING  the provider takes prepared frames: the caller's limiter, while it paces, caps rendered
//                         frames at ceiling / multiplier; without the bit nothing is generated and the ceiling is undivided
// The state changes on other threads (a quiescent point accepts or refuses a cap): poll Fg_PacerState every frame.
DLSS_API int __cdecl Fg_SetFrameLimit(unsigned presentedFps);
DLSS_API int __cdecl Fg_PacerState(void);
// Main thread, the very start of every frame while a chain is live (before Unity samples input). pace = 1 while frames
// are being fed to the chain: the latency SDK's sleep + SIMULATION_START as the frame PACER; returns the frame's pace
// id, 0 = this frame is not paced here (pace 0, no chain, FSR-FG, render-thread pacing). pace = 0: Unity's limiter
// paces, the provider only keeps its SDK's per-frame calls going with its own pacing off (DLSS-G: Reflex eOff, sleep
// and simulation markers still issued). Fg_SimEnd: after LateUpdate of the same frame (SIMULATION_END).
DLSS_API unsigned __cdecl Fg_FrameBegin(int pace);
DLSS_API void __cdecl Fg_SimEnd(void);
// Main thread. Frames the live chain has prepared so far (0 with no chain; restarts with every chain): the managed
// driver compares it with what it fed to notice a chain that takes frames and prepares none.
DLSS_API unsigned __cdecl Fg_PreparedCount(void);
// Main thread. 1 = the chain's last prepared frame carried a hud-less colour (the upscaler's output before Unity's
// HUD pass), 0 = it did not - the generator then interpolates the back buffer itself, with everything drawn after
// the upscale in it - -1 = this chain has prepared nothing yet.
DLSS_API int __cdecl Fg_Hudless(void);
// Test lever: 1 = every provider Prepare is treated as failed (nothing prepared, nothing generated).
DLSS_API void __cdecl Fg_TestFailPrepare(int on);
// Diagnostic A/B, main thread, takes effect on the next chain: 1 = sleep on the main thread (default), 0 = on the
// render thread inside the prepare event.
DLSS_API void __cdecl Fg_SetMainPacing(int on);
// One line of latency-SDK statistics of the live provider (static buffer, main thread), "" = none.
DLSS_API const char* __cdecl Fg_Latency(void);

// Main thread. Builds the FG chain: hook (if not yet), provider, shadow swapchain. Retry-safe: returns
// FG_ERR_NO_SWAPCHAIN until the hook has seen at least one Present and while a previous chain is still being
// destroyed, so the caller may call it per frame.
DLSS_API int __cdecl Fg_Init(int provider, unsigned multiplier, const wchar_t* dllDir);
// Main thread. Turns interpolation on/off without tearing the chain down.
DLSS_API void __cdecl Fg_SetEnabled(int on);
// Main thread. One rendered frame's inputs, in the conventions of Fg.h FgFrame (Direct3D, top-down image). All
// resources are ID3D12Resource*. `view`/`proj` are 16 floats, row-vector matrices (clip = v * view * proj) stored
// row-major, left-handed view space, reversed-Z clip, no jitter; `cam` is 12 floats: pos[3], up[3], right[3],
// forward[3], world space. fovY in radians. Returns the stored block: pass it as the `data` of this frame's
// DLSS_EV_FG_PREPARE (IssuePluginEventAndData), which is how the render thread pairs constants with frames.
DLSS_API void* __cdecl Fg_SetFrame(void* hudless, void* depth, void* mv,
                                  float jitterX, float jitterY, float mvScaleX, float mvScaleY,
                                  float cameraNear, float cameraFar, float cameraFovY,
                                  float dtMs, int reset,
                                  unsigned renderW, unsigned renderH, unsigned outW, unsigned outH,
                                  unsigned long long frameId,
                                  const float* view, const float* proj, const float* cam);
// FG_CAP_* mask of the ACTIVE provider on THIS GPU. 0 = no chain.
DLSS_API unsigned __cdecl Fg_Caps(void);
// FG_PROVIDER_* of the active chain.
DLSS_API int __cdecl Fg_Provider(void);
// One diagnostic line (static buffer, main thread only).
DLSS_API const char* __cdecl Fg_Status(void);
// Why the last Fg_Init failed, static text ("" when unknown / none): the picker's tooltip.
DLSS_API const char* __cdecl Fg_Reason(void);
// Main thread. Non-blocking teardown: detaches and destroys the chain if nobody is pinned and GPU/provider
// retirement is ready (returns 1); returns 0 while still pinned or retiring (Fg_Pump retries). Hook stays inert.
DLSS_API int __cdecl Fg_Shutdown(void);
// Main thread, every frame. The render/UI threads only DETACH a chain (resize, Present failure, window recreated);
// this destroys it. Returns 1 when nothing is left to destroy.
DLSS_API int __cdecl Fg_Pump(void);
// 1 while the chain exists. 0 once the shim detached it itself (ResizeBuffers, shadow Present failure):
// the managed side must drop `live`, keep pumping and call Fg_Init again.
DLSS_API int __cdecl Fg_Alive(void);
// Diagnostic. Arms a one-frame capture into `dir` (an existing folder): fgcap.txt = the constants the provider sent
// for the next prepared frame, fgcap.{depth,mv,hud,bb}.bin = the tagged resources and Unity's back buffer of the
// Present carrying that frame, raw rows in memory order. Returns 1 when armed. Fg_CaptureStatus: 0 idle, 1 armed,
// 2 constants noted, 3 written, -1 failed.
DLSS_API int __cdecl Fg_Capture(const wchar_t* dir);
DLSS_API int __cdecl Fg_CaptureStatus(void);

#ifdef __cplusplus
}

// Internal C++ accessors for Unity's D3D12 objects, cached on the render thread so main-thread callers never
// violate IUnityGraphicsD3D12v5's render-thread-only contract.
struct ID3D12Device;
struct ID3D12CommandQueue;
struct ID3D12Fence;
DLSS_API ID3D12Device* RfUnityD3D12Device();
DLSS_API ID3D12CommandQueue* RfUnityD3D12Queue();
DLSS_API ID3D12Fence* RfUnityD3D12FrameFence();
#endif
