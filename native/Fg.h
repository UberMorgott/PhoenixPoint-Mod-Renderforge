// Fg.h - the frame-generation seam. FgHook.cpp owns the DXGI vtable patch and the present counter;
// FgHost.cpp owns the shadow swapchain and drives one IFgProvider; FgFsr/FgXess/FgStreamline implement it.
// Threads: Prepare/Generate/BeforePresent/AfterPresent on the render thread; Create/SetEnabled/Destroy on the
// MAIN thread only (FgHost.cpp: the render thread and the UI thread only DETACH a chain, never destroy it).
#pragma once

#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <stdint.h>

// Transient capability query failure (e.g. 3x/4x requested before caps could be measured): retryable, must not
// permanently block the provider for the session (matches src/Native.cs FG_ERR_CAPS_UNAVAILABLE).
enum { FG_ERR_CAPS_UNAVAILABLE = 7 };

// One line into <modDir>\renderforge_fg.log. Never throws, never allocates after the first call.
void FgLog(const char* fmt, ...);
void FgLogInit(const wchar_t* logDir);

// ---------------------------------------------------------------- hook (FgHook.cpp)

// Patch IDXGISwapChain::Present/Present1/ResizeBuffers/SetFullscreenState in the shared DXGI vtable. Idempotent;
// a partial patch is rolled back. `queue` = Unity's command queue (needed to create the throwaway swapchain the
// vtable is read from). Returns true when every slot is patched.
bool FgHookInstall(ID3D12CommandQueue* queue);
// Restores every slot that still holds our function (compare-exchange, a later hook on top of ours is left
// alone), then waits (bounded) for the hooks in flight to leave. Plugin unload only.
void FgHookRemove(void);
// Device shutdown: forgets the app swapchain and clears device-bound hook state so FG recovers on device recreation.
void FgHookResetDevice(void);
// Bracket OUR OWN swapchain creations (the child / vendor proxy chains in FgHostInit): the slots hold dxgi's
// originals while a factory call runs, so a third party that hooks "whatever the new chain's vtable points at"
// (the Steam overlay re-hooks on every CreateSwapChain*) finds dxgi, never our function - a detour on our hook
// whose stored original is our hook again is the loop that ended user crash #2. Main thread; presents in the
// window go straight to dxgi (no chain is live yet). No-ops while not installed.
void FgHookHide(void);
void FgHookShow(void);

// The application's swapchain, discovered on the first hooked Present of a chain that passes validation (same
// device as `queue`, a top-level window of this process that is not one of ours, sane size/format). The hook
// OWNS a reference; FgAppAcquire hands out another one (caller releases), FgAppIs compares without dereferencing.
IDXGISwapChain3* FgAppAcquire(HWND* hwnd, DXGI_SWAP_CHAIN_DESC1* desc);   // NULL until discovered
bool FgAppIs(IDXGISwapChain* sc);
void FgHookForgetApp(void);                     // the app HWND died (WM_NCDESTROY): rediscover on the next Present

// Presented frames per second over a 0.5 s window, counted in the hook (includes generated frames). 0 = no data.
int  FgPresentedFps(void);
long long FgPresentCount(void);

// ---------------------------------------------------------------- provider seam

// Everything a provider needs to build its own swapchain on the game's window.
struct FgSetup
{
    ID3D12Device*         device;
    ID3D12CommandQueue*   queue;
    IDXGIFactory2*        factory;
    HWND                  hwnd;
    DXGI_SWAP_CHAIN_DESC1 desc;        // FLIP_DISCARD, app format, app size, >= 3 buffers
    unsigned              multiplier;  // 2, 3 or 4 (total frames presented per rendered frame)
    const wchar_t*        dllDir;      // mod folder: where the vendor DLLs live
    unsigned              epoch;       // the chain generation being built (FgFrame::epoch of every frame fed to it)
};

