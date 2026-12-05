# DashboardPage — previews dos cards e análise de latência

Data: 05/12/2026

## 1. Prévia real das páginas ao passar o mouse (revisão)

- Após 1500 ms de hover sem movimento acima da tolerância de 3 px, a prévia real é renderizada. O timer verifica a espera em intervalos de 50 ms; sair do card cancela a contagem.
- A imagem vem da **página WPF verdadeira**: `DashboardPagePreviewRenderer` instancia a classe correspondente (por exemplo, `TweaksPage`, `CleanupPage`, `AppsPage`, `NetworkPage`), mede/organiza o visual XAML com altura ilimitada e captura o conteúdo em `RenderTargetBitmap` de 760 px de largura e até 6000 px de altura.
- O viewport permanece com 205 px de altura, mas agora contém um `ScrollViewer` vertical próprio. A roda do mouse sobre a prévia é consumida por ela, inclusive nos limites, para não deslocar o Dashboard por baixo. A barra vertical aparece automaticamente quando há conteúdo adicional; rolagem horizontal fica desativada.
- O anel de progresso foi preservado como controle reutilizável `KitLugia.GUI.Controls.HoverProgressRing`, compacto (20 × 20 px), com traço de 2 px e propriedade `Progress` normalizada entre 0 e 1. Ele não cria popup nem timer; a tela consumidora decide quando exibir e como posicionar. O Dashboard não instancia mais esse controle.
- A captura tem limite de 6000 px para impedir bitmaps desproporcionais. O cache mantém no máximo duas páginas por vez, evitando acumular dezenas de capturas grandes durante a navegação pelo Dashboard.
- A página é mantida desconectada da árvore visual do Dashboard durante a captura. Assim, seus eventos `Loaded` não disparam e os scanners/rotinas normalmente iniciados na navegação não são acionados. Depois da captura, o renderer chama `Cleanup()` quando disponível e descarta o `DataContext`.
- A página Screen foi deliberadamente excluída: seu construtor cria uma pasta de perfil e consulta o monitor. O hover não deve criar arquivos nem executar consultas de hardware. Nesse card a prévia não aparece até existir uma forma sem efeitos colaterais de montar seu visual.
- As capturas são cacheadas por título com limite FIFO de duas páginas durante a vida da DashboardPage. Timers, eventos, preview host e cache são liberados em `Cleanup()`; mover o mouse do card para a captura não fecha a prévia.
- A captura é a interface XAML real, mas é um snapshot inicial: valores que só são preenchidos no evento `Loaded` podem aparecer vazios, e não representa dados dinâmicos atualizados.
- O painel Gaming Latency deixou de expor toggles de Registro sem efeito comprovado; agora mostra o estado real do plano AC e oferece aplicar/reverter somente o ajuste suportado. O checkbox rápido foi renomeado para Core Parking AC e consulta o valor do plano.

## 2. Diagnóstico do botão de latência

O motor anterior já usava fontes reais para algumas métricas (QPC, contadores do kernel, timer e DPC/ISR), mas a fase de benchmark não era uma comparação confiável:

- Alternava quatro perfis que escreviam valores diferentes no Registro.
- ResetToDefaults() substituía valores do usuário por constantes como 20, 24 e 100, em vez de restaurar o snapshot exato.
- ApplyProfile() capturava exceções e retornava sem sinalizar falha ao benchmark; assim, um perfil podia ser pontuado mesmo sem ter sido aplicado.
- Parte dos ajustes era global, não se aplicava imediatamente ou não atuava na latência que a sonda media. Em especial, GlobalTimerResolutionRequests não é um substituto para o pedido de timer do processo do jogo.
- O relatório tratava a menor média de Sleep(1) como se fosse uma melhoria geral de input lag.

Esses caminhos antigos (SystemStateSnapshot, ResetToDefaults, ApplyProfile e o relatório de quatro perfis) foram removidos do fluxo de análise.

O painel manual também foi simplificado: os toggles de Timer Coalescing, Input Queue, Global Timer Resolution e SystemResponsiveness deixaram de prometer ganhos que não são garantidos. As chamadas legadas retornam uma explicação e não gravam essas chaves. O perfil completo e as entradas do AllTweaks agora usam somente Core Parking AC, pelo mesmo mecanismo reversível.

## 3. Novo fluxo MEDIR + AJUSTAR

1. Mede o estado atual por 8 segundos.
2. Consulta o plano ativo com PowerGetActiveScheme e o valor real de CPMinCores por PowerReadACValueIndex.
3. Só tenta ajuste quando o computador está ligado à tomada e CPMinCores AC está abaixo de 100%.
4. Salva o GUID do plano e o valor AC original em %LOCALAPPDATA%\KitLugia\gaming_latency_power_backup.json.
5. Ajusta somente CPMinCores AC para 100%, aplica o plano com PowerSetActiveScheme e confirma o valor com uma nova leitura.
6. Mede novamente por 8 segundos.
7. Mantém o ajuste apenas se:
   - média do despertar melhorar pelo menos 3%;
   - P95 não piorar mais de 3%;
   - DPC e ISR não piorarem mais de 0,25 ponto percentual quando os contadores estiverem disponíveis.
8. Se não houver ganho consistente, se a operação falhar ou se o usuário cancelar durante o teste, restaura o valor AC original. O perfil DC/bateria nunca é alterado.
9. Na reversão, compara o valor atual com o valor aplicado pelo Kit. Se o usuário ou outro software tiver alterado o plano depois, o Kit preserva a mudança externa e mantém o backup em vez de sobrescrever.

O botão de reversão do resultado, o botão geral REVERTER LATENCY e a entrada de perfil do AllTweaks consultam esse backup.

