// RenderforgeNative.cpp - the flat C ABI, the frame-slot ring and the Unity render-event dispatch.
// All D3D lives behind IDevice (Device11.cpp / Device12.cpp). No threads of our own, no exceptions.
#include "RenderforgeNative.h"    // DLSSNATIVE_EXPORTS comes from CMake (target-wide, every TU sees dllexport)
#include "Device.h"

#include <string.h>
#include <stdio.h>

#include "nvsdk_ngx.h"
#include "nvsdk_ngx_helpers.h"
#include "unity/IUnityInterface.h"
#include "unity/IUnityGraphics.h"
#include <d3d12.h>
#include "unity/IUnityGraphicsD3D12.h"
#include "D3D12Debug.h"
#include "D3D12Ring.h"
#include "Fg.h"

const char kProjectId[] = "b7a3f2c4-6d1e-4a8b-9c0f-2e5d7a9b1c3d";
const char kEngineVersion[] = "2019.4.31";

// ---------------------------------------------------------------- Unity plugin interface

IUnityGraphicsD3D12v5* g_unityD3D12 = NULL;    // read by Device12.cpp
static IUnityInterfaces* g_unityIfaces = NULL;
static IUnityGraphics* g_unityGfx = NULL;
static int g_unityLoaded = 0;

// Cached Unity D3D12 objects, published atomically on the render thread (and in Dlss_TestSetUnityD3D12 for probes)
// so main-thread callers (Fg_Init, FgHostInit, WaitSlot) never invoke IUnityGraphicsD3D12v5 off the render thread.
static ID3D12Device* volatile g_unityDevice = NULL;
static ID3D12CommandQueue* volatile g_unityQueue = NULL;
static ID3D12Fence* volatile g_unityFrameFence = NULL;

static void CacheUnityD3D12(IUnityGraphicsD3D12v5* u)
{
    ID3D12Device* dev = u ? u->GetDevice() : NULL;
    ID3D12CommandQueue* q = u ? u->GetCommandQueue() : NULL;
    ID3D12Fence* f = u ? u->GetFrameFence() : NULL;
    InterlockedExchangePointer((PVOID volatile*)&g_unityDevice, dev);
    InterlockedExchangePointer((PVOID volatile*)&g_unityQueue, q);
    InterlockedExchangePointer((PVOID volatile*)&g_unityFrameFence, f);
}

ID3D12Device* RfUnityD3D12Device()
{
    return (ID3D12Device*)InterlockedCompareExchangePointer((PVOID volatile*)&g_unityDevice, NULL, NULL);
}

ID3D12CommandQueue* RfUnityD3D12Queue()
{
    return (ID3D12CommandQueue*)InterlockedCompareExchangePointer((PVOID volatile*)&g_unityQueue, NULL, NULL);
}

ID3D12Fence* RfUnityD3D12FrameFence()
{
    return (ID3D12Fence*)InterlockedCompareExchangePointer((PVOID volatile*)&g_unityFrameFence, NULL, NULL);
}

static bool ShutdownBackend(void);
static bool ShutdownBackendSync(DWORD waitMs);
static volatile LONG g_devStale = 0;   // 1 = device shutdown timed out with a retained old backend; never reuse it

static void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType eventType)
{
    if (eventType == kUnityGfxDeviceEventInitialize) {
        if (g_unityIfaces && g_unityGfx && g_unityGfx->GetRenderer() == kUnityGfxRendererD3D12) {
            g_unityD3D12 = g_unityIfaces->Get<IUnityGraphicsD3D12v5>();
            CacheUnityD3D12(g_unityD3D12);
        }
    } else if (eventType == kUnityGfxDeviceEventShutdown) {
        // Unity's render thread, no frame in flight: everything bound to the retiring device (FG chain, upscaler
        // backend) goes BEFORE the interface is dropped, otherwise a later Init/Shutdown would touch a dead device.
        // The one place a vendor Destroy runs off the main thread - the hook cannot be active here.
        const ULONGLONG until = GetTickCount64() + 2000;
        FgHostShutdownSync(2000);
        FgHostWatchdogStop();                          // it probes this device's queue: joined before the device goes (restarted by the next chain)
        FgHookResetDevice();                           // drop old device/swapchain latch so FG recovers if Unity recreates the device
        const ULONGLONG now = GetTickCount64();
        ShutdownBackendSync(now < until ? (DWORD)(until - now) : 0);
        CacheUnityD3D12(NULL);
        g_unityD3D12 = NULL;
    }
}

