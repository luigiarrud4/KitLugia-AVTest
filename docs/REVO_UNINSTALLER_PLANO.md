# Revo Uninstaller — Plano de análise restante

> Complementa [REVO_UNINSTALLER_ANALYSIS.md](REVO_UNINSTALLER_ANALYSIS.md).
> Data original: 05/10/2026; atualização: 02/12/2026. Fase 0 concluída;
> scanner `Registry Classes`, worker genérico, perfis 0/1/2 e perfil AppModel
> já mapeados estaticamente. Classificação final e validação dinâmica ainda
> abertas. Ver `REVO_SCAN_PROFILES_AND_ROOTS_2026-12-02.md` e plano Rust.

## Objetivo

Responder com evidência de código (não de strings) o que o Revo Uninstaller realmente
faz, para fechar a comparação com o PC Manager e decidir o que vale implementar no
`KitLugia.Core/DeepUninstaller.cs`.

## Regra de método (o erro a não repetir)

**Nunca confiar em substring solta no binário.** O processo obrigatório é:

1. Parser de PE → calcular `EA = imagebase + (off - sec.ptr + sec.va)` dos *section headers*.
2. No IDA: `idautils.XrefsTo(EA)` → confirmar que há referência de **código**.
3. `ida_hexrays.decompile()` da função chamadora.
4. Se (2) der 0 xrefs, marcar 🟡 INFERIDO — **não** concluir que existe.

