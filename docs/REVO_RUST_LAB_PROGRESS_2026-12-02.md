# Revo RS Lab â€” progresso do protÃ³tipo

Atualizado em 2026-12-02. Projeto independente: `revo-rs-lab/`.

## O que jÃ¡ existe

- CLI Rust Release e biblioteca (`windows-sys 0.61.2`), separados do `rust_native`
  do KitLugia.
- Scanner Registry read-only com HKCU/HKLM, views nativa/32/64, recursÃ£o,
  igualdade/substring, matching independente de subkey/value/data, exclusÃµes,
  profundidade, limite de candidatos e cancelamento cooperativo.
- DecodificaÃ§Ã£o `REG_SZ`, `REG_EXPAND_SZ` (matching no texto expandido) e
  `REG_MULTI_SZ`; preserva tipo e bytes brutos em hexadecimal.
- JSON com contadores e metadados suficientes para auditar cada correspondÃªncia.
- Test fixtures sob `HKCU\Software\RevoRsLab\Tests`; o cleanup de fixtures Ã©
  executado pelo `Drop` dos testes. Nenhum write Ã© feito em roots reais.

## VerificaÃ§Ã£o medida

| VerificaÃ§Ã£o | Resultado |
|---|---:|
| `cargo fmt --check` | PASS |
| `cargo test` | 11/11 PASS |
| `cargo clippy --all-targets -- -D warnings` | PASS |
| `cargo build --release` | PASS |
| Scan real de `HKLM\\...\\Uninstall` / 7-Zip / view 64 | 697 chaves, 13.196 valores, 6 candidatos |
| Mesmo root / view 32 | 525 chaves, 10.962 valores, 0 candidatos 7-Zip |
| TreeViewer 2.2.0 | MSI extraÃ­do isoladamente; sua entrada ARP foi encontrada no scan |
| Process Monitor 4.13 durante scan 7-Zip | 31.585 eventos Registry; 0 operaÃ§Ãµes de mutaÃ§Ã£o |
| Perfil `general`, termo 7-Zip, depth 4 | 168.700 chaves, 315.566 valores, 9 candidatos, 1 root ausente |
| Perfil `classes`, termo 7-Zip, depth 3 | 217.004 chaves, 232.878 valores, 6 candidatos, 22,3 s |
| Perfil `extended`, termo 7-Zip, depth 3 | 5.023 chaves, 18.889 valores, 0 candidatos, 5 acessos negados |
| Matcher `sub_140183590` inicial, Uninstall + 7-Zip | 71.944 chaves, 225.261 valores, 1 caminho correspondente |

O teste de 7-Zip confirmou a subkey `7-Zip`, `DisplayName`, `DisplayIcon`,
`InstallLocation`, `UninstallString` e `QuietUninstallString`. O scanner nÃ£o
iniciou `Uninstall.exe`, nÃ£o apagou chaves e nÃ£o alterou o produto instalado.

O Procmon capturou 758 `RegOpenKey`, 1.397 `RegEnumKey`, 13.893
`RegEnumValue` e 14.000 `RegQueryValue`. TambÃ©m registrou 27 `RegCreateKey`,
mas todos com `REG_OPENED_EXISTING_KEY` e acesso somente leitura, e 29
`RegSetInfoKey` com `KeySetHandleTagsInformation` (tag de handle do Windhawk,
nÃ£o alteraÃ§Ã£o de dados da chave). NÃ£o houve `RegSetValue`, `RegDelete*`, nem
criaÃ§Ã£o de chave (`REG_CREATED_NEW_KEY`). Os ficheiros PML/CSV temporÃ¡rios
foram removidos apÃ³s a verificaÃ§Ã£o; apenas os contadores foram preservados.

## Revo real disponÃ­vel para comparaÃ§Ã£o

- `winget` identifica Revo Uninstaller Free 2.7.5 instalado em
  `C:\Program Files\VS Revo Group\Revo Uninstaller\RevoUnin.exe`.
- O binÃ¡rio estÃ¡tico usado na engenharia reversa principal Ã© Revo 2.7.2; a
  diferenÃ§a de versÃ£o precisa ser considerada em qualquer comparaÃ§Ã£o dinÃ¢mica.
- Foi tentada a entrada `/forcedfolder` com `C:\Program Files\7-Zip`, mas a
  instÃ¢ncia permaneceu sem janela visÃ­vel. Foi encerrada sem executar uninstall
  ou limpeza. Portanto, ainda nÃ£o hÃ¡ comparaÃ§Ã£o dinÃ¢mica de candidatos Revo vs.
  Rust concluÃ­da.
- O TreeViewer Ã© uma aplicaÃ§Ã£o cientÃ­fica de Ã¡rvores, nÃ£o uma ferramenta de
  Registro; foi usado apenas como aplicativo de laboratÃ³rio para validar a
  entrada de instalaÃ§Ã£o/ARP. Para a prÃ³xima comparaÃ§Ã£o funcional, usar um
  programa instalado e o fluxo de leftovers/Forced Uninstall do Revo sem
  confirmar remoÃ§Ã£o.

## LimitaÃ§Ãµes que bloqueiam alegar paridade

1. Case-insensitive agora usa `CompareStringOrdinal`/`FindStringOrdinal`,
   aproximando `StrCmpIW`/`StrStrIW`; casos-limite ainda precisam de comparaÃ§Ã£o
   dinÃ¢mica com o Revo.
2. O matcher de segmentos `sub_140183590` já foi implementado em versão
   inicial: consome cada segmento/padrão no máximo uma vez e exige uma
   quantidade configurável de matches. Faltam comparar todos os callsites e
   parâmetros reais.
3. Os perfis `general`, `classes` e `extended` jÃ¡ tÃªm roots iniciais, mas falta
   completar todas as chamadas, roots MSI, Services, TaskCache e AppModel e
   validar os limites reais de cada passagem.
4. Falta pÃ³s-processamento, classificaÃ§Ã£o/estados da Ã¡rvore e comparaÃ§Ã£o
   dinÃ¢mica de falsos positivos.
5. Sem GUI, processo de uninstall, backup ou remoÃ§Ã£o.

## PrÃ³ximo marco

Próximo: expandir os roots por callsite e validar a implementação do matcher
de segmentos com o Revo. Em paralelo,
concluir um ensaio manual controlado com Revo 2.7.5: abrir o scanner de
leftovers para um programa de teste e parar antes de qualquer aÃ§Ã£o destrutiva.
SÃ³ depois comparar os candidatos e ajustar o algoritmo.


