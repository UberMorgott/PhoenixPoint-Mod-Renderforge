// dlss_probe.cpp - offline check of RenderforgeNative.dll: init -> optimal -> create -> 3x evaluate -> passthrough -> release.
// Usage: dlss_probe.exe <dir with nvngx_dlss.dll / amd_fidelityfx_*.dll / libxess.dll> [--d3d12] [--fsr|--xess] [--fake=2|3|4].
// Exit 0 only if every result succeeded; 1 = a call failed, 2 = usage, 3 = that provider cannot run on this GPU/driver
// (build warning, not an error) - for the DLSS runs that includes a DLSS_OK_POST_ONLY init (NGX refused, device kept).
// --fake=N sets RENDERFORGE_FAKE_INIT=N (an injected NGX failure) and checks the post-only mapping + the post pass on D3D11.
#include <d3d11.h>
#include <d3d12.h>
#include <stdio.h>
#include <wchar.h>
#include <string.h>
#include <stdlib.h>
#include <math.h>
#include <vector>
#include "RenderforgeNative.h"
#include "unity/IUnityInterface.h"
#include "unity/IUnityGraphicsD3D12.h"
#include "ffx_api.h"
#include "ffx_api_loader.h"
#include "ffx_upscale.h"
#include "FfxLoader.h"
#include "xess/xess.h"
#include "xess/xess_d3d12.h"

#define NGX_OK(r) ((((unsigned)(r)) & 0xFFF00000u) != 0xBAD00000u)

typedef void(__stdcall* RenderEventFn)(int);
typedef void(__stdcall* RenderEventAndDataFn)(int, void*);

static int g_failed = 0;

static void Report(const char* what, int ngxResult)
{
    int ok = NGX_OK(ngxResult);
    printf("%-14s 0x%08X %s%s\n", what, (unsigned)ngxResult, Dlss_ResultString(ngxResult), ok ? "" : "  <-- FAIL");
    if (!ok) g_failed = 1;
}

// ---------------------------------------------------------------- D3D11

static ID3D11Texture2D* MakeTex(ID3D11Device* dev, unsigned w, unsigned h, DXGI_FORMAT fmt, UINT bind)
{
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1; d.Format = fmt;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = bind;
    ID3D11Texture2D* t = NULL;
    HRESULT hr = dev->CreateTexture2D(&d, NULL, &t);
    if (FAILED(hr)) { printf("CreateTexture2D %ux%u fmt %d failed hr=0x%08X\n", w, h, (int)fmt, (unsigned)hr); g_failed = 1; }
    return t;
}

