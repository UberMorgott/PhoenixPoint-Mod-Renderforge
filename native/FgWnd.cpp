// FgWnd.cpp - an HWND of our own inside the game window. DXGI refuses a second CreateSwapChainForHwnd on the
// window Unity's flip-model chain already owns (E_ACCESSDENIED, measured), and every vendor FG SDK creates its
// swapchain on an HWND, so the host owns a WS_CHILD window that covers the parent's client area and creates the
// shadow chain there. Same thread as the parent (created from inside a subclassed WndProc), so WM_NCHITTEST ->
// HTTRANSPARENT hands every mouse message to Unity and keyboard focus never moves.
//
// The subclass stays installed for the window's lifetime (restoring GWLP_WNDPROC after someone else subclassed on
// top of us would cut their chain) except when the parent changes or the plugin unloads: then it is restored IF we
// are still the top of the chain. WM_NCDESTROY drops the state so a recreated Unity window is subclassed afresh.
// Destroying the child must happen on the window's thread, so teardown posts a message; other threads only hide it.
// g_parent / g_child / g_origProc are touched from the UI, render and main threads: one SRWLOCK guards them.
#include "Fg.h"

namespace {

const UINT WM_RF_CREATE  = WM_APP + 0x51;   // wParam = 0; lResult = child HWND
const UINT WM_RF_DESTROY = WM_APP + 0x52;
const UINT WM_RF_PROBE   = WM_APP + 0x53;   // samples hit-test + focus on the UI thread

const wchar_t kClass[] = L"RenderforgeFgWnd";
const wchar_t kOrigProp[] = L"RenderforgeFgOrigProc"; // per-HWND original WNDPROC; survives Unsubclass() if an overlay sits above us

SRWLOCK g_lock = SRWLOCK_INIT;
HWND    g_parent = NULL;
HWND    g_child = NULL;
enum { kPendingMax = 16 };
HWND    g_pendingDestroy[kPendingMax] = {};  // children posted for async destroy; synchronously drained in FgWndUnload
int     g_shown = 1;                         // FgWndShow state: FitChild must not re-show a child the host hid
FgWndProbe g_probe = {};

struct Locked
{
    Locked()  { AcquireSRWLockExclusive(&g_lock); }
    ~Locked() { ReleaseSRWLockExclusive(&g_lock); }
};

void AddPendingLocked(HWND c)
{
    if (!c) return;
    int freeSlot = -1;
    for (int i = 0; i < kPendingMax; ++i) {
        if (g_pendingDestroy[i] == c) return;
        if (!g_pendingDestroy[i] && freeSlot < 0) freeSlot = i;
    }
    if (freeSlot >= 0) g_pendingDestroy[freeSlot] = c;
}

void RemovePendingLocked(HWND c)
{
    for (int i = 0; i < kPendingMax; ++i)
        if (g_pendingDestroy[i] == c) g_pendingDestroy[i] = NULL;
}

HWND Parent() { Locked lk; return g_parent; }
HWND Child()  { Locked lk; return g_child; }

LRESULT CALLBACK ChildProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    switch (m) {
    case WM_RF_DESTROY:    DestroyWindow(h); return 0;
    case WM_NCHITTEST:     return HTTRANSPARENT;          // mouse goes to the parent (same thread)
    case WM_ERASEBKGND:    return 1;
    case WM_PAINT:         ValidateRect(h, NULL); return 0;
    case WM_SETFOCUS:      { HWND p = Parent(); if (p) SetFocus(p); return 0; }
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
    case WM_DESTROY:       { Locked lk; if (h == g_child) g_child = NULL; RemovePendingLocked(h); return 0; }
    }
    return DefWindowProcW(h, m, w, l);
}

void FitChild()
{
    HWND c = Child(), p = Parent();
    if (!c || !p) return;
    RECT r; GetClientRect(p, &r);
    SetWindowPos(c, HWND_TOP, 0, 0, r.right - r.left, r.bottom - r.top, SWP_NOACTIVATE | (g_shown ? SWP_SHOWWINDOW : SWP_HIDEWINDOW));
}