// One rendered frame's inputs. Filled on the main thread by Fg_SetFrame, read on the render thread.
//
// CONVENTIONS (docs\DESIGN.md "FG input contract"): Direct3D, for a TOP-DOWN image - a frame generator warps the
// swapchain's back buffer with these inputs, so every one of them must index rows the way the back buffer does.
//   resources  the providers tag FgDepth12 / FgMv12 / FgHudless12: the host's row-FLIPPED copies of the owned twins
//              (Unity render textures are bottom-up in memory, the back buffer is top-down; FgTwins.h).
//   view/proj  row-vector matrices (clip = v * view * proj), row-major. View space left-handed: x right, y up,
//              z = camFwd - the basis camRight / camUp / camFwd span (sl_matrix_helpers.h:185-190). Clip space y up,
//              w = +z, reversed Z (near = 1): `depthInverted` / INVERTED_DEPTH / DEPTH_INVERTED. No jitter.
//   jitter     pixels, the NGX offsets, y mirrored with the rows: (-jx, +jy) of the Unity projection shear.
//   mvScale    multiplies the stored UV-space motion into render pixels, current -> previous: (-renderW, +renderH).
// PAIRING: on D3D12 the twins a list of frame N's event reads hold what Unity rendered in frame N-1 (RenderforgeNative.cpp
// PairD3D12), and so does the back buffer of frame N's Present. FgHostPrepare therefore hands the provider the block of
// the PREVIOUS event (view, proj, jitter, camera, reset, dt) next to this event's resources and frameId.
struct FgFrame
{
    ID3D12Resource* hudless;      // outRT: upscaled scene WITHOUT the HUD, output resolution (never read: presence only)
    ID3D12Resource* depth;        // depthRT, render resolution
    ID3D12Resource* mv;           // mvRT, render resolution
    float    jitterX, jitterY;
    float    mvScaleX, mvScaleY;
    float    cameraNear, cameraFar, cameraFovY;   // fov in radians
    float    dtMs;
    int      reset;
    unsigned renderW, renderH, outW, outH;
    unsigned long long frameId;
    float    view[16];            // world -> view
    float    proj[16];            // view -> clip, non-jittered
    float    camPos[3], camUp[3], camRight[3], camFwd[3];   // world space, orthonormal
    // The pacing frame this block was fed in: what IFgProvider::FrameBegin returned on the main thread at the start of
    // the frame (FgHostSetFrame stamps it). 0 = that frame was not paced on the main thread.
    unsigned paceId;
    // CHAIN EPOCH (docs\DESIGN.md "FG chain epoch"): the generation of the chain this block was fed to, stamped by
    // FgHostSetFrame under the host lock; 0 = no live chain then. A block travels to the render thread as the data of a
    // QUEUED plugin event, and the chain can be destroyed and rebuilt (multiplier change, resize) before that event
    // runs: its paceId / frameId then belong to a chain that no longer exists. The host drops such an event before it
    // touches anything (FgHostPrepare); the providers refuse a foreign epoch as a backstop.
    unsigned epoch;
};