static int RunD3D11(const wchar_t* dllDir, const wchar_t* cwd)
{
    ID3D11Device* dev = NULL; ID3D11DeviceContext* ctx = NULL; D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, &fl, 1, D3D11_SDK_VERSION, &dev, NULL, &ctx);
    if (FAILED(hr)) { printf("D3D11CreateDevice failed hr=0x%08X\n", (unsigned)hr); return 1; }

    ID3D11Texture2D* any = MakeTex(dev, 1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_SHADER_RESOURCE);
    int init = Dlss_Init(any, dllDir, cwd);
    int c = 0, e = 0, alive = 0; Dlss_Status(&c, &e, &alive);
    printf("Dlss_Init      code=%d (0=ok 1=noDevice 2=initFailed 3=notAvailable 4=needsDriver 5=noUnityIface) api=%d lastResult=0x%08X %s\n",
           init, Dlss_Api(), (unsigned)c, init == DLSS_ERR_INIT_FAILED ? Dlss_ResultString(c) : "");
    // NGX refuses on a non-RTX / non-NVIDIA GPU or an old driver: not a defect of ours (3, like --fsr / --xess).
    // Code 8 is the same refusal with the device retained - the post pass is gated separately by --fake=2 below.
    if (init == DLSS_OK_POST_ONLY || init == DLSS_ERR_NOT_AVAILABLE || init == DLSS_ERR_NEEDS_DRIVER) {
        printf("NGX unsupported here (code %d, retained reason %d): DLSS untested on this machine\n", init, Dlss_PostOnlyReason());
        if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
        any->Release(); ctx->Release(); dev->Release();
        return g_failed ? 1 : 3;
    }
    if (init != DLSS_OK) { printf("NGX init not ok, see nvngx.log in %ls\n", cwd); Dlss_Shutdown(); any->Release(); ctx->Release(); dev->Release(); return 1; }
    if (Dlss_Api() != 11) { printf("Dlss_Api()=%d, expected 11\n", Dlss_Api()); return 1; }

    unsigned rw = 0, rh = 0, mnw = 0, mnh = 0, mxw = 0, mxh = 0;
    int r = Dlss_GetOptimal(3840, 2160, DLSS_Q_QUALITY, &rw, &rh, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal", r);
    printf("  3840x2160 Quality -> render %ux%u  range [%ux%u .. %ux%u]\n", rw, rh, mnw, mnh, mxw, mxh);

    const unsigned RW = 1920, RH = 1080, OW = 3840, OH = 2160;
    ID3D11Texture2D* color = MakeTex(dev, RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
    ID3D11Texture2D* depth = MakeTex(dev, RW, RH, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
    ID3D11Texture2D* mv    = MakeTex(dev, RW, RH, DXGI_FORMAT_R16G16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
    ID3D11Texture2D* out   = MakeTex(dev, OW, OH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
    if (g_failed) return 1;

    RenderEventFn ev = (RenderEventFn)Dlss_GetRenderEventFunc();
    RenderEventAndDataFn evd = (RenderEventAndDataFn)Dlss_GetRenderEventAndDataFunc();
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_HDR | DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES | DLSS_F_AUTO_EXPOSURE);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create", c);
    printf("  featureAlive=%d\n", alive);

    const float jit[3][2] = { { 0.25f, -0.25f }, { -0.125f, 0.375f }, { 0.375f, 0.125f } };
    for (int i = 0; i < 3; ++i) {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, out, jit[i][0], jit[i][1], (float)RW, (float)RH, i == 0, 16.6f, RW, RH, 1.0f, 0.5f,
                      i == 1 ? DLSS_LUT_VIVID : DLSS_LUT_OFF, i == 1 ? 1.0f : 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        char name[32]; sprintf_s(name, "Evaluate[%d]", i);
        Report(name, e);
    }
    ctx->Flush();
    printf("Sharpen        shader=%d (1=NIS 2=RCAS fallback, expect 1) lastError=%d (expect 0; %d = setup failed)\n", Dlss_Sharpener(), Dlss_LastError(), DLSS_ERR_SHARPEN);
    if (Dlss_LastError() != 0 || Dlss_Sharpener() != DLSS_SHARPEN_NIS) g_failed = 1;

    // Passthrough: same-size copy, no NGX. out2 = render-res UAV target.
    ID3D11Texture2D* out2 = MakeTex(dev, RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
    Dlss_Passthrough(1);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, NULL, NULL, out2, 0, 0, 0, 0, 0, 16.6f, RW, RH, 1.0f, 0.0f,
                      DLSS_LUT_CINEMATIC_BLEACH, 0.5f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Passthrough", e);
        Dlss_SetFrame(slot, color, NULL, NULL, out, 0, 0, 0, 0, 0, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        printf("Passthrough size mismatch -> lastError=%d (expect %d)\n", Dlss_LastError(), DLSS_ERR_PASSTHROUGH_SIZE);
        if (Dlss_LastError() != DLSS_ERR_PASSTHROUGH_SIZE) g_failed = 1;
    }
    Dlss_Passthrough(0);
    out2->Release();

    ev(DLSS_EV_RELEASE);
    Dlss_Status(&c, &e, &alive);
    printf("Release        featureAlive=%d\n", alive);
    if (alive) g_failed = 1;

    if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
    color->Release(); depth->Release(); mv->Release(); out->Release(); any->Release();
    ctx->Release(); dev->Release();
    return g_failed ? 1 : 0;
}

// ---------------------------------------------------------------- post-only (--fake=N, D3D11)

// R8G8B8A8_UNORM is a first-class sharpen view format (SharpenViewFormat default arm, native\Sharpen.cpp:175) and
// is trivially comparable on the CPU, unlike the FP16 the D3D11 game path uses.
static ID3D11Texture2D* MakeTexInit(ID3D11Device* dev, unsigned w, unsigned h, const void* pixels, UINT bind)
{
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = bind;
    D3D11_SUBRESOURCE_DATA data = { pixels, w * 4u, 0 };
    ID3D11Texture2D* t = NULL;
    HRESULT hr = dev->CreateTexture2D(&d, &data, &t);
    if (FAILED(hr)) { printf("CreateTexture2D(init) %ux%u failed hr=0x%08X\n", w, h, (unsigned)hr); g_failed = 1; }
    return t;
}

// Deterministic and non-uniform: a smooth 2D sinusoid (period ~18 px, amplitude 100) so interior pixels sit
// strictly BETWEEN their neighbours - NIS and RCAS clamp their USM to the local min/max, which makes a hard step
// edge (a checker) invariant, measured: 0 pixels moved at sharpness 1. A horizontal ramp on G gives a grade
// something to bend. A flat fill would pass even if no pass ever ran.
static void FillPattern(std::vector<unsigned>& px, unsigned w, unsigned h)
{
    px.resize(size_t(w) * h);
    for (unsigned y = 0; y < h; ++y)
        for (unsigned x = 0; x < w; ++x) {
            unsigned wave = (unsigned)(128.0f + 100.0f * sinf(x * 0.35f) * cosf(y * 0.35f));
            unsigned ramp = 16u + (x * 200u) / (w - 1);
            px[size_t(y) * w + x] = 0xFF000000u | (wave << 16) | (ramp << 8) | (wave ^ 0xFFu);
        }
}

// Staging CopyResource + Map, the shape GradeProbe::Run uses (native\probe\lut_probe.cpp:39-70).
static bool ReadBack(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* src,
                     unsigned w, unsigned h, std::vector<unsigned>& out)
{
    D3D11_TEXTURE2D_DESC d = {};
    src->GetDesc(&d);
    d.BindFlags = 0; d.MiscFlags = 0; d.Usage = D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ID3D11Texture2D* stage = NULL;
    if (FAILED(dev->CreateTexture2D(&d, NULL, &stage))) { printf("readback staging texture failed\n"); return false; }
    ctx->CopyResource(stage, src);
    D3D11_MAPPED_SUBRESOURCE m = {};
    HRESULT hr = ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr)) { printf("readback Map failed hr=0x%08X\n", (unsigned)hr); stage->Release(); return false; }
    out.resize(size_t(w) * h);
    for (unsigned y = 0; y < h; ++y)
        memcpy(out.data() + size_t(y) * w, (const char*)m.pData + size_t(y) * m.RowPitch, w * sizeof(unsigned));
    ctx->Unmap(stage, 0);
    stage->Release();
    return true;
}

// Pixels differing by more than one 8-bit step in any of R/G/B: a copy through the compute pass may round, an
// effect may not.
static size_t DiffCount(const std::vector<unsigned>& a, const std::vector<unsigned>& b)
{
    size_t n = 0;
    for (size_t i = 0; i < a.size() && i < b.size(); ++i)
        for (int c = 0; c < 3; ++c) {
            int d = int((a[i] >> (c * 8)) & 0xFFu) - int((b[i] >> (c * 8)) & 0xFFu);
            if (d > 1 || d < -1) { ++n; break; }
        }
    return n;
}

// --fake=N: RENDERFORGE_FAKE_INIT injected an NGX failure while the device stayed alive. Dlss_Init must answer
// DLSS_OK_POST_ONLY, remember the retained code, and the analytic post pass must still produce real pixels.
static int RunPostOnly11(const wchar_t* dllDir, const wchar_t* cwd, int fake)
{
    ID3D11Device* dev = NULL; ID3D11DeviceContext* ctx = NULL; D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    HRESULT hr = D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, &fl, 1, D3D11_SDK_VERSION, &dev, NULL, &ctx);
    if (FAILED(hr)) { printf("D3D11CreateDevice failed hr=0x%08X\n", (unsigned)hr); return 1; }

    ID3D11Texture2D* any = MakeTex(dev, 1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_SHADER_RESOURCE);
    int init = Dlss_Init(any, dllDir, cwd);
    int reason = Dlss_PostOnlyReason();
    // fake=2 replaces the NGX init CALL, so it lands on every GPU. fake=3|4 reach the capability branches only
    // where NGX itself came up; elsewhere the real handler answers 2 first - still POST_ONLY, still the point.
    printf("Dlss_Init      fake=%d code=%d (expect %d) api=%d (expect 11) postOnlyReason=%d (expect %d%s)\n",
           fake, init, DLSS_OK_POST_ONLY, Dlss_Api(), reason, fake, fake == 2 ? "" : " or 2");
    if (init != DLSS_OK_POST_ONLY || Dlss_Api() != 11
        || !(reason == fake || (fake != 2 && reason == DLSS_ERR_INIT_FAILED))) g_failed = 1;

    // Idempotence: a retry must replay POST_ONLY, not re-enter Init() on the retained device.
    if (Dlss_Init(any, dllDir, cwd) != DLSS_OK_POST_ONLY) { printf("re-init did not replay POST_ONLY\n"); g_failed = 1; }
    if (g_failed) { Dlss_Shutdown(); any->Release(); ctx->Release(); dev->Release(); return 1; }

    const unsigned W = 256, H = 128;
    std::vector<unsigned> src, plain, sharpened, graded;
    FillPattern(src, W, H);
    ID3D11Texture2D* color = MakeTexInit(dev, W, H, src.data(), D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
    ID3D11Texture2D* out   = MakeTex(dev, W, H, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
    ID3D11Texture2D* psUavTex = MakeTex(dev, 4, 4, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_UNORDERED_ACCESS);
    ID3D11RenderTargetView* colorRtv = NULL;
    ID3D11UnorderedAccessView* psUav = NULL;
    if (color && FAILED(dev->CreateRenderTargetView(color, NULL, &colorRtv))) { printf("CreateRenderTargetView(color) failed\n"); g_failed = 1; }
    if (psUavTex && FAILED(dev->CreateUnorderedAccessView(psUavTex, NULL, &psUav))) { printf("CreateUnorderedAccessView(psUavTex) failed\n"); g_failed = 1; }
    if (g_failed) { Dlss_Shutdown(); if (psUav) psUav->Release(); if (psUavTex) psUavTex->Release(); if (colorRtv) colorRtv->Release(); if (color) color->Release(); if (out) out->Release(); any->Release(); ctx->Release(); dev->Release(); return 1; }

    RenderEventAndDataFn evd = (RenderEventAndDataFn)Dlss_GetRenderEventAndDataFunc();
    Dlss_Passthrough(1);
    int c = 0, e = 0, alive = 0;

    // Bind color as OM RTV0 AND a separate UAV at slot 1: DispatchSharpen must avoid the D3D11 RTV/SRV hazard and
    // restore RTV0 without dropping PS UAV1.
    ctx->OMSetRenderTargetsAndUnorderedAccessViews(1, &colorRtv, NULL, 1, 1, &psUav, NULL);

    // 1) Nothing enabled: the passthrough copy must reproduce the upload.
    void* slot = Dlss_GetFrameSlot();
    Dlss_SetFrame(slot, color, NULL, NULL, out, 0, 0, 0, 0, 1, 16.6f, W, H, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
    evd(DLSS_EV_EVALUATE, slot);
    Dlss_Status(&c, &e, &alive);
    Report("PostOnly copy", e);
    if (!ReadBack(dev, ctx, out, W, H, plain)) g_failed = 1;

    // 2) NIS sharpen alone must move the checker edges even while color is bound as RTV.
    slot = Dlss_GetFrameSlot();
    Dlss_SetFrame(slot, color, NULL, NULL, out, 0, 0, 0, 0, 0, 16.6f, W, H, 1.0f, 1.0f, DLSS_LUT_OFF, 0.0f);
    evd(DLSS_EV_EVALUATE, slot);
    Dlss_Status(&c, &e, &alive);
    Report("PostOnly sharp", e);
    if (!ReadBack(dev, ctx, out, W, H, sharpened)) g_failed = 1;

    // 3) LUT + scene style + colour vision with sharpness 0: the analytic effects on their own.
    slot = Dlss_GetFrameSlot();
    Dlss_SetFrame(slot, color, NULL, NULL, out, 0, 0, 0, 0, 0, 16.6f, W, H, 1.0f, 0.0f, DLSS_LUT_VIVID, 1.0f);
    Dlss_SetSceneStyle(slot, 1, 1.0f, 4);
    Dlss_SetColorVision(slot, DLSS_CV_DEUTERANOPIA);
    evd(DLSS_EV_EVALUATE, slot);
    Dlss_Status(&c, &e, &alive);
    Report("PostOnly grade", e);
    if (!ReadBack(dev, ctx, out, W, H, graded)) g_failed = 1;

    ID3D11RenderTargetView* afterRtv = NULL;
    ID3D11UnorderedAccessView* afterUav = NULL;
    ctx->OMGetRenderTargetsAndUnorderedAccessViews(1, &afterRtv, NULL, 1, 1, &afterUav);
    if (afterRtv != colorRtv) { printf("PostOnly OM RTV not restored (got %p, expect %p)\n", (void*)afterRtv, (void*)colorRtv); g_failed = 1; }
    if (afterUav != psUav) { printf("PostOnly OM PS UAV1 dropped (got %p, expect %p)\n", (void*)afterUav, (void*)psUav); g_failed = 1; }
    if (afterRtv) afterRtv->Release();
    if (afterUav) afterUav->Release();
    ctx->OMSetRenderTargetsAndUnorderedAccessViews(0, NULL, NULL, 0, 0, NULL, NULL);
    ctx->Flush();

    size_t copyDiff = DiffCount(plain, src), sharpDiff = DiffCount(sharpened, src);
    size_t gradeDiff = DiffCount(graded, src), crossDiff = DiffCount(sharpened, graded);
    printf("PostOnly pixels copy=%zu (expect 0) sharp=%zu (expect >0) grade=%zu (expect >0) sharp-vs-grade=%zu (expect >0)\n",
           copyDiff, sharpDiff, gradeDiff, crossDiff);
    if (copyDiff != 0 || sharpDiff == 0 || gradeDiff == 0 || crossDiff == 0) g_failed = 1;

    printf("Sharpen        shader=%d (1=NIS 2=RCAS) lastError=%d (expect 0) featureAlive=%d (expect 0)\n",
           Dlss_Sharpener(), Dlss_LastError(), alive);
    if (Dlss_Sharpener() == DLSS_SHARPEN_FAILED || Dlss_Sharpener() == DLSS_SHARPEN_NONE
        || Dlss_LastError() != 0 || alive != 0) g_failed = 1;

    Dlss_Passthrough(0);
    if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
    psUav->Release(); psUavTex->Release(); colorRtv->Release(); color->Release(); out->Release(); any->Release();
    ctx->Release(); dev->Release();
    return g_failed ? 1 : 0;
}

// ---------------------------------------------------------------- D3D12

// Stand-in for Unity: owns a direct queue and a fence and behaves like IUnityGraphicsD3D12v5.
// The resources play Unity's RenderTextures, which the shim's list only copies from / into (D3D12Owned.h), so they
// are created in the measured pre-states the shim transitions from: colour/depth RENDER_TARGET, motion vectors
// COPY_DEST, output GENERIC_READ. The declared array is VALIDATED against the state the probe knows each resource is
// in, and the D3D12 debug layer (when installed) counts every resource-state mismatch (id 527/538) - on the stand-in
// RTs or on the shim's own resources - as a failure.
static ID3D12Device* g_dev12 = NULL;
static const D3D12_RESOURCE_STATES kColorRest = D3D12_RESOURCE_STATE_RENDER_TARGET;
static const D3D12_RESOURCE_STATES kDepthRest = D3D12_RESOURCE_STATE_RENDER_TARGET;
static const D3D12_RESOURCE_STATES kMvRest    = D3D12_RESOURCE_STATE_COPY_DEST;
static const D3D12_RESOURCE_STATES kOutRest   = D3D12_RESOURCE_STATE_GENERIC_READ;
static ID3D12CommandQueue* g_queue = NULL;
static ID3D12Fence* g_fence = NULL;
static UINT64 g_fenceValue = 0;
static int g_execCalls = 0;

struct KnownState { ID3D12Resource* res; D3D12_RESOURCE_STATES state; };
static KnownState g_known[16];
static int g_knownCount = 0;

static KnownState* FindKnown(ID3D12Resource* r)
{
    for (int i = 0; i < g_knownCount; ++i) if (g_known[i].res == r) return &g_known[i];
    return NULL;
}

static void CheckStates(int stateCount, UnityGraphicsD3D12ResourceState* states)
{
    for (int i = 0; i < stateCount; ++i) {
        KnownState* k = FindKnown(states[i].resource);
        if (!k) { printf("  stub ExecuteCommandList: state[%d] names a resource the probe never created\n", i); g_failed = 1; continue; }
        if ((D3D12_RESOURCE_STATES)states[i].expected != k->state) {
            printf("  stub ExecuteCommandList: state[%d] expected 0x%X but resource is in 0x%X\n", i, (unsigned)states[i].expected, (unsigned)k->state);
            g_failed = 1;
        }
        k->state = (D3D12_RESOURCE_STATES)states[i].current;   // Unity's contract: `current` = state after the list
    }
}

static ID3D12Device* UNITY_INTERFACE_API StubGetDevice() { return g_dev12; }
static ID3D12Fence* UNITY_INTERFACE_API StubGetFrameFence() { return g_fence; }
static UINT64 UNITY_INTERFACE_API StubGetNextFrameFenceValue() { return g_fenceValue + 1; }
static ID3D12CommandQueue* UNITY_INTERFACE_API StubGetCommandQueue() { return g_queue; }
static void UNITY_INTERFACE_API StubSetMem(const UnityGraphicsD3D12PhysicalVideoMemoryControlValues*) {}
static ID3D12Resource* UNITY_INTERFACE_API StubTextureFromRenderBuffer(UnityRenderBuffer*) { return NULL; }

static UINT64 UNITY_INTERFACE_API StubExecuteCommandList(ID3D12GraphicsCommandList* cl, int stateCount, UnityGraphicsD3D12ResourceState* states)
{
    ++g_execCalls;
    if (g_execCalls == 1) printf("  stub ExecuteCommandList: first call declared %d resource states\n", stateCount);
    CheckStates(stateCount, states);
    ID3D12CommandList* lists[1] = { cl };
    g_queue->ExecuteCommandLists(1, lists);
    ++g_fenceValue;
    HRESULT hr = g_queue->Signal(g_fence, g_fenceValue);
    if (FAILED(hr)) { printf("  stub ExecuteCommandList: Signal failed hr=0x%08X\n", (unsigned)hr); g_failed = 1; }
    return g_fenceValue;
}

static ID3D12Resource* MakeTex12(unsigned w, unsigned h, DXGI_FORMAT fmt, bool uav, D3D12_RESOURCE_STATES state)
{
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = w; d.Height = h; d.DepthOrArraySize = 1; d.MipLevels = 1; d.Format = fmt;
    d.SampleDesc.Count = 1; d.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
    // Unity's RTs are render targets (and the output one a UAV too); RENDER_TARGET is not a legal state otherwise.
    d.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
    if (uav) d.Flags |= D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    ID3D12Resource* t = NULL;
    HRESULT hr = g_dev12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, state, NULL, IID_PPV_ARGS(&t));
    if (FAILED(hr)) { printf("CreateCommittedResource %ux%u fmt %d failed hr=0x%08X\n", w, h, (int)fmt, (unsigned)hr); g_failed = 1; }
    else if (g_knownCount < 16) { g_known[g_knownCount].res = t; g_known[g_knownCount].state = state; ++g_knownCount; }
    return t;
}

static void WaitGpu()
{
    if (!g_fence) { printf("WaitGpu: no fence\n"); g_failed = 1; return; }
    if (g_fence->GetCompletedValue() >= g_fenceValue) return;
    HANDLE ev = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!ev) { printf("WaitGpu: CreateEventW failed (%lu)\n", GetLastError()); g_failed = 1; return; }
    HRESULT hr = g_fence->SetEventOnCompletion(g_fenceValue, ev);
    if (FAILED(hr)) {
        printf("WaitGpu: SetEventOnCompletion failed hr=0x%08X\n", (unsigned)hr);
        g_failed = 1;
    } else {
        DWORD w = WaitForSingleObject(ev, 5000);
        if (w != WAIT_OBJECT_0 || g_fence->GetCompletedValue() < g_fenceValue) {
            printf("WaitGpu: wait=%lu completed=%llu want=%llu\n",
                   w, (unsigned long long)g_fence->GetCompletedValue(), (unsigned long long)g_fenceValue);
            g_failed = 1;
        }
    }
    CloseHandle(ev);
}

static IUnityGraphicsD3D12v5 stub;
static int g_debugLayer = 0;

// Debug-layer verdict: any resource-state mismatch (527 = barrier before-state, 538 = state invalid for the use)
// is a contract violation in the shim's own lists, since the probe's stub records no barrier of its own.
static void CheckStateErrors(void)
{
    if (!g_debugLayer) { printf("Debug layer    not installed (Windows Graphics Tools): state mismatches not checked\n"); return; }
    ID3D12InfoQueue* iq = NULL;
    if (FAILED(g_dev12->QueryInterface(IID_PPV_ARGS(&iq))) || !iq) { printf("Debug layer    InfoQueue unavailable\n"); return; }
    UINT64 n = iq->GetNumStoredMessages();
    int bad = 0, shown = 0;
    for (UINT64 i = 0; i < n; ++i) {
        SIZE_T len = 0;
        if (FAILED(iq->GetMessage(i, NULL, &len)) || !len) continue;
        D3D12_MESSAGE* m = (D3D12_MESSAGE*)malloc(len);
        if (!m) continue;
        if (SUCCEEDED(iq->GetMessage(i, m, &len)) && (m->ID == 527 || m->ID == 538)) {
            ++bad;
            if (shown++ < 4) printf("  D3D12 id=%d: %.300s\n", (int)m->ID, m->pDescription ? m->pDescription : "");
        }
        free(m);
    }
    iq->Release();
    printf("Debug layer    %llu messages, %d resource-state mismatches (expect 0)\n", (unsigned long long)n, bad);
    if (bad) g_failed = 1;
}

// Creates g_dev12/g_queue/g_fence and installs the stand-in IUnityGraphicsD3D12v5. 0 on success.
static int InitD3D12(void)
{
    ID3D12Debug* dbg = NULL;
    if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&dbg))) && dbg) { dbg->EnableDebugLayer(); dbg->Release(); g_debugLayer = 1; }
    HRESULT hr = D3D12CreateDevice(NULL, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&g_dev12));
    if (FAILED(hr) || !g_dev12) { printf("D3D12CreateDevice failed hr=0x%08X\n", (unsigned)hr); return 1; }
    D3D12_COMMAND_QUEUE_DESC qd = {};
    qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    if (FAILED(g_dev12->CreateCommandQueue(&qd, IID_PPV_ARGS(&g_queue)))) { printf("CreateCommandQueue failed\n"); return 1; }
    if (FAILED(g_dev12->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g_fence)))) { printf("CreateFence failed\n"); return 1; }

    stub.GetDevice = &StubGetDevice;
    stub.GetFrameFence = &StubGetFrameFence;
    stub.GetNextFrameFenceValue = &StubGetNextFrameFenceValue;
    stub.ExecuteCommandList = &StubExecuteCommandList;
    stub.SetPhysicalVideoMemoryControlValues = &StubSetMem;
    stub.GetCommandQueue = &StubGetCommandQueue;
    stub.TextureFromRenderBuffer = &StubTextureFromRenderBuffer;
    Dlss_TestSetUnityD3D12(&stub);
    return 0;
}

