# Monitor de RAM — card "Disco por processo" (24/12/2026)

Pedido: na página do Monitor de RAM (TraySettingsPage), criar um card novo no rodapé,
minimizado por padrão, nos mesmos moldes da lista por processo de RAM, mas com uso de
disco: porcentagem, leitura/escrita, IOPS e latência.

## Implementação

- `KitLugia.Core/TaskManager/DiskMetrics.cs`: leitura agregada do disco via
  `PerformanceCounter("PhysicalDisk", ...)` reutilizando instâncias:
  - `% Disk Time` (`_Total`) → uso do disco em %;
  - `Avg. Disk sec/Transfer` (s) → latência média em ms;
  - `Disk Bytes/sec` → throughput total.
- `KitLugia.GUI/Pages/TraySettingsPage.xaml`: card **"💽 DISCO POR PROCESSO — uso,
  leitura/escrita, IOPS e latência"** no fim da página, com `ToggleButton` (chevron ▶/▼)
  e painel `PanelDiskSection` iniciando `Collapsed` (minimizado).
- `TraySettingsPage.xaml.cs`:
  - `TglDiskSection_Click` expande/recolhe e dispara a primeira leitura;
  - `RefreshDiskProcessList` amostra em background (Task.Run) com
    `ProcessIoHelper.SampleProcessIo` (bytes/s e IOPS por processo) + `DiskMetrics.Read()`,
    e atualiza a UI; o timer de 2 s chama a atualização só quando o card está expandido;
  - linhas com top 12 processos por taxa, colunas: PROCESSO, DISCO %, LEITURA, ESCRITA,
    IOPS; cabeçalho mostra uso do disco, latência média e total do disco;
  - % de disco por processo = uso global do disco × participação do processo no total de
    bytes/s (aproximação: Windows não expõe % de disco por processo).
- Latência é exibida no cabeçalho (média do disco inteiro): o Windows não fornece
  latência por processo.

## Teste realizado
- `tests/DiskCardProbe`: abriu a TraySettingsPage, clicou em `TglDiskSection` e verificou
  `itens=11` e o resumo preenchido com dados reais ("Disco: 1% de uso · Latência média:
  0,0 ms · Total no disco: 8,3 MB/s").
- `UiShotHarness --only TraySettings`: 0 falhas; card minimizado conferido no rodapé.
- Build `KitLugia.GUI` Debug: 0 erros / 0 avisos.

## Ações por processo (24/12, cont.)

O card agora tem uma coluna **AÇÕES** com três botões por linha:

- 🎯 / ✔ **Limitar / Liberar**: aplica `DiskIoGuard.ThrottleManually(pid)` (duty-cycle no
  teto configurado + prioridade de I/O Muito Baixa) mesmo com o guardião automático
  desligado; o botão vira ✔ enquanto o processo está limitado e libera com
  `ReleaseManual(pid)`. Limites manuais não são liberados pelo sampler automático.
- ⛔ **Encerrar**: pede confirmação e chama `Process.Kill()` no PID.
- 📂 **Abrir local**: abre o Explorer selecionando o executável do processo
  (`MainModule.FileName`).

`DiskIoGuard` ganhou `IsThrottled`, `IsManualThrottled`, `ThrottleManually`, `ReleaseManual`;
o loop passa a rodar enquanto houver limite manual mesmo com o guard automático desligado
(`HasAnyThrottled`) e `Configure(false)` só libera os automáticos (`ReleaseAllAuto`).

### Testes
- `tests/DiskGuardProbe`: abriu um `notepad.exe`, aplicou `ThrottleManually` (confirmou
  `IsManual=True`/`IsThrottled=True`), aguardou 700 ms com o processo vivo e liberou
  (`IsThrottled=False`). Notepad encerrado no fim.
- `tests/DiskCardProbe`: card expande, lista 12 processos e resumo ao vivo.
- Build Debug 0 erros / 0 avisos.

## Limite de disco por processo + menu de configurações (24/12, cont.)

Cada linha do card agora replica o padrão de controles do Limitador de RAM:

- **Campo de limite (%)**: grava o teto daquele processo em
  `HKCU\Software\KitLugia\DiskGuard\Processes\<ProcessName>` (`LimitPercent`, `Enabled`).
- **🎯 / ✔**: aplica/libera o limite agora no PID (usa o % salvo ou o teto global).
- **⚙️**: abre o overlay `Controls/DiskProcessConfigOverlay` com as configurações do
  processo — ativar limite, limite % (10–90), **Encerrar processo** e **Abrir local**.
- **Toggle**: ativa/desativa o limite salvo do processo (persistente).
- **✕**: remove a configuração salva e libera o processo.

`KitLugia.Core/TaskManager/DiskLimitStore.cs` (novo) persiste os limites por processo.
`DiskIoGuard.SetConfiguredProcesses` aplica os limites salvos a qualquer instância rodando
(e reaplica a cada 3 s para novas instâncias), respeitando o percentual de cada processo
(`ThrottleState.PercentOverride`). O duty-cycle passou a ser por processo.

`TrayIconService.ReloadDiskProcessLimits()` é chamado ao salvar/remover.

### Teste
- `tests/DiskGuardProbe`: com notepad, `SetConfiguredProcesses([("notepad",40)])` deixou
  `IsThrottled=True`; limpar a lista liberou (`IsThrottled=False`).
- `tests/DiskCardProbe`: card abre e coleta dados (quando há I/O lista os processos).
- Build Debug 0 erros / 0 avisos.
