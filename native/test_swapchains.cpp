#include "swapchains.h"
#include <cstdio>
static int fails = 0;
#define CHECK(c, n) do { bool ok = (c); printf("%s %s\n", ok ? "OK   " : "FALHA", n); if (!ok) fails++; } while (0)
int main() {
    const int64_t F = 1000;  // 1000 ticks/s
    int a, b, c, d;
    { // caso do log: 816x655 primeiro, 1280x720 depois
        ScTable t; auto* A = t.Touch(&a, 0); A->w = 816; A->h = 655; A->presents = 5;
        CHECK(t.ChooseMain(0, F) == &a, "so uma swapchain grande: escolhe ela");
        auto* B = t.Touch(&b, 100); B->w = 1280; B->h = 720; B->presents = 30;
        CHECK(t.ChooseMain(100, F) == &b, "816x655 depois 1280x720: a maior passa a ser a principal (bug do log)");
    }
    { // a maior parou de apresentar: volta para a outra
        ScTable t; auto* A = t.Touch(&a, 0); A->w = 816; A->h = 655;
        auto* B = t.Touch(&b, 0); B->w = 1280; B->h = 720;
        t.Touch(&a, 5000);   // so A continua apresentando
        CHECK(t.ChooseMain(5000, F) == &a, "a maior ficou parada ha mais de 2 s: usa a que esta apresentando");
    }
    { // nao suportada e ignorada
        ScTable t; auto* A = t.Touch(&a, 0); A->w = 816; A->h = 655;
        auto* B = t.Touch(&b, 0); B->w = 1920; B->h = 1080; B->unsupported = true;
        CHECK(t.ChooseMain(0, F) == &a, "swapchain nao suportada (ex.: nao-D3D11) nunca e escolhida");
        A->unsupported = true;
        CHECK(t.ChooseMain(0, F) == nullptr && !t.AnySupported(), "todas nao suportadas: nenhuma escolhida");
    }
    { // pequenas ignoradas
        ScTable t; auto* A = t.Touch(&a, 0); A->w = 200; A->h = 100;
        CHECK(t.ChooseMain(0, F) == nullptr, "swapchain pequena (<320x240) ignorada");
    }
    { // empate de area: a com mais Present
        ScTable t; auto* A = t.Touch(&a, 0); A->w = 1280; A->h = 720; A->presents = 3;
        auto* B = t.Touch(&b, 0); B->w = 1280; B->h = 720; B->presents = 90;
        CHECK(t.ChooseMain(0, F) == &b, "mesma area: vence a que mais apresenta");
    }
    { // tabela cheia troca a mais antiga
        ScTable t; int x[10];
        for (int i = 0; i < 8; i++) { auto* r = t.Touch(&x[i], 10 + i); r->w = 800; r->h = 600; }
        t.Touch(&x[0], 100);                 // x[0] fica recente; o mais antigo agora e x[1]
        auto* nr = t.Touch(&x[8], 101); nr->w = 1000; nr->h = 700;
        bool has1 = false, has0 = false, has8 = false;
        for (int i = 0; i < t.n; i++) { has1 |= t.r[i].sc == &x[1]; has0 |= t.r[i].sc == &x[0]; has8 |= t.r[i].sc == &x[8]; }
        CHECK(t.n == 8 && !has1 && has0 && has8, "tabela cheia (8): descarta a mais antiga e mantem a recente");
    }
    { // Touch repetido nao duplica
        ScTable t; t.Touch(&a, 1); t.Touch(&a, 2); t.Touch(&a, 3);
        CHECK(t.n == 1 && t.r[0].last == 3, "Touch repetido atualiza o mesmo registro");
    }
    (void)c; (void)d;
    printf(fails ? "FALHAS: %d\n" : "TUDO OK\n", fails);
    return fails;
}
