# Revo RS — aplicativo de teste

## Executar

Abra `target\release\revo-rs-lab.exe`.

1. Informe o nome do aplicativo ou um termo (por exemplo, `7-Zip`).
2. Escolha a família `Geral`, `Classes` ou `Estendido`.
3. Clique em **Iniciar análise** e aguarde o relatório.
4. Use **Copiar logs** para copiar o relatório completo para a área de transferência.

## Segurança e escopo desta versão

- O scanner só abre chaves do Registro com `KEY_READ`.
- Não existe botão nem rotina de desinstalação, limpeza, exclusão ou alteração do Registro.
- A análise roda em uma thread separada para manter a janela responsiva.
- A caixa de resultados limita a visualização a 55 mil caracteres; **Copiar logs** copia o relatório completo.
- O perfil Geral é o melhor primeiro teste. `Classes` e `Estendido` podem levar mais tempo e retornar muitos candidatos.
- Os perfis são famílias parciais reconstruídas por engenharia reversa; não equivalem aos modos Safe/Moderate/Advanced do Revo.

## Limitações conhecidas

- Esta é uma primeira GUI de validação, não um substituto funcional do Revo.
- Ainda não implementa correlação MSI completa, classificação da árvore, cancelamento visual, monitoramento de instalação ou comparação dinâmica automatizada com o Revo.
- Os candidatos são evidências para inspeção, não uma recomendação automática de remoção.
