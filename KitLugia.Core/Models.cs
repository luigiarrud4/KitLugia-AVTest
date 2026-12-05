using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.Versioning;

namespace KitLugia.Core
{
    // --- ENUMS ---
    public enum TweakType { Registry, Service, Mouse, Bcd, PageFile, GpuInterruptPriority }
    public enum TweakStatus
    {
        OK,

        /// <summary>Vulnerável: o valor está no estado perigoso.</summary>
        MODIFIED,

        ERROR,

        /// <summary>Não foi possível verificar (valor/chave inacessível).</summary>
        NOT_FOUND,

        /// <summary>
        /// Correção APLICADA mas que só entra em vigor depois de reiniciar.
        /// Não é verde nem vermelho: a proteção pode ou não estar valendo agora,
        /// e afirmar qualquer um dos dois seria mentir. Fora do score até o
        /// próximo boot decidir.
        /// </summary>
        PENDING
    }
    public enum StartupStatus { Disabled, Enabled, Elevated, TurboBoot, TurboBootNormal }
    public enum ActionType { BuiltIn, GenericCommand, Script }
    public enum ServiceSafetyLevel { Safe, Caution, Dangerous, Unknown }

    // --- REPAIR ACTION ---
    public class RepairAction
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Category { get; set; } = "Geral";
        public string Icon { get; set; } = "";
        public Action? Execute { get; set; }
        public bool IsDangerous { get; set; } = false;
        public bool IsSelected { get; set; } = false;
        public bool IsSlow { get; set; } = false;

        /// <summary>
        /// Checagem opcional do estado do sistema. Devolve <c>null</c> quando está tudo certo,
        /// ou uma frase curta dizendo o que ainda está errado. Não altera nada: é só leitura.
        /// Quem consome: o botão "Verificar" e o selo de estado no cartão da Central de Reparos.
        /// </summary>
        public Func<string?>? Verify { get; set; }

