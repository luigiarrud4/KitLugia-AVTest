# Auditoria de paridade com Rufus — KitLugia

**Início:** 01/12/2026  
**Escopo:** `RufusPage` + `BootableMediaManager` e comparação com o código-fonte oficial do Rufus.  
**Estado:** auditoria inicial; não declarar paridade nem conclusão do módulo.

## Fonte oficial do Rufus

- Repositório: https://github.com/pbatard/rufus
- Licença upstream: GNU GPL-3.0-or-later (`LICENSE.txt`).
- Cópia de referência local: `.build-vram/rufus-upstream-reference/`.
- Commit inspecionado: `8337c3e7e534b5d5b5045dd8ecb9a7ea60e9232c` (2026-11-24).
- Fonte upstream também adicionada como submódulo em `ThirdParty/Rufus`, no mesmo commit; instruções em `ThirdParty/README.md`.
- O submódulo permanece separado e não é compilado nem vinculado ao executável KitLugia. Nenhum código Rufus foi copiado para os módulos MIT nesta etapa.

### Decisão de licença

O KitLugia declara MIT em `LICENSE`. O Rufus é GPL-3.0-or-later. Podemos estudar e comparar a implementação livremente. Antes de copiar/adaptar código ou distribuir binários combinados, é necessário decidir conscientemente a compatibilidade/licença do produto e cumprir as obrigações da GPL, incluindo disponibilização do código-fonte correspondente e avisos aplicáveis. Até essa decisão, manter a árvore Rufus isolada e não copiar trechos/arquivos para o projeto.

## Estado atual do KitLugia

Arquivos principais:

- `KitLugia.GUI/Pages/RufusPage.xaml` e `.xaml.cs`
- `KitLugia.Core/BootableMediaManager.cs`
- `KitLugia.Core/NativeDiskIo.cs`
- `KitLugia.Core/PartitionManager.cs`

A interface oferece `Disco ou ISO`, `Imagem DD (Raw)`, `FreeDOS` e `Dual Boot (E2B)`, além de opções MBR/GPT, BIOS/UEFI, FAT32/NTFS/exFAT, cluster, bad blocks, persistência e multi-ISO. Parte dessas opções não está implementada no motor.

## Achados confirmados

### Crítico — gravação DD sem validação de destino suficiente

Antes da correção desta auditoria, `WriteImageDD` identificava apenas o número do disco pela letra e abria `\\.\PhysicalDriveN` para escrita. Não validava explicitamente que o destino era USB, que não era disco de sistema/boot, nem que a imagem cabia no disco. Também não impedia que a imagem de origem estivesse no próprio disco que seria sobrescrito.

**Correções aplicadas nesta retomada:** validação fail-closed da identidade física, bloqueio da unidade do Windows, exigência de barramento USB, rejeição de disco de sistema/boot ou sem tamanho confiável, comparação da imagem com a capacidade física e bloqueio se a imagem estiver no próprio disco de destino. A enumeração da GUI agora lista discos USB físicos mesmo sem letra/partição. Antes da gravação, o motor enumera volumes GUID, consulta seus extents, rejeita volumes distribuídos por vários discos, obtém bloqueio exclusivo e desmonta todos os volumes pertencentes ao destino. Os handles ficam retidos durante a gravação e são desbloqueados no `finally`. A gravação é cancelável, confere o total de bytes, força flush e relê o conteúdo gravado comparando-o byte a byte com a imagem.

**Validação em VHD concluída para o caminho principal:** o probe `boot-media-dd-physical-vhd` cria um VHDX descartável, confirma `BusType File Backed Virtual`, garante que a imagem de origem está em outro disco, bloqueia/desmonta o volume, abre o disco com `NativeDiskIo.OpenDisk`, valida número/barramento/capacidade, grava a ISO WinPE, faz flush, read-back byte a byte e executa `IOCTL_DISK_UPDATE_PROPERTIES`. O VHDX é desmontado e removido no `finally`. Resultado observado: 501.299.200 bytes escritos e verificados; IOCTL confirmado. **Ainda pendente:** volumes ocupados por processos externos, volumes sem letra/RAW, remoção/desconexão durante operação e hardware USB real. Não declarar o DD equivalente ao Rufus até cobrir esses cenários.

