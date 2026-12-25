# Engenharia reversa — FixWin 11.2 × Central AIO do KitLugia

**Data:** 16/12/2026  
**Alvo:** `C:\Users\Lugia\Downloads\11FixWin11\FixWin 11.2\FixWin 11.2.exe`  
**Versão observada:** 11.2.0.0  
**SHA-256 observado:** `F5393533CA8A23DAA1CCAE12BA1B07C480AEF942E93DB57C5709F27CF51DA2CA`

## Como o FixWin foi analisado

O executável é um assembly .NET Framework/WinForms, escrito em Visual Basic .NET. Foi decompilado localmente com ILSpy para C# e os handlers dos botões foram inspecionados. A interface organiza as ações em File Explorer, Internet & Connectivity, System Fixes, System Tools, Troubleshooters e Additional Fixes, além de atalhos de Quick Fixes. O `First read me.txt` recomenda ponto de restauração e uma correção por vez, com reinicialização quando necessário.

O código recuperado está em `%TEMP%\FixWin112-Decompiled` nesta sessão; ele é artefato temporário de análise, não código incorporado ao KitLugia.

## Comparação funcional

| Recurso do FixWin 11.2 | Situação no KitLugia | Decisão |
|---|---|---|
| Reset Group Policy | Já existe reset completo no Kit: políticas HKLM/HKCU, `GroupPolicy`/`GroupPolicyUsers`, `secedit` e `gpupdate` | Manter o fluxo próprio do Kit. O FixWin só remove as duas pastas GPO e executa `gpupdate`; não tem a etapa de segurança local nem a limpeza de políticas do registro. |
| Reset WMI Repository | Já existe verificação, salvamento e reset como último recurso | Manter a abordagem do Kit. O FixWin executa diretamente `winmgmt /resetrepository`, que é mais agressivo. |
| Reset catroot2 | O reset combinado do Windows Update já trata catroot2, mas não havia ação isolada | Adicionada ação isolada que para `CryptSvc` quando está ativo, renomeia a pasta com backup datado e restaura o estado de execução do serviço. |
| Reset SoftwareDistribution / Windows Update | Já existe reset integrado de serviços, SoftwareDistribution, catroot2 e DLLs do Update | Sem duplicar. O Kit preserva as pastas renomeando-as e cobre mais serviços. |
| Winsock, TCP/IP, DNS, Firewall, Defender e Store cache | Já cobertos por ações próprias | Sem duplicar atalhos de Quick Fixes do FixWin. |
| Thumbnail / icon cache | Já existe reconstrução dos dois caches | Sem duplicar. |
| Recycle Bin corrompida | Já existe limpeza da Lixeira por unidade | Sem duplicar. |
| Ícone da Recycle Bin ausente / não atualiza | Não existia ação específica | Adicionada restauração dos valores `DefaultIcon` cheio/vazio com os recursos `imageres.dll,-54/-55`. |
| Recycle Bin desabilitada/cinza nas configurações de ícones | Não existia ação específica | Adicionada remoção do valor `NonEnum` nos escopos HKCU e HKLM, seguindo o comportamento de restauração do FixWin. |
| Folder Options bloqueadas | Não existia ação específica | Adicionada remoção direcionada de `DisallowCpl`/`NoFolderOptions` nos escopos de usuário e computador. |
| Exibir arquivos ocultos | Não existia ação específica | Adicionada restauração de `Hidden`, `ShowSuperHidden` e `CheckedValue`. |
| Class not registered no Explorer/IE | Não existia ação específica | Adicionado registro direcionado de `ExplorerFrame.dll`, exatamente a correção do FixWin para esse erro. |
| Aero Snap / Peek / Shake | Não existia ação específica | Adicionada restauração de `WindowArrangementActive`, remoção de `DisablePreviewDesktop` e `DisallowShaking=0`. |
| Sticky Notes delete warning | Não existia ação específica | Adicionada restauração de `PROMPT_ON_DELETE` na chave clássica do Sticky Notes. Em versões modernas do aplicativo, a preferência pode não ser consumida por essa chave legada. |
| Taskbar Jump Lists | Não existia ação específica | Adicionada reconstrução com renomeação das pastas `AutomaticDestinations` e `CustomDestinations` para backup, preservando o histórico antigo. A ação pede confirmação por apagar o histórico ativo. |
| Notificações da área de notificação | Não existia ação específica | Adicionada remoção de `TaskbarNoNotification` no perfil atual. |
| Windows Script Host | Não existia ação específica | Adicionada reativação da configuração `Enabled`; políticas de domínio podem reaplicá-la. |
| MMC Snap-ins bloqueados | Não existia ação específica | Adicionada remoção da árvore local `HKCU\Software\Policies\Microsoft\MMC`, com verificação. |
| Office documents não abrem após upgrade | Não existia ação específica | Adicionada correção de ACL para `ALL APPLICATION PACKAGES` nas pastas Office encontradas em Program Files; preserva as demais permissões. |
| Recovery image / VSS (`0x8004230c`) | Havia apenas limpeza destrutiva de shadow copies | Adicionada correção específica do serviço VSS: se estiver desabilitado, volta para Manual e inicia. Não apaga pontos de restauração. |
| Windows Media Player — erro interno | Não existia ação específica | Adicionado registro de `jscript.dll` e `vbscript.dll`, limitado ao Windows Media Player clássico. |
| Telnet não reconhecido | Não existia ação específica | Adicionada instalação opcional de `TelnetClient` via DISM, com confirmação e aviso sobre tráfego sem criptografia. |
| WSL registration distribution failed | Não existia ação específica | Adicionada habilitação de WSL e Virtual Machine Platform sem remover distribuições ou dados existentes. |
| Windows Sandbox não inicia | Não existia ação específica | Adicionada preparação de Hyper-V e Sandbox em edições compatíveis; exige virtualização/SLAT e reinicialização. |
| Entradas duplicadas do OneDrive no Explorer | Existia apenas reset de sincronização | Adicionada correção específica do CLSID `System.IsPinnedToNameSpaceTree=0`, sem desinstalar ou parar a sincronização. |
| Desativar OneDrive | Não existia ação específica | Adicionada política moderna `DisableFileSyncNGSC`, acompanhada de ação reversível para reativar a sincronização. |
| Hibernação | O Kit tinha ação para desativar hibernação, mas não para reativá-la | Adicionada ativação via `powercfg -h on` e exibição da opção no menu de energia. |
| System Restore desabilitado por política | O reset GPO completo já trata esse cenário, mas não havia ação direcionada | Adicionada remoção isolada de `DisableSR`/`DisableConfig`; a ativação por unidade ainda precisa ser conferida pelo usuário. |
| Estimativa de tempo restante da bateria | Não existia ação específica | Adicionada configuração dos três valores de estimativa; o Windows 11 pode ignorá-los conforme build/firmware. |
| JPEG salvo como JFIF | Não existia ação específica | Adicionada correção do valor MIME `image/jpeg` para `.jpg`. |
| Reset Notepad | Não existia ação específica | Adicionada remoção das preferências clássicas do Notepad, com confirmação. O Notepad moderno da Store pode usar armazenamento próprio e ignorar essa chave. |
| Data Usage (`C:\Windows\System32\sru`) | Não existia | Não portar: o FixWin assume caminho fixo, toma posse e renomeia a base SRU sem validar dependências/estado dos serviços. A ação é herdada de versões antigas e pode interromper diagnósticos de uso de rede. |
| Re-register all system DLLs | Não existia | Não portar: o script tenta registrar indiscriminadamente todas as DLLs, inclusive componentes que não são servidores COM; pode gerar erros e efeitos colaterais sem reparar a causa. |
| ClearPageFileAtShutdown | Não existia | Não portar: o FixWin grava `ClearPageFileAtShutdown=1`, o que pode aumentar muito o tempo de desligamento. |
| Touchpad, Keyboard, Password, Edge | O FixWin abre páginas de tutorial, não executa um reset automático | Não adicionar como reparos automáticos; são links externos, não rotinas locais do FixWin. |
| Troubleshooters | O Kit já abre a central de solucionadores compatíveis | Não duplicar os links antigos do MSDT; vários foram aposentados nas versões recentes do Windows 11. |

