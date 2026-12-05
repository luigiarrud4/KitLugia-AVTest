# AppsPage — responsividade e auditoria de resíduos recentes

**Data:** 05/12/2026  
**Escopo:** Bloatware/UWP, Programas, Portáteis, Resíduos e Logs.  
**Segurança:** auditoria somente leitura dos resíduos reais; nenhum arquivo, chave do Registro ou backup foi apagado.

## 1. Diagnóstico

### Portáteis / MFT

O scanner já era chamado por `Task.Run`; portanto, a travada não vinha de executar diretamente `PortableAppScanner.Scan` na thread WPF. O gargalo restante estava no scanner nativo:

- `rust_native/src/mft.rs` criava workers equivalentes a aproximadamente 75% dos processadores lógicos.
- Os workers e a thread que fazia leitura/merge tinham prioridade normal. O parse MFT e o tráfego de memória podiam competir com renderização e input do WPF.
- A montagem dos resultados e o refresh da lista acontecem depois do scan; não eram a causa dominante observada no teste.

### Programas

O enriquecimento incremental de datas fazia `FirstOrDefault` sobre `ProgramsCollection` para cada programa (O(n²) no total) e agendava até aproximadamente 1.100 operações individuais no Dispatcher. O carregamento de ícones também fazia uma chamada ao Dispatcher por ícone, apesar de já não usar `Items.Refresh()`.

### Resíduos e Logs

- `LoadJunkItems` lia o JSON, criava os detalhes e classificava todos os caminhos na UI thread.
- `LoadCleanupLogs` enumerava os arquivos e lia as primeiras 60 linhas de cada log na UI thread.
- A lista de Logs não declarava explicitamente virtualização/reciclagem de containers.
- Um registro antigo de um aplicativo reinstalado podia continuar oferecendo caminhos do aplicativo atual como candidatos a remoção.

## 2. Correções aplicadas

### Scanner MFT/Rust

- Limite de workers reduzido para aproximadamente 25% dos processadores lógicos, limitado a **1–3 workers**.
- A thread chamadora e cada worker usam prioridade `THREAD_PRIORITY_BELOW_NORMAL` durante o scan.
- `MftThreadPriorityGuard` restaura a prioridade original em `Drop`, inclusive nas threads reutilizadas pelo ThreadPool.
- Não foi alterado o algoritmo de detecção, filtros, regras de portáteis, formato do índice nem o fallback gerenciado.

### Programas e Bloatware

- ViewModels de Programas indexados uma vez por `RegistryPath`; datas/metadados aplicados em lotes de 16, sem busca linear por item.
- Ícones de Programas acumulados em uma fila concorrente e publicados em lotes de 32, reduzindo centenas de despachos WPF para poucas dezenas.
- Bloatware cria a `ObservableCollection` a partir do snapshot completo, em vez de emitir `CollectionChanged` para cada pacote antes de vincular a lista.

### Resíduos

- Leitura do JSON, montagem dos detalhes e classificação de segurança migradas para `Task.Run`; apenas a publicação da lista ocorre na UI.
- Refresh/filtro deixa de zerar `ItemsSource` antes de atribuir a nova coleção.
- O carregamento cruza os registros históricos com os programas atualmente instalados. Se o app foi reinstalado, todos os itens daquele registro antigo ficam `CanDelete=false`, desmarcados, e o botão de limpeza do card é desabilitado. O card exibe **APLICATIVO INSTALADO — resíduos históricos bloqueados**.
- Diretórios-pai de dados de fornecedor com múltiplas subpastas de produtos são classificados como `Uncertain`; não podem ser apagados como se pertencessem exclusivamente a um app.

### Logs

- Enumeração, `FileInfo` e leitura das primeiras 60 linhas dos logs migradas para `Task.Run`.
- A lista usa virtualização e reciclagem explícitas (`VirtualizingStackPanel.IsVirtualizing` e `VirtualizationMode=Recycling`).
- O conteúdo integral do log continua sendo lido em background quando o usuário seleciona um item.

## 3. Auditoria dos desinstalados recentes

### Watermin — 04/12/2026 22:57

O histórico registra **0 arquivos e 0 chaves removidos**. O log `cleanup_20261204_225759.log` mostra os três caminhos da pasta de instalação como `SKIPPED`, pois já não existiam quando a limpeza chegou a eles.

| Evidência | Estado atual | Classificação |
|---|---|---|
| `C:\Program Files\Rizonesoft\Watermin` | Não existe | Pasta de instalação já ausente |
| `%APPDATA%\Rizonesoft` | Existe; contém `Chromin`, `Edgemin` e `Firemin` | Contêiner compartilhado; bloqueado como `Uncertain` |
| `HKCU\SOFTWARE\Hex-Rays\IDA\History64` | Existe | Histórico do IDA, sem vínculo com Watermin; permanece incerto e desmarcado |
| `C:\Windows\Prefetch\UNINS000.EXE-591E1447.pf` | Existe | Heurístico/baixa confiança; não é selecionado automaticamente |

**Conclusão Watermin:** não há resíduo exclusivo confirmado para apagar. A pasta `Rizonesoft` não deve ser removida porque contém dados de outros produtos. A chave Hex-Rays/IDA é alheia ao Watermin. O Prefetch é apenas uma evidência heurística e continua fora da seleção automática.

