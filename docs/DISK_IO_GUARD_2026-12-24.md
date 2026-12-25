# Proteção de disco (Disk I/O Guard) — pesquisa e implementação (24/12/2026)

Pedido: detectar processos que saturam o SSD/NVMe (ex.: Windows Search) e limitá-los a
50% de uso máximo para evitar que o sistema trave.

## O que a pesquisa mostrou

- **API de limite duro de I/O por job object** (`SetIoRateControlInformationJobObject` /
  `JOBOBJECT_IO_RATE_CONTROL_INFORMATION`) **não é suportada a partir do Windows 10 1607**
  (portanto também não no Windows 11) — a própria documentação da Microsoft marca a função
  como *"Windows 10, version 1607, and newer: This function is not supported."*
  (https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-setioratecontrolinformationjobobject)
- O que funciona em Windows moderno:
  1. **Prioridade de I/O por processo** via `NtSetInformationProcess(ProcessIoPriority = 33)`
     — níveis 0..3 (Muito Baixa..Alta). Não impõe teto percentual, mas o agendador de I/O
     passa a atender o resto do sistema antes do processo. A Microsoft só documenta o modo
     "background" (SetPriorityClass com PROCESS_MODE_BACKGROUND_BEGIN/BEGIN), equivalente a
     "Muito Baixa".
  2. **Hard throttling por duty-cycle** (a mesma técnica usada pelo Process Lasso e por
     ferramentas de terceiros): amostrar a taxa de I/O do processo (`GetProcessIoCounters`)
     e, enquanto ele passa do teto, **suspender/retomar** o processo em ciclos curtos
     (`NtSuspendProcess`/`NtResumeProcess`). Ex.: teto de 50% => o processo só roda metade
     de cada janela de 200 ms.
  3. O contador de disco ocupado vem de `PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total")`.

## Implementação no Kit

Novo `KitLugia.Core/TaskManager/DiskIoGuard.cs`:
- Loop em thread própria (LongRunning) iniciado somente quando habilitado nas Configurações.
- A cada 1 s: lê `% Disk Time`; se não estiver acima do limiar (85%) libera os processos e
  sai. Caso contrário, mede a taxa de I/O por processo (reaproveita `ProcessIoHelper` —
  `GetProcessIoCounters`) e considera candidatos os que passam de 30 MB/s.
- Pega os até 3 processos mais pesados e, para cada um:
  - guarda a prioridade de I/O original e baixa para **Muito Baixa**;
  - aplica o **duty-cycle**: ciclo de 200 ms com `suspendMs = 200 - 200*percent/100`
    (50% => 100 ms suspenso / 100 ms rodando).
- Libera quando o processo fica 3 s abaixo do limiar ou quando o disco desafoga.
- **Nunca limita**: processos críticos do Windows (System, smss, csrss, wininit, services,
  lsass, winlogon, dwm, svchost, audiodg, MsMpEng, etc.), o app em primeiro plano
  (`GetForegroundWindow`) e o próprio Kit.

Configurações:
- `TrayIconService`: `DiskGuardEnabled` (padrão **false**, opt-in) e `DiskGuardMaxPercent`
  (padrão 50, faixa 10–90), persistidos em `HKCU\Software\KitLugia\TraySettings`
  (`DiskGuardEnabled`, `DiskGuardMaxPercent`). `ApplyDiskGuardSettings()` chama
  `DiskIoGuard.Configure`; `DisposeCore` chama `DiskIoGuard.Stop()`.
- `SettingsPage`: nova seção **PROTEÇÃO DE DISCO (SSD)** com toggle "Limitar processos que
  saturam o disco", campo numérico "Limite de uso do disco" (50) usando `NumberInputStyle`
  e tooltips explicando o duty-cycle e as proteções.

## Limitações conhecidas (documentar para o usuário)
- É um **hard throttle por suspensão**: o processo limitado pode ficar lento (a interface
  dele congela em ciclos de 100 ms enquanto dura o pico). Não é um escalonador de I/O fino.
- Não há filtro por arquivo/volume; o teto vale para a taxa total do processo.
- Processo em primeiro plano é poupado de propósito (se você está copiando arquivos, a
  cópia não é limitada).
- `% Disk Time` pode variar por driver; se o contador falhar, o guardião considera o disco
  saturado e decide apenas pelas taxas dos processos.

## Verificação
- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug` → 0 erros / 0 avisos.
- `UiShotHarness --only Settings` → 3 páginas, 0 falhas; card "PROTEÇÃO DE DISCO (SSD)"
  conferido (toggle + campo 50 alinhados).
- Nenhum processo real foi suspenso durante a validação (recurso foi deixado desligado
  por padrão).
