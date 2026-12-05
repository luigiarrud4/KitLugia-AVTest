# AppsPage — completude das datas de instalação (05/12/2026)

## Problema

Na aba **Programas (Registry)**, parte dos itens permanecia com `-` mesmo depois de a
lista e os ícones parecerem carregados. O scan rápido lê o Registro, mas a descoberta
de caminhos e datas que dependem do disco acontecia em uma tarefa *fire-and-forget*.
Assim, o estado visual de carregamento podia terminar antes do enriquecimento.

## Correções

- O `ProgramViewModel` agora carrega também a origem da data e recebe essa origem ao
  concluir o enriquecimento assíncrono.
- A descoberta de caminho tenta recuperar também `InstallLocation` preenchido, mas
  inexistente; um caminho obsoleto não bloqueia mais a busca nas raízes comuns.
- A data segue esta ordem: valor `InstallDate`/`Date` declarado pelo instalador;
  criação da pasta de instalação; criação do executável representativo; por último,
  última escrita da chave de desinstalação do Registro.
- A última escrita da chave é obtida por `RegQueryInfoKeyW` e é explicitamente
  identificada na interface como **APROX.** (pode refletir atualização ou reparo).
  Datas inferidas da pasta e do executável são identificadas como **PASTA** e
  **ARQUIVO**; datas declaradas pelo instalador como **INSTALADO**.
- A lista e os ícones não aguardam o enriquecimento das datas. Cada programa que
  começa sem data mostra seu próprio spinner na coluna de metadados; quando seu
  enriquecimento termina, o spinner daquela linha desaparece e a data (ou `-`, se
  nenhuma fonte existir) é exibida. A lista permanece interativa durante a fase.
- A ordenação cronológica é reaplicada quando todas as datas terminam de ser
  enriquecidas, evitando reconstruções repetidas da lista enquanto os itens chegam.

## Revisão da regressão e melhoria (04/12/2026)

- A regressão visual estava no fluxo incremental: `ApplyProgramMetadata` atualizava
  `InstallDate` no ViewModel e desligava `InstallDateLoading`, mas `SortMeta` (o texto
  efetivamente ligado ao XAML) só era recalculado no fim de todos os programas. Assim,
  o spinner podia sumir sem a data aparecer até a conclusão da varredura inteira.
- Agora cada item enriquecido chama `UpdateProgramMetaForItem` no Dispatcher antes
  de desligar seu spinner. A data passa a aparecer imediatamente, sem reconstruir a
  coleção e sem esperar os outros aplicativos.
- Para produtos MSI cujo valor não veio preenchido na chave de desinstalação, o Core
  consulta `MsiGetProductInfoW(ProductCode, "InstallDate")` diretamente. O GUID vem
  do `UninstallString` ou do nome da chave já identificada no scan. A origem aparece
  como **MSI** e o tooltip esclarece que o Windows Installer pode atualizar essa data
  quando o produto recebe patch ou reparo.
- A ordem permanece: `InstallDate`/`Date` do registro; consulta MSI se aplicável;
  criação da pasta; criação do executável; última escrita da chave como aproximação.

## Resultado final e fluxo recomendado (04/12/2026)

O fluxo foi mantido deliberadamente dividido em duas fases para priorizar a
responsividade da página:

1. **Scan inicial:** enumera as entradas já identificadas no Registro e monta a
   lista sem aguardar operações de disco, consulta MSI ou leitura de executáveis.
2. **Enriquecimento em background:** resolve caminhos e datas por aplicativo. A
   conclusão de um item atualiza somente seu ViewModel/metadata no Dispatcher;
   `UpdateProgramMetaForItem` recalcula `SortMeta` e, em seguida, `InstallDateLoading`
   é desligado. Os demais itens continuam carregando independentemente.
3. **Ordenação:** quando o enriquecimento termina, a ordenação cronológica pode ser
   atualizada uma única vez, evitando reconstruir a coleção a cada resultado.