void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* unityInterfaces)
{
    g_unityIfaces = unityInterfaces;
    g_unityLoaded = 1;
    if (!unityInterfaces) { RfDbg::EarlyEnable(NULL); return; }
    g_unityGfx = unityInterfaces->Get<IUnityGraphics>();
    if (g_unityGfx) g_unityGfx->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
    // The device already exists when a plugin is loaded late, so the Initialize event is never delivered.
    OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
    // A non-NULL device here means Unity created it before we were loaded: EarlyEnable must NOT enable the debug
    // layer (that removes the live device) and the layer can only come from Unity's own -force-d3d12-debug switch.
    ID3D12Device* existing = RfUnityD3D12Device();
    RfDbg::EarlyEnable(existing);
    RfDbg::Log("UnityPluginLoad: renderer=%d unityD3D12=%p device=%p",
               g_unityGfx ? (int)g_unityGfx->GetRenderer() : -1, (void*)g_unityD3D12, (void*)existing);
}

// Main thread, app quit. Unity never FreeLibrary's a native plugin (Native.EnsureStaged relies on the mapped DLL
// staying locked until the process ends), but nothing of ours may keep running into a torn-down engine: the chain
// and providers go, the vtable slots we still own are restored, the window subclass and class are removed, and
// only then does Unity stop telling us about the device.
void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload(void)
{
    const ULONGLONG until = GetTickCount64() + 2000;
    FgHostShutdownSync(2000);
    FgHostWatchdogStop();
    const ULONGLONG now = GetTickCount64();
    ShutdownBackendSync(now < until ? (DWORD)(until - now) : 0);
    FgHookRemove();
    FgWndUnload();
    if (g_unityGfx) g_unityGfx->UnregisterDeviceEventCallback(OnGraphicsDeviceEvent);
    g_unityGfx = NULL; g_unityIfaces = NULL; CacheUnityD3D12(NULL); g_unityD3D12 = NULL; g_unityLoaded = 0;
}

// Render-thread acknowledgement: 0 queued, -1 retained/pending, 1 fully retired.
static volatile LONG g_releaseResult = 1;

// ---------------------------------------------------------------- shared state

static struct {
    int initCode;
    IDevice* dev;
    CreateParams create;
    // Ring of per-frame blocks: the main thread fills slot N while the render thread may still read N-1..N-3.
    FrameParams slots[4];
    unsigned slotIdx;
    FrameParams* lastSlot;
    int passthrough;                    // Dlss_Passthrough; latched into each slot by Dlss_SetFrame, never read by the render thread
    int provider;                       // DLSS_PROVIDER_*, latched by Dlss_Init
    int wantProvider;                   // what Dlss_SetProvider asked for
    int providerCode;                   // what the backend's Init() really returned (retained under POST_ONLY)
    float nearZ, farZ, fovY;            // Dlss_SetCamera cache, copied into every slot
    int biasMaskMode;                   // Dlss_SetBiasMaskMode cache (DIAG), copied into every slot
    unsigned dlssPreset;                // Dlss_SetDlssPreset cache, copied into S.create by Dlss_SetCreateParams
    FrameParams paired;                 // render thread ONLY: the previous evaluate's block (PairD3D12); cleared by the
    int havePaired;                     // CREATE / RELEASE events, so a new generation never pairs with the one before it
} S = { DLSS_ERR_NO_DEVICE, NULL, {}, {}, 0u, NULL, 0, DLSS_PROVIDER_DLSS, DLSS_PROVIDER_DLSS, 0, 0.1f, 1000.0f, 1.0471976f, 0, 0u, {}, 0 };

static bool ShutdownBackend(void)
{
    if (!FgHostRetired()) return false;
    if (S.dev && !S.dev->Shutdown()) return false;
    S.dev = NULL;
    S.lastSlot = NULL;
    S.initCode = DLSS_ERR_NO_DEVICE;
    S.providerCode = 0;
    InterlockedExchange(&g_devStale, 0);
    return true;
}

