# Investigação — RAM do kit em idle (18/11/2026)

**Pedido do usuário:** "o uso de RAM do kit em idle [87,3 MB] fica subindo se clicar
algumas vezes na página; nos docs já foi discutido que conseguimos manter ~66 MB".
Depois: "pode manter o limite de 140 — o que aumentou foi o uso padrão em idle; sei
que faz operações em segundo plano, mas é estranho ficar subindo".

**Veredito: NÃO há vazamento.** O idle é estável (medido ao vivo). O que sobe ao
clicar é WorkingSet transiente de carga de página, não memória commitada crescendo.

---

## 1. O que foi medido (números reais)

### 1.1 Kit vivo em idle (amostragem do processo real)

Lançado o `KitLugia.GUI.exe` Release e amostrado `WorkingSet64` / `PrivateMemorySize64`
/ `HandleCount` / `Threads` via `Get-Process` em loop (script PowerShell). MonitorTick
= 30 s, então 120 s cobre ~4 ciclos.

| Janela | Private MB | WorkingSet MB | Handles | Threads |
|---|---|---|---|---|
| 0–60 s | 103→104 (plano) | ~150 | ~905 | 28→26 |
| +120 s (4 ciclos) | 103→105 (ruído +2) | 150→152 | ~905 | ~24 |

O pico inicial (WS 201→95→155→142 nos primeiros 20 s) é o **startup assentando**
(intro, cargas iniciais, GC). Depois disso: **Private bytes plano, handles constantes,
threads estáveis**. Nada acumula em segundo plano.

### 1.2 Carga real da aba Programas (`tests/AppsLoadSim`)

O `PagesBench loaded` só levanta o evento `Loaded` — mas a carga pesada do AppsPage
(~1100 programas + ícones + enriquecimento + MFT) é disparada por **clique na aba**
(`MainTabs_SelectionChanged → LoadPrograms`), não pelo `Loaded`. Por isso o bench nunca
reproduzia os "+200 MB". O `AppsLoadSim` invoca `LoadPrograms()` por reflexão e amostra
memória/CPU no tempo:

| Métrica | Valor (1116 programas) |
|---|---|
| Pico managed (heap .NET) | 17,4 MB (Δ14,9) |
| Pico WorkingSet | 151 MB (baseline WPF ≈ 89 MB) |
| Pico CPU | 264% de 1 core (≈2,6 cores / 13% dos 20) — burst ~3 s |
| Após Cleanup+GC | managed cai a 4,7 MB (libera 12,7 MB) |

### 1.3 Piso de WorkingSet após o trim (`tests/IdleTrimFloor`)

Reproduz a sequência exata de `MainWindow.CleanupAndNavigate`
(`GC.Collect(MaxGeneration, Optimized, true)` + `WaitForPendingFinalizers` +
`MemoryHelper.TrimWorkingSet`/`EmptyWorkingSet`):

| Estado | WS | Trim dispara (gate 70)? |
|---|---|---|
| Idle (Dashboard) | 108,5 MB | SIM |
| Após GC+Trim | 5,1 MB (devolveu 103) | — |
| Após Services+Tweaks+Apps | 163,9 MB | SIM |
| Após Cleanup+Trim | 28 MB (devolveu 136) | — |

O piso headless (5–28 MB) é artificialmente baixo (nada renderiza continuamente);
em produção a página ativa mantém ~66 MB residentes. **`EmptyWorkingSet` devolve RAM
de verdade** — é o que produzia o número "66 MB" que o usuário lembrava.

### 1.4 53 páginas (`tests/PagesBench loaded`)

Soma do retido managed (todas vivas): **12,3 MB**. Nenhuma página > 1,3 MB. Nenhum
`sobra3` > 512 KB (StoreRemakePage 3,6 MB confirmado **NÃO-vazamento** pelo árbitro
`--root`: "libera normalmente — era trabalho pendente do WPF"). Maiores picos de
layout (CPU UI thread): PrivacyPage 275 ms, RepairsPage 273 ms.

---

## 2. O que foi descartado por inspeção (tudo limitado)

- **`ConsoleManager.Logs` / `LogStore._ring`**: anel em memória com teto rígido de
  20.000 linhas (~3 MB); arquivo em disco rotaciona (64 MB). Não cresce sem limite.
- **`_processProfiles`** (ConcurrentDictionary): podado por `PruneDeadProcessProfiles`
  (só age se Count > 60; remove perfis com `LastSeenTick` mais velho que 60 ticks).
- **Handles de `Process`**: os **5** loops `foreach (var proc in GetCachedProcesses())`
  (TrayIconService 2602/3376/3594/4956/5565) têm `finally { proc.Dispose(); }`
  (2612/3409/3644/5013/5622). `GetCachedProcesses()` = `Process.GetProcesses()` (sem
  cache real); cada chamada cria objetos novos e todos são descartados.
- **`LogStats`**: escreve CSV em disco com rotação (2 MB), não acumula em RAM.
- **NotificationHistory**: limitado a 50 itens.

O loop de fundo (`MonitorTick`/`RunMonitorCycle`) não vaza.

---

## 3. Conclusão — por que "sobe ao clicar" e o baseline parece maior