Esse desenho evita que a descoberta das datas bloqueie a primeira apresentação da
lista. O indicador pertence à linha que ainda está sendo consultada, não à página
inteira. A data aparece assim que o respectivo item termina, sem esperar o restante.

### Consulta MSI

- `GetMsiProductCode` reaproveita o ProductCode que já está presente no
  `UninstallString` (`/X{GUID}` ou `/I{GUID}`) ou no nome da chave identificada.
- `TryResolveMsiInstallDate` consulta `MsiGetProductInfoW` com a propriedade
  `InstallDate`, valida o formato `yyyyMMdd` e rejeita datas fora do intervalo
  plausível antes de preencher `InstallDate` e marcar a origem `msi`.
- A consulta é feita apenas quando a entrada ainda não tem data; não substitui uma
  data já fornecida pelo próprio registro do desinstalador.
- O caminho MSI e o caminho de metadados permanecem independentes: a obtenção de
  `InstallLocation` não deve impedir a tentativa de obter a data do executável quando
  uma data ainda estiver ausente.

### Resultados medidos na validação mais recente

- `AppsScanCheck` encontrou **1.131** programas; no scan rápido, 968 já tinham uma
  data publicada pelo Registro. Após o enriquecimento completo, **1.131/1.131** tinham
  uma data parseável pela UI e não houve nenhum item sem data no inventário testado.
- O teste identificou **423 entradas MSI**. A resolução de caminhos MSI elevou os
  itens com localização conhecida de 398 para 409 na amostra/fase verificada; esse
  número mede caminhos, não datas, e não deve ser confundido com cobertura de datas.
- A execução completa do `AppsScanCheck` terminou com `SAIDA: 0 (all checks passed)`.
- Build GUI isolado em `OutDir` temporário: **0 avisos e 0 erros**. `git diff --check`
  sem erros; os avisos exibidos foram somente conversões LF/CRLF em arquivos
  preexistentes.
- `AppsPageVis` mediu a lista com 1.131 itens em 254 ms, 1.131/1.131 datas e ícones,
  e maior intervalo da UI thread de 657 ms (limite do harness: 1.500 ms). O resultado
  18/19 decorreu exclusivamente do critério auxiliar de `InstallLocation` não vazio
  (909/1.131), não de uma falha na exibição de datas.

### Cuidados para alterações futuras

- Não voltar a aguardar `EnrichProgramsMetadataAsync` antes de exibir a lista.
- Não desligar `InstallDateLoading` antes de atualizar `SortMeta`; o XAML exibe
  `SortMeta`, não apenas o campo bruto `InstallDate`.
- Não recalcular/reordenar toda a coleção a cada item concluído. Atualizar o item e
  fazer a ordenação final uma vez, quando necessário.
- Não usar `LastWriteTime` da chave de desinstalação como se fosse data oficial de
  instalação. Manter a origem da data e a explicação no tooltip.
- Não fazer uma segunda enumeração geral do Registro para obter datas: a entrada já
  identificada contém o GUID e os metadados necessários para a consulta específica.
- Não portar essa lógica para Rust sem medição que mostre gargalo de CPU gerenciada;
  o trabalho é dominado por APIs do Windows e I/O, e a página já mantém o scan
  responsivo com enriquecimento assíncrono.

## Validação

Executado `tests/AppsScanCheck` na máquina de desenvolvimento:

- 1.131 programas encontrados; leitura inicial do Registro em 80 ms.
- Após enriquecimento de todos os itens: **0 sem data**, 0 datas não parseáveis
  pelo parser da UI.
- Exemplos da própria lista: DDU, RustDesk, LM Studio, RiseupVPN, LDPlayer, Razer
  Synapse, Roblox Player/Studio e Ubisoft Connect exibiram data formatável.