static bool ShutdownBackendSync(DWORD waitMs)
{
    const ULONGLONG until = waitMs ? GetTickCount64() + waitMs : 0;
    for (;;) {
        if (!FgHostRetired()) {
            const ULONGLONG now = GetTickCount64();
            const DWORD rem = waitMs && now < until ? (DWORD)(until - now) : 0;
            FgHostShutdownSync(rem);
        }
        if (ShutdownBackend()) return true;
        if (!waitMs || GetTickCount64() >= until) {
            InterlockedExchange(&g_devStale, 1);
            S.initCode = DLSS_ERR_INIT_FAILED;
            return false;
        }
        Sleep(5);
    }
}

NVSDK_NGX_PerfQuality_Value ToNgxQuality(int q)
{
    switch (q) {
    case DLSS_Q_DLAA:              return NVSDK_NGX_PerfQuality_Value_DLAA;
    case DLSS_Q_BALANCED:          return NVSDK_NGX_PerfQuality_Value_Balanced;
    case DLSS_Q_PERFORMANCE:       return NVSDK_NGX_PerfQuality_Value_MaxPerf;
    case DLSS_Q_ULTRA_PERFORMANCE: return NVSDK_NGX_PerfQuality_Value_UltraPerformance;
    default:                       return NVSDK_NGX_PerfQuality_Value_MaxQuality;
    }
}

int RfFakeInitCode()
{
    static int cached = -1;
    if (cached < 0) {
        char v[8] = {};
        DWORD n = GetEnvironmentVariableA("RENDERFORGE_FAKE_INIT", v, sizeof(v));
        cached = (n == 1 && v[0] >= '2' && v[0] <= '4') ? v[0] - '0' : 0;
    }
    return cached;
}

// Presets the SDK 310.9 header still lists as usable (nvsdk_ngx_defs.h:70-88; guide 3.12: A-D removed in 310.6,
// E/F = CNN, deprecated but present; G-I/N/O revert to default). Anything else maps to 0 = our per-mode defaults.
static bool ValidDlssPreset(unsigned p)
{
    return p == NVSDK_NGX_DLSS_Hint_Render_Preset_E || p == NVSDK_NGX_DLSS_Hint_Render_Preset_F
        || (p >= NVSDK_NGX_DLSS_Hint_Render_Preset_J && p <= NVSDK_NGX_DLSS_Hint_Render_Preset_M);
}

// Render preset hints. preset 0: K (transformer) for DLAA/Q/B, M for Perf, L for UltraPerf (header defaults per
// mode). Otherwise the chosen preset for every mode (Dlss_SetDlssPreset). Read by NGX at feature creation only.
void SetPresetHints(NVSDK_NGX_Parameter* params, unsigned preset)
{
    const bool pin = ValidDlssPreset(preset);
    const unsigned qb = pin ? preset : (unsigned)NVSDK_NGX_DLSS_Hint_Render_Preset_K;
    NVSDK_NGX_Parameter_SetUI(params, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_DLAA, qb);
    NVSDK_NGX_Parameter_SetUI(params, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Quality, qb);
    NVSDK_NGX_Parameter_SetUI(params, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Balanced, qb);
    NVSDK_NGX_Parameter_SetUI(params, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Performance, pin ? preset : (unsigned)NVSDK_NGX_DLSS_Hint_Render_Preset_M);
    NVSDK_NGX_Parameter_SetUI(params, NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraPerformance, pin ? preset : (unsigned)NVSDK_NGX_DLSS_Hint_Render_Preset_L);
}

// ---------------------------------------------------------------- exports