LRESULT CALLBACK ParentProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    WNDPROC orig = (WNDPROC)GetPropW(h, kOrigProp);
    if (m == WM_NCDESTROY) {
        // Unity is recreating its HWND: the child died with it (DestroyWindow destroys children first), the
        // subclass dies here, and the chain built on this window goes with them. DETACH only - the main thread's
        // pump destroys the chain; never a vendor teardown or a wait for the render thread on the UI thread.
        RemovePropW(h, kOrigProp);
        bool wasActive = false;
        {
            Locked lk;
            if (h == g_parent) { g_child = NULL; g_parent = NULL; wasActive = true; }
        }
        if (wasActive) {
            FgLog("wnd: parent %p WM_NCDESTROY", (void*)h);
            FgHostTearDown("parent WM_NCDESTROY");
            FgHookForgetApp();
        }
        return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);
    }
    // If Unsubclass left ParentProc in an overlay's chain (detached from g_parent), forward passively.
    if (h != Parent()) return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);

    switch (m) {
    case WM_RF_CREATE: {
        if (HWND c = Child()) return (LRESULT)c;
        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.style = CS_OWNDC;
        wc.lpfnWndProc = ChildProc;
        wc.hInstance = GetModuleHandleW(NULL);
        wc.lpszClassName = kClass;
        RegisterClassExW(&wc);                              // duplicate registration is harmless
        g_shown = 1;
        SetWindowLongPtrW(h, GWL_STYLE, GetWindowLongPtrW(h, GWL_STYLE) | WS_CLIPCHILDREN);
        RECT r; GetClientRect(h, &r);
        // Presentation surface only: disabling input is stronger than relying on WM_SETFOCUS/WM_MOUSEACTIVATE after
        // creation, and NOACTIVATE prevents ShowWindow/third-party swapchain code from activating it meanwhile.
        HWND c = CreateWindowExW(WS_EX_NOPARENTNOTIFY | WS_EX_NOACTIVATE, kClass, kClass,
                                 WS_CHILD | WS_VISIBLE | WS_DISABLED,
                                 0, 0, r.right - r.left, r.bottom - r.top, h, NULL, wc.hInstance, NULL);
        g_probe.createErr = c ? 0 : GetLastError();
        { Locked lk; g_child = c; }
        FitChild();
        return (LRESULT)c;
    }
    case WM_RF_PROBE: {
        RECT r; GetClientRect(h, &r);
        POINT c = { (r.right - r.left) / 2, (r.bottom - r.top) / 2 };
        ClientToScreen(h, &c);
        HWND child = Child();
        g_probe.hit = child ? (int)SendMessageW(child, WM_NCHITTEST, 0, MAKELPARAM(c.x, c.y)) : 0;
        g_probe.focus = GetFocus();
        g_probe.foreground = GetForegroundWindow();
        g_probe.child = child;
        return 0;
    }
    case WM_SIZE:
        if (w == SIZE_MINIMIZED || w == SIZE_RESTORED || w == SIZE_MAXIMIZED)
            FgLog("wnd: parent %p WM_SIZE %s %ux%u", (void*)h, w == SIZE_MINIMIZED ? "MINIMIZED" : w == SIZE_RESTORED ? "RESTORED" : "MAXIMIZED", (unsigned)LOWORD(l), (unsigned)HIWORD(l));
        FitChild();
        break;
    case WM_WINDOWPOSCHANGED:
        FitChild();
        break;
    case WM_ACTIVATE:
        FgLog("wnd: parent %p WM_ACTIVATE %u minimized %u", (void*)h, (unsigned)LOWORD(w), (unsigned)HIWORD(w));
        break;
    case WM_ACTIVATEAPP:
        FgLog("wnd: parent %p WM_ACTIVATEAPP %u", (void*)h, (unsigned)w);
        break;
    case WM_DISPLAYCHANGE:
    case WM_DPICHANGED:
        FgHostTearDown(m == WM_DISPLAYCHANGE ? "WM_DISPLAYCHANGE" : "WM_DPICHANGED");   // the driver rebuilds (Fg_Alive -> 0)
        break;
    }
    return orig ? CallWindowProcW(orig, h, m, w, l) : DefWindowProcW(h, m, w, l);
}