### Display Driver Uninstaller (DDU) — 03/12/2026

Há três registros históricos (22:18, 22:27 e 23:01). O registro das 22:18 informa 53 arquivos removidos e backups; os dois registros seguintes removeram apenas a pasta `DDU Logs` (um arquivo de diretório por execução). O registro das 23:01 não removeu chaves do Registro.

No estado atual, o DDU **está instalado novamente**:

- `C:\Program Files\Display Driver Uninstaller` existe.
- A chave `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Display Driver Uninstaller` existe.
- A chave App Paths e as duas chaves Microsoft Tracing existem.
- Os atalhos no Menu Iniciar e na Área de Trabalho Pública existem.
- `DDU Logs` não existe atualmente; o Prefetch `UNINST.EXE-A638FDBC.pf` também não existe.

**Conclusão DDU:** os atalhos, registros e pasta de instalação são da instalação atual, não resíduos. Os registros históricos são preservados, mas agora ficam inteiramente bloqueados enquanto o DDU estiver instalado, inclusive chaves de uninstall que a classificação antiga poderia marcar como seguras.

## 4. Validação

### `AppsPageVis`

Execução real WPF com heartbeat no Dispatcher, scan de Portáteis no perfil e leitura das filas reais de Resíduos/Logs:

| Área | Resultado | Maior intervalo medido sem resposta |
|---|---:|---:|
| Bloatware/UWP | 82 itens, containers gerados em ~740 ms | — |
| Programas | 1.130 itens; 1.130/1.130 datas; 1.128/1.130 ícones | 656 ms |
| Portáteis | 66 aplicativos detectados | 206 ms |
| Resíduos | 10 registros carregados | 220 ms |
| Logs | 54 logs carregados | 300 ms |

Resultado final: **50 PASS / 1 FAIL**. A única falha é o critério auxiliar preexistente de `InstallLocation`: 908/1.130 programas (o harness exige mais de 90%). Datas, ícones, menus, scan portátil, bloqueio do DDU reinstalado, bloqueio do contêiner Rizonesoft e carregamentos de Resíduos/Logs passaram. A medição de Logs oscilou em execuções intermediárias sob carga; após agrupar a publicação de ícones e ativar virtualização explícita, a última execução mediu 300 ms.

### `PortableMftRustAudit`

- FFI Rust real: 1.058 candidatos em C: em 1,80 s; prefixos válidos e sem cancelamento.
- Fluxo público do `PortableAppScanner`: 69 resultados em 15,62 s (C: e D:), caminhos existentes, executável principal válido e sem pastas duplicadas.
- **7 PASS / 0 FAIL**.

### Build e Rust

- Build GUI + harness isolado: **0 avisos / 0 erros**.
- `cargo test --lib`: **23 passed / 0 failed / 5 ignored**.
- `cargo build --release`: sucesso; DLL atualizada usada pelo harness MFT.
- `rustfmt --check src/mft.rs`: sucesso.
- `cargo fmt --check` global ainda aponta formatação preexistente em outros módulos Rust não relacionados; esses arquivos não foram reformatados nem alterados por esta tarefa.
- `git diff --check`: sem erros de whitespace; somente avisos Git sobre normalização LF/CRLF em arquivos já modificados.

### Abas fora do fluxo principal

- `Extensões` está com `Visibility="Collapsed"`; não é uma aba acessível no fluxo normal e, portanto, não foi incluída no heartbeat de navegação. Seu botão de scan já usa `Task.Run` para `BrowserExtensionManager.ScanExtensions`, mas o fluxo de importação/exportação não foi exercitado.
- `Arquivos e Pastas` e `Registro` pertencem ao `ReviewTabs` interno do painel de revisão de Deep Uninstall, não ao `MainTabs`. Para popular essas listas seria necessário executar um deep scan/desinstalação sobre um programa real; não foi feito para evitar uma operação potencialmente destrutiva. O harness verifica as abas de navegação principais e os controles de Resíduos sem iniciar uma desinstalação.

## 5. Limites e segurança

- Nenhum resíduo real foi apagado durante esta auditoria.
- Nenhuma chave do Registro, backup ou histórico foi removido.
- A lista persistida de resíduos permanece intacta; a UI apenas bloqueia registros históricos de apps atualmente instalados e classifica contêineres compartilhados de forma conservadora.
- A validação mede o Dispatcher em harness WPF e o scanner real do perfil/volumes; não substitui a confirmação manual do usuário no app em uso diário.

## 6. Escopo padrão de Portáteis (04/12/2026)

- O seletor abre com **somente o volume do sistema (normalmente C:) marcado**. Isso inclui o perfil do usuário (Desktop, Downloads, Documentos e AppData); a raiz do volume do sistema não é varrida.
- Todos os outros discos fixos disponíveis continuam visíveis, mas começam desmarcados. O usuário pode selecionar qualquer um individualmente ou usar `Todos os discos`.
- O botão `Somente C:` continua restaurando a seleção conservadora (volume do sistema/perfil).
- `AppsPageVis`: os dois novos checks confirmam exatamente um volume marcado (o do sistema) e todos os discos adicionais desmarcados. Execução: **52 PASS / 1 falha auxiliar preexistente** (`InstallLocation`, 908/1.130). Scan real: 66 resultados, 6,4 s, maior intervalo de UI 291 ms.