int __cdecl Dlss_Init(void* anyNativeResource, const wchar_t* dllDir, const wchar_t* logDir)
{
    if (InterlockedCompareExchange(&g_devStale, 0, 0)) {
        if (!ShutdownBackendSync(0)) return S.initCode = DLSS_ERR_INIT_FAILED;
    }
    if (S.dev && (S.initCode == DLSS_OK || S.initCode == DLSS_OK_POST_ONLY)) return S.initCode;
    if (!anyNativeResource) return S.initCode = DLSS_ERR_NO_DEVICE;

    IDevice* d = NULL;
    if (S.wantProvider == DLSS_PROVIDER_FSR) {
        d = MakeFsr12(anyNativeResource);                  // D3D12 only; NULL on a D3D11 resource
        if (!d) return S.initCode = DLSS_ERR_PROVIDER_UNSUPPORTED;
        S.provider = DLSS_PROVIDER_FSR;
    } else if (S.wantProvider == DLSS_PROVIDER_XESS) {
        d = MakeXess12(anyNativeResource);                 // D3D12 only; NULL on a D3D11 resource
        if (!d) return S.initCode = DLSS_ERR_PROVIDER_UNSUPPORTED;
        S.provider = DLSS_PROVIDER_XESS;
    } else {
        d = MakeDevice11(anyNativeResource);
        if (!d) d = MakeDevice12(anyNativeResource);
        if (!d) return S.initCode = DLSS_ERR_NO_DEVICE;
        S.provider = DLSS_PROVIDER_DLSS;
    }

    S.dev = d;                       // kept even on failure so Dlss_Api()/Dlss_Status() still answer
    S.providerCode = d->Init(anyNativeResource, dllDir, logDir);
    // A dead upscaler with a live device is still a working post pass (Sharpen.cpp needs no NGX): report
    // POST_ONLY and keep the real code for the picker's reason text.
    if ((S.providerCode == DLSS_ERR_INIT_FAILED || S.providerCode == DLSS_ERR_NOT_AVAILABLE
         || S.providerCode == DLSS_ERR_NEEDS_DRIVER) && d->PostAlive())
        return S.initCode = DLSS_OK_POST_ONLY;
    return S.initCode = S.providerCode;
}

int __cdecl Dlss_GetOptimal(unsigned outW, unsigned outH, int quality,
                            unsigned* renderW, unsigned* renderH,
                            unsigned* minW, unsigned* minH, unsigned* maxW, unsigned* maxH)
{
    if (!S.dev || InterlockedCompareExchange(&g_devStale, 0, 0)) return NVSDK_NGX_Result_FAIL_NotInitialized;
    return S.dev->GetOptimal(outW, outH, quality, renderW, renderH, minW, minH, maxW, maxH);
}

void __cdecl Dlss_SetCreateParams(unsigned w, unsigned h, unsigned outW, unsigned outH, int quality, int flags)
{
    memset(&S.create, 0, sizeof(S.create));
    S.create.w = w; S.create.h = h; S.create.outW = outW; S.create.outH = outH;
    S.create.quality = quality;
    S.create.rawFlags = flags;
    S.create.preset = S.dlssPreset;
    int f = 0;
    // DLSS Programming Guide §3.1.2 forbids linear input in LDR (NGX quantizes LDR to 8-bit). Map DLSS_F_HDR
    // (linear FP16 D3D12HalfColor) to IsHDR | AutoExposure so NGX preserves full FP16 dynamic range with its
    // own exposure estimation (pInExposureTexture = NULL, InPreExposure = 1.0f).
    if (flags & DLSS_F_HDR)            f |= NVSDK_NGX_DLSS_Feature_Flags_IsHDR | NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
    if (flags & DLSS_F_DEPTH_INVERTED) f |= NVSDK_NGX_DLSS_Feature_Flags_DepthInverted;
    if (flags & DLSS_F_MV_LOW_RES)     f |= NVSDK_NGX_DLSS_Feature_Flags_MVLowRes;
    if (flags & DLSS_F_MV_JITTERED)    f |= NVSDK_NGX_DLSS_Feature_Flags_MVJittered;
    if (flags & DLSS_F_AUTO_EXPOSURE)  f |= NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
    S.create.ngxFlags = f;
}