// Bounded cross-thread SendMessage: direct call on the window's own thread, else waits at most `ms`.
bool Send(UINT m, DWORD ms, LRESULT* out)
{
    DWORD_PTR res = 0;
    HWND p = Parent();
    if (!p) return false;
    LRESULT ok = SendMessageTimeoutW(p, m, 0, 0, SMTO_ABORTIFHUNG | SMTO_BLOCK, ms, &res);
    if (out) *out = (LRESULT)res;
    return ok != 0;
}

// Put the parent's own WndProc back if we are still the top of its chain; otherwise leave kOrigProp on the HWND so
// ParentProc keeps forwarding safely until WM_NCDESTROY.
void Unsubclass()
{
    HWND p;
    { Locked lk; p = g_parent; g_parent = NULL; }
    if (!p || !IsWindow(p)) return;
    WNDPROC orig = (WNDPROC)GetPropW(p, kOrigProp);
    if (!orig) return;
    if ((WNDPROC)GetWindowLongPtrW(p, GWLP_WNDPROC) == ParentProc) {
        SetLastError(0);
        if (SetWindowLongPtrW(p, GWLP_WNDPROC, (LONG_PTR)orig) != 0) {
            RemovePropW(p, kOrigProp);
            FgLog("wnd: restored WndProc of %p", (void*)p);
        } else {
            FgLog("wnd: failed to restore WndProc of %p (%lu) - orig kept on HWND", (void*)p, GetLastError());
        }
    } else {
        FgLog("wnd: %p subclassed on top of us - WndProc left alone (orig kept on HWND)", (void*)p);
    }
}

} // namespace

HWND FgWndCreate(HWND parent)
{
    if (Parent() && Parent() != parent) { FgWndDestroy(); Unsubclass(); }
    { Locked lk; g_parent = parent; }
    if (!GetPropW(parent, kOrigProp)) {
        // Seed kOrigProp BEFORE installing ParentProc so a concurrent message on the UI thread never sees NULL.
        WNDPROC cur = (WNDPROC)GetWindowLongPtrW(parent, GWLP_WNDPROC);
        if (!cur || cur == ParentProc) { g_probe.createErr = GetLastError(); FgLog("wnd: invalid orig WndProc %p", (void*)cur); Locked lk; g_parent = NULL; return NULL; }
        if (!SetPropW(parent, kOrigProp, (HANDLE)cur)) {
            g_probe.createErr = GetLastError();
            FgLog("wnd: SetPropW failed (%lu)", g_probe.createErr);
            Locked lk; g_parent = NULL;
            return NULL;
        }
        WNDPROC prev = (WNDPROC)SetWindowLongPtrW(parent, GWLP_WNDPROC, (LONG_PTR)ParentProc);
        if (!prev) {
            g_probe.createErr = GetLastError();
            RemovePropW(parent, kOrigProp);
            FgLog("wnd: subclass failed (%lu)", g_probe.createErr);
            Locked lk; g_parent = NULL;
            return NULL;
        }
        if (prev != cur && !SetPropW(parent, kOrigProp, (HANDLE)prev)) {
            g_probe.createErr = GetLastError();
            FgLog("wnd: SetPropW update failed (%lu)", g_probe.createErr);
            if ((WNDPROC)GetWindowLongPtrW(parent, GWLP_WNDPROC) == ParentProc &&
                SetWindowLongPtrW(parent, GWLP_WNDPROC, (LONG_PTR)prev) != 0)
                RemovePropW(parent, kOrigProp);
            Locked lk; g_parent = NULL;
            return NULL;
        }
        FgLog("wnd: subclassed %p (orig %p) from tid %u, window tid %u", (void*)parent, (void*)prev,
              (unsigned)GetCurrentThreadId(), (unsigned)GetWindowThreadProcessId(parent, NULL));
    }
    LRESULT h = 0;
    if (!Send(WM_RF_CREATE, 3000, &h)) { FgLog("wnd: create message timed out"); return NULL; }
    FgLog("wnd: child %p (err %lu)", (void*)h, g_probe.createErr);
    return (HWND)h;
}