struct IFgProvider
{
    virtual ~IFgProvider() {}
    virtual int      Id() const = 0;                    // FG_PROVIDER_*
    virtual unsigned Caps() const = 0;                  // FG_CAP_* mask, valid after Create
    virtual const char* Name() const = 0;
    // Main thread. Build the FG-owned swapchain on the host's child HWND (FgHostChildHwnd). Returns FG_OK or FG_ERR_*.
    virtual int      Create(const FgSetup& s, IDXGISwapChain4** outSwapChain) = 0;
    // Render thread, inside the DLSS_EV_FG_PREPARE render event, on a recording DIRECT command list that goes
    // through Unity's ExecuteCommandList with NO state declarations: providers read the shim-owned twins
    // (FgOwned12(), all resting in COMMON), never the Unity RTs in `f`.
    // False = nothing usable was recorded for this frame (no context/twins, a failed SDK prepare): the host then leaves
    // the frame unprepared and the next Present takes the idle path instead of generating from stale inputs.
    virtual bool     Prepare(ID3D12GraphicsCommandList* list, const FgFrame& f) = 0;
    // Render thread: no Present will consume the frames prepared so far - the host starts a new frame (every earlier
    // unpresented one is superseded) or could not submit this frame's list. Undo ALL per-frame bookkeeping that expects
    // a Present (DLSS-G's token FIFO). Default no-op.
    virtual void     DropPrepared() {}
    // Render thread, inside the Present hook, BEFORE the host copies the real frame into `shadow`.
    // `unityBackBuffer` is Unity's finished frame (state PRESENT). The provider generates its in-between
    // frame(s), presents them on `shadow` itself (same sync/flags the host will use) and returns how many it
    // presented; 0 = nothing generated this frame (the host still presents the real frame).
    virtual int      Generate(const FgFrame& f, ID3D12Resource* unityBackBuffer, IDXGISwapChain4* shadow, UINT sync, UINT pf) = 0;
    // Render thread, after the host SUBMITTED the back-buffer copy into the shadow chain's current buffer and right
    // before it presents `shadow`: the RENDERSUBMIT_END / PRESENT_START markers of DLSS-G and XeLL belong here
    // (after the last write into the proxy's back buffer). Default no-op.
    virtual void     BeforePresent() {}
    // Render thread, right after the host presented `shadow` (hr = that Present's result). Default no-op.
    virtual void     AfterPresent(HRESULT) {}
    // The queue the provider's chain presents on when it is NOT Unity's (DLSS-G: a queue from the Streamline proxy
    // device). The host then runs its back-buffer copy on it after a fence wait on Unity's queue. NULL = Unity's queue.
    virtual ID3D12CommandQueue* PresentQueue() { return NULL; }
    // Main thread. The frame-rate ceiling in PRESENTED frames per second, 0 = none. True = this provider's own latency
    // SDK enforces it (XeLL: "FPS Cap is controlled via xellSetSleepMode", other limiters "should be disabled",
    // xell_developer_guide_english.md:93-100,129) and the caller must switch its own limiter off; false = the caller
    // keeps limiting rendered frames itself.
    enum { FG_PACER_HELD = 1, FG_PACER_GENERATING = 2 };
    // The return value is the WISH being recorded, not the SDK's acceptance: who paces is decided by PacerState().
    virtual bool     SetFrameLimit(unsigned) { return false; }
    // Main thread, any time. ONE PACER (docs\DESIGN.md "One pacer at every instant"): what the SDK has ACCEPTED, never
    // what was asked. FG_PACER_HELD = the cap last given to SetFrameLimit (> 0) is in effect in this provider's latency
    // SDK right now and its sleep enforces it - only then may the caller switch its own limiter off. A cap that was
    // asked for and not (yet) accepted, refused, or backed off is NOT held. FG_PACER_GENERATING = the provider takes
    // prepared frames (the SDK accepted "frame generation on" and nothing gates the feed): the caller's own limiter,
    // while it is the pacer, divides the presented ceiling by the multiplier only then - with nothing generated,
    // rendered = presented and the ceiling applies undivided. Default: no latency SDK, always generating (FSR-FG).
    virtual int      PacerState() { return FG_PACER_GENERATING; }
    // PACING (docs\DESIGN.md "FG pacing"). Main thread, the very start of EVERY frame of a live, enabled chain - before
    // Unity samples input. `pace` = frames flow through the chain and this provider is the frame pacer: the latency
    // SDK's sleep, then SIMULATION_START. Returns that frame's id (> 0); when paced it comes back as FgFrame::paceId in
    // the Prepare of the same frame, so the render-submit / present markers and the frame's constants carry the id the
    // sleep and the simulation markers were issued with. `pace` false = nothing is fed to the chain (menu without a
    // camera, loading) and Unity's limiter paces: the provider must leave NO pacing state of its own behind (DLSS-G:
    // Reflex eOff, no frameLimitUs - the sleep and the simulation markers still go out, as the Reflex guide wants them
    // in every mode) and its id only closes the frame in SimEnd. 0 = this provider has no latency SDK, it paces on the
    // render thread (FgMainPacing() off), or it has nothing to do on an unpaced frame.
    virtual unsigned FrameBegin(bool /*pace*/) { return 0; }
    // Main thread, after LateUpdate of the frame FrameBegin opened: SIMULATION_END.
    virtual void     SimEnd(unsigned /*id*/) {}
    // The presenting thread (chain pinned), the kIdleNotify-th consecutive Present with no prepared frame (the host
    // forwards Unity's Present until frames resume): nothing goes through the provider's chain. Default no-op.
    virtual void     Idle() {}
    // The presenting thread (chain pinned), EVERY Present with no prepared frame, before the hook forwards Unity's:
    // a latency SDK opens the present of the frames it opened in FrameBegin that never reached Prepare. True = it did,
    // and the host then KEEPS THE PIN across the forwarded Present and calls AfterUnpreparedPresent right after it
    // (the present markers bracket the real Present call). Default: nothing, false.
    virtual bool     UnpreparedPresent() { return false; }
    virtual void     AfterUnpreparedPresent() {}
    // What tells such a provider that an id FrameBegin returned will never be prepared. Main thread, at the next
    // FrameBegin: nothing was fed in the frame `id` paced (no prepare event will come). A pinned thread (the render
    // thread at the end of its event, the presenting thread before UnpreparedPresent): the prepare event of the frame
    // paced `id` has run - prepared, refused, or given up before it got the pin (FgHost.cpp EventRan). Default no-ops.
    virtual void     FrameUnfed(unsigned /*id*/) {}
    virtual void     PrepareDone(unsigned /*id*/) {}
    // The quiescent point (FgHost.cpp ServeQuiescent): the presenting thread - Unity's D3D12 submission thread -
    // inside the Present hook, chain pinned, before the host queues anything of this Present. WantsQuiescent: an SDK
    // call is pending that needs the GPU work finished first (xellSetSleepMode, xell guide :131). The host then
    // proves Unity's queue retired (D3D12Ring::DrainQueue; nothing new can be submitted while this thread sits here)
    // and calls Quiescent; without that proof it does NOT call it and the request stays pending. Quiescent false =
    // the provider could not act either (still pending, the host backs off like after a failed drain). Served only
    // for a provider that presents on Unity's queue (PresentQueue() NULL). Defaults: nothing wanted.
    virtual bool     WantsQuiescent() { return false; }
    virtual bool     Quiescent() { return true; }
    // Main thread. Latency SDK statistics, one line ("" = none).
    virtual void     Stats(char* buf, int cap) { if (cap > 0) buf[0] = 0; }
    // True once the provider tripped its consecutive-failure limit and stopped preparing frames for this chain.
    virtual bool     Dead() { return false; }
    // Main thread.
    virtual void     SetEnabled(bool on) = 0;
    // Teardown order of the host's proxy reference (FgHost.cpp DestroyChain): false = released BEFORE Destroy, true =
    // released AFTER Destroy succeeded, as the last reference to the proxy.
    virtual bool     ProxyOutlivesDestroy() { return false; }
    // Main thread, chain detached, the host's shadow reference already released. True = gone, the singleton is
    // reusable. False = the SDK refused (DLSS-G still on, proxy references outstanding): handles are RETAINED and
    // the host retries on its next pump; `force` = give up, leak what the SDK holds and reset anyway.
    virtual bool     Destroy(bool force) = 0;
};

