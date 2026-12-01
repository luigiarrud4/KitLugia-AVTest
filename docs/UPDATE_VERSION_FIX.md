# UpdatePage — por que o kit dizia "já está atualizado" estando antigo

Relato do tester: a partir da 2.0.66 a página de Atualizações passou a dizer que o kit já
estava atualizado mesmo em instalações antigas.

## Como a decisão funciona hoje

Duas fontes de versão são comparadas:

| lado | fonte | exemplo |
|---|---|---|
| local | `Assembly.GetExecutingAssembly().GetName().Version` (UpdatePage) | `2.0.66.0` |
| remoto | `tag_name` da release, passado por `ParseVersion` | `2.0.66` |

## Os 3 defeitos encontrados (todos podiam produzir "atualizado" falso)

### 1. Tag ilegível virava `1.0.0` — o único caminho que mente para *qualquer* versão
`ParseVersion` terminava com `return new Version("1.0.0")`. Qualquer tag que o regex
`^\d+\.\d+\.\d+` não pegasse (ex.: `Update`, `Release 2.0.66`, `hotfix-66`, tag vazia por
cache corrompido) fazia `latest = 1.0.0`. Como toda instalação é `> 1.0.0`, a página caía no
`else` e anunciava **"✅ KitLugia está atualizado!"**. Era o único caminho do código capaz de
dizer "atualizado" para uma versão antiga — o suspeito principal do relato.

**Corrigido**: `ParseVersion` devolve `Version?` (`null` = não reconhecida). Tag ilegível agora
aparece como aviso laranja *"Não consegui ler a versão da release ('X'). Baixe manualmente."*
O mesmo vale para `GitHubUpdater.CheckForUpdatesAsync` (usado pelo `--auto-update`).

### 2. `2.0.66` (tag) nunca é igual a `2.0.66.0` (assembly)
O `Version` do .NET trata a revisão ausente como `-1`, então `2.0.66.0 > 2.0.66` é **true**.
A comparação `latest > current` ficava assimétrica: com a *mesma* versão instalada, o app se
considerava "mais novo que a release". Dependendo do empacotamento (3 vs 4 partes), a conta
erra para os dois lados.

**Corrigido**: `Normalizar(v)` nivela as duas versões em 4 partes antes de comparar
(`2.0.66` → `2.0.66.0`), em `UpdatePage` e em `GitHubUpdater`.

### 3. A tela escondia contra o que comparou
Na branch de "atualizado" a página sobrescrevia os dados reais da release:

```csharp
LatestVersionText.Text = GetCurrentVersion().ToString();   // sua versão como se fosse a do GitHub
LatestDateText.Text    = "Você já está na versão mais recente";
LatestSizeText.Text    = "N/A";
ReleaseNotesText.Text  = "Nenhuma atualização disponível no momento.";
```

Ou seja: o usuário via a *própria* versão no campo "versão mais recente", sem como perceber
que a checagem tinha falhado. Além disso a caixa "Versão Atual" vinha de
`SmartVersionDetector.GetCurrentAssemblyVersion()` (que usa `GetEntryAssembly()` e devolve
`1.0.0` quando o processo não é o exe do kit), podendo mostrar `v1.0.0` enquanto o banner
dizia `2.0.62`.

**Corrigido**: os campos de release não são mais sobrescritos; a caixa "Versão Atual" usa o
assembly da própria página; e entrou a data do build.

## Estados agora exibidos

| situação | mensagem | botão Atualizar |
|---|---|---|
| `latest > local` | 🚀 Atualização disponível: `<nome>` (você tem vX) | habilitado |
| `latest == local` | ✅ KitLugia está atualizado! (vX, release de dd/MM/yy) | desabilitado |
| `latest < local` | 🔧 Seu build (vX) é mais novo que a release publicada (tag) | desabilitado (link manual) |
| `latest == local` mas release publicada >6 h depois do build | ⚠️ Versão igual, mas a release de `<data>` é mais nova que seu build de `<data>`. Se a última atualização falhou, use Reinstalar. | Reinstalar |
| tag ilegível | ⚠️ Não consegui ler a versão da release ('tag'). Baixe manualmente. | desabilitado (link manual) |

O caso do aviso de 6 h é a rede de segurança do relato: se o arquivo instalado é antigo mas a
versão carimbada coincide, o usuário é avisado em vez de receber "atualizado".

### 4. Tag com 4 partes era truncada
`ParseTag` tentava primeiro o regex `^\d+\.\d+\.\d+`, então uma release `v2.0.66.1` virava
`2.0.66` e um build `2.0.66.0` se declarava atualizado. Agora o parse direto (4 partes) vem
primeiro; os regexes só entram quando o texto tem sufixo (`v2.0.66-beta`).

## Onde a regra vive agora

`KitLugia.Core/UpdateDecision.cs` — `UpdateDecision.Avaliar(local, tag, dataBuild, dataRelease, nomeRelease)`
devolve `UpdateState` + mensagem + flags de botão. A página só traduz estado → cor/visibilidade,
e `GitHubUpdater` reusa `UpdateDecision.ParseTag`/`Normalizar` (antes cada arquivo tinha a sua
cópia, e a cópia divergia).

## Como testar sem publicar

`tests/UpdateProbe` reproduz a lógica da página (parse + normalização + datas) e consulta a
API real:

```bash
dotnet run --project tests/UpdateProbe -c Release
# e, simulando uma instalação antiga (single-file, igual ao deploy):
dotnet publish tests/UpdateProbe/UpdateProbe.csproj -c Release -o /tmp/up55 \
  -p:PublishSingleFile=true -p:SelfContained=false -p:Version=2.0.55 -p:AssemblyVersion=2.0.55.0
/tmp/up55/UpdateProbe.exe
```

Resultados medidos (release real = `v2.0.66`): local 2.0.55 → **ATUALIZAR**; 2.0.66 →
**ATUALIZADO**; 2.0.70 → **build local à frente**. Antes da correção o caso 2.0.66 saía como
"local mais novo que a release" e o caso de tag ilegível saía como "atualizado".