        /// <summary>
        /// True quando <see cref="Verify"/> só descreve se um tweak está aplicado (ex.: segundos no
        /// relógio, GodMode). Nesse caso "não aplicado" NÃO é defeito do sistema — a UI mostra
        /// um selo neutro em vez do alerta ⚠.
        /// </summary>
        public bool VerifyTweak { get; set; }
    }

    // --- STARTUP APP ---
    public class StartupAppDetails
    {
        public string Name { get; set; }
        public string FullCommand { get; set; }
        public string Location { get; set; }
        public StartupStatus Status { get; set; }
        /// <summary>Preserva o nível de execução da tarefa mesmo quando ela está desabilitada.</summary>
        public bool RunsElevated { get; set; }

        /// <summary>Identidade exata da origem no Registro; preenchida para entradas de inicialização do Registro.</summary>
        public string? StartupRegistryHive { get; set; }
        public string? StartupRegistryPath { get; set; }
        public string? StartupRegistryValueName { get; set; }
        public RegistryValueKind? StartupRegistryValueKind { get; set; }

        /// <summary>Caminho completo da tarefa (ex.: \\Vendor\\Task), pois nomes podem se repetir em pastas diferentes.</summary>
        public string? StartupTaskPath { get; set; }

        /// <summary>Explica o que o item é / de onde vem (ex.: "Monitor de impressão nativo do Windows").
        /// Vazia para itens comuns — só os especiais (IFEO/LSA/PrintMon/UWP) a preenchem.</summary>
        public string Description { get; set; } = "";

        /// <summary>Tooltip da coluna Nome: nome + descrição quando existe.</summary>
        public string DisplayToolTip => string.IsNullOrWhiteSpace(Description) ? Name : $"{Name}\n\n{Description}";

        /// <summary>
        /// Fabricante/empresa do executável (FileVersionInfo.CompanyName, com FileDescription como
        /// reserva). Preenchido por StartupManager.EnrichMetadata na varredura completa; vazio quando
        /// o binário não existe mais no disco ou não tem metadados.
        /// </summary>
        public string Publisher { get; set; } = "";

        /// <summary>
        /// Caminho absoluto do executável RESOLVIDO: variáveis de ambiente expandidas, argumentos
        /// cortados no .exe e busca no PATH quando o comando é só um nome ("notepad.exe").
        /// Preenchido por StartupManager.EnrichMetadata. Vazio se não foi possível resolver.
        /// </summary>
        public string FilePath { get; set; } = "";

        /// <summary>
        /// Arquivo de onde tirar o ícone quando o binário do item não serve: procura na MESMA pasta
        /// um .ico, o .exe com o nome do app, o .exe com o nome da pasta, etc.
        /// Preenchido por StartupManager.EnrichMetadata (em background) para a tela nunca cair no
        /// ícone genérico do Windows à toa.
        /// </summary>
        public string IconFilePath { get; set; } = "";

        /// <summary>
        /// FILETIME gravado pelo Windows em StartupApproved: é a data da última alteração de estado
        /// que o Gerenciador de Tarefas mostra ao lado do item. Null quando o item nunca foi
        /// ligado/desligado (ou quando o local não guarda esse carimbo).
        /// </summary>
        public DateTime? StateChangeDate { get; set; }

        /// <summary>Tooltip do status: data da última alteração, quando conhecida.</summary>
        public string StatusToolTip => StateChangeDate.HasValue
            ? $"Última alteração de estado: {StateChangeDate.Value:dd/MM/yyyy HH:mm}"
            : "";

        /// <summary>
        /// Rótulo CURTO da origem ("HKCU Run", "HKLM Run (x86)", "Pasta do usuário", ...).
        /// A coluna Local mostra o caminho completo da chave; este rótulo serve de pill/tooltip e
        /// evita que o texto da coluna Fabricante fique vazio em itens sem metadados.
        /// É derivado de <see cref="Location"/>, sem nenhum IO.
        /// </summary>
        public string LocationShort
        {
            get
            {
                string loc = Location ?? "";
                if (loc.Length == 0) return "";

                if (loc.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase)) return "KitLugia Boot Tray";
                if (loc.Contains("Agendador de Tarefas (KitLugia)", StringComparison.OrdinalIgnoreCase)) return "Agendador (KitLugia)";
                if (loc.StartsWith("Agendador de Tarefas", StringComparison.OrdinalIgnoreCase)) return "Agendador (externo)";
                if (loc.Contains("AutorunsDisabled", StringComparison.OrdinalIgnoreCase)) return "Pasta (desabilitado)";
                if (loc.StartsWith("UWP", StringComparison.OrdinalIgnoreCase)) return loc;
                if (loc.Contains("Winlogon", StringComparison.OrdinalIgnoreCase)) return "Winlogon";
                if (loc.StartsWith("Startup: ", StringComparison.OrdinalIgnoreCase)) return "WMI";
                if (loc.StartsWith("HKCU\\Windows\\", StringComparison.OrdinalIgnoreCase)) return loc;

                bool is32 = loc.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
                bool isMachine = loc.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase);
                string hive = isMachine ? "HKLM" : "HKCU";
                string arch = is32 ? " (x86)" : "";

                if (loc.Contains("RunServicesOnce", StringComparison.OrdinalIgnoreCase)) return $"{hive} RunServicesOnce{arch}";
                if (loc.Contains("RunServices", StringComparison.OrdinalIgnoreCase)) return $"{hive} RunServices{arch}";
                if (loc.Contains("\\RunOnce", StringComparison.OrdinalIgnoreCase)) return $"{hive} RunOnce{arch}";
                if (loc.Contains("Policies\\Explorer\\Run", StringComparison.OrdinalIgnoreCase)) return $"{hive} Política{arch}";
                if (loc.Contains("\\Run", StringComparison.OrdinalIgnoreCase)) return $"{hive} Run{arch}";

                // Pastas de inicialização: compara com as duas pastas reais do sistema
                try
                {
                    if (string.Equals(loc.TrimEnd('\\'), Environment.GetFolderPath(Environment.SpecialFolder.Startup).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        return "Pasta do usuário";
                    if (string.Equals(loc.TrimEnd('\\'), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        return "Pasta (todos os usuários)";
                }
                catch { }

                return loc;
            }
        }

        /// <summary>
        /// Caminho mostrado na lista: o executável RESOLVIDO quando existe (sem aspas, sem
        /// argumentos); quando não dá para resolver (rundll32, token StartupTask:, arquivo
        /// apagado), cai no comando original — a célula nunca fica em branco.
        /// </summary>
        public string PathDisplay => !string.IsNullOrWhiteSpace(FilePath) ? FilePath : FullCommand;

        /// <summary>
        /// Tooltip da coluna Caminho: caminho + comando bruto quando forem diferentes (argumentos
        /// e aspas preservados), já que a célula mostra a versão limpa.
        /// </summary>
        public string PathToolTip =>
            string.IsNullOrWhiteSpace(FilePath) || FilePath.Equals(FullCommand, StringComparison.OrdinalIgnoreCase)
                ? FullCommand
                : $"{FilePath}\n\nComando: {FullCommand}";

        /// <summary>
        /// Argumentos de linha de comando mostrados como pill própria (ex.: "--tray", "--silent").
        /// O KitLugia cria entradas assim (Boot Tray/Admin) e sem isso dois itens do MESMO exe com
        /// argumentos diferentes pareciam duplicados. Vazio quando o caminho não foi resolvido —
        /// nesse caso <see cref="PathDisplay"/> já mostra o comando completo com os argumentos.
        /// </summary>
        public string ArgsPill => string.IsNullOrWhiteSpace(FilePath) ? "" : Arguments;

        /// <summary>Tooltip da pill de argumentos (texto completo, sem truncamento na célula).</summary>
        public string ArgsToolTip => $"Argumentos: {Arguments}";

        /// <summary>Hex color for status pill (green for enabled, red for disabled)</summary>
        public string StatusColor => Status switch
        {
            StartupStatus.Enabled => "#4CAF50",
            StartupStatus.Elevated => "#FF9800",
            StartupStatus.TurboBoot => "#E91E63",
            StartupStatus.TurboBootNormal => "#9C27B0",
            _ => "#555555",
        };

        public StartupAppDetails(string name, string fullCommand, string location, StartupStatus status)
        {
            Name = name;
            FullCommand = fullCommand;
            Location = location;
            Status = status;
        }

        public string ExePath
        {
            get
            {
                StartupManager.ExtractCommandParts(FullCommand, out string? path, out _);
                return path ?? "";
            }
        }

        public string Arguments
        {
            get
            {
                StartupManager.ExtractCommandParts(FullCommand, out _, out string? args);
                return args ?? "";
            }
        }

        public bool IsInBootTray =>
            Location.Contains("Turbo Boot");

        public bool BootTrayRunAsAdmin { get; set; } = true;
    }

    public record ServiceInfo(string Name, string DisplayName, string Description, string Status, string StartMode, ServiceSafetyLevel Safety)
    {
        public string Manufacturer { get; init; } = "Desconhecido";

        /// <summary>Hex color for status pill (green=running, gray=stopped, orange=other)</summary>
        public string StatusColor => Status?.ToLowerInvariant() switch
        {
            "executando" or "running" => "#4CAF50",
            "parado" or "stopped" => "#555555",
            "pausado" or "paused" => "#FF9800",
            _ => "#607D8B",
        };
    }

    // --- DRIVER ITEM ---
    [SupportedOSPlatform("windows")]
    public class DriverItem : INotifyPropertyChanged
    {
        public string DeviceName { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Version { get; set; } = "";
        public string Date { get; set; } = "";
        public string InfName { get; set; } = "";
        public string HardwareId { get; set; } = "";
        public object? WindowsUpdateObj { get; set; }

        // Propriedade auxiliar para ordenação correta da data
        public DateTime DateAsDateTime
        {
            get
            {
                if (DateTime.TryParse(Date, out DateTime result))
                    return result;
                return DateTime.MinValue;
            }
        }

        // Campos de automação
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(nameof(IsSelected)); }
        }

        private string _updateStatus = "Verificado";
        public string UpdateStatus
        {
            get => _updateStatus;
            set { _updateStatus = value; OnPropertyChanged(nameof(UpdateStatus)); }
        }

        public string Icon
        {
            get
            {
                if (string.IsNullOrEmpty(Provider)) return "🔌";
                if (Provider.Contains("NVIDIA") || Provider.Contains("AMD") || Provider.Contains("Intel")) return "📺";
                if (Provider.Contains("Realtek") || Provider.Contains("Audio") || Provider.Contains("Sound")) return "🔊";
                if (Provider.Contains("Ethernet") || Provider.Contains("Wireless") || Provider.Contains("Network")) return "🌐";
                if (Provider.Contains("Bluetooth")) return "🦷";
                if (Provider.Contains("USB")) return "🔌";
                return "⚙️";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    // --- OUTROS RECORDS ---
    public record PowerPlanInfo(string Guid, string Name, bool IsActive);

    // --- BLOATWARE APP (modificado para suportar ícones e mais informações) ---
    public class BloatwareApp
    {
        public string DisplayName { get; set; } = "";
        public string PackageName { get; set; } = "";
        // AUMID (App User Model ID) p/ ícone real via shell:AppsFolder (ex.: FamilyName!AppId)
        public string Aumid { get; set; } = "";
        public bool IsInstalled { get; set; }
        public string StoreId { get; set; } = "";
        public object? Icon { get; set; } // BitmapSource ou ImageSource
        public string Publisher { get; set; } = "";
        public string Size { get; set; } = "";
        public string InstallDate { get; set; } = "";
        public bool IsSelected { get; set; } = false; // Para seleção múltipla
        public bool IsFolder { get; set; } = false;

        // Propriedade computada para compatibilidade com XAML DataTrigger
        public bool CanReinstall => !IsInstalled && !string.IsNullOrEmpty(StoreId);
    }

    public record PerformanceEvent(int EventId, string ItemName, long TimeTaken, string EventType, DateTime? TimeOfEvent, string SubType = "");
    public record InstalledProgram(string Name, string Publisher, string Version);
    public record DriverInfo(string DeviceName, string Provider, string Version, DateTime DriverDate);
    public record ScheduledTaskInfo(string Path, string Name, string Description, bool IsEnabled, string Category = "Microsoft");
    public record SystemStats(string CpuName, float CpuLoad, float CpuTemp, string GpuName, float GpuTemp, double GpuVramUsed, double RamUsed, double RamTotal, string OsName, TimeSpan Uptime, List<StorageInfo> StorageDevices);
    public record StorageInfo(string Name, string HealthStatus, float Temp, string DriveLetter);

    public record BootAnalysisResult
    {
        public string ServiceStatusMessage { get; set; } = string.Empty;
        public bool HasWarning { get; set; }
        public PerformanceEvent? TotalTimeEvent { get; set; }
        public List<PerformanceEvent> SlowStartupItems { get; set; } = new();
        public List<PerformanceEvent> HighImpactApps { get; set; } = new();
    }

    // --- CLASSE TWEAK (ATUALIZADA COM DESCRIÇÃO) ---
    [SupportedOSPlatform("windows")]
    public class ScannableTweak
    {
        public string Name { get; set; } = string.Empty;

        // CAMPO NOVO QUE FALTAVA:
        public string Description { get; set; } = "Sem descrição disponível.";


        public bool IsOptional { get; set; } = false;

        public TweakType Type { get; set; } = TweakType.Registry;
        public string Category { get; set; } = string.Empty;
        public TweakStatus Status { get; set; }
        public string? KeyPath { get; set; }
        public string? ValueName { get; set; }

        /// <summary>
        /// true quando a AUSENCIA do valor deve ser tratada como falha de protecao.
        /// Default false = o comportamento antigo (ausente => OK).
        ///
        /// POR QUE EXISTE: o Windows nem sempre cria o valor de um hardening, e
        /// "valor ausente" era lido como "protegido". Foi assim que Secure Boot
        /// DESLIGADO e HVCI DESATIVADO apareciam como PROTEGIDO: o Guardian lia
        /// chaves que nunca existiram, caia no default e ficava verde sem nunca ter
        /// verificado nada. Só usar nos checks em que ausencia = desprotegido de fato.
        /// </summary>
        public bool MissingIsHarmful { get; set; } = false;

        /// <summary>
        /// Identidade ESTÁVEL do check, independente do texto exibido.
        ///
        /// POR QUE EXISTE: o estado de "aguardando reinício" é
        /// gravado em disco e precisa casar com o mesmo check no próximo boot.
        /// Casar pelo Name (que é português e pode ser reescrito a qualquer
        /// momento) fazia a pendência virar órfã silenciosamente. O Id é
        /// derivado do que realmente identifica o check: tipo + chave + valor
        /// (ou serviço).
        ///
        /// PREENCHIDO pelo Guardian (EnsureIds) - não é para setar à mão.
        ///
        /// O Id NÃO é único por design: identifica o ALVO (chave + valor), e
        /// checks diferentes podem mirar o mesmo alvo com finalidades
        /// diferentes. Medido nos 465 checks reais: 18 grupos compartilham Id —
        /// o caso extremo é o PATH, com 6 checks (INCOMPLETE, DUPLICATE,
        /// MISSING, DEV_JUNK, VULNERABLE, CORRUPTED) lendo Environment\Path e
        /// usando HarmfulValue como sentinela para decidir o que acusar.
        /// Auditei os 18 grupos: nenhum tem dois checks não-opcionais com
        /// HarmfulValue oposto (esse seria o caso grave — um ficaria MODIFIED
        /// para sempre e o score nunca chegaria a 100%).
        /// </summary>
        public string Id { get; set; } = "";

        /// <summary>Chave usada em disco; cai no Name se o Id ainda não foi preenchido.</summary>
        public string StoreKey => string.IsNullOrEmpty(Id) ? Name : Id;
        public object? HarmfulValue { get; set; }
        public object? DefaultValue { get; set; }
        public RegistryValueKind ValueKind { get; set; } = RegistryValueKind.DWord;
        public string? ServiceName { get; set; }
        public string? HarmfulStartMode { get; set; }
        public string? DefaultStartMode { get; set; }

/// <summary>
        /// true para os itens que manipulam a variável PATH (System/User).
        /// Habilita o botão "+" (Explorador de PATH) na UI.
        /// </summary>
        public bool IsPathItem => Name.Contains("PATH", StringComparison.OrdinalIgnoreCase) && ValueName == "Path";

        /// <summary>
        /// true quando a correção só vale depois de reiniciar (HVCI, VBS, pagefile...).
        /// Aí o check entra em PENDING (amarelo) em vez de fingir que já está
        /// protegido. Preenchido pelo Guardian automaticamente; dá para forçar
        /// por item quando um novo caso aparecer.
        /// </summary>
        public bool RequiresReboot { get; set; } = false;

        /// <summary>Preenchido quando o status é PENDING: por que está aguardando reinício.</summary>
        public string? PendingReason { get; set; }

        
        /// <summary>
        /// Preenchido quando o check não pôde ser lido para confirmar o efeito da
        /// correção após o reinício (ex.: HVCI numa máquina sem HVCI).
        /// Não é falha nem proteção: é "não deu para saber". Fica
        /// registrado para o usuário ter o rastro em vez de o evento sumir.
        /// </summary>
        public string? UnconfirmedReason { get; set; }

        /// <summary>
        /// Texto de exibição do status, considerando que itens opcionais (IsOptional=true)
        /// NUNCA devem aparecer como "PROTEGIDO" nem "MODIFICADO": são opcionais,
        /// o usuário escolhe se quer manter ou não, então sempre mostram "OPCIONAL"
        /// independente do estado real (ligado ou desligado).
        /// O botão de ação continua visível para permitir correção manual se desejar.
        /// </summary>
        public string StatusDisplayText => IsOptional ? "◇ OPCIONAL" : Status switch
        {
            TweakStatus.OK => "✅ PROTEGIDO",
            TweakStatus.MODIFIED => "⚠️ MODIFICADO",
            TweakStatus.PENDING => "⏳ AGUARDANDO REINÍCIO",
            TweakStatus.ERROR => "❌ ERRO DE LEITURA",
            TweakStatus.NOT_FOUND => "N/A",
            _ => Status.ToString()
        };

        /// <summary>
        /// Cor do texto do status em hex (#RRGGBB), considerando itens opcionais.
        /// Itens opcionais sempre usam laranja, independente do estado real.
        /// </summary>
        public string StatusTextColor => IsOptional ? "#FFA500" : Status switch
        {
            TweakStatus.OK => "#4CAF50",
            TweakStatus.MODIFIED => "#FF6F61",
            TweakStatus.PENDING => "#FFD700",
            TweakStatus.ERROR => "#FF6F61",
            TweakStatus.NOT_FOUND => "#555555",
            _ => "#AAAAAA"
        };

        /// <summary>
        /// Cor de fundo do badge de status em hex (#RRGGBB com alfa embutido na UI),
        /// considerando itens opcionais.
        /// Itens opcionais sempre usam verde escuro, independente do estado real.
        /// </summary>
        public string StatusBadgeBackground => IsOptional ? "#1A5533" : Status switch
        {
            TweakStatus.OK => "#154CAF50",
            TweakStatus.MODIFIED => "#25C42B1C",
            TweakStatus.PENDING => "#33FFB900",
            TweakStatus.ERROR => "#33C42B1C",
            TweakStatus.NOT_FOUND => "#111111",
            _ => "#333333"
        };
    }
    // --- WINBOOT MODELS ---
    public class DiskInfo
    {
        public uint Index { get; set; }
        public string Model { get; set; } = string.Empty;
        public string Interface { get; set; } = string.Empty;
        public ulong Size { get; set; }
        public string SizeString => $"{(Size / (1024.0 * 1024 * 1024)):F2} GB";
        public List<PartitionInfo> Partitions { get; set; } = new List<PartitionInfo>();
        public string DisplayName => $"Disco {Index}: {Model} ({Interface}) - {SizeString}";
    }

    public class PartitionInfo
    {
        public uint Index { get; set; }
        public uint DiskIndex { get; set; }
        public string Name { get; set; } = string.Empty;
        public string DriveLetter { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string FileSystem { get; set; } = string.Empty;
        public ulong Size { get; set; }
        public ulong FreeSpace { get; set; }
        public string SizeString => $"{(Size / (1024.0 * 1024 * 1024)):F2} GB";
        public string FreeSpaceString => $"{(FreeSpace / (1024.0 * 1024 * 1024)):F2} GB";
        
        // Propriedade de segurança para o usuário
        public bool IsSafeToUse => Size >= (8L * 1024 * 1024 * 1024) && 
                                  !Label.Contains("Sistema", StringComparison.OrdinalIgnoreCase) && 
                                  !Label.Contains("EFI", StringComparison.OrdinalIgnoreCase) && 
                                  !Label.Contains("Reservado", StringComparison.OrdinalIgnoreCase);

        public string DisplayName => string.IsNullOrEmpty(DriveLetter) 
            ? $"Partição {Name} ({FileSystem}) - {SizeString}"
            : $"{DriveLetter} ({Label}) [{FileSystem}] - {FreeSpaceString} livres de {SizeString}";
    }

    public record SystemSpecsCache
    {
        public string PcName { get; init; } = "";
        public double RamGB { get; init; }
        public string OsName { get; init; } = "";
        public string CpuName { get; init; } = "";
        public string GpuName { get; init; } = "";
        public DateTime ScanDate { get; init; }
    }

    /// <summary>
    /// Opções para o Fresh Install com preservação de dados via WinPE.
    /// </summary>
    public class PreservationOptions
    {
        public string TargetDrive { get; set; } = "C";
        public string IsoPath { get; set; } = "";
        public string EditionIndex { get; set; } = "1";
        public bool PreserveUsers { get; set; } = true;
        public bool PreserveProgramFiles { get; set; }
        public bool PreserveRegistry { get; set; }
        public bool PreservePersonalization { get; set; } = true;
        public bool PreserveDrivers { get; set; } = true;
    }
}
