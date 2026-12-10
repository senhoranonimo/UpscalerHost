// UpscalerHook.dll — injetada no app alvo pelo UpscalerHost.
// Intercepta IDXGISwapChain::Present / Present1 (D3D10/11/12) e aplica:
//   - limitador de FPS (segura o app no Present);
//   - frameskip: devolve S_OK sem apresentar, "mentindo" ao app que o quadro foi desenhado;
//   - framelock: mínimo de quadros reais por segundo que o frameskip não pode pular;
//   - modo direto (apps D3D11 8 bits): copia o back buffer para uma textura compartilhada com o host
//     e NÃO apresenta a janela do app (uma tela só, sem Desktop Duplication).
// Configuração por variáveis de ambiente: UH_FPS_LIMIT, UH_FRAMESKIP, UH_FRAMELOCK, UH_LIMIT_BLOCK, UH_DIRECT, UH_LOG.
// Bloco compartilhado com o host: Local\UpscalerHostStats_<pid> (ver struct Shared).

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include "pacer.h"
#include "swapchains.h"

namespace {

// ---- Bloco compartilhado (128 bytes). O layout é o mesmo lido pelo host (HookStats em Injector.cs). ----
struct Shared {
    volatile uint64_t presented;   // 0
    volatile uint64_t skipped;     // 8
    volatile uint64_t forced;      // 16
    volatile uint64_t total;       // 24  (-1 = falha ao instalar o hook)
    volatile uint32_t status;      // 32  0 = nada, 1 = textura compartilhada publicada, 2 = API não suportada (D3D12...),
                                   //     3 = formato não suportado, 4 = erro
    volatile uint32_t gen;         // 36  geração da textura (muda quando é recriada)
    volatile uint64_t handle;      // 40  handle legado da textura compartilhada
    volatile uint32_t w, h;        // 48, 52
    volatile uint32_t resFmt;      // 56  DXGI_FORMAT da textura (família typeless)
    volatile uint32_t viewFmt;     // 60  DXGI_FORMAT para a SRV no host (UNORM)
    volatile uint32_t ack;         // 64  host: 0 = nada, 1 = abriu a textura, 2 = falhou
    volatile uint32_t ackGen;      // 68  geração a que o ack se refere
    volatile uint64_t frames;      // 72  quadros entregues ao host
    volatile uint64_t dropped;     // 80  quadros descartados (host ainda não tinha consumido o anterior)
    volatile uint32_t wantDirect;  // 88  host: 1 = quer o modo direto
    volatile uint32_t rollUp;      // 92  host: 1 = roll-up ligado (modo rápido temporário)
    uint32_t pad[8];
};
static_assert(sizeof(Shared) == 128, "Shared deve ter 128 bytes");
static_assert(offsetof(Shared, status) == 32 && offsetof(Shared, handle) == 40 && offsetof(Shared, ack) == 64 &&
              offsetof(Shared, frames) == 72 && offsetof(Shared, wantDirect) == 88 && offsetof(Shared, rollUp) == 92, "layout do bloco compartilhado");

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
Shared*          g_stats = nullptr;
bool             g_wantDirect = false;
char             g_logPath[MAX_PATH] = {0};
int64_t          g_lastLog = 0;
int64_t          g_lastScLog = 0;
uint64_t         g_presentCalls = 0;

int64_t NowTicks() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

// ---- Log ----
void HookLog(const char* fmt, ...) {
    if (!g_logPath[0]) return;
    FILE* f = fopen(g_logPath, "a");
    if (!f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%02u:%02u:%02u.%03u [hook pid %lu tid %lu] ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
            GetCurrentProcessId(), GetCurrentThreadId());
    va_list ap; va_start(ap, fmt); vfprintf(f, fmt, ap); va_end(ap);
    fputc('\n', f);
    fclose(f);
}

// ---- Espera ----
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

// Decide o destino do quadro. Devolve true se o quadro deve ser "real" (apresentado/entregue).
bool ShouldPresent() {
    EnterCriticalSection(&g_lock);
    int64_t now = NowTicks();
    if (g_stats) {
        bool ru = g_stats->rollUp != 0;
        if (ru != g_pacer.rolled) { g_pacer.SetRollUp(ru, now); HookLog("roll-up %s", ru ? "LIGADO: limite 30, frameskip 29, framelock 1" : "desligado: configuracao restaurada"); }
    }
    int64_t w = g_pacer.WaitTicks(now);
    LeaveCriticalSection(&g_lock);

    if (w > 0) WaitTicks(w);   // espera fora do lock

    EnterCriticalSection(&g_lock);
    now = NowTicks();
    g_pacer.Advance(now);
    Decision d = g_pacer.Decide(now);
    if (g_pacer.calibratedNow)
        HookLog("frame teste: capacidade medida %.1f fps -> limite e framelock calibrados em %.1f fps (mestre %.1f)", g_pacer.lastCapacity, g_pacer.calibrated, g_pacer.masterFps);
    g_presentCalls++;
    if (g_stats) {
        g_stats->presented = g_pacer.presented;
        g_stats->skipped   = g_pacer.skipped;
        g_stats->forced    = g_pacer.forced;
        g_stats->total     = g_pacer.presented + g_pacer.skipped;
    }
    if (now - g_lastLog >= g_freq.QuadPart * 5) {
        if (g_lastLog != 0 && g_stats)
            HookLog("resumo: Present chamados %llu | reais %llu pulados %llu forcados %llu | direto: entregues %llu descartados %llu (status %u, ack %u)",
                    (unsigned long long)g_presentCalls, (unsigned long long)g_pacer.presented, (unsigned long long)g_pacer.skipped,
                    (unsigned long long)g_pacer.forced, (unsigned long long)g_stats->frames, (unsigned long long)g_stats->dropped,
                    g_stats->status, g_stats->ack);
        g_lastLog = now;
    }
    LeaveCriticalSection(&g_lock);
    return d != Decision::Skip;
}

// ---- Modo direto ----
struct DirectState {
    IDXGISwapChain*      sc = nullptr;      // só comparado, nunca desreferenciado
    ID3D11Device*        dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    ID3D11Texture2D*     shared = nullptr;
    IDXGIKeyedMutex*     keyed = nullptr;
    UINT w = 0, h = 0;
    DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN;
    uint32_t gen = 0;
    int errors = 0;
    bool dead = false;                      // desistiu: só repassa o Present real
} g_d;

// Só 8 bits por canal RGBA/BGRA (o host trata os bytes como estão, sem conversão de gama).
bool MapFormat(DXGI_FORMAT f, DXGI_FORMAT* typeless, DXGI_FORMAT* view) {
    switch (f) {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
            *typeless = DXGI_FORMAT_R8G8B8A8_TYPELESS; *view = DXGI_FORMAT_R8G8B8A8_UNORM; return true;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
            *typeless = DXGI_FORMAT_B8G8R8A8_TYPELESS; *view = DXGI_FORMAT_B8G8R8A8_UNORM; return true;
        default: return false;
    }
}

void ReleaseShared() {
    if (g_d.keyed)  { g_d.keyed->Release();  g_d.keyed = nullptr; }
    if (g_d.shared) { g_d.shared->Release(); g_d.shared = nullptr; }
    if (g_d.ctx)    { g_d.ctx->Release();    g_d.ctx = nullptr; }
    if (g_d.dev)    { g_d.dev->Release();    g_d.dev = nullptr; }
}

void GiveUp(uint32_t status, const char* why, HRESULT hr) {
    g_d.dead = true;
    g_stats->status = status;
    HookLog("modo direto desativado (status %u): %s (hr=0x%08lx). O app volta a apresentar normalmente.", status, why, (unsigned long)hr);
}

bool CreateShared(ID3D11Device* dev, const D3D11_TEXTURE2D_DESC& d, DXGI_FORMAT typeless, DXGI_FORMAT view) {
    ReleaseShared();
    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = d.Width; sd.Height = d.Height; sd.MipLevels = 1; sd.ArraySize = 1;
    sd.Format = typeless;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_DEFAULT;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    sd.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

    ID3D11Texture2D* tex = nullptr;
    HRESULT hr = dev->CreateTexture2D(&sd, nullptr, &tex);
    if (FAILED(hr)) { GiveUp(4, "CreateTexture2D compartilhada falhou", hr); return false; }

    IDXGIKeyedMutex* km = nullptr;
    hr = tex->QueryInterface(__uuidof(IDXGIKeyedMutex), (void**)&km);
    if (FAILED(hr)) { tex->Release(); GiveUp(4, "keyed mutex indisponivel", hr); return false; }

    IDXGIResource* res = nullptr;
    HANDLE h = nullptr;
    hr = tex->QueryInterface(__uuidof(IDXGIResource), (void**)&res);
    if (SUCCEEDED(hr)) { hr = res->GetSharedHandle(&h); res->Release(); }
    if (FAILED(hr) || !h) { km->Release(); tex->Release(); GiveUp(4, "GetSharedHandle falhou", hr); return false; }

    g_d.dev = dev; dev->AddRef();
    dev->GetImmediateContext(&g_d.ctx);
    g_d.shared = tex; g_d.keyed = km;
    g_d.w = d.Width; g_d.h = d.Height; g_d.fmt = d.Format;
    g_d.gen++;

    // Publica para o host: o handle só vale depois de status = 1 (escrito por último).
    g_stats->ack = 0;
    g_stats->handle = (uint64_t)(uintptr_t)h;
    g_stats->w = d.Width; g_stats->h = d.Height;
    g_stats->resFmt = (uint32_t)typeless; g_stats->viewFmt = (uint32_t)view;
    g_stats->gen = g_d.gen;
    MemoryBarrier();
    g_stats->status = 1;
    HookLog("textura compartilhada publicada: %ux%u formato do app %u -> %u, geracao %u, handle 0x%llx",
            d.Width, d.Height, (unsigned)d.Format, (unsigned)typeless, g_d.gen, (unsigned long long)(uintptr_t)h);
    return true;
}

ScTable g_sct;   // protegido por g_lock

// Devolve true se o quadro foi entregue ao host e o Present real deve ser SUPRIMIDO.
bool DirectDeliver(IDXGISwapChain* sc) {
    if (!g_wantDirect || !g_stats || g_d.dead) return false;

    ID3D11Texture2D* bb = nullptr;
    HRESULT hr = sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb);
    D3D11_TEXTURE2D_DESC d = {};
    if (SUCCEEDED(hr) && bb) bb->GetDesc(&d);

