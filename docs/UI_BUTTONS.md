# Componentes reutilizáveis de interface

## Botão GitHub

O estilo `GitHubIconButtonStyle` fica em `KitLugia.GUI/Themes/Buttons.xaml` e pode
ser usado em qualquer página WPF do KitLugia. Ele herda o template vetorial de
`IconTextButtonStyle` e já configura o ícone Octocat, texto, dimensões e cores
inspiradas no GitHub.

Uso básico:

```xml
<Button Style="{StaticResource GitHubIconButtonStyle}"
        Click="OpenGitHub_Click" />
```

Para mudar o texto, tooltip ou espaçamento em uma instância, sobrescreva somente
a propriedade necessária:

```xml
<Button Style="{StaticResource GitHubIconButtonStyle}"
        Content="Ver código-fonte"
        ToolTip="Abrir o código-fonte no GitHub"
        Margin="0,0,8,0"
        Click="OpenSource_Click" />
```

O ícone é um `PathGeometry` vetorial definido como `IconGitHub` em
`KitLugia.GUI/Themes/Icons.xaml`; não depende de emoji ou fonte externa.
