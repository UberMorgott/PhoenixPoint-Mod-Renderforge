// D3D12Owned.h - the shim-owned per-frame resources on D3D12 and the resource-state contract around them.
//
// WHY: Unity 2019.4's D3D12 resource-state tracker is not a partner a vendor SDK can work with. Measured with the
// debug layer (2026-09-02): the pre-state of a Unity RenderTexture handed to our list varied per frame
// (RENDER_TARGET, GENERIC_READ, COPY_DEST, DEPTH_WRITE on the same RT), so every barrier NGX/FSR/XeSS recorded on
// it - and every StateBefore we could hard-code - mismatched (id=527). So the shim OWNS the four resources the SDKs
// touch, and a Unity RenderTexture is only ever the SOURCE or DESTINATION of a CopyResource in our list. A copy is
// the one operation whose states are fixed (COPY_SOURCE / COPY_DEST), and those are exactly what we declare to
// IUnityGraphicsD3D12v5::ExecuteCommandList as expected == current, so Unity transitions its RT into that state
// before our list and its tracker agrees with reality after it (measured: zero id=527/538 on our list, see
// docs\DESIGN.md "D3D12 resource states").
//
// Why not Unity-side copies: CommandBuffer.CopyTexture refuses a Texture2D.CreateExternalTexture wrapper under D3D12
// ("can only copy between same texture format groups (d3d12 base formats: src=27 dst=0)" - Unity records base
// format 0 for an external resource), and CreateExternalTexture views the resource with its own format, so a
// TYPELESS one removes the device (id=28). Measured 2026-09-02, both dead ends.
//
// Unity does NOT transition a RenderTexture to the `expected` state we declare (2019.4 v5; measured 2026-09-02 with
// the debug layer: our CopyResource found the RTs in the state Unity's LAST use left them in, every frame). That
// state is deterministic per RT because the driver uses each RT the same way every frame:
//   colorRT  = the scene camera's target             -> RENDER_TARGET   (623/628 frames; 5x DEPTH_WRITE = Unity's own
//   depthRT  = target of Blit(Depth -> depthRT)      -> RENDER_TARGET    illegal barrier on it, id=524, not ours)
//   mvRT     = target of CopyTexture(MotionVectors)  -> COPY_DEST        (614/614)
//   outRT    = source of the present camera's Blit   -> GENERIC_READ     (617/617, incl. the first frame after creation)
// So our list transitions the Unity RTs from those states itself, copies, and puts them BACK, and declares
// expected == current == that same state, so Unity's tracker keeps believing what is true.
//
// Contract, per frame, inside ONE ring list (D3D11 untouched):
//   Unity colorRT / depthRT / mvRT : pre-state -> COPY_SOURCE (copy in) -> pre-state
//   Unity outRT                    : GENERIC_READ -> COPY_DEST (copy out) -> GENERIC_READ
//   owned colorIn/depthIn/mvIn      : COMMON -> COPY_DEST (copy in) -> NON_PIXEL_SHADER_RESOURCE (SDK) -> COMMON
//   owned out                       : COMMON -> UNORDERED_ACCESS (SDK, + our sharpen pass) -> COPY_SOURCE (copy out) -> COMMON
// Every owned resource starts and ends each list in COMMON, the state it was created in, so nothing depends on
// what happened in any other list. Formats: owned colour/out clone the Unity RT's format family as a fully typed
// UNORM/FLOAT (R8G8B8A8_TYPELESS -> R8G8B8A8_UNORM etc.), which CopyResource accepts (same family) and which every
// SDK can view; depth is R32_FLOAT, motion vectors R16G16_FLOAT.
#pragma once

#include <d3d12.h>
#include "unity/IUnityInterface.h"
#include "unity/IUnityGraphicsD3D12.h"
#include "D3D12Ring.h"

