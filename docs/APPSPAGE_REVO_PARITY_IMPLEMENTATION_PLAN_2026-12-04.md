# AppsPage — plano de confiabilidade e paridade com Revo

Data: 04/12/2026  
Escopo: desinstalação Win32, AppX/UWP, scanner de resíduos, limpeza persistente e interface da aba Resíduos.

## Objetivos

1. Nenhuma operação pode deixar a interface presa indefinidamente.
2. Nunca iniciar o executável principal como se fosse um desinstalador sem um argumento explícito de remoção.
3. Nunca apagar dados de pacote AppX/WindowsApps manualmente quando o Windows não confirmou a remoção.
4. Separar resíduos preexistentes e candidatos encontrados somente depois da remoção.
5. Tratar componentes compartilhados (MSI/SharedDLLs) de acordo com sua semântica, sem apagar referências de outros produtos.
6. Preservar todos os itens não removidos/cancelados e facilitar sua inspeção na UI.

## Implementado nesta etapa

### Desinstalação Win32

- A fase individual agora usa o baseline capturado pela fase de desinstalação; antes, `StartBackgroundScan` passava `false` e descartava a comparação pré/pós.
- O baseline de arquivos usa os mesmos candidatos específicos do aplicativo que o scanner posterior, além de pastas de dados, tarefas e variáveis de ambiente. O snapshot anterior guardava principalmente diretórios de primeiro nível e não comparava os arquivos internos.
- O scanner recursivo de SOFTWARE aumentou o limite de profundidade de 2 para 5, com teto de 12.000 chaves por caminhada. O limite também foi aplicado ao scanner Rust nativo.
- Comando que aponta para um executável comum sem argumento de desinstalação explícito não é iniciado. Foi removida a geração genérica de `--uninstall` para qualquer EXE sem argumentos.
- O modo normal preserva a interface do desinstalador; somente a ação silenciosa injeta flags. Para MSI, `/I{GUID}` é convertido em `/x{GUID}` sem `/qn` no modo normal. O caminho em lote também usa o modo normal.
- O modo normal é o padrão da API; o modo silencioso precisa ser solicitado explicitamente.
- Flags silenciosas não são duplicadas (`/S`, `/SD`, `/VERYSILENT`, etc.).
- A espera do desinstalador tem limite finito e atualiza o progresso periodicamente: 15 minutos para comandos silenciosos e 8 minutos para interativos. Em timeout, o KitLugia não mata o processo: marca a remoção como pendente, mantém o app na lista e não inicia o scan enquanto o instalador pode continuar ativo.
- Falhas confirmadas não passam pela limpeza automática.

### AppX/UWP (incluindo Copilot)

- `PackageManager.RemovePackageAsync` agora tem limite de 120 segundos e tentativa de cancelamento.
- O fallback PowerShell lê stdout e stderr simultaneamente e tem timeout próprio, evitando deadlock de pipes.
- A operação completa é executada fora da Dispatcher, inclusive na remoção em lote.
- A remoção só é considerada bem-sucedida após consultar o registro do pacote.
- A varredura UWP só é salva como heurística depois da remoção confirmada; uma falha não transforma dados de um pacote ainda instalado em resíduos deletáveis.
- Removida a exclusão manual de `%LocalAppData%\Packages` e `WindowsApps`. Esses diretórios ficam sob gerenciamento do Windows; o scanner focado apresenta resíduos para revisão.

### Scanner e segurança

- `SharedDLLs` agora é percorrido pelos nomes dos valores (que armazenam caminhos), não pelos nomes de subchaves. Esses candidatos são exibidos como protegidos: o KitLugia ainda não captura o delta de contagem pré/pós, então não decrementa o DWORD às cegas e não arrisca quebrar outro aplicativo.
- Chaves de componentes compartilhados do Windows Installer são identificadas como informativas/não deletáveis enquanto não houver correlação completa entre produto, componente e referência.
- `InstallLocation` amplo, como `C:\Program Files`, não classifica automaticamente todos os filhos como seguros.

### Aba Resíduos

