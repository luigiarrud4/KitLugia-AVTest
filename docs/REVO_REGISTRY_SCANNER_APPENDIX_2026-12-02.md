# Revo Uninstaller — apêndice técnico: scanner de Registro / Classes (2026-12-02)

## Escopo e correção de endereços

Esta passagem descompilou o fluxo de `Registry Classes` do `RevoUnin.exe` no banco IDA 9.3 já analisado em `%LOCALAPPDATA%\Temp\RevoAudit\RevoUnin.exe.i64`. É análise estática; não houve execução de desinstalação, exclusão de chaves nem alteração do Registro.

**Correção importante:** `0x14018D6C0` não é o início de uma função de scanner. O endereço pertence à função `sub_14018D510` (`0x14018D510–0x14018DA68`), uma rotina diferente que também percorre áreas de `SOFTWARE` e exclui nomes como `Classes` e `WOW6432Node` em uma de suas listas. O scanner especializado de `SOFTWARE\Classes` é `sub_14018DA70` (`0x14018DA70–0x140194B9F`). A documentação anterior que atribuía o scanner de Classes a `sub_14018D6C0` deve ser lida como corrigida por este apêndice.

Entradas observadas:
- `sub_1401843A0` chama `sub_14018DA70` no fluxo de trabalho principal e, em fallback, chama `sub_14018BB10`, `sub_14018CDE0` e `sub_14018D510`.
- `sub_140184410` também chama `sub_14018DA70` e executa fluxos adicionais de procura/normalização.
- `sub_14018DA70` orquestra roots específicos e entrega a enumeração recursiva a `sub_140182B20`.

## Motor recursivo: `sub_140182B20`

A função abre cada chave com `RegOpenKeyExW`, consulta metadados por `RegQueryInfoKeyW` e enumera:
- valores com `RegEnumValueW`;
- subchaves com `RegEnumKeyExW`.

A rotina é recursiva: ao descer para uma subchave, concatena o nome ao caminho atual e chama a si mesma com o parâmetro de profundidade decrementado. Nas chamadas gerais observadas em `sub_14018DA70`, o limite passado é 30; há chamadas especializadas com outro limite, portanto 30 não deve ser tratado como constante universal do produto. O orçamento de resultados aparece como `-1` em várias chamadas e, no worker, é decrementado quando um resultado é encontrado; nesse caso, `-1` funciona como ausência de limite prático. O worker consulta um evento de cancelamento durante a enumeração.

Os parâmetros de chamada habilitam independentemente três tipos de comparação:
1. nome de subchave (`a12`);
2. nome do valor (`a13`);
3. conteúdo do valor (`a14`).

Os resultados são encapsulados por `sub_140180BE0` e adicionados à coleção por `sub_1401A5320`. Para resultados de valor, o objeto preserva o caminho-base, caminho completo, nome do valor, tipo do Registro, bytes/dados e tamanho. Para resultados de chave, registra o caminho correspondente sem um payload de valor.

### Tipos de dados efetivamente tratados

No caminho de comparação do conteúdo, o código trata explicitamente:
- `REG_SZ` (1): compara a string;
- `REG_EXPAND_SZ` (2): chama `ExpandEnvironmentStringsW` e compara a forma expandida;
- `REG_MULTI_SZ` (7): separa os elementos com `sub_140183E70` e compara cada string individualmente.

Não foi identificado tratamento equivalente de `REG_BINARY`, `REG_DWORD` ou tipos numéricos no caminho de comparação de conteúdo desta rotina. O nome do valor é comparado separadamente e pode produzir um resultado mesmo sem comparação do conteúdo.

## Predicado de comparação: `sub_1401821A0`

O helper oferece dois modos:
- parâmetro de modo diferente de zero: `StrCmpIW`, igualdade case-insensitive da string inteira;
- modo zero: `StrStrIW`, procura substring case-insensitive. O parâmetro final opcional pode impor uma verificação de limite anterior à ocorrência (`IsCharAlphaW`), mas as chamadas examinadas do worker `sub_140182B20` passam zero nesse parâmetro.

As chamadas do scanner de Classes variam entre modo exato e substring conforme o root/passagem. Portanto, não é correto resumir todo o scanner como igualdade exata, nem como substring universal: o comportamento é escolhido por chamada.

## Exclusões: `sub_1401822A0`

O helper de exclusão também possui dois modos:
- `a4 != 0`: igualdade case-insensitive (`StrCmpIW`) do nome da subchave com a lista;
- `a4 == 0`: procura substring (`StrStrIW`) usando a entrada da lista.

Na passagem geral de `SOFTWARE\Classes`, `sub_14018DA70` prepara uma lista de exclusão com estes nomes:

`CLSID`, `Interface`, `Applications`, `TypeLib`, `AppID`, `Installer`, `Mime`, `SystemFileAssociations`, `Record`, `Media Type`, `Local Settings`, `ActivatableClasses`, `curfile`.

