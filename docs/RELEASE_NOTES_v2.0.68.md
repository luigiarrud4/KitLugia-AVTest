# KitLugia v2.0.68

Esta versão reúne a atualização das páginas de aplicativos e limpeza, melhorias no scanner nativo em Rust, ajustes de memória e latência, evolução do Dashboard e integrações de mídia inicializável.

## Destaques

### Aplicativos e desinstalação

- Melhorias de responsividade na página Apps: enumeração, metadados, ícones, logs, resíduos e listas passam a usar processamento em segundo plano e publicação em lotes menores na interface.
- Datas de instalação enriquecidas com consulta MSI (`MsiGetProductInfoW`) quando o Registro não fornece a informação; a interface identifica quando a data é estimada.
- Menus de contexto padronizados para Programas, Portáteis e Bloatware UWP, com ações específicas para cada tipo de item e ícones coloridos.
- Escopo de Portáteis mais seguro: somente C: vem marcado inicialmente; unidades adicionais ficam disponíveis para seleção explícita.
- Proteção contra remoção de resíduos de aplicativos ainda instalados, diretórios compartilhados e candidatos cuja identificação não é suficientemente confiável.
- Scanner MFT de portáteis com caminho nativo em Rust, filtros de prefixo/subárvore e fallback para os scanners gerenciados quando necessário.
- Avanços no fluxo de desinstalação e na paridade de detecção de resíduos, com protótipo de pesquisa separado e somente leitura.

### Limpeza e diagnóstico de bloqueios

- Reorganização da página Cleanup por categorias e descrições mais claras do que cada operação examina ou remove.
- Correções de escopo para Prefetch e thumbnails, além de proteção contra falso positivo de entradas MSI como programas órfãos.
- Melhor tratamento de limpeza parcial: itens bloqueados/ignorados são informados sem transformar uma operação parcialmente concluída em falha total.
- Diagnóstico de arquivos bloqueados integrado ao Restart Manager, com enriquecimento opcional por APIs Rust para identificar processos responsáveis.
- O diagnóstico não encerra processos, não fecha handles e não descarrega drivers automaticamente; orienta o usuário a fechar o aplicativo responsável.
- Melhorias de desempenho na limpeza TEMP, com menos atualizações de progresso e remoção de espera artificial por arquivo.

### Memória e latência

- Evolução dos modos Direto, Cérebro e Adaptativo do RAM Limiter, preservando o algoritmo histórico do modo Direto e mantendo o controlador azul separado e reversível.
- Controlador Adaptativo baseado em pressão de memória e métricas por PID, com proteção de processo em primeiro plano e restauração condicional da prioridade original.
- Painel de latência reformulado para medir o despertar do scheduler e testar uma alteração real de Core Parking no plano AC.
- Ajuste A/B mantido somente quando a medição demonstra melhora; backup exato e reversão protegida contra alterações feitas posteriormente pelo usuário ou por outro software.
- Remoção de toggles de Registro sem benefício universal comprovado; o relatório diferencia latência de scheduler de ping, áudio e latência física de entrada.

### Dashboard e interface

- Prévia do conteúdo WPF real das páginas nos cards do Dashboard, com rolagem vertical própria e cache limitado a duas capturas.
- A prévia agora aguarda 1,5 segundo de hover sem movimento significativo antes de renderizar.
- Indicador circular de progresso preservado como controle reutilizável `HoverProgressRing` (20 × 20 px), sem ser exibido no Dashboard.
- Melhorias visuais e de consistência em menus, botões, terminal, notificações, console e páginas de serviços, partições, Rufus, Winboot e configurações da bandeja.

### Mídia inicializável e ferramentas

- Integração do fluxo Hop Shrink com recursos incorporados e documentação de preparação/operação offline.
- Integração do componente de imagem UEFI:NTFS do Rufus como recurso do Core, mantendo o código-fonte upstream separado em submódulo e os avisos/licenças correspondentes.
- Ajustes nas rotinas de Winboot, mídia inicializável e ferramentas relacionadas.

## Verificações registradas

- DashboardLatencyAudit: 50 PASS / 0 FAIL.
- CleanupSafetyAudit: 21 PASS / 0 FAIL.
- PortableMftRustAudit: 7 PASS / 0 FAIL.
- StartupManagerAudit: 8 PASS / 0 FAIL.
- RamLimiterBench: 16 verificações estáticas aprovadas.
- Rust nativo: 23 testes aprovados; 5 testes que exigem acesso elevado ao volume bruto permanecem ignorados.
- AppsPageVis: 52 verificações aprovadas e 1 falha auxiliar conhecida na cobertura de `InstallLocation` (909/1.131); não é apresentada como aprovação integral.

Os números acima são dos harnesses documentados durante o desenvolvimento. Não significam que todos os fluxos destrutivos, hardware, reinicialização ou interfaces tenham sido validados manualmente nesta publicação.

## Compatibilidade e segurança

- O pacote continua framework-dependent e requer o .NET Desktop Runtime correspondente.
- Operações de limpeza e ajustes de sistema mantêm escopo explícito; diagnósticos de bloqueio não finalizam processos automaticamente.
- O componente Rufus/UEFI:NTFS mantém os avisos e licenças upstream no repositório.