// D3D12 frame pairing. A list handed to IUnityGraphicsD3D12v5::ExecuteCommandList runs on the GPU BEFORE Unity's own
// still-open command list of the same frame (v5 has no way to flush it), so the colour / depth / motion vectors our
// list copies out of Unity's RTs at frame N's evaluate event are the ones Unity rendered in frame N-1. Measured
// 2026-10-12 (docs\DESIGN.md "D3D12 frame pairing"): under camera motion outRT of a passthrough copy trails colorRT
// read back in the same frame by one frame of motion, and reporting frame N-1's jitter lifted the converged match
// with a native reference from 0.855 to 0.937 (DLSS), 0.773 to 0.919 (XeSS), 0.789 to 0.944 (FSR). So every value
// that DESCRIBES the rendered frame (jitter, reset, frame time, camera) comes from the previous event's block; what
// is applied to the output (sharpness, LUT, style, grade, colour vision) and the resources stay this frame's.
// The first evaluate on a new colour RT has nothing behind it: Unity has not rendered into the RT yet, so it is a
// reset, and the driver's own first-frame reset arrives with the first real frame one event later.
static FrameParams PairD3D12(const FrameParams& cur)
{
    FrameParams q = cur;
    if (S.havePaired && S.paired.color == cur.color && S.paired.renderW == cur.renderW && S.paired.renderH == cur.renderH) {
        q.jitterX = S.paired.jitterX; q.jitterY = S.paired.jitterY;
        q.reset = S.paired.reset; q.dtMs = S.paired.dtMs; q.preExposure = S.paired.preExposure;
        q.nearZ = S.paired.nearZ; q.farZ = S.paired.farZ; q.fovY = S.paired.fovY;
    } else {
        q.reset = 1;
    }
    S.paired = cur; S.havePaired = 1;
    return q;
}

void* __cdecl Dlss_GetFrameSlot(void)
{
    return &S.slots[S.slotIdx++ & 3u];
}

void __cdecl Dlss_SetFrame(void* slot, void* color, void* depth, void* mv, void* output,
                           float jitterX, float jitterY, float mvScaleX, float mvScaleY,
                           int reset, float dtMs, unsigned renderW, unsigned renderH,
                           float preExposure, float sharpness, int lutPreset, float lutStrength)
{
    FrameParams* p = (FrameParams*)slot;
    if (!p) return;
    S.lastSlot = p;
    memset(p, 0, sizeof(*p));
    p->color = color; p->depth = depth; p->mv = mv; p->output = output;
    p->jitterX = jitterX; p->jitterY = jitterY;
    p->mvScaleX = mvScaleX; p->mvScaleY = mvScaleY;
    p->reset = reset;
    p->dtMs = dtMs;
    p->renderW = renderW; p->renderH = renderH;
    p->preExposure = preExposure;
    p->sharpness = sharpness < 0 ? 0 : sharpness > 1 ? 1 : sharpness;
    p->lutPreset = (lutPreset >= DLSS_LUT_REALISTIC_DESATURATED && lutPreset <= DLSS_LUT_VINTAGE_SEPIA) ? lutPreset : DLSS_LUT_OFF;
    p->lutStrength = lutStrength > 0 ? (lutStrength < 1 ? lutStrength : 1) : 0;   // NaN also disables the pass
    p->nearZ = S.nearZ; p->farZ = S.farZ; p->fovY = S.fovY;
    p->biasMaskMode = S.biasMaskMode;
    p->passthrough = S.passthrough;   // per-frame snapshot: Dlss_Passthrough may change before the render thread runs this slot
    // p->grade: all-zero from the memset above = Off (GradeParams encodes every knob so that zero is off).
}

void __cdecl Dlss_SetSceneStyle(void* slot, int mode, float strength, int pixelSize)
{
    FrameParams* p = (FrameParams*)slot;
    if (!p) return;
    p->style.mode = mode >= 1 && mode <= 2 ? (unsigned)mode : 0;
    p->style.strength = strength > 0 ? (strength < 1 ? strength : 1) : 0; // NaN disables
    p->style.pixelSize = pixelSize < 2 ? 2 : pixelSize > 16 ? 16 : (unsigned)pixelSize;
}

void __cdecl Dlss_SetColorVision(void* slot, int mode)
{
    FrameParams* p = (FrameParams*)slot;
    if (!p) return;
    p->colorVision = (mode >= DLSS_CV_DEUTERANOPIA && mode <= DLSS_CV_TRITANOPIA) ? mode : DLSS_CV_OFF;
}

