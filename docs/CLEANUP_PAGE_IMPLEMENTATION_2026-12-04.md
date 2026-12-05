# KitLugia — implementação segura da página de Limpeza (04/12/2026)

## Objetivo

Aplicar as melhorias seguras identificadas na auditoria da `CleanupPage` e na comparação com FluentCleaner, priorizando escopo previsível, preservação de dados e comunicação clara. A página deve dizer o que será alterado antes da ação, sem tratar manutenção, privacidade, diagnóstico e desinstalação como se fossem a mesma coisa.

## Alterações implementadas

### 1. Limpeza de arquivos e caches

- **TEMP/TMP:** `CleanTemporaryFiles` agora aceita somente os diretórios canônicos `%LOCALAPPDATA%\Temp` e `%WINDIR%\Temp`. Variáveis TEMP/TMP personalizadas fora dessa lista são ignoradas com motivo no log. Continua preservando arquivos com menos de 1 hora.
- **Raiz e junctions:** `CleanDirectory` e o limpador por padrão bloqueiam raízes de unidade e diretórios-raiz que sejam reparse point/junction. A recursão já existente continua ignorando subdiretórios reparse point.
- **Prefetch:** todos os fluxos agora removem somente `*.pf` no primeiro nível de `C:\Windows\Prefetch`. Não apagam a árvore inteira, outros arquivos ou subpastas.
- **Thumbnails:** remove somente `thumbcache*.db` no primeiro nível de `%LOCALAPPDATA%\Microsoft\Windows\Explorer`; preserva `iconcache*` e todos os demais arquivos.
- **Shaders:** adicionado `%LOCALAPPDATA%\NVIDIA\DXCache` à cobertura existente NVIDIA GLCache e AMD DxCache/GLCache. Todos preservam arquivos com menos de 1 hora.
- **Cache de navegador:** removidas entradas duplicadas `Cache\Cache_Data` (o pai já inclui os arquivos) e removido `Service Worker\CacheStorage` do conjunto padrão. Isso preserva dados offline/PWA. Cookies, senhas, favoritos e histórico continuam fora do escopo. A medição agora percorre diretórios sem seguir reparse points e com profundidade limitada.
- **Windows Timeline:** a limpeza não percorre mais todos os `*.db` de `ConnectedDevicesPlatform`; mira apenas `L.activities\ActivitiesCache.db`.
- **Word MRU:** o nome na interface agora diz explicitamente que a categoria limpa a lista do Word; não promete limpar MRU de Excel/PowerPoint.

### 2. Registro: diagnóstico conservador

- Comandos `MsiExec.exe /I{GUID}` e `/X{GUID}` são reconhecidos como Windows Installer e não tratados como executáveis de aplicativo ausentes.
- Entradas sob `HKLM\...\Uninstall` não são elegíveis para exclusão, mesmo que o scanner as classifique como suspeitas. Removê-las esconderia o aplicativo da lista do Windows sem desinstalá-lo.
- O scanner não pode remover uma chave inteira: somente valores nomeados podem ser elegíveis.
- A remoção revalida o valor lido na análise antes do backup e novamente pelo mesmo handle gravável imediatamente antes de `DeleteValue`. Se o valor mudou, a operação é cancelada.
- O backup `.reg` continua sendo criado antes da alteração.
- A interface mostra caminho + nome do valor + dados atuais; itens bloqueados são somente diagnóstico e o menu de contexto não oferece bypass manual.

### 3. Organização e explicação na interface

- Aviso inicial diferencia cache temporário, dados pessoais e ações irreversíveis.
- `LIMPEZA TOTAL` foi renomeada para **LIMPEZA PADRÃO**, com escopo explícito: temporários, downloads antigos do Windows Update e caches de shader. Não inclui navegadores, Lixeira, Prefetch, thumbnails ou histórico.
- A limpeza padrão e a limpeza isolada do Windows Update pedem confirmação com caminhos, idades e aviso para adiar quando o Windows Update estiver baixando/instalando.
- Lixeira pede confirmação de exclusão permanente; sem a janela principal/confirmador, a ação é abortada.
- Prefetch, thumbnails, TEMP/TMP, Windows Update e shaders exibem caminhos, padrões e limites em textos/tooltips.
- Cache de navegador explica que CacheStorage/PWA é preservado e que caminhos concretos podem ser consultados no tooltip de cada navegador.
- Evidências é descrita como limpeza de privacidade por categoria selecionada; descrições especificam os dados atingidos e limites de sincronização.
- Portable Apps informa que a confiança é heurística e pede conferir o caminho antes de remover.
- Monitor de instalações explica que observa eventos de arquivos e compara snapshot de `HKLM\Uninstall`; não desinstala nem limpa.
- CompactOS foi separado visualmente como **otimização, não limpeza**. A descrição não faz mais afirmações simplistas sobre SSD lento.
- Inicialização Avançada foi renomeada como auditoria somente leitura.
- Auditoria do Registro substituiu o rótulo enganoso “Limpador de Registro”.

### 4. Resultados parciais

