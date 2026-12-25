# RESET EXPLODE × KitLugia — comparação e auditoria do PawnIO

**Data:** 16/12/2026  
**Projeto comparado:** cópia local do repositório GustavoReset/ResetExplode  
**KitLugia:** branch aaa, versão de projeto 2.0.68  
**Escopo:** análise somente de leitura; nenhuma funcionalidade foi alterada.

## Conclusão principal

O RESET EXPLODE oferece uma camada de monitoramento de hardware mais completa, especialmente para temperatura real do pacote/núcleos da CPU, consumo, tensão, ventoinhas e sensores da placa-mãe. O KitLugia já coleta frequência, carga, consumo estimado por contadores de energia e temperatura ACPI/PDH, mas sua leitura de temperatura atual não acessa os sensores digitais internos do processador.

A diferença central é a pilha LibreHardwareMonitorLib + PawnIO usada pelo RESET EXPLODE. O botão CORRIGIR do RESET EXPLODE pode instalar PawnIO via WinGet após confirmação do usuário. O driver não está embutido nos arquivos Drivers seriais nem é instalado silenciosamente na inicialização.

## Como o RESET EXPLODE usa PawnIO

Evidências no código:

- ResetExplode.csproj referencia LibreHardwareMonitorLib 0.9.6.
- SensorMonitor.cs cria LibreHardwareMonitor.Hardware.Computer e habilita CPU, GPU, memória, placa-mãe, armazenamento, rede e controladores. Computer.Open() é executado em Task.Run; o refresh percorre Hardware/SubHardware e atualiza os sensores.
- SensorMonitor.CpuTemperature prioriza o sensor Package (Intel) ou Tctl/Tdie (AMD); se não existir, usa a maior temperatura entre os núcleos.
- SensorMonitor.DiagnoseCpuSensors diferencia falta de elevação, PawnIO ausente e falha de leitura.
- MainWindow.xaml.cs, BtnFixCpuSensors_Click, só oferece a instalação quando PawnIO está ausente. Após confirmação, abre cmd.exe com winget install --id namazso.PawnIO -e --accept-package-agreements --accept-source-agreements. O usuário acompanha o instalador; a janela pede para fechar e reabrir o RESET EXPLODE.
- Se winget.exe não existir, o aplicativo orienta atualizar o App Installer ou instalar PawnIO manualmente.
- SensorMonitor.IsPawnIOInstalled consulta HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO na visão de registro de 64 bits. Isso detecta a entrada de desinstalação; sozinho, não prova que o serviço/driver carregou nem que o sensor respondeu. O aplicativo complementa a checagem tentando obter a temperatura.
- app.manifest exige administrador.
- O ItemGroup EmbeddedResource de ResetExplode.csproj inclui Drivers\**\*, que são os pacotes CH340, CP210x, FTDI e Arduino. Não inclui PawnIO_setup.exe nem PawnIO.sys. O requisito documentado em README.md e LEIA-ME.txt é instalar PawnIO via winget.

Portanto, a descrição precisa é: o RESET EXPLODE detecta se PawnIO está instalado e oferece ao usuário instalar o pacote oficial pelo WinGet; não distribui seu próprio driver kernel junto dos drivers seriais.

## O que é PawnIO

PawnIO é um driver de kernel Windows separado, mantido por namazso. A LibreHardwareMonitor comunica com ele por uma interface de dispositivo e IOCTLs. O driver carrega módulos Pawn assinados e executa funções expostas por esses módulos, permitindo operações específicas de acesso a hardware que exigem privilégio de kernel, como MSRs da CPU e interfaces de sensores/SMU.

O INF oficial identifica o dispositivo como SoftwareDevice, registra um serviço de tipo SERVICE_KERNEL_DRIVER e configura StartType 3 (demand start). A ACL declarada no INF concede acesso a SYSTEM e Administrators. A biblioteca abre o dispositivo GLOBALROOT\Device\PawnIO e usa IOCTLs para carregar módulos e executar funções. Assim, o aplicativo não implementa seu próprio driver nem recebe uma interface irrestrita para executar qualquer código de kernel.