### Alto — NTFS/exFAT em UEFI

Em máquinas UEFI sem driver NTFS nativo, uma mídia NTFS sem partição auxiliar pode ser reconhecida como criada, mas não inicializar. O fluxo NTFS agora instala a partição auxiliar descrita abaixo e confirma que ela continua sem letra depois de atualizar o layout do disco.

**Implementação integrada no KitLugia:** `KitLugia.Core` incorpora como recurso embutido a imagem oficial `ThirdParty/Rufus/res/uefi/uefi-ntfs.img` (1 MiB, FAT12, label `RUFUS_BOOT`). O fluxo NTFS de `WriteIsoRaw` agora cria duas partições alinhadas: principal NTFS com letra, e auxiliar de 1 MiB sem letra no final do disco. Em MBR, a principal fica ativa para boot BIOS e a auxiliar recebe tipo `0xEF`; em GPT, ambas usam Microsoft Basic Data (`EBD0A0A2-B9E5-4433-87C0-68B6B72699C7`) e a auxiliar recebe `GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER` (`0x8000000000000000`), nunca uma segunda ESP. `BuildUefiNtfsDiskPartScript` gera o script; `QueryUefiNtfsPartitionLayout` confirma estilo, tamanho, offsets, tipos, partição ativa MBR e ausência de letra; no GPT, `NativeDiskIo.GetDriveLayout` confirma também o atributo nativo. `WriteUefiNtfsImageToDiskAsync` grava a imagem no offset da partição e relê/compara todos os bytes antes de `IOCTL_DISK_UPDATE_PROPERTIES`. O helper de gravação continua exigindo barramento USB na produção; o barramento File Backed só é aceito no probe interno de VHD.

**Secure Boot / limites:** o `res/uefi/readme.txt` do upstream diz que os drivers NTFS ntfs-3g e os bootloaders x86/x64/ARM64 da imagem são assinados para Secure Boot; drivers exFAT EfiFs e drivers ARM/RISC alternativos não são assinados. O firmware pode exigir habilitar certificados de terceiros. O KitLugia só permite NTFS nesse fluxo; exFAT continua recusado. Nenhum teste de firmware/Secure Boot foi executado ainda.

### Alto — ISO Windows com `install.wim` maior que 4 GiB

**Correção inicial aplicada:** o fluxo FAT32 agora verifica os arquivos da ISO antes de formatar. Se `sources/install.wim` exceder 4 GiB, ele é excluído da cópia direta e dividido pelo DISM em arquivos `install*.swm`; outros arquivos individuais acima do limite são rejeitados antes de apagar o pendrive. O GPT + FAT32 cria uma partição EFI em vez de uma partição básica genérica.

**Ainda pendente:** validar com ISOs Windows reais que tenham `install.wim` acima de 4 GiB e confirmar o boot em UEFI e BIOS. GPT+NTFS está habilitado através de UEFI:NTFS; GPT+exFAT e outros sistemas de arquivos ainda são recusados.

### Alto — FreeDOS apenas formata

O ramo antigo `freedos` chamava somente `FormatDrive`, sem instalar kernel, bootloader ou arquivos do FreeDOS. **Correção de interface:** a opção FreeDOS agora aparece desabilitada como "em desenvolvimento", para não apagar um USB e apresentar uma formatação vazia como mídia DOS inicializável. A implementação real continua pendente.

### Alto — opções de Multi-boot/WinPE/Dual Boot não entregam mídia