static unsigned short FloatToHalf(float f)
{
    unsigned u = 0; memcpy(&u, &f, 4);
    unsigned s = (u >> 16) & 0x8000u;
    int e = int((u >> 23) & 0xFFu) - 127 + 15;
    unsigned m = u & 0x7FFFFFu;
    if (e <= 0) return (unsigned short)s;
    if (e >= 31) return (unsigned short)(s | 0x7C00u);
    return (unsigned short)(s | ((unsigned)e << 10) | (m >> 13));
}

static float HalfToFloat(unsigned short h)
{
    unsigned s = ((unsigned)h & 0x8000u) << 16;
    unsigned e = (h >> 10) & 0x1Fu, m = h & 0x3FFu;
    unsigned u = 0;
    if (e == 0) {
        if (m == 0) u = s;
        else { int k = -14; while (!(m & 0x400u)) { m <<= 1; --k; } u = s | ((unsigned)(k + 127) << 23) | ((m & 0x3FFu) << 13); }
    } else if (e == 31) u = s | 0x7F800000u | (m << 13);
    else u = s | ((e + 112u) << 23) | (m << 13);
    float f = 0; memcpy(&f, &u, 4);
    return f;
}

static void UploadDarkRamp12(ID3D12Resource* color, ID3D12Resource* depth, ID3D12Resource* mv, unsigned w, unsigned h)
{
    ID3D12Resource* res[3] = { color, depth, mv };
    D3D12_RESOURCE_STATES rest[3] = { kColorRest, kDepthRest, kMvRest };
    ID3D12Resource* up[3] = {};
    D3D12_PLACED_SUBRESOURCE_FOOTPRINT fp[3] = {};
    ID3D12CommandAllocator* al = NULL; ID3D12GraphicsCommandList* cl = NULL;
    if (FAILED(g_dev12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&al))) ||
        FAILED(g_dev12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, al, NULL, IID_PPV_ARGS(&cl)))) {
        printf("UploadDarkRamp12: cmd list failed\n"); g_failed = 1;
        if (cl) cl->Release(); if (al) al->Release(); return;
    }
    D3D12_RESOURCE_BARRIER pre[3] = {}, post[3] = {};
    UINT nb = 0;
    for (int i = 0; i < 3; ++i) {
        D3D12_RESOURCE_DESC d = res[i]->GetDesc();
        UINT rows = 0; UINT64 rowBytes = 0, total = 0;
        g_dev12->GetCopyableFootprints(&d, 0, 1, 0, &fp[i], &rows, &rowBytes, &total);
        D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_UPLOAD;
        D3D12_RESOURCE_DESC bd = {}; bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; bd.Width = total;
        bd.Height = 1; bd.DepthOrArraySize = 1; bd.MipLevels = 1; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        if (FAILED(g_dev12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_GENERIC_READ, NULL, IID_PPV_ARGS(&up[i])))) {
            printf("UploadDarkRamp12: upload buf %d failed\n", i); g_failed = 1; break;
        }
        unsigned char* dst = NULL; D3D12_RANGE nr = { 0, 0 };
        up[i]->Map(0, &nr, (void**)&dst);
        for (unsigned y = 0; y < h; ++y) {
            unsigned char* row = dst + (size_t)y * fp[i].Footprint.RowPitch;
            if (i == 0) {
                unsigned short* p = (unsigned short*)row;
                for (unsigned x = 0; x < w; ++x) {
                    // Linear 0.0002..0.0040: in 8-bit LDR this quantizes to <=2 steps (0 or 1/255); FP16 HDR keeps smooth steps.
                    unsigned short hv = FloatToHalf(0.0002f + 0.0038f * (float)x / (float)(w - 1));
                    p[x * 4 + 0] = hv; p[x * 4 + 1] = hv; p[x * 4 + 2] = hv; p[x * 4 + 3] = FloatToHalf(1.0f);
                }
            } else if (i == 1) {
                float* p = (float*)row;
                for (unsigned x = 0; x < w; ++x) p[x] = 0.5f;
            } else {
                memset(row, 0, (size_t)rowBytes);
            }
        }
        up[i]->Unmap(0, NULL);
        if (rest[i] != D3D12_RESOURCE_STATE_COPY_DEST) {
            pre[nb].Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            pre[nb].Transition.pResource = res[i]; pre[nb].Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
            pre[nb].Transition.StateBefore = rest[i]; pre[nb].Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
            post[nb] = pre[nb]; post[nb].Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; post[nb].Transition.StateAfter = rest[i];
            ++nb;
        }
    }
    if (!g_failed) {
        if (nb) cl->ResourceBarrier(nb, pre);
        for (int i = 0; i < 3; ++i) {
            D3D12_TEXTURE_COPY_LOCATION dl = {}, sl = {};
            dl.pResource = res[i]; dl.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            sl.pResource = up[i]; sl.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; sl.PlacedFootprint = fp[i];
            cl->CopyTextureRegion(&dl, 0, 0, 0, &sl, NULL);
        }
        if (nb) cl->ResourceBarrier(nb, post);
        cl->Close();
        ID3D12CommandList* ls[1] = { cl };
        g_queue->ExecuteCommandLists(1, ls);
        ++g_fenceValue; g_queue->Signal(g_fence, g_fenceValue);
        WaitGpu();
    }
    for (int i = 0; i < 3; ++i) if (up[i]) up[i]->Release();
    cl->Release(); al->Release();
}