PawnIO continua sendo código em modo kernel: assinatura e módulos restritos reduzem a superfície exposta, mas não eliminam o risco inerente a um driver. A escolha é preferível à adoção de WinRing0 legado. A Microsoft confirma que a detecção VulnerableDriver:WinNT/Winring0 é válida e relaciona o driver à CVE-2020-14979. Não se deve contornar esse bloqueio adicionando exclusões do Defender ou reintroduzindo WinRing0.

A versão 0.9.6 da LibreHardwareMonitor atualiza módulos PawnIO para 2.2 e corrige a integração com uma nova versão do instalador. Isso torna importante manter biblioteca, instalador e módulos em versões compatíveis.

## Comparação com o KitLugia atual

| Área | RESET EXPLODE | KitLugia | Avaliação |
|---|---|---|---|
| Temperatura CPU | LibreHardwareMonitor: Package/Tctl/Tdie e sensores por núcleo, com PawnIO | PDH Thermal Zone Information via NativeMetricsHelper.GetCpuTemperatureC | RESET EXPLODE tem leitura mais específica do silício. A zona ACPI pode representar sensor da placa/firmware e pode não existir. |
| Potência CPU | Sensores de potência da LibreHardwareMonitor | PDH Power Meter/Energy (RAPL quando exposto), delta de energia convertido em watts | Ambos têm caminho de potência; o RESET EXPLODE agrega sensores por hardware. |
| Frequência e carga CPU | LibreHardwareMonitor e sensores por hardware | Contadores e helpers nativos do Kit, incluindo frequência/base/pico e carga | Kit já tem implementação própria relevante. |
| GPU | LibreHardwareMonitor + NVML/DXGI, P-state, PerfCap e sensores detalhados | GpuMonitor/GpuMetrics, DXGI, NVML/nvidia-smi e métricas por LUID | Há bastante sobreposição; comparar sensor por sensor antes de substituir qualquer parte. |
| Placa-mãe e ventoinhas | Enumeração ampla de sensores via LibreHardwareMonitor | Não foi localizada uma pilha equivalente de sensores Super I/O/ventoinhas no código consultado | RESET EXPLODE é mais completo nesta área. |
| Overlay de jogos | FPS via ETW, frametime/1% low, CPU/GPU/RAM/VRAM, clocks, temperatura, consumo e PerfCap | O Kit tem monitoramento e painel de desempenho, mas não foi identificada nesta auditoria uma sobreposição de jogo com o mesmo conjunto de telemetria | Vantagem do RESET EXPLODE para telemetria durante jogos. |
| Testes de desempenho | Benchmarks próprios de CPU, GPU, ray tracing, memória e disco; stress test com limite térmico | Kit tem ferramentas de diagnóstico e benchmarks específicos, mas não o mesmo pacote integrado de stress/benchmark gráfico | RESET EXPLODE é mais orientado a avaliação de desempenho de hardware. |
| Drivers USB seriais | Diagnóstico, reinstalação, versões no Driver Store, backup e drivers oficiais CH340/CP210x/FTDI/Arduino embutidos | Não foi localizada uma página equivalente no Kit | Recurso útil para placas Arduino/ESP32 e conversores USB-serial. |
| Manutenção do Windows | Otimização pontual, inicialização, ajustes para jogos | Central de reparos, desinstalador profundo, integridade, serviços, memória, tweaks, ferramentas de disco/ISO/WinPE | KitLugia cobre manutenção e recuperação do Windows com maior profundidade. |
| Gestão de memória e processos | Limpeza e otimização básica | Motor ISLC, controlador de memória por processo, limites e gestão de processos | Kit tem maior profundidade e controles próprios nesta área. |

## Situação exata da temperatura no KitLugia

NativeMetricsHelper.GetCpuTemperatureC abre uma consulta PDH e tenta contadores localizados de Thermal Zone Information/Temperature. Converte Kelvin para Celsius quando o valor excede 200. Essa fonte é uma zona térmica publicada pelo ACPI/firmware; não equivale necessariamente ao CPU Package nem aos sensores individuais de cada núcleo.