- Harness: `SAIDA: 0 (all checks passed)`.
- Build GUI em diretório temporário isolado: sucesso, 0 avisos e 0 erros.
- Segunda validação após a mudança do indicador por linha: build GUI isolado com
  sucesso, 0 avisos e 0 erros; `AppsScanCheck` repetido com 1.131/1.131 datas e
  `SAIDA: 0 (all checks passed)`.
- `AppsPageVis` executado em janela WPF real fora da tela: lista com 1.131 itens em
  254 ms; 1.131/1.131 datas e ícones; maior intervalo medido na UI thread = 657 ms
  (limite do teste: 1.500 ms). O harness terminou 18/19: falhou apenas a regra
  auxiliar que exige 90% de `InstallLocation` não vazio (909/1.131). Essa contagem
  não verifica se o caminho existe; a rotina agora limpa caminhos obsoletos/inválidos
  em vez de tratá-los como localização válida. Nenhuma falha de data, ícone,
  renderização ou congelamento foi observada.
- Build Debug padrão não conseguiu substituir a DLL porque o Visual Studio e o
  KitLugia em execução mantinham `KitLugia.Core.dll` aberto; nenhum processo foi
  encerrado. `git diff --check` executado sem erros (somente avisos preexistentes
  de conversão LF/CRLF em outros arquivos).

Revalidação após a correção incremental e consulta MSI:

- `AppsScanCheck`: 1.131 programas; após o pipeline completo, 1.131/1.131 tinham
  data parseável pelo parser da UI.
- Build GUI isolado em `OutDir` temporário: 0 avisos e 0 erros.
- `git diff --check`: sem erros; somente avisos de conversão LF/CRLF em arquivos
  preexistentes.

## Limite semântico

Não existe uma data universal e confiável para todos os instaladores. A data do
instalador é preferida; timestamps de pasta/arquivo são estimativas e a última
escrita da chave é apenas aproximação. A interface agora informa a origem para
não apresentar estimativas como datas oficiais.

## Auditoria Rust na AppsPage

Rust **não está em todo o fluxo** desta página — e nem todas as partes ganhariam
algo ao serem portadas:

| Área | Implementação atual | Avaliação |
|---|---|---|
| Programas (Registry): enumerar chaves/valores | C# `Microsoft.Win32.Registry` | Manter em C#: é I/O do Registro e integração direta com APIs .NET/Windows; portar não elimina as chamadas nativas. |
| Datas, caminhos, versão e fabricante | C# `File/Directory`, `FileVersionInfo`, MSI e `RegQueryInfoKeyW` | Manter em C#: o custo é I/O e APIs do Windows, não processamento gerenciado pesado. |
| Ícones dos programas | WPF/Shell APIs em C# | Manter em C#: integração com `ImageSource`/WPF e shell; Rust não substitui essa camada. |
| Detecção de portáteis | Rust prioritário via `mft_portable_candidates_ffi` | Já usa Rust para percorrer o índice MFT e gerar resumos; fallback C# permanece para compatibilidade/volumes não resolvidos. |
| Medição de tamanho das pastas | Rust via `mft_folder_sizes_ffi` | Já agrega tamanhos diretamente no Rust sem materializar o MFT inteiro no heap C#; fallback clássico .NET se indisponível. |
| Bloatware/UWP, resíduos, ações de desinstalação e UI | C#/.NET/WPF | Adequado manter em C#: APIs de plataforma, estado visual e operações administrativas. |

**Conclusão:** os trechos realmente pesados de MFT já usam Rust nos dois pontos de
maior benefício (scanner de portáteis e soma de tamanhos). O carregamento do
Registro e a descoberta das datas não justificam uma migração Rust por si só;
seria apenas reimplementar chamadas de Windows em outra linguagem, adicionando
FFI e manutenção sem evidência de ganho. A DLL `rust_native.dll` existe em
`rust_native/target/release` e é incluída pelo projeto GUI quando presente.
