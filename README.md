# UpscalerHost

Roda um app como subprocesso, força a janela dele a 720p, captura essa área e mostra em 1366x768
numa janela no canto da tela. Reserva um núcleo físico inteiro para si e tira esse núcleo do app.

## Compilar (no Windows 10 2004+ / Windows 11, com .NET 10 SDK)

    dotnet publish -c Release -r win-x64 --self-contained false

## Usar

    UpscalerHost [opções] -- C:\caminho\app.exe [args do app]

| Opção | Efeito |
|---|---|
| `--src 1280x720` / `--dst 1366x768` | resoluções de entrada e saída |
| `--filter bicubic\|bilinear` | filtro preferido na GPU (padrão bicúbico) |
| `--no-cpu-assist` | impede a CPU de ajudar o upscale |
| `--budget <ms>` | orçamento de GPU do passe de upscale (padrão 4 ms) |
| `--core <n>` | núcleo físico reservado (padrão: o último) |
| `--no-vsync` | desliga V-Sync |
| `--keep-app` | não encerra o app ao sair |
| `--fps-limit <n>` | limita o app a n quadros/s (segura o app no `Present`; também limita a saída) |
| `--frameskip <n>` | pula n quadros entre cada quadro desenhado; ao app é devolvido sucesso mesmo quando o quadro foi pulado |
| `--framelock <n>` | mínimo de n quadros **reais**/s que o frameskip não pode pular (precisa de `--frameskip`) |
| `--no-inject` | não injeta a DLL (limitador/skip/lock deixam de valer no app) |

Exemplo: `UpscalerHost --fps-limit 60 --frameskip 1 --framelock 24 -- C:\app\app.exe`
(o app é limitado a 60 chamadas/s; metade é desenhada = 30 reais/s; nunca fica abaixo de 24 reais/s.)

Sair: **Ctrl+Alt+Q**.

## Como funciona

1. `CoreAffinity`: descobre os núcleos físicos (com seus threads SMT), reserva um para o host
   (prioridade alta) e restringe o app aos demais.
2. `TargetApp`: inicia o app, espera a janela e força a área cliente para 1280x720 no canto da tela.
3. `OutputWindow`: janela 1366x768 por cima, sem roubar foco e excluída da captura.
   O teclado continua indo para o app; o mouse é convertido (1366x768 → 1280x720) e repassado.
4. `Renderer`: Desktop Duplication → recorta os 1280x720 → upscale em shader (Catmull-Rom ou bilinear).
5. `AdaptiveSplit`: mede o tempo de GPU do passe. Se passar do orçamento: bicúbico → bilinear →
   a CPU faz a faixa inferior da imagem (bilinear, em até 50% da altura). Com folga, volta ao normal.

## Limitador, frameskip e framelock (UpscalerHook.dll)

`native/hook.cpp` vira a `UpscalerHook.dll`, que o host injeta no app (CreateRemoteThread + LoadLibrary).
Ela troca `IDXGISwapChain::Present` e `Present1` (D3D10/11/12). Em cada quadro:
1. **limitador**: espera até o prazo do próximo quadro;
2. **frameskip**: nos quadros a pular devolve `S_OK` sem chamar o `Present` real (o app acredita que foi apresentado);
3. **framelock**: se o próximo quadro já estouraria o intervalo máximo (1/n s), força um `Present` real.

A lógica de ritmo está em `native/pacer.h` (testada por `native/test_pacer.cpp`). Estatísticas aparecem
no título do console. Recompilar a DLL: `native/build_hook.sh` (mingw-w64) ou, no Visual Studio,
`cl /LD /O2 /EHsc /std:c++17 hook.cpp /Fe:UpscalerHook.dll user32.lib`.

## Limitações conhecidas

- Hook: só apps x64 que usam DXGI (D3D10/11/12). OpenGL, Vulkan e D3D9 não são interceptados.
- Pular o `Present` não pula o trabalho de CPU do app (ele ainda calcula e envia o quadro); o limitador
  é quem reduz o uso de CPU. Apps que esperam o presente (waitable swap chain, vsync estrito) podem travar com skip alto.
- Jogos com anti-cheat bloqueiam ou punem injeção de DLL: não use em jogos online protegidos.
  Antivírus podem alertar sobre a DLL (é um injetor sem assinatura).

- Mouse: repassado por mensagens de janela. Apps/jogos que leem mouse por Raw Input,
  DirectInput ou travam o cursor não vão responder corretamente.
- Janelas de tamanho fixo ou DPI diferente de 100% podem não aceitar 720p exato (o host avisa).
- Só o monitor principal; app em tela cheia exclusiva não pode ser capturado (use modo janela).
- A faixa feita pela CPU vem com 1 quadro de atraso (leitura sem travar a GPU).