KitTaskManager.Performance.cs chama esse método e coloca -1 quando não há leitura. SystemInfoPage.xaml.cs também tenta o mesmo helper e mantém fallback do snapshot. O manifesto do Kit já exige administrador, então a elevação necessária para a pilha de sensores já faz parte do modelo de execução.

NativeMetricsHelper.GetCpuPowerWatts é separado: consulta PDH Power Meter/Energy e, quando recebe energia cumulativa em nJ, calcula watts pelo delta temporal. Não é leitura de temperatura e não deve ser confundido com o caminho PawnIO.

A busca no código atual do KitLugia não encontrou referência a LibreHardwareMonitor, PawnIO, WinRing0, MSR de temperatura ou uma implementação de leitura CPU Package. O Kit não instala nem carrega atualmente esse driver.

## Recomendações técnicas para uma futura integração

1. Avaliar LibreHardwareMonitorLib como backend de sensores em KitLugia.Core, começando por CPU Package/Tctl/Tdie, temperaturas por núcleo, potência, clocks, ventoinhas e sensores da placa-mãe.
2. Preservar PDH como fallback independente. Se PawnIO não estiver instalado ou não carregar, continuar exibindo carga, frequência, potência PDH e temperatura ACPI quando disponível, identificando a origem da temperatura na UI.
3. Reutilizar a instalação oficial PawnIO via WinGet com consentimento explícito, captura do código de saída e validação posterior da versão/driver e da leitura real. Não instalar em silêncio nem tratar apenas a chave Uninstall como prova de funcionamento.
4. Não criar driver kernel próprio para ler MSRs e não reintroduzir WinRing0. Usar a interface e os módulos oficiais PawnIO compatíveis com a versão fixada da LibreHardwareMonitor.
5. Fazer a abertura, atualização e fechamento do Computer fora da UI, com ciclo de vida único, cancelamento e proteção contra concorrência. A coleta de sensores deve ter intervalo controlado e ser pausada durante benchmarks sensíveis a latência, como o RESET EXPLODE já faz em alguns testes.
6. Antes de distribuir PawnIO_setup.exe ou binários de módulos no instalador do Kit, verificar a licença e as condições de redistribuição de PawnIO e dos módulos. A opção WinGet evita incorporar o instalador de terceiros ao pacote do Kit.
7. Validar em Intel e AMD, com Secure Boot e Memory Integrity/HVCI habilitados, sem desativar recursos de segurança. Confirmar valores plausíveis e comparar com BIOS/HWiNFO/FanControl; ausência de sensor deve resultar em N/A, nunca em zero fictício.

## Fontes

### Código-fonte local analisado

- ResetExplode/SensorMonitor.cs
- ResetExplode/MainWindow.xaml.cs
- ResetExplode/MainWindow.Dash.cs
- ResetExplode/ResetExplode.csproj
- ResetExplode/app.manifest
- ResetExplode/README.md
- ResetExplode/LEIA-ME.txt
- KitLugia.Core/TaskManager/NativeMetricsHelper.cs
- KitLugia.GUI/Windows/TaskManager/KitTaskManager.Performance.cs
- KitLugia.GUI/Pages/SystemInfoPage.xaml.cs
- KitLugia.GUI/app.manifest

### Referências externas

- LibreHardwareMonitor README: https://github.com/LibreHardwareMonitor/LibreHardwareMonitor
- LibreHardwareMonitor v0.9.6 release (módulos PawnIO 2.2 e correção do instalador): https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases
- PawnIO driver INF (serviço kernel, início sob demanda e ACL): https://github.com/namazso/PawnIO/blob/master/PawnIO/PawnIO.inf.in
- PawnIO interface usada pela LibreHardwareMonitor (device handle e IOCTL): https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/blob/master/LibreHardwareMonitorLib/PawnIo/PawnIo.cs
- Microsoft Defender — alerta válido para WinRing0/CVE-2020-14979: https://support.microsoft.com/pt-br/windows/security/threat-malware-protection/microsoft-defender-antivirus-alert-vulnerabledriver-winring0
