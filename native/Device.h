// Device.h - the graphics-API seam. One IDevice implementation per backend (D3D11, D3D12);
// RenderforgeNative.cpp owns the ABI, the frame-slot ring and the render-event dispatch and knows
// nothing about D3D. All members are touched from the render thread except Init/GetOptimal/Shutdown.
#pragma once

#include <windows.h>
#include <atomic>
#include "nvsdk_ngx.h"
#include "RenderforgeNative.h"
#include "SceneStyle.h"
#include "Grade.h"

#ifndef RF_ATOMIC_DEFINED
#define RF_ATOMIC_DEFINED
// Acquire/release atomic scalar that keeps implicit reads/writes compatible with RenderforgeNative.cpp while
// preventing ternary-operator ambiguity (explicit constructor). Compiles to plain loads/stores on x86-64.
template <typename T>
struct RfAtomic
{
    std::atomic<T> v;
    RfAtomic() noexcept : v{} {}
    explicit RfAtomic(T x) noexcept : v(x) {}
    RfAtomic(const RfAtomic&) = delete;
    RfAtomic& operator=(const RfAtomic&) = delete;
    T load() const noexcept { return v.load(std::memory_order_acquire); }
    void store(T x) noexcept { v.store(x, std::memory_order_release); }
    operator T() const noexcept { return load(); }
    T operator=(T x) noexcept { store(x); return x; }
};
#endif

// Opt-in NGX disk logging (RENDERFORGE_NGX_LOG=1). Default OFF eliminates nvsdk_ngx.log startup disk I/O.
inline NVSDK_NGX_Logging_Level RfNgxLogLevel()
{
    char v[8] = {};
    DWORD n = GetEnvironmentVariableA("RENDERFORGE_NGX_LOG", v, sizeof(v));
    return (n > 0 && v[0] == '1') ? NVSDK_NGX_LOGGING_LEVEL_ON : NVSDK_NGX_LOGGING_LEVEL_OFF;
}

// NGX project identity, defined in RenderforgeNative.cpp, used by both backends.
extern const char kProjectId[];
extern const char kEngineVersion[];

// One per-frame parameter block. API-neutral: resources are opaque here and cast by the backend.
// Filled by Dlss_SetFrame on the main thread; the same address is handed to Unity as the event data.
struct FrameParams
{
    void* color;
    void* depth;
    void* mv;
    void* output;
    float jitterX, jitterY;
    float mvScaleX, mvScaleY;
    int   reset;
    float dtMs;
    unsigned renderW, renderH;
    float preExposure;
    float sharpness;      // 0..1, our own post pass; NGX InSharpness stays 0 (deprecated in SDK 310)
    int   lutPreset;      // DLSS_LUT_*; analytic color grade after reconstruction/sharpen
    float lutStrength;    // 0..1; zero or DLSS_LUT_OFF skips color grading
    float nearZ, farZ, fovY;   // camera near/far/vertical FOV (radians) from Dlss_SetCamera; FSR needs them, NGX does not
    SceneStyleParams style;   // cleared by SetFrame; filled by SetSceneStyle before the event is queued
    int colorVision;          // DLSS_CV_*; cleared by SetFrame, filled by SetColorVision before the event is queued
    GradeParams grade;        // Exposure/Levels/Brightness/Contrast/Clarity/Vibrance/Saturation; zero = Off (SetFrame's memset), filled by SetGrade
    int biasMaskMode;         // DIAG (Dlss_SetBiasMaskMode): 0 = no bias mask bound, 1 = bound all-zero, 2 = bound all-one. D3D11 only.
    int passthrough;          // Dlss_Passthrough latched by Dlss_SetFrame: the render thread evaluates THIS frame's mode even if
                              // the main thread flips the global (BeginRelease) while this slot's event is still queued
};

// Feature-creation parameters, stored by Dlss_SetCreateParams and consumed by DLSS_EV_CREATE.
struct CreateParams
{
    unsigned w, h, outW, outH;
    int quality;      // DLSS_Q_*
    int ngxFlags;     // already translated to NVSDK_NGX_DLSS_Feature_Flags
    int rawFlags;     // the untranslated DLSS_F_* bitmask, for providers that map them differently (FSR, XeSS)
    unsigned preset;  // NGX render preset for EVERY quality mode (Dlss_SetDlssPreset); 0 = the per-mode defaults in SetPresetHints
    bool SrgbViews() const { return (rawFlags & DLSS_F_SRGB_VIEWS) != 0; }   // D3D12Owned.h Typed(): colour-in twin sRGB
};

struct OwnedSet12;   // D3D12Owned.h: the shim-owned twins a D3D12 backend fills every Evaluate
struct D3D12Ring;    // D3D12Ring.h: the backend's command-list ring, which also holds its GPU/CPU timings