## Diferença do reset de Política de Grupo

O handler `ResetGroupPolicy_Click` do FixWin executa somente:

1. `RD /S /Q "%WinDir%\System32\GroupPolicyUsers"`
2. `RD /S /Q "%WinDir%\System32\GroupPolicy"`
3. `gpupdate /force`

O Kit possui um reset mais amplo: também remove as árvores de políticas dos escopos HKLM/HKCU, reconfigura a política de segurança local com `secedit` e aplica `gpupdate`. Isso cobre resíduos de ajustes feitos no registro e a política de segurança local, que o FixWin não trata. A rotina do Kit é marcada como avançada/perigosa e solicita confirmação.

Observação técnica: a implementação atual do Kit é compatível com os caminhos de GPO e registro usados no Windows 11, mas não contém ramificação por build do Windows 11. Portanto, a diferença comprovada aqui é a cobertura e o fluxo próprio do Kit, não um algoritmo exclusivo de uma build específica.

## Alterações feitas na Central AIO

Foram acrescentadas 26 ações ao longo da comparação com o executável e com a lista publicada:

- Restaurar Opção da Lixeira nas Configurações.
- Restaurar Opções do Explorador de Arquivos.
- Mostrar Arquivos e Pastas Ocultos.
- Corrigir Aero Snap / Peek.
- Restaurar Aviso de Exclusão do Sticky Notes.
- Restaurar Listas de Atalhos da Barra de Tarefas (com backup das pastas antigas).
- Ativar Hibernação e Opção no Desligamento.
- Desbloquear Proteção do Sistema (Restauração).
- Exibir Estimativa de Tempo Restante da Bateria.
- Corrigir JPEG Salvo como JFIF.
- Reativar Avisos da Área de Notificação (Legado).
- Reativar Windows Script Host.
- Resetar Configurações do Bloco de Notas.
- Reconstruir Catroot2 (Windows Update), isoladamente.
- Restaurar Snap-ins do MMC.
- Corrigir Documentos do Office Após Atualização.
- Reparar Volume Shadow Copy (Erro 0x8004230c).
- Reparar Windows Media Player (DLLs de Script).
- Habilitar Cliente Telnet.
- Preparar Windows Subsystem for Linux (WSL).
- Preparar Windows Sandbox.
- Remover Entrada Duplicada do OneDrive no Explorer.
- Desativar Sincronização do OneDrive.
- Reativar Sincronização do OneDrive.
- Restaurar Ícone da Lixeira no Desktop.
- Corrigir Erro Class Not Registered do Explorer.