static void CheckDarkRampOut12(ID3D12Resource* out, unsigned w, unsigned h)
{
    D3D12_RESOURCE_DESC d = out->GetDesc();
    D3D12_PLACED_SUBRESOURCE_FOOTPRINT fp = {}; UINT rows = 0; UINT64 rowBytes = 0, total = 0;
    g_dev12->GetCopyableFootprints(&d, 0, 1, 0, &fp, &rows, &rowBytes, &total);
    D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC bd = {}; bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; bd.Width = total;
    bd.Height = 1; bd.DepthOrArraySize = 1; bd.MipLevels = 1; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ID3D12Resource* rb = NULL; ID3D12CommandAllocator* al = NULL; ID3D12GraphicsCommandList* cl = NULL;
    if (FAILED(g_dev12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_COPY_DEST, NULL, IID_PPV_ARGS(&rb))) ||
        FAILED(g_dev12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&al))) ||
        FAILED(g_dev12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, al, NULL, IID_PPV_ARGS(&cl)))) {
        printf("CheckDarkRampOut12: setup failed\n"); g_failed = 1;
        if (cl) cl->Release(); if (al) al->Release(); if (rb) rb->Release(); return;
    }
    D3D12_RESOURCE_BARRIER b = {}; b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = out; b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = kOutRest; b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
    cl->ResourceBarrier(1, &b);
    D3D12_TEXTURE_COPY_LOCATION dl = {}, sl = {};
    dl.pResource = rb; dl.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dl.PlacedFootprint = fp;
    sl.pResource = out; sl.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
    cl->CopyTextureRegion(&dl, 0, 0, 0, &sl, NULL);
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE; b.Transition.StateAfter = kOutRest;
    cl->ResourceBarrier(1, &b);
    cl->Close();
    ID3D12CommandList* ls[1] = { cl };
    g_queue->ExecuteCommandLists(1, ls);
    ++g_fenceValue; g_queue->Signal(g_fence, g_fenceValue);
    WaitGpu();

    unsigned char* p = NULL;
    if (SUCCEEDED(rb->Map(0, NULL, (void**)&p)) && p) {
        const unsigned short* row = (const unsigned short*)(p + (size_t)(h / 2) * fp.Footprint.RowPitch);
        std::vector<unsigned short> seen;
        double leftSum = 0, rightSum = 0; unsigned q = w / 4;
        bool badVal = false;
        for (unsigned x = 0; x < w; ++x) {
            unsigned short hv = row[x * 4];
            float v = HalfToFloat(hv);
            if (!isfinite(v) || v < -1e-4f) badVal = true;
            if (x < q) leftSum += v;
            else if (x >= w - q) rightSum += v;
            bool found = false;
            for (unsigned short s : seen) if (s == hv) { found = true; break; }
            if (!found) seen.push_back(hv);
        }
        rb->Unmap(0, NULL);
        double leftAvg = leftSum / q, rightAvg = rightSum / q;
        printf("HDR dark ramp  left=%.6f right=%.6f distinctFP16=%zu (expect right>left, distinct>=10)\n",
               leftAvg, rightAvg, seen.size());
        if (badVal || !(rightAvg > leftAvg * 2.0) || seen.size() < 10) {
            printf("  <-- FAIL: dark FP16 linear gradient quantized or invalid\n");
            g_failed = 1;
        }
    } else { printf("CheckDarkRampOut12: Map failed\n"); g_failed = 1; }
    cl->Release(); al->Release(); rb->Release();
}

