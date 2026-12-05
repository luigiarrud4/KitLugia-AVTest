# Revo-RS Lab

Laboratório experimental independente para estudar e, futuramente, reproduzir partes do scanner do Revo Uninstaller em Rust.

**Estado:** investigação do Revo em andamento. Nenhum aplicativo foi implementado ainda.

## Escopo inicial previsto

- Scanner de Registro estritamente read-only.
- Resultados auditáveis em JSON/JSONL.
- Testes determinísticos com fixtures próprias.
- Sem exclusão de arquivos/chaves, alteração de ACL/owner, drivers ou operações privilegiadas.

A implementação só começa depois de fechar e documentar as lacunas prioritárias da engenharia reversa. Consulte `../../docs/REVO_RUST_PROTOTYPE_READINESS_2026-12-02.md`.
