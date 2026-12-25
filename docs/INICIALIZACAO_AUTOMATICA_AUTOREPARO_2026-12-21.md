# Inicialização automática resiliente — 2026-12-21

## Problema

O Kit reconciliava a inicialização automática somente durante a abertura do aplicativo. Se um limpador removesse ou desabilitasse a tarefa enquanto o Kit permanecesse aberto, a perda não era detectada até uma próxima abertura manual. Como `KitLugia.GUI` exige `requireAdministrator`, a entrada `HKCU\...\Run` e um atalho comum na pasta Startup não conseguem substituir de forma confiável a tarefa elevada quando o UAC está ativo.

## Alterações

- A reconciliação ocorre uma única vez durante a inicialização da janela, depois de o estado do tray estar disponível.
- Não existe timer ou verificação periódica em segundo plano.
- A reconciliação usa `_autoStartLock`; alterações feitas pelos controles da interface usam o mesmo lock.
- A preferência `StartWithWindows` continua sendo a autoridade: quando o usuário desativa a inicialização, a execução no startup seguinte não recria as entradas.
- Sem preferência explícita, qualquer entrada antiga ainda representa intenção de inicialização e será migrada para o caminho atual. Com preferência gravada, inclusive o valor `0` é soberano.
- Uma tarefa só é considerada válida quando aponta para o executável atual, passa `--tray`, está habilitada, usa `Highest` e contém gatilhos de logon e boot. Tarefas incompletas são recriadas.

## Estado observado no Windows durante a correção

- Preferência `StartWithWindows=1`.
- Entrada `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\KitLugia` presente e apontando para o `KitLugia.GUI.exe` Release existente.
- Tarefa `KitLugia` habilitada, com ação `--tray`, nível `Highest` e gatilhos Logon + Boot; última execução reportou código 0.
- Atalho na pasta Startup ausente, conforme a estratégia atual de evitar uma segunda entrada visível no Gerenciador de Tarefas.

## Ajuste posterior — 2026-12-21

O timer periódico foi removido. O Kit verifica e corrige a inicialização somente uma vez por abertura, durante a inicialização da janela. Alterações explícitas nos controles de inicialização continuam aplicando a configuração imediatamente. Isso evita consultas repetidas ao Registro e ao Agendador de Tarefas enquanto o Kit está aberto.

## Validação

Build Release do `KitLugia.GUI.csproj`: 0 avisos e 0 erros. `git diff --check` sem erros.

Se um limpador remover todas as entradas enquanto o aplicativo estiver fechado, a correção será feita na próxima abertura do Kit; a tarefa agendada é a via que mantém o início elevado entre sessões.
