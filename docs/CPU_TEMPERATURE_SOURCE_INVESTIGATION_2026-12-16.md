# Investigação da temperatura real da CPU — ASUS PRIME Z790M-PLUS / i5-14600KF

**Data:** 2026-12-16  
**Escopo:** descobrir uma fonte real de temperatura para o KitLugia sem depender de HWMonitor/HWiNFO ou instalar um driver de monitoramento de terceiros; priorizar interfaces nativas do Windows, firmware ASUS e componentes Intel já instalados.

## Conclusão executiva

O valor de **27,85 °C** mostrado atualmente pelo KitLugia não é uma leitura real do pacote da CPU. É um valor fixo de fallback retornado pelo firmware ACPI desta placa-mãe.

Foram examinadas as interfaces ACPI/WMI, ASUS WMI/Super I/O, Intel Platform Monitoring Technology (PMT) e Intel Platform Framework (IPF). Nenhuma delas forneceu uma leitura de CPU Package/DTS utilizável em modo de usuário nesta instalação.

**Decisão técnica:** preservar a leitura bruta de `27,85 °C` (arredondada para 28 °C), mas não apresentá-la sozinha como temperatura CPU Package validada. O Kit deve acrescentar o estado `N/D` em cinza quando a leitura permanecer sem variação por 45 segundos. Esse estado indica ausência de atualização observável; isoladamente, não prova que o sensor esteja defeituoso, pois uma temperatura real também pode permanecer estável.

Na investigação inicial, nenhum código-fonte foi alterado. Na etapa de implementação descrita abaixo, foi adicionado apenas o rastreamento de atualização visual da leitura. Nenhum driver foi instalado, iniciado ou removido. Nenhuma escrita foi feita em SMBus, EC ou registradores do Super I/O.

## Máquina e leitura observada

- CPU: Intel Core i5-14600KF (Raptor Lake-S / desktop).
- Placa-mãe: ASUS PRIME Z790M-PLUS.
- BIOS: American Megatrends Inc. 1836.
- Instância ACPI: `ACPI\ThermalZone\TZ00_0`.
- `MSAcpi_ThermalZoneTemperature.CurrentTemperature`: `3010`.
- Conversão ACPI: `3010 / 10 - 273,15 = 27,85 °C`.

Cinco leituras WMI separadas por dois segundos retornaram exatamente `3010` em todas as amostras.

## 1. ACPI: causa exata dos 27,85 °C

As tabelas ACPI DSDT/SSDT foram extraídas por `GetSystemFirmwareTable()` (API do Windows) e desmontadas com ACPICA `iasl`, usado apenas em `%TEMP%`.

Na SSDT `Ther_Rvp`, a zona `TZ00` implementa `_TMP` com uma ramificação de fallback que retorna `0x0BC2` quando `ECON` está falso. Esse valor é exatamente `3010` décimos de Kelvin, ou `27,85 °C`.

A tabela DSDT também mostra:

- O dispositivo `H_EC` tem `_STA` retornando zero (não está ativo/disponível para o Windows).
- O método `ECRD` retorna zero nos caminhos de leitura encontrados.
- O caminho que deveria usar o Embedded Controller (`H_EC.PLMX`) não está disponível nesta configuração.

Isso explica por que a leitura fica eternamente em aproximadamente 28 °C: o Windows está consultando uma zona térmica ACPI cujo firmware fornece um valor constante de fallback. PDH (`Thermal Zone Information`) e WMI (`MSAcpi_ThermalZoneTemperature`) são duas formas de consultar a mesma fonte; não são sensores independentes.

## 2. WMI padrão do Windows

Resultados observados:

- `MSAcpi_ThermalZoneTemperature`: uma única zona, `TZ00_0`, com 3010 constante.
- `Win32_TemperatureProbe`: zero instâncias.
- `CIM_TemperatureSensor`: zero instâncias.
- `CIM_Sensor` / `CIM_NumericSensor`: uma instância genérica sem `CurrentReading` utilizável.

Não há outro sensor de temperatura de CPU publicado por essas classes nesta máquina.

## 3. ASUS WMI e Super I/O

A interface `root\wmi:ASUSManagement` está presente (GUID `97845ed0-4e6d-11de-8a39-0800200c9a66`). `GetFanPolicy` funciona e retorna dados de configuração dos ventiladores, portanto a interface WMI ASUS está operacional.

A BIOS também implementa métodos de leitura:

- `asio_hw_fun07` → `RIOB` (leitura de porta I/O).
- `asio_hw_fun19` → `RSIO` (leitura de registrador Super I/O).
- `asio_hw_fun21` → `RHWM` (leitura de registrador do hardware monitor).
- `asio_hw_fun23` → `BRHM` (leitura em bloco do hardware monitor).

