# Alerta sonoro de CPU repetido — 22/12/2026

## Causa

O `TrayIconService.CheckSmartAlerts()` gera balões do tray pelo `NotifyIcon.ShowBalloonTip`. O Windows pode reproduzir o som padrão para cada balão. O alerta de CPU era acionado quando qualquer processo ultrapassava o limiar configurado (padrão: 80%) e compartilhava um cooldown de cinco minutos com RAM e processo sem resposta. Assim, um processo que permanecesse acima do limite voltava a gerar som a cada cinco minutos; vários processos podiam produzir alertas independentes.

## Correção

- CPU precisa exceder o limiar em três amostras consecutivas do Monitor Avançado (intervalo padrão de 2 segundos).
- Depois do aviso, o alerta de CPU fica armado como já enviado enquanto o processo continuar acima do limite.
- O alerta só rearma quando o uso cai abaixo de 85% do limiar, criando histerese e evitando repetição perto da fronteira.
- O estado é associado ao PID observado; uma nova instância do mesmo executável começa uma sequência nova.
- Alertas de RAM alta e processo sem resposta mantêm seu cooldown de cinco minutos.

## Validação

- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Release --no-restore`: sucesso, 0 avisos e 0 erros.
- A validação de som em tempo real depende de executar o Kit na sessão interativa do Windows e observar um processo que ultrapasse o limiar.

## Limitação conhecida

O aviso continua sendo um balão nativo do tray e, portanto, o som segue as configurações de notificação do Windows. A alteração elimina os avisos repetidos durante um único episódio de CPU alta; não desativa o som global do Windows.
