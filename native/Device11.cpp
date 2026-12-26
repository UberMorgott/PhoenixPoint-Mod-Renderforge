// Device11.cpp - NGX DLSS on D3D11. Behaviour is identical to the pre-seam RenderforgeNative.cpp:
// the immediate context is taken from the device inside the render event, NGX runs on it directly.
#include "Device.h"
#include "RenderforgeNative.h"
#include "Sharpen.h"

#include <d3d11.h>
#include <string.h>

#include "nvsdk_ngx_helpers.h"

namespace {

struct Device11 : IDevice
{
    ID3D11Device* device;
    NVSDK_NGX_Parameter* params;   // capability params, reused for create/eval
    NVSDK_NGX_Handle* feature;
    RfAtomic<int> featureReady;
    int ngxInitialized;
    int needsDriver;
    unsigned minDriverMajor, minDriverMinor;
    wchar_t dllDir[MAX_PATH];

    // Sharpen/post pass (runs after NGX or directly in passthrough). When active on upscale, NGX writes `scratch`
    // (UAV|SRV) and the post pass reads `scratchSrv` -> `outUav`, avoiding a full-screen CopyResource every frame.
    // On passthrough, the post pass reads `colorSrv` -> `outUav` directly (0 copies) with `scratch` fallback.
    ID3D11ComputeShader* csVariant[2];   // [0] NIS sharpen-only, [1] analytic RCAS + grade; both stay resident once built
    ID3D11ComputeShader* cs;             // the variant this frame runs (not an extra reference)
    ID3D11Buffer* cb;              // 256 B dynamic cbuffer (NISConfig is 256 B; RCAS uses 16 B)
    ID3D11SamplerState* sampler;   // linear clamp, NIS samples uv
    ID3D11Texture2D* scratch;
    ID3D11ShaderResourceView* scratchSrv;
    ID3D11ShaderResourceView* colorSrv;
    ID3D11Resource* colorSrvRes;
    ID3D11UnorderedAccessView* outUav;
    ID3D11Resource* outUavRes;     // the resource outUav was built for
    ID3D11Resource* colorCacheRes;
    D3D11_TEXTURE2D_DESC colorCacheDesc;
    ID3D11Resource* outCacheRes;
    D3D11_TEXTURE2D_DESC outCacheDesc;
    unsigned scratchW, scratchH;
    DXGI_FORMAT scratchFmt;

    // DIAG bias-current-colour mask (FrameParams::biasMaskMode): R8_UNORM at render res, cleared to 0/1 every evaluate.
    ID3D11Texture2D* biasMask;
    ID3D11RenderTargetView* biasMaskRtv;
    unsigned biasMaskW, biasMaskH;

    Device11() { Zero(); }
    void Zero()
    {
        device = NULL; params = NULL; feature = NULL; featureReady = 0; ngxInitialized = 0; initCode = 0; needsDriver = 0;
        minDriverMajor = minDriverMinor = 0; dllDir[0] = 0;
        csVariant[0] = csVariant[1] = NULL; cs = NULL; cb = NULL; sampler = NULL;
        scratch = NULL; scratchSrv = NULL; colorSrv = NULL; colorSrvRes = NULL; outUav = NULL; outUavRes = NULL;
        colorCacheRes = NULL; memset(&colorCacheDesc, 0, sizeof(colorCacheDesc));
        outCacheRes = NULL; memset(&outCacheDesc, 0, sizeof(outCacheDesc));
        scratchW = scratchH = 0; scratchFmt = DXGI_FORMAT_UNKNOWN;
        biasMask = NULL; biasMaskRtv = NULL; biasMaskW = biasMaskH = 0;
        lastCreate = (NVSDK_NGX_Result)0; lastEval = (NVSDK_NGX_Result)0; lastError = 0; sharpener = 0; sharpenDead = 0;
    }

    int Api() const override { return 11; }
    bool FeatureAlive() const override { return featureReady.load() != 0; }
    bool PostAlive() const override { return device != NULL; }

