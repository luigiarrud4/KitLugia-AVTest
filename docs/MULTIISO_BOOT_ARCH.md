# Multi-ISO Boot Architecture (UEFI)

## Correção importante da documentação anterior

A versão anterior deste documento dizia que `bcdedit /copy {bootmgr}` + `/set device/path` criava uma entrada NVRAM capaz de iniciar GRUB/shim. Isso estava incorreto. `/copy {bootmgr}` clona um objeto Windows Boot Manager na store BCD; não cria uma variável EFI `Boot####`. Também não é correto tratar um GUID BCD como se fosse o número de uma entrada de firmware.

O método antigo foi retirado do fluxo ativo e renomeado para `CreateDirectNvramBootLegacy` (privado, sem callers). O fluxo novo não adiciona loaders EFI de terceiros ao menu BCD do Windows.

## Arquitetura atual

### Linux / GRUB / shim em UEFI

O Kit usa `HopFirmware` para criar uma entrada de firmware EFI real:

1. Confirma que o Windows iniciou em UEFI e que não existe `BootNext` pendente.
2. Resolve a partição da letra Winboot por `Get-Partition`/`Get-Disk` e exige GPT, geometria alinhada e filesystem FAT32.
3. Valida o cabeçalho PE/COFF do loader, o tipo EFI Application e a arquitetura correspondente ao Windows.
4. Cria `Boot####` com `EFI_LOAD_OPTION` contendo GUID GPT, número da partição, LBA inicial/tamanho e caminho do arquivo EFI.
5. Relê a entrada e compara GUID da partição e caminho.
6. Define `BootNext` para essa entrada e relê a variável para confirmar.
7. Se uma etapa falhar, remove apenas a entrada recém-criada e restaura/limpa `BootNext` conforme o estado anterior.

Código: `WinbootManager.CreateDirectFirmwareBoot()` + `HopFirmware.CreateBootEntry()`.

O Kit mantém a entrada `Boot####` no menu de firmware e usa `BootNext` para uma tentativa única. A entrada pode continuar visível em F11/F12 depois da tentativa. A execução final ainda depende do firmware, Secure Boot, driver de filesystem e compatibilidade do loader.

### Windows PE / Sergei Strelec / WIM

Usa a store BCD do Windows:

1. Detecta um WIM de boot conhecido (`sources\boot.wim` ou WIMs específicos de Strelec).
2. Exige que o WIM e um `boot.sdi` em caminho conhecido existam na partição selecionada.
3. Cria/reutiliza um objeto `osloader` RAMDisk.
4. Configura `device`, `osdevice`, `winload.efi` (UEFI) ou `winload.exe` (Legacy), `systemroot` e `winpe`.
5. Relê a entrada e só considera a operação concluída se as propriedades essenciais estiverem presentes.
6. Se a entrada recém-criada falhar em qualquer etapa, remove somente essa entrada. Entradas anteriores só são limpas depois que a nova estiver validada.

`sources\install.wim` não é um WIM de boot e não é tratado como substituto de `sources\boot.wim`.

### Outras ISOs

- Um arquivo `EFI\BOOT\BOOTX64.EFI` isolado não prova que uma ISO é Linux nem que ela seja compatível.
- O BCD não oferece mapeamento universal de ISO arbitrária.
- Linux multi-ISO exige um boot manager apropriado (por exemplo, GRUB2/Ventoy) e configuração específica por distribuição; isso não é prometido pelo fluxo BCD atual.
- O patch automático de `grub.cfg`/`syslinux.cfg` foi removido do fluxo ativo para preservar UUIDs, labels e parâmetros originais da mídia.

## Limitações conhecidas

- A validação local não prova que o firmware real inicializará o loader nem que Secure Boot o aceitará.
- O boot EFI direto atual é conservador: exige partição GPT FAT32 e arquitetura PE compatível. NTFS/exFAT e BIOS/Legacy não usam esse caminho.
- FAT32 não armazena arquivos individuais acima de 4 GiB. ISOs que tragam um único arquivo maior que esse limite precisam de outro layout de mídia; o modo atual não promete extração completa nesses casos.
- Iniciar o EFI loader não garante que o GRUB encontre kernel/initrd/root. A configuração da distribuição pode depender de UUID, label ou layout do ISO original; o Kit preserva os arquivos de configuração e não faz substituições genéricas.
- A detecção de mídia ainda usa heurísticas e deve ser tratada como identificação de arquivos, não como certificação de boot.
- O teste final do firmware deve ocorrer em VM UEFI descartável (OVMF) antes de qualquer validação em hardware físico.

## Fallback

Se a entrada EFI não puder ser criada e relida, o Kit não grava `BootNext` nem solicita reboot automático. O usuário pode selecionar manualmente a mídia pelo menu do firmware (F11/F12). Para WIM/WinPE, o caminho continua sendo a entrada RAMDisk BCD, não uma entrada NVRAM Linux.
