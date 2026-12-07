// UpscalerHook.dll — injetada no app alvo pelo UpscalerHost.
// Intercepta IDXGISwapChain::Present / Present1 (D3D10/11/12) e aplica:
//   - limitador de FPS (segura o app no Present);
//   - frameskip: devolve S_OK sem apresentar, "mentindo" ao app que o quadro foi desenhado;
//   - framelock: mínimo de quadros reais por segundo que o frameskip não pode pular.
// Configuração por variáveis de ambiente: UH_FPS_LIMIT, UH_FRAMESKIP, UH_FRAMELOCK.
// Estatísticas em memória compartilhada: Local\UpscalerHostStats_<pid>.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <cstdio>
#include <cstdlib>
#include "pacer.h"

namespace {

using PresentFn  = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using Present1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);

constexpr int kPresentIndex  = 8;   // IDXGISwapChain::Present
constexpr int kPresent1Index = 22;  // IDXGISwapChain1::Present1

PresentFn  g_origPresent  = nullptr;
Present1Fn g_origPresent1 = nullptr;
void**     g_vtable0 = nullptr;
void**     g_vtable1 = nullptr;

Pacer            g_pacer;
CRITICAL_SECTION g_lock;
LARGE_INTEGER    g_freq;
HANDLE           g_timer = nullptr;
thread_local bool t_inHook = false;

struct SharedStats { volatile uint64_t presented, skipped, forced, total; };
SharedStats* g_stats = nullptr;

int64_t NowTicks() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

// Espera `ticks` com timer de alta resolução e termina com uma pequena espera ativa.
void WaitTicks(int64_t ticks) {
    int64_t start = NowTicks();
    int64_t end = start + ticks;
    const int64_t spin = g_freq.QuadPart / 2000;  // 0,5 ms
    if (ticks > spin * 2) {
        int64_t coarse = ticks - spin;
        if (g_timer) {
            LARGE_INTEGER due; due.QuadPart = -(coarse * 10000000LL / g_freq.QuadPart);  // 100 ns, relativo
            if (SetWaitableTimer(g_timer, &due, 0, nullptr, nullptr, FALSE)) WaitForSingleObject(g_timer, INFINITE);
        } else {
            Sleep((DWORD)(coarse * 1000 / g_freq.QuadPart));
        }
    }
    while (NowTicks() < end) YieldProcessor();
}

// Decide o destino do quadro. Devolve true se o Present real deve acontecer.
bool ShouldPresent() {
    EnterCriticalSection(&g_lock);
    int64_t now = NowTicks();
    int64_t w = g_pacer.WaitTicks(now);
    LeaveCriticalSection(&g_lock);

    if (w > 0) WaitTicks(w);   // espera fora do lock

    EnterCriticalSection(&g_lock);
    now = NowTicks();
    g_pacer.Advance(now);
    Decision d = g_pacer.Decide(now);
    if (g_stats) {
        g_stats->presented = g_pacer.presented;
        g_stats->skipped   = g_pacer.skipped;
        g_stats->forced    = g_pacer.forced;
        g_stats->total     = g_pacer.presented + g_pacer.skipped;
    }
    LeaveCriticalSection(&g_lock);
    return d != Decision::Skip;
}

HRESULT STDMETHODCALLTYPE HookPresent(IDXGISwapChain* self, UINT sync, UINT flags) {
    if (t_inHook || (flags & DXGI_PRESENT_TEST)) return g_origPresent(self, sync, flags);
    t_inHook = true;
    bool real = ShouldPresent();
    HRESULT hr = S_OK;                         // a "mentira": o app acredita que foi apresentado
    if (real) hr = g_origPresent(self, sync, flags);
    t_inHook = false;
    return hr;
}

HRESULT STDMETHODCALLTYPE HookPresent1(IDXGISwapChain1* self, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* pp) {
    if (t_inHook || (flags & DXGI_PRESENT_TEST)) return g_origPresent1(self, sync, flags, pp);
    t_inHook = true;
    bool real = ShouldPresent();
    HRESULT hr = S_OK;
    if (real) hr = g_origPresent1(self, sync, flags, pp);
    t_inHook = false;
    return hr;
}

