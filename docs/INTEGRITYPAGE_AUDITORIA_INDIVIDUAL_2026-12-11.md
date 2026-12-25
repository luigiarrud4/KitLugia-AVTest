# IntegrityPage — auditoria individual

Data: 11/12/2026  
Escopo: `IntegrityPage.xaml`, `IntegrityPage.xaml.cs`, `Guardian.cs`, `PathRepair.cs`, `INTEGRITY_PAGE_SPEC.md` e harnesses existentes.

## Resultado do inventário

- Catálogo executado: **214 checks** (`GetHarmfulTweaksWithStatus`), não 215.
- O código tem 14 itens opcionais, 78 checks de serviço, 17 checks BCD e somente 3 checks com `MissingIsHarmful=true`.
- DPS e WbioSrvc aparecem duas vezes com o mesmo serviço e os mesmos modos de início. As definições continuam visíveis, mas o score agora deduplica esses alvos exatos.
- O harness confirmou 214 definições, 214 resultados, 0 checks sem ID, 0 nomes repetidos e 0 estados `ERROR` no scan executado nesta máquina.

## Correções aplicadas

### UI, filtros e score

1. Filtro Segurança: tag `SEGURANÇA` não correspondia ao `switch` `SEGURANCA`; corrigida a tag para a mesma grafia.
2. Ações em `ERROR`: o botão era oferecido sem estado/label e o Core interpretava todo estado diferente de `MODIFIED` como pedido de aplicar o valor personalizado. A ação agora fica oculta e UI/Core aceitam escrita somente em `OK` ou `MODIFIED` (Secure Boot mantém o fluxo especial de orientação, sem escrever no registro).
3. Score enganoso: `ERROR`/`NOT_FOUND` eram contados no denominador, mas não em `badCountable`, podendo produzir 100% sem verificação. O score agora mostra `—` se houver check crítico não verificável ou nenhum check verificável; o banner informa os itens e `PENDING` continua fora do score.
4. Filtros `PENDING` e `NAO_VERIFICAVEL` já existiam no método, mas não eram oferecidos no ComboBox. Agora são opções reais com contagens.
5. O timer de debounce da pesquisa é parado no `Cleanup()` para não continuar mantendo a página viva após navegação.

### Motor de checks e correções

1. Mouse: o toggle grava `REG_SZ`, mas o scanner lia apenas `int`; agora converte o texto numérico, evitando falso negativo após desativar aceleração.
2. Secure Boot: Win32 erro 1 é `ERROR_INVALID_FUNCTION` (BIOS/Legacy ou ausência de suporte a variáveis UEFI), não variável inexistente. Agora fica não verificável; erro 203 (`ERROR_ENVVAR_NOT_FOUND`) representa variável ausente/desligada.
3. BCD: o cache agora preserva `ExitCode`; qualquer saída não zero marca os checks BCD como `ERROR`, mesmo se stderr estiver vazio.
4. Senha ao acordar: o check antigo lia `DisableLockScreen`, que não mede autenticação ao retomar da suspensão. Agora consulta `ACSettingIndex` e `DCSettingIndex` na política oficial `PowerSettings\0e796bdb-100d-47d6-a2d5-f7d2daa51f51`; ausência de policy usa o padrão seguro. O toggle grava os dois estados.
5. PATH do sistema vazio: não é mais classificado como íntegro; o PATH de usuário continua opcional.
6. Concorrência: scans e mutações usam o mesmo gate. O toggle individual recebe o status esperado e recusa estado que mudou durante a operação. `RESTAURAR TODOS` chama `RestoreTweak`, que força intenção segura e não pode inverter para o valor nocivo por mudança de status entre itens.
7. PATH: entradas UNC e volumes de rede/removíveis indisponíveis são preservados. `RepairAllPathsOnce` tenta reconstruir valores vazios, distingue alteração de falha e a UI informa falha/resultado parcial sem anunciar sucesso falso.

## Achados ainda abertos

- **BCD — escopo do objeto:** o scanner ainda percorre a saída ampla de `bcdedit /enum`; não delimita explicitamente `{current}` versus `{bootmgr}` nem resolve herança. Uma opção nociva em outro loader/objeto pode gerar falso positivo. Corrigir exige mapear cada parâmetro ao objeto BCD correto.
- **Rollback e ACL:** correções em registro/serviços/BCD/PagingFiles não têm snapshot completo do valor/tipo/ACL nem rollback transacional. `RegistryOwnership` pode alterar owner/ACL ao tomar posse; não há restauração automática dessa ACL.
- **Permissões:** não há preflight de elevação. Ações privilegiadas falham com mensagem de acesso negado, mas a página não promove o processo automaticamente.
- **PATH em volume fixo inacessível:** `Directory.Exists` não distingue pasta inexistente de algumas falhas de acesso em volume fixo. UNC, rede e removível foram protegidos; uma checagem Win32 mais precisa ainda seria necessária para distinguir `ACCESS_DENIED` de `PATH_NOT_FOUND` em disco fixo.
- **Cancelamento do scan:** `Guardian.GetHarmfulTweaksWithStatus()` é síncrono e não observa o token. Ao sair da página, o token impede aplicar o resultado, mas não interrompe imediatamente o trabalho já iniciado.
- **Ausência de valores de registro:** só 3 checks usam `MissingIsHarmful`. Para os demais, ausência pode significar default seguro ou apenas política não configurada; cada item ainda precisa de auditoria semântica individual antes de tratar ausência como proteção comprovada.