Além das ações novas, foram corrigidos três detalhes das rotinas existentes:

- O reset completo de GPO valida `defltbase.inf` antes de apagar qualquer política e verifica o código de saída do `secedit`. A implementação anterior apontava para `defltbase.ini`, arquivo que não existe no Windows examinado; `defltbase.inf` existe.
- A correção do ícone/opção da Lixeira remove o valor de ocultação nos escopos HKCU e HKLM, em vez de gravar DWORD zero apenas em HKLM.
- A correção Aero agora cobre também Aero Shake (`DisallowShaking=0`), além de Snap e Peek.

As novas ações usam `RepairAction`, o sistema de confirmação já existente para ações perigosas, checagens somente de leitura quando há um estado verificável e `Logger` para registrar o resultado. Nenhuma ação foi executada no Windows durante esta análise.

## Auditoria da lista publicada no site

### File Explorer

| Item publicado | Cobertura no KitLugia |
|---|---|
| Ícone da Lixeira ausente / não atualiza | Restaurar Ícone da Lixeira no Desktop (DefaultIcon cheio/vazio). |
| Opção da Lixeira cinza nas configurações | Restaurar Opção da Lixeira nas Configurações (HKCU + HKLM). |
| WerMgr.exe / WerFault.exe | Parcial: o Kit possui Teste de Memória RAM. Não porta a opção do FixWin que desabilita `WerSvc`, pois desligar o Windows Error Reporting não corrige a causa. |
| Opções do Explorador bloqueadas | Restaurar Opções do Explorador de Arquivos. |
| Ícone da Lixeira não atualiza | Restaurar Ícone da Lixeira no Desktop; também pode reconstruir o cache global de ícones. |
| Explorer não inicia no login | Reparar Shell Após Tela Preta no Login. |
| Miniaturas ausentes | Reconstruir Cache de Miniaturas. |
| Lixeira corrompida / reset | Reparar Lixeira Corrompida e Reparar Reciclagem Travada. |
| Unidade CD/DVD não reconhecida | Reparar CD/DVD Drive. |
| Class not registered | Corrigir Erro Class Not Registered do Explorer, com registro direcionado de `ExplorerFrame.dll`. |
| Mostrar arquivos ocultos ausente | Mostrar Arquivos e Pastas Ocultos. |