- Busca por nome do aplicativo e caminho de arquivo/Registro.
- Selecionar tudo e limpar em lote respeitam os resultados visíveis da busca, não itens escondidos pelo filtro.
- Indicadores de segurança passam a usar os classificadores reais do scanner. Apenas caminhos com vínculo forte ficam selecionados por padrão; candidatos moderados exigem seleção explícita e os incertos ficam bloqueados.
- A lista oferece ação para abrir a localização de arquivos ou copiar o caminho de Registro e abrir o Editor.
- A limpeza só remove um item da lista depois de confirmar que o arquivo/chave/valor realmente desapareceu. Cancelamentos, falhas de backup e erros de acesso continuam visíveis.
- A persistência mantém `InstallLocation`, itens heurísticos e contagens de baseline, sem descartar heurísticos ao salvar.
- O fluxo individual agora grava os resíduos na lista persistente; antes, a mensagem dizia que eles estavam na aba, mas o caminho individual não os persistia.

## Próximas etapas — paridade Revo que ainda exige implementação/testes

1. **MSI completo:** correlacionar Products, Patches, Features, Components, UpgradeCodes e SID de usuário; só remover referências depois de provar que nenhum outro produto instalado as utiliza. Até lá, os componentes ficam protegidos.
2. **SharedDLLs:** capturar os contadores DWORD antes e depois da desinstalação e calcular a diferença; só então permitir o decremento/remoção compatível com o Revo.
3. **COM/Classes:** relacionar CLSID/AppID/Interface/TypeLib com os binários e instalações de outros produtos, em vez de usar apenas correspondência de nome/caminho.
4. **Monitoramento de instalação/desinstalação:** avaliar captura temporal de alterações de Registro/arquivos por ETW/USN ou mecanismo equivalente. Não afirmar que o Revo usa snapshot global: a engenharia reversa anterior não provou isso.
5. **Exclusões e regras por usuário:** unificar exclusões de arquivos e Registro em um único mecanismo visível na UI e aplicado tanto no scan quanto na deleção.
6. **Execução e verificação AppX provisionado:** distinguir pacote instalado por usuário de pacote provisionado para novos usuários e apresentar claramente quando a remoção exige elevação administrativa.
7. **Scanner de tarefas/serviços/variáveis:** adicionar cancelamento cooperativo e limites por etapa; os scans atuais já rodam fora da UI, mas nem todos os walkers expõem token de cancelamento.
8. **Validação dinâmica:** comparar resultados com Revo em VM descartável para Win32, MSI, AppX, COM e SharedDLLs. Não executar remoções reais no Windows principal como teste.

## Regras de aceitação

- Build Debug da GUI e Core sem erros.
- Harnesses de comando de desinstalação, classificação de segurança, AutoCleanup e scanner nativo passam.
- Testes de limpeza em diretório temporário validam backup, cancelamento e retenção de itens falhos.
- Nenhuma etapa de validação remove aplicativos, altera Registro real ou executa desinstaladores no computador de uso diário.
- Revisão visual da aba Resíduos ainda deve ser feita com screenshot depois de abrir a GUI.

## Validação desta implementação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug --no-restore`: aprovado, 0 avisos e 0 erros.
- `tests/UninstallStringHarness`: aprovado; cobre bloqueio de EXE principal, `setup.exe` ambíguo, modo normal vs. silencioso e conversão MSI `/I` para `/x`.
- `tests/CertaintyHarness`: 21 aprovados, 0 falhas; inclui raiz ampla, componentes MSI e codificação/classificação protegida dos valores SharedDLLs.
- `tests/RustParity`: executado com sucesso; artefato de comparação gerado.
- `tests/appguard`: todos os casos passaram.
- `rust_native`: `cargo test` aprovou 19 testes; 5 testes que exigem acesso elevado ao volume bruto foram ignorados. `cargo build --release` concluiu; o linker emitiu apenas uma mensagem de aviso.
- Não foram executados desinstaladores reais, não foi removido o Copilot e não foram apagadas chaves/arquivos reais durante a validação.
- A conferência visual da UI e a comparação dinâmica com Revo continuam pendentes.

## Correção adicional após o log real do DDU (2026-12-03 22:18)