    void SharpenFail() { sharpenDead = 1; lastError = DLSS_ERR_SHARPEN; }

    void ReleaseSharpenViews()
    {
        if (outUav) { outUav->Release(); outUav = NULL; } outUavRes = NULL;
        if (colorSrv) { colorSrv->Release(); colorSrv = NULL; } colorSrvRes = NULL;
        if (scratchSrv) { scratchSrv->Release(); scratchSrv = NULL; }
        if (scratch) { scratch->Release(); scratch = NULL; }
        colorCacheRes = NULL; outCacheRes = NULL;
        scratchW = scratchH = 0; scratchFmt = DXGI_FORMAT_UNKNOWN;
    }

    void ReleaseBiasMask()
    {
        if (biasMaskRtv) { biasMaskRtv->Release(); biasMaskRtv = NULL; }
        if (biasMask) { biasMask->Release(); biasMask = NULL; }
        biasMaskW = biasMaskH = 0;
    }

    // Returns the mask resource filled with `mode - 1` (0.0 or 1.0), or NULL when it could not be created.
    ID3D11Resource* BiasMask(ID3D11DeviceContext* ctx, unsigned w, unsigned h, int mode)
    {
        if (!biasMask || biasMaskW != w || biasMaskH != h) {
            ReleaseBiasMask();
            D3D11_TEXTURE2D_DESC d = {};
            d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8_UNORM;
            d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT;
            d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(device->CreateTexture2D(&d, NULL, &biasMask))) { biasMask = NULL; return NULL; }
            if (FAILED(device->CreateRenderTargetView(biasMask, NULL, &biasMaskRtv))) { ReleaseBiasMask(); return NULL; }
            biasMaskW = w; biasMaskH = h;
        }
        const float v = mode == 2 ? 1.0f : 0.0f;
        const float rgba[4] = { v, v, v, v };
        ctx->ClearRenderTargetView(biasMaskRtv, rgba);   // does not touch the bound pipeline state
        return biasMask;
    }

    int EnsureSharpenShader(bool colorGrade)
    {
        // Precompiled bytecode (Sharpen.cpp); a toggle between the two variants never recreates or recompiles.
        size_t n = 0; int kind = 0;
        const void* code = SharpenBytecode(false, colorGrade, &n, &kind);
        ID3D11ComputeShader*& v = csVariant[colorGrade ? 1 : 0];
        if (!v && (FAILED(device->CreateComputeShader(code, n, NULL, &v)) || !v)) { v = NULL; SharpenFail(); return 0; }
        cs = v;
        sharpener = kind;
        if (!cb) {
            D3D11_BUFFER_DESC bd = {};
            bd.ByteWidth = 256; bd.Usage = D3D11_USAGE_DYNAMIC; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER; bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
            if (FAILED(device->CreateBuffer(&bd, NULL, &cb))) { SharpenFail(); return 0; }
        }
        if (!sampler) {
            D3D11_SAMPLER_DESC sd = {};
            sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            sd.MaxLOD = D3D11_FLOAT32_MAX;
            if (FAILED(device->CreateSamplerState(&sd, &sampler))) { SharpenFail(); return 0; }
        }
        return 1;
    }