struct OwnedSet12
{
    static const D3D12_RESOURCE_STATES kInSdk  = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    static const D3D12_RESOURCE_STATES kOutSdk = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    // The measured pre-states of the driver's Unity RTs (see the header). ponytail: constants, measured once on
    // Unity 2019.4.31; if the driver's use of an RT changes, the debug layer names the new state (id=527/538 on
    // 'Renderforge ring N') and these move with it.
    static const D3D12_RESOURCE_STATES kUnityColor = D3D12_RESOURCE_STATE_RENDER_TARGET;
    static const D3D12_RESOURCE_STATES kUnityDepth = D3D12_RESOURCE_STATE_RENDER_TARGET;
    static const D3D12_RESOURCE_STATES kUnityMv    = D3D12_RESOURCE_STATE_COPY_DEST;
    static const D3D12_RESOURCE_STATES kUnityOut   = D3D12_RESOURCE_STATE_GENERIC_READ;

    ID3D12Resource* color;
    ID3D12Resource* depth;
    ID3D12Resource* mv;
    ID3D12Resource* out;
    unsigned w, h, outW, outH;
    DXGI_FORMAT fmt, outFmt;
    ID3D12Resource* lastUnityColor;
    ID3D12Resource* lastUnityOut;
    bool lastSrgbIn;
    UINT64 serial;                  // globally unique per allocation; lets SharpenPass12 cache SRV/UAV safely

    OwnedSet12() { Zero(); }
    void Zero()
    {
        color = depth = mv = out = NULL; w = h = outW = outH = 0; fmt = outFmt = DXGI_FORMAT_UNKNOWN;
        lastUnityColor = lastUnityOut = NULL; lastSrgbIn = false; serial = 0;
    }

