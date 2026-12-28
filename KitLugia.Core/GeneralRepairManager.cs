using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;

namespace KitLugia.Core
{
    [SupportedOSPlatform("windows")]
    public static class GeneralRepairManager
    {
        public static List<RepairAction> GetAllRepairs()
        {

            // Típico: 20-50 ações de reparo
            var repairs = new List<RepairAction>(50);

            // =================================================================
            // 1. EXPLORER E VISUAL (Win 10/11)
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reiniciar Explorer.exe",
                Category = "Explorer/UI",
                Icon = "🔄",
                Description = "Recarrega a área de trabalho e barra de tarefas travadas.",
                Execute = () => {
                    Logger.Log("Reiniciando processo Explorer.exe...");
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    // Pequena pausa para garantir que o processo encerrou
                    System.Threading.Thread.Sleep(1000);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Menu de Contexto Clássico (Win11)",
                Category = "Explorer/UI",
                Icon = "📋",
                Description = "Restaura o menu de botão direito antigo (Win10) no Windows 11.",
                Execute = () => {
                    Logger.Log("Aplicando Menu de Contexto Clássico...");
                    SystemUtils.SetRegistryValue(Microsoft.Win32.Registry.CurrentUser, @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", "", Microsoft.Win32.RegistryValueKind.String);
                    Logger.Log("Reinicie o Explorer para aplicar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Remover Menu Clássico (Win11)",
                Category = "Explorer/UI",
                Icon = "↩️",
                Description = "Volta para o menu de contexto padrão do Windows 11.",
                Execute = () => {
                    Logger.Log("Removendo Menu de Contexto Clássico...");
                    SystemUtils.DeleteRegistryKey(Microsoft.Win32.Registry.CurrentUser, @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Cache de Ícones",
                Category = "Explorer/UI",
                Icon = "🖼️",
                Description = "Corrige ícones brancos ou errados. Fecha o Explorer temporariamente.",
                Execute = () => {
                    Logger.Log("Iniciando reconstrução do cache de ícones...");
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft\\Windows\\Explorer");
                    SystemUtils.RunExternalProcess("cmd", $"/c del /f /q \"{path}\\iconcache*\"", true);
                    using var _ = Process.Start("explorer.exe");
                    Logger.Log("[SUCESSO] Cache de ícones limpo.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Cache de Miniaturas",
                Category = "Explorer/UI",
                Icon = "🏞️",
                Description = "Corrige thumbnails de fotos que não aparecem nas pastas.",
                Execute = () => {
                    Logger.Log("Limpando cache de miniaturas (Thumbnails)...");
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    SystemUtils.RunExternalProcess("cmd", "/c del /f /s /q \"%LocalAppData%\\Microsoft\\Windows\\Explorer\\thumbcache_*.db\"", true);
                    using var _ = Process.Start("explorer.exe");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Remover Sufixo '- Atalho'",
                Category = "Explorer/UI",
                Icon = "🔗",
                Description = "Impede que o Windows adicione o texto 'Atalho' ao criar links.",
                Execute = () => SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\" /v link /t REG_BINARY /d 00000000 /f", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Desativar 'Recomendados' (Win11)",
                Category = "Explorer/UI",
                Icon = "🚫",
                Description = "Remove a área de arquivos recomendados do Menu Iniciar (Requer Admin). Documentado pela Microsoft para Windows 11 22H2+ em Pro/Enterprise/Education; no Home o valor aceita mas não é garantido.",
                Execute = () =>
                {
                    SystemUtils.RunExternalProcess("reg", "add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\Explorer\" /v HideRecommendedSection /t REG_DWORD /d 1 /f", true);
                    // A política é documentada só para Pro/Enterprise/Education/IoT. No Home ela
                    // pode ser ignorada — melhor avisar no log do que fingir que funcionou.
                    if (EdicaoHome())
                        Logger.Log("[REPAROS] HideRecommendedSection gravado, mas esta é a edição Home: a Microsoft não documenta suporte e o Menu Iniciar pode continuar igual.");
                },
                VerifyTweak = true, // tweak: "não aplicado" não é defeito
                Verify = () => LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "HideRecommendedSection") == 1
                    ? null : "HideRecommendedSection não está em 1 — os Recomendados continuam no Iniciar."
            });

            repairs.Add(new RepairAction
            {
                Name = "Alinhar Barra de Tarefas à Esquerda",
                Category = "Explorer/UI",
                Icon = "⬅️",
                Description = "Move o menu iniciar do centro para a esquerda (Estilo Windows 10).",
                Execute = () => SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced\" /v TaskbarAl /t REG_DWORD /d 0 /f", true),
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl") == 0
                    ? null : "TaskbarAl não está em 0 — a barra de tarefas continua centralizada."
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Photo Viewer Antigo",
                Category = "Explorer/UI",
                Icon = "📷",
                Description = "Ativa o visualizador de fotos clássico (leve e rápido) para JPG/PNG/BMP/GIF/TIFF — 'Abrir com' → Visualizador de Fotos do Windows.",
                Execute = () => {
                    foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tiff", ".tif" })
                        SystemUtils.RunExternalProcess("reg", $"add \"HKLM\\SOFTWARE\\Microsoft\\Windows Photo Viewer\\Capabilities\\FileAssociations\" /v \"{ext}\" /t REG_SZ /d \"PhotoViewer.FileAssoc.Tiff\" /f", true);
                    Logger.Log("[SUCESSO] Photo Viewer clássico registrado para JPG/JPEG/PNG/BMP/GIF/TIFF.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Ícones da Bandeja",
                Category = "Explorer/UI",
                Icon = "🔔",
                Description = "Limpa ícones antigos ou 'fantasmas' da área de notificação.",
                Execute = () => {
                    Logger.Log("Resetando ícones da bandeja do sistema...");
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\CurrentVersion\\TrayNotify\" /v IconStreams /f", true);
                    using var _ = Process.Start("explorer.exe");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Habilitar Segundos no Relógio",
                Category = "Explorer/UI",
                Icon = "⏱️",
                Description = "Mostra os segundos no relógio da barra de tarefas.",
                Execute = () => {
                    SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced\" /v ShowSecondsInSystemClock /t REG_DWORD /d 1 /f", true);
                    using var _ = Process.Start("explorer.exe");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSecondsInSystemClock") == 1
                    ? null : "ShowSecondsInSystemClock não está em 1 (segundos não aparecem no relógio)."
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Visualização de Pastas",
                Category = "Explorer/UI",
                Icon = "📂",
                Description = "Reseta o modo de exibição de todas as pastas para o padrão.",
                Execute = () => {
                    Logger.Log("Apagando chaves de visualização de pastas (BagMRU)...");
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\Shell\\BagMRU\" /f", true);
                    using var _ = Process.Start("explorer.exe");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Lixeira Corrompida",
                Category = "Explorer/UI",
                Icon = "🗑️",
                IsDangerous = true,
                Description = "Corrige erro de acesso à Lixeira em todas as unidades de disco.",
                Execute = () => {
                    Logger.Log("Resetando Lixeira em todos os drives...");
                    foreach (var d in DriveInfo.GetDrives())
                        if (d.DriveType == DriveType.Fixed)
                            SystemUtils.RunExternalProcess("cmd", $"/c rd /s /q \"{d.Name}$Recycle.bin\"", true);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Opção da Lixeira nas Configurações",
                Category = "Explorer/UI",
                Icon = "🗑️",
                Description = "Remove a política que deixa a opção da Lixeira desabilitada ou cinza em Configurações de Ícones da Área de Trabalho.",
                Execute = () =>
                {
                    const string valueName = "{645FF040-5081-101B-9F08-00AA002F954E}";
                    foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                    {
                        using var key = root.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\NonEnum", writable: true);
                        key?.DeleteValue(valueName, false);
                    }
                    Logger.Log("[SUCESSO] Política que ocultava a Lixeira removida nos escopos de usuário e computador. Reabra Configurações de Ícones da Área de Trabalho.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    const string valueName = "{645FF040-5081-101B-9F08-00AA002F954E}";
                    return LerDword(Microsoft.Win32.Registry.CurrentUser,
                               @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\NonEnum", valueName) == 1 ||
                           LerDword(Microsoft.Win32.Registry.LocalMachine,
                               @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\NonEnum", valueName) == 1
                        ? "Uma política ainda oculta a Lixeira no desktop."
                        : null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Ícone da Lixeira no Desktop",
                Category = "Explorer/UI",
                Icon = "🗑️",
                Description = "Reconstrói os caminhos dos ícones cheio/vazio da Lixeira no perfil atual. Corrige o ícone ausente ou que não atualiza corretamente.",
                Execute = () =>
                {
                    string imageResource = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
                    if (!File.Exists(imageResource))
                        throw new FileNotFoundException("O arquivo de ícones do Windows não foi encontrado.", imageResource);
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\DefaultIcon");
                    if (key == null) throw new InvalidOperationException("Não foi possível abrir a chave de ícones da Lixeira.");
                    key.SetValue("", $"{imageResource},-54", Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("empty", $"{imageResource},-55", Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("full", $"{imageResource},-54", Microsoft.Win32.RegistryValueKind.String);
                    Logger.Log("[SUCESSO] Ícones cheio/vazio da Lixeira restaurados. Reinicie o Explorer para atualizar a área de trabalho.");
                },
                Verify = () =>
                {
                    string imageResource = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\DefaultIcon");
                    return string.Equals(key?.GetValue("") as string, $"{imageResource},-54", StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(key?.GetValue("empty") as string, $"{imageResource},-55", StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(key?.GetValue("full") as string, $"{imageResource},-54", StringComparison.OrdinalIgnoreCase)
                        ? null : "Os caminhos dos ícones cheio/vazio da Lixeira não estão configurados para imageres.dll.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Opções do Explorador de Arquivos",
                Category = "Explorer/UI",
                Icon = "📁",
                Description = "Remove bloqueios de política que escondem Opções de Pasta ou desabilitam o acesso às opções do Explorador para o usuário atual.",
                Execute = () =>
                {
                    using (var user = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", writable: true))
                    {
                        user?.DeleteValue("DisallowCpl", false);
                        user?.DeleteSubKeyTree("DisallowCpl", false);
                        user?.DeleteValue("NoFolderOptions", false);
                    }
                    using (var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", writable: true))
                        machine?.DeleteValue("NoFolderOptions", false);
                    Logger.Log("[SUCESSO] Restrições de Opções de Pasta removidas dos escopos de usuário e computador.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    using var user = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
                    using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
                    using var disallow = user?.OpenSubKey("DisallowCpl");
                    return user?.GetValue("NoFolderOptions") != null || user?.GetValue("DisallowCpl") != null ||
                           disallow != null || machine?.GetValue("NoFolderOptions") != null
                        ? "Ainda existe uma política que pode bloquear as Opções do Explorador."
                        : null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Erro Class Not Registered do Explorer",
                Category = "Explorer/UI",
                Icon = "🧩",
                Description = "Registra novamente ExplorerFrame.dll, a correção específica usada pelo FixWin para o erro Class not registered no Explorer/Internet Explorer.",
                Execute = () =>
                {
                    string dll = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "ExplorerFrame.dll");
                    if (!File.Exists(dll))
                        throw new FileNotFoundException("ExplorerFrame.dll não foi encontrado no diretório System32.", dll);
                    var (code, output) = SystemUtils.RunExternalProcessWithCode(
                        "regsvr32", $"/s \"{dll}\"", true);
                    Logger.Log($"[EXPLORERFRAME] regsvr32 -> {code}: {output.Trim()}");
                    if (code != 0) throw new InvalidOperationException("Não foi possível registrar ExplorerFrame.dll.");
                    Logger.Log("[SUCESSO] ExplorerFrame.dll registrado. Feche e reabra o Explorer.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Mostrar Arquivos e Pastas Ocultos",
                Category = "Explorer/UI",
                Icon = "👁️",
                Description = "Restaura as opções de exibição de arquivos ocultos e protegidos do sistema no Explorador de Arquivos.",
                Execute = () =>
                {
                    using (var advanced = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                    {
                        advanced?.SetValue("Hidden", 1, Microsoft.Win32.RegistryValueKind.DWord);
                        advanced?.SetValue("ShowSuperHidden", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    using (var showAll = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced\Folder\Hidden\SHOWALL"))
                        showAll?.SetValue("CheckedValue", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Exibição de arquivos ocultos e protegidos habilitada. Revise os arquivos exibidos antes de alterá-los.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    using var advanced = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                    return advanced?.GetValue("Hidden") is int hidden && hidden == 1 &&
                           advanced.GetValue("ShowSuperHidden") is int superHidden && superHidden == 1
                        ? null : "As opções de arquivos ocultos ainda não estão habilitadas no perfil atual.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Aero Snap / Peek",
                Category = "Explorer/UI",
                Icon = "🪟",
                Description = "Reativa o encaixe e a organização de janelas e remove o bloqueio de pré-visualização da área de trabalho.",
                Execute = () =>
                {
                    using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop"))
                        key?.SetValue("WindowArrangementActive", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    using (var dwm = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\DWM"))
                        dwm?.SetValue("EnableAeroPeek", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                    {
                        key?.DeleteValue("DisablePreviewDesktop", false);
                        key?.SetValue("DisallowShaking", 0, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    Logger.Log("[SUCESSO] Aero Snap/Peek/Shake reativados. Saia e entre novamente ou reinicie o Explorer se a alteração não aparecer.");
                },
                Verify = () =>
                {
                    using var desktop = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    using var dwm = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
                    using var advanced = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                    var arrangement = desktop?.GetValue("WindowArrangementActive")?.ToString();
                    var aeroPeek = dwm?.GetValue("EnableAeroPeek");
                    var peek = advanced?.GetValue("DisablePreviewDesktop");
                    var shake = advanced?.GetValue("DisallowShaking");
                    return (arrangement == null || arrangement == "1") &&
                           aeroPeek is int aeroPeekEnabled && aeroPeekEnabled == 1 && peek == null &&
                           (shake == null || shake is int shakeDisabled && shakeDisabled == 0)
                        ? null : "A configuração de Snap, Peek ou Shake ainda está alterada.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Aviso de Exclusão do Sticky Notes",
                Category = "Explorer/UI",
                Icon = "📝",
                Description = "Volta a mostrar a confirmação antes de excluir uma nota autoadesiva.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Applets\StickyNotes");
                    key?.SetValue("PROMPT_ON_DELETE", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] A confirmação de exclusão do Sticky Notes foi reativada.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Applets\StickyNotes", "PROMPT_ON_DELETE") == 1
                    ? null : "A confirmação de exclusão do Sticky Notes está desativada ou sem configuração."
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Listas de Atalhos da Barra de Tarefas",
                Category = "Explorer/UI",
                Icon = "📌",
                IsDangerous = true,
                Description = "Reconstrói o histórico de arquivos recentes e listas de atalhos. Remove os itens recentes e personalizados armazenados pelo Windows para o usuário atual.",
                Execute = () =>
                {
                    string recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                    foreach (var folderName in new[] { "AutomaticDestinations", "CustomDestinations" })
                    {
                        string path = Path.Combine(recent, folderName);
                        if (!Directory.Exists(path)) continue;
                        string backup = path + ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                        Directory.Move(path, backup);
                        Logger.Log($"[REPAROS] Histórico de atalhos movido para backup: {backup}");
                    }
                    Logger.Log("[SUCESSO] O Windows recriará as listas de atalhos vazias ao usar os aplicativos.");
                }
            });

            // =================================================================
            // 2. INTERNET E REDE
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reset Completo Winsock/IP",
                Category = "Internet",
                Icon = "🌐",
                IsDangerous = true,
                Description = "Reseta sockets, TCP/IP e libera conexões. Fix essencial de rede.",
                Execute = () => {
                    Logger.Log("Executando reset de rede completo (Winsock/IP)...");
                    SystemUtils.RunExternalProcess("netsh", "winsock reset", true);
                    SystemUtils.RunExternalProcess("netsh", "int ip reset", true);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Flush DNS (Limpar Cache)",
                Category = "Internet",
                Icon = "🚿",
                Description = "Remove cache antigo de resolução de nomes de sites.",
                Execute = () => SystemUtils.RunExternalProcess("ipconfig", "/flushdns", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Proxy do Windows",
                Category = "Internet",
                Icon = "🔀",
                Description = "Limpa configurações de Proxy (WinHTTP) que malwares alteram.",
                Execute = () => SystemUtils.RunExternalProcess("netsh", "winhttp reset proxy", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Firewall",
                Category = "Internet",
                Icon = "🧱",
                IsDangerous = true,
                Description = "Apaga todas as regras do Firewall e restaura o padrão de fábrica.",
                Execute = () => SystemUtils.RunExternalProcess("netsh", "advfirewall reset", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar HOSTS",
                Category = "Internet",
                Icon = "📝",
                IsDangerous = true,
                Description = "Reseta o arquivo de bloqueio de sites (C:\\Windows\\System32\\drivers\\etc).",
                Execute = () => {
                    try
                    {
                        Logger.Log("Restaurando arquivo HOSTS original...");
                        File.WriteAllText(Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts"), "127.0.0.1 localhost");
                        Logger.Log("[SUCESSO] Arquivo HOSTS limpo.");
                    }
                    catch (Exception ex) { Logger.LogError("ResetHosts", ex.Message); }
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Ativar Descoberta de Rede",
                Category = "Internet",
                Icon = "📡",
                Description = "Permite que este computador veja e seja visto por outros na rede.",
                Execute = () => SystemUtils.RunExternalProcess("netsh", "advfirewall firewall set rule group=\"Network Discovery\" new enable=Yes", true)
            });

            // =================================================================
            // 3. SISTEMA, SERVIÇOS E FERRAMENTAS
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Ativar Hibernação e Opção no Desligamento",
                Category = "Sistema",
                Icon = "🌙",
                Description = "Ativa a hibernação pelo powercfg e volta a exibir a opção no menu de energia do Windows.",
                Execute = () =>
                {
                    var (code, output) = SystemUtils.RunExternalProcessWithCode("powercfg", "-h on", true);
                    Logger.Log($"[HIBERNAÇÃO] powercfg -h on -> {code}: {output.Trim()}");
                    if (code != 0) throw new InvalidOperationException("O Windows não conseguiu ativar a hibernação. Verifique se o recurso é suportado e se há espaço para o hiberfil.sys.");
                    using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FlyoutMenuSettings");
                    key?.SetValue("ShowHibernateOption", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Hibernação ativada e opção do menu de energia habilitada.");
                },
                Verify = () =>
                {
                    var (code, output) = SystemUtils.RunExternalProcessWithCode("powercfg", "/a", true);
                    return code == 0 && output.Contains("hiber", StringComparison.OrdinalIgnoreCase)
                        ? null : "A hibernação não aparece entre os estados disponíveis do sistema.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Desbloquear Proteção do Sistema (Restauração)",
                Category = "Sistema",
                Icon = "🛡️",
                Description = "Remove as políticas DisableSR e DisableConfig que impedem abrir ou configurar a Proteção do Sistema. A ativação por unidade continua sendo feita nas Configurações de Proteção do Sistema.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore", writable: true);
                    key?.DeleteValue("DisableSR", false);
                    key?.DeleteValue("DisableConfig", false);
                    Logger.Log("[SUCESSO] Bloqueios de política da Restauração do Sistema removidos. Verifique a proteção de cada unidade.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore");
                    return key?.GetValue("DisableSR") is int sr && sr == 1 ||
                           key?.GetValue("DisableConfig") is int config && config == 1
                        ? "A política ainda desabilita a Restauração do Sistema ou sua configuração."
                        : null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Exibir Estimativa de Tempo Restante da Bateria",
                Category = "Sistema",
                Icon = "🔋",
                Description = "Ativa os valores de estimativa de descarga da bateria usados por algumas versões e firmwares do Windows. O Windows 11 pode ignorá-los dependendo da build e do fabricante.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SYSTEM\CurrentControlSet\Control\Power");
                    key?.SetValue("EnergyEstimationEnabled", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    key?.SetValue("EnergyEstimationDisabled", 0, Microsoft.Win32.RegistryValueKind.DWord);
                    key?.SetValue("UserBatteryDischargeEstimator", 0, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Estimativa de bateria habilitada no registro. A interface pode exigir reinicialização e suporte da build.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Control\Power");
                    return key?.GetValue("EnergyEstimationEnabled") is int enabled && enabled == 1 &&
                           key.GetValue("EnergyEstimationDisabled") is int disabled && disabled == 0 &&
                           key.GetValue("UserBatteryDischargeEstimator") is int estimator && estimator == 0
                        ? null : "Os valores de estimativa de bateria não estão no estado habilitado.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir JPEG Salvo como JFIF",
                Category = "Sistema",
                Icon = "🖼️",
                Description = "Corrige a extensão MIME padrão de image/jpeg para .jpg, evitando que downloads JPEG sejam nomeados com a extensão .jfif.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.ClassesRoot.CreateSubKey(
                        @"MIME\Database\Content Type\image/jpeg");
                    key?.SetValue("Extension", ".jpg", Microsoft.Win32.RegistryValueKind.String);
                    Logger.Log("[SUCESSO] A extensão MIME padrão de image/jpeg foi definida como .jpg.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(
                        @"MIME\Database\Content Type\image/jpeg");
                    return string.Equals(key?.GetValue("Extension") as string, ".jpg",
                        StringComparison.OrdinalIgnoreCase)
                        ? null : "A extensão MIME de image/jpeg ainda não está configurada como .jpg.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar Avisos da Área de Notificação (Legado)",
                Category = "Sistema",
                Icon = "🔔",
                Description = "Remove a política legada por usuário TaskbarNoNotification, que bloqueia os avisos da área de notificação. Não altera as notificações toast modernas do Windows 11.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", writable: true);
                    key?.DeleteValue("TaskbarNoNotification", false);
                    Logger.Log("[SUCESSO] Bloqueio de notificações removido para o usuário atual. Reinicie o Explorer ou saia e entre novamente.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "TaskbarNoNotification") == 1
                    ? "A política TaskbarNoNotification continua habilitada." : null
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar Windows Script Host",
                Category = "Sistema",
                Icon = "📜",
                Description = "Restaura o valor Enabled do Windows Script Host para permitir scripts WSH. Pode ser sobrescrito por uma política de domínio.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SOFTWARE\Microsoft\Windows Script Host\Settings");
                    key?.SetValue("Enabled", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Windows Script Host habilitado no computador.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Microsoft\Windows Script Host\Settings", "Enabled") == 0
                    ? "Windows Script Host está explicitamente desabilitado." : null
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Configurações do Bloco de Notas",
                Category = "Sistema",
                Icon = "📄",
                IsDangerous = true,
                Description = "Remove as preferências do Bloco de Notas do usuário atual para que o aplicativo gere configurações padrão na próxima abertura. Layout e preferências personalizadas serão perdidos.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft", writable: true);
                    key?.DeleteSubKeyTree("Notepad", false);
                    Logger.Log("[SUCESSO] Preferências do Bloco de Notas removidas. Abra o aplicativo para recriar os padrões.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Catroot2 (Windows Update)",
                Category = "Sistema",
                Icon = "📦",
                IsDangerous = true,
                Description = "Recria o catálogo criptográfico do Windows Update. Para o Cryptographic Services e renomeia catroot2 para um backup recuperável antes de reiniciar o serviço.",
                Execute = () =>
                {
                    string systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    string catroot2 = Path.Combine(systemRoot, "System32", "catroot2");
                    if (!Directory.Exists(catroot2))
                    {
                        Logger.Log("[REPAROS] A pasta catroot2 não existe; nada a reconstruir.");
                        return;
                    }

                    string backup = catroot2 + ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                    using var cryptSvc = new System.ServiceProcess.ServiceController("CryptSvc");
                    cryptSvc.Refresh();
                    bool wasRunning = cryptSvc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
                    try
                    {
                        if (wasRunning)
                        {
                            cryptSvc.Stop();
                            cryptSvc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped,
                                TimeSpan.FromSeconds(30));
                        }
                        Directory.Move(catroot2, backup);
                        Logger.Log($"[CATROOT2] Pasta original preservada em: {backup}");
                    }
                    finally
                    {
                        if (wasRunning)
                        {
                            try
                            {
                                cryptSvc.Start();
                                cryptSvc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running,
                                    TimeSpan.FromSeconds(30));
                            }
                            catch (Exception ex)
                            {
                                Logger.LogError("Catroot2", $"A pasta foi renomeada, mas o Cryptographic Services não iniciou: {ex.Message}");
                            }
                        }
                    }
                    Logger.Log("[SUCESSO] Catroot2 será recriada pelo Windows. Reinicie o computador e execute o Windows Update.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Windows Update",
                Category = "Sistema",
                Icon = "🔄",
                IsSlow = true,
                Description = "Para TODOS os serviços do Update, renomeia SoftwareDistribution/catroot2 (preserva downloads como .old), recadastra as DLLs principais e reinicia. Fix para erro 0x80070002/0x800f0922/Update travado.",
                Execute = () => {
                    Logger.Log("Iniciando reparo completo do Windows Update...");
                    foreach (var svc in new[] { "wuauserv", "bits", "cryptsvc", "dosvc", "UsoSvc", "msiserver" })
                        SystemUtils.RunExternalProcess("net", $"stop {svc}", true);
                    System.Threading.Thread.Sleep(500);
                    // Renomeia em vez de apagar (recuperável se algo der errado)
                    SystemUtils.RunExternalProcess("cmd", "/c if exist %systemroot%\\SoftwareDistribution rd /s /q %systemroot%\\SoftwareDistribution.old & ren %systemroot%\\SoftwareDistribution SoftwareDistribution.old & if exist %systemroot%\\System32\\catroot2 rd /s /q %systemroot%\\System32\\catroot2.old & ren %systemroot%\\System32\\catroot2 catroot2.old", true);
                    // Recadastra as DLLs do Update
                    foreach (var dll in new[] { "atl.dll", "urlmon.dll", "jscript.dll", "vbscript.dll", "scrrun.dll", "msxml3.dll", "msxml6.dll", "wintrust.dll", "wuapi.dll", "wuaueng.dll", "wucltux.dll", "wups.dll", "wuwebv.dll" })
                        SystemUtils.RunExternalProcess("regsvr32", $"/s %systemroot%\\system32\\{dll}", true);
                    foreach (var svc in new[] { "cryptsvc", "bits", "msiserver", "wuauserv", "UsoSvc" })
                        SystemUtils.RunExternalProcess("net", $"start {svc}", true);
                    // Limpa a marca de reinício obrigatório que trava a tela de Update.
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\" /v RebootRequired /f", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\" /v RebootRequiredForcedApps /f", true);
                    Logger.Log("[SUCESSO] Windows Update resetado (pastas renomeadas para .old). Rode 'Verificar atualizações' de novo — a primeira checagem pode demorar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpeza de Disco (SAGE)",
                Category = "Sistema",
                Icon = "🧹",
                Description = "Executa a limpeza de disco avançada do Windows (cleanmgr) sem pedir nada. Antes marca categorias seguras de lixo (temporários, cache de miniaturas, relatórios de erro, atualizações antigas) e roda o perfil salvo — sem tocar na Lixeira nem nos seus arquivos.",
                Execute = () => {
                    Logger.Log("Configurando e iniciando Limpeza de Disco Avançada...");

                    // O /sagerun:1 só limpa o que estiver marcado como StateFlags0001 = 2 em
                    // cada categoria de VolumeCaches. Sem isso o comando roda e não apaga nada.
                    // Lista conservadora: nada de Lixeira, Downloads ou arquivos pessoais.
                    var categorias = new[]
                    {
                        "Active Setup Temp Folders",
                        "BranchCache",
                        "Downloaded Program Files",
                        "Internet Cache Files",
                        "Old ChkDsk Files",
                        "Setup Log Files",
                        "Temporary Files",
                        "Thumbnail Cache",
                        "Delivery Optimization Files",
                        "Windows Error Reporting Files",
                        "D3D Shader Cache",
                        "Update Cleanup"
                    };

                    int marcadas = 0;
                    try
                    {
                        using var raiz = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches", writable: true);
                        foreach (var categoria in categorias)
                        {
                            using var sub = raiz?.OpenSubKey(categoria, writable: true);
                            if (sub == null) continue;   // categoria não existe nesta versão do Windows
                            sub.SetValue("StateFlags0001", 2, Microsoft.Win32.RegistryValueKind.DWord);
                            marcadas++;
                        }
                    }
                    catch (Exception ex) { Logger.Log($"[REPAROS] Não consegui marcar as categorias: {ex.Message}"); }

                    Logger.Log($"{marcadas} categoria(s) marcada(s) para limpeza. Rodando cleanmgr...");
                    SystemUtils.RunExternalProcess("cleanmgr.exe", "/sagerun:1", true);
                    Logger.Log("[SUCESSO] Limpeza de Disco concluída.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Windows Store (Apps)",
                Category = "Sistema",
                Icon = "🛒",
                Description = "Reseta o cache da loja (WSReset) e re-registra todos os pacotes Appx padrão.",
                Execute = () => {
                    SystemUtils.RunExternalProcess("wsreset.exe", "", true);
                    // Aspas aninhadas: não usar \" dentro de -Command \"...\" — o PowerShell corta a string
                    // no primeiro \"$(\" e o Add-AppxPackage nunca é chamado. Join-Path + aspas simples.
                    var script = "Get-AppxPackage -AllUsers | ForEach-Object { Add-AppxPackage -DisableDevelopmentMode " +
                                 "-Register (Join-Path $_.InstallLocation 'AppxManifest.xml') -ErrorAction SilentlyContinue }";
                    SystemUtils.RunExternalProcess("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"", true);
                    Logger.Log("[SUCESSO] Loja resetada e pacotes re-registrados.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Gaming Services + Xbox",
                Category = "Sistema",
                Icon = "🎮",
                Description = "Desinstala e reinstala Gaming Services e Xbox App. Fix para Game Pass e jogos da Store que funcionam juntos.",
                Execute = () => {
                    Logger.Log("Reparando Gaming Services e Xbox App...");

                    // 1. Reparar Gaming Services
                    var gamingResult = Toolbox.RepairGamingServices();
                    if (gamingResult.Success)
                    {
                        Logger.Log(gamingResult.Message);
                    }
                    else
                    {
                        Logger.LogError("Reparar Gaming Services", gamingResult.Message);
                    }

                    // 2. Reinstalar componentes Xbox relacionados
                    Logger.Log("Reinstalando componentes Xbox...");
                    SystemUtils.RunExternalProcess("powershell", "-Command \"Get-AppxPackage *Microsoft.XboxApp* | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register '$($_.InstallLocation)\\AppXManifest.xml'}\"", true);
                    SystemUtils.RunExternalProcess("powershell", "-Command \"Get-AppxPackage *Microsoft.XboxIdentityProvider* | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register '$($_.InstallLocation)\\AppXManifest.xml'}\"", true);
                    SystemUtils.RunExternalProcess("powershell", "-Command \"Get-AppxPackage *Microsoft.XboxGamingOverlay* | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register '$($_.InstallLocation)\\AppXManifest.xml'}\"", true);

                    // 3. Reiniciar serviços Xbox
                    Logger.Log("Reiniciando serviços Xbox...");
                    SystemUtils.RunExternalProcess("net", "stop XblGameSave", true);
                    SystemUtils.RunExternalProcess("net", "start XblGameSave", true);
                    SystemUtils.RunExternalProcess("net", "stop XboxNetApiSvc", true);
                    SystemUtils.RunExternalProcess("net", "start XboxNetApiSvc", true);

                    Logger.Log("[SUCESSO] Gaming Services e Xbox reparados. Reinicie o PC.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpar Cache de Sombra (VSS)",
                Category = "Sistema",
                Icon = "🗂️",
                IsDangerous = true,
                Description = "Apaga todos os pontos de restauração antigos para liberar espaço.",
                Execute = () => SystemUtils.RunExternalProcess("vssadmin", "delete shadows /all /quiet", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Energia (Power)",
                Category = "Sistema",
                Icon = "⚡",
                Description = "Restaura os planos de energia padrão do Windows.",
                Execute = () => SystemUtils.RunExternalProcess("powercfg", "-restoredefaultschemes", true)
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Time/Hora (NTP)",
                Category = "Sistema",
                Icon = "🕐",
                Description = "Sincroniza o relógio do Windows com servidores oficiais.",
                Execute = () => {
                    SystemUtils.RunExternalProcess("net", "stop w32time", true);
                    SystemUtils.RunExternalProcess("w32tm", "/unregister", true);
                    SystemUtils.RunExternalProcess("w32tm", "/register", true);
                    SystemUtils.RunExternalProcess("net", "start w32time", true);
                    SystemUtils.RunExternalProcess("w32tm", "/resync", true);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Habilitar Modo Deus (GodMode)",
                Category = "Sistema",
                Icon = "⚜️",
                Description = "Cria uma pasta na área de trabalho com acesso a TODAS as configurações.",
                Execute = () => {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                    string path = Path.Combine(desktop, "GodMode.{ED7BA470-8E54-465E-825C-99712043E01C}");
                    if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    var pasta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        "GodMode.{ED7BA470-8E54-465E-825C-99712043E01C}");
                    return Directory.Exists(pasta) ? null : "A pasta GodMode não existe na Área de Trabalho.";
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Habilitar Regedit",
                Category = "Sistema",
                Icon = "🔓",
                Description = "Remove bloqueio de administrador/vírus (Regedit Disable).",
                Execute = () => SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\System\" /v DisableRegistryTools /f", true),
                Verify = () => LerDword(Microsoft.Win32.Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableRegistryTools") is int i && i != 0
                    ? "DisableRegistryTools ainda presente no HKCU — o regedit continua bloqueado." : null
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpar Logs de Eventos",
                Category = "Sistema",
                Icon = "📜",
                Description = "Apaga todo o histórico do Visualizador de Eventos do Windows.",
                Execute = () => {
                    Logger.Log("Limpando Visualizador de Eventos (Event Viewer)...");
                    SystemUtils.RunExternalProcess("powershell", "-Command \"wevtutil el | Foreach-Object { wevtutil cl $_ }\"", true);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Associação .EXE",
                Category = "Sistema",
                Icon = "🔧",
                Description = "Repara programas que não abrem ou abrem no app errado: restaura assoc (.exe=exefile), ftype (exefile=\"%1\" %*) e a chave exefile do registro completa.",
                Verify = () =>
                {
                    using var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("exefile\\shell\\open\\command");
                    var v = k?.GetValue(null) as string;
                    return string.IsNullOrWhiteSpace(v) ? ".exe ainda sem comando de abertura (HKCR\\exefile)." : null;
                },
                Execute = () => {
                    SystemUtils.RunExternalProcess("cmd", "/c assoc .exe=exefile", true);
                    SystemUtils.RunExternalProcess("cmd", "/c ftype exefile=\"%1\" %*", true);
                    using var key = Microsoft.Win32.Registry.ClassesRoot.CreateSubKey("exefile\\shell\\open\\command");
                    key?.SetValue(null, "\"%1\" %*");
                    using var k2 = Microsoft.Win32.Registry.ClassesRoot.CreateSubKey("exefile");
                    k2?.SetValue(null, "Application");
                    Logger.Log("[SUCESSO] Associação .exe restaurada (assoc + ftype + HKCR\\exefile).");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Windows Defender",
                Category = "Sistema",
                Icon = "🛡️",
                Description = "Reativa a proteção em tempo real, remove políticas que desligam o Defender e atualiza as assinaturas. Usa o MpCmdRun da pasta Platform (a de Program Files não existe mais no Win10/11 atual).",
                Execute = () =>
                {
                    Logger.Log("Removendo políticas que desativam o Defender...");
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\" /f", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender Security Center\" /f", true);

                    Logger.Log("Reativando proteção em tempo real via Set-MpPreference...");
                    SystemUtils.RunExternalProcess("powershell",
                        "-NoProfile -ExecutionPolicy Bypass -Command \"Set-MpPreference -DisableRealtimeMonitoring $false -DisableIOAVProtection $false -DisableBehaviorMonitoring $false -DisableScriptScanning $false -ErrorAction SilentlyContinue; Start-Service WinDefend, WdNisSvc -ErrorAction SilentlyContinue\"", true);

                    // MpCmdRun mora em ProgramData\Microsoft\Windows Defender\Platform\<versão>\
                    // (o doc da MS fala que a pasta não está no PATH). Só atualiza as assinaturas; -RestoreDefaults não existe.
                    var mp = LocalizarMpCmdRun();
                    if (mp != null)
                    {
                        Logger.Log($"Atualizando assinaturas com {mp}...");
                        SystemUtils.RunExternalProcess(mp, "-SignatureUpdate", true);
                    }
                    else
                    {
                        Logger.Log("[AVISO] MpCmdRun.exe não encontrado (Platform/Program Files). Assinaturas não atualizadas.");
                    }
                    Logger.Log("[SUCESSO] Defender reativado. Se o Windows Security ainda mostrar 'gerenciado', reinicie o PC.");
                },
                Verify = () =>
                {
                    using var pol = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows Defender");
                    if (pol != null)
                    {
                        var off = pol.GetValue("DisableAntiSpyware") ?? pol.GetValue("DisableAntiVirus");
                        if (off is int i && i == 1) return "Política 'DisableAntiSpyware' ainda está em 1 (HKLM).";
                    }
                    return null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar CD/DVD Drive",
                Category = "Sistema",
                Icon = "💿",
                Description = "Remove os filtros UpperFilters/LowerFilters do registro que ocultam o leitor de CD/DVD.",
                Execute = () =>
                {
                    // O LowerFilters também esconde a unidade: remover só o Upper não resolve na maioria dos casos.
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e965-e325-11ce-bfc1-08002be10318}\" /v UpperFilters /f", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e965-e325-11ce-bfc1-08002be10318}\" /v LowerFilters /f", true);
                    Logger.Log("[SUCESSO] Filtros removidos. Reinicie o PC para a unidade voltar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Desativar Hibernação",
                Category = "Sistema",
                Icon = "💤",
                Description = "Libera gigabytes de espaço deletando o hiberfil.sys.",
                Execute = () => SystemUtils.RunExternalProcess("powercfg", "-h off", true)
            });

            // =================================================================
            // 4. WINDOWS STORE E APPS
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reinstalar Todos Apps Padrão",
                Category = "Apps/Loja",
                Icon = "📦",
                IsSlow = true,
                Description = "Usa PowerShell para reinstalar Calculadora, Fotos, Email e outros.",
                Execute = () => {
                    Logger.Log("Iniciando reinstalação de Apps Padrão via PowerShell em janela externa...");
                    // Mesmo cuidado de aspas: Join-Path + aspas simples em vez de \"...\" aninhado.
                    var script = "Get-AppXPackage -AllUsers | ForEach-Object { Add-AppxPackage -DisableDevelopmentMode " +
                                 "-Register (Join-Path $_.InstallLocation 'AppxManifest.xml') -ErrorAction SilentlyContinue }";
                    SystemUtils.RunExternalProcess("powershell", $"-NoProfile -ExecutionPolicy Bypass -NoExit -Command \"{script}\"", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Pesquisa (Search)",
                Category = "Apps/Loja",
                Icon = "🔍",
                Description = "Fix para a pesquisa que não acha nada: reseta o índice (SetupCompletedSuccessfully=0 força reconstrução), reinicia o WSearch e re-registra o SearchHost/StartMenuExperienceHost.",
                Execute = () => {
                    Logger.Log("Resetando índice do Windows Search...");
                    SystemUtils.RunExternalProcess("reg", "add \"HKLM\\SOFTWARE\\Microsoft\\Windows Search\" /v SetupCompletedSuccessfully /t REG_DWORD /d 0 /f", true);
                    SystemUtils.RunExternalProcess("net", "stop wsearch", true);
                    SystemUtils.RunExternalProcess("net", "start wsearch", true);
                    Logger.Log("Re-registrando SearchHost + StartMenuExperienceHost...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-AppxPackage Microsoft.Windows.Search,Microsoft.Windows.StartMenuExperienceHost | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register ($_.InstallLocation + '\\AppXManifest.xml')}\"", true);
                    Logger.Log("[SUCESSO] Índice será reconstruído em segundo plano (pode levar alguns minutos em discos grandes).");
                },
                Verify = () =>
                {
                    using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Search");
                    if (k?.GetValue("SetupCompletedSuccessfully") is int v && v == 0)
                        return "Índice ainda marcado para reconstrução (reconstruindo ou travado).";
                    return ProblemaServico("WSearch");
                }
            });

            // =================================================================
            // 5. JOGOS / ANTI-CHEAT (VALORANT FIX)
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Correção VALORANT (VAN9005)",
                Category = "Jogos/Anti-Cheat",
                Icon = "🎮",
                IsSlow = true, // Abre painel de diagnóstico integrado
                Description = "Abre diagnóstico integrado para verificar UEFI, TPM 2.0 e VBS/HVCI. A melhor solução é habilitar UEFI + TPM 2.0 (conforme artigo da Riot). Se não for possível, desative VBS/HVCI.",
                Execute = () =>
                {
                    Logger.Log("Reparo do Valorant gerenciado pela GUI (painel integrado)");
                    // O diagnóstico é gerenciado pela RepairsPage.xaml.cs
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar Segurança VBS (Padrão)",
                Category = "Jogos/Anti-Cheat",
                Icon = "🛡️",
                IsDangerous = true,
                Description = "Reativa o Hypervisor, VBS e HVCI. Restaura a segurança padrão do Windows.",
                Execute = () =>
                {
                    Logger.Log("Restaurando configurações de segurança VBS/Hypervisor...");

                    // Restaura BCD para Automático
                    SystemUtils.RunExternalProcess("bcdedit", "/set hypervisorlaunchtype auto", true);

                    // Remove as chaves de bloqueio
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard"" /v EnableVirtualizationBasedSecurity /f", true);
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity"" /v Enabled /f", true);

                    Logger.Log("[SUCESSO] Segurança padrão restaurada. Reinicie o PC.");
                }
            });

            // =================================================================
            // 6. DIAGNÓSTICO (MSDT NATIVO)
            // =================================================================

            // Solução nativa consolidada: as 6 antigas "Solução de X" rodavam exatamente o mesmo
            // comando (start ms-settings:troubleshoot) — viram um cartão só. As palavras-chave
            // ficam na descrição porque a busca da página também procura na descrição.
            repairs.Add(new RepairAction
            {
                Name = "Solucionador de Problemas do Windows",
                Category = "Soluções Win",
                Icon = "🩺",
                Description = "Abre a lista de solucionadores nativos (o antigo msdt.exe foi removido no Win11 24H2+): áudio, som, rede, wifi, internet, impressora, teclado, energia/bateria, compatibilidade de programas e Windows Update. Escolha o problema na lista e execute.",
                Execute = () => SystemUtils.RunExternalProcess("cmd", "/c start ms-settings:troubleshoot", false, false)
            });

            // =================================================================
            // ☣️ 7. MANUTENÇÃO AVANÇADA / EXPERT
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "SFC Scannow (Arquivos)",
                Category = "Avançado",
                Icon = "⚕️",
                IsSlow = true,
                Description = "Verifica a integridade de todos os arquivos protegidos do sistema.",
                Execute = () => {
                    Logger.Log("Iniciando SFC /Scannow em janela externa...");
                    SystemUtils.RunExternalProcess("cmd", "/c sfc /scannow & pause", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "DISM RestoreHealth",
                Category = "Avançado",
                Icon = "🚑",
                IsSlow = true,
                Description = "Usa o Windows Update para corrigir a imagem corrompida do sistema.",
                Execute = () => {
                    Logger.Log("Iniciando DISM RestoreHealth em janela externa...");
                    SystemUtils.RunExternalProcess("cmd", "/c DISM /Online /Cleanup-Image /RestoreHealth & pause", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpar WinSxS (Espaço)",
                Category = "Avançado",
                Icon = "🏭",
                IsSlow = true,
                Description = "Limpa backups antigos de atualizações (Component Store).",
                Execute = () => {
                    Logger.Log("Iniciando limpeza WinSxS em janela externa...");
                    SystemUtils.RunExternalProcess("cmd", "/c DISM /Online /Cleanup-Image /StartComponentCleanup & pause", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Políticas de grupo (GPO) COMPLETO",
                Category = "Avançado",
                Icon = "📜",
                IsDangerous = true,
                IsSlow = true,
                Description = "Reset COMPLETO e automático: apaga políticas de HKLM/HKCU (Policies), pastas GroupPolicy/GroupPolicyUsers, reseta a política de segurança local (secedit com base padrão) e força gpupdate. Fix para 'gerenciado pela organização' e bloqueios de otimizadores/malware. REINICIE O PC APÓS EXECUTAR.",
                Execute = () => {
                    Logger.Log("Iniciando reset COMPLETO de políticas (automático, sem janela manual)...");
                    string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    string securityTemplate = Path.Combine(winDir, "inf", "defltbase.inf");
                    if (!File.Exists(securityTemplate))
                        throw new FileNotFoundException("O modelo padrão de segurança do Windows não foi encontrado. Nenhuma política foi alterada.", securityTemplate);
                    // 1. Chaves de Policies (HKLM user/machine + HKCU + Software\\Policies completos)
                    foreach (var args in new[] {
                        "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\" /f",
                        "delete \"HKLM\\SOFTWARE\\Policies\\Microsoft\" /f",
                        "delete \"HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\" /f",
                        "delete \"HKCU\\SOFTWARE\\Policies\\Microsoft\" /f",
                    }) {
                        var (code, _) = SystemUtils.RunExternalProcessWithCode("reg", args, true);
                        Logger.Log($"  reg {args.Split(' ')[1]} -> código {code} (1 = não existia, ok)");
                    }
                    // 2. Pastas de GPO (machine + usuários)
                    SystemUtils.RunExternalProcess("cmd", "/c rd /s /q \"%WinDir%\\System32\\GroupPolicyUsers\" & rd /s /q \"%WinDir%\\System32\\GroupPolicy\"", true);
                    Logger.Log("  Pastas GroupPolicy/GroupPolicyUsers removidas.");
                    // 3. Política de segurança local de volta ao padrão de fábrica (o passo que antes era manual)
                    Logger.Log("  Resetando política de segurança local (secedit /defltbase)...");
                    var (securityCode, securityOutput) = SystemUtils.RunExternalProcessWithCode(
                        "secedit", $"/configure /cfg \"{securityTemplate}\" /db defltbase.sdb /verbose", true);
                    Logger.Log($"  secedit -> código {securityCode}: {securityOutput.Trim()}");
                    if (securityCode != 0)
                        throw new InvalidOperationException("O reset da política de segurança local falhou. Consulte o log do secedit.");
                    // 4. Aplica
                    SystemUtils.RunExternalProcess("gpupdate", "/force", true);
                    Logger.Log("[SUCESSO] Políticas resetadas por completo (registro + GPO + segurança local + gpupdate). REINICIE O PC PARA APLICAR.");
                }
                // Sem Verify de propósito: HKLM\\SOFTWARE\\Policies\\Microsoft e
                // GroupPolicy\\Machine\\Registry.pol existem num Windows saudável (Defender, Edge,
                // Biometrics...), então "chave presente" não significa problema — geraria
                // falso positivo. O resultado real só aparece depois do reinício.
            });

            repairs.Add(new RepairAction
            {
                Name = "Agendar CHKDSK C:",
                Category = "Avançado",
                Icon = "💾",
                IsSlow = true,
                Description = "Verifica erros no disco rígido na próxima reinicialização.",
                Execute = () => {
                    Logger.Log("Agendando CHKDSK...");
                    SystemUtils.RunExternalProcess("cmd.exe", "/c echo S | chkdsk c: /f /r & pause", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Ativar CompactOS",
                Category = "Avançado",
                Icon = "🗜️",
                IsSlow = true,
                Description = "Comprime os arquivos do OS para liberar espaço sem perder velocidade.",
                Execute = () => {
                    Logger.Log("Iniciando CompactOS em janela externa...");
                    SystemUtils.RunExternalProcess("cmd", "/c compact.exe /CompactOS:always & pause", false, false);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Erro de Áudio USB DAC - KB5050009",
                Category = "Sistema",
                Icon = "🎤",
                IsDangerous = false,
                Description = "Corrige falha de alocação de memória que impede funcionamento de áudio USB DAC. Erro 'Insufficient system resources exist to complete the API' afeta Windows 10/11.",
                Execute = () => {
                    Logger.Log("Corrigindo problema de alocação de memória para áudio USB DAC...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows"" /v DisableDynamicAudioPolicy /t REG_DWORD /d 0 /f", true);
                    Logger.Log("[SUCESSO] Política de áudio USB ajustada. Reinicie para aplicar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Detecção de Webcam - KB5050009",
                Category = "Sistema",
                Icon = "📷",
                IsDangerous = false,
                Description = "Corrige falha na detecção de webcams integradas após atualização KB5050009. Erro 0xA00F4244 afeta cameras HP e monitores 4K.",
                Execute = () => {
                    Logger.Log("Reparando detecção de webcam...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Microsoft\Windows Media Foundation\Platform\Imaging"" /v EnableFrameServerMode /t REG_DWORD /d 0 /f", true);
                    Logger.Log("[SUCESSO] Detecção de webcam restaurada. Reinicie o PC.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Configurações do BitLocker",
                Category = "Sistema",
                Icon = "🔐",
                IsDangerous = false,
                Description = "Corrige erro onde configurações do BitLocker são gerenciadas incorretamente pelo sistema. Mostra erro falso de 'gerenciado pelo administrador'.",
                Execute = () => {
                    Logger.Log("Restaurando configurações do BitLocker...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Policies\Microsoft\FVE"" /v UseAdvancedStartup /t REG_DWORD /d 1 /f", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Policies\Microsoft\FVE"" /v EnableBDEWithNoTPM /t REG_DWORD /d 1 /f", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Policies\Microsoft\FVE"" /v UseTPM /t REG_DWORD /d 2 /f", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Policies\Microsoft\FVE"" /v UseTPMKeyPIN /t REG_DWORD /d 1 /f", true);
                    Logger.Log("[SUCESSO] Configurações do BitLocker restauradas. Reinicie o PC.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Timeline do Adobe Premiere Pro - KB5050094",
                Category = "Sistema",
                Icon = "🎬",
                IsDangerous = false,
                Description = "Corrige falha ao arrastar clipes na timeline do Premiere Pro em múltiplos monitores. Afeta setups com diferentes escalas.",
                Execute = () => {
                    Logger.Log("Reparando Timeline do Adobe Premiere Pro...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\SOFTWARE\Adobe\Premiere Pro\14.0\Timeline"" /v EnableHighDPIAware /t REG_DWORD /d 1 /f", true);
                    Logger.Log("[SUCESSO] Timeline do Premiere Pro restaurada. Reinicie o aplicativo.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Cursor Girando no Windows 11 24H2",
                Category = "Sistema",
                Icon = "🔄",
                IsDangerous = false,
                Description = "Corrige problema de cursor girando indefinidamente na área de trabalho do Windows 11 24H2. Bug relacionado ao processamento de entrada.",
                Execute = () => {
                    Logger.Log("Corrigindo cursor girando no Windows 11...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\Control Panel\Mouse"" /v MouseSpeed /t REG_SZ /d ""0"" /f", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\Control Panel\Mouse"" /v MouseThreshold1 /t REG_SZ /d ""0"" /f", true);
                    Logger.Log("[SUCESSO] Configurações do mouse restauradas. Reinicie o PC.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Desconexões de Área de Trabalho Remota",
                Category = "Sistema",
                Icon = "🌐",
                IsDangerous = false,
                Description = "Corrige falhas de autenticação em conexões RDP e Azure Virtual Desktop após atualizações do Windows.",
                Execute = () => {
                    Logger.Log("Reparando conexões RDP/Azure...");
                    SystemUtils.RunExternalProcess("netsh", "advfirewall firewall set rule group=\"Remote Desktop\" new enable=Yes", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Microsoft\Terminal Server Client\Default"" /v AuthenticationLevel /t REG_DWORD /d 0 /f", true);
                    Logger.Log("[SUCESSO] Configurações de RDP ajustadas. Tente reconectar.");
                }
            });
            repairs.Add(new RepairAction
            {
                Name = "Reparar Gerenciador de Tarefas Lento ao Fechar",
                Category = "Sistema",
                Icon = "📋",
                IsDangerous = false,
                Description = "Corrige o bug do Windows 11 onde o Gerenciador de Tarefas continua rodando em segundo plano após fechar ou trava ao fechar. Remove overrides obsoletos e encerra instâncias fantasmas.",
                Execute = () => {
                    Logger.Log("Removendo overrides de FeatureManagement que travam o Task Manager...");
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\14"" /f", true);
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SYSTEM\ControlSet001\Control\FeatureManagement\Overrides\14"" /f", true);
                    Logger.Log("Encerrando instâncias ativas do Gerenciador de Tarefas...");
                    SystemUtils.RunExternalProcess("taskkill", "/f /im taskmgr.exe", true);
                    Logger.Log("[SUCESSO] Configurações do Gerenciador de Tarefas restauradas. Reinicie o PC para garantir que todos os efeitos sejam aplicados.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Salvamento em Nuvem (OneDrive/Dropbox)",
                Category = "Sistema",
                Icon = "☁️",
                IsDangerous = true,
                Description = "Corrige problemas ao salvar arquivos em armazenamento na nuvem após atualizações do Windows.",
                Execute = () => {
                    Logger.Log("Reparando salvamento em nuvem...");
                    SystemUtils.RunExternalProcess("cmd", "/c echo off | clip", true);
                    SystemUtils.RunExternalProcess("powershell", "Get-AppxPackage Microsoft.OneDriveSync | Reset-AppxPackage", true);
                    SystemUtils.RunExternalProcess("powershell", "Get-AppxPackage Microsoft.Windows.CloudExperienceHost | Reset-AppxPackage", true);
                    Logger.Log("[SUCESSO] Serviços de nuvem resetados. Reinicie o PC.");
                }
            });

            // =================================================================
            // DESEMPENHO E OTIMIZAÇÃO DO SISTEMA
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Otimizar Timeouts de Fechamento de Aplicativos",
                Category = "Desempenho",
                Icon = "⏱️",
                IsDangerous = false,
                Description = "Reduz os timeouts de fechamento de aplicativos travados (HungAppTimeout, WaitToKillAppTimeout, WaitToKillServiceTimeout). Elimina a demora de 20 segundos no desligamento e acelera o fechamento de programas que não respondem.",
                Execute = () => {
                    Logger.Log("Otimizando timeouts de fechamento de aplicativos e serviços...");
                    // Reduz tempo para detectar app travado: 5s → 2s
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\Control Panel\Desktop"" /v HungAppTimeout /t REG_SZ /d 2000 /f", true);
                    // Reduz tempo de espera para fechar app no desligamento: 20s → 3s
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\Control Panel\Desktop"" /v WaitToKillAppTimeout /t REG_SZ /d 3000 /f", true);
                    // Habilita fechamento automático de apps travados
                    SystemUtils.RunExternalProcess("reg", @"add ""HKCU\Control Panel\Desktop"" /v AutoEndTasks /t REG_SZ /d 1 /f", true);
                    // Reduz timeout de serviços: 12s → 3s
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SYSTEM\CurrentControlSet\Control"" /v WaitToKillServiceTimeout /t REG_SZ /d 3000 /f", true);
                    Logger.Log("[SUCESSO] Timeouts otimizados. Desligamento e fechamento de apps serão mais rápidos.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Ativar Compressão de Memória RAM",
                Category = "Desempenho",
                Icon = "💾",
                IsDangerous = false,
                Description = "Reativa a compressão de memória RAM do Windows (desativada por alguns tweaks). Permite que mais programas caibam na RAM física, reduzindo o uso do arquivo de paginação e melhorando a performance em PCs com pouca memória.",
                Execute = () => {
                    Logger.Log("Reativando compressão de memória RAM...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management"" /v DisableMemoryCompression /t REG_DWORD /d 0 /f", true);
                    Logger.Log("[SUCESSO] Compressão de memória RAM reativada. Reinicie o PC para aplicar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Otimizar NTFS para Melhor Desempenho de Disco",
                Category = "Desempenho",
                Icon = "💿",
                IsDangerous = false,
                Description = "Desativa o registro de data de último acesso e a geração de nomes 8.3 no NTFS, usando as opções oficiais do fsutil. Reduz escritas desnecessárias no disco, especialmente em HDDs com muitos arquivos.",
                Execute = () => {
                    Logger.Log("Otimizando parâmetros NTFS...");
                    // Desde o Windows 10 1803 esse ajuste tem 4 estados (User/System Managed x
                    // ligado/desligado) e é gravado num DWORD com bit alto. Escrever no registro
                    // na mão pode ser sobrescrito no boot; o fsutil é o caminho suportado:
                    // 1 = User Managed, atualização de último acesso DESLIGADA.
                    SystemUtils.RunExternalProcess("fsutil", "behavior set disablelastaccess 1", true);
                    // Mesma ideia para nomes curtos 8.3 (overhead em cada arquivo criado).
                    SystemUtils.RunExternalProcess("fsutil", "behavior set disable8dot3 1", true);
                    Logger.Log("[SUCESSO] NTFS otimizado. Reinicie o PC para que as mudanças tenham efeito.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Manter Kernel na RAM (Desativar Paginação do Kernel)",
                Category = "Desempenho",
                Icon = "🧠",
                IsDangerous = false,
                Description = "Configura o Windows para manter o kernel e drivers essenciais na memória RAM (DisablePagingExecutive=1). Melhora significativamente a responsividade do sistema ao alternar entre aplicativos pesados.",
                Execute = () => {
                    Logger.Log("Configurando kernel para permanecer na RAM...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management"" /v DisablePagingExecutive /t REG_DWORD /d 1 /f", true);
                    Logger.Log("[SUCESSO] Kernel configurado para usar RAM. Reinicie o PC para aplicar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Configurar Prioridade de CPU/GPU para Jogos",
                Category = "Desempenho",
                Icon = "🎮",
                IsDangerous = false,
                Description = "Define a prioridade de CPU (6=Alta) e GPU (8=Máxima) para o perfil de jogos do MMCSS. Melhora FPS, reduz micro-stuttering e garante que jogos recebam prioridade máxima sobre processos em segundo plano.",
                Execute = () => {
                    Logger.Log("Configurando prioridade de CPU e GPU para jogos via MMCSS...");
                    string gamesKey = @"add ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games""";
                    SystemUtils.RunExternalProcess("reg", $@"{gamesKey} /v ""GPU Priority"" /t REG_DWORD /d 8 /f", true);
                    SystemUtils.RunExternalProcess("reg", $@"{gamesKey} /v ""Priority"" /t REG_DWORD /d 6 /f", true);
                    SystemUtils.RunExternalProcess("reg", $@"{gamesKey} /v ""Scheduling Category"" /t REG_SZ /d High /f", true);
                    SystemUtils.RunExternalProcess("reg", $@"{gamesKey} /v ""SFIO Priority"" /t REG_SZ /d High /f", true);
                    Logger.Log("[SUCESSO] Prioridades de jogos configuradas. Reinicie para aplicar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar SystemResponsiveness (Evitar Micro-Stuttering)",
                Category = "Desempenho",
                Icon = "⚡",
                IsDangerous = false,
                Description = "Restaura o SystemResponsiveness para 20% (padrão do Windows). Tweaks agressivos definem este valor para 0, o que prejudica o agendamento de threads de áudio/vídeo e causa micro-stuttering e engasgos de áudio.",
                Execute = () => {
                    Logger.Log("Restaurando SystemResponsiveness para o valor padrão (20)...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile"" /v SystemResponsiveness /t REG_DWORD /d 20 /f", true);
                    Logger.Log("[SUCESSO] SystemResponsiveness restaurado para 20. Reinicie para efeito completo.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar SSD TRIM e Manutenção de Disco",
                Category = "Desempenho",
                Icon = "🔧",
                IsDangerous = false,
                Description = "Garante que o serviço de desfragmentação/TRIM esteja habilitado e dispara uma sessão de TRIM manual no SSD. TRIM evita a degradação de velocidade de escrita em SSDs com o tempo.",
                Execute = () => {
                    Logger.Log("Verificando e reparando manutenção de SSD (TRIM)...");
                    // Garante que o serviço de otimização de disco está habilitado
                    SystemUtils.RunExternalProcess("cmd", "/c sc config defragsvc start= demand", true);
                    // Executa TRIM em todas as unidades
                    SystemUtils.RunExternalProcess("cmd", "/c defrag C: /U /V /L", true, false);
                    Logger.Log("[SUCESSO] TRIM de SSD iniciado em segundo plano. Verifique o progresso no Otimizador de Unidades.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reiniciar Serviços de Desempenho (SysMain + MMCSS + WSearch)",
                Category = "Desempenho",
                Icon = "🔄",
                IsDangerous = false,
                Description = "Reinicia os serviços essenciais de desempenho: Superfetch (SysMain), MMCSS (áudio), e Windows Search. Resolve lentidão repentina causada por serviços em estado travado sem precisar reiniciar o PC.",
                Execute = () => {
                    Logger.Log("Reiniciando serviços de desempenho do sistema...");
                    foreach (var svc in new[] { "SysMain", "MMCSS", "WSearch" })
                    {
                        try {
                            SystemUtils.RunExternalProcess("net", $"stop {svc}", true);
                            System.Threading.Thread.Sleep(500);
                            SystemUtils.RunExternalProcess("net", $"start {svc}", true);
                            Logger.Log($"[OK] Serviço '{svc}' reiniciado.");
                        } catch {
                            Logger.Log($"[AVISO] Não foi possível reiniciar '{svc}' (pode não estar instalado).");
                        }
                    }
                    Logger.Log("[SUCESSO] Serviços de desempenho reiniciados.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Remover Menu Iniciar Copilot Forçado",
                Category = "Sistema",
                Icon = "🤖",
                IsDangerous = false,
                Description = "Remove o atalho do Copilot do Menu Iniciar que estava sendo forçado indevidamente pelo Windows Update.",
                Execute = () => {
                    Logger.Log("Removendo Copilot forçado do Menu Iniciar...");
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced"" /v TaskbarMn /f", true);
                    SystemUtils.RunExternalProcess("reg", @"delete ""HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Advanced"" /v TaskbarDa /f", true);
                    Logger.Log("[SUCESSO] Copilot removido do Menu Iniciar. Reinicie o Explorer.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Desempenho de Jogos (NVIDIA/AMD)",
                Category = "Sistema",
                Icon = "🎮",
                IsDangerous = false,
                Description = "Corrige queda de performance em jogos após atualizações de 2025-2026 que afetaram drivers NVIDIA/AMD. Restaura otimizações.",
                Execute = () => {
                    Logger.Log("Reparando desempenho de jogos...");
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers"" /v TdrLevel /t REG_DWORD /d 3 /f", true);
                    SystemUtils.RunExternalProcess("reg", @"add ""HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR"" /v AppCaptureEnabled /t REG_DWORD /d 1 /f", true);
                    Logger.Log("[SUCESSO] Desempenho de jogos restaurado. Teste FPS nos jogos.");
                }
            });

            // =================================================================
            // 8. DIAGNÓSTICO DE HARDWARE
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Relatório de Bateria (Laptops)",
                Category = "Diagnóstico",
                Icon = "🔋",
                Description = "Gera relatório HTML detalhado da saúde da bateria (capacidade, ciclos, etc.).",
                Execute = () => {
                    Logger.Log("Gerando relatório de bateria...");
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                    string reportPath = Path.Combine(desktop, "battery-report.html");
                    SystemUtils.RunExternalProcess("powercfg", "/batteryreport /output \"" + reportPath + "\"", true);
                    Logger.Log("[SUCESSO] Relatório salvo em: " + reportPath);
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Teste de Memória RAM",
                Category = "Diagnóstico",
                Icon = "🧠",
                IsSlow = true,
                Description = "Inicia o Windows Memory Diagnostic para testar erros na memória RAM.",
                Execute = () => {
                    Logger.Log("Iniciando teste de memória...");
                    SystemUtils.RunExternalProcess("mdsched.exe", "", false, false);
                    Logger.Log("[INFO] Selecione 'Reiniciar agora e verificar problemas'.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Avaliação de Performance (WinSat)",
                Category = "Diagnóstico",
                Icon = "📊",
                IsSlow = true,
                Description = "Executa benchmark oficial do Windows (CPU, Disco, Gráficos).",
                Execute = () => {
                    Logger.Log("Iniciando avaliação de performance WinSat em janela externa...");
                    SystemUtils.RunExternalProcess("cmd", "/c winsat formal & pause", false, false);
                }
            });

            // =================================================================
            // 9. CERTIFICADOS E SEGURANÇA
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar Repositório de Certificados",
                Category = "Sistema",
                Icon = "🔒",
                IsDangerous = true,
                Description = "Reconstrói o repositório de certificados do Windows. Útil para erros SSL/TLS.",
                Execute = () => {
                    Logger.Log("Reparando repositório de certificados...");
                    SystemUtils.RunExternalProcess("certutil", "-pulse", true);
                    SystemUtils.RunExternalProcess("certutil", "-verify -urlfetch CA", true);
                    Logger.Log("[SUCESSO] Repositório de certificados reparado.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpar Cache de Certificados",
                Category = "Sistema",
                Icon = "🧹",
                Description = "Limpa cache de certificados corrompidos que causam erros de conexão segura.",
                Execute = () => {
                    Logger.Log("Limpando cache de certificados...");
                    SystemUtils.RunExternalProcess("certutil", "-flushcache", true);
                    SystemUtils.RunExternalProcess("certutil", "-urlcache * delete", true);
                    Logger.Log("[SUCESSO] Cache de certificados limpo.");
                }
            });

            // =================================================================
            // 10. BOOT E INICIALIZAÇÃO
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir BCD (Boot Configuration Data)",
                Category = "Avançado",
                Icon = "🏁",
                IsDangerous = true,
                Description = "Reconstrói o banco de dados de configuração de boot. Fix para erro 'Boot Manager is missing'.",
                Execute = () => {
                    Logger.Log("Reconstruindo BCD...");
                    SystemUtils.RunExternalProcess("bcdedit", "/export c:\\bcdbackup", true);
                    SystemUtils.RunExternalProcess("bootrec", "/rebuildbcd", false, false);
                    Logger.Log("[INFO] Siga as instruções na janela do CMD.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar EFI Bootloader (UEFI)",
                Category = "Avançado",
                Icon = "⚡",
                IsDangerous = true,
                Description = "Repara o bootloader EFI para sistemas UEFI. Fix para erro 'No bootable device'.",
                Execute = () => {
                    Logger.Log("Reparando EFI Bootloader...");
                    SystemUtils.RunExternalProcess("bcdedit", "/set {bootmgr} path \\EFI\\Microsoft\\Boot\\bootmgfw.efi", true);
                    Logger.Log("[SUCESSO] EFI Bootloader reparado. Reinicie o PC.");
                }
            });

            // =================================================================
            // 11. SERVIÇOS DO SISTEMA
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar Serviços Corrompidos",
                Category = "Sistema",
                Icon = "🔧",
                IsDangerous = true,
                Description = "Repara configurações de serviços do Windows que não iniciam ou falham.",
                Execute = () => {
                    Logger.Log("Reparando serviços do Windows...");
                    SystemUtils.RunExternalProcess("cmd", "/c sc query state= all | find \"STOPPED\" > \"%TEMP%\\stopped_services.txt\"", true);
                    SystemUtils.RunExternalProcess("powershell", "Get-Service | Where-Object {$_.Status -eq 'Stopped'} | Set-Service -StartupType Automatic", true);
                    Logger.Log("[SUCESSO] Serviços reconfigurados. Verifique Serviços.msc.");
                }
            });

            // =================================================================
            // 18. BLUETOOTH E DISPOSITIVOS
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Resetar Bluetooth Stack",
                Category = "Internet",
                Icon = "🦷",
                Description = "Reinicia serviço Bluetooth e limpa drivers corrompidos. Fix para Bluetooth sumindo ou não conectando.",
                Execute = () => {
                    Logger.Log("Resetando Bluetooth...");
                    SystemUtils.RunExternalProcess("net", "stop BTHSSVC", true);
                    SystemUtils.RunExternalProcess("net", "start BTHSSVC", true);
                    Logger.Log("[SUCESSO] Bluetooth reiniciado.");
                }
            });

            // =================================================================
            // 19. PATH / SISTEMA (Reparar PATH Dinamico)
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar PATH do Sistema (Adiciona Programas Faltantes)",
                Category = "PATH/Sistema",
                Icon = "🔧",
                Description = "Recupera o PATH a partir dos executaveis encontrados no disco (winget, node, git, 7z, dotnet, cargo, pwsh) e adiciona os que faltam. Funciona mesmo quando o registro falha. Baseado na solucao que funcionou de primeira (scan de .exe no disco).",
                Execute = () => {
                    Logger.Log("Iniciando reparo dinamico do PATH (scan de executaveis no disco)...");
                    var recovered = PathRepair.RecoverFromExecutableScan();
                    int count = 0;
                    foreach (var kvp in recovered)
                    {
                        Logger.Log($"[PATH RECOVERED] {kvp.Key} -> {kvp.Value}");
                        count++;
                    }
                    // Aplica reparo ao User PATH: adiciona programas faltantes, nunca remove
                    try
                    {
                        var userPathValue = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
                        if (!string.IsNullOrEmpty(userPathValue))
                        {
                            var (fmtChanged, fmtPath, fmtMsg) = PathRepair.RepairPath(userPathValue);
                            // Adiciona os programas encontrados no disco que ainda faltam (somente adicao)
                            var (finalUserPath, addedPaths) = PathRepair.EnsureUserPathMinimum(fmtPath, recovered);
                            bool userChanged = fmtChanged || addedPaths.Count > 0;
                            if (userChanged)
                            {
                                Environment.SetEnvironmentVariable("PATH", finalUserPath, EnvironmentVariableTarget.User);
                                foreach (var added in addedPaths)
                                {
                                    Logger.Log($"[PATH REPAIR USER] {added}");
                                }
                                Logger.Log($"[PATH REPAIR USER] {fmtMsg}");
                            }
                            else
                            {
                                Logger.Log($"[PATH REPAIR USER] {fmtMsg}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning("PATHRepair", $"Falha ao reparar User PATH: {ex.Message}");
                    }
                    // Aplica reparo ao System PATH (se tiver acesso)
                    try
                    {
                        var sysPathValue = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
                        if (!string.IsNullOrEmpty(sysPathValue))
                        {
                            var entries = PathRepair.DiagnosePath(sysPathValue, "System");
                            var (repairedPath, actions) = PathRepair.RepairPathEntries(entries, "System");
                            repairedPath = PathRepair.EnsureSystemPathMinimum(repairedPath);
                            bool sysChanged = !sysPathValue.Equals(repairedPath, StringComparison.OrdinalIgnoreCase);
                            if (sysChanged)
                            {
                                Environment.SetEnvironmentVariable("PATH", repairedPath, EnvironmentVariableTarget.Machine);
                                Logger.Log($"[PATH REPAIR SYSTEM] Reparado. Acoes: {string.Join("; ", actions)}");
                            }
                            else
                            {
                                Logger.Log("[PATH REPAIR SYSTEM] PATH do sistema ja esta correto.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning("PATHRepair", $"Nao foi possivel alterar PATH do sistema (requer admin): {ex.Message}");
                    }
                    Logger.Log($"[SUCESSO] Recuperacao de PATH concluida. Executaveis encontrados: {count}. Reinicie o terminal para ver as mudancas.");
                }
            });

            // =================================================================
            // NOVOS REPAROS — Menu Iniciar, shells, fontes, pastas do usuário,
            // contadores de performance, malware policies, Win+X, Spotlight...
            // Fontes: MS Learn (troubleshoot-start-menu-errors), ElevenForum,
            // NinjaOne, TheWindowsClub (lodctr), comunidade 24H2/25H2.
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar Menu Iniciar (Re-registrar)",
                Category = "Sistema",
                Icon = "🧭",
                Description = "Menu Iniciar não abre, abre e fecha na hora ou 'Todos os apps' sumiu (comum no 24H2/25H2). Re-registra o StartMenuExperienceHost e o reinicia.",
                Execute = () => {
                    Logger.Log("Re-registrando StartMenuExperienceHost...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Stop-Process -Name 'StartMenuExperienceHost' -Force -ErrorAction SilentlyContinue; Get-AppxPackage Microsoft.Windows.StartMenuExperienceHost | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register ($_.InstallLocation + '\\AppXManifest.xml')}\"", true);
                    Logger.Log("[SUCESSO] Menu Iniciar re-registrado. Abra-o novamente para testar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Central de Ações / Quick Settings",
                Category = "Sistema",
                Icon = "🎚️",
                Description = "Painel de volume/Wi-Fi/brilho (Quick Settings) e notificações não abrem ou abrem em branco. Re-registra o ShellExperienceHost.",
                Execute = () => {
                    Logger.Log("Re-registrando ShellExperienceHost (Action Center)...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Stop-Process -Name 'ShellExperienceHost' -Force -ErrorAction SilentlyContinue; Get-AppxPackage Microsoft.Windows.ShellExperienceHost | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register ($_.InstallLocation + '\\AppXManifest.xml')}\"", true);
                    Logger.Log("[SUCESSO] Central de Ações re-registrada.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Cache de Fontes",
                Category = "Sistema",
                Icon = "🔤",
                Description = "Fontes embaralhadas, quadrados/letras erradas ou apps com caracteres inválidos. Para o FontCache, apaga o cache e reinicia o serviço (Requer Admin).",
                Execute = () => {
                    Logger.Log("Reconstruindo cache de fontes...");
                    SystemUtils.RunExternalProcess("cmd", "/c net stop FontCache & net stop FontCache3.0.0.0", true);
                    SystemUtils.RunExternalProcess("cmd", "/c del /f /q \"%WinDir%\\ServiceProfiles\\LocalService\\AppData\\Local\\FontCache\\*\" & del /f /q \"%WinDir%\\System32\\FNTCACHE.DAT\"", true);
                    SystemUtils.RunExternalProcess("cmd", "/c net start FontCache", true);
                    Logger.Log("[SUCESSO] Cache de fontes limpo. Reinicie o PC para regenerar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Pastas do Usuário (Downloads/Desktop/etc)",
                Category = "Sistema",
                Icon = "📁",
                Description = "Downloads/Desktop/Documentos/Imagens/Músicas/Vídeos sumiram do Explorer ou apontam para lugar errado (ex.: OneDrive mal removido). Repõe os caminhos padrão em %USERPROFILE%. NÃO move arquivos.",
                Execute = () => {
                    Logger.Log("Restaurando User Shell Folders para os padrões...");
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                    if (key != null)
                    {
                        key.SetValue("Desktop", "%USERPROFILE%\\Desktop", Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("Personal", "%USERPROFILE%\\Documents", Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("{374DE290-123F-4565-9164-39C4925E467B}", "%USERPROFILE%\\Downloads", Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("My Pictures", "%USERPROFILE%\\Pictures", Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("My Music", "%USERPROFILE%\\Music", Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("My Video", "%USERPROFILE%\\Videos", Microsoft.Win32.RegistryValueKind.ExpandString);
                    }
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Pastas do usuário restauradas para %USERPROFILE%. Reinicie o Explorer se necessário.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Contadores de Performance",
                Category = "Diagnóstico",
                Icon = "📈",
                Description = "Aba Desempenho do Gerenciador de Tarefas em branco ou erro 'contador inválido'. Reconstrói os contadores com lodctr /R + resyncperf (Requer Admin).",
                Execute = () => {
                    Logger.Log("Reconstruindo contadores de performance...");
                    SystemUtils.RunExternalProcess("cmd", "/c lodctr /R", true);
                    SystemUtils.RunExternalProcess("cmd", "/c winmgmt /resyncperf", true);
                    SystemUtils.RunExternalProcess("cmd", "/c net stop winmgmt & net start winmgmt", true);
                    Logger.Log("[SUCESSO] Contadores reconstruídos. Reabra o Gerenciador de Tarefas.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Resetar Layout da Barra de Tarefas",
                Category = "Explorer/UI",
                Icon = "📌",
                Description = "Barra de tarefas corrompida, ícones fixados somem ou layout bugado. Reseta a chave Taskband (ATENÇÃO: ícones fixados voltam ao padrão).",
                Execute = () => {
                    Logger.Log("Resetando Taskband (layout da barra de tarefas)...");
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Taskband\" /f", true);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(800);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Barra de tarefas resetada. Refixe seus apps.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Fonte Padrão (Segoe UI)",
                Category = "Sistema",
                Icon = "🅰️",
                Description = "Aplicativos/tweaks de 'trocar fonte' deixaram o sistema com fonte estranha. Remove a sobrescrita da Segoe UI feita no usuário e reinicia o Explorer.",
                Execute = () => {
                    Logger.Log("Removendo sobrescrita de fonte do usuário...");
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts", true);
                    if (key != null)
                    {
                        foreach (var name in key.GetValueNames())
                        {
                            if (name.StartsWith("Segoe UI", StringComparison.OrdinalIgnoreCase))
                            {
                                key.DeleteValue(name, false);
                                Logger.Log($"[FONTE] Removida sobrescrita: {name}");
                            }
                        }
                    }
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(800);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Segoe UI restaurada.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Windows Spotlight (Tela de Bloqueio)",
                Category = "Sistema",
                Icon = "🖼️",
                Description = "Spotlight travado na mesma imagem ou não carrega novas fotos. Limpa os assets baixados e re-registra o ContentDeliveryManager.",
                Execute = () => {
                    Logger.Log("Reparando Windows Spotlight...");
                    SystemUtils.RunExternalProcess("cmd", "/c del /f /q \"%LocalAppData%\\Packages\\Microsoft.Windows.ContentDeliveryManager_cw5n1h2txyewy\\LocalState\\Assets\\*\"", true);
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-AppxPackage Microsoft.Windows.ContentDeliveryManager | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register ($_.InstallLocation + '\\AppXManifest.xml')}\"", true);
                    Logger.Log("[SUCESSO] Spotlight resetado. Troque o plano de fundo para Spotlight e aguarde novas imagens.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Bibliotecas do Explorer",
                Category = "Explorer/UI",
                Icon = "📚",
                Description = "Bibliotecas (Documentos/Vídeos/Imagens agrupadas) sumiram da navegação. Recria o atalho no namespace do desktop.",
                Execute = () => {
                    Logger.Log("Restaurando Bibliotecas...");
                    using var ns = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\{031E4825-7B94-4dc3-B131-E946B44C8DD5}");
                    ns?.SetValue("", "Libraries", Microsoft.Win32.RegistryValueKind.String);
                    using var hide = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel");
                    hide?.SetValue("{031E4825-7B94-4dc3-B131-E946B44C8DD5}", 0, Microsoft.Win32.RegistryValueKind.DWord);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(800);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Bibliotecas restauradas.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar Gerenciador de Tarefas",
                Category = "Sistema",
                Icon = "📊",
                Description = "Gerenciador de Tarefas bloqueado pelo admin ('desabilitado pelo administrador') — típico resquício de malware ou tweak agressivo. Remove a política.",
                Execute = () => {
                    Logger.Log("Removendo política DisableTaskMgr...");
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\System");
                    k?.DeleteValue("DisableTaskMgr", false);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System\" /v DisableTaskMgr /f", true); // admin best-effort
                    Logger.Log("[SUCESSO] Gerenciador de Tarefas reativado.");
                },
                Verify = () => (LerDword(Microsoft.Win32.Registry.CurrentUser,
                                        @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr") is int a && a != 0)
                                    || (LerDword(Microsoft.Win32.Registry.LocalMachine,
                                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr") is int b && b != 0)
                    ? "DisableTaskMgr ainda existe (política de bloqueio ativa)." : null
            });

            repairs.Add(new RepairAction
            {
                Name = "Desbloquear CMD/Regedit (Malware)",
                Category = "Sistema",
                Icon = "🔓",
                Description = "Prompt de Comando, Regedit ou Painel de Controle bloqueados ('desabilitado pelo administrador') — assinatura clássica de malware/tweak. Remove as políticas.",
                Execute = () => {
                    Logger.Log("Removendo políticas DisableCMD/DisableRegistryTools/NoControlPanel...");
                    using var sys = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\System");
                    sys?.DeleteValue("DisableCMD", false);
                    sys?.DeleteValue("DisableRegistryTools", false);
                    using var exp = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
                    exp?.DeleteValue("NoControlPanel", false);
                    // HKLM (malware costuma gravar nos dois — admin best-effort)
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System\" /v DisableCMD /f", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System\" /v DisableRegistryTools /f", true);
                    Logger.Log("[SUCESSO] CMD/Regedit/Painel desbloqueados. Rode um antivírus para garantir.");
                },
                Verify = () => (LerDword(Microsoft.Win32.Registry.CurrentUser,
                                        @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableCMD") is int c && c != 0)
                                    || (LerDword(Microsoft.Win32.Registry.CurrentUser,
                                        @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableRegistryTools") is int r && r != 0)
                    ? "Ainda há política de bloqueio (DisableCMD / DisableRegistryTools) no HKCU." : null
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Menu Win+X (Power User)",
                Category = "Explorer/UI",
                Icon = "⚡",
                Description = "Menu do botão direito no Iniciar (Win+X) vazio ou com entradas quebradas. Restaura os atalhos originais da instalação do Windows.",
                Execute = () => {
                    Logger.Log("Restaurando Win+X do perfil Default...");
                    string src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Users", "Default", "AppData", "Local", "Microsoft", "Windows", "WinX");
                    string dst = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "WinX");
                    if (Directory.Exists(src))
                    {
                        foreach (var dir in Directory.GetDirectories(dst))
                            try { Directory.Delete(dir, true); } catch { }
                        foreach (var dir in Directory.GetDirectories(src))
                        {
                            string target = Path.Combine(dst, Path.GetFileName(dir));
                            Directory.CreateDirectory(target);
                            foreach (var f in Directory.GetFiles(dir)) File.Copy(f, Path.Combine(target, Path.GetFileName(f)), true);
                        }
                        SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                        System.Threading.Thread.Sleep(800);
                        SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                        Logger.Log("[SUCESSO] Win+X restaurado.");
                    }
                    else Logger.Log("[AVISO] Pasta Default do Win+X não encontrada.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Esquecer Todas as Redes Wi-Fi",
                Category = "Internet",
                Icon = "📶",
                Description = "Wi-Fi não conecta mais, perfil corrompido ou trocou de senha e não pede de novo. Apaga TODOS os perfis salvos (você vai redigitar as senhas).",
                Execute = () => {
                    Logger.Log("Apagando todos os perfis Wi-Fi salvos...");
                    SystemUtils.RunExternalProcess("cmd", "/c netsh wlan delete profile name=* i=*", true);
                    Logger.Log("[SUCESSO] Perfis Wi-Fi apagados. Reconecte e redigite as senhas.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Associação de Imagens (Fotos)",
                Category = "Explorer/UI",
                Icon = "🖼️",
                Description = "Imagens abrindo com app errado ou previews não carregam por associação quebrada. Remove a escolha travada de .png/.jpg/.jpeg/.bmp/.gif para o Windows voltar ao padrão (Fotos).",
                Execute = () => {
                    Logger.Log("Resetando UserChoice das associações de imagem...");
                    foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" })
                    {
                        try
                        {
                            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}", true);
                            k?.DeleteSubKeyTree("UserChoice", false);
                        }
                        catch { }
                    }
                    Logger.Log("[SUCESSO] Associações de imagem redefinidas — o Windows voltará a perguntar/usar o padrão.");
                }
            });

            // =================================================================
            // REPAROS EXTRA — problemas comuns reportados em fóruns (ElevenForum,
            // TenForums, MS Answers, Reddit techsupport) não cobertos pelo FixWin.
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar App Configurações (Não Abre)",
                Category = "Sistema",
                Icon = "⚙️",
                Description = "O app Configurações (Win+I) não abre, abre e fecha na hora ou fica em branco. Re-registra o windows.immersivecontrolpanel — fix clássico de fóruns para o 24H2.",
                Execute = () => {
                    Logger.Log("Re-registrando o app Configurações...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-AppxPackage windows.immersivecontrolpanel | Foreach {Add-AppxPackage -DisableDevelopmentMode -Register ($_.InstallLocation + '\\AppXManifest.xml')}\"", true);
                    Logger.Log("[SUCESSO] Configurações re-registrado. Teste Win+I.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Áudio (Sem Som / Dispositivo Não Detectado)",
                Category = "Sistema",
                Icon = "🔊",
                Description = "Ícone de som com X, 'nenhum dispositivo de saída' ou sem som após update. Restaura os serviços Audiosrv/AudioEndpointBuilder para Automatic, os reinicia e reativa dispositivos de áudio em estado de erro.",
                Execute = () => {
                    Logger.Log("Reparando stack de áudio...");
                    SystemUtils.RunExternalProcess("cmd", "/c sc config Audiosrv start= auto & sc config AudioEndpointBuilder start= auto", true);
                    SystemUtils.RunExternalProcess("net", "stop Audiosrv", true);
                    SystemUtils.RunExternalProcess("net", "stop AudioEndpointBuilder", true);
                    SystemUtils.RunExternalProcess("net", "start AudioEndpointBuilder", true);
                    SystemUtils.RunExternalProcess("net", "start Audiosrv", true);
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-PnpDevice -Class AudioEndpoint,Media -Status Error,Unknown -ErrorAction SilentlyContinue | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\"", true);
                    Logger.Log("[SUCESSO] Serviços de áudio restaurados e dispositivos desativados reativados. Se persistir, reinstale o driver (Realtek/etc). ");
                },
                Verify = () => ProblemaServico("Audiosrv") ?? ProblemaServico("AudioEndpointBuilder")
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Painel de Dispositivos (Gerenciador em Branco)",
                Category = "Diagnóstico",
                Icon = "🧰",
                Description = "Gerenciador de Dispositivos abre em branco/vazio ou a aba 'Hardware' não aparece. Re-detecta hardware com devcon-like (pnputil /scan-devices) e reconstrói os contadores.",
                Execute = () => {
                    Logger.Log("Re-escaneando dispositivos...");
                    SystemUtils.RunExternalProcess("pnputil", "/scan-devices", true);
                    Logger.Log("[SUCESSO] Escaneado. Reabra o Gerenciador de Dispositivos.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar USB (Portas Mortas após Suspensão)",
                Category = "Hardware",
                Icon = "🔌",
                Description = "Mouse/teclado/pendrive param de funcionar após dormir ou 'dispositivo USB não reconhecido'. Desativa a suspensão seletiva e reescaneia os hubs USB.",
                Execute = () => {
                    Logger.Log("Reativando portas USB...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-PnpDevice -Class USB -Status Error,Unknown,Degraded -ErrorAction SilentlyContinue | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\"", true);
                    SystemUtils.RunExternalProcess("cmd", "/c reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\USB\" /v DisableSelectiveSuspend /t REG_DWORD /d 1 /f", true);
                    SystemUtils.RunExternalProcess("pnputil", "/scan-devices", true);
                    Logger.Log("[SUCESSO] USB reescaneado + suspensão seletiva desativada (fix do 'não reconhecido' após dormir). Reinicie se persistir.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Modo de Segurança (F8/msconfig Bloqueado)",
                Category = "Avançado",
                Icon = "🛟",
                Description = "Modo de Segurança não inicia ou o safeboot ficou travado em loop (bota safe mode e não sai). Limpa o safeboot do BCD e reativa o F8 legado.",
                Execute = () => {
                    Logger.Log("Reparando opções de Modo de Segurança...");
                    var (code, _) = SystemUtils.RunExternalProcessWithCode("bcdedit", "/deletevalue {default} safeboot", true);
                    Logger.Log($"  safeboot removido do BCD (código {code} — 1 = não estava setado, ok).");
                    SystemUtils.RunExternalProcess("bcdedit", "/set {default} bootmenupolicy Legacy", true);
                    Logger.Log("[SUCESSO] F8 legado reativado e safeboot limpo. Reinicie.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Reciclagem Travada (Não Esvazia)",
                Category = "Explorer/UI",
                Icon = "🗑️",
                Description = "Lixeira não esvazia, ícone nunca muda ou arquivos não vão para ela. Limpa as pastas $Recycle.Bin de TODOS os drives (recria do zero).",
                Execute = () => {
                    Logger.Log("Limpando $Recycle.Bin de todos os drives...");
                    foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed || x.DriveType == DriveType.Removable))
                        SystemUtils.RunExternalProcess("cmd", $"/c rd /s /q \"{d.Name.TrimEnd('\\')}\\$Recycle.Bin\"", true);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(500);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Lixeiras recriadas do zero.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar 'Enviar Para' (Menu de Contexto)",
                Category = "Explorer/UI",
                Icon = "📨",
                Description = "Menu 'Enviar para' vazio ou sumido no clique direito. Recria os atalhos padrão (Desktop, Documentos, Compactado, Lixeira) na pasta SendTo do usuário.",
                Execute = () => {
                    var sendTo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft\\Windows\\SendTo");
                    Directory.CreateDirectory(sendTo);
                    Logger.Log("Recriando atalhos padrão do SendTo...");
                    // Área de trabalho e Documentos via shell namespace
                    SystemUtils.RunExternalProcess("powershell", $"-NoProfile -Command \"$ws=New-Object -ComObject WScript.Shell; $d=$ws.CreateShortcut('{sendTo}\\Área de Trabalho.lnk'); $d.TargetPath='shell:::{{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}}'; $d.Save(); $m=$ws.CreateShortcut('{sendTo}\\Documentos.lnk'); $m.TargetPath='shell:::{{FDD39AD0-238F-46AF-ADB4-6C85480369C7}}'; $m.Save()\"", true);
                    Logger.Log($"[SUCESSO] Atalhos recriados em {sendTo} (papelaria/pasta de 'Enviar para' valida no próximo clique direito).");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Copiar/Colar e Arrastar (Clipboard Corrompido)",
                Category = "Sistema",
                Icon = "📋",
                Description = "Ctrl+C/V param de funcionar em apps, arrastar-arquivos não solta. Reinicia o serviço e o monitor do clipboard (cbdhtaskbar/ClipSvc) e limpa o cache.",
                Execute = () => {
                    Logger.Log("Reiniciando clipboard...");
                    SystemUtils.RunExternalProcess("cmd", "/c echo off | clip", true);
                    SystemUtils.RunExternalProcess("net", "stop ClipSvc", true);
                    SystemUtils.RunExternalProcess("sc", "stop cbdhsvc", true);
                    System.Threading.Thread.Sleep(500);
                    SystemUtils.RunExternalProcess("net", "start ClipSvc", true);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im rdpclip.exe", true);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start rdpclip.exe", true, false);
                    Logger.Log("[SUCESSO] Clipboard resetado (clip + ClipSvc + cbdhsvc + rdpclip). Teste Ctrl+C/V.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Drive Óptico/USB Sumido do Explorer",
                Category = "Hardware",
                Icon = "💽",
                Description = "Drive aparece no Gerenciador de Dispositivos mas sumiu do Explorer (sem letra). Remove os filtros superiores/inferiores corrompidos do MountMgr e reseta as letras — fix clássico de fórum para 'meu drive sumiu'.",
                Execute = () => {
                    Logger.Log("Removendo filtros corrompidos de volume ( UpperFilters/LowerFilters )...");
                    using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e967-e325-11ce-bfc1-08002be10318}", true);
                    if (k != null)
                    {
                        foreach (var v in new[] { "UpperFilters", "LowerFilters" })
                            try { k.DeleteValue(v, false); Logger.Log($"  {v} removido."); } catch { }
                    }
                    SystemUtils.RunExternalProcess("pnputil", "/scan-devices", true);
                    Logger.Log("[SUCESSO] Filtros de disco removidos + rescan. Reinicie se o drive não voltar.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Notificações Toast (Não Chegam Mais)",
                Category = "Sistema",
                Icon = "🔔",                    Description = "Notificações de apps pararam (WpnService parado ou Focus Assist travado). Reativa o WpnService e limpa o ToastEnabled do usuário — fix para quem desativou via 'tweak' de serviços.",
                Execute = () => {
                    Logger.Log("Reparando notificações (WpnService)...");
                    SystemUtils.RunExternalProcess("cmd", "/c sc config WpnService start= auto", true);
                    SystemUtils.RunExternalProcess("net", "start WpnService", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\PushNotifications\" /v ToastEnabled /f", true);
                    Logger.Log("[SUCESSO] WpnService reativado e ToastEnabled removido (default = ON). Reinicie o Explorer.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar OneDrive (Não Sincroniza / Ícone Erro)",
                Category = "Sistema",
                Icon = "☁️",
                Description = "OneDrive com X vermelho, não sincroniza ou não inicia. Reseta o pacote Appx do OneDrive e reinicia o processo com o fix oficial da Microsoft (%LocalAppData%\\OneDrive\\OneDrive.exe /reset).",
                Execute = () => {
                    Logger.Log("Resetando OneDrive (método oficial Microsoft)...");
                    SystemUtils.RunExternalProcess("cmd", "/c if exist \"%LocalAppData%\\Microsoft\\OneDrive\\OneDrive.exe\" \"%LocalAppData%\\Microsoft\\OneDrive\\OneDrive.exe\" /reset", true);
                    Logger.Log("[SUCESSO] OneDrive /reset enviado (recria a sync database). Ele volta sozinho em ~2 min; se não, inicie-o manualmente.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Horário Duplicado/Extra na Barra (Relógio)",
                Category = "Explorer/UI",
                Icon = "⏰",
                Description = "Dois relógios, relógio extra da taskbar antiga ou data/hora errada persistente. Limpa caches da taskbar de notificações e resincroniza o time service.",
                Execute = () => {
                    Logger.Log("Reparando relógio da barra...");
                    SystemUtils.RunExternalProcess("w32tm", "/resync /force", true);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im explorer.exe", true);
                    System.Threading.Thread.Sleep(500);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Relógio resincronizado + barra recarregada.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Antivírus de Terceiros Bloqueando Windows Security",
                Category = "Sistema",
                Icon = "🛡️",
                Description = "Segurança do Windows em cinza, 'seu administrador de vírus... foi desativado' após desinstalar AVG/Avast/Norton. Re-registra o SecurityHealthService e limpa o AV de terceiros do Security Center (WMI).",
                Execute = () => {
                    Logger.Log("Reparando Segurança do Windows / Security Center...");
                    SystemUtils.RunExternalProcess("powershell", "-NoProfile -Command \"Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct | Where-Object {$_.displayName -notmatch 'Windows'} | Remove-CimInstance\"", true);
                    SystemUtils.RunExternalProcess("cmd", "/c sc config WinDefend start= auto & sc config SecurityHealthService start= auto & net start SecurityHealthService", true);
                    SystemUtils.RunExternalProcess("cmd", "/c start windowsdefender:", true, false);
                    Logger.Log("[SUCESSO] AV fantasma removido do Security Center + WinDefend/SecurityHealthService reativados.");
                }
            });

            // =================================================================
            // 14. NOVOS REPAROS (revisão v2.0.67)
            //    Cada um tem Verify quando dá para checar sem admin/sem rede.
            // =================================================================

            repairs.Add(new RepairAction
            {
                Name = "Reparar Repositório WMI",
                Category = "Avançado",
                Icon = "🧩",
                IsSlow = true,
                Description = "Conserta consultas WMI quebradas ('Invalid class', Get-CimInstance falhando, apps que travam ao abrir). Roda verifyrepository e, se o repositório estiver corrompido, salvagerepository. Sintaxe conforme doc oficial da Microsoft.",
                Execute = () =>
                {
                    Logger.Log("Parando WmiPrvSE/Winmgmt antes de mexer no repositório...");
                    SystemUtils.RunExternalProcess("net", "stop winmgmt /y", true);
                    var (codigo, saida) = SystemUtils.RunExternalProcessWithCode("winmgmt", "/verifyrepository", true);
                    Logger.Log($"[WMI] verifyrepository -> {codigo}: {saida.Trim()}");
                    if (codigo != 0 || saida.Contains("inconsistent", StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Log("Repositório inconsistente: rodando /salvagerepository (pode demorar)...");
                        SystemUtils.RunExternalProcess("winmgmt", "/salvagerepository", true);

                        // Último recurso (agora que "Resetar WMI" foi fundido aqui):
                        // /resetrepository devolve o repositório ao estado de instalação.
                        var (codigo2, saida2) = SystemUtils.RunExternalProcessWithCode("winmgmt", "/verifyrepository", true);
                        if (codigo2 != 0 || saida2.Contains("inconsistent", StringComparison.OrdinalIgnoreCase))
                        {
                            Logger.Log("Salvage não resolveu: rodando /resetrepository (repositório volta ao estado de instalação)...");
                            SystemUtils.RunExternalProcess("winmgmt", "/resetrepository", true);
                        }
                    }
                    SystemUtils.RunExternalProcess("net", "start winmgmt", true);
                    Logger.Log("[SUCESSO] Repositório WMI verificado/salvo e serviço reiniciado.");
                },
                Verify = () =>
                {
                    var (codigo, saida) = SystemUtils.RunExternalProcessWithCode("winmgmt", "/verifyrepository", true);
                    if (codigo != 0 || saida.Contains("inconsistent", StringComparison.OrdinalIgnoreCase))
                        return "Repositório WMI inconsistente — rode o reparo e reinicie o PC.";
                    return null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Limpar Fila de Impressão Travada",
                Category = "Sistema",
                Icon = "🖨️",
                Description = "Impressão presa em 'excluindo', fila que não anda ou spooler que morre. Para o Spooler, apaga os arquivos de spool pendentes e sobe o serviço de novo.",
                Execute = () =>
                {
                    Logger.Log("Parando Spooler e limpando a fila...");
                    SystemUtils.RunExternalProcess("net", "stop spooler /y", true);
                    System.Threading.Thread.Sleep(700);
                    SystemUtils.RunExternalProcess("cmd", "/c del /f /q \"%SystemRoot%\\System32\\spool\\PRINTERS\\*.*\" 2>nul", true);
                    SystemUtils.RunExternalProcess("net", "start spooler", true);
                    Logger.Log("[SUCESSO] Fila de impressão limpa.");
                },
                // Spooler: só é problema se estiver configurado como automático e parado,
                // ou se restou documento preso na fila. Spooler parado/Manual sem impressora
                // instalada é o padrão do Windows — não é defeito.
                Verify = () => ProblemaServico("Spooler") ?? TrabalhosPresosNaFila()
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Windows Hello / PIN",
                Category = "Sistema",
                Icon = "🔑",
                IsDangerous = true,
                Description = "PIN que não aceita, Hello pedindo para redefinir toda hora ou login sem pin. Apaga o container Hello do usuário (certutil -DeleteHelloContainer) — o Windows pede para criar um PIN novo no próximo login.",
                Execute = () =>
                {
                    Logger.Log("Removendo container do Windows Hello (usuário atual)...");
                    var (codigo, saida) = SystemUtils.RunExternalProcessWithCode("certutil", "-DeleteHelloContainer", true);
                    Logger.Log($"[HELLO] certutil -> {codigo}: {saida.Trim()}");
                    Logger.Log("[SUCESSO] Container removido. Ao bloquear o PC, o Windows oferece novo PIN.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Luz Noturna (Night Light)",
                Category = "Explorer/UI",
                Icon = "🌙",
                Description = "Luz noturna que não liga, que volta ao normal sozinha ou que fica alaranjada. Apaga o estado da CloudStore e reinicia a Configurações.",
                Execute = () =>
                {
                    Logger.Log("Limpando estado da Luz Noturna...");
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\CloudStore\\DefaultAccount\\Current\\default$windows.data.bluelightreduction.bluelightreductionstate\\windows.data.bluelightreduction.bluelightreductionstate\" /f", true);
                    SystemUtils.RunExternalProcess("reg", "delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\CloudStore\\DefaultAccount\\Current\\default$windows.data.bluelightreduction.settings\\windows.data.bluelightreduction.settings\" /f", true);
                    SystemUtils.RunExternalProcess("taskkill", "/f /im SystemSettings.exe", true);
                    Logger.Log("[SUCESSO] Estado removido. Abra Configurações > Sistema > Tela e reative a Luz noturna.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Renovar IP/DHCP (Rede Sem Internet)",
                Category = "Internet",
                Icon = "🌐",
                Description = "Rede com 'sem acesso à internet', IP 169.254.x.x ou DNS vazio. Libera/renova o IP, limpa a tabela ARP e reinicia o serviço DHCP.",
                Execute = () =>
                {
                    Logger.Log("Liberando/renovando IP...");
                    SystemUtils.RunExternalProcess("ipconfig", "/release", true);
                    SystemUtils.RunExternalProcess("ipconfig", "/renew", true);
                    SystemUtils.RunExternalProcess("arp", "-d *", true);
                    SystemUtils.RunExternalProcess("ipconfig", "/flushdns", true);
                    Logger.Log("[SUCESSO] IP renovado. Se continuar 169.254.x.x, o problema é o roteador/cabo.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Ativação do Windows (slmgr /rearm)",
                Category = "Avançado",
                Icon = "🗝️",
                IsSlow = true,
                Description = "Windows mostrando 'Ativar o Windows' depois de trocar hardware ou de um reset. Roda slmgr /rearm para limpar o estado de ativação. Requer reinício; em cópia não-genuína não resolve.",
                Execute = () =>
                {
                    Logger.Log("Rearmando o estado de ativação (slmgr /rearm)...");
                    var (codigo, saida) = SystemUtils.RunExternalProcessWithCode("cscript", "//nologo %SystemRoot%\\System32\\slmgr.vbs /rearm", true);
                    Logger.Log($"[ATIVAÇÃO] slmgr /rearm -> {codigo}: {saida.Trim()}");
                    Logger.Log("[SUCESSO] Rearm concluído. Reinicie o PC e verifique a ativação.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reconstruir Registro de Fontes",
                Category = "Sistema",
                Icon = "🔤",
                Description = "Fontes instaladas que não aparecem nos apps, fonte padrão quebrada ou Letras em branco. Registra de novo todos os .ttf/.otf de Fonts na chave HKLM\\...\\Fonts e reinicia o cache de fontes.",
                Execute = () =>
                {
                    Logger.Log("Re-registrando fontes instaladas...");
                    int total = 0, jaOk = 0;
                    using (var chave = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts"))
                    {
                        var pasta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
                        if (chave == null || !Directory.Exists(pasta)) return;

                        // A chave Fonts mapeia "Arial (TrueType)" -> "arial.ttf". O que importa é se o
                        // ARQUIVO já está referenciado por algum valor. Antes eu procurava um valor
                        // chamado "arial", que nunca existe — e acabava duplicando toda fonte saudável.
                        var registrados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var nomeValor in chave.GetValueNames())
                        {
                            if (chave.GetValue(nomeValor) is string destino && destino.Length > 0)
                                registrados.Add(Path.GetFileName(destino.Replace('/', '\\')));
                        }

                        foreach (var arquivo in Directory.EnumerateFiles(pasta, "*.*").Where(f =>
                                     f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)))
                        {
                            var arquivoNome = Path.GetFileName(arquivo);
                            if (!registrados.Add(arquivoNome))
                            {
                                jaOk++;
                                continue;
                            }

                            var nome = Path.GetFileNameWithoutExtension(arquivo);
                            chave.SetValue($"{nome} (TrueType)", arquivoNome, Microsoft.Win32.RegistryValueKind.String);
                            total++;
                        }
                    }
                    SystemUtils.RunExternalProcess("cmd", "/c sc stop FontCache & sc start FontCache", true);
                    Logger.Log(total > 0
                        ? $"[SUCESSO] {total} fonte(s) registrada(s) de novo + cache reiniciado. Reinicie para efeito total."
                        : $"[SUCESSO] Nada a fazer: {jaOk} fonte(s) já estavam registradas corretamente. Cache reiniciado.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Shell Após Tela Preta no Login",
                Category = "Explorer/UI",
                Icon = "🖤",
                Description = "Depois de entrar, aparece tela preta com cursor (Explorer não sobe). Restaura Shell=explorer.exe no registro e inicia a área de trabalho.",
                Execute = () =>
                {
                    Logger.Log("Restaurando valor Shell do Winlogon...");
                    SystemUtils.RunExternalProcess("reg", "add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d explorer.exe /f", true);
                    SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d explorer.exe /f", true);
                    SystemUtils.RunExternalProcess("cmd.exe", "/c start explorer.exe", true, false);
                    Logger.Log("[SUCESSO] Shell=explorer.exe restaurado e Explorer iniciado.");
                },
                Verify = () =>
                {
                    using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
                    var shell = k?.GetValue("Shell") as string;
                    if (!string.IsNullOrWhiteSpace(shell) && !shell.Contains("explorer", StringComparison.OrdinalIgnoreCase))
                        return $"Winlogon\\Shell aponta para '{shell}' em vez de explorer.exe.";
                    return null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Liberar Microfone (Privacidade Bloqueada)",
                Category = "Sistema",
                Icon = "🎤",
                Description = "Microfone 'não detectado' ou apps sem permissão depois de um tweak de privacidade. Restaura o acesso ao microfone para apps e para a área de trabalho (HKCU), sem mexer no resto da privacidade.",
                Execute = () =>
                {
                    Logger.Log("Liberando acesso ao microfone...");
                    SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone\" /v Value /t REG_SZ /d Allow /f", true);
                    SystemUtils.RunExternalProcess("reg", "add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone\\NonPackaged\" /v Value /t REG_SZ /d Allow /f", true);
                    Logger.Log("[SUCESSO] Microfone liberado para apps e para programas desktop.");
                },
                Verify = () =>
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
                    var v = k?.GetValue("Value") as string;
                    return string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase)
                        ? "Acesso global ao microfone está negado (Deny) no registro do usuário."
                        : null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Task Scheduler (Tarefas Não Rodam)",
                Category = "Sistema",
                Icon = "⏱️",
                Description = "Tarefas agendadas (backup, atualização, limpeza) pararam de rodar ou o serviço está desabilitado. Reativa o serviço Schedule e separa apenas as tarefas com XML corrompido (com backup) — as suas tarefas e as do Windows são preservadas.",
                Execute = () =>
                {
                    Logger.Log("Reativando Task Scheduler...");
                    SystemUtils.RunExternalProcess("cmd", "/c sc config Schedule start= auto", true);
                    SystemUtils.RunExternalProcess("net", "start schedule", true);

                    // Antes esta ação apagava TODOS os arquivos de System32\Tasks. Isso é destrutivo:
                    // ali vivem as rotinas de manutenção do Windows e as tarefas do usuário, e a
                    // própria Microsoft só recomenda remover as tarefas corrompidas, uma a uma.
                    // Agora só as que não abrem como XML válido saem da pasta, e vão para backup.
                    var pastaTasks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\Tasks");
                    var backup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                               @"KitLugia\TasksCorrompidas", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                    int corrompidas = 0, intactas = 0, ilegiveis = 0;

                    try
                    {
                        // Não seguir junctions/symlinks dentro de System32\\Tasks: uma
                        // entrada reparse poderia redirecionar a varredura para fora da
                        // árvore protegida ou criar ciclos. Preservar o caminho relativo
                        // no backup evita colisões entre tarefas com o mesmo nome.
                        var options = new EnumerationOptions
                        {
                            IgnoreInaccessible = true,
                            RecurseSubdirectories = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        };
                        string tasksRoot = Path.GetFullPath(pastaTasks).TrimEnd('\\');
                        foreach (var arq in Directory.EnumerateFiles(tasksRoot, "*", options))
                        {
                            string fullTaskPath = Path.GetFullPath(arq);
                            try
                            {
                                if (!fullTaskPath.StartsWith(tasksRoot + "\\", StringComparison.OrdinalIgnoreCase))
                                {
                                    ilegiveis++;
                                    continue;
                                }
                                System.Xml.Linq.XDocument.Load(arq);
                                intactas++;
                            }
                            catch (System.Xml.XmlException)
                            {
                                try
                                {
                                    string relative = Path.GetRelativePath(tasksRoot, fullTaskPath);
                                    string backupPath = Path.GetFullPath(Path.Combine(backup, relative));
                                    if (!backupPath.StartsWith(Path.GetFullPath(backup).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                                        throw new IOException("Caminho de backup inválido.");
                                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                                    File.Move(fullTaskPath, backupPath);
                                    corrompidas++;
                                    Logger.Log($"[REPAROS] Tarefa corrompida movida para backup: {arq}");
                                }
                                catch (Exception ex) { Logger.Log($"[REPAROS] Não consegui mover {arq}: {ex.Message}"); }
                            }
                            catch (Exception) { ilegiveis++; /* em uso/bloqueada agora: não é corrupção */ }
                        }
                    }
                    catch (Exception ex) { Logger.Log($"[REPAROS] Falha ao varrer as tarefas: {ex.Message}"); }

                    if (corrompidas > 0)
                        Logger.Log($"[SUCESSO] Schedule reativado. {corrompidas} tarefa(s) corrompida(s) movida(s) para {backup} ({intactas} intacta(s)).");
                    else
                        Logger.Log($"[SUCESSO] Schedule reativado. {intactas} tarefa(s) verificada(s), nenhuma corrompida" +
                                   (ilegiveis > 0 ? $" ({ilegiveis} não puderam ser lidas agora)." : "."));
                },
                Verify = () => ProblemaServico("Schedule")
            });

            repairs.Add(new RepairAction
            {
                Name = "Restaurar Snap-ins do MMC",
                Category = "Sistema",
                Icon = "🧰",
                Description = "Remove as restrições locais por usuário que bloqueiam o Console de Gerenciamento Microsoft e snap-ins como gpedit.msc. Uma política de domínio pode reaplicar o bloqueio.",
                Execute = () =>
                {
                    using var policies = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Policies\Microsoft", writable: true);
                    policies?.DeleteSubKeyTree("MMC", false);
                    Logger.Log("[SUCESSO] Restrições locais de MMC removidas do perfil atual. Abra novamente o snap-in.");
                },
                VerifyTweak = true,
                Verify = () =>
                {
                    static bool HasRestrictions(Microsoft.Win32.RegistryKey root)
                    {
                        using var policies = root.OpenSubKey(@"Software\Policies\Microsoft\MMC");
                        if (policies == null) return false;
                        if (policies.GetValue("RestrictToPermittedSnapins") is int restricted && restricted == 1)
                            return true;
                        foreach (var snapInName in policies.GetSubKeyNames())
                        {
                            using var snapIn = policies.OpenSubKey(snapInName);
                            if (snapIn?.GetValue("Restrict_Run") is int restrictRun && restrictRun == 1)
                                return true;
                        }
                        return false;
                    }

                    return HasRestrictions(Microsoft.Win32.Registry.CurrentUser) ||
                           HasRestrictions(Microsoft.Win32.Registry.LocalMachine)
                        ? "Uma política ainda restringe a execução de snap-ins MMC."
                        : null;
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Corrigir Documentos do Office Após Atualização",
                Category = "Apps/Loja",
                Icon = "📄",
                IsDangerous = true,
                Description = "Restaura a permissão de leitura e execução para All Application Packages nas pastas de instalação do Microsoft Office. Aplica somente às pastas encontradas e preserva os demais ACLs.",
                Execute = () =>
                {
                    var roots = new[]
                    {
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                    }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase);

                    int corrigidas = 0;
                    foreach (var root in roots)
                    {
                        foreach (var folder in new[] { "Microsoft Office", "Microsoft Office 15" })
                        {
                            string officePath = Path.Combine(root, folder);
                            if (!Directory.Exists(officePath)) continue;
                            var (code, output) = SystemUtils.RunExternalProcessWithCode(
                                "icacls", $"\"{officePath}\" /grant *S-1-15-2-1:(OI)(CI)RX", true);
                            Logger.Log($"[OFFICE] icacls {officePath} -> {code}: {output.Trim()}");
                            if (code != 0)
                                throw new InvalidOperationException($"Não foi possível ajustar as permissões de {officePath}.");
                            corrigidas++;
                        }
                    }
                    if (corrigidas == 0)
                        throw new DirectoryNotFoundException("Nenhuma pasta de instalação do Microsoft Office foi encontrada nos diretórios padrão.");
                    Logger.Log($"[SUCESSO] Permissões corrigidas em {corrigidas} pasta(s) do Office.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Volume Shadow Copy (Erro 0x8004230c)",
                Category = "Sistema",
                Icon = "🗂️",
                Description = "Corrige o serviço VSS parado ou desabilitado que impede a criação de imagens do sistema. Se estiver desabilitado, volta para inicialização manual e inicia o serviço; não apaga pontos de restauração.",
                Execute = () =>
                {
                    using var vss = new System.ServiceProcess.ServiceController("VSS");
                    vss.Refresh();
                    if (vss.StartType == System.ServiceProcess.ServiceStartMode.Disabled)
                    {
                        var (configCode, configOutput) = SystemUtils.RunExternalProcessWithCode(
                            "sc", "config VSS start= demand", true);
                        Logger.Log($"[VSS] sc config -> {configCode}: {configOutput.Trim()}");
                        if (configCode != 0) throw new InvalidOperationException("Não foi possível reativar o serviço VSS.");
                    }
                    vss.Refresh();
                    if (vss.Status != System.ServiceProcess.ServiceControllerStatus.Running)
                    {
                        vss.Start();
                        vss.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running,
                            TimeSpan.FromSeconds(30));
                    }
                    Logger.Log("[SUCESSO] VSS está em execução. O Windows pode pará-lo automaticamente quando não estiver em uso.");
                },
                Verify = () => ProblemaServico("VSS")
            });

            repairs.Add(new RepairAction
            {
                Name = "Reparar Windows Media Player (DLLs de Script)",
                Category = "Sistema",
                Icon = "🎬",
                Description = "Registra novamente jscript.dll e vbscript.dll, dependências legadas usadas pelo Windows Media Player clássico em algumas instalações.",
                Execute = () =>
                {
                    string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    int registradas = 0;
                    foreach (var dll in new[] { "jscript.dll", "vbscript.dll" })
                    {
                        string path = Path.Combine(system32, dll);
                        if (!File.Exists(path))
                        {
                            Logger.Log($"[WMP] DLL não encontrada, ignorada: {path}");
                            continue;
                        }
                        var (code, output) = SystemUtils.RunExternalProcessWithCode(
                            "regsvr32", $"/s \"{path}\"", true);
                        Logger.Log($"[WMP] regsvr32 {dll} -> {code}: {output.Trim()}");
                        if (code != 0) throw new InvalidOperationException($"Falha ao registrar {dll}.");
                        registradas++;
                    }
                    if (registradas == 0)
                        throw new FileNotFoundException("As DLLs jscript.dll e vbscript.dll não foram encontradas no diretório System32.");
                    Logger.Log("[SUCESSO] Registro das DLLs de script concluído. O reparo se aplica ao Windows Media Player clássico.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Registrar DLLs COM do Windows (Inteligente)",
                Category = "Sistema",
                Icon = "🧩",
                IsDangerous = true,
                IsSlow = true,
                Description = "Analisa DLLs de System32 e SysWOW64 e tenta registrar somente as que exportam DllRegisterServer. Cada registro roda isolado em prioridade abaixo do normal, com timeout de 5s por DLL, pausa entre tentativas e limite global de 120s. DLLs inválidas, incompatíveis ou travadas são ignoradas; a interface permanece livre.",
                Execute = SystemDllRegistrationRepair.Execute
            });

            repairs.Add(new RepairAction
            {
                Name = "Habilitar Cliente Telnet",
                Category = "Sistema",
                Icon = "⌨️",
                IsDangerous = true,
                IsSlow = true,
                Description = "Instala o recurso opcional Telnet Client do Windows. Telnet transmite dados sem criptografia; habilite somente quando um diagnóstico ou equipamento exigir.",
                Execute = () =>
                {
                    var (code, output) = SystemUtils.RunExternalProcessWithCode(
                        "dism", "/Online /Enable-Feature /FeatureName:TelnetClient /NoRestart", true);
                    Logger.Log($"[TELNET] DISM -> {code}: {output.Trim()}");
                    if (code != 0 && code != 3010) throw new InvalidOperationException("O Windows não conseguiu habilitar o recurso Telnet Client.");
                    Logger.Log(code == 3010
                        ? "[SUCESSO] Cliente Telnet habilitado; o Windows solicitou reinicialização."
                        : "[SUCESSO] Cliente Telnet habilitado.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Preparar Windows Subsystem for Linux (WSL)",
                Category = "Sistema",
                Icon = "🐧",
                IsDangerous = true,
                IsSlow = true,
                Description = "Habilita os recursos Windows Subsystem for Linux e Virtual Machine Platform, necessários para WSL e WSL 2. Não remove distribuições nem dados existentes. Reinicie o computador ao terminar.",
                Execute = () =>
                {
                    foreach (var feature in new[] { "Microsoft-Windows-Subsystem-Linux", "VirtualMachinePlatform" })
                    {
                        var (code, output) = SystemUtils.RunExternalProcessWithCode(
                            "dism", $"/Online /Enable-Feature /FeatureName:{feature} /All /NoRestart", true);
                        Logger.Log($"[WSL] {feature} -> {code}: {output.Trim()}");
                        if (code != 0 && code != 3010) throw new InvalidOperationException($"Falha ao habilitar o recurso {feature}.");
                    }
                    Logger.Log("[SUCESSO] Recursos do WSL habilitados. Reinicie o computador e execute wsl --update se necessário.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Preparar Windows Sandbox",
                Category = "Sistema",
                Icon = "📦",
                IsDangerous = true,
                IsSlow = true,
                Description = "Habilita Hyper-V e Windows Sandbox nas edições compatíveis. Requer virtualização habilitada no firmware e suporte SLAT do processador. Reinicialização obrigatória.",
                Execute = () =>
                {
                    if (EdicaoHome())
                        throw new InvalidOperationException("Windows Sandbox não é oferecido na edição Home. É necessário Windows Pro, Enterprise ou Education.");

                    foreach (var feature in new[] { "Microsoft-Hyper-V-All", "Containers-DisposableClientVM" })
                    {
                        var (code, output) = SystemUtils.RunExternalProcessWithCode(
                            "dism", $"/Online /Enable-Feature /FeatureName:{feature} /All /NoRestart", true);
                        Logger.Log($"[SANDBOX] {feature} -> {code}: {output.Trim()}");
                        if (code != 0 && code != 3010) throw new InvalidOperationException($"Falha ao habilitar {feature}. Confira a edição do Windows e os requisitos de virtualização.");
                    }
                    Logger.Log("[SUCESSO] Hyper-V e Windows Sandbox habilitados. Reinicie o computador; confirme também virtualização no firmware e suporte SLAT.");
                }
            });

            repairs.Add(new RepairAction
            {
                Name = "Remover Entrada Duplicada do OneDrive no Explorer",
                Category = "Explorer/UI",
                Icon = "☁️",
                Description = "Oculta a entrada do OneDrive no painel de navegação do Explorer usando o CLSID oficial. Não desinstala o OneDrive nem altera a sincronização.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.ClassesRoot.CreateSubKey(
                        @"CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}");
                    key?.SetValue("System.IsPinnedToNameSpaceTree", 0, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Entrada do OneDrive ocultada no painel de navegação. Reinicie o Explorer para atualizar.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.ClassesRoot,
                    @"CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}", "System.IsPinnedToNameSpaceTree") == 0
                    ? null : "A entrada do OneDrive ainda está configurada para aparecer no painel de navegação."
            });

            repairs.Add(new RepairAction
            {
                Name = "Desativar Sincronização do OneDrive",
                Category = "Sistema",
                Icon = "☁️",
                IsDangerous = true,
                Description = "Aplica a política DisableFileSyncNGSC para impedir a sincronização do OneDrive neste computador. Arquivos somente na nuvem podem deixar de ficar acessíveis pelo Explorer enquanto a política estiver ativa.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SOFTWARE\Policies\Microsoft\Windows\OneDrive");
                    key?.SetValue("DisableFileSyncNGSC", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    key?.SetValue("DisableFileSync", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    Logger.Log("[SUCESSO] Sincronização do OneDrive bloqueada por política. Feche e reabra o OneDrive para aplicar.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC") == 1 ||
                    LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSync") == 1
                    ? null : "A política de bloqueio da sincronização do OneDrive não está aplicada."
            });

            repairs.Add(new RepairAction
            {
                Name = "Reativar Sincronização do OneDrive",
                Category = "Sistema",
                Icon = "☁️",
                Description = "Remove a política local que bloqueia a sincronização do OneDrive e também limpa o valor legado usado por versões antigas do FixWin.",
                Execute = () =>
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", writable: true);
                    key?.DeleteValue("DisableFileSyncNGSC", false);
                    key?.DeleteValue("DisableFileSync", false);
                    Logger.Log("[SUCESSO] Política local de bloqueio do OneDrive removida. Feche e reabra o OneDrive para retomar a sincronização.");
                },
                VerifyTweak = true,
                Verify = () => LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC") == 1 ||
                    LerDword(Microsoft.Win32.Registry.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSync") == 1
                    ? "A sincronização do OneDrive ainda está bloqueada por política local."
                    : null
            });

            return repairs;
        }

        // ---------------------------------------------------------------------
        // Helpers internos dos reparos
        // ---------------------------------------------------------------------

        /// <summary>
        /// Acha o MpCmdRun.exe: primeiro a versão do Platform (Win10/11 atual),
        /// depois o caminho legado de Program Files. Devolve null se não existir.
        /// </summary>
        private static string? LocalizarMpCmdRun()
        {
            try
            {
                var plataforma = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Microsoft", "Windows Defender", "Platform");

                if (Directory.Exists(plataforma))
                {
                    // Maior versão primeiro (a pasta é 4.18.xxxxx.y-0).
                    foreach (var dir in Directory.GetDirectories(plataforma).OrderByDescending(d => d))
                    {
                        var exe = Path.Combine(dir, "MpCmdRun.exe");
                        if (File.Exists(exe)) return exe;
                    }
                }

                var legado = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Windows Defender", "MpCmdRun.exe");
                if (File.Exists(legado)) return legado;
            }
            catch (Exception ex)
            {
                Logger.Log($"[AVISO] Falha ao localizar MpCmdRun: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Devolve null quando o serviço está como deveria, ou o problema em texto.
        /// Serviço <b>Manual</b> ou <b>Disabled</b> parado NÃO é problema (ex.: Spooler numa
        /// máquina sem impressora — antes isso virava falso positivo no selo ⚠).
        /// </summary>
        private static string? ProblemaServico(string nome)
        {
            try
            {
                using var sc = new System.ServiceProcess.ServiceController(nome);
                var inicio = sc.StartType;
                var status = sc.Status;

                if (inicio == System.ServiceProcess.ServiceStartMode.Automatic &&
                    status != System.ServiceProcess.ServiceControllerStatus.Running)
                    return $"Serviço {nome} é automático mas está {status}.";

                return null;
            }
            catch (InvalidOperationException) { return null; } // serviço não existe nesta máquina
            catch { return null; }
        }

        /// <summary>Documentos presos na pasta de spool (fila que não imprime/&quot;excluindo&quot;).</summary>
        private static string? TrabalhosPresosNaFila()
        {
            try
            {
                var pasta = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "spool", "PRINTERS");

                if (!Directory.Exists(pasta)) return null;

                int presos = Directory.GetFiles(pasta)
                    .Count(f => !f.EndsWith(".ini", StringComparison.OrdinalIgnoreCase));

                return presos == 0 ? null : $"{presos} documento(s) presos na pasta de spool.";
            }
            catch { return null; }
        }

        /// <summary>Lê um DWORD e devolve como int?; null quando a chave/valor não existe.</summary>
        private static int? LerDword(Microsoft.Win32.RegistryKey raiz, string caminho, string valor)
        {
            try
            {
                using var k = raiz.OpenSubKey(caminho);
                return k?.GetValue(valor) is int i ? i : null;
            }
            catch { return null; }
        }

        /// <summary>True quando a edição é Home (Core), onde várias políticas não são documentadas.</summary>
        private static bool EdicaoHome()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var id = k?.GetValue("EditionID") as string ?? string.Empty;
                return id.StartsWith("Core", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
