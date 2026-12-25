# Comparacao do motor de limpeza global: KitLugia x Mem Reduct

Data: 09/12/2026  
Repositorio de referencia: `henrypp/memreduct`  
Commit analisado: `80531d8d381ac45831f178fd30ac4f286cec652d` (2026-12-06)  
Licenca do projeto de referencia: GPL-3.0

## Escopo

Analise do limpador global acionado pelo percentual de RAM, nao do RAM Limiter por processo. O codigo oficial do Mem Reduct foi clonado em diretorio temporario fora do repositorio KitLugia e inspecionado em `src/main.c` e `src/main.h`.

Fontes principais:

- https://github.com/henrypp/memreduct
- https://github.com/henrypp/memreduct/blob/master/src/main.c
- https://github.com/henrypp/memreduct/blob/master/src/main.h
- https://github.com/henrypp/memreduct/blob/master/LICENSE

## O que o Mem Reduct realmente faz

O preset padrao (`REDUCT_MASK_DEFAULT`) inclui:

1. Esvaziar Working Sets globais (`MemoryEmptyWorkingSets`).
2. Reduzir o System File Cache usando `SystemFileCacheInformationEx` (classe 81) e `MinimumWorkingSet`/`MaximumWorkingSet` no valor maximo de `SIZE_T`.
3. Gravar o Modified File Cache dos volumes montados (`_app_flushvolumecache`).
4. Purge da Standby de prioridade 0 (`MemoryPurgeLowPriorityStandbyList`).
5. Reconciliar/flush dos Registry Hives (`SystemRegistryReconciliationInformation`, classe 155).
6. Combinar paginas fisicas (`SystemCombinePhysicalMemoryInformation`, classe 130).

O automatic cleanup do Mem Reduct remove do mask a Standby List completa e a Modified Page List por padrao, justamente por serem as operacoes associadas a congelamentos. O cooldown por percentual e de 30 segundos.

## Diferencas encontradas no KitLugia antes desta alteracao

| Area | Mem Reduct (preset automatico) | KitLugia anterior |
|---|---|---|
| Working Sets | Executa | Executava |
| System File Cache | Classe 81 (Ex) | Classe 21 (legada) |
| Modified File Cache | Flush dos volumes | Opcao era gravada, mas nao era consumida pelo motor |
| Standby prioridade 0 | Executa no preset | So executava no modo Alta |
| Registry Cache | Classe 155 | Opcao era gravada, mas nao era consumida pelo motor; a pagina tambem a desabilitava |
| Combine Memory Lists | Executa | Executava |
| Standby completa | Desativada no automatico | Opcao avancada, modo Alta |
| Modified Page List | Desativada no automatico | Podia ser executada no modo Normal se marcada |
| Cooldown | 30 segundos | 30 segundos, mais backoff que podia pular 3 ciclos apos limpeza >800 ms |
| Resultado | Registra falhas nativas | O caminho automatico descartava o retorno e mostrava conclusao generica |

As diferencas mais relevantes eram a Standby de prioridade 0 presa ao modo Alta, Registry/Modified File Cache ignorados pelo motor e o backoff extra. Isso explica uma limpeza automatica menos completa mesmo com as caixas marcadas.

## Alteracoes aplicadas

### `KitLugia.Core/MemoryOptimizer.cs`

- Atualizado o System File Cache para a classe nativa 81 (`SystemFileCacheInformationEx`).
- Adicionada a reconciliacao de Registry Cache (classe 155), em Windows 8.1+.
- Adicionado flush de Modified File Cache enumerando volumes e chamando `FlushFileBuffers`; a operacao permanece controlada pela opcao avancada e roda fora da thread da UI.
- Standby de prioridade 0 agora participa do modo Normal, como no preset automatico do Mem Reduct.
- Standby completa continua restrita ao modo Alta e a opcao explicita.
- Modified Page List foi movida para o modo Bruta; continua desativada por padrao para evitar congelamentos.
- As preferencias `RegistryCache` e `ModifiedFileCache` agora sao lidas pelo motor, em vez de apenas persistidas pela interface.
- Cada chamada nativa registra NTSTATUS/Win32 e a lista de operacoes concluidas.

### `KitLugia.GUI/Pages/AdvancedRamCleanSettingsPage.xaml.cs`

- Removido o bloqueio incondicional de Registry Cache e Modified File Cache. Registry Cache continua condicionado a versao do Windows.

