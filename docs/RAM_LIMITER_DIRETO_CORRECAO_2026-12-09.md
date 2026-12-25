# RAM Limiter — correção do modo Direto

Data: 09/12/2026  
Escopo: modo Direto do RAM Limiter por aplicativo (TrayIconService), sem alterar o limpador global nem o modo Cérebro/Adaptativo.

## Comportamento preservado

- O limite continua sendo o Working Set agregado de todas as instâncias do executável.
- Ao ultrapassar o alvo, o Direto percorre todas as instâncias acessíveis e chama EmptyWorkingSet em cada uma.
- Não há piso individual, seleção do maior PID, exigência de ociosidade ou parada após o primeiro processo.
- Direto e Cérebro continuam pausando quando qualquer instância do grupo está em foreground.
- A prioridade MEMORY_PRIORITY_VERY_LOW continua sendo aplicada/restaurada pelo caminho existente.

## Correções aplicadas

1. **Cooldown isolado:** antes, o teste externo de elegibilidade exigia GetTrimCooldown() também no Direto. O intervalo de 5 s + backoff progressivo de até 20 s do Cérebro podia bloquear a tentativa, apesar do intervalo específico de 2 s do Direto. Agora a elegibilidade usa:
   - Direto: max(2000 ms, _ramLimiterIntervalMs), sem backoff do Cérebro.
   - Cérebro: mantém GetTrimCooldown() e StormBackoffLevel.
2. **Tentativa separada de sucesso:** LastDirectAttemptTime é transitório (JsonIgnore) e controla o intervalo entre tentativas. LastTrimTime e ConsecutiveTrimCount só avançam quando ao menos uma instância foi realmente esvaziada. Falha de acesso não vira falso sucesso nem espera o cooldown do Cérebro.
3. **Identidade do processo:** o Direto abre o handle com PROCESS_QUERY_INFORMATION, consulta GetProcessTimes no próprio handle e compara a criação com Process.StartTime antes de EmptyWorkingSet. Se não conseguir confirmar a identidade, falha fechado e não atua naquele PID.
4. **Prioridade:** ApplyMemPriority usa a mesma validação PID + CreationTime antes de alterar a prioridade, evitando atuar em uma instância reciclada.

## Testes

- RamLimiterBench: OK, com verificações estáticas para separação de cooldown, identidade do PID no mesmo handle e tentativa sem falso sucesso. O harness não chama EmptyWorkingSet nem altera processos reais.
- dotnet build KitLugia.GUI -c Release --no-restore: aprovado, 0 avisos / 0 erros.
- git diff --check: aprovado.
- Build Debug foi tentado, mas o arquivo de saída estava bloqueado pelo processo .NET Host PID 40140. Não encerrei o processo do usuário; a compilação Release independente passou.
- Não foi executado teste de pressão/trim real em processos do usuário. A validação final do comportamento exige teste manual controlado com um aplicativo de teste.

## Pendências que não foram ampliadas nesta correção

A auditoria estrutural anterior ainda registra: captura/restauração da prioridade original (hoje a restauração legada usa NORMAL), flags de prioridade/teto agregadas por nome em vez de por (PID, CreationTime), corrida entre remoção do limite e ciclo já iniciado, e DisposeCore sem aguardar explicitamente um ciclo em andamento. São problemas separados do cooldown e da proteção contra PID reciclado do caminho Direto; não foram mascarados como resolvidos nesta alteração.

Nenhum commit, push ou deploy foi executado.