## Validação

- `dotnet build KitLugia.sln --no-restore -p:OutDir=C:\kltmpbuild\IntegrityAuditFinal3\`: **0 warnings / 0 errors**.
- `IntegrityAudit`: **30 OK / 0 falhas**; scan em 187 ms; 214/214 checks; 14 opcionais; ciclos PENDING, IDs estáveis, Secure Boot, HVCI e round-trip de toggle aprovados. O projeto de harness emite 3 warnings CS8632 preexistentes de nullable; o build da solução permanece sem warnings.
- `PathRepairHarness`: **19 OK / 0 falhas**, incluindo preservação de UNC offline, remoção de pasta local inexistente, idempotência e leitura bruta do PATH.
- `UiShotHarness --only Integrity`: **1 captura / 0 falhas**, viewport 1200×900; a página renderizou com score inconclusivo, banner dos 2 checks não verificáveis, card único de PATH e lista rolável. Captura em `tests/UiShotHarness/out_integrity_audit_2026-12-11/IntegrityPage.png`.
- `git diff --check`: passou. Avisos LF/CRLF vieram de arquivos já modificados fora do escopo.
- Nenhuma configuração real de Windows foi alterada pela auditoria. Os harnesses usaram somente os probes documentados e restauraram o estado de teste.
- Build foi gerado em pasta temporária; os binários da instalação em execução não foram substituídos e o Kit não foi fechado/reiniciado.

## Revisão posterior do score (11/12/2026)

- A captura real mostrou `—` mesmo havendo checks verificáveis. A causa era a condição `unverified == 0`: um único `ERROR`/`NOT_FOUND` anulava o score inteiro, embora esses checks já estivessem excluídos do denominador. Corrigido: score calculado sobre `OK` + `MODIFIED`; `PENDING`, `ERROR` e `NOT_FOUND` ficam fora. O banner continua mostrando a cobertura incompleta e o tooltip do círculo informa quantos checks foram excluídos. Se nenhum check for verificável, permanece `—`.
- Corrigida também a divergência encontrada no filtro Segurança: o XAML usa `Tag="SEGURANCA"`, enquanto o `switch` comparava `"SEGURANÇA"`; agora os valores coincidem.
- Validação após a revisão: `dotnet build KitLugia.sln --no-restore -p:OutDir=C:\\kltmpbuild\\IntegrityScoreFix\\` com 0 avisos/0 erros; `IntegrityAudit` 30 OK/0 falhas (215 checks no scan); `git diff --check` passou, com apenas avisos de normalização LF/CRLF em arquivos preexistentes.
- O build ficou em pasta temporária. A instância em execução não foi substituída nem reiniciada nesta revisão.

## Otimização de carregamento para PCs modestos (11/12/2026)

- A inicialização já dispara `Guardian.GetHarmfulTweaksWithStatus()` em `Task.Run`, portanto a leitura do sistema não bloqueia a thread visual. A lista já usa `VirtualizingStackPanel` com reciclagem; não foi necessário reescrever o scan nem remover verificações.
- O `IntegrityAudit` mediu 214 checks em **185 ms** nesta máquina. Esse valor é referência local, não promessa para hardware mais lento.
- A lista usava `VirtualizingPanel.CacheLength="1,2"` (até três páginas de elementos visuais em cache). Reduzido para `0.5,0.5`, mantendo virtualização/reciclagem e diminuindo os cards WPF pré-criados fora da área visível. Isso reduz trabalho de layout e memória durante a primeira renderização; em contrapartida, pode haver um pouco mais de criação de cards ao rolar rapidamente.
- Não foram removidos checks, nem alterados score, filtros, dados ou regras do Guardian. O score/filtros operam sobre apenas 214 itens e não são o gargalo dominante. A consulta BCD já é uma por scan e tem cache compartilhado.
- Validação: `dotnet build KitLugia.sln --no-restore` com **0 avisos/0 erros**; `IntegrityAudit` **30 OK/0 falhas**, 214 checks em **154 ms**; `git diff --check` passou (apenas avisos LF/CRLF em arquivos preexistentes); `UiShotHarness --only Integrity` **1 captura/0 falhas** em 1186×886. Kit reaberto pelo Agendador, processo confirmado PID 36140.
- Limite da medição: o tempo em PC realmente lento deve ser comparado em hardware desse perfil; o harness local não simula CPU/disco lentos. A mudança reduz o trabalho de renderização antecipada, mas não permite prometer um ganho percentual sem medir nesse hardware.

## Referências oficiais

- Microsoft Learn — `GetFirmwareEnvironmentVariableW` e erros Win32: https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getfirmwareenvironmentvariablew
- Microsoft Learn — Power Policy CSP, `RequirePasswordWhenComputerWakesOnBattery` e `ACSettingIndex`/`DCSettingIndex`: https://learn.microsoft.com/windows/client-management/mdm/policy-csp-power
- Microsoft Learn — Prompt for password on resume (GUID `0e796bdb-100d-47d6-a2d5-f7d2daa51f51`): https://learn.microsoft.com/windows-hardware/customize/power-settings/no-subgroup-settings-prompt-for-password-on-resume