### Internet & Connectivity

| Item publicado | Cobertura no KitLugia |
|---|---|
| Menu de contexto do Internet Explorer | Não portar: Internet Explorer desktop foi aposentado; a correção é específica do navegador legado. |
| TCP/IP e Winsock | Reset Completo Winsock/IP. |
| DNS | Flush DNS (Limpar Cache). |
| Histórico de Windows Update | Coberto pelo Resetar Windows Update, que reconstrói SoftwareDistribution; não há botão separado apenas para histórico. |
| Firewall | Resetar Firewall. |
| Reset do Internet Explorer | Não portar: navegador legado/aposentado. |
| Erros de runtime do Internet Explorer | Não portar: chaves de depuração do IE não são reparo geral para navegadores atuais. |
| Máximo de conexões por servidor | Não portar: otimização específica do Internet Explorer, sem benefício geral demonstrado para navegadores atuais. |
| Internet Options ausente | Não portar: registro de `inetcpl.cpl` é caminho legado do IE. |
| Cliente Telnet ausente | Habilitar Cliente Telnet. |

### System Fixes

| Item publicado | Cobertura no KitLugia |
|---|---|
| Component Store corrompido | DISM RestoreHealth. |
| Settings não abre / reset | Reparar App Configurações (Não Abre). |
| Desativar OneDrive | Desativar Sincronização do OneDrive + ação de reativação. |
| Menu Iniciar não abre | Reparar Menu Iniciar (Re-registrar). |
| Wi-Fi falha após upgrade | Parcial: Esquecer Todas as Redes Wi-Fi; não importar a remoção indiscriminada do filtro `dni_dne`, pois pode quebrar VPNs/adaptadores que o utilizam. |
| Windows Update travado / erro | Resetar Windows Update. |
| Entradas duplicadas do OneDrive | Remover Entrada Duplicada do OneDrive no Explorer. |
| Windows Sandbox | Preparar Windows Sandbox. |
| WSL registration | Preparar Windows Subsystem for Linux (WSL). |
| Estimativa de bateria | Exibir Estimativa de Tempo Restante da Bateria. |
| Store cache / erro 0x8024001e | Reparar Windows Store (Apps), incluindo WSReset e re-registro Appx. |
| Re-registrar apps da Store | Reparar Windows Store (Apps) / Reinstalar Todos Apps Padrão. |
| Cache de miniaturas | Reconstruir Cache de Miniaturas. |
| Re-registrar todas as DLLs | Não portar: registro indiscriminado de DLLs gera falhas em componentes que não são servidores COM e não identifica a causa. |
| Ativação do Windows | Existe Reparar Ativação do Windows (`slmgr /rearm`), mas não equivale à reconstrução de Tokens.dat do FixWin. Não remover tokens de licenciamento automaticamente. |
| JPEG salvo como JFIF | Corrigir JPEG Salvo como JFIF. |
| Limpar pagefile no desligamento | Não portar: `ClearPageFileAtShutdown=1` pode aumentar muito o tempo de desligamento e não redefine a memória virtual. |
| `regedit.exe` não encontrado | SFC Scannow + DISM RestoreHealth como reparo de arquivos do sistema. |

### System Tools