O antigo botão de reversão não escreve mais valores genéricos (como Win32PrioritySeparation=2, SystemResponsiveness=20 ou buffers=100). Ele restaura somente o snapshot exato criado pelo novo ajuste. Valores legados de versões anteriores são preservados quando não há backup exato, para não sobrescrever configurações que o Kit não sabe se pertencem ao usuário.

As APIs legadas de Timer Coalescing, Input Queue, Global Timer e SystemResponsiveness agora recusam a alteração e explicam o motivo; não escrevem os valores antigos. ApplyFullGamingLatencyProfile e os itens correspondentes do AllTweaks usam apenas Core Parking AC.

### Por que Core Parking?

CPMinCores é uma configuração real do plano de energia. A documentação da Microsoft define que 100% desabilita o algoritmo de core parking. A gravação do índice AC não entra em vigor até PowerSetActiveScheme, que também é chamado pelo Kit. Não usamos a antiga escrita em ValueMin/ValueMax da chave de metadados como se ela alterasse o plano ativo.

## 4. O que a medição significa — e o que não significa

- A sonda QPC + Sleep(1) mede o tempo de despertar de uma thread do processo. O resultado é apresentado em milissegundos e não deve ser rotulado como latência física do mouse, input lag de jogo, latência de áudio ou ping.
- DPC/ISR, spikes, hard page faults, trocas de contexto e resolução do timer vêm de fontes próprias do Windows e continuam apresentados separadamente.
- Se DPC/ISR estiverem elevados, a próxima ação correta é identificar o driver com DRIVERS ETW e corrigir/atualizar o driver ou dispositivo responsável. Não existe ajuste universal seguro que elimine DPC/ISR.
- timeBeginPeriod é uma solicitação de resolução de timer por processo desde Windows 10 versão 2004; não é correto escrever uma chave global e afirmar que isso melhora todos os jogos. O pedido do próprio processo e o estado de visibilidade/áudio do processo importam.
- O novo botão não toca no motor de áudio, não injeta timer em processos de terceiros e não altera configurações de rede.

## 5. Validação

Harness: tests/DashboardLatencyAudit

- Build do harness e dependências (incluindo GUI): **0 warnings / 0 errors**.
- O harness de latência da revisão anterior validou 29 miniaturas ilustrativas; esse resultado não valida o novo renderer de páginas reais.
- Build da GUI após a revisão para páginas reais: **0 warnings / 0 errors**.
- A captura visual do novo hover ainda precisa ser conferida no app em execução; a compilação confirma apenas a integração do código.
- A revisão de rolagem foi compilada no harness `tests/DashboardLatencyAudit`: as páginas renderizáveis produziram bitmaps entre 390 e 6000 px; 27 páginas têm conteúdo além dos 390 px iniciais. Amostra longa: `tests/out/dashboard_scroll_preview_build/dashboard_real_preview_sample.png`.
- O harness atualizado concluiu **46 PASS / 0 FAIL**. Isso valida a captura de conteúdo alto e os demais checks, mas não substitui a conferência do scroll com o mouse na janela principal do Kit.
- O hover do Dashboard agora usa apenas um timer leve de 50 ms para aguardar 1500 ms desde o último movimento acima da tolerância de 3 px. O anel foi removido do Dashboard, mas permanece disponível como controle reutilizável no Kit. Build do harness: 0 warnings / 0 errors; execução: 50 PASS / 0 FAIL.
- Consulta real do plano ativo: Bitsum Highest Performance; CPMinCores AC = **100%**; alimentação AC.
- O teste confirmou que, quando o valor já está em 100%, TryApplyAcLowLatency retorna sem gravar nem criar backup.
- Testes confirmaram que os quatro tweaks legados recusam aplicação e deixam os valores de Registro intactos; o perfil completo só reporta Core Parking AC e a reversão sem backup não altera o plano.
- Execução real de RunIntelligentBenchmarkAsync: análise concluída, estado reportado como já em 100%, sem backup ou alteração no plano.
- Medição A/B de 8 s: 4.092 amostras; média 1,95 ms; P95 2,48 ms; DPC 0,36%; ISR 0,35%. Como Core Parking já estava em 100%, não havia ajuste a testar.
- Medição independente de 3 s: 1.533 amostras; média 1,96 ms; P95 2,48 ms; DPC 0,208%; ISR 0,234%. Valores variam conforme a carga do sistema.
- Teste de segurança confirmou que a reversão não sobrescreve um valor do plano alterado externamente.
- Resultado geral: **45 PASS / 0 FAIL**.
- A amostra da página real Tweaks foi inspecionada: tests/out/dashboard_real_preview_build/dashboard_real_preview_sample.png (760 × 390 px).
- Nenhuma configuração do plano de energia foi modificada durante a validação.

## 6. Fontes oficiais

- Microsoft — [timeBeginPeriod](https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod): desde Windows 10 2004 a solicitação de resolução é por processo; aumentar resolução pode elevar consumo e atividade de agendamento.
- Microsoft — [SetProcessInformation](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-setprocessinformation): documenta ProcessPowerThrottling e PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION; o pedido de timer do processo deve ser tratado no processo-alvo, não por uma chave global genérica.
- Microsoft — [PowerReadACValueIndex](https://learn.microsoft.com/en-us/windows/win32/api/powrprof/nf-powrprof-powerreadacvalueindex): leitura do índice AC do ajuste de energia.
- Microsoft — [PowerWriteACValueIndex](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powerwriteacvalueindex) e [PowerSetActiveScheme](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersetactivescheme): escrita do índice e ativação do esquema para aplicar a mudança.
- Microsoft — [CPMinCores](https://learn.microsoft.com/en-us/windows-hardware/customize/power-settings/options-for-core-parking-cpmincores): 100% desabilita o algoritmo de core parking.