### `KitLugia.GUI/Services/TrayIconService.cs`

- Removido o backoff de 3 ciclos que podia atrasar limpezas posteriores mesmo com o percentual ainda acima do limite.
- Adicionado guard contra limpezas globais simultaneas; se ja houver uma em andamento, o cooldown automatico nao e consumido.
- A notificacao agora informa o retorno real do motor, o delta de memoria fisica disponivel em MB e a duracao; falhas geram aviso/log, nao sucesso silencioso.

### Testes

`tests/RamUsageHarness/Program.cs` ganhou verificacoes para o preset seguro e para os identificadores nativos 81 e 155.

## Seguranca e limites

- A limpeza global nao garante que a RAM usada caia sempre: Windows pode reutilizar paginas, e `FlushFileBuffers` grava dados pendentes em disco, nao e uma liberacao direta de RAM.
- Standby completa e Modified Page List continuam fora do modo Normal. A opcao de Modified Page List so tem efeito no modo Bruta.
- O flush de volumes pode gerar I/O; por isso e executado em background e pode ser desativado na configuracao avancada.
- A implementacao C# foi escrita no KitLugia usando as APIs/contratos do Windows e comparacao comportamental. Nenhum arquivo-fonte do Mem Reduct foi copiado para o KitLugia. A licenca GPL-3.0 do projeto de referencia foi registrada para qualquer futura portabilidade literal.
- Nenhuma publicacao, commit ou deploy foi executado.

## Auditoria adicional do restante do fluxo de RAM (09/12/2026)

O escopo foi ampliado para incluir o RAM Limiter adaptativo, a limpeza automatica por percentual e os botoes de limpeza nas paginas.

### Problemas encontrados e corrigidos

- `AdaptiveProcessMemoryController`: `Samples` mantinha para sempre amostras de PIDs transitórios enquanto ao menos uma instancia do mesmo aplicativo continuasse ativa. Agora a poda roda periodicamente: remove amostras sem atualizacao ha mais de 2 minutos e descarta estados `Applied` quando o PID terminou ou foi reciclado. Estados que nao podem ser verificados por falta de permissao sao preservados.
- `OptimizationPage`: o botao de otimizar RAM ignorava o retorno de `MemoryOptimizer.Optimize` e sempre mostrava sucesso. Agora mostra o resultado real, incluindo falha parcial.
- `TraySettingsPage`: o botao de limpeza tambem mostrava sucesso e marcava a tarefa como concluida mesmo quando o motor retornava falha. Agora propaga `Success`/`Message` para a notificacao e para o `BackgroundTaskTracker`, e registra excecoes como falha.
- `TrayIconService.AutoCleanThresholdPercent`: o slider da pagina TraySettings permitia 30–49%, mas o setter de persistencia limitava silenciosamente para 50%, fazendo o valor visual divergir do valor efetivo. O limite minimo do slider e agora 50% e a propriedade aplica o mesmo clamp tambem ao carregar valores antigos do Registro.

### Componentes verificados sem alteracao funcional

- `AggressiveMemoryCleaner` monitora o heap gerenciado do proprio KitLugia, nao a RAM fisica total. O `GC.Collect` so e solicitado quando tambem ha pressao global do GC; isso nao substitui o limpador global nem promete devolver todo o Working Set ao Windows.
- O ciclo do RAM Limiter e despachado para `Task.Run`, tem guarda contra sobreposicao, fecha handles nativos e descarta os objetos `Process` nos caminhos normais. Os modos Direto/Governador/Adaptativo continuam separados.
- A limpeza global automatica usa o modo selecionado e executa fora da thread da UI; o guard contra execucoes simultaneas e o cooldown so consumido quando a limpeza e iniciada foram preservados.
- `AdaptiveProcessMemoryController` continua sem trim ou hard limit: apenas aplica prioridade de memoria reversivel sob pressao real sinalizada pelo Windows.

### Validacao adicional

- `tests/RamLimiterBench` recebeu travas estaticas para a poda de amostras e descarte de estados de PIDs encerrados. O harness nao altera prioridades nem faz trim em processos reais.
- O teste de runtime elevado das operacoes globais continua pendente: nao foi executado flush de volumes, purge global de Working Sets/Standby ou operacao de Registry Cache nesta auditoria.

## Segunda rodada — monitoramento, persistencia e RAM Limiter (09/12/2026)