`CreateDualBootDrive`, `CreateMultiBootDrive` e `CreateWinPEDrive` retornam explicitamente falha segura e informam que não fizeram alterações. A GUI, porém, continua exibindo as opções. A interface deve sinalizar claramente que estão indisponíveis ou só habilitá-las quando houver implementação testada.

**Correção de interface:** FreeDOS e Dual Boot foram desabilitados; Multi-boot também está desabilitado e marcado como em desenvolvimento. Os métodos do Core continuam retornando falha segura.

### Médio — formatação e enumeração de dispositivos

- `GetUsbDrives` só retorna discos USB com uma letra de unidade associada e `DriveInfo.IsReady`. Pendrives sem partição, RAW ou sem volume montado podem não aparecer, impedindo justamente a formatação inicial.
- A enumeração seleciona uma letra por disco; não representa explicitamente dispositivos com múltiplas partições/volumes.
- O motor usa `diskpart` para `clean`, converter MBR/GPT, criar e formatar partição. A UI oferece tamanho de cluster, mas `BootableMediaOptions` não contém essa opção e o comando de formatação não a aplica.
- O Rufus usa caminho próprio para FAT32 e operações de baixo nível para controlar geometria, partições, setores e drivers auxiliares; não é apenas uma chamada a `diskpart`.

### Médio — detecção/validação de boot superficial

`DetectBootFiles` reconhece BOOTX64/BOOTIA32/BOOTAA64/BOOTARM e bootmgr/BCD. Não é um relatório completo de compatibilidade de firmware, arquitetura EFI, Secure Boot, bootloaders e estrutura da ISO. A detecção de tipo da ISO também usa heurísticas de diretórios/arquivos.

### Médio — controles visíveis sem implementação correspondente

**Correção aplicada:** tamanho de cluster agora é enviado ao DiskPart e validado; o alvo `Apenas UEFI` é aplicado à validação dos arquivos de boot; selecionar GPT ajusta o alvo para UEFI e GPT+BIOS é rejeitado. Os controles ainda sem motor (bad blocks, persistência, multi-boot, correções BIOS antigas, validação UEFI e rótulo estendido) foram desabilitados e identificados como em desenvolvimento. Os quatro bypasses de hardware foram consolidados em uma opção única, que corresponde ao comportamento real do gerador de autounattend.

**Ainda pendente:** implementar testes de blocos e detecção de capacidade falsa; persistência Linux; opções avançadas de BIOS/UEFI; rótulo estendido conforme filesystem.

## Comparação técnica com Rufus

O código oficial consultado mostra, entre outros mecanismos:

- `drive.c`: leitura de capacidade física via `IOCTL_DISK_GET_DRIVE_GEOMETRY_EX`, consulta de layout e dispositivos.
- `format.c`: abertura do disco físico com controle de lock, remoção de letras, limpeza/recriação de partições, UEFI:NTFS e caminhos especiais conforme tipo de mídia.
- `iso.c`: leitores/escritores de imagem com controle de tamanho, progresso, erros e repetição de escrita.
- `badblocks.c`: teste de blocos com detecção de dispositivos falsificando capacidade.
- `dos.c` e recursos relacionados: preparação real de mídia DOS, não apenas formatação.

Esses arquivos são referências para mapear comportamento e invariantes. Não copiar código diretamente enquanto a decisão de licença estiver pendente.

## Correção aplicada nesta sessão