    static D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* res, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        D3D12_RESOURCE_BARRIER b = {};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = res;
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        return b;
    }

    static void Barrier(ID3D12GraphicsCommandList* cl, ID3D12Resource* res, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        if (!res || from == to) return;
        D3D12_RESOURCE_BARRIER b = Transition(res, from, to);
        cl->ResourceBarrier(1, &b);
    }

    // A fully typed twin of a Unity RT format: CopyResource needs the same family, the SDKs need a typed view.
    // srgb (DLSS_F_SRGB_VIEWS, colour-in twin only): keep/make the 8-bit twin *_UNORM_SRGB so the SDK's SRV decodes the
    // sRGB-encoded bytes to linear instead of reading them raw. The out twin never takes it: D3D12 has no sRGB UAV, so
    // the SDK writes LINEAR values into a UNORM out, and the driver tags Unity's outRT sRGB so the present Blit encodes
    // (DlssDriver.cs StartGeneration). NGX (pInColor), ffx (ffxApiGetResourceDX12 -> ffxApiGetSurfaceFormatDX12,
    // ffx_api_dx12.h:128 = FFX_API_SURFACE_FORMAT_R8G8B8A8_SRGB) and XeSS (pColorTexture) all view the resource's own
    // format, so the resource format IS the view format.
    static DXGI_FORMAT Typed(DXGI_FORMAT f, bool srgb = false)
    {
        switch (f) {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return srgb ? DXGI_FORMAT_B8G8R8A8_UNORM_SRGB : DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS:  return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R32_TYPELESS:          return DXGI_FORMAT_R32_FLOAT;
        case DXGI_FORMAT_R16G16_TYPELESS:       return DXGI_FORMAT_R16G16_FLOAT;
        default: return f;
        }
    }

    static ID3D12Resource* Make(ID3D12Device* dev, unsigned w, unsigned h, DXGI_FORMAT fmt, bool uav, const wchar_t* name)
    {
        D3D12_HEAP_PROPERTIES hp = {};
        hp.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC d = {};
        d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        d.Width = w; d.Height = h; d.DepthOrArraySize = 1; d.MipLevels = 1; d.Format = fmt;
        d.SampleDesc.Count = 1; d.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
        d.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
        ID3D12Resource* r = NULL;
        if (FAILED(dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, D3D12_RESOURCE_STATE_COMMON, NULL, IID_PPV_ARGS(&r)))) return NULL;
        r->SetName(name);   // debug-layer messages then name OUR resource instead of "RenderTexture-2D-..."
        return r;
    }

    static UINT64 NextSerial()
    {
        static volatile LONG64 s_nextSerial = 0;
        return (UINT64)InterlockedIncrement64(&s_nextSerial);
    }

    // Sized/formatted after the Unity RTs of this frame; idempotent while they do not change. A change waits for
    // every list still referencing the old set before it is released (render thread). A flipped srgbIn changes cf,
    // so the twins are re-created through the same path.
    bool Ensure(ID3D12Device* dev, D3D12Ring& ring, ID3D12Resource* unityColor, ID3D12Resource* unityOut,
                bool srgbIn = false)
    {
        if (color && lastUnityColor == unityColor && lastUnityOut == unityOut && lastSrgbIn == srgbIn) return true;
        D3D12_RESOURCE_DESC cd = unityColor->GetDesc(), od = unityOut->GetDesc();
        DXGI_FORMAT cf = Typed(cd.Format, srgbIn), of = Typed(od.Format);
        unsigned cw = (unsigned)cd.Width, ch = cd.Height, ow = (unsigned)od.Width, oh = od.Height;
        if (color && fmt == cf && outFmt == of && w == cw && h == ch && outW == ow && outH == oh) {
            lastUnityColor = unityColor; lastUnityOut = unityOut; lastSrgbIn = srgbIn;
            return true;
        }
        if ((color || out) && !ring.WaitIdle()) return false;
        Release();
        fmt = cf; outFmt = of; w = cw; h = ch; outW = ow; outH = oh;
        color = Make(dev, cw, ch, cf, false, L"Renderforge colorIn");
        depth = Make(dev, cw, ch, DXGI_FORMAT_R32_FLOAT, false, L"Renderforge depthIn");
        mv    = Make(dev, cw, ch, DXGI_FORMAT_R16G16_FLOAT, false, L"Renderforge mvIn");
        out   = Make(dev, ow, oh, of, true, L"Renderforge out");
        if (!color || !depth || !mv || !out) { Release(); return false; }
        serial = NextSerial();
        lastUnityColor = unityColor; lastUnityOut = unityOut; lastSrgbIn = srgbIn;
        return true;
    }

    // Output-only twin for pure passthrough post-processing: skips allocating unused color/depth/mv twins.
    bool EnsureOut(ID3D12Device* dev, D3D12Ring& ring, ID3D12Resource* unityOut)
    {
        if (out && lastUnityOut == unityOut) return true;
        D3D12_RESOURCE_DESC od = unityOut->GetDesc();
        DXGI_FORMAT of = Typed(od.Format);
        unsigned ow = (unsigned)od.Width, oh = od.Height;
        if (out && outFmt == of && outW == ow && outH == oh) { lastUnityOut = unityOut; return true; }
        if ((color || out) && !ring.WaitIdle()) return false;
        Release();
        outFmt = of; outW = ow; outH = oh;
        out = Make(dev, ow, oh, of, true, L"Renderforge out");
        if (!out) { Release(); return false; }
        serial = NextSerial();
        lastUnityOut = unityOut;
        return true;
    }

    void Release()
    {
        if (color) color->Release();
        if (depth) depth->Release();
        if (mv)    mv->Release();
        if (out)   out->Release();
        Zero();
    }

    // The Unity RTs are in their pre-states before AND after our list (we put them back), and that is what Unity's
    // tracker is told. Depth/mv are NULL in passthrough.
    static int Declare(UnityGraphicsD3D12ResourceState* st, ID3D12Resource* uColor, ID3D12Resource* uDepth, ID3D12Resource* uMv, ID3D12Resource* uOut)
    {
        int n = 0;
        ID3D12Resource* res[4] = { uColor, uDepth, uMv, uOut };
        D3D12_RESOURCE_STATES pre[4] = { kUnityColor, kUnityDepth, kUnityMv, kUnityOut };
        for (int i = 0; i < 4; ++i) if (res[i]) { st[n].resource = res[i]; st[n].expected = st[n].current = pre[i]; ++n; }
        return n;
    }

    // Copy a Unity RT (in `pre`) into `dst` (ours, COMMON), leaving both where the caller wants them.
    static void CopyFromUnity(ID3D12GraphicsCommandList* cl, ID3D12Resource* dst, D3D12_RESOURCE_STATES dstAfter,
                              ID3D12Resource* src, D3D12_RESOURCE_STATES pre)
    {
        Barrier(cl, src, pre, D3D12_RESOURCE_STATE_COPY_SOURCE);
        Barrier(cl, dst, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
        cl->CopyResource(dst, src);
        Barrier(cl, src, D3D12_RESOURCE_STATE_COPY_SOURCE, pre);
        Barrier(cl, dst, D3D12_RESOURCE_STATE_COPY_DEST, dstAfter);
    }

    // Unity RTs -> owned inputs, then the inputs and the output into the SDK states.
    // Batched barriers let all three CopyResource calls overlap on the GPU instead of serializing 3x.
    void Enter(ID3D12GraphicsCommandList* cl, ID3D12Resource* uColor, ID3D12Resource* uDepth, ID3D12Resource* uMv)
    {
        D3D12_RESOURCE_BARRIER pre[6] = {
            Transition(uColor, kUnityColor, D3D12_RESOURCE_STATE_COPY_SOURCE),
            Transition(color,  D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST),
            Transition(uDepth, kUnityDepth, D3D12_RESOURCE_STATE_COPY_SOURCE),
            Transition(depth,  D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST),
            Transition(uMv,    kUnityMv,    D3D12_RESOURCE_STATE_COPY_SOURCE),
            Transition(mv,     D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST),
        };
        cl->ResourceBarrier(6, pre);
        cl->CopyResource(color, uColor);
        cl->CopyResource(depth, uDepth);
        cl->CopyResource(mv,    uMv);
        D3D12_RESOURCE_BARRIER post[7] = {
            Transition(uColor, D3D12_RESOURCE_STATE_COPY_SOURCE, kUnityColor),
            Transition(color,  D3D12_RESOURCE_STATE_COPY_DEST,   kInSdk),
            Transition(uDepth, D3D12_RESOURCE_STATE_COPY_SOURCE, kUnityDepth),
            Transition(depth,  D3D12_RESOURCE_STATE_COPY_DEST,   kInSdk),
            Transition(uMv,    D3D12_RESOURCE_STATE_COPY_SOURCE, kUnityMv),
            Transition(mv,     D3D12_RESOURCE_STATE_COPY_DEST,   kInSdk),
            Transition(out,    D3D12_RESOURCE_STATE_COMMON,      kOutSdk),
        };
        cl->ResourceBarrier(7, post);
    }

    // Inputs back to COMMON; owned output -> Unity's outRT (put back into its pre-state), out back to COMMON.
    // Starts from the SDK states (NGX and ffx restore them, XeSS never changes them).
    void Leave(ID3D12GraphicsCommandList* cl, ID3D12Resource* uOut)
    {
        D3D12_RESOURCE_BARRIER pre[5] = {
            Transition(color, kInSdk,    D3D12_RESOURCE_STATE_COMMON),
            Transition(depth, kInSdk,    D3D12_RESOURCE_STATE_COMMON),
            Transition(mv,    kInSdk,    D3D12_RESOURCE_STATE_COMMON),
            Transition(out,   kOutSdk,   D3D12_RESOURCE_STATE_COPY_SOURCE),
            Transition(uOut,  kUnityOut, D3D12_RESOURCE_STATE_COPY_DEST),
        };
        cl->ResourceBarrier(5, pre);
        cl->CopyResource(uOut, out);
        D3D12_RESOURCE_BARRIER post[2] = {
            Transition(uOut, D3D12_RESOURCE_STATE_COPY_DEST,   kUnityOut),
            Transition(out,  D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_COMMON),
        };
        cl->ResourceBarrier(2, post);
    }

    // Passthrough (DebugView): Unity colorRT -> Unity outRT directly, same-size, both put back.
    static void Passthrough(ID3D12GraphicsCommandList* cl, ID3D12Resource* uColor, ID3D12Resource* uOut)
    {
        D3D12_RESOURCE_BARRIER pre[2] = {
            Transition(uColor, kUnityColor, D3D12_RESOURCE_STATE_COPY_SOURCE),
            Transition(uOut,   kUnityOut,   D3D12_RESOURCE_STATE_COPY_DEST),
        };
        cl->ResourceBarrier(2, pre);
        cl->CopyResource(uOut, uColor);
        D3D12_RESOURCE_BARRIER post[2] = {
            Transition(uColor, D3D12_RESOURCE_STATE_COPY_SOURCE, kUnityColor),
            Transition(uOut,   D3D12_RESOURCE_STATE_COPY_DEST,   kUnityOut),
        };
        cl->ResourceBarrier(2, post);
    }
};
