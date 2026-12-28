# Aero Peek / prévia do Explorer — origem no KitLugia

**Data:** 27/12/2026  
**Tipo:** rastreamento de comportamento e decisão de UX  
**Status:** corrigido no código e validado por build em 27/12/2026.

## Onde está no código

O comportamento está dentro do perfil **Gaming Latency**, no Core:

- `KitLugia.Core/SystemTweaks.cs` — `OptimizeGamingLatency()` (aprox. linha 3842).
- `KitLugia.Core/SystemTweaks.cs` — `IsGamingLatencyOptimized()` (aprox. linha 4547).
- `KitLugia.Core/SystemTweaks.cs` — `RevertGamingLatency()` (aprox. linha 4605).
- `KitLugia.Core/GeneralRepairManager.cs` — reparo **"Corrigir Aero Snap / Peek"** (aprox. linha 355).

## Causa exata

Em `OptimizeGamingLatency()`, o bloco `// DWM e Efeitos` escreve em:

`HKCU\Software\Microsoft\Windows\DWM`

| Valor | Dado aplicado | Efeito pretendido |
|---|---:|---|
| `Composition` | `1` | Mantém composição do Desktop Window Manager. |
| `Animations` | `0` | Reduz/desativa animações da interface. |
| `EnableAeroPeek` | `0` (removido) | O perfil não deve mais alterar esse recurso. |
| `OverlayTestMode` | `5` | Ajuste de overlay do DWM usado pelo perfil. |

O ponto incorreto era `EnableAeroPeek=0`: o perfil deveria suavizar/reduzir efeitos visuais, não remover recursos de interação do Windows. O desligamento das animações (`Animations=0`) é o ajuste diretamente relacionado à suavização; Aero Peek é uma funcionalidade separada.

A verificação `IsGamingLatencyOptimized()` não exige mais nenhum estado para `EnableAeroPeek`; o perfil continua válido independentemente da preferência do usuário.

Na reversão `RevertGamingLatency()`, o Kit restaura `Animations=1` e remove `OverlayTestMode`, sem tocar em `EnableAeroPeek`.

## Reparo relacionado

`GeneralRepairManager.cs`, reparo **"Corrigir Aero Snap / Peek"**:

- ativa `WindowArrangementActive=1` em `HKCU\Control Panel\Desktop`;
- define `EnableAeroPeek=1` em `HKCU\Software\Microsoft\Windows\DWM`;
- remove `DisablePreviewDesktop` em `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`;
- define `DisallowShaking=0`.

O reparo agora verifica também `EnableAeroPeek=1`, alinhando o diagnóstico e a correção.

## Decisão de comportamento para futuras alterações

O princípio correto é **suavizar a interface sem retirar funções**:

1. Manter o ajuste de animações (`Animations`) como opção de desempenho visual.
2. Não desativar Aero Peek como efeito colateral de Gaming Latency.
3. Não exigir `EnableAeroPeek=0` para considerar Gaming Latency aplicado.
4. Ao reverter, não alterar Aero Peek: ele fica fora do escopo do perfil.
5. No `App.OnStartup`, chamar `EnsureAeroPeekEnabled()`: se o valor existir e estiver em `0`, gravar `1` e confirmar a leitura. Valor ausente é preservado como padrão do Windows; a rotina não cria a chave nem altera outras opções do DWM.
6. O reparo Aero Snap/Peek também ativa e verifica `EnableAeroPeek=1`.

## Arquivos alterados

- `KitLugia.Core/SystemTweaks.cs`: removida a escrita e a checagem de Aero Peek do Gaming Latency; reversão não altera o valor; adicionada rotina idempotente de startup.
- `KitLugia.GUI/App.xaml.cs`: rotina chamada no início de `OnStartup`, inclusive em inicializações `--tray` e modos especiais que passam pelo WPF.
- `KitLugia.Core/GeneralRepairManager.cs`: reparo e verificação Snap/Peek agora incluem DWM.

O bootstrap headless `--worker` não inicializa WPF e não executa essa rotina; ele não é uma inicialização normal da aplicação.
