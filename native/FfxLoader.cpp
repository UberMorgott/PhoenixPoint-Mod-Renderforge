// FfxLoader.cpp - see FfxLoader.h.
#include "FfxLoader.h"

#include <windows.h>
#include <string.h>
#include <wchar.h>

namespace {

ffxFunctions g_fns;
int g_loaderState = 0;    // 1 = g_fns valid, -1 = tried and failed
HMODULE g_upscaler;       // pre-loaded so the loader's bare-name LoadLibrary binds to OUR copy
HMODULE g_framegen;       // lazy-loaded only when FSR frame generation is requested
HMODULE g_loader;

HMODULE LoadFrom(const wchar_t* dir, const wchar_t* name)
{
    wchar_t path[MAX_PATH];
    if (!dir || !dir[0]) return NULL;
    if (wcslen(dir) + wcslen(name) + 2 >= MAX_PATH) return NULL;
    wcscpy_s(path, dir);
    size_t n = wcslen(path);
    if (n && path[n - 1] != L'\\' && path[n - 1] != L'/') wcscat_s(path, L"\\");
    wcscat_s(path, name);
    return LoadLibraryW(path);
}

bool EnsureLoader(const wchar_t* dir)
{
    if (g_loaderState == 1) return true;
    if (g_loaderState == -1) return false;
    g_loaderState = -1;
    g_loader = LoadFrom(dir, L"amd_fidelityfx_loader_dx12.dll");
    if (!g_loader) return false;

    memset(&g_fns, 0, sizeof(g_fns));
    ffxLoadFunctions(&g_fns, g_loader);
    if (!g_fns.CreateContext || !g_fns.DestroyContext || !g_fns.Configure || !g_fns.Query || !g_fns.Dispatch) {
        FreeLibrary(g_loader); g_loader = NULL;
        return false;
    }
    g_loaderState = 1;
    return true;
}

} // namespace

const ffxFunctions* FfxLoad(const wchar_t* dir)
{
    // Order matters: the effect DLL first, so the loader's own bare-name lookup finds this module. This pre-binding
    // only wins while no other module with that base name is loaded yet - LoadLibrary("amd_fidelityfx_upscaler_dx12.dll")
    // returns whichever copy is already in the process, so an earlier-loaded copy (another mod, an overlay) wins.
    if (!g_upscaler) {
        g_upscaler = LoadFrom(dir, L"amd_fidelityfx_upscaler_dx12.dll");
        if (!g_upscaler) return NULL;
    }
    if (!EnsureLoader(dir)) {
        FreeLibrary(g_upscaler); g_upscaler = NULL;
        return NULL;
    }
    return &g_fns;
}

const ffxFunctions* FfxLoadFrameGen(const wchar_t* dir)
{
    if (!g_framegen) {
        g_framegen = LoadFrom(dir, L"amd_fidelityfx_framegeneration_dx12.dll");
        if (!g_framegen) return NULL;
    }
    if (!EnsureLoader(dir)) {
        FreeLibrary(g_framegen); g_framegen = NULL;
        return NULL;
    }
    return &g_fns;
}