// The live upscaler backend's owned twins (RenderforgeNative.cpp); NULL when no D3D12 backend is up.
struct OwnedSet12;
const OwnedSet12* FgOwned12(void);
// Render thread, inside Prepare only: the inputs to tag - the host's row-flipped (top-down) copies of the owned twins,
// written on the prep list right before Prepare (FgTwins.h), all resting in COMMON. The hud-less colour is ALWAYS in
// the app back buffer's format (an FP16 out is sRGB-encoded into 8 bits on the way); NULL when no such copy exists
// this frame (*fmt then says what the out twin is). Depth is R32_FLOAT, motion vectors R16G16_FLOAT, render size;
// NULL = no usable inputs this frame (Prepare returns false).
ID3D12Resource* FgHudless12(DXGI_FORMAT* fmt);
// Render thread, inside Prepare: whether this frame was tagged with a hud-less colour. Without one the generator
// interpolates the back buffer, with everything Unity drew after the upscale in it (Fg_Hudless).
void FgNoteHudless(bool tagged);
ID3D12Resource* FgDepth12(void);
ID3D12Resource* FgMv12(void);

// Diagnostic capture (Fg_Capture): ONE prepared frame exactly as the provider was fed it - the constants it sent
// (noted by the provider itself inside Prepare) and the raw memory of every tagged resource plus Unity's back buffer
// of the Present that carries the frame. Render thread; a note outside an armed Prepare is dropped.
bool FgCaptureArmed(void);
void FgCaptureNote(const char* fmt, ...);                 // one "key=value" line
void FgCaptureFloats(const char* key, const float* v, int n);
int  FgHostCapture(const wchar_t* dir);                   // main thread: arm (0 = no live chain or one still pending)
int  FgHostCaptureStatus(void);                           // 0 idle, 1 armed, 2 constants noted, 3 written, -1 failed

