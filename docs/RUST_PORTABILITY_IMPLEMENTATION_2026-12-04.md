# Migração seletiva de processamento C# para Rust — 04/12/2026

## Decisão

Foi migrada a enumeração de diretórios usada por `Toolbox.CleanDirectory` e pelo cálculo de tamanho/preview em `BrowserCacheManager`.

O Rust faz somente a enumeração Win32 em lote e devolve, por entrada, nome UTF-16, atributos, tamanho e `FILETIME` de última modificação. O C# continua sendo a autoridade para:

- validar e canonicalizar o diretório raiz;
- bloquear raiz de unidade e cadeia de reparse points;
- respeitar profundidade máxima e ignorar subdiretórios que sejam reparse points;
- aplicar idade mínima e preservar arquivos recentes;
- remover atributo ReadOnly quando necessário;
- apagar arquivos e diretórios;
- registrar arquivos bloqueados, alimentar `CleanupLockDiagnostics`, atualizar progresso e contabilizar resultados.

O Rust **não apaga arquivos**, não altera ACLs, não fecha handles e não escolhe o que pode ser removido.

## Implementação

### Rust — `rust_native/src/cleanup_scan.rs`

- Novo export `cleanup_enumerate_dir_ffi` (`extern "C"`, `#[repr(C)]`).
- Usa `FindFirstFileExW` com `FindExInfoBasic` e `FIND_FIRST_EX_LARGE_FETCH`, seguido de `FindNextFileW`.
- Uma chamada retorna todos os filhos diretos no buffer do chamador; os descendentes são visitados pelo C# em chamadas por diretório.
- Capacidade gerenciada limitada a 8.192 registros (aprox. 4,3 MiB no layout atual). Se a pasta exceder o buffer, retorna `-2` e o C# usa o enumerador .NET completo, sem aceitar uma listagem parcial.
- Erros Win32 retornam código negativo. Caminho inexistente retorna lista vazia; falha de DLL, ABI ou enumeração no wrapper ativa fallback gerenciado.
- O export envolve a operação em `catch_unwind`; nenhum panic deve atravessar a fronteira FFI.
- Não segue junctions/symlinks: a enumeração lista metadados dos filhos, e o C# continua filtrando `FileAttributes.ReparsePoint` antes de recursar.

### C# — `KitLugia.Core/NativeCleanupEnumerator.cs`

- Wrapper P/Invoke com layout explicitamente compatível com `CleanupEntryRaw`.
- Faz uma única alocação limitada por diretório, converte o lote em entradas gerenciadas e libera o buffer em `finally`.
- `DllNotFoundException`, `BadImageFormatException`, `EntryPointNotFoundException`, erros de marshalling, buffer insuficiente e demais falhas esperadas não quebram a limpeza: retornam `false` para ativar o caminho .NET.

### Integração — `KitLugia.Core/CleanupManager.cs`

- `CleanDirectory` tenta primeiro o enumerador Rust para cada diretório.
- `BrowserCacheManager.GetDirectorySize` também tenta o mesmo enumerador para o preview de tamanho dos caches; continua ignorando reparse points e usando o fallback .NET quando necessário.
- A política de limpeza e as chamadas `File.Delete` / `Directory.Delete` continuam no C#.
- O caminho .NET anterior foi mantido como fallback integral.
- `CleanFilesByPattern` não foi migrado: são diretórios planos e restritos a padrões conhecidos, sem evidência de que uma segunda camada FFI traria ganho relevante.

## Medições e validação

Harness: `tests/CleanupSafetyAudit/Program.cs`.

