// FgLatch.h - "SDK results decide state" (docs\DESIGN.md) without an SDK in it, so retirement_probe can drive it.
#pragma once
#include <windows.h>

// A setting the SDK is handed only when it changes (Streamline: Reflex mode + frame cap, FgStreamline.cpp ReflexApply).
// `mode` / `us` are what the SDK last ACCEPTED - that is what it has now. A refusal records nothing as applied, backs
// that same request off for kRetry asks (another request is issued at once) and counts.
// INVARIANT: `bad` = the latest ask was for a NEEDED setting and it is not in effect. It is set by a refused or
// backed-off needed ask, and cleared by (a) any accepted call, (b) an ask for what is already in effect - no call is
// made, the accepted state IS the wanted one, (c) NewChain. Without (b) one refused cap change followed by a return
// to the working cap left `bad` up for good: nothing was fed and the starvation watchdog dropped a healthy provider.
// One thread asks (main); `bad` is read on another (render), hence the interlocked writes. Zero-initialised POD.
struct FgReflexLatch
{
    enum { kRetry = 30 };
    enum { kBackoff = 0, kInEffect = 1, kAccepted = 2, kRefused = -1 };   // > 0 = the setting asked for is in effect
    int           mode;                       // last accepted (-1 = none yet)
    unsigned      us;
    int           failMode;                   // the request last refused, asks to let pass before it is issued again,
    unsigned      failUs, skip, fails;        // refusals since the last accepted call
    volatile LONG bad;

    // `call` issues the SDK call for (m, u) and returns true when the SDK accepted it; it runs only when needed.
    template <class F> int Apply(int m, unsigned u, bool needed, F call)
    {
        if (mode == m && us == u) { InterlockedExchange(&bad, 0); return kInEffect; }
        if (skip && failMode == m && failUs == u) { --skip; if (needed) InterlockedExchange(&bad, 1); return kBackoff; }
        // Accepted: `skip` is left alone - it is 0 if this was the refused request, and if it was another one the
        // refused request keeps its back-off (eOff accepted between two low-latency asks must not retry it per frame).
        if (call()) { mode = m; us = u; fails = 0; InterlockedExchange(&bad, 0); return kAccepted; }
        failMode = m; failUs = u; skip = kRetry; ++fails;
        if (needed) InterlockedExchange(&bad, 1);
        return kRefused;
    }
    // A new chain asks afresh: no back-off and no refusal of the previous one outlives it. What the SDK accepted stays
    // (the SDK is up for the process).
    void NewChain() { skip = 0; fails = 0; InterlockedExchange(&bad, 0); }
};

// FSR-FG callback Dispatch watchdog (FgFsr.cpp OnGenerate): counts consecutive non-OK Dispatches while enabled
// regardless of d->reset (AMD's proxy swapchain keeps reset=true until a Dispatch succeeds).
struct FgFsrGenWatchdog
{
    enum { kFailMax = 30 };
    volatile LONG fails;
    volatile LONG dead;

    void Reset() { InterlockedExchange(&fails, 0); }
    void Clear() { fails = 0; dead = 0; }
    bool IsDead() { return InterlockedCompareExchange(&dead, 0, 0) != 0; }
    // Returns true on the transition that trips `dead`; *outFails receives the new streak count (0 if ok or disabled).
    bool Record(bool ok, bool enabled, LONG* outFails = NULL)
    {
        if (ok) { InterlockedExchange(&fails, 0); if (outFails) *outFails = 0; return false; }
        if (!enabled) { if (outFails) *outFails = 0; return false; }
        const LONG n = InterlockedIncrement(&fails);
        if (outFails) *outFails = n;
        return n >= kFailMax && InterlockedExchange(&dead, 1) == 0;
    }
};

// XeSS-FG result helpers & generation watchdog (FgXess.cpp): config/tag calls accept non-negative warnings;
// interpolation status accepts only SUCCESS (0) or WARNING_OLD_DRIVER (2). Interpolation-skipping warnings
// (TOO_FEW_FRAMES=3, FRAMES_ID_MISMATCH=4, MISSING_PRESENT_STATUS=5, RESOURCE_SIZES_MISMATCH=6) and persistent
// GetLastPresentStatus failures count toward kFailMax.
inline bool XefgConfigOk(int r) { return r >= 0; }
inline bool XefgGenOk(int r) { return r == 0 || r == 2; }

struct FgXessGenWatchdog
{
    enum { kFailMax = 30, kErrInProgress = -9 };
    int fails;

    void Reset() { fails = 0; }
    bool RecordSetIdFail(bool lastReset) { return !lastReset && ++fails >= kFailMax; }
    // queryRc = GetLastPresentStatus result, genRc = st.frameGenResult (ignored when queryRc != 0).
    bool RecordPresent(int queryRc, int genRc, bool setIdFailed, bool lastReset)
    {
        if (setIdFailed) return false;
        if (queryRc != 0) return ++fails >= kFailMax;
        if (XefgGenOk(genRc)) { fails = 0; return false; }
        return !lastReset && genRc != kErrInProgress && ++fails >= kFailMax;
    }
};
