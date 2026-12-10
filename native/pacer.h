// Lógica pura de ritmo de quadros (sem Windows): limitador de FPS, frameskip e framelock.
// O tempo é sempre passado de fora (ticks), então dá para testar em qualquer sistema.
#pragma once
#include <cstdint>

enum class Decision { Present, Skip, ForcedPresent };

struct Pacer {
    // Configuração
    double  limitFps = 0;   // 0 = sem limite (limita a taxa em que o app chama Present)
    int     skipN    = 0;   // quadros pulados entre dois desenhados (0 = não pula)
    bool    blockLimit = true; // true: o limite segura o app no Present; false: o app roda solto e os quadros acima do limite viram "falsos"
    int64_t nextReal = 0;      // (modo falso) próximo instante em que um quadro real é permitido
    double  minFps   = 0;   // framelock: mínimo de quadros REAIS por segundo (0 = desligado)
    int64_t freq     = 1;   // ticks por segundo

    // Estado
    int64_t  nextDeadline = 0;
    int64_t  lastReal     = 0;
    int      sinceReal    = 0;
    int64_t  lastCall     = 0;
    double   dtEma        = 0;   // intervalo médio entre chamadas de Present (ticks)

    // Frame teste: a cada testIntervalSec mede por testDurSec quantos quadros reais o ambiente consegue entregar
    // (limitador/frameskip desligados) e calibra limite e framelock para essa capacidade, nunca acima do mestre.
    double  testIntervalSec = 0;      // 0 = desligado
    double  testDurSec      = 3.0;
    double  testFloorFps    = 5.0;    // calibração nunca desce disto (evita travar o app por uma medição ruim)
    double  masterFps       = 0;      // limite mestre (--fps-limit); 0 = sem teto
    double  baseLock        = 0;      // framelock pedido pelo usuário
    bool    testing = false, testStarted = false, calibratedNow = false;
    int64_t testStart = 0, nextTest = 0;
    uint64_t testCount = 0, testLost = 0;
    uint32_t bucket[16] = {0};          // quadros por meio segundo durante o teste (a mediana ignora travadas pontuais)
    bool    retestSoon = false;

    // Roll-up: modo rápido temporário (limite 30, frameskip 29, framelock 1): ~1 quadro real por segundo.
    bool    rolled = false;
    double  svLimit = 0, svLock = 0; int svSkip = 0; bool svBlock = true;
    void SetRollUp(bool on, int64_t now) {
        if (on == rolled) return;
        rolled = on;
        if (on) {
            svLimit = limitFps; svLock = minFps; svSkip = skipN; svBlock = blockLimit;
            testing = false;
            limitFps = 30; skipN = 29; minFps = 1; blockLimit = false; nextReal = 0;
        } else {
            limitFps = svLimit; minFps = svLock; skipN = svSkip; blockLimit = svBlock;
            nextReal = 0; nextDeadline = 0;
            if (testIntervalSec > 0) { testing = false; nextTest = now; }   // recalibra logo ao voltar
        }
    }
    double  lastCapacity = 0, calibrated = 0;

    // Contadores
    uint64_t presented = 0, skipped = 0, forced = 0;

    void Configure(double limit, int skip, double lock, int64_t ticksPerSec, bool block = true) {
        blockLimit = block;
        limitFps = limit < 0 ? 0 : limit;
        skipN    = skip < 0 ? 0 : skip;
        minFps   = lock < 0 ? 0 : lock;
        freq     = ticksPerSec > 0 ? ticksPerSec : 1;
        // Framelock acima do limite seria impossível: o limite vence.
        if (limitFps > 0 && minFps > limitFps) minFps = limitFps;
        masterFps = limitFps; baseLock = minFps;
    }

    void EnableFrameTest(double intervalSec, double durSec = 3.0) {
        testIntervalSec = intervalSec < 0 ? 0 : intervalSec;
        testDurSec = durSec > 0 ? (durSec > 8 ? 8 : durSec) : 3.0;
    }

    void ClearBuckets() { for (int i = 0; i < 16; i++) bucket[i] = 0; }

    // O host não conseguiu consumir um quadro entregue durante o teste: conta contra a capacidade.
    void NoteLost() { if (testing) testLost++; }

