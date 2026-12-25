# Turbo Explorer — execução silenciosa e watcher sob demanda

## Alterações — 21/12/2026

- O watcher não fica mais consultando `explorer.exe` continuamente depois que o re-render é aplicado. Ele pausa o timer após encontrar e processar a primeira janela de pasta.
- O processo `explorer.exe` observado é acompanhado por `Process.Exited`. Quando ele encerra/reinicia, o watcher é reativado para localizar a nova instância e aguardar a primeira janela de pasta.
- O timer continua temporariamente ativo enquanto o Explorer ainda não apareceu ou enquanto aguarda a primeira janela de pasta após um restart. Depois da aplicação, fica suspenso.
- Desativar `ExplorerAutoTurbo` encerra timer e observação do processo imediatamente. Reativar inicia o watcher novamente quando o serviço já está inicializado.
- O F11 automático agora exige que a janela possa ser escondida com alpha zero. Se a API de transparência falhar, a operação é cancelada: não existe mais fallback que execute o F11 visivelmente.
- Janelas que já usam `WS_EX_LAYERED` são ignoradas para não sobrescrever um alpha/color-key que o Kit não consegue recuperar com segurança.
- A operação usa `PostMessage`, sem ativar a janela ou chamar `SetForegroundWindow`; valida a janela/classe antes de enviar F11 e restaura o estilo original no `finally`.

## Validação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 avisos e 0 erros.
- `git diff --check -- KitLugia.GUI/Services/TrayIconService.cs`: limpo.
- Não foi executado teste funcional de F11 nesta sessão para não interferir nas janelas do Explorer que o usuário possa estar utilizando. A validação final de invisibilidade deve ser feita após abrir o Kit e reiniciar o Explorer em uma sessão de teste controlada.

## Limitação conhecida

Enquanto aguarda a primeira janela de pasta depois de detectar um novo processo Explorer, o timer verifica a cada 2 segundos. Após aplicar uma vez, ele pausa e só volta a acordar quando o processo observado dispara `Exited`.