IFgProvider* MakeFgProviderNone(void);
IFgProvider* MakeFgProviderFsr(void);
IFgProvider* MakeFgProviderXess(void);      // XeSS-FG + XeLL on the child HWND (FgXess.cpp)
IFgProvider* MakeFgProviderStreamline(void); // DLSS-G / MFG via Streamline 2.14.16 manual hooking on the child HWND (FgStreamline.cpp)

// ---------------------------------------------------------------- our own HWND (FgWnd.cpp)

// Subclass `parent` and create a WS_CHILD window covering its client area on the parent's thread. Returns NULL on
// failure. Idempotent while the child exists. A different parent restores the previous one's WndProc first.
HWND FgWndCreate(HWND parent);
void FgWndDestroy(void);                     // any thread: hides now, destroys on the UI thread
HWND FgWndChild(void);                       // the live child, NULL when none
void FgWndShow(bool show);                   // any thread: hide the child (Unity's own chain shows through) / show it again
bool FgWndIsOurs(HWND h);                    // a window of our child class (the hook never adopts a chain on it)
void FgWndUnload(void);                      // plugin unload: destroy the child, restore the subclass, unregister the class
int  FgHostWatchdogStop(void);               // device shutdown / plugin unload: join the present watchdog thread, 1 = gone (FgHost.cpp)
struct FgWndProbe
{
    HWND  parent, child, focus, foreground;  // focus/foreground as seen from the UI thread
    int   hit;                               // WM_NCHITTEST at the client centre (HTTRANSPARENT = -1)
    unsigned long createErr;                 // GetLastError of the failed CreateWindowExW / subclass, else 0
};
const FgWndProbe* FgWndProbeNow(void);       // samples on the UI thread (bounded wait), returns the cache

// ---------------------------------------------------------------- host (FgHost.cpp)

