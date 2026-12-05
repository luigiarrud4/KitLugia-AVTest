# Menu de contexto do Bloatware (AppX/UWP) — 05/12/2026

## O que mudou

A aba **Bloatware (UWP)** da `AppsPage` agora tem menu de clique direito próprio, separado dos menus de programas Win32 e aplicativos portáteis.

O menu usa o padrão compartilhado `KitContextMenuStyle`, `KitContextMenuItemStyle` e `KitContextMenuSeparatorStyle`: largura fixa de 292 px, altura máxima de 460 px e itens com 34 px. O `DataContext` acompanha o `PlacementTarget.DataContext`, portanto cada ação recebe o pacote exato da linha clicada. O `PreviewMouseRightButtonDown` seleciona e foca a linha antes de abrir o menu.

## Ações AppX/UWP

- **Abrir aplicativo:** inicia pelo `AUMID` usando `explorer.exe shell:AppsFolder\\{AUMID}`. Não tenta localizar ou executar um `.exe` dentro de `WindowsApps`, que pode ter aliases, permissões e estrutura diferentes.
- **Copiar nome do aplicativo:** copia o nome amigável.
- **Copiar identidade do pacote:** copia o `PackageFullName` (`PackageName` no modelo), útil para diagnóstico e PowerShell.
- **Copiar AUMID:** copia o identificador usado pelo shell para iniciar o app; informa quando o pacote não expõe um AUMID.
- **Desinstalar aplicativo:** reutiliza o fluxo existente do botão REMOVER, incluindo confirmação, remoção profunda, verificação heurística de resíduos e atualização da lista. Não introduz um segundo mecanismo de remoção.

## Ícones coloridos

Os ícones usam glifos da fonte nativa **Segoe MDL2 Assets**, cada um com uma cor semântica:

| Ação | Cor | Intenção |
|---|---|---|
| Abrir | Azul claro | Inicialização |
| Copiar nome | Azul | Texto/informação |
| Identidade do pacote | Roxo | Identidade AppX |
| AUMID | Verde-água | Identificador do shell |
| Desinstalar | Vermelho | Ação destrutiva |

Os glifos ficam dentro do cabeçalho de cada `MenuItem`; assim o estilo compartilhado mantém dimensões e hover estáveis sem perder a cor individual.

## Validação

- Build `KitLugia.GUI`: **0 avisos / 0 erros**.
- `AppsPageVis`: **38 OK / 1 FAIL**. Os novos testes confirmaram o recurso, dimensões fixas, estilo comum, binding do `DataContext` ao item clicado e as cinco ações com cabeçalhos de ícone.
- O único FAIL do harness continua sendo o critério auxiliar preexistente de maioria dos programas Win32 com local de instalação (`908/1130`); não está relacionado ao menu UWP.
- O harness não encontrou itens UWP dentro da janela de 20 s (aviso já previsto para processo frio), então não foi possível abrir o menu em uma linha real nessa execução. O XAML foi carregado e os recursos/handlers compilaram, mas a interação visual final ainda deve ser conferida com um pacote presente na máquina.
- `git diff --check`: sem erros de whitespace; os avisos apresentados são apenas conversões LF/CRLF em outros arquivos já modificados.

## Arquivos

- `KitLugia.GUI/Pages/AppsPage.xaml`
- `KitLugia.GUI/Pages/AppsPage.xaml.cs`
- `tests/AppsPageVis/Program.cs`