static int RunD3D12(const wchar_t* dllDir, const wchar_t* cwd)
{
    if (InitD3D12() != 0) return 1;

    ID3D12Resource* any = MakeTex12(1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, false, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    if (!any) return 1;
    int init = Dlss_Init(any, dllDir, cwd);
    int c = 0, e = 0, alive = 0; Dlss_Status(&c, &e, &alive);
    printf("Dlss_Init      code=%d (0=ok 1=noDevice 2=initFailed 3=notAvailable 4=needsDriver 5=noUnityIface) api=%d lastResult=0x%08X %s\n",
           init, Dlss_Api(), (unsigned)c, init == DLSS_ERR_INIT_FAILED ? Dlss_ResultString(c) : "");
    if (init == DLSS_OK_POST_ONLY || init == DLSS_ERR_NOT_AVAILABLE || init == DLSS_ERR_NEEDS_DRIVER) {
        printf("NGX unsupported here (code %d, retained reason %d): DLSS D3D12 untested on this machine\n", init, Dlss_PostOnlyReason());
        if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
        any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release();
        return g_failed ? 1 : 3;
    }
    if (init != DLSS_OK) { printf("NGX D3D12 init not ok, see nvngx.log in %ls\n", cwd); Dlss_Shutdown(); any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release(); return 1; }
    if (Dlss_Api() != 12) { printf("Dlss_Api()=%d, expected 12\n", Dlss_Api()); return 1; }

    unsigned rw = 0, rh = 0, mnw = 0, mnh = 0, mxw = 0, mxh = 0;
    int r = Dlss_GetOptimal(3840, 2160, DLSS_Q_QUALITY, &rw, &rh, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal", r);
    printf("  3840x2160 Quality -> render %ux%u  range [%ux%u .. %ux%u]\n", rw, rh, mnw, mnh, mxw, mxh);

    const unsigned RW = 1920, RH = 1080, OW = 3840, OH = 2160;
    ID3D12Resource* color = MakeTex12(RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, false, kColorRest);
    ID3D12Resource* depth = MakeTex12(RW, RH, DXGI_FORMAT_R32_FLOAT, false, kDepthRest);
    ID3D12Resource* mv    = MakeTex12(RW, RH, DXGI_FORMAT_R16G16_FLOAT, false, kMvRest);
    ID3D12Resource* out   = MakeTex12(OW, OH, DXGI_FORMAT_R16G16B16A16_FLOAT, true, kOutRest);
    if (g_failed) return 1;
    UploadDarkRamp12(color, depth, mv, RW, RH);

    RenderEventFn ev = (RenderEventFn)Dlss_GetRenderEventFunc();
    RenderEventAndDataFn evd = (RenderEventAndDataFn)Dlss_GetRenderEventAndDataFunc();
    // DLSS_F_HDR alone must map to IsHDR | AutoExposure (without explicit DLSS_F_AUTO_EXPOSURE).
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_HDR | DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create", c);
    printf("  featureAlive=%d\n", alive);

    const float jit[3][2] = { { 0.25f, -0.25f }, { -0.125f, 0.375f }, { 0.375f, 0.125f } };
    for (int i = 0; i < 3; ++i) {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, out, jit[i][0], jit[i][1], (float)RW, (float)RH, i == 0, 16.6f, RW, RH, 1.0f, 0.5f,
                      i == 1 ? DLSS_LUT_VIVID : DLSS_LUT_OFF, i == 1 ? 1.0f : 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        char name[32]; sprintf_s(name, "Evaluate[%d]", i);
        Report(name, e);
    }
    // sRGB output: Unity's sRGB RenderTextures are TYPELESS resources viewed as *_UNORM_SRGB; a UAV cannot be
    // sRGB, so the sharpen pass must view the output as R8G8B8A8_UNORM (SharpenViewFormat).
    ID3D12Resource* outSrgb = MakeTex12(OW, OH, DXGI_FORMAT_R8G8B8A8_TYPELESS, true, kOutRest);
    if (!outSrgb) return 1;
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, outSrgb, jit[0][0], jit[0][1], (float)RW, (float)RH, 0, 16.6f, RW, RH, 1.0f, 0.5f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Evaluate[sRGB]", e);
    }
    WaitGpu();
    printf("Submissions    ExecuteCommandList calls=%d (expect 5: 1 create + 4 evaluate)\n", g_execCalls);
    if (g_execCalls != 5) g_failed = 1;
    printf("Sharpen        shader=%d (1=NIS 2=RCAS fallback, expect 1) lastError=%d (expect 0; %d = setup failed)\n",
           Dlss_Sharpener(), Dlss_LastError(), DLSS_ERR_SHARPEN);
    if (Dlss_LastError() != 0 || Dlss_Sharpener() != DLSS_SHARPEN_NIS) g_failed = 1;

    // Verify HDR FP16 dark linear gradient survives NGX without 8-bit LDR quantization (sharpness=0, LUT=off).
    for (int i = 0; i < 2; ++i) {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, out, 0.0f, 0.0f, (float)RW, (float)RH, i == 0, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report(i == 0 ? "Eval[HDR 0]" : "Eval[HDR 1]", e);
    }
    WaitGpu();
    CheckDarkRampOut12(out, OW, OH);

    // Passthrough: same-size copy, no NGX. out2 = render-res copy target, at the output rest state like `out`.
    ID3D12Resource* out2 = MakeTex12(RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, true, kOutRest);
    Dlss_Passthrough(1);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, NULL, NULL, out2, 0, 0, 0, 0, 0, 16.6f, RW, RH, 1.0f, 0.0f,
                      DLSS_LUT_CINEMATIC_BLEACH, 0.5f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Passthrough", e);
        Dlss_SetFrame(slot, color, NULL, NULL, out, 0, 0, 0, 0, 0, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        printf("Passthrough size mismatch -> lastError=%d (expect %d)\n", Dlss_LastError(), DLSS_ERR_PASSTHROUGH_SIZE);
        if (Dlss_LastError() != DLSS_ERR_PASSTHROUGH_SIZE) g_failed = 1;
    }
    Dlss_Passthrough(0);
    WaitGpu();

    ev(DLSS_EV_RELEASE);
    Dlss_Status(&c, &e, &alive);
    printf("Release        featureAlive=%d\n", alive);
    if (alive) g_failed = 1;

    // DLSS_F_SRGB_VIEWS: an 8-bit TYPELESS colour (Unity's sRGB RT) becomes an R8G8B8A8_UNORM_SRGB owned twin
    // (D3D12Owned.h Typed); NGX must accept the sRGB SRV. Output stays a UNORM UAV.
    ID3D12Resource* colorSrgb = MakeTex12(RW, RH, DXGI_FORMAT_R8G8B8A8_TYPELESS, false, kColorRest);
    if (!colorSrgb) return 1;
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES | DLSS_F_SRGB_VIEWS);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create[sRGB views]", c);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, colorSrgb, depth, mv, outSrgb, jit[0][0], jit[0][1], (float)RW, (float)RH, 1, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Evaluate[sRGB views]", e);
    }
    WaitGpu();
    ev(DLSS_EV_RELEASE);

    if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
    WaitGpu();
    CheckStateErrors();
    out2->Release(); outSrgb->Release(); colorSrgb->Release();
    color->Release(); depth->Release(); mv->Release(); out->Release(); any->Release();
    g_fence->Release(); g_queue->Release(); g_dev12->Release();
    return g_failed ? 1 : 0;
}