A ideia observável é não tratar esses ramos especializados como parte da enumeração genérica; a função contém chamadas próprias para várias dessas categorias. A presença de um nome na lista de exclusão **não prova**, por si só, que exista uma passagem específica para esse ramo. Em particular, `ActivatableClasses`, `Installer`, `SystemFileAssociations`, `Media Type` e `curfile` ainda precisam de confirmação de cobertura dedicada nesta função ou em outro worker.

## Famílias de chaves e roots observados

A descompilação contém passagens para roots em HKLM e HKCU, incluindo:

- `SOFTWARE\Classes` (passagem geral);
- `SOFTWARE\Classes\Applications`;
- `SOFTWARE\Classes\CLSID`;
- `SOFTWARE\Classes\AppID`;
- `SOFTWARE\Classes\Interface`;
- `SOFTWARE\Classes\TypeLib`;
- `SOFTWARE\Classes\Record`;
- `SOFTWARE\Classes\WOW6432Node\CLSID` e `...\Interface`;
- `SOFTWARE\WOW6432Node\Classes\CLSID`;
- `SOFTWARE\Classes\MIME\Database\Content Type` (há também lógica explícita de correlação com o valor `Content Type`);
- `SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects`;
- `...\Explorer\ControlPanel\NameSpace`;
- `...\Microsoft\Internet Explorer\Extensions`, `Explorer Bars` e `Toolbar`;
- `...\Microsoft\Windows\CurrentVersion\Shell Extensions` e `Ext`;
- `SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Shell Extensions`;
- no HKCU, `Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache`.

A lista acima reúne roots literais encontrados no corpo da função e não deve ser interpretada como inventário completo de todos os workers de Registro do Revo.

## Pós-processamento MSI: `sub_14019E5B0`

Após uma parte das passagens de Classes, `sub_14018DA70` chama `sub_14019E5B0`. Esse helper acrescenta uma camada de correlação com o Windows Installer; não é apenas mais uma busca textual genérica.