- TEMP, Windows Update, shaders, limpeza padrão e navegador agora propagam falhas/arquivos bloqueados para o estado e a mensagem da tarefa, em vez de marcar sucesso incondicional.
- Na limpeza de TEMP, Windows Update e shaders, itens bloqueados/arquivos recentes preservados representam **conclusão parcial com avisos**, não falha da tarefa em background. Exceções reais continuam marcadas como falha.
- Prefetch e thumbnails reportam o padrão e os arquivos que não puderam ser removidos.
- Limpeza da Lixeira interpreta o HRESULT/mensagem de erro e não marca falha como sucesso.
- Auditoria/limpeza do Registro diferencia removidos de ignorados/falhas.

## Decisões de não implementação

- **Não foi importado o Winapp2.ini/Winapp3.ini completo.** A base contém milhares de regras heterogêneas, com operações em arquivos e Registro. Antes de distribuir ou adaptar regras é necessário revisar licença/atribuição e auditar individualmente escopo, exclusões, avisos e impacto. Uma importação automática seria incompatível com o pedido de aplicar somente o que é seguro.
- Winapp3 permanece fora por ser agressivo e não necessário para uma primeira implementação segura.
- Não foi criado limpador genérico de Registro órfão. O auditor do Kit foi limitado a valores nomeados, backup e revalidação; chaves inteiras e `Uninstall` ficam bloqueadas.
- Não foram adicionados limpeza de cookies, keep-list de cookies, scheduler/`/AUTO`, tarefas pós-limpeza ou editor de regras. São recursos que exigem preferências persistentes, UX de revisão, testes de perfil e controles adicionais; não são seguros para ativar por padrão sem esse desenho.
- Ainda não há um fluxo completo de preview por arquivo para todos os handlers. A interface agora mostra escopos e caminhos conhecidos; o próximo passo arquitetural, se desejado, é um analisador central `Analyze → Review → Clean` com lista real de cada arquivo e resultado por item.

## Validação

- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore -p:OutDir=out\cleanup-lock-diagnostics\`: **sucesso, 0 avisos e 0 erros**. A saída foi isolada porque a instância já aberta do KitLugia mantinha a DLL de Debug bloqueada.
- `dotnet run --project tests\CleanupSafetyAudit\CleanupSafetyAudit.csproj -c Release`: **21 PASS / 0 FAIL** (inclui MSI, Registro, escopo Prefetch/Thumbnails, bloqueio de raiz, lote de 5.000 arquivos, limite de atualizações, arquivo bloqueado por processo auxiliar, Restart Manager e `rust_native.dll`).
- `python tests\ui_style_audit.py`: **SAÍDA 0**, sem novos hex hardcoded ou títulos/subtítulos fora do padrão.
- `git diff --check`: sem erros; somente avisos preexistentes de conversão LF→CRLF em outros arquivos já modificados.
- `tests/page_cleanup_audit.sh`: nenhum alerta para `CleanupPage`; os alertas exibidos pertencem a outras páginas já existentes.
- Nenhuma limpeza real foi executada. Nenhuma chave do Registro real foi removida. O harness usa apenas fixtures em uma pasta temporária exclusiva.
- A interface foi compilada, mas não foi feita captura visual nem teste interativo de todos os fluxos nesta etapa.

### Otimização de desempenho — 04/12/2026

O log real do usuário mostrou 134.120 arquivos removidos em `%LOCALAPPDATA%\\Temp`, com cerca de 49–55 segundos de operação e atualizações de progresso a cada 250 arquivos. A análise identificou dois custos evitáveis no loop:

- `Thread.Sleep(1)` a cada 200 arquivos. No Windows, a resolução do escalonador pode fazer `Sleep(1)` durar aproximadamente um quantum (frequentemente ~15,6 ms), acumulando vários segundos em uma pasta grande. Removido: a limpeza já roda em `Task.Run`, portanto não precisa ceder a thread manualmente.
- Até uma atualização de UI a cada 250 arquivos, cada uma fazendo `AppendText` e `ScrollToBottom`. O progresso agora é limitado a uma verificação a cada 250 exclusões e só publica ao atingir 5.000 exclusões ou 1 segundo desde a última atualização.

O escopo de segurança não foi reduzido: continua verificando idade, atributos, tamanho, bloqueios e reparse points; arquivos recentes continuam preservados. A enumeração e a exclusão de cada arquivo continuam necessárias, então uma pasta com 134 mil arquivos ainda pode levar dezenas de segundos dependendo do disco/antivírus.

O harness de segurança agora cria e remove 5.000 arquivos de teste em diretório isolado: **5.000/5.000 removidos em 1,69 s e somente 3 atualizações de progresso** nesta execução. Isso valida o lote e evita regressão de flood de UI; não é uma promessa de tempo para o TEMP real.

### Diagnóstico de arquivos em uso — integração segura com ForceStop e Rust

- A limpeza captura, em contexto isolado por operação, somente caminhos de arquivos cuja exclusão retornou `ERROR_SHARING_VIOLATION`, `ERROR_LOCK_VIOLATION` ou `ERROR_USER_MAPPED_FILE`. ACL negada e erros genéricos não são apresentados como se fossem bloqueios de processo.
- A captura é limitada a 256 caminhos; o botão **Identificar processos** registra no Restart Manager até 64 arquivos existentes por consulta. O resultado é somente leitura: lista nome, PID, sessão e caminho do executável quando disponível.
- O PID é confrontado com o FILETIME de criação retornado pelo Restart Manager antes de enriquecer os dados, reduzindo risco de associar um PID reciclado a outro aplicativo.
- O diagnóstico reutiliza `SafeProcessHelper` e os exports já existentes da `rust_native.dll` (`enumerate_processes_fast` e `get_process_path_safe`) para inventário/sessão e caminhos em lote. Não foi necessário adicionar export Rust nem duplicar enumeração nativa. Se a DLL não carregar, o diagnóstico mantém o resultado do Restart Manager e usa fallback gerenciado.
- **Nenhuma rotina destrutiva do ForceStop é chamada**: não usa `Unlock`, `RmShutdown`, `KillProcess`, `NtTerminateProcess`, fechamento de handles, descarregamento de drivers ou reinício do Explorer. O usuário fecha o aplicativo normalmente e tenta a limpeza novamente.
- O harness cria um processo PowerShell auxiliar que mantém um arquivo de fixture aberto; valida captura do caminho, preservação do arquivo, identificação do PID pelo Restart Manager e enriquecimento pelo Rust quando `rust_native.dll` está disponível. O processo auxiliar é encerrado pelo próprio harness após o teste.

### Enumeração de diretórios em lote no Rust — 04/12/2026

- `Toolbox.CleanDirectory` agora tenta `NativeCleanupEnumerator` (`rust_native.dll`) para enumerar os filhos diretos e receber nome, atributos, tamanho e `FILETIME` em lote. `BrowserCacheManager` também se beneficia porque usa `CleanDirectory`.
- `BrowserCacheManager.GetDirectorySize` também usa o mesmo lote no preview de tamanho dos caches; mantém a proteção contra reparse points.
- A mudança elimina o `FileInfo` por arquivo no caminho nativo. O C# continua aplicando idade mínima, reparse-point checks, ReadOnly, exclusão, cancelamento, logs e diagnóstico de bloqueios. O Rust não remove nada.
- O buffer tem limite de 8.192 itens por diretório; diretórios maiores, DLL/export ausente ou qualquer falha voltam para a enumeração .NET original, sem listagem parcial.
- Harness comparativo sintético de 5.000 arquivos: enumeração + metadados **5,4 ms Rust vs 478,9 ms .NET** nesta execução; limpeza total **5.000/5.000 em 0,89 s**, com 2 atualizações de progresso. Preview de cache também conferiu **42/42 bytes** em árvore de fixture.
- `CleanupSafetyAudit`: **25 PASS / 0 FAIL**. Nenhuma pasta real do usuário foi limpa.
- Detalhes de ABI, testes, limites e candidatos não migrados: `docs/RUST_PORTABILITY_IMPLEMENTATION_2026-12-04.md`.

### Cache GPU parcialmente bloqueado — 05/12/2026

- O log de execução mostrou que a limpeza removeu cerca de **9,58 GB** do cache NVIDIA DirectX e mais **1,53 MB** do segundo cache NVIDIA, mas preservou 12 arquivos `.nvph` em uso pelo driver/GPU.
- A página interpretava qualquer aviso de arquivo bloqueado como `success=false` no `BackgroundTaskTracker`. Isso registrava a operação inteira como **Falhou**, embora os demais arquivos já tivessem sido removidos com sucesso.
- Corrigido: a limpeza de shaders agora termina como tarefa concluída com mensagem explícita **“Concluída com avisos”** quando há itens preservados. Exceções reais continuam no caminho `Failed`. Nenhum arquivo bloqueado é forçado, desbloqueado ou excluído.
- A mensagem final informa os MB liberados e que itens em uso/permissão foram preservados, evitando induzir novas tentativas apenas por causa dos arquivos que o driver mantém abertos.
- A mensagem `Reativada do histórico` do tracker significa que uma nova chamada reutilizou o registro anterior; não prova, por si só, que exista retry automático. No log apresentado, as reativações ocorreram após a primeira conclusão e não demonstram um loop autônomo.

## Limitações que permanecem

- A limpeza do Windows Update não coordena explicitamente os serviços `wuauserv`/BITS. Por isso exige confirmação, limita-se a arquivos com mais de 24 horas e recomenda adiar durante atualização ativa; arquivos bloqueados são ignorados.
- O preview de cache de navegador mostra tamanho estimado e caminhos dos diretórios, não uma lista completa de cada arquivo que será removido.
- Alguns métodos antigos de `EvidenceCleaner` ainda capturam exceções internamente e retornam contagens simples. A interface mostra o total, mas não há relatório estruturado completo por item para todas as categorias.
- O histórico/agendamento e as exclusões globais de FluentCleaner continuam como candidatos a uma fase posterior, depois de um motor de regras e preview auditáveis.