void __cdecl Dlss_SetGrade(void* slot, float black, float white, float contrast, float clarity,
                           float exposure, float brightness, float saturation, float vibrance)
{
    FrameParams* p = (FrameParams*)slot;
    if (!p) return;
    GradeParams g;   // defaults = Off (all zero); every comparison below is false for NaN, so NaN keeps the default
    if (black > 0.0f)    g.black = black < 40.0f / 255.0f ? black : 40.0f / 255.0f;
    if (white < 1.0f)    g.whiteDrop = 1.0f - (white > 215.0f / 255.0f ? white : 215.0f / 255.0f);
    if (contrast >= 0.5f && contrast <= 1.5f) g.contrastDelta = contrast - 1.0f;
    if (clarity > 0.0f)  g.clarity = clarity < 1.0f ? clarity : 1.0f;
    if (exposure >= -4.0f && exposure <= 4.0f)     g.exposure = exposure;
    if (brightness >= -1.0f && brightness <= 1.0f) g.brightness = brightness;
    if (saturation >= 0.0f && saturation <= 2.0f)  g.saturationDelta = saturation - 1.0f;
    if (vibrance >= -1.0f && vibrance <= 1.0f)     g.vibrance = vibrance;
    p->grade = g;
}

static void __stdcall OnRenderEventAndData(int eventId, void* data)
{
    if (g_unityD3D12 && (!RfUnityD3D12Device() || !RfUnityD3D12Queue() || !RfUnityD3D12FrameFence()))
        CacheUnityD3D12(g_unityD3D12);
    if (!S.dev)
    {
        if (eventId == DLSS_EV_RELEASE) InterlockedExchange(&g_releaseResult, FgHostRetired() ? 1 : -1);
        return;
    }
    // Always honour DLSS_EV_RELEASE even under RENDERFORGE_D3D12_NOEVENTS=1 so DlssDriver.TryRetire never hangs.
    if (eventId == DLSS_EV_RELEASE) {
        S.havePaired = 0;
        InterlockedExchange(&g_releaseResult, FgHostRetired() && S.dev->ReleaseFeature() ? 1 : -1);
        return;
    }
    if (RfDbg::NoEvents()) return;   // RENDERFORGE_D3D12_NOEVENTS=1: managed side runs, no GPU work of ours
    if (InterlockedCompareExchange(&g_devStale, 0, 0)) return;
    switch (eventId) {
    case DLSS_EV_CREATE:
        S.havePaired = 0;
        S.dev->Create(S.create);
        break;
    case DLSS_EV_EVALUATE: {
        FrameParams* p = (FrameParams*)data;
        if (!p) p = S.lastSlot;
        if (!p) { S.dev->lastEval = NVSDK_NGX_Result_FAIL_MissingInput; S.dev->lastError = (int)S.dev->lastEval; break; }
        if (S.dev->Api() == 12) { FrameParams q = PairD3D12(*p); S.dev->Evaluate(q, q.passthrough != 0); }
        else S.dev->Evaluate(*p, p->passthrough != 0);
        break;
    }
    case DLSS_EV_FG_PREPARE:
        FgHostPrepare((const FgFrame*)data);   // data = the block Fg_SetFrame returned for THIS frame (NULL: the latest)
        break;
    default:
        break;
    }
}

static void __stdcall OnRenderEvent(int eventId) { OnRenderEventAndData(eventId, NULL); }

void* __cdecl Dlss_GetRenderEventFunc(void)        { return (void*)&OnRenderEvent; }
void* __cdecl Dlss_GetRenderEventAndDataFunc(void) { return (void*)&OnRenderEventAndData; }

int __cdecl Dlss_Passthrough(int on) { int prev = S.passthrough; S.passthrough = on ? 1 : 0; return prev; }
int __cdecl Dlss_LastError(void)     { return S.dev ? S.dev->lastError : 0; }
int __cdecl Dlss_Sharpener(void)     { return S.dev ? (S.dev->sharpenDead ? DLSS_SHARPEN_FAILED : S.dev->sharpener.load()) : DLSS_SHARPEN_NONE; }
int __cdecl Dlss_Api(void)           { return S.dev ? S.dev->Api() : 0; }
int __cdecl Dlss_UnityIface(void)    { return (g_unityLoaded ? 1 : 0) | (g_unityD3D12 ? 2 : 0); }

// Probe-only hook: honoured only while no real UnityPluginLoad has happened, so inside the game it is a no-op.
void __cdecl Dlss_TestSetUnityD3D12(void* iface)
{
    if (!g_unityLoaded) {
        g_unityD3D12 = (IUnityGraphicsD3D12v5*)iface;
        CacheUnityD3D12(g_unityD3D12);
    }
}