// ---------------------------------------------------------------- FSR (provider 1)

// Prints every upscaler version the AMD DLL offers for this device. On a non-AMD GPU the 4.x ML provider is
// expected to be absent or unusable and the created context falls back to 3.1.5 - printed, never assumed.
static void PrintFsrVersions(ID3D12Device* dev, const wchar_t* dir)
{
    const ffxFunctions* ffx = FfxLoad(dir);
    if (!ffx) { printf("FSR versions    <amd_fidelityfx_*_dx12.dll not found in %ls>\n", dir); return; }
    uint64_t count = 0;
    struct ffxQueryDescGetVersions q = {};
    q.header.type = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
    q.createDescType = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
    q.device = dev;
    q.outputCount = &count;
    if (ffx->Query(NULL, &q.header) != FFX_API_RETURN_OK || count == 0) { printf("FSR versions    <query failed>\n"); return; }
    if (count > 8) count = 8;
    uint64_t ids[8] = {}; const char* names[8] = {};
    q.versionIds = ids; q.versionNames = names;
    if (ffx->Query(NULL, &q.header) != FFX_API_RETURN_OK) { printf("FSR versions    <name query failed>\n"); return; }
    printf("FSR versions    %llu:", (unsigned long long)count);
    for (uint64_t i = 0; i < count; ++i) printf(" %s", names[i] ? names[i] : "?");
    printf("\n");
}