    static bool QueryTexDesc(ID3D11Resource* res, ID3D11Resource*& cacheRes, D3D11_TEXTURE2D_DESC& cacheDesc)
    {
        if (cacheRes == res) return true;
        ID3D11Texture2D* tex = NULL;
        if (FAILED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)) || !tex) return false;
        tex->GetDesc(&cacheDesc);
        tex->Release();
        cacheRes = res;
        return true;
    }

    bool EnsureOutUav(ID3D11Resource* output, const D3D11_TEXTURE2D_DESC& od)
    {
        if (outUavRes == output && outUav) return true;
        if (outUav) { outUav->Release(); outUav = NULL; }
        outUavRes = NULL;
        D3D11_UNORDERED_ACCESS_VIEW_DESC uv = {};
        uv.Format = SharpenViewFormat(od.Format); uv.ViewDimension = D3D11_UAV_DIMENSION_TEXTURE2D;
        if (FAILED(device->CreateUnorderedAccessView(output, &uv, &outUav)) || !outUav) { outUav = NULL; SharpenFail(); return false; }
        outUavRes = output;
        return true;
    }

    bool EnsureScratch(const D3D11_TEXTURE2D_DESC& od)
    {
        if (scratch && scratchSrv && scratchW == od.Width && scratchH == od.Height && scratchFmt == od.Format) return true;
        if (scratchSrv) { scratchSrv->Release(); scratchSrv = NULL; }
        if (scratch) { scratch->Release(); scratch = NULL; }
        scratchW = scratchH = 0; scratchFmt = DXGI_FORMAT_UNKNOWN;
        D3D11_TEXTURE2D_DESC sd = od;
        sd.BindFlags = D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE;
        sd.MiscFlags = 0; sd.Usage = D3D11_USAGE_DEFAULT; sd.CPUAccessFlags = 0;
        if (FAILED(device->CreateTexture2D(&sd, NULL, &scratch)) || !scratch) { scratch = NULL; SharpenFail(); return false; }
        D3D11_SHADER_RESOURCE_VIEW_DESC sv = {};
        sv.Format = SharpenViewFormat(od.Format); sv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sv.Texture2D.MipLevels = 1;
        if (FAILED(device->CreateShaderResourceView(scratch, &sv, &scratchSrv)) || !scratchSrv) {
            scratchSrv = NULL; scratch->Release(); scratch = NULL; SharpenFail(); return false;
        }
        scratchW = od.Width; scratchH = od.Height; scratchFmt = od.Format;
        return true;
    }

    // Best-effort direct SRV on Unity's colorRT for zero-copy passthrough post-processing; failure falls back to scratch.
    ID3D11ShaderResourceView* TryColorSrv(ID3D11Resource* color, const D3D11_TEXTURE2D_DESC& cd)
    {
        if (colorSrvRes == color && colorSrv) return colorSrv;
        if (colorSrv) { colorSrv->Release(); colorSrv = NULL; }
        colorSrvRes = NULL;
        if (!(cd.BindFlags & D3D11_BIND_SHADER_RESOURCE)) return NULL;
        D3D11_SHADER_RESOURCE_VIEW_DESC sv = {};
        sv.Format = SharpenViewFormat(cd.Format); sv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sv.Texture2D.MipLevels = 1;
        if (FAILED(device->CreateShaderResourceView(color, &sv, &colorSrv)) || !colorSrv) { colorSrv = NULL; return NULL; }
        colorSrvRes = color;
        return colorSrv;
    }

    bool DispatchSharpen(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* inputSrv, unsigned w, unsigned h,
                         float sharpness, int lutPreset, float lutStrength, const SceneStyleParams& style,
                         int colorVision, const GradeParams& adjust)
    {
        if (!cs || !cb || !sampler || !outUav || !inputSrv) { SharpenFail(); return false; }
        int kind = sharpener;
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(ctx->Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) {
            FillSharpenConstants(m.pData, kind, sharpness, w, h, lutPreset, lutStrength, false, style, colorVision, adjust);
            ctx->Unmap(cb, 0);
        } else { SharpenFail(); return false; }

        // NGX and Unity share this immediate context. Preserve OM RTV/DSV and every CS slot we touch, then release Get refs.
        // Unbind OM render targets around CS dispatch so reading colorRT as SRV (or writing outRT as UAV) never hits a
        // D3D11 RTV/SRV hazard (which silently substitutes NULL SRV), while keeping any bound PS UAVs intact.
        // Do not zero-init oldClasses[256] (2 KB/frame): CSGetShader writes oldClassCount (0 when unused).
        ID3D11RenderTargetView* oldRtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
        ID3D11DepthStencilView* oldDsv = NULL;
        ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, oldRtvs, &oldDsv);
        UINT numRtvs = 0;
        for (UINT i = 0; i < D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT; ++i)
            if (oldRtvs[i]) numRtvs = i + 1;
        bool hadOm = oldDsv != NULL || numRtvs > 0;
        if (hadOm) ctx->OMSetRenderTargetsAndUnorderedAccessViews(0, NULL, NULL, 0, D3D11_KEEP_UNORDERED_ACCESS_VIEWS, NULL, NULL);

        ID3D11ComputeShader* oldCs = NULL; ID3D11ClassInstance* oldClasses[256]; UINT oldClassCount = 256;
        ID3D11Buffer* oldCb = NULL; ID3D11SamplerState* oldSampler = NULL;
        ID3D11ShaderResourceView* oldSrv = NULL; ID3D11UnorderedAccessView* oldUav = NULL;
        ctx->CSGetShader(&oldCs, oldClasses, &oldClassCount);
        ctx->CSGetConstantBuffers(0, 1, &oldCb);
        ctx->CSGetSamplers(0, 1, &oldSampler);
        ctx->CSGetShaderResources(0, 1, &oldSrv);
        ctx->CSGetUnorderedAccessViews(0, 1, &oldUav);
        ctx->CSSetShader(cs, NULL, 0);
        ctx->CSSetConstantBuffers(0, 1, &cb);
        ctx->CSSetSamplers(0, 1, &sampler);
        ctx->CSSetShaderResources(0, 1, &inputSrv);
        ctx->CSSetUnorderedAccessViews(0, 1, &outUav, NULL);
        unsigned g = SharpenGroupSize(kind);
        ctx->Dispatch((w + g - 1) / g, (h + g - 1) / g, 1);
        // Unbind our read/write hazard first, then restore the exact caller state.
        ID3D11UnorderedAccessView* nullUav = NULL; ID3D11ShaderResourceView* nullSrv = NULL;
        ctx->CSSetUnorderedAccessViews(0, 1, &nullUav, NULL);
        ctx->CSSetShaderResources(0, 1, &nullSrv);
        ctx->CSSetShader(oldCs, oldClasses, oldClassCount);
        ctx->CSSetConstantBuffers(0, 1, &oldCb);
        ctx->CSSetSamplers(0, 1, &oldSampler);
        ctx->CSSetShaderResources(0, 1, &oldSrv);
        ctx->CSSetUnorderedAccessViews(0, 1, &oldUav, NULL);
        if (hadOm) ctx->OMSetRenderTargetsAndUnorderedAccessViews(numRtvs, oldRtvs, oldDsv, 0, D3D11_KEEP_UNORDERED_ACCESS_VIEWS, NULL, NULL);
        for (UINT i = 0; i < D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT; ++i)
            if (oldRtvs[i]) oldRtvs[i]->Release();
        if (oldDsv) oldDsv->Release();
        if (oldUav) oldUav->Release(); if (oldSrv) oldSrv->Release();
        if (oldSampler) oldSampler->Release(); if (oldCb) oldCb->Release(); if (oldCs) oldCs->Release();
        for (UINT i = 0; i < oldClassCount; ++i) if (oldClasses[i]) oldClasses[i]->Release();
        return true;
    }

    int Init(void* nativeResource, const wchar_t* inDllDir, const wchar_t* logDir) override
    {
        if (ngxInitialized || device) return initCode;   // replay the real outcome, not a blanket OK
        ID3D11Resource* res = NULL;
        if (FAILED(((IUnknown*)nativeResource)->QueryInterface(__uuidof(ID3D11Resource), (void**)&res)) || !res)
            return DLSS_ERR_NO_DEVICE;
        res->GetDevice(&device);
        res->Release();
        if (!device) return DLSS_ERR_NO_DEVICE;

        if (inDllDir) wcsncpy_s(dllDir, inDllDir, _TRUNCATE);
        const wchar_t* paths[1] = { dllDir };
        NVSDK_NGX_FeatureCommonInfo common = {};
        common.PathListInfo.Path = paths;
        common.PathListInfo.Length = inDllDir ? 1 : 0;
        common.LoggingInfo.MinimumLoggingLevel = RfNgxLogLevel();

        // DEV ONLY (RfFakeInitCode, Device.h): =2 does not CALL NVSDK_NGX_D3D11_Init_with_ProjectID at all, it
        // supplies the failing result in its place, so the REAL branch below runs (device retention included) and
        // no NGX context is created that ngxInitialized == 0 would then leave un-shut-down (Shutdown() must not
        // call NVSDK_NGX_D3D11_Shutdown1 on a device that never initialised NGX).
        const int fake = RfFakeInitCode();
        NVSDK_NGX_Result r = fake == 2
            ? NVSDK_NGX_Result_FAIL_PlatformError
            : NVSDK_NGX_D3D11_Init_with_ProjectID(kProjectId, NVSDK_NGX_ENGINE_TYPE_UNITY, kEngineVersion,
                                                  logDir ? logDir : L".", device, &common, NVSDK_NGX_Version_API);
        // The device is the post pass's only dependency (Sharpen.cpp needs no NGX): keep it so Dlss_Init can
        // answer DLSS_OK_POST_ONLY. ngxInitialized stays 0, so Shutdown() skips NVSDK_NGX_D3D11_Shutdown1
        // and still releases this reference at Device11.cpp Shutdown().
        if (NVSDK_NGX_FAILED(r)) { lastCreate = r; return initCode = DLSS_ERR_INIT_FAILED; }
        ngxInitialized = 1;

        r = NVSDK_NGX_D3D11_GetCapabilityParameters(&params);
        if (NVSDK_NGX_FAILED(r) || !params) { lastCreate = r; return initCode = DLSS_ERR_INIT_FAILED; }

        int available = 0;
        // fake=3 leaves available at its 0 initialiser; fake=4 injects needsDriver. The skipped query is never
        // issued, so nothing can overwrite the injected value and the branches below are pure production code.
        if (fake != 3) NVSDK_NGX_Parameter_GetI(params, NVSDK_NGX_Parameter_SuperSampling_Available, &available);
        if (fake == 4) needsDriver = 1;
        else NVSDK_NGX_Parameter_GetI(params, NVSDK_NGX_Parameter_SuperSampling_NeedsUpdatedDriver, &needsDriver);
        NVSDK_NGX_Parameter_GetUI(params, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMajor, &minDriverMajor);
        NVSDK_NGX_Parameter_GetUI(params, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMinor, &minDriverMinor);

        if (needsDriver) return initCode = DLSS_ERR_NEEDS_DRIVER;
        if (!available) return initCode = DLSS_ERR_NOT_AVAILABLE;
        return initCode = DLSS_OK;
    }

    NVSDK_NGX_Result GetOptimal(unsigned outW, unsigned outH, int quality,
                                unsigned* renderW, unsigned* renderH,
                                unsigned* minW, unsigned* minH,
                                unsigned* maxW, unsigned* maxH) override
    {
        if (!params) return NVSDK_NGX_Result_FAIL_NotInitialized;
        unsigned w = 0, h = 0, mnw = 0, mnh = 0, mxw = 0, mxh = 0; float sharp = 0;
        NVSDK_NGX_Result r = NGX_DLSS_GET_OPTIMAL_SETTINGS(params, outW, outH, ToNgxQuality(quality),
                                                           &w, &h, &mxw, &mxh, &mnw, &mnh, &sharp);
        if (renderW) *renderW = w; if (renderH) *renderH = h;
        if (minW) *minW = mnw;     if (minH) *minH = mnh;
        if (maxW) *maxW = mxw;     if (maxH) *maxH = mxh;
        return r;
    }

    void Create(const CreateParams& cp) override
    {
        if (!params || !device) { lastCreate = NVSDK_NGX_Result_FAIL_NotInitialized; return; }
        if (feature) { featureReady = 0; NVSDK_NGX_D3D11_ReleaseFeature(feature); feature = NULL; }
        if (!cp.w || !cp.outW) { lastCreate = NVSDK_NGX_Result_FAIL_InvalidParameter; return; }
        SetPresetHints(params, cp.preset);

        NVSDK_NGX_DLSS_Create_Params dcp = {};
        dcp.Feature.InWidth = cp.w;
        dcp.Feature.InHeight = cp.h;
        dcp.Feature.InTargetWidth = cp.outW;
        dcp.Feature.InTargetHeight = cp.outH;
        dcp.Feature.InPerfQualityValue = ToNgxQuality(cp.quality);
        dcp.InFeatureCreateFlags = cp.ngxFlags;

        ID3D11DeviceContext* ctx = NULL;
        device->GetImmediateContext(&ctx);
        if (!ctx) { lastCreate = NVSDK_NGX_Result_FAIL_PlatformError; return; }
        NVSDK_NGX_Result r = NGX_D3D11_CREATE_DLSS_EXT(ctx, &feature, params, &dcp);
        ctx->Release();
        if (NVSDK_NGX_FAILED(r)) { feature = NULL; featureReady = 0; lastCreate = r; lastError = (int)r; }
        else { lastCreate = r; featureReady = 1; }
    }

    void Evaluate(const FrameParams& fp, bool passthrough) override
    {
        ID3D11Resource* color = (ID3D11Resource*)fp.color;
        ID3D11Resource* output = (ID3D11Resource*)fp.output;
        if (!device) { lastEval = NVSDK_NGX_Result_FAIL_NotInitialized; lastError = (int)NVSDK_NGX_Result_FAIL_NotInitialized; return; }
        if (!color || !output || (!passthrough && (!fp.depth || !fp.mv))) {
            lastEval = NVSDK_NGX_Result_FAIL_MissingInput; lastError = (int)NVSDK_NGX_Result_FAIL_MissingInput; return;
        }
        ID3D11DeviceContext* ctx = NULL;
        device->GetImmediateContext(&ctx);
        if (!ctx) { lastEval = NVSDK_NGX_Result_FAIL_PlatformError; lastError = DLSS_ERR_NO_CONTEXT; return; }
        bool grade = PostShaderEnabled(fp.lutPreset, fp.lutStrength, fp.style, fp.colorVision, fp.grade);
        bool wantPost = fp.sharpness > 0.0f || grade;
        if (passthrough) {
            bool same = QueryTexDesc(color, colorCacheRes, colorCacheDesc)
                     && QueryTexDesc(output, outCacheRes, outCacheDesc)
                     && colorCacheDesc.Width == outCacheDesc.Width
                     && colorCacheDesc.Height == outCacheDesc.Height;
            if (same) {
                bool ranPost = false;
                if (wantPost && !sharpenDead && EnsureSharpenShader(grade) && EnsureOutUav(output, outCacheDesc)) {
                    ID3D11ShaderResourceView* inSrv = (color != output) ? TryColorSrv(color, colorCacheDesc) : NULL;
                    if (!inSrv && EnsureScratch(outCacheDesc)) {
                        ctx->CopyResource(scratch, color);
                        inSrv = scratchSrv;
                    }
                    if (inSrv) {
                        ranPost = DispatchSharpen(ctx, inSrv, outCacheDesc.Width, outCacheDesc.Height,
                                                  fp.sharpness, fp.lutPreset, fp.lutStrength, fp.style, fp.colorVision, fp.grade);
                    }
                }
                if (!ranPost && output != color) ctx->CopyResource(output, color);
                lastEval = NVSDK_NGX_Result_Success;
            }
            else { lastEval = NVSDK_NGX_Result_FAIL_InvalidParameter; lastError = DLSS_ERR_PASSTHROUGH_SIZE; }
        } else if (!feature || !params) {
            lastEval = NVSDK_NGX_Result_FAIL_FeatureNotFound; lastError = (int)NVSDK_NGX_Result_FAIL_FeatureNotFound;
        } else {
            bool doPost = wantPost && !sharpenDead
                       && QueryTexDesc(output, outCacheRes, outCacheDesc)
                       && EnsureSharpenShader(grade)
                       && EnsureOutUav(output, outCacheDesc)
                       && EnsureScratch(outCacheDesc);

            NVSDK_NGX_D3D11_DLSS_Eval_Params ep = {};
            ep.Feature.pInColor = color;
            ep.Feature.pInOutput = doPost ? (ID3D11Resource*)scratch : output;
            ep.Feature.InSharpness = 0;   // deprecated in SDK 310; our own pass uses fp.sharpness
            ep.pInDepth = (ID3D11Resource*)fp.depth;
            ep.pInMotionVectors = (ID3D11Resource*)fp.mv;
            ep.InJitterOffsetX = fp.jitterX;
            ep.InJitterOffsetY = fp.jitterY;
            ep.InRenderSubrectDimensions.Width = fp.renderW;
            ep.InRenderSubrectDimensions.Height = fp.renderH;
            ep.InReset = fp.reset;
            ep.InMVScaleX = fp.mvScaleX;
            ep.InMVScaleY = fp.mvScaleY;
            ep.InPreExposure = fp.preExposure;
            ep.InFrameTimeDeltaInMsec = fp.dtMs;
            // DIAG: subrect base stays (0,0) from the zero-init; NULL when creation failed = same as mode 0.
            if (fp.biasMaskMode != 0) ep.pInBiasCurrentColorMask = BiasMask(ctx, fp.renderW, fp.renderH, fp.biasMaskMode);
            NVSDK_NGX_Result r = NGX_D3D11_EVALUATE_DLSS_EXT(ctx, feature, params, &ep);
            lastEval = r;
            if (NVSDK_NGX_FAILED(r)) lastError = (int)r;
            else if (doPost && !DispatchSharpen(ctx, scratchSrv, outCacheDesc.Width, outCacheDesc.Height,
                                                fp.sharpness, fp.lutPreset, fp.lutStrength, fp.style, fp.colorVision, fp.grade)) {
                ctx->CopyResource(output, scratch);
            }
        }
        ctx->Release();
    }

    bool ReleaseFeature() override
    {
        ReleaseSharpenViews();   // outUav/colorSrv ref Unity RTs the driver frees after this event acknowledges retirement
        ReleaseBiasMask();
        if (!feature) { featureReady = 0; return true; }
        featureReady = 0;
        if (NVSDK_NGX_FAILED(NVSDK_NGX_D3D11_ReleaseFeature(feature))) return false;
        feature = NULL;
        return true;
    }

    bool Shutdown() override
    {
        if (!ReleaseFeature()) return false;
        if (cb) { cb->Release(); cb = NULL; }
        for (int i = 0; i < 2; ++i) if (csVariant[i]) { csVariant[i]->Release(); csVariant[i] = NULL; }
        cs = NULL;
        if (sampler) { sampler->Release(); sampler = NULL; }
        if (params) { NVSDK_NGX_D3D11_DestroyParameters(params); params = NULL; }
        if (ngxInitialized) { NVSDK_NGX_D3D11_Shutdown1(device); ngxInitialized = 0; }
        if (device) { device->Release(); device = NULL; }
        Zero();
        return true;
    }
};

Device11 g_device11;

} // namespace

IDevice* MakeDevice11(void* nativeResource)
{
    if (!nativeResource) return NULL;
    ID3D11Resource* res = NULL;
    if (FAILED(((IUnknown*)nativeResource)->QueryInterface(__uuidof(ID3D11Resource), (void**)&res)) || !res) return NULL;
    res->Release();
    return &g_device11;
}
