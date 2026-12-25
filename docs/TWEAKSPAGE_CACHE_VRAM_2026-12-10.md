# Tweaks principais: cache L2/L3 e VRAM

## Alterações

- O início da `TweaksPage` agora reúne os ajustes de cache L2, cache L3 e VRAM dedicada por GPU.
- L2 e L3 têm controles independentes. Cada um detecta o tamanho correspondente via `Win32_Processor`, grava o valor em KB no Registro e confirma a gravação antes de informar sucesso.
- Desativar cada cache remove somente o respectivo valor (`SecondLevelDataCache` ou `ThirdLevelDataCache`) e confirma a remoção.
- O estado inicial mostra os valores detectados na CPU e os valores atualmente gravados no Registro.
- VRAM continua sendo ajustada individualmente por GPU, com o estado relido após cada alteração; o painel dinâmico foi movido para o bloco principal.
- `L3Cache` foi incluído no `TweakRegistry`, permitindo que a opção de manter tweaks ativos após reinicialização também reaplique o ajuste L3.

## Validação

- `KitLugia.GUI` compilou com **0 avisos e 0 erros**, usando uma pasta de saída isolada porque o processo `KitLugia.GUI` (PID 6256) mantinha a DLL da pasta Debug em uso.
- O XAML da página foi validado como XML e `git diff --check` não apontou erros de whitespace.
- `UiShotHarness` renderizou `TweaksPage` em 1440×1000 sem exceções; os controles novos e o adaptador NVIDIA foram conferidos na captura.
- Os handlers verificam o estado real do Registro antes de atualizar a interface e restauram o toggle quando a operação falha.

## Observação

Os valores de cache são ajustes de compatibilidade no Registro do Windows e podem exigir reinicialização para que o sistema os considere. O valor exibido como aplicado representa a gravação confirmada no Registro, não uma medição de ganho de desempenho.