### Problemas adicionais corrigidos

- O antigo `RunSafetyProfiler` executava `MemoryOptimizer.Optimize(Leve)` no startup sempre que Auto-Limpeza estava ligada. Apesar do nome de profiler, era uma limpeza global real de Working Sets. Removida a chamada e o metodo: a auto-limpeza agora aguarda o limiar/cooldown do usuario.
- O trim Firemin legado era chamado em todo ciclo do monitor, sem depender de um limite configurado. Para processos promovidos a VIP, aplicava `MEMORY_PRIORITY_VERY_LOW` e um working-set max persistente; a condicao de restauracao comparava o WS com 70% do proprio WS amostrado, portanto nao era atingida nos casos elegiveis. Removido esse caminho de trim; `UpdateProcessProfiles` continua ativo para classificar processos usados pelo GameBoost.
- A opcao Anti-Leak dizia observar crescimento e avisar, mas na pratica fazia trim, alterava prioridade e aplicava working-set limits sem inventario/restauracao por PID. Substituida por observacao passiva: compara amostras por PID + creation time, exige crescimento sustentado (janela minima de 5 min, aumento minimo de 512 MB ou 25%, e amostras consecutivas) e alerta com cooldown. Nao altera working set nem prioridade de processos de terceiros. O aviso deixa claro que crescimento nao prova vazamento.
- O slider da pagina Otimizacao gravava apenas `TraySettings\\Threshold`, enquanto o carregamento sobrescrevia o valor pela chave `AdvancedRamClean\\AutoReductLimit`. Agora usa `SetAutoCleanThresholdPercent`, mantendo as duas chaves sincronizadas.
- O valor inicial do threshold era 80% no servico e 90% na tela/preset avancado. Alinhado o padrao novo em 90%; instalacoes antigas com `TraySettings\\Threshold` continuam preservando seu valor quando nao existe chave avancada.
- O Monitor de RAM ignorava WarningLevel/DangerLevel configurados e usava 70/90 fixos. Agora usa os mesmos niveis persistidos que colorizam o icone do tray.
- O salvamento da pagina avancada sempre mostrava sucesso mesmo quando o Registro falhava. Agora o resultado de persistencia e propagado e a UI mostra erro sem navegar em caso de falha.
- A leitura de configuracoes avancadas usava casts diretos para `int`; um valor com tipo inesperado invalidava a carga inteira. Agora cada valor tem fallback isolado e os intervalos sao normalizados.
- O proprio `MemoryOptimizer.LoadAdvancedCleaningSettings` tambem fazia uma conversao global: uma unica entrada invalida podia descartar todas as preferencias e reativar operacoes pelo preset default. Agora o Core e o Tray leem cada valor isoladamente com fallback seguro.
- Textos de Registry Cache e Modified File Cache estavam desatualizados e diziam que as opcoes nao eram suportadas. Atualizados para descrever a reconciliacao do Registro (Windows 8.1+) e o flush de volumes.
- O campo de limite do proprio Kit foi esclarecido para indicar que mede heap gerenciado .NET, nao Working Set ou Private Bytes.
- O Latency Monitor calculava a taxa global de hard faults antes de atualizar o snapshot, mas depois tentava calcular a taxa individual usando o snapshot ja atualizado; por isso a coluna por processo ficava em zero. Agora guarda delta/taxa por PID antes de substituir a amostra, usa o tempo real entre snapshots, identifica geracoes por `CreationTimeFiletime`, zera a taxa instantanea ao retomar/limpar, acumula somente deltas da sessao (nao o contador de vida do processo) e limita o historico de processos encerrados a 512 entradas.
- O RAM Limiter agora so considera prioridade aplicada quando todas as instancias acessiveis tiveram sucesso; falhas parciais mantem o estado pendente e tentam restaurar novamente. Ao ganhar foco, sair do modo Governador, ficar sem processos ou remover um limite, o codigo tenta liberar tetos/prioridades; falha na remocao deixa o limite desativado para retry em vez de descartar o registro. O cache de CPU do Governador e limpo ao trocar modo/remover/desaparecer o grupo.

### Achados estruturais ainda pendentes — importantes antes de release

Auditoria independente do RAM Limiter identificou problemas que exigem uma etapa propria de inventario/restauracao por instancia. Nesta rodada foram corrigidos a restauracao parcial, o estado residual ao perder foco, a troca de modo e a poda do cache; ainda restam:

1. A prioridade original de Direto/Governador nao e capturada: o caminho aplica VERY_LOW e restaura NORMAL. Se outro aplicativo/usuario tinha uma prioridade diferente de NORMAL, a restauracao pode sobrescreve-la.
2. `MemPriorityApplied` e `WorkingSetCeilingApplied` continuam sendo flags agregadas por nome, embora as APIs atuem por PID. Novas instancias criadas enquanto o grupo ja esta marcado como aplicado podem nao receber a mesma prioridade/teto; a flag nao descreve exatamente quais PIDs foram alterados.
3. `WorkingSetCeilingApplied` e `MemPriorityApplied` sao persistidos no JSON. Apos crash/encerramento abrupto, o estado pode sobreviver sem identidade PID+CreationTime; um processo novo com o mesmo nome pode herdar flags logicas antigas.
4. Remover um limite pode concorrer com um ciclo ja iniciado em `Task.Run`; o ciclo pode reaplicar prioridade/teto depois da restauracao e remocao da configuracao. A remocao agora mantem o limite desativado se a restauracao falhar, mas ainda nao existe gate entre ciclo e mutacao.
5. `DisposeCore` para o timer, mas nao aguarda explicitamente o ciclo RAM em andamento antes de `AdaptiveProcessMemoryController.Shutdown`. Um ciclo pode terminar aplicando estado depois da restauracao/fechamento do controlador.
6. Direto/Governador reabrem PIDs sem validar creation time em cada chamada; a janela de PID reciclado e pequena, mas merece identidade por PID + creation time como no modo Adaptativo.

**Recomendacao:** antes de publicar, concluir um estado transitorio por `(PID, CreationTimeUtcTicks)` para prioridade/teto, capturar/restaurar prioridade original apenas se o valor atual ainda for o aplicado pelo Kit, separar estado aplicado da configuracao persistida (`[JsonIgnore]`) e serializar ciclo/remocao/encerramento sem bloquear a UI.

### Pontos sem defeito comprovado

- Auditoria separada do Core nao encontrou erro demonstravel de ABI/layout nas estruturas nativas, tipos de retorno NTSTATUS, fechamento de handles/buffers, ajuste de privilegios ou enumeracao de volumes.
- `AggressiveMemoryCleaner` continua medindo heap gerenciado e agora nao tenta descartar `DataContext` de paginas invisiveis; o descarte fica sob responsabilidade do lifecycle de navegacao. O limite persistido e clampado em 80–1024 MB antes de iniciar o monitor.
- `FlushModifiedFileCache` percorre volumes montados e chama `FlushFileBuffers`; e uma operacao real de I/O, pode falhar por volume/driver/estado e deve ser validada em VM/disco de teste. O resultado e agregado como sucesso/falha, nao como RAM liberada.
- Nao foi executada limpeza real, purge de standby, flush de volumes ou alteracao de prioridade de processos durante esta rodada.

## Validacao pendente/conhecida

- `dotnet build KitLugia.GUI -c Debug --no-restore` e `-c Release --no-restore`: aprovados, 0 avisos/0 erros. A colisao preexistente de `Program.Main` foi resolvida excluindo `artifacts\**\*.cs` da compilacao WPF; os arquivos auxiliares continuam no disco.
- `dotnet run --project tests/RamUsageHarness -c Release --no-restore`: `ALL-PASS`, incluindo leitura de RAM, ABI das estruturas, preset seguro, classes nativas 81/155 e apresentacao real da memoria na UI.
- `dotnet run --project tests/RamLimiterBench -c Release --no-restore`: `OK`, incluindo travas para poda de amostras, detector passivo, sincronizacao das configuracoes e restauracao parcial de prioridade/teto.
- Teste de runtime das operacoes globais (flush de volumes, Registry Cache e purga de Working Sets/Standby) ainda nao foi executado para nao alterar a memoria/disco do ambiente sem uma sessao de validacao controlada. Validar em sessao elevada com medicao antes/depois; nao executar purge de standby completa ou Modified Page List como teste automatico.

## Estado do workspace

- Branch principal de trabalho confirmada pelo usuario: `aaa`.
- Alteracoes locais preexistentes em `KitLugia.GUI/Controls/GlobalConsole.xaml.cs` e `KitLugia.GUI/Pages/CleanupPage.xaml.cs` foram preservadas.
- Sem reset, clean, commit, push ou deploy.