Filtros por substring já produziram 4 conclusões erradas em sessões anteriores
(ver §8 da análise). Ferramentas prontas em `%TEMP%\opencode\revo2\`:
`peinfo.py`, `gen_script.py`, `scan5.py`, `scan6.py`, `scan7.py`.

---

## Fase 0 — Fundações (✅ concluída)

| Tarefa | Estado |
|---|---|
| Imports reais por PE parser (879 / 712 imports) | ✅ |
| Secções e imagebase | ✅ |
| EAs determinísticos para nomes de API | ✅ |
| Mapear wrappers de TxF (e refutar o mito) | ✅ |
| `SHFileOperationW` + flags `DelToBin` | ✅ |
| Take-ownership de chaves de registo | ✅ |
| Dispatcher de CLI (`/leftovers`, `KeepFiles`) | ✅ |

## Fase 1 — Mecanismo de limpeza (pendente)

Alvos prioritários, por impacto no nosso motor:

### 1.1 Scanner de Registry Classes — `sub_14018DA70` / `sub_140182B20` **CONCLUÍDO: descompilação**

**Concluído em 2026-12-02.** O orquestrador de Classes (`sub_14018DA70`) usa o worker recursivo `sub_140182B20`, que enumera subchaves e valores, pode comparar nomes de chave/valor e dados `REG_SZ`, `REG_EXPAND_SZ` e `REG_MULTI_SZ`, expande variáveis de ambiente e aceita comparação exata ou substring conforme o callsite. Passagens gerais usam profundidade 30; há chamadas especializadas com limites diferentes.

**Falta fechar:** origem/semântica de todas as listas de entrada, pós-classificação final dos candidatos, cobertura dedicada de `ActivatableClasses` e falsos positivos/performance. O pós-processamento MSI `sub_14019E5B0` já foi identificado: cruza `LocalPackage`, patches, products, features, upgrade codes, components, folders e assemblies. O endereço antigo `0x14018D6C0` foi corrigido: é interior de `sub_14018D510`, não o scanner de Classes.

Detalhes: `docs/REVO_REGISTRY_SCANNER_APPENDIX_2026-12-02.md`; dumps: `docs/revo-evidence-2026-12-02/`.
### 1.2 Marcadores `ADCU`/`ADAU` 🔴 **prioritário**
0 xrefs de código confirmadas. **Perguntas:** quem escreve (instalação? primeiro scan?),
formato do conteúdo (só o path? lista de paths?), e como o pós-scan os consome.
Se for só "o path de AppData do app", é barato de portar e vale a pena.

### 1.3 `RegExclude` / `Junk Files\Exclude` / `\Include` 🟡
Writer encontrado: o menu do Registry Tree (`sub_1400948F0`, command 8696)
grava cada caminho selecionado como **nome de valor** com DWORD `4` em
`HKCU\Software\VS Revo Group\Revo Uninstaller\Uninstaller\RegExclude`;
marca também os descendentes com estado 4. Ainda falta encontrar o reader e
provar se essa subkey alimenta o scanner ou só restaura o estado visual da árvore.
O RTTI `CDlgAddTracedRegExclude` existe, mas o construtor não tem xrefs de
instanciação; o command 8699 é export HTML, não abertura desse diálogo. Até
agora, a hipótese mais segura é writer sem reader demonstrado (possível código
legado/morto), não uma exclusão persistente já comprovada.
**Junk Files é diferente e já tem reader confirmado:** `sub_14004A510` carrega
`Junk Files\Exclude`, adiciona `*./`, `*../`, 30 padrões internos e entradas do
usuário; expande variáveis de ambiente e normaliza separadores. `sub_14004AA90`
carrega `Junk Files\Include` e adiciona entradas marcadas com DWORD 1. Estas
listas filtram o scanner de ficheiros Junk Files, não o Registry Classes.

### 1.4 Blocklist de caminhos do helper — `sub_14000E6E0` (análise anterior) 🟡
Blocklist de **8 caminhos exactos**: `%UserProfile%`, `%ProgramFiles%`,
`%ProgramFiles(x86)%`, `%SystemRoot%`, `%AppData%`, `%LocalAppdata%`,
`...\VS Revo Group\Revo Uninstaller Pro\`, `RevoUnin.exe`. Aloca 256, insere, ordena.
**Pergunta:** a comparação é exacta ou por prefixo? Se for exacta, é a mesma lacuna
que tínhamos antes do `IsDirectlyInsideCriticalRoot`.

## Fase 2 — Persistência e contexto (pendente)

### 2.1 Uso do SQLite 🟡
O `RevoUnin.exe` contém o engine SQLite estático (`sqlite_master`, `memdb`,
`SCAN %S` e rotinas internas), mas a análise dirigida não encontrou caminho de
DB persistente, schema de negócio ou SQL de histórico/scan. Há property-grid que
filtra nomes `sqlite_`/`SQLITE_`, possivelmente UI/diagnóstico. **Não há evidência
de um orphan index ou snapshot pré-uninstall**. Só reabrir este tópico se surgir
um caminho de ficheiro/handle de DB ou uma query de negócio com xrefs.

### 2.2 `RevoProcessDetector.sys` (32 KB, driver) 🟡
**Descompilado em 2026-12-02:** regista `PsSetCreateProcessNotifyRoutineEx`,
guarda PID/PPID/command line numa fila limitada a 300 e publica os eventos pelo
dispositivo `\\.\RevoDetector`, IOCTL `0x9C40E000`. O `RevoUninHelper` ativa
`SeDebugPrivilege`/`SeLoadDriverPrivilege`, instala o INF via SetupAPI se
necessário, abre o dispositivo e consome eventos por `DeviceIoControl`; no
fecho usa `FilterUnload` e fallback `sc stop`.
**Ainda por resolver:** para que o helper usa cada evento (possível associação
com processos iniciados durante a desinstalação). `sub_140055A40` reconhece
uninstallers com `\\Ctor.dll`/`\\ctor.dll`, `LaunchSetup` e flags `-uninstall`;
`sub_140055F60` reconhece `msiexec.exe /x {GUID}`. `sub_140055320` cria
`CDetectedInstaller`; `sub_140013040` cruza o identificador com regras internas;
`sub_140012250` enfileira `DialogTask` quando o estado é 2 e o dispatcher
encaminha o tipo 4 para `CNotification_LeftoversDetected` com `CCleanButton`.
Isto aponta para deteção de uninstallers de terceiros e oferta de limpeza de
resíduos, mas a decisão final e o timing ainda precisam de validação dinâmica.
Também falta resolver a
discrepância entre o INF `ActivityMonitor`/`FltMgr`/altitude 370331 e o binário
com binding WDF e dispositivo/IRP WDM-style, que não mostra imports ou chamadas
`FltRegisterFilter`/`FltStartFiltering`. Ver dumps `driver_functions.txt`,
`RevoProcessDetector.inf`, `helper_driver_protocol.txt`,
`helper_process_event_semantics.txt`, `helper_installer_detection.txt`,
`helper_notification_flow.txt` e `helper_notification_vtables.txt`.

### 2.3 Árvore `/leftovers` e SharedDlls 🟡
`sub_1401791C0` carrega um `VSRegTree` serializado; `sub_14017D710` reconstrói
os nós e `sub_14017D850` cria `VSRegTreeItem` com campos de estado/contexto.
`sub_140012F90` filtra `Installer\\UserData\\...\\Components` para o ramo
`Classes`; `sub_140013460` percorre serviços (semântica ainda pendente).

Na ação de remover um candidato `SharedDlls`, `sub_140096CC0` chama
`sub_140012BC0`, que lê o DWORD atual e subtrai a diferença entre os dois DWORDs
guardados no candidato. Se o resultado é zero, chama `RegDeleteValueW`; caso
contrário, atualiza com `RegSetValueExW`. Em `ACCESS_DENIED`, altera ACL/owner e
tenta novamente. Isto é uma ação especial e destrutiva da UI, não o scanner
read-only. Falta mapear os campos do candidato e a aplicação de `BackUpReg`.

### 2.4 Log estruturado 🟡
`sub_14004C9A0(criticidade, __FILE__, __LINE__, formato, ...)` — já tem caminhos
decompilados (`BasicGUIControls.cpp:249`, `NotificationDlgs.cpp:214`).
**Pergunta:** formato do ficheiro de log? É sempre escrevível? Nós só temos log simples.

## Fase 3 — Base de comparação (pendente)

### 3.1 Ponto de restauro — implementação e integração confirmadas; frequência pendente 🟡
O executável separado `RevoSrp.exe` (356.144 bytes) implementa criação por
`SrClient.dll` (`SRSetRestorePointW` / `SRRemoveRestorePointW`) e fallback WMI
`SystemRestore.CreateRestorePoint` (`RestorePointType=dword_14004F000`,
`EventType=100`; `3` no decompilado é `VARIANT.vt=VT_I4`). O main passa `-t=1`,
portanto o tipo efetivo é `APPLICATION_UNINSTALL` nos dois caminhos.
`sub_140007860` valida o `SequenceNumber` consultando `SELECT * FROM
SystemRestore`; se a validação falha, tenta remover o ponto e usa o caminho WMI.
`RevoUnin.exe` chama `RevoSrp.exe -SRP -t=1 -name="Revo Uninstaller's restore
point - <app>"`; quatro handlers do fluxo leem `Uninstaller\\Create System
Restore Pont` (default 1). O launcher espera o processo e exige exit code 1.
Antes da criação, o helper grava DWORD zero em `SystemRestorePointCreationFrequency`
e `RPSessionInterval` via `RegSetValueExW`; não lê os valores antigos nem foi
encontrada restauração posterior. Zero em `SystemRestorePointCreationFrequency`
contorna a supressão padrão de 24 h documentada pela Microsoft; `RPSessionInterval`
zero é o default que desativa checkpoints agendados durante a sessão. Falta fechar
o uso de `LastIndex` e provar cobertura de todos os caminhos de desinstalação. Dumps em
`revo-evidence-2026-12-02/revosrp_*.txt` e `main_revosrp_*.txt`.

### 3.2 Validação dinâmica (só com autorização explícita)
Comparar lado a lado no mesmo PC: instalar uma app, desinstalar no Revo, depois no
KitLugia, e comparar listas. **Destrutivo — só com pedido explícito do utilizador.**

---

## 4. Tabela rápida de endereços (RevoUnin.exe)

| Endereço | Tamanho | Papel | Confiança |
|---|---|---|---|
| `sub_140178EB0` | 5012 | Dispatcher CLI | ✅ |
| `sub_1401D11C8` | 122 | Wrapper `DeleteFileTransactedW` | ✅ |
| `sub_1401D10B8` | 269 | Wrapper `CreateFileTransactedW` | ✅ |
| `sub_1401D1448` | 160 | Wrapper `MoveFileTransactedW` | ✅ |
| `sub_1401D248C` | 169 | Wrapper `FindFirstFileTransactedW` | ✅ |
| `sub_1401E020C` | 164 | Wrapper `GetFileAttributesTransactedW` | ✅ |
| `sub_1401DFC48` | 325 | Wrapper `RegCreateKeyTransactedW` | ✅ |
| `sub_1401DFD90` | 205 | Wrapper `RegOpenKeyTransactedW` | ✅ |
| `sub_1401E0C20` | 161 | Wrapper `RegDeleteKeyTransactedW` | ✅ |
| `sub_14003BA80` | 767 | Apagar item — `SHFileOperationW` + `DelToBin` | ✅ |
| `sub_14003C220` | 1187 | Apagar item (variante) | ✅ |
| `sub_14003CDA0` | 851 | Junk Files — `Delete to bin` | ✅ |
| `sub_1401614B0` | 919 | Take-ownership de chave de registo | ✅ |
| `sub_140161B60` | — | Ativar privilégio (SE_RESTORE/SE_BACKUP) | 🟡 |
| `sub_14017F960` / `sub_14017FB20` | — | Ler/escrever DWORD de config | ✅ (assinatura) |
| `sub_140163020` | — | `SHFileOperationW` wrapper | ✅ (chamada) |
| `sub_14018DA70` | — | Orquestrador de Registry Classes (worker `sub_140182B20`) | ✅ |
| `sub_14001ACAAC` | — | Singleton de recursos/strings | ✅ (chamada) |

## 5. Tabela rápida de endereços (RevoUninHelper.exe)

| Endereço | Tamanho | Papel | Confiança |
|---|---|---|---|
| `sub_1400AD244` | 248 | Wrapper `CreateFileTransactedW` | ✅ |
| `sub_1400AD33C` | 105 | Wrapper `DeleteFileTransactedW` | ✅ |
| `sub_1400AD598` | 143 | Wrapper `MoveFileTransactedW` | ✅ |
| `sub_1400ADF78` | 146 | Wrapper `GetFileAttributesTransactedW` | ✅ |
| `sub_1400BA33C` | 314 | Wrapper `RegCreateKeyTransactedW` | ✅ |
| `sub_1400BA478` | 144 | Wrapper `RegDeleteKeyTransactedW` | ✅ |
| `sub_1400BA508` | 187 | Wrapper `RegOpenKeyTransactedW` | ✅ |
| `sub_14000EA30` | 454 | Arranque (init thread-local) | ✅ |
| `sub_14000E6E0` | — | Blocklist de caminhos | ✅ (sessão anterior) |
| `sub_14000A350` | 280 | Limpeza de ficheiro temporário + log | ✅ |
| `sub_14001B710` | 234 | Destructor: `TerminateThread` + `sc stop revoprocessdetector` | ✅ |
| `sub_14001DED0` | 469 | Apaga `onrestart.dat` + log | ✅ |
| `sub_14003AD80` | 832 | Special folders (`Programs`/`Startup`/`Favorites`) | ✅ |
| `sub_14004C9A0` | — | Log estruturado (`__FILE__`, `__LINE__`) | ✅ |
| `sub_14002E4E0` | 2588 | Rotina grande (por identificar) | 🟡 |

## 6. Decisões pendentes para o KitLugia

| # | Proposta | Custo | Benefício | Recomendação |
|---|---|---|---|---|
| 1 | Apagar para **lixeira** via `SHFileOperationW` FOF_ALLOWUNDO | ~30 linhas | Utilizador recupera enganos | ✅ **fazer** |
| 2 | Log com origem (`ficheiro:linha`) | médio | Diagnóstico de "não apagou" | 🟡 opcional |
| 3 | Marcadores `ADCU`/`ADAU` por app | médio | Alvos AppData precisos sem varrer tudo | 🟡 após confirmar 1.2 |
| 4 | Scanner de `Classes\*` | alto | Apanha mais resíduos | ❌ caro e ruidoso para o nosso perfil |
| 5 | Take-ownership de registo | ~80 linhas | Limpa chaves órfãs | ❌ **não**: agressivo, e o nosso guard já é mais conservador |
| 6 | TxF | — | — | ❌ **nunca**: código morto no Revo + obsoleto no Win11 24H2+ |

---

## 7. Registo de problemas IDA (para não perder tempo)

| Sintoma | Causa | Solução |
|---|---|---|
| `ModuleNotFoundError: ida_strings` | Removido no IDA 9 | Não importar |
| `IDA could not open the database: access denied` | Base `.id0/.id1` obsoleta | Apagar antes de reanalisar |
| Crash `0xC0000005` ao abrir | Base parcial de run anterior | `rm -f *.id0 *.id1 *.id2 *.nam *.til` |
| `idautils.Entries()` devolve 2-tuples no IDA 9 | API mudou | Iterar por `ord` e `name`, guard `kind` |
| `ida_idaapi.cvar_t` não existe | API removida no 9 | Usar `ida_search.find_first(pat, 0, <cvar>)` — **mas** também falhou; a via fiável é `ida_bytes.get_bytes(seg)` + `.find()` em Python |
| `ida_segment.get_segm_end` não existe | API removida | `ida_segment.getseg(ea).end_ea` |
| Script termina com exit=1 sem erro | Exceção engolida | Envolver tudo em `try/except` + `traceback.format_exc()` para ficheiro |
| `find_all` devolve "AUSENTE" para tudo | `cvar_t` em falta | Confirmei com parser de PE: os EAs **existem** |

> **Nota de execução:** `-S` precisa de caminho explícito; o output do script tem de ir
> para ficheiro com escrita **progressiva** (`flush()` a cada linha), senão perde-se tudo
> se o IDA crashing a meio. `nohup idat.exe ... &` sobrevive ao fim da chamada do shell.