    DXGI_FORMAT typeless = DXGI_FORMAT_UNKNOWN, view = DXGI_FORMAT_UNKNOWN;
    bool supported = SUCCEEDED(hr) && bb && d.SampleDesc.Count == 1 && MapFormat(d.Format, &typeless, &view);

    // Registra a swapchain e escolhe a principal (a maior que esta apresentando agora).
    const void* mainSc;
    bool changed;
    EnterCriticalSection(&g_lock);
    int64_t now = NowTicks();
    ScRec* r = g_sct.Touch(sc, now);
    bool firstSeen = r->presents == 0;
    r->presents++;
    if (SUCCEEDED(hr) && bb) { r->w = d.Width; r->h = d.Height; }
    if (!supported && !r->unsupported) {
        r->unsupported = true;
        if (FAILED(hr)) HookLog("swapchain %p: GetBuffer(ID3D11Texture2D) falhou (hr=0x%08lx): nao e D3D11, ignorada", (void*)sc, (unsigned long)hr);
        else HookLog("swapchain %p %ux%u formato %u amostras %u: nao suportada pelo modo direto, ignorada", (void*)sc, d.Width, d.Height, (unsigned)d.Format, d.SampleDesc.Count);
    } else if (firstSeen && supported) {
        HookLog("swapchain nova: %p %ux%u formato %u", (void*)sc, d.Width, d.Height, (unsigned)d.Format);
    }
    mainSc = g_sct.ChooseMain(now, g_freq.QuadPart);
    changed = mainSc && mainSc != (const void*)g_d.sc;
    if (changed) {
        HookLog("swapchain do jogo: %p %ux%u (antes: %p)", mainSc, r->sc == mainSc ? r->w : 0, r->sc == mainSc ? r->h : 0, (void*)g_d.sc);
        g_d.sc = (IDXGISwapChain*)mainSc;
    }
    if (now - g_lastScLog >= g_freq.QuadPart * 5) {
        g_lastScLog = now;
        for (int i = 0; i < g_sct.n; i++)
            HookLog("  swapchain %p %ux%u presents %llu%s%s", g_sct.r[i].sc, g_sct.r[i].w, g_sct.r[i].h,
                    (unsigned long long)g_sct.r[i].presents, g_sct.r[i].unsupported ? " [ignorada]" : "",
                    g_sct.r[i].sc == (const void*)g_d.sc ? " [principal]" : "");
    }
    LeaveCriticalSection(&g_lock);