struct IDevice
{
    RfAtomic<NVSDK_NGX_Result> lastCreate;
    RfAtomic<NVSDK_NGX_Result> lastEval;
    RfAtomic<int> lastError;      // NVSDK_NGX_Result, or one of the DLSS_ERR_* negatives
    RfAtomic<int> sharpener;      // DLSS_SHARPEN_*
    RfAtomic<int> sharpenDead;    // sharpen setup failed once -> pass skipped for good
    int initCode;                 // DLSS_OK / DLSS_ERR_* of the first NGX init; Init() replays it once NGX is up
    // Feature/context teardown runs on the render thread (DLSS_EV_RELEASE) AND on the main thread (Shutdown on a
    // live provider switch, plugin unload). Only one of them may enter the vendor Destroy: a second caller while
    // the first is inside it returns at once (double ffxDestroyContext = access violation, 2026-09-03).
    volatile LONG destroying;

    IDevice() : lastCreate((NVSDK_NGX_Result)0), lastEval((NVSDK_NGX_Result)0), lastError(0), sharpener(0), sharpenDead(0), initCode(0), destroying(0) {}
    virtual ~IDevice() {}
    bool BeginDestroy() { return InterlockedCompareExchange(&destroying, 1, 0) == 0; }
    void EndDestroy()   { InterlockedExchange(&destroying, 0); }

    virtual int  Api() const = 0;                       // 11 or 12
    virtual int  Init(void* nativeResource, const wchar_t* dllDir, const wchar_t* logDir) = 0;   // DLSS_OK / DLSS_ERR_*
    virtual NVSDK_NGX_Result GetOptimal(unsigned outW, unsigned outH, int quality,
                                        unsigned* renderW, unsigned* renderH,
                                        unsigned* minW, unsigned* minH,
                                        unsigned* maxW, unsigned* maxH) = 0;
    virtual void Create(const CreateParams& cp) = 0;                    // render thread
    virtual void Evaluate(const FrameParams& fp, bool passthrough) = 0; // render thread
    virtual bool ReleaseFeature() = 0;                                  // render thread
    virtual bool Shutdown() = 0;                                        // main thread, render idle
    virtual bool FeatureAlive() const = 0;
    // Can this backend still run the post pass after a failed Init? True only when the D3D device survived.
    // NGX backends override it; FSR/XeSS release the device on every failure path they have, so they never do.
    virtual bool PostAlive() const { return false; }
    // Writes the provider's version string into buf (NUL-terminated, at most cap bytes). Returns bytes written.
    // Default: nothing - the NGX backends report their runtime version on the managed side from nvngx_dlss.dll.
    virtual int ProviderVersion(char* buf, int cap) { (void)buf; (void)cap; return 0; }
    // D3D12 backends: the owned twins (depth/mv at render res, out = hud-less at output res) the last Evaluate
    // filled, all resting in COMMON. The FG providers read these instead of Unity's RTs (D3D12Owned.h contract).
    virtual const OwnedSet12* Owned12() const { return NULL; }
    // D3D12 backends: the ring whose copyInMs/evalMs/copyOutMs/ringWaitMs Dlss_Timings reports.
    virtual const D3D12Ring* Ring12() const { return NULL; }
};

// Return the singleton backend if `nativeResource` belongs to that API, else NULL. No allocation.
IDevice* MakeDevice11(void* nativeResource);
IDevice* MakeDevice12(void* nativeResource);
// FSR (FidelityFX ffx-api, D3D12 only). NULL when the resource is not a D3D12 one.
IDevice* MakeFsr12(void* nativeResource);
// XeSS (Intel libxess.dll, D3D12 only, cross-vendor DP4a / Intel XMX). NULL when the resource is not a D3D12 one.
IDevice* MakeXess12(void* nativeResource);

// Shared translation helpers (defined in RenderforgeNative.cpp).
NVSDK_NGX_PerfQuality_Value ToNgxQuality(int quality);
void SetPresetHints(NVSDK_NGX_Parameter* params, unsigned preset);

// DEV ONLY. RENDERFORGE_FAKE_INIT injects an NGX failure with the device already acquired - the post-only path
// without a non-NVIDIA GPU. It never short-circuits the handler it is testing, and it never CALLS the NGX entry
// point whose answer it is faking (no context to leak, no query whose result is bent after the fact):
//   2 = *_Init_with_ProjectID is not called at all; r = NVSDK_NGX_Result_FAIL_PlatformError instead, so the
//       PRODUCTION failure branch (the one that must keep the device) runs unchanged. Lands on every GPU.
//   3 = skip the SuperSampling_Available query, leaving available = 0; 4 = skip the NeedsUpdatedDriver query and
//       set needsDriver = 1 - i.e. the real capability branches. Both need NGX to have come up, so they are
//       NVIDIA-only; elsewhere the real handler answers 2 first.
// 0 = off. Read once, cached.
int RfFakeInitCode();
