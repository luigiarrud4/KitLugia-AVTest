# Auditoria do Winboot / BCD / UEFI e plano de melhoria

**Data:** 27/12/2026  
**Escopo:** `WinbootManager`, `WinbootPage`, criação/remoção de entradas BCD, boot UEFI, Linux/Ubuntu, WinPE (incluindo Sergei Strelec) e identificação de ISOs.  
**Estado deste documento:** auditoria do código existente + plano aprovado para implementação nesta tarefa. Nenhuma entrada BCD, variável NVRAM, BootOrder ou BootNext foi escrita durante a auditoria.

## 1. Objetivo e regra de segurança

Melhorar a confiabilidade do boot sem transformar uma falha de detecção em uma tentativa de boot inválida. O princípio central será **falhar fechado**: se o Kit não conseguir provar que o tipo de entrada, a partição e o caminho EFI/WIM são coerentes, não grava nada e orienta o usuário a usar o menu de firmware (F12/F11).

Uma alteração de boot pode impedir a inicialização do Windows ou da mídia escolhida. Por isso, a validação não pode depender apenas de `bcdedit` retornar código zero: o Kit deve conferir o tipo do objeto, reler o estado depois de gravar e manter um caminho de retorno conhecido.

## 2. Como o Kit funcionava antes desta alteração (baseline auditado)

### 2.1 Componentes

| Componente | Responsabilidade atual |
|---|---|
| `KitLugia.Core/WinbootManager.cs` | Detecção de WIM/EFI/Legacy, montagem e extração de ISO, criação de entradas BCD, WinPE, Linux e limpeza. |
| `KitLugia.GUI/Pages/WinbootPage.xaml.cs` | Orquestra a operação: identifica a ISO, extrai para a partição selecionada e chama o método de boot. O patch automático Linux foi removido do fluxo na implementação desta sessão. |
| `KitLugia.Core/BcdRegistry.cs` | Lê a projeção da store BCD em `HKLM\BCD00000000`, com fallback de leitura por `bcdedit`. |
| `KitLugia.Core/HopFirmware.cs` | Já implementa acesso direto às variáveis UEFI `Boot####`, `BootOrder`, `BootNext` e `BootCurrent`, com `SeSystemEnvironmentPrivilege`. É uma implementação real de entradas de firmware, independente do BCD. |
| `KitLugia.Core/HopOfflineShrinkManager.cs` | Usa `HopFirmware` como referência de fluxo: captura estado original, cria entrada EFI temporária, define BootNext, verifica a gravação e faz limpeza/restauração em falhas. |

### 2.2 Detecção atual (`DetectBootFile`)

1. Procura `sources\boot.wim` e WIMs conhecidos do Sergei Strelec (`SSTR\strelec10x64Eng.wim`, `strelec10x64.wim`, `strelec8x64.wim`). `sources\install.wim` foi removido da lista: é uma imagem de sistema para instalação, não um WinPE de boot.
2. Procura `boot.sdi` em caminhos conhecidos (`boot\boot.sdi`, `SSTR\boot.sdi`, `SSTR\Boot\boot.sdi`, `sources\boot.sdi`, `boot.sdi`). Não escolhe mais um `.sdi` arbitrário de uma busca recursiva.
3. Procura carregadores EFI como Ubuntu shim, Fedora shim, Debian shim, openSUSE shim, `EFI\BOOT\grubx64.efi` e `EFI\BOOT\BOOTX64.EFI`.
4. Procura assinaturas Linux (`casper\vmlinuz`, `live\vmlinuz`, `vmlinuz`) e arquivos Legacy `isolinux.bin`.
5. Se não encontrar assinatura Linux, a presença de um carregador EFI genérico retorna “Generic EFI Bootloader”; não rotula a mídia como Linux sem evidência.

**Limitações observadas:** a detecção de um arquivo EFI não prova que ele pertence à distribuição identificada, que a arquitetura corresponde ao firmware, que o firmware consegue ler o filesystem ou que o Secure Boot aceitará a cadeia de assinatura. `BOOTX64.EFI` é um nome genérico e pode ser Windows Boot Manager, GRUB, Clover ou outro carregador. A detecção continua heurística; a preparação UEFI agora valida PE/COFF e filesystem antes de criar uma entrada.

### 2.3 Fluxo WIM / WinPE atual

`WinbootPage` chama `CreateRamdiskEntry` quando `BootFileInfo.IsWim` é verdadeiro. O método:

1. Pode limpar entradas WinPE/ramdisk anteriores.
2. Normaliza a letra de unidade e sanitiza a descrição.
3. Tenta configurar o objeto global `{ramdiskoptions}` com `ramdisksdidevice` e `ramdisksdipath`.
4. Cria um objeto BCD `/application osloader` (ou tenta reutilizar um GUID fixo quando solicitado).
5. Define `device` e `osdevice` como `ramdisk=[letra:]\arquivo.wim,{ramdiskoptions}`.
6. Define `path \windows\system32\boot\winload.efi`, `systemroot \windows`, `detecthal yes`, `winpe yes` e `recoveryenabled No`.
7. Para GUID dinâmico, adiciona ao `displayorder` e tenta definir timeout 10.

**Pontos frágeis observados:** o método não exige `sdiPath` não vazio; ignora o resultado de vários `/set`; pode retornar um GUID mesmo que uma das propriedades essenciais tenha falhado; a configuração global `{ramdiskoptions}` é compartilhada e não isolada por entrada; a busca recursiva de `.sdi` pode escolher um arquivo de outra ferramenta/arquitetura. O tipo de `winload.efi` também deve ser compatível com o firmware e com o WIM, não assumido sem validação.

### 2.4 Fluxo Linux/EFI atual — defeito principal

`WinbootPage` chama `PatchLinuxConfig` e, em UEFI, `CreateDirectNvramBoot`. O método atual:

1. Procura `EFI\BOOT\BOOTX64.EFI`, `EFI\BOOT\grubx64.efi`, Ubuntu shim ou Ubuntu GRUB.
2. Apaga entradas BCD antigas cujas descrições correspondam a um filtro textual.
3. Executa `bcdedit /copy {bootmgr}`.
4. Aplica `device partition=X:` e `path \EFI\...\loader.efi` no GUID retornado.
5. Adiciona o GUID ao `displayorder` do Windows Boot Manager.
6. Tenta `bcdedit /set {fwbootmgr} bootsequence {guid}`.

**Problema arquitetural:** `/copy {bootmgr}` copia um objeto Windows Boot Manager; não cria uma entrada de firmware `Boot####` nem um `osloader` genérico capaz de carregar qualquer executável EFI. O objeto copiado continua sendo do tipo incorreto para representar GRUB/shim. A operação de `bootsequence` no objeto `{fwbootmgr}` não converte esse GUID BCD em uma entrada EFI real. Mesmo que algum comando retorne sucesso, isso não prova que o firmware terá uma opção `Boot####` válida apontando para a partição e o arquivo. O documento antigo `docs/MULTIISO_BOOT_ARCH.md` descreve esse fluxo como se fosse uma entrada NVRAM real; essa explicação está incorreta e deverá ser corrigida junto da implementação.

Além disso, a rotina atual apaga bridges anteriores antes de comprovar que a nova entrada pode ser criada. Ela ignora os códigos de saída de `/set` e `/displayorder` e pode retornar sucesso aparente com configuração parcial.

### 2.5 Execução de processos e interpolação

`RunProcessCaptured` usa `ProcessStartInfo(filename, args)` com `UseShellExecute=false`, redireciona stdout/stderr e aguarda o processo. A maior parte dos comandos é executada diretamente, sem `cmd.exe`; portanto, não há uma camada de shell para corrigir aspas ou interpretar variáveis.

O código contém strings interpoladas com identificadores BCD entre chaves. Em C# `$"..."`, chaves literais precisam ser duplicadas (`{{bootmgr}}`, `{{ramdiskoptions}}`); uma chave simples pode ser interpretada pelo compilador como início de expressão e causar erro de compilação ou produzir uma string diferente se a construção for alterada. Não se deve “corrigir” isso trocando aspas/chaves por tentativa. Para scripts PowerShell, `{}` também têm significado próprio e precisam ser preservadas conforme o tipo da string (interpolada ou literal). A implementação nova reduzirá a montagem manual de comandos e testará as strings exatas geradas.

**Risco adicional:** passar `args` como string depende das regras de parsing da linha de comando do Windows. Caminhos e descrições com aspas, espaços ou caracteres especiais podem quebrar argumentos. A mudança deve usar `ProcessStartInfo.ArgumentList` onde o framework permite, em vez de concatenar strings, especialmente nas operações novas.

## 3. O que já existe no repositório e deve ser reaproveitado

`HopFirmware.cs` já implementa os elementos que faltam ao fluxo Linux:

