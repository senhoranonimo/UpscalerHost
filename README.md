# UpscalerHost

Roda um app como subprocesso, força a janela dele a 720p, captura essa área e mostra em 1366x768
numa janela no canto da tela. Reserva um núcleo físico inteiro para si e tira esse núcleo do app.

## Compilar (no Windows 10 2004+ / Windows 11, com .NET 10 SDK)

    dotnet publish -c Release -r win-x64 --self-contained false

## Usar

    UpscalerHost [opções] -- C:\caminho\app.exe [args do app]

| Opção | Efeito |
|---|---|
| `--src 1280x720` | resolução em que o app é forçado a rodar |
| `--fit work\|screen\|none` | janela de saída sem borda: `work` = área de trabalho, como o botão maximizar, sem cobrir a barra de tarefas (padrão); `screen` = monitor inteiro, inclusive a barra; `none` = tamanho fixo de `--dst` |
| `--dst 1366x768` | tamanho fixo da janela de saída; implica `--fit none` |
| `--filter bicubic\|bilinear` | filtro preferido na GPU (padrão bicúbico) |
| `--no-cpu-assist` | impede a CPU de ajudar o upscale |
| `--budget <ms>` | orçamento de GPU do passe de upscale (padrão 4 ms) |
| `--core <n>` | núcleo físico reservado (padrão: o último) |
| `--no-vsync` | desliga V-Sync |
| `--keep-app` | não encerra o app ao sair |
| `--fps-limit <n>` | limita a saída a n quadros reais/s. Por padrão o app **não espera**: os `Present` acima do limite voltam com sucesso sem apresentar (quadro falso) e o app roda solto |
| `--frame-test <s>` | **frame teste**: a cada `s` segundos (ex.: 30) libera o app por 3 s, mede (mediana de janelas de 0,5 s, então uma travada pontual não derruba a medida; se a calibração cair mais de 30%, repete o teste em 5 s) quantos quadros reais o ambiente entrega (descontando os que o host perdeu) e calibra limite e framelock para essa capacidade, entre 5 fps e o `--fps-limit` (que é o teto mestre). Quadros acima disso são negados (falsos). O log do hook mostra `frame teste: capacidade ...` |
| `--limit-wait` | o limite segura o app no `Present` (comportamento antigo) |
| `--resize` | força a janela do app em `--src` (desligado por padrão; sem ele o app mantém o tamanho dele) |
| `--frameskip <n>` | pula n quadros entre cada quadro desenhado; ao app é devolvido sucesso mesmo quando o quadro foi pulado |
| `--framelock <n>` | mínimo de n quadros **reais**/s que o frameskip não pode pular (precisa de `--frameskip`) |
| `--no-inject` | não injeta a DLL (limitador/skip/lock deixam de valer no app) |
| `--capture auto\|hook\|dd` | de onde vem o quadro do app (padrão `auto`, ver "Modo direto") |
| `--no-chromium-flags` | não adiciona as flags anti-pausa a apps NW.js/Electron (o host os detecta sozinho) |
| `--eco` | modo econômico: bilinear, sem ajuda da CPU |
| `--log-dir <pasta>` / `--no-log` | pasta dos logs (padrão `logs\` ao lado do .exe) / desliga o log |

Exemplo: `UpscalerHost --fps-limit 60 --frameskip 1 --framelock 24 -- C:\app\app.exe`
(o app é limitado a 60 chamadas/s; metade é desenhada = 30 reais/s; nunca fica abaixo de 24 reais/s.)

Sair: **Ctrl+Alt+Q**.

## Como funciona

1. `CoreAffinity`: descobre os núcleos físicos (com seus threads SMT), reserva um para o host
   (prioridade alta) e restringe o app aos demais.
2. `TargetApp`: inicia o app, espera a janela e força a área cliente para 1280x720 no canto da tela.
3. `OutputWindow`: janela sem borda por cima (monitor inteiro, área de trabalho ou tamanho fixo), posicionada em pixels físicos, com a imagem ajustada ao tamanho real da janela mantendo a proporção (barras pretas se preciso); sem roubar foco e excluída da captura.
   O teclado continua indo para o app; o mouse é convertido (1366x768 → 1280x720) e repassado.
4. `Renderer`: Desktop Duplication → recorta os 1280x720 → upscale em shader (Catmull-Rom ou bilinear).
5. `AdaptiveSplit`: mede o tempo de GPU do passe. Se passar do orçamento: bicúbico → bilinear →
   a CPU faz a faixa inferior da imagem (bilinear, em até 50% da altura). Com folga, volta ao normal.

## Modo direto (uma tela só)

No modo antigo (`--capture dd`) o app desenha a janela dele, o Windows a compõe, o host captura o desktop
(Desktop Duplication) e desenha de novo: duas telas. No modo direto (`auto`, o padrão) a `UpscalerHook.dll`
copia o back buffer do app, dentro do `Present`, para uma **textura compartilhada** (keyed mutex) e **não
apresenta a janela do app**; o host lê essa textura e desenha só uma vez. A Desktop Duplication é desligada.

- Só entra no modo direto depois de um handshake: a DLL publica a textura, o host abre e confirma. Se algo falhar,
  o app continua apresentando normalmente e o host fica na captura do desktop.
- O host só desliga a Desktop Duplication quando o **primeiro quadro direto chegar de verdade**; se nada chegar em 3 s, recusa e fica no desktop (nunca tela preta).
- Apps com várias swapchains (Chromium: janelas auxiliares, devtools): o hook escolhe a **maior que está apresentando** e ignora as não-D3D11/pequenas; o log do hook lista as candidatas a cada 5 s.
- Funciona com apps **D3D11, 8 bits (RGBA/BGRA), sem MSAA**. D3D12, Vulkan, OpenGL e formatos HDR/10 bits ficam na captura do desktop.
- Como o app deixa de ser freado pelo vsync, sem `--fps-limit` o host impõe 60 fps ao app (senão ele rodaria solto).
- O host só redesenha/apresenta quando chega quadro novo (ou a cada 250 ms por segurança).

## Receita para jogos pesados (objetivo: fluidez, não fps)

Para um app que fica lento quando tenta desenhar tudo (testado com um jogo NW.js em Intel HD Graphics, ~13 fps):

```powershell
.\UpscalerHost --fps-limit 30 --frameskip 8 --framelock 6 -- C:\caminho\Game.exe
```

- `--frameskip 8` é só o teto de quadros pulados; quem decide o ritmo real é o `--framelock`.
- `--framelock 6`: nunca passa mais de ~167 ms sem um quadro real. Baixe (ex.: 4) para pular mais, suba para pular menos.
- O app não espera no `Present` (quadros falsos). O custo de desenhar dentro do app continua dele: o ganho está na apresentação e na fluidez, não no fps interno.
- Opcional: `--frame-test 30` calibra o piso sozinho pela capacidade medida.

## Roll-up (modo rápido temporário)

**Ctrl+Alt+R** liga/desliga o roll-up enquanto o host roda: limite 30, frameskip 29 e framelock 1, ou seja, ~1 quadro real por segundo e o app roda solto (sem esperar). Ao desligar, a configuração anterior volta e o frame teste recalibra na hora.
O hook não impede o app de desenhar internamente; ele só deixa de apresentar/copiar os quadros pulados.

## Diagnóstico de disco

A linha de log por segundo mostra `disco(leitura do app) X MB/s Y ops/s` (soma dos processos do app). Serve para saber se a lentidão vem de leitura de disco antes de pensar em cache em RAM.

## Apps Chromium (NW.js, Electron) e vários processos

- O Chromium renderiza em um **processo filho de GPU**, e é ele quem chama `Present`. O host injeta a DLL no processo principal
  e em cada processo do app que carregou `dxgi.dll` (e continua varrendo durante a execução), e usa o processo que mais chama `Present`.
  O log mostra `hook em: <pids>` e `app (PID n)`.
- O Chromium pausa ou reduz a renderização de uma janela **totalmente coberta** por outra (oclusão nativa de janelas), e a janela do host
  cobre a do app. Para apps NW.js/Electron (detectados por `icudtl.dat` + arquivos do runtime) o host acrescenta
  `--disable-features=CalculateNativeWinOcclusion`, `--disable-backgrounding-occluded-windows`, `--disable-renderer-backgrounding` e
  `--disable-background-timer-throttling`. Desligue com `--no-chromium-flags`.
- Se o app tiver sandbox (Electron costuma ter), o processo de GPU pode recusar a DLL ou não deixar o host abrir o bloco compartilhado:
  o log diz "O app recusou carregar a DLL" ou "sem bloco". NW.js roda sem sandbox por padrão.
- A janela do app é ajustada por tentativas até a área cliente ficar exatamente no tamanho pedido; se o app não aceitar,
  o host usa a área cliente real como origem (sem cortar a imagem).

## Logs

Cada execução grava `logs\upscalerhost-AAAAMMDD-HHMMSS.log` (host) e `...hook.log` (DLL dentro do app). O log do host
tem, a cada segundo: fps de saída e quadros novos, tempo de espera/captura, tempo de desenho, tempo do `Present`,
tempo de GPU do upscale, tempo da faixa feita pela CPU, **uso de CPU do host e do app** (100% = 1 núcleo) e os
contadores do hook (quadros reais, pulados, forçados, entregues ao host, descartados). Também registra o ajuste da janela do app,
launchers adotados, troca entre fonte direta e desktop, e erros com a pilha completa. Mande esses dois arquivos ao reportar problema.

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