1. **O "66 MB" era o WorkingSet logo após um trim.** `EmptyWorkingSet` derruba o WS
   a ~66 MB. O commit real do kit (**PrivateBytes ~104 MB**) é estável e é maior que
   na era dos 66 MB porque hoje rodam mais subsistemas de fundo (GameBoost engine,
   DownloadBoost, Firemin, ProBalance, monitor de rede) do que naquela época.

2. **O "sobe ao clicar" é WorkingSet transiente, não leak.** Cada clique constrói uma
   página nova (**não há cache de páginas** no MainWindow) + carrega dados. O
   AppsPage/Programas sozinho adiciona ~60 MB de WS. Com gate 140, o trim só devolve
   isso quando o WS passa de 140 — entre cliques fica acumulado no WS. O PrivateBytes
   (memória real) não cresce assim.

**Não há nada vazando para corrigir.** O Gerenciador de Tarefas mostra o WorkingSet
flutuando com a carga das páginas + o gate 140 que não o apara em idle.

---

## 4. Decisão do gate de trim (mantida em 140)

`UiPerformance.PostNavTrimThresholdMb` controla o único auto-trim do próprio kit
(pós-navegação em `MainWindow.CleanupAndNavigate`; os outros `EmptyWorkingSet` no
TrayIconService/MemoryOptimizer são para processos **externos** — RAM limiter).

- Histórico: 90 MB mantinha ~60–80 MB (sessão 18/08 do AGENTS.md); subiu para 140 MB
  para não despaginar a página nova em SSD lento.
- Nesta sessão chegou-se a testar 70 MB (para mirar ~66 MB), mas **o usuário decidiu
  manter 140** — o foco era investigar o crescimento, não baixar o gate.
- **Estado final: 140 MB** (revertido). Comentário no código registra a decisão.

Tradeoff documentado: gate baixo em SSD muito lento pode dar micro-travada no 1º
clique pós-navegação (o delay de 4 s, `PostNavTrimDelayMs`, mitiga). Não adicionar
trim periódico sem gate de idle — o usuário já rejeitou CPU constante.

---

## 5. Mudanças de código desta sessão

| Arquivo | Mudança |
|---|---|
| `KitLugia.GUI/UiPerformance.cs` | Gate 140→70→**140** (revertido); comentário atualizado com a decisão de 18/11. |
| `KitLugia.GUI/Helpers/ProgramIconHelper.cs` | `GetGenericIcon()` agora cacheia `_genericIcon` estático (evita ~1100 bitmaps iguais por carga do AppsPage). |
| `tests/PagesBench/Program.cs` | Corrigido crash na linha 141: `.Max()` em sequência vazia quando todas as páginas dão `assenta=-1` (guarda `Any`/`Count`). |
| `tests/AppsLoadSim/` (novo) | Harness que dispara `LoadPrograms` real e amostra managed/WS/CPU no tempo. |
| `tests/IdleTrimFloor/` (novo) | Harness que mede o piso de WS após o trim de navegação e se o gate dispara no idle. |

Build GUI+Core: **0 avisos / 0 erros**. Harnesses de regressão: AnimCheck 44/0,
ui_style_audit SAIDA 0, autoclean 35/0, AppsScanCheck ok, RecycleBinAudit 18/0.

> Nota: o exe em `bin/Release` ficou travado pela instância elevada aberta para a
> medição (PID 39744, não encerrável de shell não-elevado). O **source está 140**;
> fechar o kit e rodar `dotnet build KitLugia.GUI -c Release` atualiza o binário.
> Verificação do compile feita com `-o <temp>` (0/0) enquanto o exe estava locked.

---

## 6. Como reproduzir a medição

```bash
# Carga real da aba Programas (memória + CPU no tempo):
dotnet run --project tests/AppsLoadSim -c Release -- --seconds 40

# Piso de WS após o trim + se o gate dispara no idle:
dotnet run --project tests/IdleTrimFloor -c Release

# 53 páginas (retenção/leak):
dotnet run --project tests/PagesBench -c Release -- loaded --cap 3000
dotnet run --project tests/PagesBench -c Release -- --root StoreRemakePage --once --wait 3

# Kit vivo em idle (WS/Private/Handles por 120 s): lançar o exe Release e
# amostrar Get-Process em loop via script .ps1 (bash come o $_ — usar arquivo).
```

---

## 7. Ressalvas honestas

- A amostragem ao vivo foi de ~3 min em idle puro. Um crescimento muito lento
  (horas) não foi coberto; mas handles/Private flat em 4 ciclos do MonitorTick
  descartam vazamento por tick.
- O crescimento **ao clicar** não foi reproduzido ao vivo (sem automação de clique);
  foi inferido dos harnesses (AppsLoadSim/IdleTrimFloor) que medem a carga de página
  isoladamente. A conclusão "WS transiente, não leak" baseia-se nisso + no idle estável.
- `PrivacyPage` levantou `ArgumentNullException('source')` absorvida no `Loaded`
  durante o bench (provável artefato do harness sem DataContext); não crasha. Fica
  como suspeita para investigar com a página renderizada de verdade.
- O piso de WS do `IdleTrimFloor` (5–28 MB) é headless; o valor de produção (~66 MB
  pós-trim) vem da página ativa residente, não foi medido ao vivo nesta sessão.