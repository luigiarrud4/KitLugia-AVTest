# Task Scheduler — integração dos mecanismos úteis no KitLugia

**Data:** 27/12/2026  
**Referência analisada:** Windows 11 x64, build 28000; `taskschd.msc`, `taskschd.dll` e `schedsvc.dll` via IDA Pro 9.3.  
**Projeto:** KitLugia, branch `aaa`.

## O que a engenharia reversa confirmou

- `taskschd.msc` é um documento XML de console MMC; a interface é hospedada por `mmc.exe`.
- `taskschd.dll` implementa a API COM do Agendador e `schedsvc.dll` contém o serviço nativo. Ambos são PE x64 em C++/MSVC.
- O serviço usa `PcwCollectData` e o conjunto `Processor Information(_Total)` para avaliar disponibilidade/ociosidade da CPU; consulta também métricas de disco por WMI/PCW.
- `NtPowerInformation` é usado para estruturas de bateria, estado de energia e execução. `PowerSettingRegisterNotification` acompanha mudanças de alimentação, bateria, presença e tela.
- Não foi encontrada rotina de temperatura de CPU/GPU nesses dois módulos. As consultas de processador servem para disponibilidade/idle; não são sensores térmicos.

## O que o Kit já possuía

Os mecanismos úteis já estavam integrados em áreas correspondentes:

| Mecanismo | Implementação existente no Kit |
|---|---|
| Disponibilidade/uso global da CPU | `Win32Api.GetSystemCpuLoad()` por delta de `GetSystemTimes`; `NativeMetricsHelper.GetSystemCpuPercent()` e `% Processor Utility` via PDH |
| Frequência e desempenho por processador | `NativeMetricsHelper`, com `CallNtPowerInformation(ProcessorInformation)` como informação nominal/fallback e PDH `% Processor Performance` para clock atual |
| Potência/energia da CPU | `NativeMetricsHelper.GetCpuPowerWatts()`, contador cumulativo PDH/RAPL convertido por delta temporal |
| Temperatura ACPI | `NativeMetricsHelper.GetCpuTemperatureC()` via PDH Thermal Zone, com rastreador de fonte sem atualização |
| Temperatura da GPU | `GpuTemperatureReader` via D3DKMT, com fallback `nvidia-smi` quando aplicável |
| Estado de alimentação para perfil de baixa latência | `GamingLatencyPowerProfile`, que consulta AC/DC e preserva o perfil de bateria |
| Ociosidade de processos e pressão de memória | GameBoost, ProBalance e RAM Limiter já mantêm amostras por PID, page faults, memória livre e notificação nativa de baixa memória |

Não foi copiada a implementação privada do Agendador. As APIs públicas e os coletores já existentes no Kit fornecem os sinais equivalentes com menor acoplamento.

## Integração nova: RAM Limiter — Governador

Antes, o Governador decidia esvaziar um working set quando o processo-alvo tinha poucos page faults e CPU abaixo de 3%, desde que houvesse RAM livre. Isso podia considerar o alvo ocioso mesmo quando outro aplicativo mantinha o sistema ocupado.

Agora, `ApplyProcessRamLimits()` coleta uma única amostra global de CPU por ciclo e o Governador só chama `EmptyWorkingSet` quando todas as condições são verdadeiras:

1. CPU global abaixo de 20%.
2. CPU do processo-alvo abaixo de 3%.
3. Page faults do alvo abaixo de 100/s.
4. RAM livre de pelo menos 2 GB.

Se a leitura global ainda não tiver baseline ou estiver indisponível, o trim agressivo fica bloqueado naquele ciclo. O teto de Working Set e a prioridade de memória continuam funcionando como contenção suave. O modo Direto mantém o comportamento explícito já configurado pelo usuário.

`Win32Api.GetSystemCpuLoad()` passou a amortizar leituras por 200 ms. ProBalance e RAM Limiter compartilham o mesmo valor; chamadas próximas reutilizam a última amostra, evitando que a segunda chamada consuma um delta quase nulo e interprete a CPU como 0% ocupada. A amostra é capturada fora do loop de processos e compartilhada entre todos os grupos do ciclo.

## Validação

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 avisos / 0 erros.
- `dotnet build KitLugia.sln -c Release --no-restore`: sucesso, 0 avisos / 0 erros.
- `dotnet run --project tests\RamLimiterBench\RamLimiterBench.csproj -c Release --no-restore`: `OK`; verificou gate global, amostra única por ciclo, cache de 200 ms e preservação dos modos Direto/Adaptativo.
- O harness também consultou `GetSystemTimes` em modo somente leitura: primeira amostra `-1` (baseline), amostra seguinte `68%` nesta execução e chamada imediata seguinte manteve `68%`, confirmando o cache de 200 ms.
- `git diff --check`: exit 0. Git mostrou somente avisos preexistentes de normalização LF/CRLF em arquivos modificados.
- A auditoria do RAM Limiter é estática; a única chamada nativa adicional do harness lê `GetSystemTimes`. Ele não executa `EmptyWorkingSet`, não altera processos reais e não modifica preferências/Registro.

## Limites

- O Task Scheduler não fornece temperatura de CPU/GPU nesses módulos; nenhuma leitura térmica nova foi inferida.
- O gate global foi aplicado ao trim agressivo do Governador. Não altera o modo Direto, a política Adaptativa, o plano de energia ou tarefas agendadas do Windows.
- Nenhum serviço, tarefa, registro, driver, BIOS ou estado de energia foi alterado durante a análise/validação.
- Sem commit, deploy ou publicação.