void __cdecl Dlss_SetProvider(int provider)
{
    if (S.dev) return;                                     // latched at Dlss_Init; a later call is a no-op
    S.wantProvider = (provider == DLSS_PROVIDER_FSR || provider == DLSS_PROVIDER_XESS) ? provider : DLSS_PROVIDER_DLSS;
}

int __cdecl Dlss_Provider(void) { return S.dev ? S.provider : -1; }

// rf_build_stamp.h is written into the build dir by build-native.ps1 before every build; a tree configured by anything
// else (the gate's static analysis) has none and says so instead of failing to compile.
#if __has_include("rf_build_stamp.h")
#include "rf_build_stamp.h"
#else
#define RF_BUILD_STAMP "RFSTAMP|kind=native|unstamped|END"
#endif
const char* __cdecl Rf_BuildStamp(void) { return RF_BUILD_STAMP; }

int __cdecl Dlss_ProviderVersion(char* buf, int cap)
{
    if (!buf || cap <= 0) return 0;
    buf[0] = 0;
    if (!S.dev) return 0;
    return S.dev->ProviderVersion(buf, cap);
}

void __cdecl Dlss_SetCamera(float nearZ, float farZ, float fovYRadians)
{
    if (nearZ > 0.0f) S.nearZ = nearZ;
    if (farZ > 0.0f) S.farZ = farZ;
    if (fovYRadians > 0.0f) S.fovY = fovYRadians;
}

void __cdecl Dlss_SetDlssPreset(int ngxPreset)
{
    S.dlssPreset = ValidDlssPreset((unsigned)ngxPreset) ? (unsigned)ngxPreset : 0u;
}

int __cdecl Dlss_DlssPreset(void) { return (int)S.create.preset; }

void __cdecl Dlss_SetBiasMaskMode(int mode)
{
    S.biasMaskMode = (mode == 1 || mode == 2) ? mode : 0;
}

int __cdecl Dlss_Status(int* lastCreateResult, int* lastEvalResult, int* featureAlive)
{
    if (lastCreateResult) *lastCreateResult = S.dev ? (int)S.dev->lastCreate : 0;
    if (lastEvalResult)   *lastEvalResult   = S.dev ? (int)S.dev->lastEval : 0;
    if (featureAlive)     *featureAlive     = (S.dev && S.dev->FeatureAlive()) ? 1 : 0;
    return S.initCode;
}

int __cdecl Dlss_PostOnlyReason(void) { return S.initCode == DLSS_OK_POST_ONLY ? S.providerCode : 0; }

void __cdecl Dlss_Timings(float* copyInMs, float* evalMs, float* copyOutMs, float* ringWaitMs)
{
    const D3D12Ring* r = S.dev ? S.dev->Ring12() : NULL;
    if (copyInMs)   *copyInMs   = r ? r->copyInMs.load()   : 0.0f;
    if (evalMs)     *evalMs     = r ? r->evalMs.load()     : 0.0f;
    if (copyOutMs)  *copyOutMs  = r ? r->copyOutMs.load()  : 0.0f;
    if (ringWaitMs) *ringWaitMs = r ? r->ringWaitMs.load() : 0.0f;
}

const char* __cdecl Dlss_ResultString(int ngxResult)
{
    static char buf[256];
    const wchar_t* w = GetNGXResultAsString((NVSDK_NGX_Result)ngxResult);
    if (!w) return "NVSDK_NGX_Result_Unknown";
    size_t n = 0;
    wcstombs_s(&n, buf, sizeof(buf), w, _TRUNCATE);
    return buf;
}

int __cdecl Dlss_ReleaseNow(void) { return FgHostRetired() && (!S.dev || S.dev->ReleaseFeature()) ? 1 : 0; }
void __cdecl Dlss_BeginRelease(void) { InterlockedExchange(&g_releaseResult, 0); }
int __cdecl Dlss_ReleaseStatus(void) { return (int)InterlockedCompareExchange(&g_releaseResult, 0, 0); }

// ---------------------------------------------------------------- frame generation (Phase 5)

