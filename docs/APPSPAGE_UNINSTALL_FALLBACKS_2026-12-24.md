# AppsPage — desinstalação: fallbacks quando o desinstalador falha (24/12/2026)

Fluxo de remoção do `AppsPage` (`UninstallProgramInternal` → `DeepUninstaller.RunUninstallPhaseAsync`
→ `RunScanPhaseAsync` → revisão/falha) e `FailedUninstallWindow`.

## Antes

- `RunUninstallPhaseAsync` executava **um único comando** (o `UninstallString` ou um exe
  descobrido na pasta via `FindInstalledUninstaller`). Se ele falhasse (arquivo ausente,
  recusa, retorno diferente de 0) ou retornasse 0 sem remover nada, o app ficava na lista
  e abria a janela de pós-falha apenas com limpeza manual dos itens 100% confirmados.
- Não havia tentativa de `QuietUninstallString`, de MSI silencioso, de rodar o
  desinstalador descoberto em modo silencioso, nem botão de "forçar remoção" na janela
  de falha (esse recurso só existia na `ProgramsPage`).

## Fallbacks adicionados (DeepUninstaller.RunUninstallPhaseAsync)

Cascata de candidatos (deduplicados, em ordem):

1. **Principal**: exe descoberto na pasta de instalação (`FindInstalledUninstaller`) ou
   `UninstallString` / `QuietUninstallString` (conforme `preferSilent`).
2. **`QuietUninstallString`** do Registro (gerado com flags silenciosas do tipo de instalador).
3. **MSI silencioso**: `msiexec /x {ProductCode} /qn /norestart`, com o GUID extraído da
   string de desinstalação ou da própria chave Uninstall do app.
4. **Desinstalador descoberto** rodando em modo silencioso (`/S`, `/VERYSILENT` etc. via
   `GenerateUninstallCommand`).

Regras da cascata:
- Se o usuário **cancelou** o desinstalador (1602 do MSI, 1/2 do NSIS), para imediatamente
  — não tenta os fallbacks.
- Se exceder o tempo máximo, mantém o processo vivo (`UninstallPending`) e para.
- **Detecção de desinstalador inútil**: se o processo terminou em menos de 2s retornando 0
  mas o app continua registrado (`IsAppStillRegistered`, agora checando HKLM + WOW6432Node
  + HKCU), marca falha e tenta o próximo fallback.

## FailedUninstallWindow — botão "⚡ Forçar remoção"

Novo botão na janela de pós-falha:
- Confirmação explícita e depois chama `DeepUninstaller.ForceDeleteProgram` (ponto de
  restauração, kill dos processos, scan de resíduos, limpeza para Lixeira/backup com
  `forceToRecycleBin` do fluxo de cleanup).
- Ao concluir com pasta e chave do app removidas, chama o callback `onForceRemoved`
  fornecido pela `AppsPage` (remove o app das coleções exibidas) e fecha a janela.
- Se algo ficou para trás, mostra o resultado e mantém a janela aberta para revisão.

## Arquivos alterados

- `KitLugia.Core/DeepUninstaller.cs` — cascata de candidatos no `RunUninstallPhaseAsync`,
  verificação de "sucesso que não removeu", `IsAppStillRegistered` inclui HKCU.
- `KitLugia.GUI/Windows/FailedUninstallWindow.xaml` — botão `BtnForce`.
- `KitLugia.GUI/Windows/FailedUninstallWindow.xaml.cs` — callback opcional e handler.
- `KitLugia.GUI/Pages/AppsPage.xaml.cs` — passa o callback que remove o app da lista.

## Verificação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug` → 0 erros / 0 avisos.
- Revisão estática do fluxo; nenhuma desinstalação real foi executada durante a alteração.