    // Chamar a cada Decide, antes de decidir. Devolve true se acabou de terminar uma calibração.
    bool TickTest(int64_t now) {
        calibratedNow = false;
        if (testIntervalSec <= 0 || rolled) return false;
        if (!testStarted) { testStarted = true; testing = true; testStart = now; testCount = testLost = 0; ClearBuckets(); }
        else if (!testing && now >= nextTest) { testing = true; testStart = now; testCount = testLost = 0; ClearBuckets(); }
        if (testing && (double)(now - testStart) >= testDurSec * (double)freq) {
            // Capacidade = mediana das taxas por meio segundo (uma travada/carregamento no meio do teste não derruba a medida),
            // descontando a fração de quadros que o host não conseguiu consumir.
            int nb = (int)(testDurSec * 2.0 + 0.5); if (nb < 1) nb = 1; if (nb > 16) nb = 16;
            uint32_t tmp[16]; for (int i = 0; i < nb; i++) tmp[i] = bucket[i];
            for (int i = 1; i < nb; i++) { uint32_t v = tmp[i]; int j = i - 1; while (j >= 0 && tmp[j] > v) { tmp[j + 1] = tmp[j]; j--; } tmp[j + 1] = v; }
            double med = (nb % 2) ? (double)tmp[nb / 2] : ((double)tmp[nb / 2 - 1] + (double)tmp[nb / 2]) / 2.0;
            double okFrac = testCount > 0 ? (testCount > testLost ? (double)(testCount - testLost) / (double)testCount : 0.0) : 0.0;
            lastCapacity = med * 2.0 * okFrac;
            double c = lastCapacity;
            if (masterFps > 0 && c > masterFps) c = masterFps;
            if (c < testFloorFps) c = testFloorFps;
            if (masterFps > 0 && c > masterFps) c = masterFps;
            // Queda brusca: provavelmente uma cena pesada ou carregamento passageiro. Repete o teste logo em vez de esperar o intervalo todo.
            bool drop = calibrated > 0 && c < calibrated * 0.7;
            retestSoon = drop && !retestSoon;
            calibrated = c;
            limitFps = c;
            minFps = c;            // framelock calibrado: o piso real é a capacidade medida
            testing = false;
            nextTest = now + (int64_t)((retestSoon ? 5.0 : testIntervalSec) * (double)freq);
            nextReal = 0; nextDeadline = 0;
            calibratedNow = true;
        }
        return calibratedNow;
    }

    // Quantos ticks o chamador deve esperar antes de seguir. 0 = pode seguir já.
    int64_t WaitTicks(int64_t now) {
        if (limitFps <= 0 || !blockLimit || testing) return 0;
        if (nextDeadline == 0) nextDeadline = now;
        int64_t w = nextDeadline - now;
        return w > 0 ? w : 0;
    }

    // Chamar depois da espera, com o tempo atual: agenda o próximo prazo.
    void Advance(int64_t now) {
        if (limitFps <= 0 || !blockLimit || testing) return;
        int64_t interval = (int64_t)((double)freq / limitFps);
        if (interval < 1) interval = 1;
        nextDeadline += interval;
        // Se atrasou mais que um intervalo, ressincroniza (não acumula "dívida" de quadros).
        if (now > nextDeadline + interval) nextDeadline = now + interval;
    }

    Decision Decide(int64_t now) {
        if (lastCall != 0) {
            double dt = (double)(now - lastCall);
            dtEma = dtEma == 0 ? dt : dtEma * 0.9 + dt * 0.1;
        }
        lastCall = now;

        TickTest(now);
        if (testing) {
            testCount++;
            int bi = (int)((now - testStart) * 2 / freq); if (bi < 0) bi = 0; if (bi > 15) bi = 15;
            bucket[bi]++;
            Real(now); presented++; return Decision::Present;
        }


        bool limiterOk = blockLimit || limitFps <= 0 || nextReal == 0 || now >= nextReal;
        bool skipOk    = sinceReal >= skipN;
        if (skipOk && limiterOk) { Real(now); presented++; return Decision::Present; }

        if (minFps > 0 && lastReal != 0) {
            int64_t maxGap = (int64_t)((double)freq / minFps);
            // Força agora se a PRÓXIMA chance de desenhar já estouraria o intervalo máximo.
            if (now - lastReal + (int64_t)dtEma >= maxGap) { Real(now); forced++; presented++; return Decision::ForcedPresent; }
        }
        sinceReal++;
        skipped++;
        return Decision::Skip;
    }

private:
    void Real(int64_t now) {
        lastReal = now; sinceReal = 0;
        if (!blockLimit && limitFps > 0) {
            int64_t interval = (int64_t)((double)freq / limitFps);
            if (interval < 1) interval = 1;
            nextReal = (nextReal == 0 || now >= nextReal + interval) ? now + interval : nextReal + interval;
        }
    }
};
