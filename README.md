# UpscalerHost

Roda um app como subprocesso, força a janela dele a 720p, captura essa área e mostra em 1080p
numa janela de tela cheia. Reserva um núcleo físico inteiro para si e tira esse núcleo do app.

## Compilar (no Windows 10 2004+ / Windows 11, com .NET 8 SDK)

    dotnet publish -c Release -r win-x64 --self-contained false

## Usar

    UpscalerHost [opções] -- C:\caminho\app.exe [args do app]

| Opção | Efeito |
|---|---|
| `--src 1280x720` / `--dst 1920x1080` | resoluções de entrada e saída |
| `--filter bicubic\|bilinear` | filtro preferido na GPU (padrão bicúbico) |
| `--no-cpu-assist` | impede a CPU de ajudar o upscale |
| `--budget <ms>` | orçamento de GPU do passe de upscale (padrão 4 ms) |
| `--core <n>` | núcleo físico reservado (padrão: o último) |
| `--no-vsync` | desliga V-Sync |
| `--keep-app` | não encerra o app ao sair |

Sair: **Ctrl+Alt+Q**.

## Como funciona

1. `CoreAffinity`: descobre os núcleos físicos (com seus threads SMT), reserva um para o host
   (prioridade alta) e restringe o app aos demais.
2. `TargetApp`: inicia o app, espera a janela e força a área cliente para 1280x720 no canto da tela.
3. `OutputWindow`: janela 1920x1080 por cima, sem roubar foco e excluída da captura.
   O teclado continua indo para o app; o mouse é convertido (1080p → 720p) e repassado.
4. `Renderer`: Desktop Duplication → recorta os 1280x720 → upscale em shader (Catmull-Rom ou bilinear).
5. `AdaptiveSplit`: mede o tempo de GPU do passe. Se passar do orçamento: bicúbico → bilinear →
   a CPU faz a faixa inferior da imagem (bilinear, em até 50% da altura). Com folga, volta ao normal.

## Limitações conhecidas

- Mouse: repassado por mensagens de janela. Apps/jogos que leem mouse por Raw Input,
  DirectInput ou travam o cursor não vão responder corretamente.
- Janelas de tamanho fixo ou DPI diferente de 100% podem não aceitar 720p exato (o host avisa).
- Só o monitor principal; app em tela cheia exclusiva não pode ser capturado (use modo janela).
- A faixa feita pela CPU vem com 1 quadro de atraso (leitura sem travar a GPU).
