# Temperatura da GPU via D3DKMT — reprodução do Windows Task Manager

**Data:** 16/12/2026  
**Alvo de referência:** `C:\Windows\System32\Taskmgr.exe` 10.0.28000.3779 (x64)  
**Escopo:** Core compartilhado, KitTaskManager, SystemInfo e snapshot do Dashboard.

## Engenharia reversa

Na versão analisada do Task Manager, o caminho de leitura da temperatura da GPU está em `FUN_1400d8ad0`, associado ao fonte embutido `base\diagnosis\pdui\atm\main\gpuperfcounters.cpp`.

O fluxo abre o adaptador pelo LUID, consulta `D3DKMTQueryAdapterInfo` com `KMTQAITYPE_ADAPTERPERFDATA` (62), fecha o handle e converte `Temperature` dividindo por 10:

| Operação | Endereço no Taskmgr.exe |
|---|---:|
| `D3DKMTOpenAdapterFromLuid` | `0x1400d9b94` |
| `D3DKMTQueryAdapterInfo` | `0x1400d9bc4` |
| `D3DKMTCloseAdapter` | `0x1400d9bf0` |
| gravação do valor convertido | `0x1400d9be6` |

O Windows SDK 10.0.26100 confirma em `shared\d3dkmthk.h`:

- `KMTQAITYPE_ADAPTERPERFDATA = 62`, condicionado a WDDM 2.4 ou posterior.
- `D3DKMT_ADAPTER_PERFDATA` tem 64 bytes no layout x64.
- `Temperature` é um `ULONG` no offset `0x38`, em décimos de grau Celsius.
- Zero é tratado pelo Task Manager como temperatura indisponível.

O caminho de UI da referência procura `gpuTemperature`, `gpuTemperatureValue` e `sidebar_gpu_temp`. Também há metadata TraceLogging para `GpuTemperatureAvailabilityTransition`, com `PreviousTemperature` e `CurrentTemperature`; a função emissora desse evento não foi confirmada por xref.

## Implementação no KitLugia

### Core

Novo `KitLugia.Core/TaskManager/GpuTemperatureReader.cs`:

1. Recebe o LUID já obtido pelo DXGI (`GpuInfo`), sem procurar a GPU pelo nome.
2. Chama `D3DKMTOpenAdapterFromLuid` em `gdi32.dll`.
3. Chama `D3DKMTQueryAdapterInfo` com tipo 62 e buffer de 64 bytes.
4. Lê `D3DKMT_ADAPTER_PERFDATA.Temperature` no offset `0x38`.
5. Converte deci-Celsius para Celsius (`valor / 10.0`).
6. Fecha o adaptador em `finally` e libera o buffer mesmo em falha.

A estrutura de saída é declarada com layout explícito, incluindo os campos alinhados a 8 bytes. O leitor rejeita zero e valores acima de 200 °C como indisponíveis/anômalos. Falhas de API, driver ou entrada retornam `false` sem interromper a coleta do restante do hardware.

`GpuMetrics.GetAdapters()` agora prioriza D3DKMT e mantém `nvidia-smi` como fallback para drivers que não forneçam essa consulta. `GpuAdapterInfo` preserva as duas partes do LUID para reutilização pelos coletores em tempo real.

### KitTaskManager

`KitTaskManager.Performance.cs` consulta D3DKMT no worker de amostragem, por adaptador. Nesse tick em tempo real, `nvidia-smi` só é iniciado quando a leitura nativa falha. A montagem inicial de `GpuMetrics.GetAdapters()` ainda consulta `nvidia-smi` para os campos auxiliares já existentes (nome comercial, driver, VRAM reservada e utilização). A temperatura alimenta o resumo do card, a linha do painel e a cor térmica já existentes.

### Restante do Kit

- `SystemInfoPage` já consome `GpuMetrics`; o casamento do adaptador passou a usar `GpuMetrics.NamesMatch`, tolerando diferenças de sufixo no nome.
- `DashboardManager` agora preenche `SystemStats.GpuTemp` pela cascata compartilhada e `SystemStats.CpuTemp` pelo coletor PDH de Thermal Zone que o KitTaskManager já usa.
- `NativeMetricsHelper.GetCpuTemperatureC()` agora serializa o acesso ao handle PDH estático com um lock, pois TaskManager, SystemInfo e Dashboard podem consultar em paralelo.

**Limite importante:** D3DKMT fornece a temperatura principal do adaptador reportada pelo driver. Não equivale a hotspot, temperatura de memória ou a uma matriz de sensores. A temperatura de CPU continua sendo a zona térmica ACPI/PDH existente; não foi inferida uma API universal de temperatura de CPU a partir da análise da GPU.

## Validação no host

GPU detectada: NVIDIA GeForce RTX 5070 Ti, LUID `luid_0x00000000_0x00016974`.

- Leitura direta D3DKMT: 49,8 °C (amostra do harness).
- `GpuMetrics`: 49,8 °C, com LUID preservado e fonte nativa priorizada.
- Dashboard: CPU 27,9 °C e GPU 50,1 °C; a leitura de GPU ficou dentro de 1 °C de `GpuMetrics`.
- `nvidia-smi`: 49,79 °C na mesma execução, confirmando a leitura independente.
- KitTaskManager: card `6% (50 °C)` e painel `Temperatura: 50 °C`.
- O harness também confirmou que as quatro engines, as barras de VRAM e o painel continuam funcionais.

Comandos executados:

```powershell
dotnet build KitLugia.Core\KitLugia.Core.csproj -c Release --no-restore
dotnet build KitLugia.GUI\KitLugia.GUI.csproj -c Release --no-restore
dotnet run --project tests\GpuHarness\GpuHarness.csproj -c Release --no-restore
```

Resultado: Core 0 avisos / 0 erros; GUI 0 avisos / 0 erros; GpuHarness `ALL-PASS`, incluindo a prova adicional do Dashboard.

## Fallbacks e compatibilidade

- WDDM 2.4+ com suporte do driver: D3DKMT.
- Consulta ausente/rejeitada ou sensor indisponível: `nvidia-smi` para NVIDIA.
- Outros adaptadores sem resposta D3DKMT: temperatura indisponível (`—`), sem inventar valor.
- A implementação não exige elevação e não altera driver, registro ou configuração de energia.