    if (!supported || mainSc != (const void*)sc) { if (bb) bb->Release(); return false; }

    ID3D11Device* dev = nullptr;
    bb->GetDevice(&dev);
    bool needNew = changed || !g_d.shared || g_d.dev != dev || g_d.w != d.Width || g_d.h != d.Height || g_d.fmt != d.Format;
    if (needNew && !CreateShared(dev, d, typeless, view)) { dev->Release(); bb->Release(); return false; }
    dev->Release();

    bool deliver = false;
    // O host so passa a depender do modo direto depois de abrir a textura e confirmar (ack).
    if (g_stats->ack == 2 && g_stats->ackGen == g_d.gen) {
        GiveUp(4, "o host nao conseguiu abrir a textura", S_OK);
    } else if (g_stats->ack == 1 && g_stats->ackGen == g_d.gen) {
        hr = g_d.keyed->AcquireSync(0, 0);
        if (hr == S_OK) {
            g_d.ctx->CopyResource(g_d.shared, bb);
            g_d.keyed->ReleaseSync(1);
            g_stats->frames++;
            g_d.errors = 0;
            deliver = true;
        } else if (hr == (HRESULT)WAIT_TIMEOUT) {
            g_pacer.NoteLost();
            g_stats->dropped++;      // o host ainda nao consumiu o quadro anterior: descarta este
            deliver = true;
        } else {
            if (++g_d.errors == 1 || g_d.errors == 30) HookLog("AcquireSync falhou (hr=0x%08lx), %d erro(s) seguidos", (unsigned long)hr, g_d.errors);
            if (g_d.errors >= 30) GiveUp(4, "AcquireSync falhando", hr);
        }
    }
    bb->Release();
    return deliver;
}