// Main thread. Refuses (FG_ERR_NO_SWAPCHAIN, caller retries) while a detached chain still awaits destruction.
int  FgHostInit(int provider, unsigned multiplier, const wchar_t* dllDir);
// Main thread. The gate closes at once; the provider's own switch (IFgProvider::SetEnabled) runs only with the chain
// pinned by the main thread, and the gate opens after it. A thread still inside the chain = the switch is DEFERRED to
// the next FgHostPump, never issued next to it.
void FgHostSetEnabled(int on);
// Main thread. Stores the block in a ring and returns its address: the driver passes it as the `data` of that frame's
// DLSS_EV_FG_PREPARE, so the render thread knows WHICH frame an event belongs to (the main thread runs ahead of it).
// The Unity RTs of the latest block are retained until overwritten.
const FgFrame* FgHostSetFrame(const FgFrame& f);
void FgHostPrepare(const FgFrame* ev);       // render thread, DLSS_EV_FG_PREPARE; ev = that event's block (NULL = latest)
// Main thread, every frame (Fg_Pump): destroys a chain that was detached by the render/UI thread. Returns 1 when
// no chain is alive or detached afterwards.
int  FgHostPump(void);
// Main thread. Non-blocking teardown (0 ms wait): 1 = destroyed (or none), 0 = still pinned or retiring (pump retries).
int  FgHostShutdown(void);
// Device shutdown / plugin unload: bounded synchronous teardown (waits up to `waitMs` for unpin and GPU idle).
int  FgHostShutdownSync(DWORD waitMs);
void FgHostTearDown(const char* why);        // any thread: DETACH only (Fg_Alive -> 0, the driver's pump destroys, then rebuilds)
int  FgHostRetired(void);                    // 1 only after detached teardown completed
int  FgHostAlive(void);                      // 1 while a live chain exists
unsigned FgHostCaps(void);
// Ordinary CreateSwapChainForHwnd on the host's child window (the pass-through provider's chain).
int  FgHostCreateChildSwapChain(const FgSetup& s, IDXGISwapChain4** out);
// Our child HWND (FgWnd.cpp) for a provider that builds the swapchain ITSELF (every vendor proxy chain). NULL when
// the child cannot be made.
HWND FgHostChildHwnd(const FgSetup& s);
int  FgHostProvider(void);
// Main thread. Both return the live provider's PacerState() (FG_PACER_* bits; 0 = no live chain): SetFrameLimit records
// the presented-fps ceiling wanted first, PacerState only reads. The driver polls PacerState every frame and re-decides
// who paces whenever it changes (FrameGen.FrameStart -> RenderforgeMod.ApplyFrameRate).
int  FgHostSetFrameLimit(unsigned presentedFps);
int  FgHostPacerState(void);
// Main thread, start of the managed frame / end of LateUpdate (IFgProvider::FrameBegin / SimEnd on the live, enabled
// provider). `pace` 0 = this frame is not paced (no frames flow): the provider only keeps its SDK's per-frame calls
// going (IFgProvider::FrameBegin) and the previous frame's pace id is forgotten. Returns the pace id (0 = not paced
// here); FgHostSetFrame stamps it into the frame's block.
unsigned FgHostFrameBegin(int pace);
void FgHostSimEnd(void);
// Main thread. Frames the live chain prepared so far (provider Prepare recorded + submitted); restarts with a chain.
unsigned FgHostPreparedCount(void);
// Main thread. The live chain's last Prepare: 1 = hud-less colour tagged, 0 = not, -1 = no Prepare yet / no chain since.
int FgHostHudless(void);
// Test lever (Fg_TestFailPrepare): every provider Prepare counts as failed while on - the "native prepare fails for
// good" state the managed driver must notice (FrameGen starvation watchdog).
void FgHostTestFailPrepare(int on);
// Test lever, RENDERFORGE_FG_TEST_SDK_FAIL="<call>[,<count>][,skip=<n>]" (read once in FgHostInit; unset = one
// predictable branch per call site): true = the provider must NOT make the named SDK call and act as if it had
// returned an error. <call>: xell_mode (xellSetSleepMode), xefg_enable (xefgSwapChainSetEnabled(1)), sl_options
// (slDLSSGSetOptions from Prepare), sl_reflex (slReflexSetOptions; sl_reflex@<frameLimitUs> = only the requests for
// that cap, e.g. sl_reflex@6944 = 144 fps), fsr_configure (ffxConfigure in Prepare). <count> = that many calls fail,
// omitted = every call; skip=<n> = the first n matching calls go through first (a mid-run failure). Any thread.
bool FgTestSdkFail(const char* what);
// Where the latency SDK sleeps: 1 = main thread at frame start (production), 0 = render thread inside Prepare (the
// placement before 2026-10-12, kept as a diagnostic A/B). The providers read it at Create; FgSetMainPacing: main thread.
bool FgMainPacing(void);
void FgSetMainPacing(bool on);
const char* FgHostLatency(void);             // main thread: the live provider's Stats line (static buffer)
const char* FgHostStatus(void);
const char* FgHostReason(void);              // why the last Init failed, static text or ""

// Called from the Present hook BEFORE it forwards Unity's Present (the hook is the only place that presents
// Unity's chain, exactly once per call, on every path). Never presents Unity's chain itself.
//   FG_PRESENT_SHADOW   the shadow chain carried this frame: the hook presents Unity's chain with sync 0 and only
//                       ALLOW_TEARING/RESTART kept, and reports the result to FgHostAfterUnityPresent;
//   FG_PRESENT_FORWARD  the hook forwards the call unchanged;
//   FG_PRESENT_HELD     the same, AND the chain is still pinned by this thread: the hook MUST call
//                       FgHostAfterForwardedPresent right after the forwarded Present (it unpins).
enum { FG_PRESENT_FORWARD = 0, FG_PRESENT_SHADOW = 1, FG_PRESENT_HELD = 2 };
int  FgHostOnPresent(IDXGISwapChain* app, UINT syncInterval, UINT flags);
void FgHostAfterUnityPresent(HRESULT hr);    // hook, after the Unity Present of a handled frame (failure/occlusion detaches)
void FgHostAfterForwardedPresent(void);      // hook, after the forwarded Present of an FG_PRESENT_HELD frame
// Called from the ResizeBuffers hook before the original runs.
void FgHostOnResize(unsigned w, unsigned h);
// Add n presented frames to the counter (providers report their generated frames through this).
void FgPresentedAdd(int n);