- Enumeração Rust de um diretório de fixture: confirmou nome, tamanho, atributos de diretório e contagem.
- Preview de cache: a soma de arquivos em árvore com subpasta bateu exatamente com o total esperado (**42/42 bytes** na fixture).
- Diretório plano com 5.000 arquivos: Rust retornou 5.000/5.000 entradas sem fallback. Na execução final, a coleta de metadados levou **5,4 ms no Rust** contra **478,9 ms no percurso .NET de referência** (`Directory.EnumerateFiles` + `FileInfo` para atributos, tamanho e data). É uma medição sintética pontual, não uma promessa para qualquer disco ou antivírus.
- `CleanDirectory` removeu **5.000/5.000 arquivos em 0,89 s**, com 2 atualizações de progresso.
- O teste de arquivo bloqueado continuou preservando o arquivo e identificando o processo pelo Restart Manager/Rust.
- Resultado completo do `CleanupSafetyAudit`: **25 PASS / 0 FAIL**.
- `cargo test --lib`: **20 passed / 0 failed / 5 ignored** (testes ignorados exigem acesso ao volume MFT real ou diagnóstico elevado).
- `cargo build --release`: sucesso; o linker emitiu apenas a mensagem informativa de criação dos arquivos `.lib`/`.exp`.
- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj --no-restore`: sucesso, **0 avisos / 0 erros** (saída isolada em Downloads para não colocar fontes geradas dentro das pastas de projeto).
- `git diff --check`: sem erros; somente avisos de normalização LF/CRLF em arquivos preexistentes modificados.
- Nenhuma limpeza real em `%TEMP%`, cache de navegador ou pasta do Windows foi executada.

## Por que outros candidatos não foram migrados nesta etapa

### `PortableAppScanner.cs` / `NativeMft.cs`

O trabalho mais pesado — leitura do `$MFT`, parsing NTFS, índice persistente e agregação de tamanhos — já está em Rust (`mft.rs` e `mft_index.rs`). O C# monta `MftIndex` e faz a análise heurística dos candidatos. Mover essa análise corretamente exigiria uma API que opere diretamente sobre `VolumeData`/índice persistente dentro do Rust e retorne apenas os candidatos; serializar o índice gerenciado de volta para Rust duplicaria centenas de MiB e poderia piorar o pico de memória. Não foi feita uma segunda leitura MFT nem uma cópia adicional do índice. É um bom candidato para uma refatoração arquitetural dedicada, não para um port superficial.

### Gerenciador de Tarefas

O snapshot básico de processos já usa `task_scan.rs` (`NtQuerySystemInformation`) em uma chamada em lote. Métricas adicionais dependem de APIs distintas e não há benchmark atual mostrando que mover os consumidores C# para Rust compense o custo de marshalling. Mantido como está.

### `DeepUninstaller.cs` e Registro

O scanner nativo do Registro já existe (`reg_scan_ffi`). As decisões de elegibilidade, revalidação de identidade/caminho, backup e exclusão devem continuar no C#. Uma migração adicional só é indicada para uma subrotina de busca de arquivos depois de profiling e comparação de falsos positivos.

### Regex, glob, hashing, Storage/ETW e UI

- Não migrar Regex/Glob sem nova medição: os benchmarks locais já mostraram o .NET mais rápido em operações pequenas/cacheadas.
- SHA-256 já tem implementação Rust consumida pelo C#; leitura do disco tende a ser o limitador.
- StorageDiagnostics depende de ETW, contadores e APIs do Windows; a linguagem não elimina o custo dessas fontes.
- XAML, code-behind, ciclo de vida, coordenação de estado e decisões de manutenção permanecem em C#.

## Migração do PortableAppScanner — 04/12/2026

### Arquitetura

O gargalo arquitetural era `NativeMft.ScanAllVolumes` materializar no C# o blob MFT inteiro (`MftEntry[]`, `Starts`, `RecToIdx` e `MftNameBlob`) para depois `PortableAppScanner.AnalyzeFolderMft` percorrer a mesma árvore. O Rust já tinha `VolumeData` e o índice persistente, então a travessia foi movida para o mesmo lado do índice.

- `load_or_scan_volume_data_at` agora é a fonte compartilhada do `VolumeData`: verifica USN/índice persistente e, quando necessário, faz o scan completo e atualiza o índice. `mft_scan_index_ffi` continua usando esse helper e mantendo o contrato anterior.
- Novo export `mft_portable_candidates_ffi` no `mft_index.rs`: recebe volume, prefixos, nomes excluídos e flag atômica de cancelamento; consulta os filhos via CSR e faz a DFS MFT dentro do Rust.
- O resultado FFI é um bloco próprio com registros fixos + pool UTF-16 compacto + status por prefixo. `mft_portable_candidates_free_ffi` libera todos os buffers no mesmo allocator Rust.
- Cada resumo contém prefixo, nome da pasta, caminho relativo do EXE principal, contagens de EXE/DLL/arquivos, bytes, FILETIME e flags de uninstaller/config. O índice MFT e o pool original de nomes nunca são copiados para o heap C#.
- A regra de confiança (`BuildPortableEntry`), filtro final de caminhos instalados, deduplicação, ordenação e modelo exibido pela UI continuam no C#.
- A lista de nomes excluídos e de subárvores é enviada do próprio `PortableAppScanner`; não há segunda lista hardcoded de exclusões no Rust.

### Segurança e fallback

- O Rust só lê a MFT/índice e enumera metadados; não altera arquivos nem Registro.
- A ABI usa contagens/offsets explícitos e valida limites no wrapper C# (até 1 milhão de candidatos e 64M unidades UTF-16); offsets inválidos provocam fallback.
- O resultado é sempre liberado pelo export Rust em `finally` no C#.
- O cancelamento C# escreve em um `AtomicI32` compartilhado; a DFS verifica a flag por candidato e por diretório e devolve os resultados parciais já calculados.
- DLL/export ausente, volume não NTFS, acesso bruto negado, índice/resultado inválido ou erro nativo retornam ao caminho anterior: `TryScanVolume` + `AnalyzeFolderMft`; se o volume falhar, `CollectClassicCandidates` + `AnalyzeFolder`.
- O fallback por volume foi mantido, em vez de exigir que todos os volumes usem a nova exportação. Isso preserva discos removíveis, volumes não NTFS e DLLs antigas.
- Para um EXE não-instalador de tamanho zero, o relativo vazio continua virando `FolderPath` no campo `MainExecutable`, igual ao comportamento MFT C# anterior.

### Testes

Harness permanente: `tests/PortableMftRustAudit/`.

- Testes unitários Rust cobrem resumo de candidato, maior EXE, `exeTopCount`, DLLs, contagem/bytes, subárvores excluídas, hidden/system, FILETIME, config, prefixos ausentes, cancelamento e layout da ABI.
- Execução real no host: a FFI Rust analisou **1.054 candidatos** para Downloads/Desktop/Documents em C:, com prefixos `1,1,1`; chamada com índice aquecido em **1,51 s**.
- Fluxo público `PortableAppScanner.Scan` percorreu os locais de perfil e os volumes fixos C: e D:, usando Rust nos dois volumes; encontrou **69 aplicativos em 16,13 s**, sem duplicatas, com pastas e caminhos principais absolutos. Esse tempo inclui leitura MFT dos volumes nesta execução, não é benchmark isolado de CPU.
- `PortableMftRustAudit`: **7 PASS / 0 FAIL**, incluindo cancelamento prévio, ABI/offsets, status de prefixo e fluxo público.
- `cargo test --lib`: **23 passed / 0 failed / 5 ignored**. Os ignorados exigem volume bruto/elevação e não foram executados como parte dessa bateria.
- `cargo build --release`: sucesso (mensagem do linker ao gerar `.lib`/`.exp`).
- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj --no-restore`: sucesso, **0 avisos / 0 erros**.
- `rustfmt --edition 2024 --check src/mft_index.rs`: sucesso; `git diff --check`: sem erros (apenas avisos preexistentes de LF/CRLF em outros arquivos).
- O teste real foi somente leitura; nenhum aplicativo, arquivo, Registro ou índice foi removido. O scanner ainda pode atualizar seu arquivo `.klmft` persistente, conforme o comportamento já existente.

### Limites conhecidos

- O pico de RAM não foi medido com profiler nesta sessão. A redução estrutural é clara — não se criam mais `MftEntry[]`, `Starts[]`, `RecToIdx[]` nem `MftNameBlob` no C# no caminho preferencial — mas não atribuir um número de MB sem medição.
- A primeira leitura MFT fria continua sendo o custo dominante; a migração elimina a cópia/parse gerenciado e a segunda travessia, não a leitura física do `$MFT`.
- A confiança e o filtro de programas instalados continuam deliberadamente no C# para manter uma única fonte de regras de produto.