- cria uma entrada de firmware `Boot####` com `EFI_LOAD_OPTION`;
- descreve a partição GPT pelo número, LBA inicial, tamanho e GUID da partição;
- aponta para um caminho EFI relativo à raiz da partição;
- lê e escreve `BootOrder` e `BootNext` usando as APIs Win32 de variáveis de firmware;
- habilita `SeSystemEnvironmentPrivilege` em cada operação;
- valida se `BootNext` foi realmente gravado;
- remove uma entrada de firmware e suas referências na ordem de boot.

`HopOfflineShrinkManager` demonstra o padrão de uso: validar precondições, capturar o estado anterior, criar a entrada, definir BootNext, reler BootNext e remover/restaurar o que foi criado se alguma etapa falhar. O novo fluxo de boot Linux deverá reaproveitar esse mecanismo, sem duplicar a implementação de EFI/NVRAM.

## 4. Mudanças propostas

### 4.1 Separar BCD de firmware

- **Windows/WinPE WIM:** continua usando BCD com objeto `osloader` + RAMDisk.
- **Linux/GRUB/shim em UEFI:** usa `HopFirmware` para criar `Boot####` real e definir `BootNext`; não clona `{bootmgr}` nem tenta inserir um loader EFI não-Windows no menu BCD.
- **BIOS Legacy:** mantém o caminho `bootsector` apenas quando a mídia contém um loader Legacy comprovado; não tenta usar APIs UEFI.
- **ISO arbitrária:** não será anunciada como inicializável só porque tem `BOOTX64.EFI`. ISO mapping universal não faz parte do BCD. Para Linux multi-ISO, a evolução correta é integrar um carregador dedicado como GRUB2/rEFInd/Ventoy, com matriz de compatibilidade própria.

### 4.2 Identificação conservadora e validada

- Normalizar e validar a letra da unidade (`X`/`X:`), confirmar volume pronto e não aceitar caminho arbitrário fora da raiz esperada.
- Dar prioridade a evidências específicas da distribuição; um `BOOTX64.EFI` genérico recebe classificação “Generic EFI Bootloader”, não o rótulo Linux.
- Distinguir detecção de loader, método de boot e compatibilidade comprovada. A UI/log deve dizer “loader detectado”, não “boot garantido”.
- Validar existência e arquitetura do arquivo EFI (PE/COFF machine type) antes de preparar a entrada.
- Não aplicar patch automático de GRUB/Syslinux. O patch legado foi retirado do fluxo ativo; eventual suporte futuro exigirá identificação da distro, backup/hash e rollback do arquivo original.
- Para WIM: exigir WIM, SDI e loader coerentes; não selecionar um `.sdi` aleatório de uma busca recursiva sem critério.

### 4.3 Transação e recuperação

- Não apagar entrada antiga antes de a nova estar criada e validada.
- Guardar número `Boot####`, `BootNext` anterior e `BootOrder` original quando aplicável.
- Se qualquer etapa falhar, limpar somente a entrada criada nesta tentativa e restaurar somente os valores que esta operação alterou.
- Definir BootNext por último e reler para confirmar; se não confirmar, não solicitar reboot e apresentar F12/F11 como alternativa.
- Não mover nem alterar a posição relativa das entradas existentes; quando `BootOrder` já existe, acrescentar a nova entrada ao final.
- Limpeza deve remover entradas identificadas por marcador/descrição exata do Kit, nunca entradas genéricas contendo apenas “Linux”.

### 4.4 WIM/BCD mais rigoroso

- Validar letra, caminhos absolutos relativos à raiz, existência de WIM/SDI e ausência de caracteres de controle.
- Verificar o código de saída de cada comando essencial.
- Após criação, executar enumeração do GUID e conferir tipo, device, osdevice, path, systemroot e winpe.
- Em falha parcial, apagar apenas o GUID recém-criado e retornar erro; não apresentar “concluído”.
- Preservar timeout/displayorder originais quando não for indispensável alterá-los; se forem alterados, registrar e restaurar em caso de falha.

### 4.5 Testabilidade

- Adicionar testes puros para normalização de drive/path, classificação de mídia, validação de GUID/BootNext, construção de argumentos e geração de EFI_LOAD_OPTION.
- Testar casos com espaços, aspas, vírgulas, chaves, caracteres Unicode, GUID inválido, caminho inexistente, arquivo EFI de arquitetura incompatível e falha em cada etapa da transação.
- Os testes automatizados não gravarão BCD, BootOrder, BootNext nem reiniciarão a máquina real.