Foram feitas somente consultas de leitura. As portas consultadas (`0x2E`, `0x2F`, `0x295`, `0x296`) e os registradores de identificação/monitoramento consultados (incluindo bank 0: `0x27`, `0x4F`, `0x58`, `0x5D`, `0x40`, `0x30`) retornaram zero; a leitura em bloco não retornou dados. Não foram usados os métodos de escrita (`WIOB`, `BWHM`, etc.).

A interface ASUS EC Sensors usada por alguns modelos ASUS/Linux depende do GUID WMI `466747A0-70EC-11DE-8A39-0800200C9A66`. Esse GUID não aparece em nenhuma das tabelas DSDT/SSDT exportadas desta máquina. Portanto, não é possível reutilizar com segurança esse caminho de leitura de EC nesta BIOS.

**Resultado:** WMI ASUS funciona para configurações de ventoinha, mas não forneceu leituras válidas do sensor Super I/O/CPU nesta placa.

## 4. Intel Platform Monitoring Technology (PMT)

Foi encontrado um dispositivo Intel PMT presente:

`PCI\VEN_8086&DEV_A77D&SUBSYS_88821043&REV_01`

O `IntelPMT.sys` já estava instalado e em execução, com assinatura válida da Microsoft. A interface de dispositivo tem GUID `f689447b-b292-4551-98d0-cb4311248496` e nome interno `\Device\IntelTelemetryDevice`.

O binário e o PDB público foram inspecionados. A interface de sampler é separada e restrita a clientes kernel (`SDDL_DEVOBJ_KERNEL_ONLY`). O único IOCTL de consulta identificado (`0x99996664`) foi testado em modo de usuário e retornou `ERROR_INVALID_FUNCTION`; não há uma interface de usuário utilizável para obter temperatura de CPU por esse caminho.

O projeto público Intel-PMT também não fornece um esquema de temperatura CPU Package aplicável a este dispositivo/plataforma desktop.

**Resultado:** o driver PMT Microsoft/Intel já existente não é uma API de temperatura da CPU para o Kit.

## 5. Intel Innovation Platform Framework (IPF) / DTT

O serviço `ipfsvc` já estava em execução e os binários IPF instalados contêm operações internas chamadas `GET_TEMPERATURE` e `GET_PER_CORE_TEMPERATURE`. Isso, isoladamente, não significa que o serviço ofereça uma API pública funcional nesta máquina.

Verificações realizadas:

- `ipf_cpu.sys` e componentes `ipf_acpi` estavam parados.
- O INF `ipf_cpu` não corresponde a nenhum dispositivo PCI presente nesta máquina; o identificador de participante Raptor Lake-P `DEV_A71D` não está presente.
- O dispositivo ACPI `INT340E` está associado ao driver genérico `machine.inf`, não a um driver IPF ativo.
- As classes WMI `SystemConfig_V2_TelemetryInfo` e relacionadas não têm instâncias com dados de temperatura.
- O cliente IPF (`ipf_uf.exe client`) não conseguiu conectar ao servidor `ipfsrv`; não havia pipe público `ipfsrv` disponível.

O `ipf_uf.exe` também contém funções CTL de controle gráfico; essa API é voltada a adaptadores gráficos e não é uma API universal de temperatura do processador. O i5-14600KF não tem iGPU Intel.

Não foram iniciados os drivers IPF parados, pois isso poderia alterar a gestão térmica/energética do sistema e os IDs instalados não correspondem ao processador desktop.

**Resultado:** o IPF instalado não oferece uma fonte ativa e compatível de temperatura da CPU nesta configuração.

### Reavaliação do pacote IPF publicado pela ASUS

- A página oficial de suporte da PRIME Z790M-PLUS lista o pacote Intel Innovation Platform Framework `2.2.10204.8`, publicado em 23/03/2026.
- A página também lista BIOS `1846` (23/11/2026), enquanto esta máquina está na `1836`. As notas da 1846 citam estabilidade/desempenho, estabilidade de DRAM e segurança; não citam sensores térmicos nem correção de ACPI. Não atualizar BIOS apenas para tentar corrigir esta leitura.
- Nesta instalação, o serviço `ipfsvc` usa `ipf_uf.exe` versão `1.0.11902.2175`; os drivers `ipf_cpu` e `ipf_acpi` continuam parados e sem dispositivo compatível associado.
- As release notes oficiais da Intel para `2.2.10204.8` identificam Arrow Lake como plataforma suportada e dizem expressamente que processadores Core de 14ª geração ou anteriores não devem baixar esse IPF. Isso conflita com a listagem genérica na página ASUS e torna inseguro instalar o pacote apenas para tentar obter temperatura.
- A documentação do BIOS ASUS para a família Intel 700 lista `CPU Temperature` e `CPU Package Temperature` no monitor de hardware. Portanto, o firmware/monitor da placa tem esses conceitos, mas isso não demonstra que o Windows exponha os mesmos sensores por uma API pública.
- O driver `asus_ec_sensors` do Linux implementa leitura de CPU/CPU Package por registradores EC protegidos por mutex ACPI, mas sua tabela de placas suportadas não inclui a PRIME Z790M-PLUS. O driver também altera o seletor de banco EC; não é seguro copiar endereços ou forçar o mapa de outra placa no Windows.