bool Patch(void** vtable, int index, void* hook, void** orig) {
    DWORD old;
    if (!VirtualProtect(&vtable[index], sizeof(void*), PAGE_READWRITE, &old)) return false;
    if (*orig == nullptr) *orig = vtable[index];
    vtable[index] = hook;
    VirtualProtect(&vtable[index], sizeof(void*), old, &old);
    return true;
}

double EnvD(const char* name) { const char* v = getenv(name); return v ? atof(v) : 0.0; }

// Cria uma swapchain descartável só para descobrir os endereços das vtables do DXGI.
bool InstallHooks() {
    HMODULE d3d11 = LoadLibraryA("d3d11.dll");
    if (!d3d11) return false;
    using CreateFn = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*, UINT,
                                      UINT, const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**, ID3D11Device**,
                                      D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
    auto create = (CreateFn)(void*)GetProcAddress(d3d11, "D3D11CreateDeviceAndSwapChain");
    if (!create) return false;

    WNDCLASSA wc = {};
    wc.lpfnWndProc = DefWindowProcA;
    wc.hInstance = GetModuleHandleA(nullptr);
    wc.lpszClassName = "UpscalerHookDummy";
    RegisterClassA(&wc);
    HWND hwnd = CreateWindowExA(0, wc.lpszClassName, "", WS_OVERLAPPED, 0, 0, 16, 16, nullptr, nullptr, wc.hInstance, nullptr);
    if (!hwnd) return false;

    DXGI_SWAP_CHAIN_DESC sd = {};
    sd.BufferCount = 1;
    sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferDesc.Width = 16; sd.BufferDesc.Height = 16;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = hwnd;
    sd.SampleDesc.Count = 1;
    sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;

    IDXGISwapChain* sc = nullptr; ID3D11Device* dev = nullptr; ID3D11DeviceContext* ctx = nullptr;
    D3D_FEATURE_LEVEL fl;
    HRESULT hr = create(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd, &sc, &dev, &fl, &ctx);
    if (FAILED(hr)) hr = create(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd, &sc, &dev, &fl, &ctx);

    bool ok = false;
    if (SUCCEEDED(hr) && sc) {
        g_vtable0 = *reinterpret_cast<void***>(sc);
        ok = Patch(g_vtable0, kPresentIndex, (void*)HookPresent, (void**)&g_origPresent);

        IDXGISwapChain1* sc1 = nullptr;
        if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain1), (void**)&sc1)) && sc1) {
            g_vtable1 = *reinterpret_cast<void***>(sc1);
            Patch(g_vtable1, kPresent1Index, (void*)HookPresent1, (void**)&g_origPresent1);
            sc1->Release();
        }
    }
    if (sc) sc->Release();
    if (ctx) ctx->Release();
    if (dev) dev->Release();
    DestroyWindow(hwnd);
    UnregisterClassA(wc.lpszClassName, wc.hInstance);
    return ok;
}

DWORD WINAPI InitThread(LPVOID) {
    InitializeCriticalSection(&g_lock);
    QueryPerformanceFrequency(&g_freq);
    g_timer = CreateWaitableTimerExW(nullptr, nullptr, 0x00000002 /*CREATE_WAITABLE_TIMER_HIGH_RESOLUTION*/, TIMER_ALL_ACCESS);

    g_pacer.Configure(EnvD("UH_FPS_LIMIT"), (int)EnvD("UH_FRAMESKIP"), EnvD("UH_FRAMELOCK"), g_freq.QuadPart);

    char name[64];
    snprintf(name, sizeof name, "Local\\UpscalerHostStats_%lu", GetCurrentProcessId());
    HANDLE map = CreateFileMappingA(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(SharedStats), name);
    if (map) g_stats = (SharedStats*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedStats));

    bool ok = InstallHooks();
    if (g_stats) g_stats->total = ok ? 0 : (uint64_t)-1;   // -1 = falha ao instalar o hook
    return ok ? 0 : 1;
}

}  // namespace

BOOL APIENTRY DllMain(HMODULE hMod, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hMod);
        // Não instala nada dentro do DllMain (loader lock): usa uma thread.
        HANDLE t = CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
