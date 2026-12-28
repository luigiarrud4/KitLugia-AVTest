# KitLugia — correções de encoding OEM e exportação do clipboard (27/12/2026)

## Contexto observado

O log da sessão de 27/12 mostrou duas falhas independentes do tray:

1. `System.NotSupportedException: No data is available for encoding 850` ao obter a codificação OEM usada para ler a saída de ferramentas nativas.
2. `CLIPBRD_E_CANT_OPEN (0x800401D0)` durante a cópia do log completo, seguida do fallback para arquivo depois de 10 tentativas.

A inicialização e o ícone da bandeja já estavam saudáveis; estas correções não alteram o fluxo de tray nem a instalação estável.

## 1. Codificação OEM (CP850)

**Causa:** `SystemUtils.GetOemEncoding()` chamava `Encoding.GetEncoding()` diretamente. No .NET moderno, as páginas de código legadas não ficam registradas automaticamente. Algumas rotinas (como BCD e PartitionManager) já registravam `CodePagesEncodingProvider`, mas o caminho compartilhado de `SystemUtils` não.

**Correção:** registrar `CodePagesEncodingProvider.Instance` no início de `GetOemEncoding()`, antes de consultar `CultureInfo.CurrentCulture.TextInfo.OEMCodePage` ou usar CP850 como fallback. O registro é idempotente e evita depender de qual rotina chamou o helper primeiro.

**Efeito esperado:** processos executados por `RunExternalProcessAsync` passam a decodificar a saída OEM com a página correta, sem a `NotSupportedException` de CP850.

## 2. Cópia do console / clipboard ocupado

**Causa observada:** a gravação era feita em thread STA, mas havia apenas 10 tentativas, não existia serialização entre pedidos de cópia simultâneos e o conteúdo era enviado com `Clipboard.SetText`.

**Correção:**

- serializar gravações por `SemaphoreSlim`, evitando que Ctrl+C e “copiar log completo” disputem o clipboard ao mesmo tempo;
- usar `Clipboard.SetDataObject(text, true)`, solicitando persistência independente do processo chamador;
- ampliar a recuperação para até 20 tentativas com espera progressiva limitada a 750 ms;
- manter toda a operação fora da thread de UI e preservar o fallback para `.txt` quando o clipboard continuar indisponível.

**Efeito esperado:** menos falhas transitórias `CLIPBRD_E_CANT_OPEN`, sem congelar a interface. Se outro programa mantiver o clipboard bloqueado por tempo prolongado, o Kit salva o texto em arquivo em vez de perder o conteúdo.

## Validação

- Build Release do projeto WPF/Core: concluído com 0 erros (1 aviso preexistente em `DiskIoGuard.cs:347`, variável `suspended` não usada).
- Build Debug concluído com 0 erros usando `IntermediateOutputPath=obj\DebugFresh\...`; o diretório intermediário Debug anterior continha cache WPF inconsistente e produzia colisão duplicada de `Pages/DiskConverterPage.baml` (`RG1000`). O cache antigo foi preservado.
- A compilação confirmou a disponibilidade do provider no target .NET 10; o teste funcional do helper e o teste de contenção concorrente do clipboard ainda precisam ser exercitados em runtime.
- Revisão do diff e `git diff --check`.
- A instalação de produção em `%LOCALAPPDATA%\KitLugia\App` não é sobrescrita; nenhuma publicação, commit ou push foi executado.

> A validação de contenção real do clipboard depende de outro processo manter o clipboard bloqueado durante o teste. Build e teste de encoding não substituem esse cenário de concorrência.