# KitLugia — diagnóstico do tray no Visual Studio (27/12/2026)

## Resultado

O problema do executável iniciado pelo Visual Studio era o rótulo de integridade obrigatória herdado pelo workspace. A pasta `C:\Users\Lugia\KitLugia` e o executável em `bin\Debug` estavam marcados como **Mandatory Label Low** (`S-1-16-4096`, `No Write Up`). A instalação funcional em `%LOCALAPPDATA%\KitLugia\App` não possui esse rótulo.

O bootstrap funcional já continha detecção desse cenário. A rotina havia sido removida do código-fonte, embora continuasse presente no assembly instalado. Ela foi recuperada por decompilação do assembly funcional e restaurada no projeto.

## Evidências da instalação funcional

- Executável: `%LOCALAPPDATA%\KitLugia\App\KitLugia.GUI.exe`.
- ProductVersion: `2.0.68+6f70c4581b79cbbe63b4a04c68a320d3fa4ea750`.
- `KitLugia.GUI.exe` SHA-256: `6FB4DD0C04AEE74402EC5C40D1FE1515FADAB6AD0A8977E9D077C76D370D4F54`.
- `KitLugia.GUI.dll` SHA-256: `B4293BCFE978FBF19B75D8AE732F924A4A6521A583542256396C33889FE61296`.
- `KitLugia.Core.dll` SHA-256: `355BC82B012202268AFD292A3892410D962673DC8B07C4BA663ADC334614061B`.
- A tarefa `\KitLugia` usa `KitLugia.GUI.exe --tray`, com `BootTrigger` e `LogonTrigger`, nível `Highest`.

## Código recuperado

Do assembly funcional foram recuperados os mecanismos equivalentes a:

- `GetProcessIntegritySid` / `IsRunningLowIntegrity`: leitura de `TokenIntegrityLevel` (`TokenInformationClass = 25`).
- `GetFileMandatoryLabelSid` / `HasLowMandatoryLabel`: leitura da SACL e do `SYSTEM_MANDATORY_LABEL_ACE` do executável.
- `EnableSeSecurityPrivilege`: habilita `SeSecurityPrivilege` para consultar a SACL.
- `TryRelaunchCleanIfLowIntegrity`: evita manter uma inicialização `--tray` sob integridade Low e redireciona uma abertura normal para a instalação limpa, quando disponível.
- `EnsureExecutableForAutoStart`: não registra como auto-start um executável marcado Low; prefere a instalação limpa em `%LOCALAPPDATA%\KitLugia\App`.
- `LogProcessIntegrity`: registra SID de integridade, elevação e caminho do executável no início do serviço da bandeja.

`Program.Main` chama `TryRelaunchCleanIfLowIntegrity` antes de adquirir o mutex. `GetAutoStartTargetPath` usa `EnsureExecutableForAutoStart`.

## Separação entre Debug e instalação

O `KitLugia.GUI.csproj` agora direciona somente a configuração Debug para:

`%LOCALAPPDATA%\KitLugia\DevBuild\bin\Debug\net10.0-windows10.0.26100.0\`

Essa pasta não herda o rótulo Low do workspace. O `DefaultItemExcludes` também exclui o antigo `bin\**`, pois, ao mudar `BaseOutputPath`, o SDK deixaria de excluí-lo automaticamente e incluiria fontes geradas antigas no build.

Em compilação Debug, `GetAutoStartTargetPath` mantém a instalação estável em `%LOCALAPPDATA%\KitLugia\App` como destino do auto-start. O F5 não deve registrar o binário de desenvolvimento como inicialização permanente.

## Testes executados

1. `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore -c Debug` — **0 avisos, 0 erros**.
2. `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore -c Release` — **0 avisos, 0 erros**.
3. Inicialização do Debug isolado com `--tray` por tarefa temporária, em nível `Highest`:
   - processo permaneceu ativo;
   - SID de integridade registrado: `S-1-16-12288` (High);
   - log confirmou `Tray: registro confirmado pelo Explorer`.
4. A tarefa temporária de teste foi removida.
5. Inicialização final pela tarefa real `\KitLugia`:
   - PID `10128` em `%LOCALAPPDATA%\KitLugia\App\KitLugia.GUI.exe`;
   - argumentos `--tray`;
   - processo ativo, sem janela principal;
   - log confirmou `Tray: registro confirmado pelo Explorer` e `Tray Icon está saudável`.
6. Hashes dos três binários da instalação foram conferidos novamente e permaneceram idênticos aos valores de referência acima. A instalação funcional não foi sobrescrita.
7. `git diff --check` sem erros.

## Restrições preservadas

- Não remover nem alterar o rótulo Low do workspace.
- Não copiar o Debug para a instalação de produção.
- Não alterar o caminho da tarefa `\KitLugia` para o diretório do Visual Studio.
- Não publicar, commitar ou fazer push.
- Preservar as demais modificações locais e arquivos não rastreados.
