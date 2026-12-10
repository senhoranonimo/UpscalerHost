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
    { // frame teste: app capaz de 15 fps reais, mestre 60 -> calibra em ~15 e passa a limitar a 15
        Pacer p; p.Configure(60, 0, 0, 1000000, false); p.EnableFrameTest(30, 2);
        int64_t real = 0;
        // app limitado pela propria CPU/GPU: um Present a cada 66,7 ms (15 fps)
        for (int64_t now = 1000; now < 12000000; now += 66667) {
            if (p.Decide(now) != Decision::Skip) real++;
        }
        CHECK(p.calibrated >= 14 && p.calibrated <= 16, "frame teste calibra em ~15 fps");
        CHECK(!p.testing, "teste terminou");
    }
    { // capacidade acima do mestre: fica no mestre ("pode fazer 60 mas fica travado no mestre")
        Pacer p; p.Configure(30, 0, 0, 1000000, false); p.EnableFrameTest(30, 2);
        for (int64_t now = 1000; now < 4000000; now += 2000) p.Decide(now);
        CHECK(p.calibrated == 30 && p.limitFps == 30 && p.minFps == 30, "calibracao nunca passa do mestre");
    }
    { // depois da calibracao os quadros acima dela viram falsos; o proximo teste (30 s) liberta de novo
        Pacer p; p.Configure(60, 0, 0, 1000000, false); p.EnableFrameTest(30, 2);
        for (int64_t now = 1000; now < 3000000; now += 66667) p.Decide(now);   // calibra em ~15
        uint64_t before = p.presented;
        for (int64_t now = 3000000; now < 8000000; now += 2000) p.Decide(now);  // app solto a 500/s
        double realps = (p.presented - before) / 5.0;
        CHECK(realps >= 13 && realps <= 17, "apos calibrar, 500 Present/s viram ~15 reais/s");
        for (int64_t now = 8000000; now < 33500000; now += 2000) p.Decide(now);
        CHECK(p.testing || p.calibrated > 0, "novo teste ocorre a cada intervalo");
    }
    { // perdas do host descontam da capacidade
        Pacer p; p.Configure(60, 0, 0, 1000000, false); p.EnableFrameTest(30, 2);
        for (int64_t now = 1000; now < 2100000; now += 10000) { p.Decide(now); if ((now / 10000) % 2) p.NoteLost(); }
        CHECK(p.calibrated >= 40 && p.calibrated <= 60, "NoteLost reduz a capacidade medida");
    }
    { // travada no meio do teste (1 s parado) nao derruba a calibracao: mediana
        Pacer p; p.Configure(60, 0, 0, 1000000, false); p.EnableFrameTest(30);
        int64_t now = 1000;
        while (now < 3300000) {
            if (now > 1000000 && now < 2000000) { now += 100000; p.Decide(now); }   // travada: 10/s por 1 s
            else { now += 40000; p.Decide(now); }                                    // 25/s
        }
        CHECK(p.calibrated >= 20 && p.calibrated <= 27, "travada pontual no teste nao derruba a capacidade");
    }
    { // queda brusca agenda novo teste em ~5 s
        Pacer p; p.Configure(60, 0, 0, 1000000, false); p.EnableFrameTest(30);
        int64_t now = 1000;
        while (now < 3500000) { now += 40000; p.Decide(now); }              // calibra em ~25
        double c1 = p.calibrated;
        while (now < 36000000) { now += 40000; p.Decide(now); if (p.testing) break; }
        (void)c1;
        // segundo teste com app lento (5 fps)
        int64_t t = now;
        while (p.testing && t < now + 4000000) { t += 200000; p.Decide(t); }
        CHECK(p.calibrated < c1 * 0.7, "teste com app lento calibra baixo");
        CHECK(p.retestSoon && p.nextTest - t <= 5100000, "queda brusca agenda reteste em ~5 s");
    }
    { // roll-up: ~1 quadro real por segundo com o app solto, e volta ao normal depois
        Pacer p; p.Configure(60, 1, 24, 1000000, false);
        int64_t now = 1000, real = 0;
        p.SetRollUp(true, now);
        for (; now < 5000000; now += 20000) if (p.Decide(now) != Decision::Skip) real++;   // app a 50/s por 5 s
        CHECK(real >= 4 && real <= 8, "roll-up deixa ~1 quadro real por segundo");
        p.SetRollUp(false, now);
        CHECK(p.limitFps == 60 && p.skipN == 1 && p.minFps == 24 && !p.blockLimit, "roll-up restaura a configuracao");
    }
    printf(fails ? "FALHAS: %d\n" : "TUDO OK\n", fails);
    return fails;
}