static int RunFsr(const wchar_t* dllDir, const wchar_t* cwd)
{
    if (InitD3D12() != 0) return 1;              // creates g_dev12/g_queue/g_fence and installs the Unity stub
    (void)cwd;

    Dlss_SetProvider(DLSS_PROVIDER_FSR);
    PrintFsrVersions(g_dev12, dllDir);

    ID3D12Resource* any = MakeTex12(1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, false, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    if (!any) return 1;
    int init = Dlss_Init(any, dllDir, dllDir);
    printf("Dlss_Init      code=%d (0=ok 6=noProviderDll 7=providerUnsupported) provider=%d api=%d\n",
           init, Dlss_Provider(), Dlss_Api());
    if (init == DLSS_ERR_NOT_AVAILABLE || init == DLSS_ERR_NEEDS_DRIVER) {
        printf("FSR unsupported here (code %d): FSR untested on this machine\n", init);
        if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
        any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release();
        return g_failed ? 1 : 3;
    }
    if (init != DLSS_OK) {
        printf("FSR init failed (code %d)\n", init);
        Dlss_Shutdown(); any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release();
        return 1;
    }
    if (Dlss_Provider() != DLSS_PROVIDER_FSR) { printf("Dlss_Provider()=%d, expected %d\n", Dlss_Provider(), DLSS_PROVIDER_FSR); return 1; }

    unsigned rw = 0, rh = 0, mnw = 0, mnh = 0, mxw = 0, mxh = 0;
    int r = Dlss_GetOptimal(1920, 1080, DLSS_Q_QUALITY, &rw, &rh, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal", r);
    printf("  1920x1080 Quality -> render %ux%u (expect 1280x720)\n", rw, rh);
    if (rw != 1280 || rh != 720) { printf("  <-- unexpected render resolution\n"); g_failed = 1; }

    const unsigned RW = 1280, RH = 720, OW = 1920, OH = 1080;
    ID3D12Resource* color = MakeTex12(RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, false, kColorRest);
    ID3D12Resource* depth = MakeTex12(RW, RH, DXGI_FORMAT_R32_FLOAT, false, kDepthRest);
    ID3D12Resource* mv    = MakeTex12(RW, RH, DXGI_FORMAT_R16G16_FLOAT, false, kMvRest);
    ID3D12Resource* out   = MakeTex12(OW, OH, DXGI_FORMAT_R16G16B16A16_FLOAT, true, kOutRest);
    if (g_failed) return 1;

    RenderEventFn ev = (RenderEventFn)Dlss_GetRenderEventFunc();
    RenderEventAndDataFn evd = (RenderEventAndDataFn)Dlss_GetRenderEventAndDataFunc();
    Dlss_SetCamera(0.1f, 1000.0f, 1.0471976f);
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_HDR | DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES | DLSS_F_AUTO_EXPOSURE);
    ev(DLSS_EV_CREATE);
    int c = 0, e = 0, alive = 0;
    Dlss_Status(&c, &e, &alive);
    Report("Create", c);
    char ver[64] = {};
    Dlss_ProviderVersion(ver, (int)sizeof(ver));
    printf("  contextAlive=%d provider version='%s'\n", alive, ver);
    if (!alive || !ver[0]) g_failed = 1;

    const float jit[3][2] = { { 0.25f, -0.25f }, { -0.125f, 0.375f }, { 0.375f, 0.125f } };
    for (int i = 0; i < 3; ++i) {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, out, jit[i][0], jit[i][1], -(float)RW, -(float)RH, i == 0, 16.6f, RW, RH, 1.0f, 0.5f,
                      i == 1 ? DLSS_LUT_VIVID : DLSS_LUT_OFF, i == 1 ? 1.0f : 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        char name[32]; sprintf_s(name, "Dispatch[%d]", i);
        Report(name, e);
    }
    WaitGpu();
    // FSR creates its context on the CPU (no command list), so only the dispatches reach ExecuteCommandList.
    printf("Submissions    ExecuteCommandList calls=%d (expect 3: 3 dispatch)\n", g_execCalls);
    if (g_execCalls != 3) g_failed = 1;
    printf("Sharpener      %d (expect %d = FSR built-in RCAS)\n", Dlss_Sharpener(), DLSS_SHARPEN_RCAS);
    if (Dlss_Sharpener() != DLSS_SHARPEN_RCAS) g_failed = 1;

    ev(DLSS_EV_RELEASE);
    Dlss_Status(&c, &e, &alive);
    printf("Release        contextAlive=%d\n", alive);
    if (alive) g_failed = 1;

    // DLSS_F_SRGB_VIEWS: 8-bit TYPELESS colour -> R8G8B8A8_UNORM_SRGB owned twin (D3D12Owned.h Typed), which
    // ffxApiGetResourceDX12 reports as FFX_API_SURFACE_FORMAT_R8G8B8A8_SRGB (ffx_api_dx12.h:128). LDR, UNORM out.
    ID3D12Resource* colorSrgb = MakeTex12(RW, RH, DXGI_FORMAT_R8G8B8A8_TYPELESS, false, kColorRest);
    ID3D12Resource* outSrgb   = MakeTex12(OW, OH, DXGI_FORMAT_R8G8B8A8_TYPELESS, true, kOutRest);
    if (!colorSrgb || !outSrgb) return 1;
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES | DLSS_F_SRGB_VIEWS);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create[sRGB views]", c);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, colorSrgb, depth, mv, outSrgb, jit[0][0], jit[0][1], -(float)RW, -(float)RH, 1, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Dispatch[sRGB views]", e);
    }
    WaitGpu();
    ev(DLSS_EV_RELEASE);

    if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
    WaitGpu();
    CheckStateErrors();
    colorSrgb->Release(); outSrgb->Release();
    color->Release(); depth->Release(); mv->Release(); out->Release(); any->Release();
    g_fence->Release(); g_queue->Release(); g_dev12->Release();
    return g_failed ? 1 : 0;
}

// ---------------------------------------------------------------- XeSS (provider 2, D3D12, cross-vendor)

// What the SDK itself reports for this device, straight from libxess.dll (delay-loaded, pinned from `dir` first so
// the same copy the shim uses answers). XeFX 0.0.0 = non-Intel platform = the cross-vendor DP4a path (xess.h:216).
static void PrintXessVersions(ID3D12Device* dev, const wchar_t* dir)
{
    wchar_t path[MAX_PATH]; swprintf_s(path, L"%s\\libxess.dll", dir);
    if (!LoadLibraryW(path)) { printf("XeSS versions   <libxess.dll not found in %ls>\n", dir); return; }
    xess_version_t v = {}, xefx = {};
    xess_result_t r = xessGetVersion(&v);
    printf("xessGetVersion  %d -> %u.%u.%u\n", (int)r, (unsigned)v.major, (unsigned)v.minor, (unsigned)v.patch);
    xess_context_handle_t ctx = NULL;
    r = xessD3D12CreateContext(dev, &ctx);
    if (r != XESS_RESULT_SUCCESS || !ctx) { printf("xessD3D12CreateContext %d (-1 = no SM 6.4/DP4a, -2 = driver)\n", (int)r); return; }
    r = xessGetIntelXeFXVersion(ctx, &xefx);
    printf("xessGetIntelXeFXVersion %d -> %u.%u.%u (%s)  xessIsOptimalDriver=%d (0 ok, 2 old driver)\n", (int)r,
           (unsigned)xefx.major, (unsigned)xefx.minor, (unsigned)xefx.patch,
           (xefx.major || xefx.minor || xefx.patch) ? "Intel XMX path" : "cross-vendor DP4a path", (int)xessIsOptimalDriver(ctx));
    xessDestroyContext(ctx);
}

