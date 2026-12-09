#include "pacer.h"
#include <cstdio>
static int fails = 0;
#define CHECK(c, n) do { bool ok = (c); printf("%s %s\n", ok ? "OK   " : "FALHA", n); if (!ok) fails++; } while (0)

// Simula um app que chama Present o mais rápido que o limitador deixa, por `seconds` segundos.
// `appCostMs` = tempo que o app gasta renderizando cada quadro. Tick = 1 microssegundo.
static Pacer Run(double limit, int skip, double lock, double appCostMs, double seconds, int64_t* maxGapTicks = nullptr) {
    Pacer p; p.Configure(limit, skip, lock, 1000000);
    int64_t now = 0, end = (int64_t)(seconds * 1e6), lastReal = 0, maxGap = 0;
    while (now < end) {
        now += (int64_t)(appCostMs * 1000);          // app renderiza
        int64_t w = p.WaitTicks(now); now += w;      // limitador espera
        p.Advance(now);
        Decision d = p.Decide(now);
        if (d != Decision::Skip) { if (lastReal) maxGap = now - lastReal > maxGap ? now - lastReal : maxGap; lastReal = now; }
    }
    if (maxGapTicks) *maxGapTicks = maxGap;
    return p;
}

int main() {
    { // sem nada ligado: tudo é desenhado
        Pacer p = Run(0, 0, 0, 2.0, 2.0);
        CHECK(p.skipped == 0 && p.forced == 0 && p.presented > 0, "tudo desligado: nenhum quadro pulado");
    }
    { // limitador a 60 fps, app capaz de 500 fps
        Pacer p = Run(60, 0, 0, 2.0, 5.0);
        double fps = p.presented / 5.0;
        printf("     (limite 60 -> %.1f fps)\n", fps);
        CHECK(fps > 58.5 && fps < 61.0, "limitador: ~60 fps");
    }
    { // limitador não acelera app lento (app só faz 20 fps)
        Pacer p = Run(60, 0, 0, 50.0, 5.0);
        double fps = p.presented / 5.0;
        CHECK(fps > 19.0 && fps < 21.0, "limitador não inventa quadros: app lento segue ~20 fps");
    }
    { // frameskip 1: metade desenhada (lim 60 -> 30 reais)
        Pacer p = Run(60, 1, 0, 2.0, 5.0);
        double real = p.presented / 5.0, skip = p.skipped / 5.0;
        printf("     (skip 1 @60 -> %.1f reais, %.1f pulados)\n", real, skip);
        CHECK(real > 29 && real < 31 && skip > 29 && skip < 31, "frameskip 1: 30 reais + 30 pulados");
        CHECK(p.forced == 0, "sem framelock: nenhum quadro forçado");
    }
    { // frameskip 3: 1 a cada 4
        Pacer p = Run(60, 3, 0, 2.0, 5.0);
        double real = p.presented / 5.0;
        CHECK(real > 14 && real < 16, "frameskip 3: ~15 reais por segundo");
    }
    { // framelock 24 com skip pesado: vão aparecer quadros forçados e o intervalo máximo respeita 1/24
        int64_t maxGap = 0;
        Pacer p = Run(60, 9, 24, 2.0, 5.0, &maxGap);   // skip 9 daria 6 fps
        double real = p.presented / 5.0;
        printf("     (skip 9 + lock 24 @60 -> %.1f reais/s, maior intervalo %.1f ms, forçados %llu)\n",
               real, maxGap / 1000.0, (unsigned long long)p.forced);
        CHECK(real >= 23.0, "framelock 24: nunca fica abaixo de ~24 reais/s");
        CHECK(maxGap <= (int64_t)(1e6 / 24) + 17000, "framelock 24: intervalo máximo ~41,7 ms (+1 quadro de tolerância)");
        CHECK(p.forced > 0, "framelock atuou (quadros forçados > 0)");
    }
    { // framelock folgado (6) com skip 9 @60: o skip já dá 6 fps, então o lock quase não precisa agir
        Pacer p = Run(60, 9, 6, 2.0, 5.0);
        double real = p.presented / 5.0;
        CHECK(real >= 5.5 && real <= 7.5, "framelock <= skip natural não distorce o resultado");
    }
    { // framelock maior que o limite: é reduzido ao limite
        Pacer p; p.Configure(30, 2, 120, 1000000);
        CHECK(p.minFps == 30, "framelock acima do limite é reduzido ao limite");
    }
    { // atraso grande ressincroniza (não dispara rajada de quadros)
        Pacer p; p.Configure(60, 0, 0, 1000000);
        int64_t now = 0; p.WaitTicks(now); p.Advance(now);
        now = 5000000; // app travou 5 s
        int64_t w = p.WaitTicks(now); p.Advance(now);
        int64_t w2 = p.WaitTicks(now);
        CHECK(w == 0 && w2 > 0, "após travada longa não há rajada de quadros");
    }
    { // modo falso: o app roda solto (1000 Present/s); a saida real fica no limite e ninguem espera
        Pacer p; p.Configure(24, 0, 0, 1000000, false);
        int64_t waited = 0, real = 0;
        for (int64_t now = 1000; now < 5000000; now += 1000) {   // 1 ms entre chamadas, 5 s
            waited += p.WaitTicks(now);
            if (p.Decide(now) != Decision::Skip) real++;
        }
        CHECK(waited == 0, "modo falso nunca espera");
        CHECK(real >= 115 && real <= 125, "modo falso entrega ~24 quadros reais/s (5 s ~ 120)");
    }
    { // modo falso + frameskip 1 + framelock 12 com app a 100/s e limite 24: lock nao passa de 12 reais/s
        Pacer p; p.Configure(24, 1, 12, 1000000, false);
        int64_t real = 0;
        for (int64_t now = 10000; now < 5000000; now += 10000) if (p.Decide(now) != Decision::Skip) real++;
        CHECK(real >= 55 && real <= 125, "modo falso com skip/lock fica entre o lock e o limite");
    }
    printf(fails ? "FALHAS: %d\n" : "TUDO OK\n", fails);
    return fails;
}