- `BootableMediaManager.ValidateRawImageTarget` adicionado e chamado antes da abertura de `PhysicalDrive`.
- `GetUsbPhysicalDisks` lista dispositivos físicos USB sem depender de letra de volume; `RufusPage` usa número do disco e mostra modelo/capacidade/estado protegido. O modo DD aceita dispositivo RAW/sem letra.
- O fluxo de cópia agora detecta se a ISO está no próprio disco USB (inclusive volumes montados em pastas), calcula o tamanho total antes de formatar, divide `install.wim` grande via DISM para FAT32 e cria ESP no esquema GPT/FAT32.
- Adicionado link direto para `https://github.com/pbatard/rufus` na página.
- Testes de regressão em `tests/RustParity/Program.cs`: tentativa DD apontada à unidade do Windows deve ser recusada; enumeração deve retornar apenas barramento USB.
- Teste de volume em VHD descartável de 128 MiB (barramento File Backed Virtual): `LockAndDismountDiskVolumes` retornou OK; depois do unlock foi possível gravar/ler um arquivo no volume NTFS; VHD desanexado e removido. Nenhum disco físico foi alterado.
- O caminho comum de transferência DD foi extraído para `WriteAndVerifyImageStreamsAsync`. A produção continua exigindo USB, disco não-sistema/não-boot, capacidade e identidade física confirmadas; o helper de streams não relaxa essas validações.
- Teste sem VM com a ISO real `KitLugia_WinPE.iso` (501.299.200 bytes): `boot-media-dd-stream` gravou a imagem em um arquivo temporário e releu/comparou todos os bytes; resultado `OK`, 501.299.200 bytes verificados. O arquivo de teste foi removido ao final.
- Teste adicional de DD pelo caminho de disco: `boot-media-dd-physical-vhd KitLugia_WinPE.iso` criou VHDX temporário de 636.485.632 bytes (disco 3, `File Backed Virtual`), confirmou isolamento da origem, lock/dismount, abertura e identidade por `NativeDiskIo`, escrita/read-back byte a byte de 501.299.200 bytes e `IOCTL_DISK_UPDATE_PROPERTIES` com sucesso. O VHDX de teste foi desmontado e apagado; nenhum disco físico foi gravado. O primeiro ensaio do harness falhou apenas porque o teste comparava o texto `File Backed Virtual` com o nome canônico retornado por `NativeDiskIo` (`File Backed`); a comparação do probe foi corrigida para respeitar a enumeração nativa, sem alteração no código de produção.
- Teste WinBoot sem VM: `WinbootManager.IdentifyIsoType` reconheceu a imagem como `Windows ISO`; `MountIso` + `DetectBootFile` localizaram `\sources\boot.wim` e `\boot\boot.sdi`; resultado `OK`.
- Correção WinBoot: `MountIso` e `DismountIso` agora normalizam caminhos com `Path.GetFullPath`; o probe com caminho relativo `KitLugia_WinPE.iso` passou, assim como o teste anterior com caminho absoluto.
- Teste WinPE sem VM: a ISO montada foi consultada pelo DISM; `sources\boot.wim` retornou índice 1, `Microsoft Windows PE (amd64)`, com conclusão bem-sucedida. A estrutura também contém `bootmgr`, `boot\BCD` e `efi\boot\bootx64.efi`.
- `WinpeBuilder.BuildIsoNoAdk` agora recusa gerar uma ISO quando faltam ambos os boot images El Torito (`etfsboot.com` e `efisys.bin`) e trata explicitamente cenários BIOS-only, UEFI-only e dual-boot. O probe `winpe-builder-preflight` usou uma árvore mínima descartável e confirmou que a ausência de ambos impede a geração e não cria arquivo de saída. A ISO `KitLugia_WinPE.iso` atual não contém esses dois boot images nos caminhos pesquisados; portanto, não foi executada uma geração completa.
- `BuildKitLugiaWinpeNoAdkAsync` não foi executado: ele usa e limpa `%LOCALAPPDATA%\\KitLugia\\WinPE\\media` e pode customizar o WIM em cache. Não é seguro usá-lo como teste isolado sem antes tornar todo o cache/output configurável e temporário.
- Teste UEFI:NTFS em VHDX descartável de 128 MiB: MBR e GPT passaram. Em ambos, o layout foi confirmado com partição principal de 125 MiB iniciando em 1 MiB e auxiliar FAT de 1 MiB iniciando em 126 MiB, sem letra inclusive após `IOCTL_DISK_UPDATE_PROPERTIES`. MBR auxiliar foi identificado como tipo 239/0xEF e partição principal ativa; GPT auxiliar como Microsoft Basic Data e o atributo NO_DRIVE_LETTER foi confirmado pelo `NativeDiskIo`. A imagem embutida foi comparada por SHA-256 com o arquivo do submódulo (`72683FA1250EEEA772D3399277B434D4E55BA8DD0DC926E52D817E701FC2EB9E`), gravada no offset e relida byte a byte (1.048.576 bytes); assinatura FAT12 `55 AA` e label `RUFUS_BOOT` foram confirmadas. Os dois VHDX foram desmontados e removidos.
- Busca de imagens no workspace: `KitLugia_WinPE.iso` é a única ISO Windows encontrada no caminho pesquisado; há também `KitLugia.Core/Resources/BootGoodies/antix/antiX-26_x64-core.iso`, que é Linux e não serve para validar `install.wim`. Nenhuma ISO de instalação Windows com `install.wim` grande foi encontrada, então o teste real de split permanece pendente.
- Validação executada nesta retomada: build Core — 0 avisos/0 erros; build RustParity em diretório temporário isolado — 0 avisos/0 erros; probes `boot-media-uefi-ntfs-vhd`, `boot-media-dd-stream`, `boot-media-safety`, `boot-media-winboot-iso` e `winpe-builder-preflight` passaram. `boot-media-enumeration` anteriormente passou com 0 USB elegíveis no ambiente e filtro de barramento OK. `git diff --check` OK. A build GUI atual está bloqueada por uma alteração paralela em `KitLugia.GUI/Pages/WinbootPage.xaml.cs` (CS1501 na chamada `ShowError` na linha 1035); não alterar esse arquivo como parte da tarefa UEFI:NTFS.
- Limite importante: o harness VHD exercita `\\.\PhysicalDriveN`, `NativeDiskIo`, lock/dismount, escrita, flush, read-back e IOCTL em disco virtual, mas não comprova compatibilidade com dispositivos USB físicos, remoção a quente ou boot real em firmware/VM. O método público de produção continua exigindo barramento USB; o harness não relaxa esse guard.
- Limite UEFI:NTFS: os testes provam criação de tabela/partições, atributos, escrita e conteúdo da imagem em VHDX; não provam que um firmware real enumere a partição auxiliar nem que Secure Boot aceite os certificados do equipamento. Teste UEFI/OVMF e hardware físico ainda pendente.

