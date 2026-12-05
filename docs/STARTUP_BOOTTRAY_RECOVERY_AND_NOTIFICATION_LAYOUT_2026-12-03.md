# KitLugia — recuperação do Boot Tray e limites de notificações (03/12/2026)

## Recuperação de itens do Boot Tray — ciclo validado no Windows

O fluxo de recuperação de entradas removidas do Boot Tray foi corrigido para preservar e reutilizar a origem original do item.

### Implementação

- Ao remover um item do Boot Tray, o KitLugia preserva os metadados da origem (hive/caminho/valor/tipo do Registry ou caminho/XML da tarefa agendada) em `HKCU\\Software\\KitLugia\\RemovedApps`.
- A linha legada `[Desabilitado]` reconstruída pelo scanner recupera `StartupTaskPath` a partir desse backup. Isso permite identificar a tarefa original sem varredura ambígua por nome.
- Ao habilitar uma tarefa agendada que já não existe, o KitLugia valida o caminho salvo, ajusta o XML preservado para `Enabled=true`, registra a tarefa no caminho original e verifica que ela foi criada e habilitada.
- O backup só é limpo depois da restauração bem-sucedida; em falha, permanece disponível para nova tentativa.
- Os itens Registry e UWP mantêm os caminhos de restauração próprios, sem remoção genérica de entradas homônimas.

### Teste de regressão real — ciclo completo

Em 03/12/2026, o usuário executou o ciclo completo com **EarTrumpet, Everything e HERMES_GATEWAY**:

1. Remover os três itens do Boot Tray: 3/3 sucesso.
2. Mover os três novamente para o KitLugia Boot Tray: 3/3 sucesso.
3. Remover os três do Boot Tray: 3/3 sucesso.
4. Habilitar os três pela seleção múltipla: 3/3 sucesso.

Resultados reportados nos logs:

- `EarTrumpet`: habilitado pelo mecanismo UWP (equivalente ao Gerenciador de Tarefas).
- `Everything`: estado `StartupApproved` e valor `HKCU\\Run` restaurados do backup legado.
- `HERMES_GATEWAY`: tarefa original restaurada em `\\HERMES_GATEWAY` e habilitada.

Após o ciclo, uma consulta somente de leitura ao Agendador confirmou para HERMES:

- TaskPath `\\`, TaskName `HERMES_GATEWAY`, State `Ready`, Enabled `True`.
- Principal `Lugia`, Logon `Interactive`, RunLevel `Limited`, gatilho `Logon`.
- Ação `wscript.exe` com o argumento original `Hermes_Gateway.vbs` e diretório de trabalho original.
- A tarefa não foi executada manualmente durante a verificação.

**Conclusão:** o ciclo completo foi aprovado pelo usuário e os logs registraram zero falhas nas operações. Manter o teste `StartupManagerAudit` para proteger a associação do caminho original e a recuperação do XML.

## Notificações — contenção de conteúdo e layout

### Banner amarelo de atualização disponível

- A descrição do release do GitHub (`release.Body`) não deve controlar a altura total do banner.
- O preview exibido no banner é limitado a 1.800 caracteres; quando excedido, informa que as notas completas estão na página Atualizar.
- O texto do banner é colocado em área rolável com altura máxima, e o controle tem altura máxima global. O botão de ação permanece em uma linha separada e visível.
- A página Atualizar continua sendo a fonte para consultar as notas completas do release.

### Toasts operacionais no canto superior direito

- Toasts `LugiaToast` limitados a 150 px de altura e mensagem visual limitada a 64 px, com reticências quando o conteúdo ultrapassa o espaço.
- Máximo de quatro toasts operacionais visíveis ao mesmo tempo (antes seis), reduzindo a chance de cobrir a área útil.
- Toasts de tarefas em segundo plano limitados a 92 px; nome da tarefa e página usam reticências e limites de altura.
- O texto integral continua disponível nos logs/histórico aplicáveis; o toast é somente um resumo visual.

### Validação pendente

- Compilar a GUI após as alterações XAML/C#.
- Teste visual no host com um release contendo descrição muito longa: confirmar rolagem, botão Atualizar sempre visível e altura limitada.
- Teste visual com mensagens operacionais longas e várias notificações simultâneas: confirmar truncamento, empilhamento e ausência de sobreposição relevante.