| Item publicado | Cobertura no KitLugia |
|---|---|
| Task Manager bloqueado | Reativar Gerenciador de Tarefas. |
| CMD bloqueado | Desbloquear CMD/Regedit (Malware). |
| Registry Editor bloqueado | Habilitar Regedit / Desbloquear CMD/Regedit. |
| MMC Snap-ins bloqueados | Restaurar Snap-ins do MMC. |
| Windows Search | Reparar Pesquisa (Search). |
| System Restore bloqueado | Desbloquear Proteção do Sistema + reset completo GPO. |
| Device Manager vazio | Reparar Painel de Dispositivos (Gerenciador em Branco). |
| Windows Defender | Reparar Windows Defender. |
| Security Center com antivírus antigo | Reparar Antivírus de Terceiros Bloqueando Windows Security. |
| Reset de Windows Security | Coberto pela etapa `secedit` do reset completo GPO; a lista do FixWin oferece o mesmo baseline separadamente. |
| Advanced System Information | Não é reparo; fica fora do catálogo de correções da Central AIO. |

### Troubleshooters

O Kit abre `ms-settings:troubleshoot`, que encaminha para a interface atual de solução de problemas do Windows. A lista antiga do FixWin chama IDs do `msdt.exe`; esses solucionadores legados foram descontinuados/removidos em versões recentes do Windows 11. Não reintroduzir os IDs antigos. Alguns itens listados (HomeGroup e solucionadores específicos do Windows Media Player/DVD) já não existem em versões atuais.

### Additional Fixes e Quick Fixes

| Item publicado | Cobertura no KitLugia |
|---|---|
| Rebuild icon cache / desktop icons | Reconstruir Cache de Ícones. |
| Hibernate | Ativar Hibernação e Opção no Desligamento. |
| Sticky Notes delete warning | Restaurar Aviso de Exclusão do Sticky Notes (chave legada; apps modernos podem ignorá-la). |
| Aero Snap / Peek / Shake | Corrigir Aero Snap / Peek (agora também restaura Shake). |
| Jump Lists | Restaurar Listas de Atalhos da Barra de Tarefas, com backup do histórico. |
| Notificações desabilitadas | Reativar Avisos da Área de Notificação e Reparar Notificações Toast. |
| Windows Script Host | Reativar Windows Script Host. |
| Office documents após upgrade | Corrigir Documentos do Office Após Atualização. |
| Recovery image `0x8004230c` | Reparar Volume Shadow Copy. |
| Windows Media Player erro interno | Reparar Windows Media Player (DLLs de Script), limitado ao player clássico. |
| Reset Group Policy | Resetar Políticas de grupo (GPO) COMPLETO — cobre mais escopos que o FixWin. |
| Reset catroot2 | Reconstruir Catroot2 (Windows Update), isoladamente e com backup. |
| Reset Notepad | Resetar Configurações do Bloco de Notas. |
| Reset Data Usage | Não portar: toma posse e renomeia `C:\Windows\System32\sru` sem coordenar os serviços de diagnóstico/uso de rede. |
| Reset WMI | Reparar Repositório WMI, com verify/salvage antes do reset. |
| Reset Recycle Bin | Reparar Lixeira Corrompida. |
| Reset Winsock / DNS / TCP/IP | Reset Completo Winsock/IP + Flush DNS. |
| Reset Store cache / Firewall / Defender | Reparar Windows Store + Resetar Firewall + Reparar Windows Defender. |
| Reset Settings / Windows Update / SoftwareDistribution | Reparar App Configurações + Resetar Windows Update. |
| Touchpad / Password / Keyboard / Edge | No FixWin 11.2 são links para artigos do site, não rotinas de reset implementadas no executável. |
| WinHTTP Proxy | Resetar Proxy do Windows. |
| Font cache | Reconstruir Cache de Fontes + Reconstruir Registro de Fontes. |

## Limites conhecidos após a auditoria