- O log `cleanup_20261203_221833.log` registrou 53 itens enviados à Lixeira e 4 tentativas com falha (`SHFileOperationW` retornou 124 ou 2). O log não tinha entradas `KEPT`, porque os caminhos de falha não eram adicionados a `FilesKept`.
- Após o lote terminar, `PerformCleanup` agora reconcilia todos os candidatos com o sistema de arquivos. Todo caminho que ainda existe é adicionado a `FilesKept` e volta à fila de revisão; caminhos que já desapareceram (por exemplo, porque a pasta pai foi movida depois) não são duplicados.
- A notificação/log também informa quantas tentativas de mover para a Lixeira falharam e quantos caminhos ainda existem. O motivo completo continua no log de limpeza.
- O aviso genérico de `IsEmptyDirectory` agora registra o caminho e a exceção concreta, mantendo o comportamento conservador de tratar pasta inacessível como não vazia.

## Correção após o segundo log do DDU (2026-12-03 22:27)

- O log `cleanup_20261203_222752.log` mostrou uma pasta (`DDU Logs`) movida para a Lixeira e a raiz de instalação preservada. A notificação dizia `1 de 91`, mas o scanner enumera diretórios e seus descendentes; quando a pasta pai é movida, os filhos desaparecem junto e não representam 90 operações independentes.
- `PerformCleanup` agora processa candidatos por profundidade crescente (pais primeiro), registra descendentes removidos junto com uma pasta como `COVERED`, e diferencia candidatos já ausentes (`SKIPPED`) de falhas reais. `FilesDeleted` continua contando apenas operações físicas confirmadas.
- O resumo automático informa quantos candidatos ainda existiam, quantos foram abrangidos por pastas removidas, quantos já estavam ausentes e quantos foram preservados. Falhas da lista `Errors` também entram no aviso, não apenas `DeleteErrors`.
- A raiz exata de instalação que a defesa de exclusão sempre bloquearia (por estar diretamente sob uma raiz crítica como `Program Files`) deixa de ser publicada como resíduo isolado; seus arquivos/subpastas continuam sendo escaneados individualmente.
- O harness `RecycleBinAudit` ganhou cenários de pasta pai/filho e candidato já ausente. A validação automatizada desta correção deve ser registrada após executar os harnesses/build descritos nas regras de aceitação.

