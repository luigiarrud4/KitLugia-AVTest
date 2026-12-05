# AppsPage — padrão dos menus de clique direito (05/12/2026)

## Problema observado

A captura da aba Programas mostrava o menu de contexto antigo com aparência diferente
do menu da aba Portáteis. Cada menu usava um estilo próprio. O estilo de serviços também
mudava `FontWeight` durante o hover, alterando a largura natural medida do item e
podendo fazer o popup parecer que se esticava quando o ponteiro passava pelas opções.

## Padrão compartilhado

Os estilos reutilizáveis foram centralizados em `KitLugia.GUI/Themes/Menus.xaml`:

| Recurso | Responsabilidade |
|---|---|
| `KitContextMenuStyle` | Fundo, borda, tipografia, largura fixa e altura máxima do menu |
| `KitContextMenuItemStyle` | Altura fixa, alinhamento, padding, hover e seta de submenu |
| `KitContextMenuSeparatorStyle` | Divisores com espessura e espaçamento uniformes |

Dimensões adotadas:

- Menu: **292 px** de largura (`Width`, `MinWidth` e `MaxWidth`).
- Menu: **460 px** de altura máxima; conteúdo longo recebe rolagem vertical e não
  expande indefinidamente para fora da tela.
- Itens: **34 px** de altura fixa (`Height`, `MinHeight` e `MaxHeight`).
- Submenus continuam suportados pelo template, com seta e popup próprio.

O hover agora altera somente o fundo e a cor do texto. Não altera peso da fonte,
padding, altura ou largura; portanto, a dimensão do menu permanece estável durante
a navegação com o mouse.

## Aplicação na AppsPage

Os dois menus existentes usam os mesmos recursos:

- `ProgramsContextMenu`: abrir local, executar, Regedit, pesquisar, copiar informações
  (submenu), desinstalar e desinstalação silenciosa.
- `PortableContextMenu`: abrir pasta, executar, copiar caminhos e remover aplicativo
  portátil.

As ações e seus handlers foram preservados. Os recursos continuam declarados em
`AppsPage.xaml` dentro de `Page.Resources`; isso é intencional. Não mover os `MenuItem`
com handlers `Click` para `Style.Setters` ou `ItemContainerStyle`: há uma armadilha
conhecida do `PresentationBuildTasks`/`IStyleConnector` nesta página que já causou
IDs de conexão XAML duplicados e falha ao renderizar a lista.

## Como reutilizar em outro menu da AppsPage

Declare cada menu como recurso da página e aplique os três estilos:

```xml
<ContextMenu x:Key="MeuContextMenu" Style="{StaticResource KitContextMenuStyle}">
    <MenuItem Header="Abrir" Click="MeuHandler_Click"
              Style="{StaticResource KitContextMenuItemStyle}"/>
    <Separator Style="{StaticResource KitContextMenuSeparatorStyle}"/>
    <MenuItem Header="Copiar">
        <MenuItem Header="Nome" Click="CopiarNome_Click"
                  Style="{StaticResource KitContextMenuItemStyle}"/>
    </MenuItem>
</ContextMenu>
```

Aplicar `KitContextMenuItemStyle` explicitamente também aos filhos de submenus. Manter
os handlers no XAML dos recursos da página, nunca dentro de setters de estilo.

## Validação

- Build `KitLugia.GUI.csproj` em `OutDir` temporário: **0 avisos e 0 erros**.
- `git diff --check` dos arquivos de estilo e página sem erros.
- `AppsPageVis` ganhou verificações para os dois menus: recurso encontrado, largura
  fixa, altura máxima, uso do estilo comum e altura/estilo uniforme de todos os itens,
  inclusive os filhos do submenu de copiar informações.
- Execução do `AppsPageVis`: **30 verificações OK / 1 falha preexistente**. Os 12
  checks novos dos menus passaram (6 por menu). Lista de Programas carregou 1.131
  itens em 253 ms; 1.131/1.131 datas e 1.129/1.131 ícones; maior intervalo da UI
  thread 658 ms (limite 1.500 ms). A única falha foi a regra auxiliar de maioria de
  `InstallLocation` não vazio (909/1.131), sem relação com menus ou renderização.