## Próximas etapas

1. Expandir os testes DD em VHD para volumes ocupados, sem letra/RAW, cancelamento e falhas de I/O; testar mídia USB real somente com confirmação manual e sem automação destrutiva.
2. Testar WIM split e criação FAT32/GPT com uma ISO Windows real; testar inicialização UEFI/BIOS em ambiente descartável.
3. Testar boot MBR+NTFS e GPT+NTFS em QEMU/OVMF e em pelo menos um equipamento físico, com Secure Boot ligado/desligado; conferir o fluxo em firmware sem NTFS nativo.
4. Implementar FreeDOS com distribuição oficial e verificação de integridade, ou manter a opção desabilitada.
5. Comparar bad-block/fake-drive checks, persistência, downloads e validação UEFI com os recursos reais do Rufus.
6. Manter matriz de testes por firmware/arquitetura/ISO e não afirmar paridade baseada apenas em build ou presença de arquivos.

## Regras de segurança para os testes

- Nenhum teste automatizado deve executar `clean`, formatar ou gravar em disco físico real.
- Testes de escrita devem usar streams/arquivos temporários ou VHD/disco virtual descartável, com identificação explícita do alvo e capacidade limitada.
- Operações sem identificação inequívoca do disco, tamanho físico, barramento ou estado de boot devem falhar fechadas.
- Antes de qualquer teste físico, confirmar manualmente o dispositivo e seus dados; nunca usar o disco do sistema.