// Colour/output are R8G8B8A8_UNORM: the game's D3D12 colour RT is Unity ARGB32 and XeSS is told so with
// XESS_INIT_FLAG_LDR_INPUT_COLOR (no DLSS_F_HDR). Copy states as in D3D12Owned.h, like the other D3D12 runs.
static int RunXess(const wchar_t* dllDir, const wchar_t* cwd)
{
    if (InitD3D12() != 0) return 1;
    (void)cwd;

    Dlss_SetProvider(DLSS_PROVIDER_XESS);
    PrintXessVersions(g_dev12, dllDir);

    ID3D12Resource* any = MakeTex12(1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, false, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    if (!any) return 1;
    int init = Dlss_Init(any, dllDir, dllDir);
    char ver[64] = {};
    Dlss_ProviderVersion(ver, (int)sizeof(ver));
    printf("Dlss_Init      code=%d (0=ok 2=initFailed 3=notAvailable 4=needsDriver 6=noProviderDll 7=providerUnsupported) provider=%d api=%d version='%s'\n",
           init, Dlss_Provider(), Dlss_Api(), ver);
    if (init == DLSS_ERR_NOT_AVAILABLE || init == DLSS_ERR_NEEDS_DRIVER) {
        printf("XeSS unsupported here (code %d): XeSS untested on this machine\n", init);
        if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
        any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release();
        return g_failed ? 1 : 3;
    }
    if (init != DLSS_OK) {
        printf("XeSS init failed (code %d)\n", init);
        Dlss_Shutdown(); any->Release(); g_fence->Release(); g_queue->Release(); g_dev12->Release();
        return 1;
    }
    if (Dlss_Provider() != DLSS_PROVIDER_XESS) { printf("Dlss_Provider()=%d, expected %d\n", Dlss_Provider(), DLSS_PROVIDER_XESS); return 1; }
    if (!ver[0]) { printf("provider version empty\n"); g_failed = 1; }

    unsigned rw = 0, rh = 0, mnw = 0, mnh = 0, mxw = 0, mxh = 0;
    int r = Dlss_GetOptimal(1920, 1080, DLSS_Q_QUALITY, &rw, &rh, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal", r);
    printf("  1920x1080 Quality -> render %ux%u  range [%ux%u .. %ux%u] (1.7x -> ~1129x635)\n", rw, rh, mnw, mnh, mxw, mxh);
    if (rw == 0 || rh == 0 || rw >= 1920 || rw < 1920 / 2) { printf("  <-- unexpected render resolution\n"); g_failed = 1; }
    unsigned aaW = 0, aaH = 0;
    r = Dlss_GetOptimal(1920, 1080, DLSS_Q_DLAA, &aaW, &aaH, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal AA", r);
    printf("  1920x1080 Native AA -> render %ux%u (expect 1920x1080, XESS_QUALITY_SETTING_AA = 1.0x)\n", aaW, aaH);
    if (aaW != 1920 || aaH != 1080) g_failed = 1;
    unsigned uqW = 0, uqH = 0;
    r = Dlss_GetOptimal(1920, 1080, DLSS_Q_ULTRA_QUALITY_PLUS, &uqW, &uqH, &mnw, &mnh, &mxw, &mxh);
    Report("GetOptimal UQ+", r);
    printf("  1920x1080 Ultra Quality Plus -> render %ux%u (1.3x -> ~1477x831, between Quality and native)\n", uqW, uqH);
    if (uqW <= rw || uqW >= 1920) g_failed = 1;

    const unsigned RW = rw, RH = rh, OW = 1920, OH = 1080;
    ID3D12Resource* color = MakeTex12(RW, RH, DXGI_FORMAT_R8G8B8A8_UNORM, false, kColorRest);
    ID3D12Resource* depth = MakeTex12(RW, RH, DXGI_FORMAT_R32_FLOAT,     false, kDepthRest);
    ID3D12Resource* mv    = MakeTex12(RW, RH, DXGI_FORMAT_R16G16_FLOAT,  false, kMvRest);
    ID3D12Resource* out   = MakeTex12(OW, OH, DXGI_FORMAT_R8G8B8A8_UNORM, true, kOutRest);
    if (g_failed) return 1;

    RenderEventFn ev = (RenderEventFn)Dlss_GetRenderEventFunc();
    RenderEventAndDataFn evd = (RenderEventAndDataFn)Dlss_GetRenderEventAndDataFunc();
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES);
    ev(DLSS_EV_CREATE);
    int c = 0, e = 0, alive = 0;
    Dlss_Status(&c, &e, &alive);
    Report("Create", c);
    printf("  initialised=%d lastError=%d (xessD3D12Init is a blocking CPU call: no ExecuteCommandList, calls=%d)\n", alive, Dlss_LastError(), g_execCalls);
    if (!alive || g_execCalls != 0) g_failed = 1;

    const float jit[3][2] = { { 0.25f, -0.25f }, { -0.125f, 0.375f }, { 0.375f, 0.125f } };
    for (int i = 0; i < 3; ++i) {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, color, depth, mv, out, jit[i][0], jit[i][1], -(float)RW, -(float)RH, i == 0, 16.6f, RW, RH, 1.0f, 0.5f,
                      i == 1 ? DLSS_LUT_VIVID : DLSS_LUT_OFF, i == 1 ? 1.0f : 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        char name[32]; sprintf_s(name, "Execute[%d]", i);
        Report(name, e);
    }
    WaitGpu();
    printf("Submissions    ExecuteCommandList calls=%d (expect 3: 3 execute, no create)\n", g_execCalls);
    if (g_execCalls != 3) g_failed = 1;
    printf("Sharpen        shader=%d (1=NIS 2=RCAS fallback, expect 1: XeSS has no sharpness, the shim's pass runs) lastError=%d (expect 0)\n",
           Dlss_Sharpener(), Dlss_LastError());
    if (Dlss_LastError() != 0 || Dlss_Sharpener() != DLSS_SHARPEN_NIS) g_failed = 1;

    ev(DLSS_EV_RELEASE);
    Dlss_Status(&c, &e, &alive);
    printf("Release        initialised=%d\n", alive);
    if (alive) g_failed = 1;

    // Re-create after a release: the context is rebuilt on the render path, like a preset change in-game.
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Re-create", c);
    if (!alive) g_failed = 1;
    ev(DLSS_EV_RELEASE);

    // DLSS_F_SRGB_VIEWS: 8-bit TYPELESS colour -> R8G8B8A8_UNORM_SRGB owned twin (D3D12Owned.h Typed); XeSS views
    // pColorTexture in the resource's own format, so it must accept the sRGB SRV. UNORM out.
    ID3D12Resource* colorSrgb = MakeTex12(RW, RH, DXGI_FORMAT_R8G8B8A8_TYPELESS, false, kColorRest);
    if (!colorSrgb) return 1;
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES | DLSS_F_SRGB_VIEWS);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create[sRGB views]", c);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, colorSrgb, depth, mv, out, jit[0][0], jit[0][1], -(float)RW, -(float)RH, 1, 16.6f, RW, RH, 1.0f, 0.0f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Execute[sRGB views]", e);
    }
    WaitGpu();
    ev(DLSS_EV_RELEASE);

    // D3D12HalfColor: FP16 linear colour + FP16 out (with UAV; sharpen pass runs its NIS linear-HDR variant on it).
    // DLSS_F_HDR is informational: XESS_INIT_FLAG_LDR_INPUT_COLOR stays set (values are 0..1), same as NGX IsHDR=0.
    ID3D12Resource* colorHalf = MakeTex12(RW, RH, DXGI_FORMAT_R16G16B16A16_FLOAT, false, kColorRest);
    ID3D12Resource* outHalf   = MakeTex12(OW, OH, DXGI_FORMAT_R16G16B16A16_FLOAT, true, kOutRest);
    if (!colorHalf || !outHalf) return 1;
    Dlss_SetCreateParams(RW, RH, OW, OH, DLSS_Q_QUALITY, DLSS_F_HDR | DLSS_F_DEPTH_INVERTED | DLSS_F_MV_LOW_RES);
    ev(DLSS_EV_CREATE);
    Dlss_Status(&c, &e, &alive);
    Report("Create[FP16 HDR]", c);
    {
        void* slot = Dlss_GetFrameSlot();
        Dlss_SetFrame(slot, colorHalf, depth, mv, outHalf, jit[0][0], jit[0][1], -(float)RW, -(float)RH, 1, 16.6f, RW, RH, 1.0f, 0.5f, DLSS_LUT_OFF, 0.0f);
        evd(DLSS_EV_EVALUATE, slot);
        Dlss_Status(&c, &e, &alive);
        Report("Execute[FP16 HDR]", e);
    }
    WaitGpu();
    ev(DLSS_EV_RELEASE);
    if (Dlss_LastError() != 0) { printf("FP16 HDR run: lastError=%d\n", Dlss_LastError()); g_failed = 1; }

    if (!Dlss_Shutdown()) { printf("Dlss_Shutdown failed (retained)\n"); g_failed = 1; }
    WaitGpu();
    CheckStateErrors();
    colorSrgb->Release(); colorHalf->Release(); outHalf->Release();
    color->Release(); depth->Release(); mv->Release(); out->Release(); any->Release();
    g_fence->Release(); g_queue->Release(); g_dev12->Release();
    return g_failed ? 1 : 0;
}

// ----------------------------------------------------------------

int wmain(int argc, wchar_t** argv)
{
    if (argc < 2) { fprintf(stderr, "usage: dlss_probe.exe <dir with nvngx_dlss.dll / amd_fidelityfx_*.dll / libxess.dll> [--d3d12] [--fsr|--xess] [--fake=2|3|4]\n"); return 2; }
    int want12 = 0, wantFsr = 0, wantXess = 0, fake = 0;
    for (int i = 2; i < argc; ++i) {
        if (wcscmp(argv[i], L"--d3d12") == 0) want12 = 1;
        else if (wcscmp(argv[i], L"--fsr") == 0) wantFsr = 1;
        else if (wcscmp(argv[i], L"--xess") == 0) wantXess = 1;
        else if (wcsncmp(argv[i], L"--fake=", 7) == 0 && argv[i][7] >= L'2' && argv[i][7] <= L'4' && argv[i][8] == 0) {
            char v[2] = { (char)argv[i][7], 0 };
            _putenv_s("RENDERFORGE_FAKE_INIT", v);      // read once inside the DLL on the first Dlss_Init
            fake = v[0] - '0';
        }
        else { fwprintf(stderr, L"unknown probe option: %ls\n", argv[i]); return 2; }
    }
    wchar_t cwd[MAX_PATH]; _wgetcwd(cwd, MAX_PATH);
    printf("== dlss_probe %s ==\n", fake ? "post-only (D3D11, --fake)" : wantXess ? "XeSS (D3D12)" : wantFsr ? "FSR" : want12 ? "D3D12" : "D3D11");

    int rc = fake ? RunPostOnly11(argv[1], cwd, fake)
           : wantXess ? RunXess(argv[1], cwd) : wantFsr ? RunFsr(argv[1], cwd) : want12 ? RunD3D12(argv[1], cwd) : RunD3D11(argv[1], cwd);
    printf(rc ? "PROBE FAILED\n" : "PROBE OK\n");
    return rc;
}