O código observado:
- obtém um identificador de produto por `sub_1401880F0`;
- consulta `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\<id>` e também monta a variante para o SID de usuário obtido do contexto;
- abre `InstallProperties` e lê o valor `LocalPackage`; normaliza strings para maiúsculas e compara a relação com um caminho `...\Installer\` derivado do contexto. Quando a condição é satisfeita, chama `sub_140186ED0`;
- lê `Patches\AllPatches` como `REG_MULTI_SZ`, separa os IDs e valida as chaves de patch correspondentes;
- verifica famílias `Installer\Products`, `Installer\Features`, `Installer\UpgradeCodes`, `Installer\Folders`, `Installer\Assemblies` e `Installer\UserData\...\Components`, incluindo áreas por usuário sob `Software\Microsoft\Installer`;
- adiciona ou marca entradas com `sub_14017E160` e `sub_14017E1C0`. Para uma das verificações de componente, o código só marca diretamente a chave quando `RegQueryInfoKeyW` reporta exatamente um valor.

`sub_14009ACD0` é um wrapper de `CRegistry`: fecha um handle anterior, chama `RegOpenKeyExW`, guarda o `LSTATUS` em `a1+24` e, se abrir com sucesso, atualiza o caminho armazenado. Não lê por si só o conteúdo do valor. `sub_14009A8A0` apenas devolve o DWORD em `a1+64`; o significado semântico desse campo não foi identificado. O reset `sub_140099D60` zera os campos de handle/estado. Portanto, o teste `sub_14009A8A0(...) == 1` observado para `OpenWithProgids` é uma condição de estado do wrapper, mas ainda não sabemos exatamente o que o valor 1 representa.
Isso demonstra que a análise de resíduos MSI não se resume ao scanner recursivo: existe uma passagem posterior que tenta relacionar produto, pacote MSI em cache, patches, features e componentes. O significado completo de cada flag/estado do objeto de resultado e a política final de exclusão continuam pendentes.

## Rotinas vizinhas que não devem ser confundidas

- `sub_140182380` é outro worker recursivo, usado por rotinas de varredura geral de `SOFTWARE` como `sub_14018BB10`; ele também enumera valores e subchaves. Não é o worker específico chamado pelo orquestrador de Classes.
- `sub_140183590` é usado pelo fluxo de `sub_14018D510` para procurar correspondências de componentes de caminho em nomes de subchaves; as chamadas examinadas passam exclusões como `Classes` e `WOW6432Node`. Não é o scanner especializado de Classes.
- `sub_140182B20` é o worker recursivo específico que aparece nas chamadas do orquestrador `sub_14018DA70`.
## O que isso explica — e o que ainda não explica

**Confirmado:** o Revo não se limita a procurar caminhos em valores de Registro. Este worker também pode procurar nomes de subchaves, nomes de valores e dados string; percorre árvores profundas, trata variáveis de ambiente e `MULTI_SZ`, aplica exclusões por nome e agrega os resultados em objetos com caminho/tipo/dados.

**Ainda em aberto:**
- a origem e a semântica exata de todas as listas em `a1 + 24`, `a1 + 344`, `a1 + 384` e demais campos do contexto;
- o critério posterior que classifica cada candidato como resíduo confirmado, provável ou falso positivo;
- a cobertura dedicada de cada nome da lista de exclusões, em especial `ActivatableClasses`;
- a relação completa entre estes resultados e a fase que decide quais chaves/valores podem ser apagados;
- a aplicação de `Uninstaller\RegExclude`: já foi encontrado um writer no menu do Registry Tree (`sub_1400948F0`, command 8696), que grava cada caminho como nome de valor com DWORD 4 e marca os descendentes com estado 4; o reader ainda não foi localizado nem ligado ao scanner.

Não se deve inferir que todo resultado da enumeração será apagado. Este apêndice documenta a geração/coleta de candidatos, não a política final de deleção.

## Modelo interno de candidatos — segunda passagem IDA (2026-12-02)

Uma nova descompilação dirigida de `sub_14017DD00`, `sub_14017D9F0`,
`sub_14017E160`, `sub_14017E1C0` e `sub_1400988B0` esclareceu como os hits
do scanner são agregados:

- `sub_14017DD00` divide o caminho em segmentos e procura/cria nós numa
  estrutura hierárquica; `sub_14017D9F0` cria os nós e inicializa a lista de
  `VSRegVal` associada.
- `sub_14017E160` recupera o nó para um caminho, escreve o argumento de
  contexto em `+32` e altera o campo de estado `+36` em casos específicos.
  Foram observadas transições `0 -> 1` sob condição de nó sem lista de valores
  e sem filho, e `2 -> 5`. Os números não têm ainda nomes semânticos.
- `sub_14017E1C0` procura valores pelo nome com `StrCmpIW` e combina os novos
  dados com os existentes. Campo `+12` do objeto `VSRegVal`: estado negativo é
  preservado; `0/1` passa a `5`; `3` passa a `2`; `2` permite atualizar tipo
  (`+24`) e bytes (`+32`). Se não existe valor, cria `VSRegVal` com estado 2,
  exceto quando o nó pai está no estado 4.
- `sub_1400988B0` inicializa o objeto `VSRegVal`, preservando nome, tipo e
  conteúdo binário, e prepara campos auxiliares. Portanto, o motor não limita
  os objetos armazenados a strings, mesmo que o matching textual do worker
  trate explicitamente apenas alguns tipos.

Estas transições demonstram uma camada de coleta, deduplicação e merge. Não
demonstram ainda a semântica dos estados nem a classificação final apresentada
na UI. Não mapear os valores numéricos para "seguro", "provável" ou
"confirmado" sem encontrar os leitores/formatadores correspondentes.

### Wrapper CRegistry e contagens

O wrapper `CRegistry` confirma que `sub_14009A4E0` chama `RegEnumKeyExW` e
`sub_14009A610` chama `RegEnumValueW`. Os getters `sub_14009A8A0` e
`sub_14009A8B0` expõem os campos `+64` e `+68`; a leitura cruzada do código
indica que são, respetivamente, contagem de subchaves e contagem de valores.
`sub_14009B520` expõe `+84`, usado como tamanho máximo dos dados. `+24` guarda
o `LSTATUS` das operações. Isto corrige a interpretação anterior que tratava
`sub_14009A8A0 == 1` como estado abstrato: no ramo `OpenWithProgids` de
`sub_14019E5B0`, a condição é exatamente uma subchave.

### Normalização das pistas de caminho

`sub_140186B60` normaliza caminhos de ficheiro antes de os usar como pistas:
remove aspas, acrescenta barra final, valida o caminho, evita duplicados e
adiciona variantes short path, com variáveis de ambiente expandidas e
desexpandidas e long path. Esta lógica pertence à preparação das pistas de
ficheiro, não ao matching de nomes/dados do Registry.

## Evidências preservadas

Os dumps usados estão em [`revo-evidence-2026-12-02`](revo-evidence-2026-12-02/), com `README.txt` e `SHA256-manifest.txt`. Os mais importantes são:
- `main_registry_classes_true_owner.txt` — função orquestradora `sub_14018DA70` completa;
- `main_registry_classes_worker.txt` — motor recursivo `sub_140182B20`;
- `main_registry_match_predicate.txt` — predicados de comparação e tratamento `REG_MULTI_SZ`;
- `main_registry_classes_entrypoints.txt` — entrypoints chamadores;
- `main_registry_classes_inputs.txt` — listas e helpers de entrada.
- `main_registry_candidate_semantics.txt` / `main_registry_candidate_model.txt` —
  merge de candidatos, estados internos, modelo hierárquico, `VSRegVal` e
  wrappers de enumeração `CRegistry`.
