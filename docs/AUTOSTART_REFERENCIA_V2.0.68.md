# Inicialização automática — referência correta: v2.0.68

Decisão do usuário: a implementação da **v2.0.68** é a referência correta para a inicialização automática do KitLugia. A alteração posterior da v2.0.69 que removeu o gatilho de boot e passou a rejeitar tarefas com esse gatilho foi considerada uma regressão pelo usuário.

## Comportamento a preservar

- `App.OnStartup` chama `EnsureAutoStartMethods()` para registrar a inicialização na primeira execução e reparar entradas ausentes ou desatualizadas.
- Registro `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` com o executável atual e `--tray`.
- Pasta Startup como mecanismo alternativo, conforme a lógica de seleção da versão de referência.
- Tarefa `KitLugia` com gatilhos `BootTrigger` e `LogonTrigger`, `RunLevel.Highest` e política `IgnoreNew` para evitar instâncias duplicadas.
- Verificação e reparo quando o caminho do executável muda ou os registros são removidos.

## Referência no Git

- v2.0.68: commit `0c11100`, `KitLugia.GUI/Services/TrayIconService.cs` e `KitLugia.GUI/App.xaml.cs`.
- v2.0.69: commit `6f70c45`; a validação passou a exigir ausência de `BootTrigger` e presença de `LogonTrigger`.

Antes de alterar a inicialização novamente, comparar com a v2.0.68 e preservar a decisão acima. O gatilho de boot com token interativo não garante abertura da interface antes do login; o objetivo é iniciar o Kit assim que a sessão permitir.

Este registro documenta a decisão; a implementação atual não foi alterada nesta sessão.
