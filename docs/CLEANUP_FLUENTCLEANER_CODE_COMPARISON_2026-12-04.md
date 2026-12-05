# KitLugia × FluentCleaner — comparação de código da limpeza e do Registro

**Data da investigação:** 04/12/2026  
**Repositório externo:** https://github.com/builtbybel/FluentCleaner  
**Checkout local:** `C:\Users\Lugia\Downloads\FluentCleaner-Source-2026-12-04`  
**Commit analisado:** `f667ab8c8667d13d5dc7ec449816bd6c33f1db00` (2026-12-03, merge #287)  
**Escopo:** leitura estática do código-fonte. Nenhum dos limpadores foi executado contra dados reais e nenhum código do FluentCleaner foi copiado para o KitLugia.

## 1. Resposta à dúvida sobre a área de Regedit

Sim, o FluentCleaner tem uma página que parece uma área de Registro, mas é importante distinguir três funções diferentes:

1. **Tweaks (ajustes do Windows):** página própria com catálogo de ajustes predefinidos. O usuário seleciona ajustes, o programa lê o estado atual do Registro e aplica/restaura valores definidos em arquivos `.ini`.
2. **Abrir no Editor do Registro:** no menu de contexto de cada ajuste há ações para copiar o caminho e abrir `regedit.exe` já posicionado na chave (`LastKey`). Isso é um atalho para o Regedit nativo, não um editor de Registro embutido.
3. **Limpeza de Registro por regras de aplicativos:** o motor Winapp2 interpreta `RegKeyN=` e remove valores ou árvores de chaves específicas quando a regra de limpeza selecionada manda fazê-lo.

O que o FluentCleaner **não** oferece é um scanner genérico que varre o Registro à procura de chaves órfãs e tenta removê-las automaticamente. O README tem uma seção explícita `registry cleaner` que justifica a omissão: risco alto e benefício de desempenho não demonstrado. Portanto, a frase “não limpa Registro” seria imprecisa; ele não faz *orphan registry cleaning*, mas manipula Registro em dois fluxos controlados e distintos.

## 2. Código-fonte baixado e estrutura

O clone oficial foi feito com `git clone --depth 1`, sem modificar o repositório do KitLugia.

Estrutura relevante:

| Caminho | Responsabilidade |
|---|---|
| `FluentCleaner.Core/` | Modelos, parser Winapp2, expansão de caminhos, detecção e limpeza Windows |
| `FluentCleaner/` | Aplicação moderna WinUI 3, UI de limpeza, Tweaks e serviços específicos |
| `FluentCleaner/Plugins/Tweaks/` | Catálogo, scanner, aplicação e interface dos ajustes de Registro |
| `FluentCleaner.Classic/` | Edição WinForms Classic e guia; o motor/parser é compartilhado por código-fonte ligado |
| `Winapp2.ini` | Regras de limpeza de aplicativos/Windows, incluindo regras `RegKeyN` |
| `Winsys.ini`, `Winsys2.ini` | Regras/integração com limpeza nativa do Windows |
| `FluentCleaner/Plugins/Tweaks/WinRules.ini` | Catálogo declarativo de ajustes do Windows |

O projeto moderno declara .NET 10, WinUI 3, NativeAOT no Release, x64/ARM64. O `.csproj` inclui fontes do `FluentCleaner.Core` como linked source; não é uma dependência binária que obrigue o Kit a adotar a interface WinUI. A edição Classic também usa o parser/motor comum, com sua própria interface.

## 3. Como funciona o motor de limpeza FluentCleaner

### 3.1 Regras declarativas

O parser `FluentCleaner.Core/Services/Winapp2Parser.cs` transforma blocos INI em `CleanerEntry`:

- `Detect`, `DetectFile` e `SpecialDetect` determinam se a entrada é relevante para o sistema.
- `FileKeyN` descreve arquivos/pastas e padrões.
- `RegKeyN` descreve chaves ou valores do Registro.
- `ExcludeKeyN` define exclusões específicas.
- `Warning`, `Default`, `VolumeCache` e outras propriedades controlam apresentação e execução.

O formato de `RegKeyN` está em `FluentCleaner.Core/Models/RegKeyEntry.cs`:

- `HKCU\Software\App|ValueName`: remove somente o valor nomeado.
- `HKCU\Software\App`: remove a árvore inteira daquela chave.

No checkout analisado, `Winapp2.ini` contém **3.678 linhas `RegKeyN=`**. Isso é uma contagem de diretivas no arquivo, não de chaves únicas nem de operações que necessariamente serão executadas em qualquer máquina. As regras só entram no plano se a entrada correspondente for detectada e selecionada.

### 3.2 Analisar e limpar são fases separadas

`FluentCleaner/Services/CleaningService.cs`:

1. `AnalyzeAsync` executa `Analyze` em background.
2. A análise expande variáveis/caminhos, percorre arquivos, aplica exclusões, ignora reparse points na recursão, deduplica caminhos de arquivos e verifica a existência de alvos de Registro.
3. A análise constrói `ScanResult` sem apagar nada.
4. `CleanAsync` consome o `ScanResult` e executa a remoção.

Aspectos positivos observados:

- Separação clara entre preview somente leitura e execução destrutiva.
- Deduplicação de arquivos por caminho (HashSet) dentro da entrada.
- Reparse points/junctions não são seguidos na enumeração recursiva.
- Exclusões globais de Registro são rechecadas antes da remoção.
- O mecanismo pode preservar subárvores excluídas mesmo quando uma regra selecionada mira uma chave pai.
- Arquivos bloqueados/inacessíveis podem ser ignorados na análise para não inflar a estimativa.
- UI de detalhes exibe caminhos concretos de arquivos e itens do Registro; permite criar exclusões pelo menu contextual.

Riscos/limitações identificados no código:

- `Analyze` captura exceções de varredura de arquivo e de Registro e continua; parte dos erros pode desaparecer sem explicação suficiente ao usuário.
- `Clean` também captura exceções por item e as ignora. A assinatura retorna `(count, bytes)`, sem relatório estruturado completo de falhas, ignorados e causas.
- Existe uma janela TOCTOU entre análise e limpeza. Para Registro, `DeleteRegistryItem` revalida a exclusão e confirma que a chave existe, mas **não revalida que o conteúdo/valor ainda é o mesmo que foi visto na análise**. Se uma chave for alterada entre as fases, a limpeza pode apagar estado mais recente.
- Quando `ValueName` é nulo, a regra remove a árvore completa via `DeleteSubKeyTree`, exceto ramos protegidos por exclusões. A regra INI precisa ser tratada como operação de alto impacto.
- Não foi encontrado backup/rollback automático do Registro no `CleaningService`.
- `FileKeys` são deduplicadas dentro de cada `CleanerEntry`; não há prova nesta inspeção de deduplicação global entre todas as entradas selecionadas.
- `TryPruneEmptyDirs` usa `Directory.GetDirectories(..., SearchOption.AllDirectories)` após limpeza; merece revisão específica de reparse/escopo antes de reutilizar.

### 3.3 Cookies e dados sensíveis de navegador

O motor tem um `CookieService` especializado. Quando há domínios protegidos, tenta a limpeza seletiva do banco em vez de apagar o arquivo inteiro; se a operação seletiva não for segura, o código evita fallback destrutivo. É uma abordagem interessante para o Kit, que hoje trata cache HTTP, CacheStorage e outros dados do navegador de forma mais agrupada.

### 3.4 Avisos e inspeção de regras

O `Warning=` das regras é apresentado como confirmação. Há também Rule Lab, que permite testar regras em modo somente leitura e ver quais caminhos/itens do Registro seriam atingidos. A interface permite abrir a fonte da regra e adicionar exclusões a partir dos resultados.

Winapp3 é opcional e explicitamente mais agressivo; a orientação do projeto é deixá-lo desativado por padrão e não selecionar tudo indiscriminadamente.

## 4. A página Tweaks: a área que parece Regedit

Arquivos principais:

- `FluentCleaner/Plugins/Tweaks/TweaksPage.xaml` e `.xaml.cs`
- `TweaksPageViewModel.cs`
- `TweakDatabase.cs`, `Tweak.cs`, `TweakRowViewModel.cs`
- `Scanner.cs`, `Applier.cs`, `RegistryService.cs`
- `WinRules.ini`

### 4.1 Modelo de funcionamento

- `TweakDatabase` lê `WinRules.ini` e outros `.ini` da pasta do plugin; uma regra posterior com o mesmo nome substitui a anterior. Assim, packs externos podem acrescentar ou sobrescrever regras sem recompilar.
- Cada seção representa um ajuste, com categoria, descrição, versão do Windows, chave necessária, grupo de alternativas, tipo do valor, valor recomendado e valor padrão para restauração.
- `Scanner` é somente leitura: compara o estado atual com o recomendado. Só ajustes recomendados ficam pré-selecionados.
- `Applier` aplica apenas os itens marcados e permite reset para o valor padrão declarado.
- Depois de escrever, o motor lê novamente e verifica se o valor esperado realmente ficou aplicado.
- Conflitos de ajustes do mesmo grupo são bloqueados.
- O programa informa necessidade de administrador e reinício do Explorer/Windows quando a regra declara isso.

O `WinRules.ini` tem **98 seções** no checkout analisado. É uma contagem de regras do catálogo, não de valores individuais: algumas regras escrevem em múltiplos valores.

### 4.2 Integração com o Regedit nativo

No menu de contexto de uma linha:

- **Copy registry path** copia os caminhos/valores da regra.
- **Open in Registry Editor** grava `HKCU\Software\Microsoft\Windows\CurrentVersion\Applets\Regedit\LastKey` e inicia `regedit.exe`.

Portanto, a tela não é um navegador/editor genérico de chaves. É um catálogo de ajustes rastreáveis, com um atalho para inspecionar a chave no Regedit do Windows.

### 4.3 Limites de segurança do Tweaks

- `RegistryService` permite escrever `DWORD`, `QWORD`, `STRING`, `EXPANDSTRING` e `BINARY`, apagar um valor (`<deletevalue>`) ou apagar uma chave inteira (`<delete>`).
- O parser valida formato/tipo antes de escrever e o Applier confirma o resultado lendo de volta.
- **Não há transação nem rollback por regra:** o comentário do `Applier` é explícito; se uma regra tiver vários valores e uma escrita falhar no meio, as escritas anteriores podem permanecer. O item é marcado como falha, mas não há restauração automática dos valores já alterados.
- `DefaultValue` vazio impede reset; a regra não pode ser restaurada por esse mecanismo.
- O nível de privilégio é inferido pelo hive (`HKLM`, `HKCR`) e por caminhos `Policies`; isso orienta a mensagem, mas não substitui o tratamento real de acesso negado.
- Packs `.ini` externos são código declarativo com capacidade de escrever/apagar Registro. Devem ser tratados como conteúdo confiável apenas quando a origem for confiável; não aceitar packs arbitrários silenciosamente.

## 5. O que o FluentCleaner deliberadamente não faz

O README possui uma seção `registry cleaner` que rejeita a ideia de um limpador genérico de órfãos. A justificativa do autor é que chaves órfãs não produzem ganho de desempenho mensurável, enquanto uma remoção incorreta pode quebrar aplicações ou o Windows.

Essa filosofia é diferente de:

- apagar uma chave de cache/histórico que uma regra Winapp2 nomeia explicitamente;
- alterar um valor de configuração por um tweak declarado e reversível;
- abrir uma chave no Regedit para inspeção manual.

Essa distinção é central para nossa comparação. A existência da página Tweaks não contradiz a ausência do *registry cleaner* genérico.

## 6. Comparação direta com o KitLugia

| Área | KitLugia atual | FluentCleaner analisado | Leitura para o Kit |
|---|---|---|---|
| Motor de limpeza | Serviços/handlers específicos em `CleanupManager`, `BrowserCacheManager`, `EvidenceCleaner` etc. | Motor dirigido por regras INI Winapp2/Winsys | Catálogo declarativo pode aumentar cobertura sem criar um handler por app |
| Preview | Algumas telas mostram totais/logs; nem todas mostram o plano exato antes de apagar | Analyze read-only e detalhes por entrada/caminho | Adotar preview explícito como etapa padrão |
| Arquivos | `CleanDirectory` recursivo; há pontos com escopo amplo (Prefetch/Explorer thumbnails) | Patterns por regra, dedup, reparse points ignorados na recursão | Aproveitar regras precisas, mas validar root/canonicalização e filtros |
| Registro de limpeza | `RegistryCleaner` faz heurística de órfãos e exclusão de chaves de uninstall; `EvidenceCleaner` limpa MRUs específicos | `RegKey` de regra remove apenas alvos explicitamente descritos; não há scanner genérico de órfãos | Não copiar a estratégia heurística de órfãos; separar limpeza de dados de app de manutenção do Registro |
| Segurança Registro | `RegistryCleaner` tem falso positivo MSI P0 e não revalida o snapshot antes de apagar | Regras explícitas e exclusões; revalida exclusões, mas não o conteúdo analisado; sem backup no motor Winapp2 | Mesmo motor declarativo precisa de proteção TOCTOU, backup/rollback e preview |
| Ajustes do Windows | Tweaks/`SystemTweaks` estão em outra área do Kit; não são a CleanupPage | Página Tweaks com `WinRules.ini`, scan, apply/reset e link para Regedit | Conceito de catálogo declarativo útil; evitar misturar com limpeza |
| Histórico/privacidade | 11 categorias em `EvidenceCleaner`, algumas com alvos/implementações incertos | Regras Winapp2 individuais, avisos e exclusões | Comparar regra por regra; não presumir que todo alvo upstream é seguro |
| Browser | `BrowserCacheManager` cobre browsers conhecidos e caminhos fixos; CacheStorage é agrupado com cache | Regras por app/perfil, cookie service com keep-list | Estudar adaptador de cookies e regras por perfil |
| Relatório | Logs e resultados heterogêneos; status parcial nem sempre fiel | Log detalhado em alguns fluxos, mas core engole várias exceções e retorna contagens simples | O Kit deve superar o Fluent em relatório estruturado de falhas/ignorados |
| Reversão | RegistryCleaner faz export de backup por item, mas UI não oferece restauração simples | Tweaks declara DefaultValue; sem rollback automático multi-valor; cleaner sem backup de Registro | Criar backup/restauração real e validar retorno antes de adotar |

## 7. Achados específicos no Kit que a comparação reforça

### 7.1 RegistryCleaner deve ser tratado como risco separado

O problema MSI já registrado na auditoria anterior continua sendo o principal bloqueador: `MsiExec.exe /I{GUID}` pode ser interpretado como executável inexistente, classificado como `IsSafe=true` e levar à remoção da chave de uninstall. O caminho não deve ser ampliado nem automatizado antes da correção e dos testes de regressão.

O FluentCleaner reforça a decisão de não tratar “chave órfã” como sinônimo de lixo. Recomenda-se manter o RegistryCleaner do Kit como auditoria/diagnóstico conservador, não como botão de “limpeza automática do Registro”.

### 7.2 EvidenceCleaner é diferente de RegistryCleaner

Limpar RecentDocs, RunMRU, TypedURLs ou UserAssist é uma ação de privacidade com alvos conhecidos, não uma varredura de chaves órfãs. Pode continuar existindo, desde que a UI descreva exatamente o histórico removido, permita seleção por categoria e não prometa apagar dados sincronizados.

### 7.3 Falhas P0 de escopo de arquivos continuam prioritárias

O código do FluentCleaner não justifica manter o comportamento atual do Kit de apagar a pasta Prefetch inteira ou todo o diretório Explorer para thumbnails. O Kit deve restringir Prefetch a `.pf` e thumbnails a nomes/arquivos validados (por exemplo `thumbcache*.db`), unificando os caminhos duplicados.

### 7.4 Resultados devem ser melhores que os dois projetos

O FluentCleaner separa Analyze/Clean, mas captura exceções em vários pontos. O Kit pode adotar a separação de fases sem copiar o tratamento silencioso de erro. Resultado ideal por item: `Deleted`, `SkippedLocked`, `SkippedProtected`, `AccessDenied`, `ChangedSincePreview`, `Failed`, com contagens e log de caminho.

## 8. Recomendações de arquitetura para o KitLugia

1. **Não incorporar um limpador genérico de Registro.** Corrigir o RegistryCleaner e mantê-lo como auditoria avançada, com confirmação explícita e backup/restauração.
2. **Separar três domínios:** limpeza de arquivos/cache; limpeza de privacidade/histórico; ajustes do Windows/Registro. A área de ajustes pode oferecer “Abrir no Regedit” por item, como o FluentCleaner.
3. **Criar um motor de regras declarativas próprio/adaptado** para arquivos e dados de aplicativos. Começar com um subconjunto Winapp2 suportado e auditável; não importar toda a base sem validação.
4. **Implementar Analyze → Review → Clean.** O preview deve mostrar cada caminho, operação (arquivo/valor/chave), tamanho quando aplicável, aviso, origem da regra e motivo da detecção.
5. **Proteger o intervalo entre preview e execução.** Revalidar o alvo exato e o estado relevante imediatamente antes de apagar. Para chaves inteiras, validar hash/valores/subchaves ou abortar se houve alteração.
6. **Adicionar backup transacional por regra.** Para Registro, exportar a chave/valores antes; para regras com vários valores, capturar estado anterior e restaurar se qualquer escrita falhar.
7. **Exclusões hierárquicas de Registro.** Se uma regra remove chave pai, preservar subchaves explicitamente excluídas e mostrar isso no preview.
8. **Erros não podem sumir.** Resultados estruturados por item e por etapa; falha parcial precisa ser visível e não receber status de sucesso total.
9. **Packs externos são dados executáveis em sentido prático.** Assinar/identificar origem, mostrar versão/hash e exigir confirmação para bases personalizadas/agressivas.
10. **Não confundir Tweaks com Regedit.** O Kit pode oferecer catálogo de ajustes declarativos com leitura do estado, aplicar/reset e deep-link ao Regedit; isso é diferente de um editor genérico e diferente do limpador de órfãos.

## 9. Limites da investigação

- Foi feita leitura estática do commit indicado; não foi executado FluentCleaner nem aplicado qualquer tweak/regra.
- Não foi feita análise dinâmica de chamadas de Registro, UAC ou comportamento em perfis/Windows diferentes.
- A contagem de `RegKeyN` é de linhas do arquivo Winapp2.ini no checkout, não de regras únicas ou operações que serão executadas.
- Não foi feita auditoria exaustiva das 4.000+ regras individualmente; qualquer regra importada para o Kit precisa de revisão de escopo, avisos e exclusões.
- Não houve build/teste do FluentCleaner nesta etapa; a análise foi de fonte e documentação.
- Nenhum arquivo-fonte do KitLugia foi alterado; este relatório e a correção do baseline são as únicas mudanças pretendidas.

## 10. Arquivos consultados

**FluentCleaner:**

- `README.md` (inclui a posição oficial sobre registry cleaner)
- `FluentCleaner/Services/CleaningService.cs`
- `FluentCleaner.Core/Services/Winapp2Parser.cs`
- `FluentCleaner.Core/Models/RegKeyEntry.cs`
- `FluentCleaner.Core/Models/ScanResult.cs`
- `FluentCleaner/Plugins/Tweaks/TweaksPage.xaml.cs`
- `FluentCleaner/Plugins/Tweaks/TweaksPageViewModel.cs`
- `FluentCleaner/Plugins/Tweaks/TweakDatabase.cs`
- `FluentCleaner/Plugins/Tweaks/RegistryService.cs`
- `FluentCleaner/Plugins/Tweaks/Scanner.cs`
- `FluentCleaner/Plugins/Tweaks/Applier.cs`
- `FluentCleaner/Plugins/Tweaks/TweakRowViewModel.cs`
- `FluentCleaner/Plugins/Tweaks/WinRules.ini`
- `FluentCleaner.Classic/HELP.md`

**KitLugia:**

- `KitLugia.GUI/Pages/CleanupPage.xaml.cs`
- `KitLugia.Core/RegistryCleaner.cs`
- `KitLugia.Core/CleanupManager.cs`
- `KitLugia.Core/BrowserCacheManager.cs`
- `KitLugia.Core/EvidenceCleaner.cs`
- `docs/CLEANUP_PAGE_AUDIT_BASELINE_2026-12-04.md`

