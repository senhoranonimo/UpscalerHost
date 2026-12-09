// Escolha da swapchain "do jogo" entre várias (puro, sem Windows, testável em qualquer sistema).
// Apps Chromium/Electron criam várias swapchains (janelas auxiliares, devtools, splash...): a que importa é a
// maior entre as que estão apresentando agora.
#pragma once
#include <cstdint>

struct ScRec {
    const void* sc = nullptr;
    uint32_t w = 0, h = 0;
    int64_t  last = 0;        // instante do último Present (ticks)
    uint64_t presents = 0;
    bool     unsupported = false;   // não é D3D11 / formato não suportado
};

struct ScTable {
    static constexpr int kMax = 8;
    ScRec r[kMax];
    int n = 0;

    // Acha (ou cria) o registro da swapchain; se a tabela estiver cheia, troca o registro mais antigo.
    ScRec* Touch(const void* sc, int64_t now) {
        for (int i = 0; i < n; i++) if (r[i].sc == sc) { r[i].last = now; return &r[i]; }
        int slot = n;
        if (n < kMax) n++;
        else { slot = 0; for (int i = 1; i < n; i++) if (r[i].last < r[slot].last) slot = i; }
        r[slot] = ScRec{};
        r[slot].sc = sc; r[slot].last = now;
        return &r[slot];
    }

    // A swapchain principal: a maior (em área) entre as suportadas que apresentaram nos últimos 2 s.
    const void* ChooseMain(int64_t now, int64_t freq) const {
        const ScRec* best = nullptr;
        for (int i = 0; i < n; i++) {
            const ScRec& c = r[i];
            if (c.unsupported || c.w < 320 || c.h < 240) continue;
            if (now - c.last > freq * 2) continue;
            uint64_t area = (uint64_t)c.w * c.h;
            uint64_t barea = best ? (uint64_t)best->w * best->h : 0;
            if (!best || area > barea || (area == barea && c.presents > best->presents)) best = &c;
        }
        return best ? best->sc : nullptr;
    }

    bool AnySupported() const { for (int i = 0; i < n; i++) if (!r[i].unsupported) return true; return false; }
};
