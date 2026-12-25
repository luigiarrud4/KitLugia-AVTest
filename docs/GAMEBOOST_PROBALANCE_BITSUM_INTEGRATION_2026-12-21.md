# GameBoostPro — ProBalance por motor e plano Bitsum

## Auditoria do comportamento anterior

- O GameBoost tem cinco motores fixos: Automático, V1, V2, V3 e V4, além dos perfis personalizados.
- O Automático chamava seu ProBalance adaptativo sem respeitar o checkbox global.
- V2 e V3 aplicavam o ProBalance diretamente durante o boost, mesmo quando o checkbox global estava desligado. O timer também podia aplicá-lo conforme o estado global.
- V1 não tinha caminho de ProBalance e V4 também não o executava.
- Os perfis personalizados já possuíam `ProBalance` e limiar próprios, salvos no perfil.
- O Kit já possuía `Toolbox.ImportAndActivateBitsumPlan()` e o recurso `BitsumHighestPerformance.pow`, usados pela página de Energia. O GameBoost não os chamava durante sua ativação.

## Implementação

- A opção da página agora representa o ProBalance do motor selecionado. O estado e a preferência são independentes para cada motor e são salvos no Registro do usuário.
- Valores iniciais preservam o comportamento histórico dos motores que já aplicavam ProBalance: Automático ligado, V2 ligado e V3 ligado. V1 e V4 começam desligados. O usuário pode alterar cada preferência separadamente.
- O Automático mantém seu algoritmo adaptativo e seu gate de carga. V1 e V2 usam limiar de 8%; V3 mantém 3%; V4 usa 8%. Perfis personalizados mantêm seu limiar individual.
- A aplicação foi centralizada no dispatcher de ProBalance. Os caminhos diretos de V2/V3 deixaram de ignorar o estado da opção. Desligar a opção restaura os processos contidos, inclusive os geridos pelo Automático.
- Ao trocar de motor, a página atualiza o checkbox para a preferência daquele motor. Ao sair de um perfil personalizado para um motor fixo, o serviço limpa primeiro a configuração personalizada. O checkbox também atualiza e grava `ProBalanceEnabled` no perfil personalizado selecionado.

## Plano de energia

- Ao inicializar o GameBoost, inclusive pelo Tray e durante a inicialização do Kit com a opção já ligada, o serviço importa/ativa `Bitsum Highest Performance`.
- Antes da troca, o GUID do plano ativo é guardado em `HKCU\Software\KitLugia\TraySettings`.
- Ao desativar o GameBoost, o plano anterior é restaurado somente se o Bitsum continuar ativo. Se o usuário trocar manualmente de plano enquanto o GameBoost estiver ligado, essa escolha é preservada.
- Se a restauração falhar, o GUID anterior permanece salvo para nova tentativa no próximo arranque. Se o Kit iniciar com GameBoost desligado e encontrar uma restauração pendente, tenta recuperá-la.
- Se Bitsum já estiver ativo antes do GameBoost, o serviço não assume a propriedade da troca e não altera o plano ao desligar.
- O encerramento do GameBoost e o fim da sessão do Windows também passam pelo caminho de restauração.

## Validação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: 0 avisos e 0 erros.
- `tests/gbengine`: todos os testes passaram; foram adicionadas verificações das preferências independentes dos cinco motores e do perfil personalizado, além das verificações anteriores de reversão de prioridade/timer/registro.
- `tests/gbauto`: todos os testes passaram, incluindo o caminho real de foreground, histerese, prioridades e gate de carga do ProBalance Automático.
- `tests/UiShotHarness --only GameBoostPage`: página renderizada sem falhas; captura visual revisada.
- `git diff --check`: sem erros de whitespace.

Na verificação read-only com `powercfg`, `Bitsum Highest Performance` já estava ativo (`5e8585a7-cce3-47cd-bfcc-06c70abf6aa9`). Não foi alternado o plano real durante os testes, para preservar o estado atual da máquina.

Sem deploy, commit ou push.
