# KitLugia — auditoria da página de limpeza (baseline para comparação)

**Data da auditoria:** 04/12/2026  
**Objetivo:** registrar o comportamento encontrado na página de limpeza do KitLugia antes de compará-la com o [FluentCleaner](https://github.com/builtbybel/FluentCleaner). Este documento é uma linha de base: não representa uma proposta para copiar funcionalidades nem uma autorização para apagar recursos existentes.

## 1. Escopo e método

Foram mapeados a interface, os handlers e os serviços chamados pela página:

- `KitLugia.GUI/Pages/CleanupPage.xaml`
- `KitLugia.GUI/Pages/CleanupPage.xaml.cs`
- `KitLugia.Core/CleanupManager.cs`
- `KitLugia.Core/BrowserCacheManager.cs`
- `KitLugia.Core/EvidenceCleaner.cs`
- `KitLugia.Core/RegistryCleaner.cs`
- `KitLugia.Core/PortableAppScanner.cs`
- `KitLugia.Core/InstallMonitor.cs`
- `KitLugia.Core/DeepUninstaller.cs`
- Integrações/referências em `MainWindow.xaml.cs`, `SearchEngine.cs` e `Toolbox.cs`.

A avaliação considerou escopo real das operações, segurança dos alvos, precisão dos resultados apresentados, concorrência, cancelamento e separação entre limpeza, privacidade, diagnóstico e desinstalação. A auditoria foi estática/documental; não foram executadas limpezas, exclusões de Registro ou remoções de aplicativos.

## 2. Resumo executivo

A página reúne ferramentas úteis, mas mistura operações com objetivos e níveis de risco diferentes. Há uma boa base em algumas rotinas — seleção individual de categorias, preservação de arquivos recentes, proteção de reparse points em subdiretórios e remoção de aplicativos portáteis via fluxo de desinstalação/Lixeira —, porém existem pontos em que a implementação é mais ampla do que o rótulo sugere ou em que o resultado pode ser reportado como sucesso mesmo após falha.

O achado mais grave está no `RegistryCleaner`: um comando MSI válido (`MsiExec.exe /I{GUID}` ou `/X{GUID}`) pode ser interpretado como executável ausente e levar à classificação segura de uma entrada de desinstalação válida. Como a limpeza pode excluir a chave inteira, esse caso deve ser tratado como **P0** antes de habilitar ou confiar na limpeza automática do Registro.

Também são P0 os escopos excessivos do botão dedicado de Prefetch e da limpeza de thumbnails: hoje podem remover mais do que os arquivos que a interface promete.

## 3. Inventário funcional

### 3.1 Limpeza principal e arquivos do Windows

**Temporários**

- Alvos encontrados: `%TEMP%`, `%TMP%` e `Windows\Temp`.
- Arquivos com menos de uma hora são preservados.
- `CleanupManager.CleanDirectory` percorre recursivamente, limita a profundidade (`MAX_DEPTH=50`) e evita seguir reparse points/junctions em subdiretórios.
- Remove atributo somente leitura antes de tentar excluir.
- Retorna contagens de bytes, arquivos, erros e itens bloqueados.
- Fragilidade: a validação de raiz é simples (verifica texto como `temp`/`tmp`), sem canonicalização robusta nem allowlist estrita de raízes. Caminhos com segmentos `..`, aliases ou diretórios inesperados merecem validação explícita. A raiz também não recebe a mesma checagem de reparse point aplicada aos descendentes.

**Windows Update / Cache Updates**

- Limpa arquivos com mais de um dia em `SoftwareDistribution\Download`.
- Não coordena a operação com os estados de Windows Update e BITS.
- Arquivos bloqueados tendem a permanecer, mas a limpeza pode retirar payloads que uma atualização pendente ainda esperava reutilizar.
- Deve haver verificação de estado/serviços, resultado parcial claro e explicação do que será removido.

**Shader caches**

- Implementação identificada: NVIDIA `GLCache`; AMD `DXCache` e `GLCache`.
- A descrição da interface é mais ampla do que os alvos encontrados.
- NVIDIA `DXCache` não apareceu no conjunto auditado; confirmar caminhos suportados e adicionar somente após validação.

**Limpeza Total**

- Executa temporários + Windows Update + shader caches.
- Não inclui, apesar de descrições/referências sugerirem cobertura maior: Lixeira, Prefetch, thumbnails ou navegadores.
- `SearchEngine.cs` descreve limpeza da Lixeira, divergindo do que o handler de Limpeza Total realmente executa.
- Corrigir a descrição ou ampliar a operação de forma deliberada e com seleção explícita; não deixar a promessa da UI divergir do código.

**Lixeira**

- Usa `SHEmptyRecycleBin`.
- O handler prefixa a mensagem com sucesso e chama `CompleteTask(..., true)` mesmo quando o HRESULT ou a mensagem indicam falha.
- O status deve refletir o HRESULT real: sucesso, parcial, falha ou cancelamento.

**Prefetch (botão dedicado)**

- Chama `CleanDirectory` no diretório Prefetch inteiro.
- Não restringe a exclusão à extensão `.pf`, nem a uma lista de arquivos esperados.
- Pode apagar conteúdo adicional em toda a árvore.
- Existe outra rotina em `EvidenceCleaner` que remove somente `*.pf`, portanto há duas implementações com escopos diferentes para uma função com o mesmo nome.
- Restringir a operação a arquivos `.pf` validados e unificar a regra entre os dois pontos de entrada.

**Thumbnails**

- Aponta para `%LOCALAPPDATA%\Microsoft\Windows\Explorer`.
- Usa limpeza recursiva da pasta, não um filtro por `thumbcache*.db`.
- Pode remover `iconcache` e outros arquivos que não são thumbnails.
- Restringir por padrão aos arquivos de cache de miniaturas que a ação promete limpar; qualquer alvo adicional deve ser separado e explicitado.

**CompactOS**

- Executa `compact.exe /CompactOS:always`.
- É uma operação de compressão do Windows, não uma limpeza de arquivos.
- Está categorizada de maneira conceitualmente incorreta na página de limpeza.
- A recomendação simplificada sobre “não usar em SSDs lentos” precisa ser revista; não assumir que compactação é sempre otimização nem que SSD, isoladamente, define a decisão.
- Melhor mover para uma área de otimização/armazenamento, mostrar o estado atual e explicar o impacto antes de executar.

**Advanced Startup**

- Consulta `StartupManager` e copia um relatório para a área de transferência.
- Não limpa arquivos nem dados de privacidade.
- É diagnóstico/gerenciamento de inicialização; deve sair da categoria de limpeza.

### 3.2 Cache de navegadores — `BrowserCacheManager`

- Detecta Chrome, Edge, Firefox, Opera, Brave, Vivaldi e Internet Explorer em caminhos padrão.
- Não garante detectar perfis/caminhos personalizados.
- Chromium: registra `Cache` e `Cache\Cache_Data`; o cálculo recursivo pode contar `Cache_Data` duas vezes, inflando o tamanho exibido. Limpar `Cache` já alcança o diretório interno.
- Limpa `Service Worker\CacheStorage`, que pode guardar conteúdo offline e dados de PWAs/web apps; não é equivalente a cache HTTP descartável em todos os casos.
- Firefox: limpa `cache2` e `startupCache`.
- Preserva arquivos recentes de uma hora por meio de `CleanDirectory`.
- A detecção e a limpeza usam travas diferentes, permitindo possível concorrência entre atualização da lista e limpeza.
- Resultados podem não refletir claramente bloqueios/falhas; a UI pode apresentar sucesso parcial sem detalhar os itens não removidos.

**Direção recomendada:** deduplicar caminhos e contagem; separar cache descartável de armazenamento offline/CacheStorage; informar perfil/caminho detectado; reportar itens ignorados, bloqueados e falhos.

### 3.3 Evidências e privacidade — `EvidenceCleaner`

Foram identificadas 11 categorias selecionáveis:

1. Recent Documents
2. RunMRU
3. Typed URLs
4. UserAssist
5. BagMRU
6. Jump Lists
7. Windows Timeline
8. Clipboard History
9. Prefetch
10. Office MRU
11. Visual Studio MRU

Aspectos positivos:

- Categorias podem ser selecionadas individualmente.
- UserAssist e BagMRU possuem proteções; a bag da área de trabalho é preservada.
- A auditoria anterior corrigiu o handler para limpar apenas categorias selecionadas, em vez de executar `CleanAll()` indiscriminadamente.

Riscos e limitações:

- **Windows Timeline:** remove `ActivityCache.db` e percorre `ConnectedDevicesPlatform` excluindo todos os `*.db`. O padrão é amplo e pode atingir bancos que não pertencem ao histórico pretendido. Restringir a nomes/locais conhecidos e validar versões do Windows.
- **Office MRU:** `GetOfficeAppMRUPrefix()` retorna sempre `Word`; não diferencia Excel e outros aplicativos Office. A cobertura e o texto exibido podem ser incorretos.
- **Visual Studio MRU:** a rotina percorre subchaves dentro de `MRUList`, mas a estrutura real pode armazenar entradas como valores. A eficácia precisa ser validada em instalações/versões reais antes de afirmar que remove o histórico esperado.
- **Clipboard History:** apagar arquivos locais não garante apagar conteúdo sincronizado ou disponível na nuvem. A interface deve declarar o limite da ação.
- **Prefetch:** esta implementação remove somente `*.pf`, enquanto o botão dedicado limpa o diretório inteiro. Unificar comportamento.
- Categorias de privacidade devem descrever exatamente o escopo local e não prometer apagar rastros externos/sincronizados.

### 3.4 Aplicativos portáteis — `PortableAppScanner` e `DeepUninstaller`

- Scanner usa MFT com fallback para enumeração tradicional.
- Locais pesquisados incluem Desktop, Downloads, Documents, LocalAppData, Roaming e outros drives fixos.
- A pontuação/confiança é heurística baseada em estrutura de arquivos (executáveis, DLLs, tamanho e configuração); não prova que uma pasta é um aplicativo portátil.
- Rótulos Alta/Média/Baixa podem transmitir certeza excessiva sem mostrar por que a pasta foi classificada.
- Remoção passa por `DeepUninstaller.PerformCleanup()` com envio à Lixeira (`forceToRecycleBin: true`), verificações e backup; é preferível a exclusão direta.
- Exige seleção explícita, mas a confirmação deveria exibir o caminho exato, o conteúdo que será movido e os motivos da classificação.
- É essencialmente scanner/desinstalador, não limpeza genérica; separar visualmente de armazenamento e privacidade.

### 3.5 Monitor de instalação — `InstallMonitor`

- Usa `FileSystemWatcher` em vários diretórios e snapshot do Registro.
- Observa Created, Deleted e Renamed; não observa Changed.
- O evento `Error` do watcher não possui recuperação/log de overflow suficiente.
- Mudanças são acumuladas em `ConcurrentBag` sem limite, com risco de crescimento indefinido em sessões longas.
- Snapshot considera entradas HKLM de uninstall; compara inclusão/remoção, não alterações de valores de uma instalação já existente.
- Portanto, é um monitor parcial de arquivos e entradas de desinstalação, não um rastreador completo de instalação.
- Snapshot pode ser custoso e precisa ficar fora da UI thread.
- Documentar cobertura/limitações, limitar retenção e recuperar watchers após erro.

### 3.6 Limpador de Registro — `RegistryCleaner`

**P0 — falso positivo perigoso com MSI**

- `ScanUninstallEntries` pode interpretar `MsiExec.exe /I{GUID}` ou `/X{GUID}` como executável inexistente.
- `ExtractExePath` extrai `MsiExec.exe` sem caminho absoluto.
- `File.Exists("MsiExec.exe")` falha para o nome relativo; `IsSystemPath("MsiExec.exe")` não o reconhece como executável de sistema.
- O scanner pode classificar a entrada como problema `IsSafe=true`.
- `CanCleanIssue()` aceita itens marcados como seguros.
- `CleanSelectedIssues()` faz backup da chave e `DeleteIssue()` pode apagar a chave de desinstalação inteira.
- Consequência: um aplicativo MSI válido pode desaparecer da lista de aplicativos instalados do Windows sem ser desinstalado.
- **Bloquear MSI e comandos de sistema reconhecidos da classificação automática/segura.** Resolver executáveis por caminho do sistema/PATH e interpretar comandos de uninstall antes de avaliar ausência. Não tratar `msiexec`, `rundll32`, `regsvr32`, `cmd`, PowerShell e outros hosts como binários ausentes só por não haver caminho absoluto no comando.

Outros achados:

- `ScanComReferences` limita a varredura a 500 CLSIDs, logo o resultado pode ser incompleto.
- `CleanSelectedIssues` não revalida o valor atual da chave contra o snapshot que gerou o alerta antes de excluir; há risco de agir sobre estado obsoleto.
- Backup é exportado com `reg.exe export`, mas a UI não oferece um fluxo claro e simples de restauração.
- Menu contextual “Remover este item” pode permitir confirmar um item inseguro; a rotina final revalida `CanCleanIssue` e bloqueia, então a ação pode parecer aceita sem fazer nada.
- Algumas rotinas automáticas removem subchaves inteiras (App Paths e uninstall entries), não apenas valores isolados.
- Alguns scans são HKLM-only e não cobrem HKCU.
- MRU aparece como manual/bloqueado em parte do fluxo e pode não ter rotina efetiva de remoção.
- `IsSafe` precisa de critérios conservadores, explícitos e testáveis; não deve ser tratado como prova universal de segurança.

**Recomendação:** não expandir nem automatizar a limpeza do Registro. Corrigir primeiro o falso positivo MSI, revalidar estado antes de apagar e tornar backup/restauração compreensíveis. Avaliar se o limpador de Registro deve permanecer como ferramenta avançada, separada e desabilitada por padrão.

## 4. Problemas transversais da página

- `_isCleaning` e `_isCleanupOperation` são travas independentes e não se excluem mutuamente; operações distintas podem executar ao mesmo tempo.
- `BtnCleanRegistry` aparentemente não usa a trava central, permitindo concorrência/cliques repetidos.
- Alguns handlers chamam `CompleteTask(..., true)` mesmo após falha ou limpeza parcial.
- A Lixeira apresenta prefixo de sucesso independentemente do resultado real da API.
- `CleanDirectory` conhece itens bloqueados/erros, mas alguns handlers não convertem isso em estado parcial/falha.
- Um log único pode misturar mensagens de operações simultâneas.
- Cancelamento não é uniforme entre as rotinas.
- Falta um modelo de resultado comum: `Success`, `Partial`, `Failed`, `Cancelled`, `Skipped`, com contagens e motivos.
- A página mistura manutenção de armazenamento, privacidade, desinstalação, Registro, otimização e diagnóstico.

## 5. Priorização antes de reforma visual

| Prioridade | Achado | Ação necessária |
|---|---|---|
| P0 | MSI válido pode ser tratado como uninstall órfão seguro | Bloquear falso positivo, validar comandos e cobrir com testes puros |
| P0 | Prefetch dedicado apaga diretório inteiro | Restringir a `.pf` e unificar com EvidenceCleaner |
| P0 | Thumbnails apaga todo o diretório Explorer | Restringir a `thumbcache*.db` ou escopo comprovadamente seguro |
| P1 | Travas de operações independentes | Criar coordenação/exclusão mútua central e proteger com `try/finally` |
| P1 | Falso status de sucesso / resultados parciais | Resultado estruturado por operação e mensagens fiéis |
| P1 | Cache Chromium contado em duplicidade | Deduplicar caminhos e tamanhos |
| P1 | CacheStorage, Timeline e MRUs com escopo/eficácia incertos | Separar opções e validar alvos por versão |
| P2 | Monitor de instalação incompleto e sem limite | Tratar overflow, retenção, Changed e snapshot |
| P2 | Confiança do scanner portátil opaca | Mostrar evidências, caminho e motivos; ajustar rótulos |
| P2 | Categorias misturadas | Reorganizar depois de corrigir riscos funcionais |

## 6. Organização conceitual sugerida

Sem redesenhar ainda, separar as responsabilidades em áreas distintas:

1. **Armazenamento:** temporários, caches de navegador, shader caches, Windows Update, Lixeira e thumbnails — cada item com escopo, tamanho estimado e resultado.
2. **Privacidade:** Recent Documents, MRUs, Jump Lists, UserAssist, Timeline, Clipboard e Prefetch — seleção individual e descrição do que é local/sincronizado.
3. **Aplicativos:** scanner de portáteis e desinstalação profunda, com caminho e confirmação explícitos.
4. **Diagnóstico/monitoramento:** Install Monitor e relatório de inicialização.
5. **Avançado:** operações de Registro, se forem mantidas, com salvaguardas e restauração acessível.
6. **Otimização do Windows:** CompactOS e ações de configuração, fora de uma lista de arquivos descartáveis.

## 7. Validação e limites desta auditoria

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore`: sucesso, 0 avisos e 0 erros na validação registrada.
- `git diff --check`: sem erros; foram exibidos apenas avisos de normalização LF/CRLF em arquivos do working tree.
- `tests/page_cleanup_audit.sh` foi executado após normalizar CRLF em fluxo (`sed 's/\r$//' ... | bash`); não apontou alerta específico para `CleanupPage`, embora tenha apontado outras páginas.
- O script de auditoria de páginas não substitui revisão funcional/segurança das rotinas de limpeza.
- Não foi executada limpeza real, exclusão de Registro, remoção de aplicativo, purge ou operação destrutiva durante esta auditoria.
- Build e auditoria estática não comprovam comportamento runtime, nem que uma limpeza real é segura em todos os perfis/versões do Windows.

## 8. Comparação inicial: FluentCleaner

**Fonte consultada:** README e página principal do repositório oficial [builtbybel/FluentCleaner](https://github.com/builtbybel/FluentCleaner), consultados em 04/12/2026. Esta seção registra declarações públicas do projeto; ainda não é uma auditoria do código-fonte.

### 8.1 O que o projeto declara oferecer

- Alternativa focada em limpeza para Windows, com edição moderna WinUI 3 e edição Classic WinForms.
- As duas interfaces compartilham `FluentCleaner.Core` (`netstandard2.0`), incluindo lógica de scan/clean e parser do formato Winapp2.
- Base declarativa e legível de regras: `Winapp2.ini` (mais de 4.100 regras segundo o README), `Winsys.ini`, `Winsys2.ini` opcional e `Winapp3.ini` agressivo/desativado por padrão.
- A interface informa quais regras serão aplicadas; o README enfatiza seleção explícita e regras inspecionáveis.
- Suporte a execução automatizada `/AUTO`, seleção previamente salva e log em `%AppData%\FluentCleaner\auto.log` com timestamp, caminhos excluídos e tamanho total.
- O README lista caches, temporários, logs, dados de privacidade e sobras de aplicativos como alvos; também cita Lixeira, thumbnails, Delivery Optimization e crash dumps no `Winsys2.ini`.
- Não oferece **limpador genérico de chaves órfãs**; o autor justifica a omissão pelo risco de apagar chaves válidas e pela falta de benefício de desempenho demonstrado. Porém o motor Winapp2 pode remover valores/chaves explicitamente listados em regras, e a página Tweaks aplica/restaura ajustes do Registro com link para abrir a chave no Regedit. A distinção está detalhada em `docs/CLEANUP_FLUENTCLEANER_CODE_COMPARISON_2026-12-04.md`.
- Declara evitar exclusão ampla por curingas e focar em resíduos considerados inequívocos.
- Licença do repositório indicada como MIT.

### 8.2 Arquitetura e distribuição declaradas

- Edição moderna: .NET 10 + Windows App SDK, NativeAOT, x64/ARM64, Windows 10 1809+ e Windows 11; Store e ZIP/winget conforme README.
- Edição Classic: .NET Framework 4.8 / WinForms, portátil, com o mesmo motor Core.
- O README descreve limitações específicas da edição Store para Windows Update Cleanup, por restrições de permissões/component store.
- O projeto contém diretórios `FluentCleaner`, `FluentCleaner.Classic`, `FluentCleaner.Core`, `docs` e `tools`, além das bases INI.
- O repositório estava público, com licença MIT, e apresentava 409 commits e cerca de 8 mil stars na página consultada. Esses números são voláteis e não devem ser usados como critério técnico.

### 8.3 Hipóteses úteis para a comparação de código

1. **Motor de regras declarativo:** verificar como o parser Winapp2 representa arquivos, diretórios, Registro, condições, variáveis, exclusões e dependências.
2. **Transparência antes da limpeza:** comparar se cada regra mostra caminho, categoria, condição, tamanho e razão antes da exclusão.
3. **Segurança do escopo:** verificar canonicalização, reparse points, wildcards, variáveis de ambiente, caminhos inexistentes, symlinks, arquivos bloqueados e permissões.
4. **Separação de motores:** entender como `FluentCleaner.Core` é compartilhado entre WinUI e Classic e se a UI está isolada da lógica destrutiva.
5. **Resultados e logs:** avaliar se o log registra cada caminho, falhas, itens ignorados, tamanho e resultado real, e como o total é calculado.
6. **Regras de Windows:** comparar Winsys/Disk Cleanup handlers, Windows Update, Delivery Optimization, Lixeira, thumbnails e crash dumps com os alvos atuais do KitLugia.
7. **Privacidade e apps:** estudar cobertura Winapp2 para navegadores e aplicativos e comparar com `BrowserCacheManager`/`EvidenceCleaner`.
8. **Política de Registro:** comparar a decisão deliberada de não incluir registry cleaner com os riscos encontrados no `RegistryCleaner` do KitLugia.
9. **Automação:** analisar `/AUTO`, persistência da seleção, logs e garantias contra executar seleção obsoleta/insegura.
10. **Licença e reutilização:** MIT é permissiva, mas qualquer eventual reutilização de código ainda exige revisar arquivos, dependências, avisos de copyright e compatibilidade de licenças individualmente. A licença não significa que seja necessário copiar o projeto.

### 8.4 O que ainda não foi verificado no FluentCleaner

- Implementação real do parser Winapp2 e cobertura completa do formato.
- Algoritmo de scan, deduplicação, resolução de variáveis e cálculo de tamanho.
- Tratamento de junctions, symlinks/reparse points, hardlinks e caminhos malformados.
- Transações, rollback, backup, confirmação e comportamento diante de falha parcial.
- Concorrência, cancelamento, permissões/UAC e proteção de arquivos em uso.
- Testes automatizados, cobertura e comportamento em diferentes versões do Windows.
- Diferenças reais entre README, regras INI embarcadas e comportamento do código.

**Adendo de 04/12/2026:** os itens acima foram investigados no código baixado. Ver relatório comparativo `docs/CLEANUP_FLUENTCLEANER_CODE_COMPARISON_2026-12-04.md`. A frase anterior sobre “não limpar Registro” foi refinada: não há scanner genérico de órfãos, mas há operações declarativas `RegKey` e um catálogo Tweaks separado.

Esses pontos devem ser respondidos por leitura do código e testes controlados antes de concluir que o FluentCleaner é mais seguro ou mais completo em qualquer dimensão.

## 9. Matriz de comparação a preencher na próxima etapa

| Dimensão | KitLugia — baseline | FluentCleaner — a verificar |
|---|---|---|
| Catálogo de regras | Handlers e caminhos em serviços específicos | Parser Winapp2/Winsys e regras efetivas |
| Transparência prévia | Nem toda ação expõe caminho/escopo detalhado | UI de preview por regra e caminho |
| Segurança de paths | Há validação simples em CleanTemporaryFiles; root/reparse exigem revisão | Canonicalização, allowlist, reparse e wildcards |
| Cache de navegadores | Lista fixa de browsers; duplicidade Chromium e CacheStorage misturado | Regras Winapp2 e perfis cobertos |
| Windows Update | Limpeza de Download sem coordenação completa com Update/BITS | Winsys.ini / handlers e requisitos de elevação |
| Prefetch/thumbnails | Escopo excessivo no botão Prefetch e thumbnails | Regras exatas e filtros aplicados |
| Privacidade/MRU | 11 categorias, com alguns alvos/implementações incertos | Regras equivalentes e condições |
| Registro | Limpador heurístico de órfãos com risco P0 MSI; EvidenceCleaner também remove históricos específicos | Sem scanner genérico de órfãos; possui limpeza declarativa Winapp2 (`RegKey`) e Tweaks separados |
| Apps portáteis | Scanner heurístico + DeepUninstaller/Lixeira | Verificar se há funcionalidade equivalente |
| Monitor de instalação | FileSystemWatcher + snapshot parcial HKLM | Verificar existência/escopo |
| Concorrência/cancelamento | Travas independentes e cancelamento não uniforme | Core, cancelamento e exclusão mútua |
| Relatório/log | Alguns handlers reportam sucesso indevido | Logs por caminho/entrada e falhas reais |
| Automação | Não consolidada nesta página | `/AUTO`, seleção salva e Task Scheduler |
| Testes | Build + script de auditoria; sem runtime destrutivo | Testes e CI a inspecionar |
| Licença | Código do KitLugia | MIT declarada no repositório FluentCleaner |

## 10. Próxima sequência recomendada

1. Fazer checkout/clonar o FluentCleaner em pasta de referência separada, sem misturar com o KitLugia.
2. Ler `AGENTS.md`/instruções do projeto de referência, `README`, estrutura de `FluentCleaner.Core` e documentação do formato Winapp2.
3. Mapear o parser e as regras efetivamente executadas; não confiar apenas nos nomes das categorias da UI.
4. Criar matriz de equivalência regra-a-regra com os handlers do KitLugia, identificando cobertura ausente, escopo mais amplo e comportamento mais seguro.
5. Rodar testes em diretório temporário/sandbox com arquivos sintéticos; não testar exclusões diretamente em perfis reais do Windows.
6. Só depois decidir quais ideias arquiteturais/adaptáveis fazem sentido para o KitLugia. Preservar identidade visual, integrações e funcionalidades próprias que não tenham equivalente.

## 11. Conclusão da baseline

O KitLugia já possui mais áreas funcionais do que um limpador de armazenamento simples — privacidade, apps portáteis, monitor de instalação, Registro e diagnóstico —, mas essa amplitude aumenta a necessidade de separar responsabilidades e provar o escopo de cada operação. O FluentCleaner parece adotar uma filosofia mais estreita: catálogo declarativo, regras legíveis, seleção explícita e ausência deliberada de limpeza de Registro. A comparação mais valiosa não será contar recursos, mas avaliar **precisão das regras, segurança dos caminhos, transparência, tratamento de falhas e testabilidade**.

**Estado histórico:** baseline registrada antes da implementação. A comparação técnica foi concluída em `docs/CLEANUP_FLUENTCLEANER_CODE_COMPARISON_2026-12-04.md`; as correções posteriores estão em `docs/CLEANUP_PAGE_IMPLEMENTATION_2026-12-04.md`.

## 12. Adendo — resultado da implementação (04/12/2026)

Depois da comparação, foram aplicadas correções de escopo e segurança: Prefetch limitado a `*.pf`, thumbnails a `thumbcache*.db`, CacheStorage/PWA preservado, NVIDIA DXCache incluído, TEMP/TMP restrito a caminhos canônicos, raiz/junction bloqueada, Windows Timeline limitado a `ActivitiesCache.db`, e Registro protegido contra falso positivo MSI, remoção de chaves inteiras e alterações concorrentes do valor desde o scan.

A interface passou a separar Limpeza Padrão, caches, privacidade, CompactOS, auditoria de inicialização, apps portáteis, monitor e auditoria do Registro. Caminhos, padrões, idades e riscos estão descritos em cada seção; ações irreversíveis e limpeza do Windows Update exigem confirmação. A validação funcional/estática está no documento de implementação.

**A comparação não foi usada como autorização para importar Winapp2/Winapp3 integralmente.** As regras externas continuam pendentes de revisão de licença, origem, escopo e testes individuais antes de qualquer distribuição.
