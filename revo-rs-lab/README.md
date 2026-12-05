# Revo RS Lab

ProtÃ³tipo independente em Rust para reconstruir, medir e comparar partes do
scanner de resÃ­duos do Revo Uninstaller. NÃ£o Ã© ainda um substituto do Revo.

## Estado atual â€” R0

- EnumeraÃ§Ã£o recursiva de chaves/valores com `RegOpenKeyExW`, `RegEnumKeyExW`,
  `RegEnumValueW` e `RegQueryValueExW`.
- Hives HKCU/HKLM e registry views nativa, 32-bit e 64-bit explÃ­citas.
- Matching independente de nome de subchave, nome de valor e dados.
- Matcher de segmentos de caminho inspirado em `sub_140183590`: comparação
  exata ordinal ignore-case e consumo de cada padrão uma única vez por caminho.
- Modos `equals` e `contains`, sem misturar as duas semÃ¢nticas.
- `REG_SZ`, `REG_EXPAND_SZ` e `REG_MULTI_SZ`; preserva tipo e bytes originais
  (hex) na saÃ­da. NÃ£o interpreta `REG_BINARY`/DWORD como texto.
- ExclusÃµes por caminho, limite de profundidade/resultados e cancelamento
  cooperativo via API.
- SaÃ­da JSON auditÃ¡vel com caminho, hive, view, valor, tipo, bytes, texto/termo
  correspondentes, origem do match e profundidade.
- **Sem funÃ§Ãµes de apagar, renomear, alterar ACL ou escrever em hives reais.**
  Os Ãºnicos writes do cÃ³digo sÃ£o fixtures de teste criadas e removidas sob
  `HKCU\Software\RevoRsLabTests_<nonce>`.

## Build e testes (Windows)

```powershell
cargo fmt --check
cargo test
cargo build --release
```

Exemplo de consulta somente leitura:

```powershell
target\release\revo-rs-lab.exe --hive HKLM `
  --path 'Software\Microsoft\Windows\CurrentVersion\Uninstall' `
  --term '7-Zip' --view 64 --depth 3 --max 100

# FamÃ­lias de roots documentadas no Revo (nÃ£o equivalem aos rÃ³tulos dos modos UI)
target\release\revo-rs-lab.exe --profile general --term '7-Zip' `
  --term 'C:\Program Files\7-Zip' --depth 4 --max 500

# Matcher de segmentos de caminho (exige 2 segmentos distintos)
target\release\revo-rs-lab.exe --hive HKLM `
  --path 'Software\Microsoft\Windows\CurrentVersion' `
  --segment-term 'Uninstall' --segment-term '7-Zip' --segments 2
```

VÃ¡rios `--term` sÃ£o aceitos. A saÃ­da Ã© JSON no stdout.

## LimitaÃ§Ãµes conhecidas

- O matching case-insensitive usa `CompareStringOrdinal` e `FindStringOrdinal`,
  aproximando o comportamento ordinal de `StrCmpIW`/`StrStrIW`; ainda requer
  comparaÃ§Ã£o dinÃ¢mica de casos-limite antes de alegar paridade total.
- `REG_EXPAND_SZ` atualmente testa o texto expandido e mantÃ©m os bytes brutos
  para auditoria; validar dinamicamente a regra exata de expansÃ£o do Revo.
- O matcher de segmentos já existe, mas falta comparar seus resultados com
  todos os callsites reais de `sub_140183590`. Também faltam correlação MSI,
  classificação/seleção da árvore e a lista completa de roots/chamadas.
- GUI Win32 inicial em Rust: campo de busca, seletor de perfil, execução em
  thread separada, relatório e botão **Copiar logs**. Não há monitor de
  instalação, uninstall, backup ou limpeza.

## PrÃ³ximas etapas

1. ComparaÃ§Ã£o dinÃ¢mica com Revo 2.7.5 usando um app de laboratÃ³rio, sem iniciar
   o desinstalador nem confirmar qualquer limpeza.
2. Validar matching ordinal Windows e limites/erros de enumeração contra o Revo.
3. Adicionar perfis/roots documentados um por vez e comparar o matcher de
   segmentos com os callsites específicos.
4. Evoluir a UI e o fluxo de classificação/seleção. Remoção continuará fora do
   protótipo até existir uma fase específica, testada e autorizada.

Para executar a GUI compilada, abra `target\release\revo-rs-lab.exe`.
Consulte `APP_TESTING.md` para instruções e limites desta primeira interface.

Consulte `../docs/REVO_RUST_PROTOTYPE_READINESS_2026-12-02.md` e
`../docs/REVO_SCAN_PROFILES_AND_ROOTS_2026-12-02.md` para a evidÃªncia do Revo.