### Validação após a correção do segundo log

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug --no-restore`: aprovado, 0 avisos e 0 erros.
- `tests/RecycleBinAudit`: 23 OK / 0 falhas; inclui pai/filho, item já ausente, Lixeira, modo permanente e proteção de pasta ampla. Os itens usados são sintéticos em diretório temporário.
- `tests/CertaintyHarness`: 23 PASS / 0 FAIL; inclui a raiz de instalação diretamente sob `Program Files` como não pré-selecionável e mantém os arquivos internos elegíveis.
- `tests/UninstallStringHarness`: aprovado; bloqueios de EXE principal, flags silenciosas, MSI e códigos de saída.
- `tests/autoclean`: 35 OK / 0 falhas.
- `tests/appguard`: todos os testes passaram.
- `tests/AppsScanCheck`: 1.126 programas detectados; scan inicial do Registro em 80 ms; enriquecimento de metadados executado sem apagar valores já presentes.
- `tests/AppsPageVis`: 19 OK / 0 falhas. A lista Programas carregou 1.126 itens; maior bloqueio medido da UI thread: 656 ms; aba Resíduos carregou os 8 registros persistidos, filtro por DDU/Copilot funcionou, chaves AppX incertas ficaram desmarcadas e a raiz protegida do DDU não ficou pré-selecionada. Screenshot visual salvo em `out/appspage.png` e inspecionado.
- Aviso não fatal do `AppsPageVis`: a lista Bloatware/UWP não encontrou itens dentro da janela de 20 segundos do harness frio. Isso não valida a remoção AppX/Copilot; essa etapa continua pendente de teste específico em VM/ambiente descartável.
- `git diff --check`: sem erros de whitespace; Git apenas reportou avisos de conversão LF/CRLF em arquivos preexistentes não relacionados.
- Nenhum desinstalador real foi executado e nenhum resíduo real foi removido durante esses testes. O harness de Lixeira opera somente sobre arquivos/pastas temporários próprios.

## Rodada com DDU instalado — validação em ambiente real (2026-12-04)

### Preparação do aplicativo de teste

- O instalador `DDU-v18.1.5.6_setup - Copia.exe` foi validado antes da execução: assinatura Authenticode válida, signatário Wagnardsoft e versão 18.1.5.6.
- A instalação silenciosa terminou com código 0. O parâmetro de destino personalizado não foi respeitado pelo instalador NSIS; ele instalou no caminho padrão `C:\Program Files\Display Driver Uninstaller`.
- A pasta de configurações preexistente foi preservada. O executável principal e `uninst.exe` foram encontrados no diretório final; a entrada de desinstalação do Registro aponta para `uninst.exe`.
- O DDU não foi iniciado nesta rodada e nenhuma operação de remoção de driver foi executada.

### Resultados do KitLugia

- `AppsScanCheck --detalhe`: 1.127 programas encontrados; varredura inicial em 69 ms. O DDU foi identificado como `Display Driver Uninstaller`, versão `18.1.5.6`, editora `Wagnardsoft`, com `InstallLocation`, ícone e `uninst.exe` corretos. O harness terminou com `SAIDA: 0`.
- `AppsPageVis`: 19 OK / 0 falhas. A lista de programas carregou 1.127 itens; maior bloqueio medido da UI thread: 657 ms. A aba Resíduos carregou 9 registros persistidos, incluindo 3 registros históricos do DDU; busca por aplicativo e Copilot funcionou e chaves AppX incertas permaneceram desmarcadas.
- O primeiro replay do `AppsPageVis` encontrou uma falha no próprio teste: ele examinava somente o primeiro registro DDU, que já não continha a raiz de instalação porque a correção atual a omite do scan. O teste foi ajustado para examinar todos os registros DDU: a raiz deve estar ausente nos registros novos ou bloqueada/desmarcada nos registros antigos. Reexecução: 19 OK / 0 falhas; um registro antigo ainda contém a raiz e ela permaneceu não deletável e desmarcada.
- Screenshot da aba Resíduos foi renderizado e inspecionado em `out/appspage.png`.
- `CertaintyHarness`: 23 PASS / 0 FAIL.
- `UninstallStringHarness`: aprovado; valida bloqueio de executável principal, comandos NSIS/MSI e separação entre modo normal e silencioso. Nenhum comando de desinstalação real foi iniciado.
- `autoclean`: 35 OK / 0 falhas.
- `appguard`: todos os casos passaram, incluindo bloqueio de raízes críticas e proteção contra caminhos amplos.
- `RecycleBinAudit`: 23 OK / 0 falhas; somente arquivos e pastas sintéticos temporários foram usados.
- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug --no-restore`: build aprovado, 0 avisos e 0 erros (build concluído após as correções de clipboard e tratamento de junctions; os ajustes mais recentes foram apenas nos harnesses).

### Limitações e conclusão desta rodada

- O `AppsPageVis` continua emitindo aviso não fatal quando a lista Bloatware/UWP não encontra itens após 20 segundos em processo frio. A navegação e o `ScrollIntoView` não lançaram exceção, mas a remoção AppX/Copilot continua sem validação dinâmica.
- A UI mostra três registros históricos do DDU, não três instalações atuais. Eles representam execuções de scan distintas salvas na fila; não devem ser confundidos com três instalações.
- A instalação real confirmou detecção e apresentação do DDU, mas ainda não validou a execução do desinstalador, o scan pós-desinstalação ou a limpeza real. Isso deve ser feito em VM/snapshot descartável, não no Windows principal.
- Nenhum driver foi removido, nenhum desinstalador foi executado e nenhum resíduo real foi apagado nesta rodada.

## Limites conhecidos

- Paridade com Revo não é binária: o comportamento interno de alguns módulos não foi comprovado pela engenharia reversa. As etapas acima distinguem implementação observada, aproximações do Kit e itens ainda pendentes.
- Componentes MSI compartilhados continuam protegidos em vez de serem removidos sem prova de referência.
- A remoção de pacote AppX não apaga pastas protegidas manualmente; dados restantes são apresentados pelo scanner e ficam sujeitos à revisão.