void FgWndDestroy(void)
{
    HWND c;
    { Locked lk; c = g_child; g_child = NULL; if (c) AddPendingLocked(c); }
    if (!c) return;
    ShowWindowAsync(c, SW_HIDE);                            // safe from any thread; the destroy runs on the UI thread
    if (!PostMessageW(c, WM_RF_DESTROY, 0, 0)) {
        FgLog("wnd: WM_RF_DESTROY post failed (%lu) - child %p kept for retry", GetLastError(), (void*)c);
        if (!IsWindow(c)) { Locked lk; RemovePendingLocked(c); }
        else { Locked lk; if (!g_child) g_child = c; }      // still ours: retried by the next FgWndDestroy / FgWndUnload
    }
}

HWND FgWndChild(void) { return Child(); }

void FgWndShow(bool show)
{
    g_shown = show ? 1 : 0;
    if (HWND c = Child()) ShowWindowAsync(c, show ? SW_SHOWNA : SW_HIDE);
}

bool FgWndIsOurs(HWND h)
{
    wchar_t cls[64] = {};
    return h && GetClassNameW(h, cls, 64) && wcscmp(cls, kClass) == 0;
}

// Plugin unload, main thread. Destroy the live child AND any children still queued for async WM_RF_DESTROY
// directly via ChildProc; entries stay tracked until WM_DESTROY (or confirmed gone) so failures are not silently dropped.
void FgWndUnload(void)
{
    HWND list[kPendingMax + 1] = {};
    int n = 0;
    {
        Locked lk;
        if (g_child) { AddPendingLocked(g_child); list[n++] = g_child; g_child = NULL; }
        for (int i = 0; i < kPendingMax; ++i) {
            HWND h = g_pendingDestroy[i];
            if (!h) continue;
            bool seen = false;
            for (int j = 0; j < n; ++j) if (list[j] == h) { seen = true; break; }
            if (!seen) list[n++] = h;
        }
    }
    const DWORD curTid = GetCurrentThreadId();
    for (int i = 0; i < n; ++i) {
        HWND c = list[i];
        if (!c) continue;
        if (!IsWindow(c)) { Locked lk; RemovePendingLocked(c); continue; }
        if (GetWindowThreadProcessId(c, NULL) == curTid) {
            if (!DestroyWindow(c)) {
                FgLog("wnd: unload DestroyWindow(%p) failed (%lu)", (void*)c, GetLastError());
                if (!IsWindow(c)) { Locked lk; RemovePendingLocked(c); }
            }
        } else {
            DWORD_PTR r = 0;
            if (!SendMessageTimeoutW(c, WM_RF_DESTROY, 0, 0, SMTO_ABORTIFHUNG | SMTO_BLOCK, 2000, &r)) {
                FgLog("wnd: unload WM_RF_DESTROY(%p) failed (%lu) - kept pending", (void*)c, GetLastError());
                if (!IsWindow(c)) { Locked lk; RemovePendingLocked(c); }
            } else if (IsWindow(c)) {
                FgLog("wnd: unload child %p still alive after WM_RF_DESTROY - kept pending", (void*)c);
            }
        }
    }
    Unsubclass();
    UnregisterClassW(kClass, GetModuleHandleW(NULL));       // fails harmlessly while a window of the class still exists
}

const FgWndProbe* FgWndProbeNow(void)
{
    HWND p = Parent();
    if (p && GetPropW(p, kOrigProp)) Send(WM_RF_PROBE, 200, NULL);
    g_probe.parent = p;
    return &g_probe;
}