### 4.6 Proteção contra quebra de entradas RAMDisk existentes

- `{ramdiskoptions}` é um objeto global compartilhado pela store BCD. Antes de alterar `ramdisksdidevice`/`ramdisksdipath`, o Kit verifica se já existem loaders RAMDisk apontando para opções diferentes; nesse cenário, recusa a alteração em vez de quebrar uma entrada anterior.
- Um GUID fixo existente só é reutilizado se WIM, loader WinPE e opções SDI já corresponderem exatamente ao pedido. Se estiver diferente, é preservado e a operação falha sem sobrescrevê-lo.
- A limpeza de entradas antigas ocorre somente depois que a nova entrada foi criada e relida; a limpeza por descrição exige que o bloco realmente use RAMDisk.
- Os argumentos novos do BCDEdit são enviados por `ProcessStartInfo.ArgumentList`, evitando que espaços em caminhos sejam divididos por concatenação manual de linha de comando.
- Se não for possível enumerar a store BCD para verificar loaders RAMDisk existentes, a alteração do objeto global é cancelada. Caminhos que contêm delimitadores BCD (vírgula/chaves) são recusados; espaços são preservados como um único argumento.

## 5. O que não será feito

- Não modificar a store BCD real durante build/testes.
- Não escrever variáveis NVRAM, `BootOrder` ou `BootNext` durante validação automatizada.
- Não mudar o Windows Boot Manager padrão nem a ordem permanente de boot.
- Não prometer boot direto de qualquer ISO; o método depende do formato da mídia, loader, firmware, filesystem e Secure Boot.
- Não alterar os fluxos de WinPE de shrink/reinstalação fora do escopo necessário para validar `CreateRamdiskEntry`.
- Não reformatar arquivos inteiros nem aplicar `dotnet format` global.

## 6. Estratégia de implementação e validação

1. Implementar o fluxo Linux UEFI com `HopFirmware`, obtendo os dados reais da partição GPT pelo Storage API/consulta estruturada e verificando o arquivo EFI antes da gravação.
2. Implementar rollback transacional e mensagens explícitas de fallback F12/F11.
3. Fortalecer `CreateRamdiskEntry` para validar SDI/WIM, conferir cada código de saída e confirmar a entrada criada por enumeração.
4. Tornar a detecção de mídia conservadora e revisar os casos de Ubuntu, Strelec, Windows PE, Clover, GRUB genérico e ISO Linux sem suporte.
5. Corrigir `docs/MULTIISO_BOOT_ARCH.md` para remover a descrição errada de `/copy {bootmgr}` como BootNext/NVRAM.
6. Executar build do Core, GUI e testes direcionados; revisar diff e `git diff --check`.
7. Deixar teste real de firmware para uma VM UEFI descartável (OVMF) com disco GPT/ESP de teste. Só depois de passar nessa VM, considerar teste manual em hardware.

## 7. Critérios de conclusão

- O Kit nunca relata sucesso quando a entrada de firmware/BCD não foi relida e confirmada.
- Ubuntu/GRUB em UEFI usa uma entrada `Boot####` verdadeira, não um clone de `{bootmgr}`.
- WinPE/Sergei Strelec usa BCD RAMDisk apenas quando WIM + SDI + loader são válidos.
- Qualquer erro intermediário limpa a entrada parcial criada pela própria tentativa e preserva as entradas anteriores.
- Build/testes não escrevem no BCD ou NVRAM real.
- A documentação distingue suporte implementado, detecção heurística e compatibilidade ainda não comprovada.

## 8. Estado inicial e cautelas de histórico

O repositório já tinha alterações locais em diversos arquivos antes desta tarefa, incluindo `AGENTS.md`, `WinbootManager.cs` não modificado no `git status` inicial e outros módulos/UI. Essas alterações devem ser preservadas; não usar reset/clean/checkout. A página `WinbootPage.xaml.cs` já estava modificada no workspace e não deve receber mudanças não relacionadas.

O histórico de desenvolvimento registra falhas causadas por alterações de sintaxe em strings de comandos (em especial chaves literais BCD dentro de strings interpoladas). Por isso, cada alteração de comando será pequena, revisada no diff e coberta por teste da string/argumentos gerados. Nenhuma substituição de `{`/`}` ou aspas será feita por tentativa. O fato de o C# compilar não será considerado prova de que o comando externo recebeu os argumentos corretos: haverá validação explícita do comando e de seu resultado.

