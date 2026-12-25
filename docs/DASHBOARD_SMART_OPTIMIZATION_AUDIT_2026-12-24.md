# Dashboard — auditoria da Otimização Inteligente (1-Clique) — 24/12/2026

Pedido: verificar se os comandos da **Otimização Inteligente** do `DashboardPage`
(`BtnApplyCustomOptimization_Click` → `OptimizationOrchestrator.RunOptimizationAsync`)
são os mesmos da `TweaksPage` e se ela consegue realmente aplicar corretamente.

## Comparativo antes da correção

| Etapa do 1-clique | Comando usado | Equivalente na TweaksPage | Situação |
|---|---|---|---|
| Cache L2/L3 | `ApplyAutoCacheTweak()` (void) | `TryApplyAutoCacheTweak(out sizeKb)` | Mesmo método interno, mas sem conferir o retorno |
| Explorer | `ApplyLastClickTweak()` (`LastActiveClick=1`) | não existe toggle equivalente (TweaksPage usa `SetExplorerLaunchTo` no combo) | Tweak extra do orquestrador, mantido |
| Bing | `ApplyBingTweak()` | `ChkBing_Click` → `ApplyBingTweak()` + `IsBingDisabled()` | Mesmo comando; faltava confirmar |
| Plano de energia | `Toolbox.ImportAndActivateBitsumPlan()` | (não é da TweaksPage; é da OptimizationPage) | OK, mas o fallback não checava sucesso |
| "Agendamento de GPU" | `ApplyGamingOptimizations()` | `ChkGameMode_Click` → `ApplyGamingOptimizations()` | **Mesmo comando**, mas o texto dizia "Prioridade de Jogos e Agendamento de GPU" (na verdade é o Game Mode da GameBar) |
| Boot detalhado | `ApplyVerboseStatus()` (grava `VerboseStatus`) | `ChkVerboseStatus_Click` → `EnableVerboseStatus()` (grava `verbosestatus`, mesma chave no Registro) | Funcionalmente igual; alinhado para o mesmo método |
| VRAM | `ApplyGpuVramTweak(regPath, size)` (não persistia preferência PnP) | `SetVramTweakForGpu(pnp, true, size)` (grava, confere e persiste `VramAdapters\<PnP>`) | **Divergência real**: a TweaksPage e o AutoFix leem a preferência por PnP |
| Modo Extreme (visuais) | `ApplyExtremeVisuals()` (UserPreferencesMask + MenuShowDelay=0 + DragFullWindows=0) | `ChkVisualFX_Click` → `OptimizeVisualFX()` (VisualFXSetting=2 + MinAnimate=0 + TaskbarAnimations=0) | **Divergência real**: comando diferente do toggle da TweaksPage e mexia em `MenuShowDelay` sem o usuário pedir |
| Turbo Shutdown (quick menu) | `if (ChkTurboShutdown.Checked) ToggleFastShutdown()` | (toggle equivalente em outras telas) | **Bug**: `ToggleFastShutdown` inverte o estado; clicar "OTIMIZAR AGORA" duas vezes com a caixa marcada **desligava** o turbo shutdown |
| Feedback final | `RunOptimizationAsync` nunca falhava | handlers da TweaksPage verificam o estado e reportam falha | **Bug**: toast "SUCESSO" sempre, mesmo com gravações recusadas |

## Correções aplicadas

### `KitLugia.Core/OptimizationSettings.cs`
- Novo campo `TargetGpuPnpDeviceId` (identidade PnP usada pela TweaksPage e pelo AutoFix).

### `KitLugia.Core/OptimizationOrchestrator.cs`
- **Cache**: usa `TryApplyAutoCacheTweak(out cacheKb)` e confere o retorno.
- **Bing**: confere `IsBingDisabled()` após gravar.
- **Plano de energia**: checa `Success` dos dois caminhos (Bitsum e Ultimate).
- **Game Mode**: continua `ApplyGamingOptimizations()`, confere `IsGamingOptimized()` e corrige o texto
  ("Game Mode automático do Windows ativado").
- **Boot detalhado**: passa a chamar `EnableVerboseStatus()` (o mesmo da TweaksPage) e confere
  `IsVerboseStatusEnabled()`.
- **VRAM**: quando a GPU tem PnP, usa `SetVramTweakForGpu(pnp, true, sizeMb)` — o mesmo caminho
  da TweaksPage (confere o Registro e persiste a preferência por adaptador). Sem PnP, mantém
  `ApplyAutomaticVramTweak()` + `IsVramTweakApplied()`.
- **Extreme/Visuais**: usa `OptimizeVisualFX()` (o mesmo do toggle "Desativar Animações Visuais"
  da TweaksPage) e confere `IsVisualFXOptimized()`.
- **Confirmação**: acumula as etapas que não confirmaram e lança `InvalidOperationException`
  ao final ("Não foi possível confirmar: ..."), então `RunOptimizationFlow` mostra o toast
  de erro em vez de anunciar sucesso.
- **`RevertAllOptimizationsAsync`**: agora também reverte Game Mode
  (`RevertGamingOptimizations`), Verbose (`DisableVerboseStatus`) e visuais (`RevertVisualFX`),
  que antes ficavam aplicados após o botão "REVERTER / NORMAL".

### `KitLugia.GUI/Pages/DashboardPage.xaml.cs`
- `BtnApplyCustomOptimization_Click` envia `TargetGpuPnpDeviceId` da GPU selecionada.
- `ChkTurboShutdown`: só chama `ToggleFastShutdown()` quando a caixa está marcada **e**
  `IsFastShutdownEnabled()` é falso (determinístico).

## Observações (fora do escopo do 1-clique)
- A coluna "Otimização do Criador" do mesmo overlay também tem pequenas divergências de
  comando em relação à TweaksPage: `ChkCrDiag` chama `DisableDiagTrack` mas o rótulo fala
  em "DPS/Wdi" (o toggle da TweaksPage para DPS/Wdi é `DisableDiagnosticServices`);
  `ChkCrVbs` chama `DisableVBSCodeIntegrity` enquanto a TweaksPage usa `ToggleVbs`
  (`EnableVirtualizationBasedSecurity`); `ChkCrGameBar` usa `DisableGameBar`
  (sem equivalente na TweaksPage). Ficam como pendência de alinhamento.

## Verificação
- `dotnet build KitLugia.GUI/KitLugia.GUI.csproj -c Debug` → 0 erros / 0 avisos.
- Revisão estática dos métodos chamados (`SystemTweaks.cs`, `PowerPlanManager.cs`).
- Nenhuma gravação de Registro foi executada durante a auditoria; o teste real de
  "OTIMIZAR AGORA" e "REVERTER / NORMAL" precisa ser feito no app com privilégio de admin.