HRESULT STDMETHODCALLTYPE HookPresent(IDXGISwapChain* self, UINT sync, UINT flags) {
    if (t_inHook || (flags & DXGI_PRESENT_TEST)) return g_origPresent(self, sync, flags);
    t_inHook = true;
    HRESULT hr = S_OK;                         // a "mentira": o app acredita que foi apresentado
    if (ShouldPresent() && !DirectDeliver(self)) hr = g_origPresent(self, sync, flags);
    t_inHook = false;
    return hr;
}

HRESULT STDMETHODCALLTYPE HookPresent1(IDXGISwapChain1* self, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* pp) {
    if (t_inHook || (flags & DXGI_PRESENT_TEST)) return g_origPresent1(self, sync, flags, pp);
    t_inHook = true;
    HRESULT hr = S_OK;
    if (ShouldPresent() && !DirectDeliver(self)) hr = g_origPresent1(self, sync, flags, pp);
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
    if (!d3d11) { HookLog("LoadLibrary(d3d11.dll) falhou"); return false; }
    using CreateFn = HRESULT(WINAPI*)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*, UINT,
                                      UINT, const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**, ID3D11Device**,
                                      D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
    auto create = (CreateFn)(void*)GetProcAddress(d3d11, "D3D11CreateDeviceAndSwapChain");
    if (!create) { HookLog("D3D11CreateDeviceAndSwapChain nao encontrada"); return false; }

    WNDCLASSA wc = {};
    wc.lpfnWndProc = DefWindowProcA;
    wc.hInstance = GetModuleHandleA(nullptr);
    wc.lpszClassName = "UpscalerHookDummy";
    RegisterClassA(&wc);
    HWND hwnd = CreateWindowExA(0, wc.lpszClassName, "", WS_OVERLAPPED, 0, 0, 16, 16, nullptr, nullptr, wc.hInstance, nullptr);
    if (!hwnd) { HookLog("janela descartavel nao criada (erro %lu)", GetLastError()); return false; }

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
    if (FAILED(hr)) {
        HookLog("D3D11 hardware falhou (0x%08lx), tentando WARP", (unsigned long)hr);
        hr = create(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd, &sc, &dev, &fl, &ctx);
    }

    bool ok = false;
    if (SUCCEEDED(hr) && sc) {
        g_vtable0 = *reinterpret_cast<void***>(sc);
        ok = Patch(g_vtable0, kPresentIndex, (void*)HookPresent, (void**)&g_origPresent);
        HookLog("IDXGISwapChain::Present original em %p (vtable %p) -> %s", (void*)g_origPresent, (void*)g_vtable0, ok ? "trocado" : "FALHOU");

        IDXGISwapChain1* sc1 = nullptr;
        if (SUCCEEDED(sc->QueryInterface(__uuidof(IDXGISwapChain1), (void**)&sc1)) && sc1) {
            g_vtable1 = *reinterpret_cast<void***>(sc1);
            bool ok1 = Patch(g_vtable1, kPresent1Index, (void*)HookPresent1, (void**)&g_origPresent1);
            HookLog("IDXGISwapChain1::Present1 original em %p (vtable %p) -> %s", (void*)g_origPresent1, (void*)g_vtable1, ok1 ? "trocado" : "FALHOU");
            sc1->Release();
        } else {
            HookLog("IDXGISwapChain1 indisponivel; Present1 nao interceptado");
        }
    } else {
        HookLog("nao foi possivel criar a swapchain descartavel (hr=0x%08lx)", (unsigned long)hr);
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

    const char* lp = getenv("UH_LOG");
    if (lp) { strncpy(g_logPath, lp, MAX_PATH - 1); g_logPath[MAX_PATH - 1] = 0; }

    double limit = EnvD("UH_FPS_LIMIT"), lock = EnvD("UH_FRAMELOCK");
    int skip = (int)EnvD("UH_FRAMESKIP");
    g_wantDirect = EnvD("UH_DIRECT") > 0.5;
    g_pacer.Configure(limit, skip, lock, g_freq.QuadPart, EnvD("UH_LIMIT_BLOCK") > 0.5);
    if (EnvD("UH_FRAMETEST") > 0) { g_pacer.EnableFrameTest(EnvD("UH_FRAMETEST")); HookLog("frame teste ligado: a cada %.0f s, mestre %.1f fps", EnvD("UH_FRAMETEST"), limit); }
    HookLog("UpscalerHook carregada. limite %.2f fps, frameskip %d, framelock %.2f fps, modo direto %s, timer alta resolucao %s",
            g_pacer.limitFps, g_pacer.skipN, g_pacer.minFps, g_wantDirect ? "pedido" : "desligado", g_timer ? "sim" : "nao");

    char name[64];
    snprintf(name, sizeof name, "Local\\UpscalerHostStats_%lu", GetCurrentProcessId());
    HANDLE map = CreateFileMappingA(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(Shared), name);
    if (map) g_stats = (Shared*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(Shared));
    else HookLog("CreateFileMapping falhou (erro %lu)", GetLastError());
    if (g_stats) g_stats->wantDirect = g_wantDirect ? 1 : 0;

    bool ok = InstallHooks();
    if (g_stats) g_stats->total = ok ? 0 : (uint64_t)-1;   // -1 = falha ao instalar o hook
    HookLog(ok ? "hook instalado; aguardando o primeiro Present do app" : "hook NAO instalado");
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
