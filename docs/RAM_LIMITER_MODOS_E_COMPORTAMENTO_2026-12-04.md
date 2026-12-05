# RAM Limiter — modos e comportamento adotado

**Estado:** decisão vigente em 04/12/2026. Este documento prevalece sobre as notas anteriores desta sessão que descrevem o Modo Direto com seleção individual por PID.

## Conceito comum aos três modos

- O limite configurado é comparado com a soma do **Working Set** de todas as instâncias do executável (`Process.GetProcessesByName`). Não é um teto rígido de Private Bytes/commit e não representa toda a memória privada reservada pelo aplicativo.
- `EmptyWorkingSet` solicita ao Windows que remova páginas do Working Set. Não encerra o processo, não corrige vazamentos e não impede que as páginas voltem ao Working Set quando forem acessadas.
- A proteção de primeiro plano evita aplicar a intervenção de redução enquanto o grupo do aplicativo está em uso em foreground.
- Os modos são independentes e o botão percorre **Direto → Cérebro → Adaptativo (azul) → Direto**. O modo escolhido é persistido.

## ⚡ Direto — comportamento original do KitLugia

Este é o comportamento preferido pelo usuário após o teste prático com Opera. Não deve ser substituído pela estratégia de seleção individual inspirada no Firemin.

1. Mede o Working Set agregado de todas as instâncias do processo configurado.
2. Se o total ultrapassa o alvo, a proteção de foreground permite a ação e o cooldown terminou, percorre **todas as instâncias** (`foreach (var proc in processes)`).
3. Para cada PID acessível, abre o processo e chama `EmptyWorkingSet`; não escolhe apenas os maiores consumidores, não exige um piso individual e não interrompe o grupo com base numa medição intermediária após cada PID.
4. Mantém a prioridade de memória `VERY_LOW` enquanto o limite está aplicado, conforme o fluxo existente.
5. Respeita cooldown mínimo de **2 segundos** (ou o intervalo do RAM Limiter, se maior) e mantém o controle de logs para evitar spam.

**Por que manter assim:** a tentativa de limpar primeiro os PIDs individualmente maiores, interrompendo quando o agregado retornasse ao alvo, não se mostrou confiável no teste prático com Opera. O consumo do navegador é distribuído por vários processos auxiliares e o resultado observado não justificou trocar o fluxo histórico que o usuário considera melhor. A referência Firemin foi útil para estudo, mas não deve ditar o algoritmo do Direto.

## 🧠 Cérebro / Governador

Mantém o governador existente, com verificações de atividade/idle, RAM livre, page faults, tempestade de memória, backoff e demais proteções. No caminho de limpeza em idle com RAM livre, pode usar `GetProcessTrimCandidates` para priorizar PIDs acima do piso individual e manter os demais como fallback; essa lógica pertence ao Cérebro e **não deve ser movida para o Direto**.

O piso individual é uma preferência de ordenação, não um bloqueio ao alvo agregado. O seletor não classifica semanticamente renderer/GPU/utility: trabalha com PID e Working Set medido.

## 🔵 Adaptativo

Modo separado, conservador e reversível, implementado em `Services/AdaptiveProcessMemoryController.cs`:

- Observa `LowMemoryResourceNotification` do Windows.
- Amostra Working Set, Private Bytes/commit e page faults por PID; associa o estado ao PID e ao horário de criação para evitar confusão com PID reciclado.
- Pode aplicar prioridade de memória `BELOW_NORMAL` quando o alvo agregado foi excedido, o Windows sinaliza baixa memória e as proteções de foreground/page faults permitem.
- Não chama `EmptyWorkingSet`, não define hard working-set limits e não limpa a Standby.
- Registra a prioridade anterior e só restaura quando a prioridade atual ainda corresponde à que o Adaptativo aplicou. Coordena-se com GameBoost/ProBalance e restaura ao sair do modo, remover/desativar o limite ou encerrar o controlador.

Prioridade de memória é uma dica ao Memory Manager, não um limite rígido nem promessa de redução imediata.

## Regra para manutenção futura

- **Não alterar o algoritmo do Modo Direto** para seleção individual, ordenação por maior PID, parada após cada trim, piso individual ou heurística Firemin sem uma nova decisão explícita do usuário.
- Melhorias de observação, telemetria e segurança podem ser consideradas desde que não mudem esse contrato.
- Manter Cérebro e Adaptativo separados; não remover os mecanismos próprios deles ao preservar o Direto.
- Diferenciar sempre Working Set, Private Bytes/commit, heap gerenciado e memória física nas métricas e nos textos da interface.
- O harness `tests/RamLimiterBench` deve continuar estático: não instanciar `TrayIconService`, não carregar limites reais e não executar trim/prioridade/purge em processos do usuário.

## Validação registrada

- `dotnet run --project tests\RamLimiterBench -c Release`: 16/16 verificações estáticas aprovadas nesta validação.
- `dotnet build KitLugia.GUI\KitLugia.GUI.csproj --no-restore`: build concluído com 0 avisos e 0 erros.
- `git diff --check`: sem erros; foram reportados apenas avisos de normalização LF/CRLF em arquivos modificados.
- Esses resultados validam build e contrato estático, não um teste de kernel sob pressão real. Não declarar o comportamento runtime do Opera como validado por essa bateria.