int __cdecl Fg_PresentedFps(void) { return FgPresentedFps(); }
int __cdecl Fg_SetFrameLimit(unsigned presentedFps) { return FgHostSetFrameLimit(presentedFps); }
int __cdecl Fg_PacerState(void) { return FgHostPacerState(); }
unsigned __cdecl Fg_FrameBegin(int pace) { return FgHostFrameBegin(pace); }
void __cdecl Fg_SimEnd(void) { FgHostSimEnd(); }
unsigned __cdecl Fg_PreparedCount(void) { return FgHostPreparedCount(); }
int __cdecl Fg_Hudless(void) { return FgHostHudless(); }
void __cdecl Fg_TestFailPrepare(int on) { FgHostTestFailPrepare(on); }
void __cdecl Fg_SetMainPacing(int on) { FgSetMainPacing(on != 0); }
const char* __cdecl Fg_Latency(void) { return FgHostLatency(); }

int __cdecl Fg_Init(int provider, unsigned multiplier, const wchar_t* dllDir)
{
    if (!S.dev || InterlockedCompareExchange(&g_devStale, 0, 0) || S.dev->Api() != 12 || !g_unityD3D12) return FG_ERR_NOT_D3D12;
    ID3D12CommandQueue* q = RfUnityD3D12Queue();
    if (!q) return FG_ERR_NO_HOOK;
    FgLogInit(dllDir);
    if (!FgHookInstall(q)) return FG_ERR_NO_HOOK;
    return FgHostInit(provider, multiplier, dllDir);
}

void __cdecl Fg_SetEnabled(int on) { FgHostSetEnabled(on); }

void* __cdecl Fg_SetFrame(void* hudless, void* depth, void* mv,
                         float jitterX, float jitterY, float mvScaleX, float mvScaleY,
                         float cameraNear, float cameraFar, float cameraFovY,
                         float dtMs, int reset,
                         unsigned renderW, unsigned renderH, unsigned outW, unsigned outH,
                         unsigned long long frameId,
                         const float* view, const float* proj, const float* cam)
{
    FgFrame f;
    memset(&f, 0, sizeof(f));
    f.hudless = (ID3D12Resource*)hudless;
    f.depth   = (ID3D12Resource*)depth;
    f.mv      = (ID3D12Resource*)mv;
    f.jitterX = jitterX; f.jitterY = jitterY;
    f.mvScaleX = mvScaleX; f.mvScaleY = mvScaleY;
    f.cameraNear = cameraNear; f.cameraFar = cameraFar; f.cameraFovY = cameraFovY;
    f.dtMs = dtMs; f.reset = reset;
    f.renderW = renderW; f.renderH = renderH; f.outW = outW; f.outH = outH;
    f.frameId = frameId;
    if (view) memcpy(f.view, view, sizeof(f.view));
    if (proj) memcpy(f.proj, proj, sizeof(f.proj));
    if (cam) {
        memcpy(f.camPos,   cam + 0, sizeof(f.camPos));
        memcpy(f.camUp,    cam + 3, sizeof(f.camUp));
        memcpy(f.camRight, cam + 6, sizeof(f.camRight));
        memcpy(f.camFwd,   cam + 9, sizeof(f.camFwd));
    }
    return (void*)FgHostSetFrame(f);
}

const OwnedSet12* FgOwned12(void) { return S.dev ? S.dev->Owned12() : NULL; }

unsigned __cdecl Fg_Caps(void) { return FgHostCaps(); }
int __cdecl Fg_Provider(void) { return FgHostProvider(); }
const char* __cdecl Fg_Status(void) { return FgHostStatus(); }
const char* __cdecl Fg_Reason(void) { return FgHostReason(); }
int __cdecl Fg_Shutdown(void) { return FgHostShutdown(); }
int __cdecl Fg_Pump(void) { return FgHostPump(); }
int __cdecl Fg_Alive(void) { return FgHostAlive(); }
int __cdecl Fg_Capture(const wchar_t* dir) { return FgHostCapture(dir); }
int __cdecl Fg_CaptureStatus(void) { return FgHostCaptureStatus(); }

// The vtable patch stays until UnityPluginUnload: Unity keeps presenting after Dlss_Shutdown, and the
// hook is inert once the host has no provider.
int __cdecl Dlss_Shutdown(void)
{
    if (!FgHostShutdown()) return 0;
    return ShutdownBackend() ? 1 : 0;
}