- O reparo `ExplorerFrame.dll` é direcionado ao erro de Explorer; se o erro vier de outro componente COM, será necessário identificar o CLSID/componente específico antes de registrar outras DLLs.
- O reparo de ativação do Kit (`slmgr /rearm`) é diferente do rebuild de Tokens.dat do FixWin. O último mexe no armazenamento de licenças e não foi importado automaticamente.
- Touchpad, teclado, senha de login e Edge são links de tutorial no FixWin, não botões que executam um reset no próprio programa.
- O diagnóstico de WER do FixWin oferece também desativar `WerSvc`; isso foi rejeitado porque desabilitar o relatório de erros não é um reparo confiável.

## Adendo — registro inteligente de DLLs (16/12/2026)

O recurso genérico do FixWin foi reavaliado a pedido do usuário e ganhou uma implementação própria na Central AIO: **Registrar DLLs COM do Windows (Inteligente)**.

- Não tenta registrar todas as DLLs. Lê estaticamente a tabela de exports PE32/PE32+ e só considera DLLs que exportam `DllRegisterServer`; não carrega a DLL nem executa seu `DllMain` durante a triagem.
- Examina somente o nível superior de `%WINDIR%\System32` e, em Windows 64 bits, `%WINDIR%\SysWOW64`; usa o `regsvr32.exe` correspondente à arquitetura.
- Cada candidata é registrada em processo separado, sequencial, prioridade `BelowNormal`, timeout de 5 segundos e pausa de 100 ms. Timeout tenta encerrar a árvore do processo e a fila continua somente se o encerramento for confirmado; se não for possível matar o processo, a fila é interrompida para não acumular processos travados.
- Limite global de 120 segundos evita que um conjunto grande de componentes prolongue indefinidamente a rotina. Falhas, DLLs ilegíveis e timeouts são registrados individualmente; o resumo informa sucessos, falhas, timeouts e itens ignorados.
- A Central já executa `RepairAction.Execute` via `Task.Run`; portanto, a varredura e os subprocessos não bloqueiam a UI. O reparo é marcado como perigoso para exigir confirmação antes de alterar registros COM do Windows.
- O `RepairProbe --dll-probe` permite testar somente a detecção PE em modo read-only, sem chamar `regsvr32`.

Importante: exportar `DllRegisterServer` indica que a DLL implementa o ponto de entrada COM, não que precise ser registrada nem que o registro seja isento de efeitos colaterais. Por isso a ação é explícita, não automática, e não inclui DLLs fora dos diretórios de sistema examinados.

## Validação desta atualização do catálogo

- A Central AIO agora possui **135 reparos em 11 categorias**. `RepairProbe` confirmou zero nomes duplicados, zero ações sem `Execute`, zero descrições vazias e 33 verificações sem exceções.
- Build Release da GUI: **0 avisos / 0 erros**. `git diff --check` não encontrou whitespace inválido.
- `RepairProbe` executou somente funções `Verify`; nenhuma função `Execute` foi chamada durante a auditoria. Os estados `PROBLEMA` incluem tweaks opcionais ainda não aplicados, não falhas do harness.
- O perfil do Windows examinado já possui `HKLM\SOFTWARE\Policies\Microsoft\Windows\OneDrive\DisableFileSync=1`; por isso a verificação de “Reativar Sincronização do OneDrive” identifica corretamente que a sincronização está bloqueada por uma política antiga. A política não foi alterada durante a auditoria.
- Os nomes de recursos DISM (`TelnetClient`, WSL, VirtualMachinePlatform, Hyper-V e Containers-DisposableClientVM) foram consultados com `DISM /Get-FeatureInfo`, sem habilitar recursos.
- No Windows examinado, `C:\Windows\inf\defltbase.inf` existe e `defltbase.ini` não existe.

## Referências

- Código decompilado do executável local FixWin 11.2.0.0 (ILSpy).
- TheWindowsClub — [lista e descrição das correções do FixWin 11](https://www.thewindowsclub.com/FIXWIN-windows-pc-repair-software).
- TheWindowsClub — [instruções sobre reset de Política de Grupo](https://www.thewindowsclub.com/reset-all-group-policy-settings-to-default).
- TheWindowsClub — [reset de catroot/catroot2](https://www.thewindowsclub.com/catroot-catroot2-folder-reset-windows).
