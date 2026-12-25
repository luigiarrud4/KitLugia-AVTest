# Página de Configurações — UX e layout final (24/12/2026)

Documento de referência da página `KitLugia.GUI/Pages/SettingsPage.xaml` depois das
melhorias de legibilidade, padronização dos ícones de informação e agrupamento dos
alertas inteligentes. O usuário validou o resultado ("ficou muito melhor").

## Resumo das decisões

1. **Alertas inteligentes nascem desligados (opt-in).** O Kit não dispara mais balões de
   RAM/CPU/processo não responsivo sozinho. Instalações antigas que ficaram com
   `Enable*=1` pelo padrão antigo são desligadas uma única vez pela migração
   `SmartAlertsOptInMigrated` (gravada em `TrayIconService.SaveSettings`).
2. **Um único padrão de ícone de informação.** O "i" dourado aparece **apenas nas linhas
   de opção**, na coluna da esquerda (mesma posição do título). Cabeçalhos de seção não
   usam mais "i": o conteúdo extra virou nota curta em cinza ou foi para o tooltip da linha.
3. **Grupo de alertas dependente do master.** As três opções de tipo de alerta ficam num
   bloco (`AlertTypesGroup`) mais escuro, com barra lateral, que escurece inteiro
   (opacidade 0.55) quando "Alertas inteligentes" está desligado. A dica no topo do grupo
   diz: *"TIPOS DE ALERTA — desligados enquanto 'Alertas inteligentes' estiver off"*.
4. **Limiares só aparecem quando o alerta correspondente está ligado.** Cada limiar
   ficou logo abaixo do toggle que o ativa, dentro do mesmo grupo, e não aparece quando
   desligado (evita poluir a tela):
   - `RAM alta por processo` → `Avisar acima de [ 2048 ] MB por processo (mín. 512)`
   - `CPU alta sustentada` → `Avisar acima de [ 80 ] % de CPU (10–100)`
5. **Campos numéricos no padrão da barra de busca.** Novo `NumberInputStyle`
   (`Themes/BaseStyles.xaml`): mesma superfície, bordas e foco dourado instantâneo,
   sem as animações de 0,2 s do `DarkTextBoxStyle` (que "piscavam" a cada passada de
   mouse). Ao focar, o valor inteiro é selecionado; `Enter` confirma movendo o foco.
6. **Legibilidade.** A página usa `TextOptions.TextFormattingMode="Display"`,
   `TextRenderingMode="ClearType"`, `SnapsToDevicePixels` e `UseLayoutRounding`.
   Descrições em `FontSize=12` com `#B8B8B8` (antes 11 com `#8A8A8A`).

## Layout por seção (ordem atual)

| Seção | Opções |
|---|---|
| INICIALIZAÇÃO | Iniciar com Windows · Animação de Intro · Duração da Intro · nota sobre fechar (X) para a bandeja |
| MÓDULOS DO KIT | Limpeza automática de RAM · GameBoost Pro · Turbo Boot · Turbo Shutdown · Standby Clean · Turbo Explorer automático · Download Boost |
| ÁUDIO | Anti-Stutter de Áudio + linha de status |
| MONITORAMENTO AVANÇADO | Alertas inteligentes (master) → grupo TIPOS DE ALERTA (RAM/CPU/Não responsivo, com limiares aninhados) → Detecção de vazamento · Análise de comportamento · Assistência de foco |
| SISTEMA | Notificações · Log Detalhado · nota sobre históricos (tarefas 20 / centro 50, nada persistido) |
| CONFIGURAÇÕES POR ÁREA | catálogo de atalhos para as páginas proprietárias |
| MODO DESENVOLVEDOR | toggle + lista do que aparece |
| TESTE DE PÁGINAS | botão de diagnóstico |
| DESINSTALAÇÃO | Criar Ponto de Restauração · Perguntar antes de desinstalar |

## Comportamentos (code-behind)

- `UpdateThresholdStatus()` (SettingsPage.xaml.cs):
  - `AlertTypesGroup.Opacity` = `1.0`/`0.55` conforme `EnableSmartAlerts`;
  - `TxtAlertTypesHint` visível só com o master desligado;
  - `PanelRamThreshold` visível só com `EnableSmartAlerts && EnableRamAlerts`;
  - `PanelCpuThreshold` visível só com `EnableSmartAlerts && EnableCpuAlerts`;
  - os três toggles de tipo ficam `IsEnabled = EnableSmartAlerts`.
- `NumberBox_GotKeyboardFocus` → `SelectAll()`; `NumberBox_KeyDown` (Enter) → move o foco
  (o commit/validação continua no `LostFocus` de cada campo).
- `LoadSettingsAsync` continua sendo a fonte de leitura do `TrayIconService`; não há
  campos de limiar soltos fora do grupo.

## Arquivos afetados

- `KitLugia.GUI/Services/TrayIconService.cs` — defaults `false` + migração
  `SmartAlertsOptInMigrated`.
- `KitLugia.GUI/Pages/SettingsPage.xaml` — layout, ícones, grupo, limiares, campos.
- `KitLugia.GUI/Pages/SettingsPage.xaml.cs` — `UpdateThresholdStatus`, handlers dos campos.
- `KitLugia.GUI/Controls/InfoButton.xaml` — opacidade do glifo 0.65 → 0.9.
- `KitLugia.GUI/Themes/BaseStyles.xaml` — `NumberInputStyle`.

## Verificação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug` → **0 erros / 0 avisos**.
- `dotnet C:/kltmpbuild5/UiShotHarness.dll --only Settings` → 3 páginas, **0 falhas**;
  capturas do topo e com `--scroll-y` (Monitoramento avançado) conferidas a olho.
- Verificação manual feita pelo usuário no app: alertas desligados por padrão, "i"
  alinhados à esquerda, grupo cinza conectado ao master, limiares aparecendo só ao
  ativar o respectivo alerta, texto legível e campos numéricos sem "pisca".
- Observação histórica: `docs/AUDITORIA_CONFIGURACOES_E_CENTRAL_CONFIG_2026-12-22.md`
  descreve a auditoria anterior; o padrão de alertas "todos habilitados" citado lá foi
  substituído por opt-in nesta data.