**Decisão:** não instalar o IPF `2.2.10204.8` em um i5-14600KF contra a orientação de compatibilidade da Intel, não iniciar drivers IPF sem correspondência PnP e não forçar o mapa EC de outra placa. A rota continua aberta para uma futura interface ASUS/Windows oficialmente documentada para este modelo.

## 6. Acesso direto aos sensores DTS Intel

O caminho de maior fidelidade para este processador é ler os sensores digitais internos (DTS), incluindo os MSRs `IA32_THERM_STATUS` (`0x19C`) e `IA32_PACKAGE_THERM_STATUS` (`0x1B1`), e converter a distância até TjMax em temperatura.

A instrução `RDMSR` exige privilégio CPL 0. Um processo C#/Rust normal em modo de usuário não pode executá-la diretamente. Para usar esse caminho é necessário um driver de kernel ou uma interface oficial de plataforma que já exponha a leitura.

O IPF/PMT existente não fornece essa interface compatível no i5-14600KF. Não foi instalado WinRing0, PawnIO, RTCore, AsIO ou qualquer driver de monitoramento adicional.

## 7. Indicador de atualização no KitLugia

- Novo `CpuTemperatureHealthTracker` classifica a fonte em `Unavailable`, `Updating` ou `Unchanged` sem modificar o valor numérico recebido.
- Uma variação de pelo menos `0,25 °C` reinicia o temporizador; após 45 segundos sem variação, o estado passa a `Unchanged`.
- KitTaskManager e SystemInfo preservam, por exemplo, `28 °C`, acrescentam `· N/D` e usam texto cinza quando a leitura não varia. Quando volta a variar, o indicador normaliza; quando a consulta falha, fica apenas `N/D`.
- O estado é uma heurística de atualização, não um diagnóstico absoluto: uma temperatura real pode permanecer estável. O tooltip deixa essa ressalva explícita.
- `GpuHarness` cobre transições normal → congelado → atualizado → indisponível → recuperado e, pela janela WPF real, confirmou `28 °C · N/D` com brush cinza após 50 segundos de amostragem contínua. `CpuTemperatureHarness` também amostra a fonte real desta máquina durante 50 segundos para verificar a classificação ACPI.

## Resultado final e orientação para o KitLugia

1. `27,85 °C` é o fallback ACPI fixo do firmware ASUS, não CPU Package.
2. PDH e WMI não fornecem uma segunda fonte independente.
3. A interface ASUS WMI de leitura do Super I/O foi testada, mas os registradores consultados retornaram zero.
4. A interface ASUS EC Sensors conhecida não está presente nas tabelas ACPI desta BIOS.
5. Intel PMT/IPF existentes não expõem uma leitura CPU DTS utilizável em modo de usuário nesta máquina.
6. A leitura direta do DTS exige privilégio de kernel; não deve ser simulada com código de usuário nem com endereços de hardware aleatórios.

**Comportamento adotado:** o KitLugia mantém o valor bruto recebido da zona térmica (nesta máquina, aproximadamente 28 °C), mas acompanha sua variação. Após 45 segundos sem mudança de pelo menos 0,25 °C, acrescenta `N/D` e deixa o texto cinza; quando o valor muda, remove o estado cinza. Se a consulta falhar ou não existir leitura, mostra `N/D` sem número. O tooltip explica que a ausência de variação pode indicar uma fonte fixa ou uma temperatura estável. Esse indicador é heurístico, não uma prova absoluta de falha. Uma futura fonte CPU Package/DTS só deve ser habilitada após validar a leitura sob carga/repouso e compará-la com uma referência independente.

## Impacto da investigação

- Código alterado apenas para classificar a atualização da leitura e refletir o estado no KitTaskManager/SystemInfo; o valor numérico bruto é preservado.
- Harnesses determinísticos adicionados/atualizados para cobrir leitura normal, congelada, indisponível e recuperação.
- Nenhum driver instalado, iniciado, removido ou atualizado.
- Nenhuma alteração em BIOS, registro, serviços ou configuração térmica.
- Nenhuma escrita em EC, SMBus ou registradores de hardware.
- Ferramentas de análise e tabelas ACPI ficaram somente em `%TEMP%`.
- Nenhum commit, deploy ou publicação.