## 9. Implementação realizada nesta sessão

- `CreateDirectFirmwareBoot()` substitui o fluxo ativo de clone de `{bootmgr}` por `HopFirmware`/`Boot####` real. O método antigo `CreateDirectNvramBootLegacy()` foi tornado privado e não possui callers.
- A entrada UEFI só é criada para partição GPT FAT32 com geometria válida e arquivo PE/COFF da arquitetura do Windows, subsystem EFI Application. A entrada é relida (GUID da partição + caminho), `BootNext` é definido por último e relido. BootNext já pendente causa recusa, sem sobrescrita.
- `HopFirmware.BootNext()` agora diferencia variável ausente de falha de leitura; erro de acesso não é tratado como `null`. A rotina de rollback só restaura BootNext se a operação realmente tentou alterá-lo, preservando qualquer BootNext preexistente.
- O Kit verifica novamente se outro processo definiu BootNext antes da gravação e após a limpeza. No rollback, só restaura/limpa BootNext se ele ainda apontar para o `Boot####` criado por esta tentativa.
- `HopFirmware.CreateBootEntry()` agora restaura `BootOrder` original e remove o `Boot####` recém-criado se a gravação/verificação de BootOrder falhar.
- `HopFirmware.DeleteBootEntry()` agora remove primeiro a referência de `BootOrder`, confere o resultado e só então apaga a variável `Boot####`; se a remoção falhar, restaura a ordem anterior para não deixar referência quebrada.
- A limpeza de entradas UEFI antigas do Winboot não apaga uma entrada que ainda esteja definida em `BootNext`; a API de remoção permite recusar essa exclusão sem limpar a seleção de outro fluxo.
- `WinbootPage` não altera automaticamente `grub.cfg`/`syslinux.cfg`; preserva os arquivos originais. O antigo patch foi tornado privado e saiu do fluxo ativo. Um EFI genérico é rotulado como tal, sem inferir Linux.
- Antes de criar a partição, `WinbootPage` identifica a ISO; mídia não-WIM ativa Multi-ISO/FAT32 automaticamente para que o firmware possa ler o loader. ISO não reconhecida não cria partição por padrão. A análise do 7-Zip diferencia `boot.wim`, Strelec, EFI genérico e `install.wim` isolado.
- `CreateRamdiskEntry()` valida drive, paths, WIM/SDI presentes, assinatura `MSWIM`, GUID fixo e traversal; envia argumentos com `ArgumentList`, verifica cada escrita essencial e relê a entrada. Usa `winload.efi` em UEFI e `winload.exe` em BIOS/Legacy. `install.wim` deixou de ser classificado como WIM inicializável.
- A limpeza de entradas antigas passou a acontecer após a nova entrada estar validada. Entradas fixas existentes são reutilizadas apenas quando já estão corretas; caso contrário são preservadas sem sobrescrita.
- `docs/MULTIISO_BOOT_ARCH.md` foi corrigido para retirar a explicação tecnicamente errada do clone `{bootmgr}`.
- Bridges BCD antigos criados por versões anteriores não são removidos automaticamente: a descrição `Linux (...)` não tem marcador exclusivo e poderia coincidir com entradas do usuário. O fluxo novo não cria mais essas bridges.
- Probe `tests/RustParity` `boot-firmware-safety`: **PASS** na codificação EFI_LOAD_OPTION, reordenação pura de BootOrder, preservação de espaços/delimitadores nos paths, assinatura WIM e rejeição de drive inválido/WIM-SDI ausentes/path traversal antes de qualquer chamada BCDEdit.
- Probe `boot-media-linux-iso` na ISO antiX incluída no repositório: **PASS** na identificação Linux, detecção de `\\EFI\\BOOT\\grubx64.efi`, existência do arquivo e validação PE/COFF (arquitetura + EFI Application). A ISO foi montada e desmontada; nenhum arquivo foi alterado.
- `dotnet build KitLugia.sln --no-restore`: **0 erros**, 1 aviso preexistente em `TaskManager/DiskIoGuard.cs` (variável `suspended` não usada). `dotnet build tests/RustParity/RustParity.csproj --no-restore`: **0 avisos / 0 erros**.
- **Não** foi gravado BCD, Boot####, BootOrder ou BootNext na máquina real; não houve reboot. Não há imagem Sergei Strelec disponível no workspace para teste de detecção WIM/SDI e o round-trip de firmware ainda requer VM UEFI/OVMF descartável.

