using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ookii.AnswerFile;

namespace KitLugia.Core
{
    public static class WinbootManager
    {
        public const string WINBOOT_LABEL = "KITLUGIA";
        
        // Caminho de instalação dinâmico - usa Program Files em vez de C:\KitLugia
        public static string KitLugiaInstallPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "KitLugia"
        );

        static WinbootManager()
        {
            // Registrar provedor de encoding para suportar OEM 850 (WinPE)
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        public static bool IsEfiMode()
        {
            try
            {
                // A presença de winload.efi no disco não prova que a sessão atual iniciou em UEFI.
                return HopFirmware.IsUefi();
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        // Cache para evitar montar a mesma ISO duas vezes (BtnBrowseIso + BtnCreate = 2 mounts de 2.5s cada)
        private static readonly Dictionary<string, string> _isoLangCache = new();
        private static readonly object _isoLangLock = new();
        private static List<DiskInfo>? _diskCache;
        private static DateTime _diskCacheTime;
        private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Detecta o idioma da ISO usando DISM /Get-WimInfo
        /// Retorna o código de idioma (ex: pt-BR, en-US, es-ES)
        /// </summary>
        public static async Task<string> DetectIsoLanguage(string isoPath, string? extractedDrive = null)
        {
            try
            {
                if (!string.IsNullOrEmpty(extractedDrive))
                {
                    return DetectLanguageFromDrive(extractedDrive);
                }

                // Cache: evita segundo mount (2.5s) quando usuário já selecionou ISO e depois clica INICIAR
                string cacheKey = "";
                try
                {
                    var fi = new FileInfo(isoPath);
                    cacheKey = $"{isoPath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                    lock (_isoLangLock)
                    {
                        if (_isoLangCache.TryGetValue(cacheKey, out var cached)) { Log($"Idioma do cache: {cached} (sem montar)"); return cached; }
                    }
                }
                catch { }

                Log("Detectando idioma da ISO...");

                string driveLetter = await MountIso(isoPath);
                if (string.IsNullOrEmpty(driveLetter))
                {
                    Log("Falha ao montar ISO para detecção de idioma.");
                    return "pt-BR";
                }

                string lang = DetectLanguageFromDrive(driveLetter);
                await DismountIso(isoPath);
                if (!string.IsNullOrEmpty(cacheKey))
                {
                    lock (_isoLangLock) _isoLangCache[cacheKey] = lang;
                }
                return lang;
            }
            catch (Exception ex)
            {
                Log($"Erro ao detectar idioma da ISO: {ex.Message}");
                return "pt-BR";
            }
        }

        private static string DetectLanguageFromDrive(string drive)
        {
            string wimPath = Path.Combine(drive, "sources", "install.wim");
            if (!File.Exists(wimPath))
            {
                wimPath = Path.Combine(drive, "sources", "install.esd");
            }

            if (!File.Exists(wimPath))
            {
                Log("Arquivo install.wim/esd não encontrado.");
                return "pt-BR";
            }

            // Usa wimlib-imagex (mais rápido que DISM, sem montagem)
            string? wimlibPath = WinpeBuilder.FindBundledWimlib();
            if (wimlibPath != null && File.Exists(wimlibPath))
            {                    var psi = new ProcessStartInfo
                    {
                        FileName = wimlibPath,
                        Arguments = $"info \"{wimPath}\" 1",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = System.Text.Encoding.UTF8
                    };

                using var process = Process.Start(psi);
                if (process != null)
                {
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();

                    if (process.ExitCode == 0)
                    {
                        // wimlib output: "Default Language: pt-BR"
                        var match = Regex.Match(output, @"Default Language:\s*([a-z]{2}-[A-Z]{2})");
                        if (match.Success)
                        {
                            string detectedLanguage = match.Groups[1].Value;
                            Log($"Idioma detectado via wimlib: {detectedLanguage}");
                            return detectedLanguage;
                        }
                    }
                }
            }

            // Fallback: DISM (se wimlib não disponível)
            var psiDism = new ProcessStartInfo
            {
                FileName = "dism.exe",
                Arguments = $"/Get-WimInfo /WimFile:\"{wimPath}\" /Index:1",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };

            using var processDism = Process.Start(psiDism);
            if (processDism == null)
            {
                Log("Falha ao iniciar DISM.");
                return "pt-BR";
            }

            string outputDism = processDism.StandardOutput.ReadToEnd();
            processDism.WaitForExit();

            if (processDism.ExitCode != 0)
            {
                Log($"DISM retornou erro: {processDism.ExitCode}");
                return "pt-BR";
            }

            var matchDism = Regex.Match(outputDism, @"Default\s*:\s*([a-z]{2}-[A-Z]{2})");
            if (matchDism.Success)
            {
                string detectedLanguage = matchDism.Groups[1].Value;
                Log($"Idioma detectado via DISM: {detectedLanguage}");
                return detectedLanguage;
            }

            if (outputDism.Contains("pt-BR") || outputDism.Contains("ptbr"))
            {
                Log("Idioma detectado: pt-BR (fallback)");
                return "pt-BR";
            }
            if (outputDism.Contains("en-US") || outputDism.Contains("enus"))
            {
                Log("Idioma detectado: en-US (fallback)");
                return "en-US";
            }
            if (outputDism.Contains("es-ES") || outputDism.Contains("eses"))
            {
                Log("Idioma detectado: es-ES (fallback)");
                return "es-ES";
            }

            Log("Idioma não detectado, usando pt-BR como padrão.");
            return "pt-BR";
        }

        /// <summary>
        /// Mapeia código de idioma para InputLocale no formato "LCID:KeyboardLayout"
        /// Fonte: https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/default-input-locales-for-windows-language-packs
        /// </summary>
        public static string GetInputLocaleFromLanguage(string language)
        {
            return language.ToUpper() switch
            {
                "PT-BR" => "0416:00000416", // Português (Brasil ABNT)
                "EN-US" => "0409:00000409", // Inglês (EUA)
                "ES-ES" => "040A:0000040A", // Espanhol (Espanha)
                "FR-FR" => "040C:0000040C", // Francês (França)
                "DE-DE" => "0407:00000407", // Alemão (Alemanha)
                "IT-IT" => "0410:00000410", // Italiano (Itália)
                "JA-JP" => "0411:00000411", // Japonês
                "KO-KR" => "0412:00000412", // Coreano
                "ZH-CN" => "0804:00000804", // Chinês (Simplificado)
                "ZH-TW" => "0404:00000404", // Chinês (Tradicional)
                "RU-RU" => "0419:00000419", // Russo
                "AR-SA" => "0401:00000401", // Árabe (Arábia Saudita)
                _ => "0416:00000416" // Fallback para pt-BR
            };
        }

        /// <summary>
        /// Mapeia código de idioma para GeoID (região geográfica)
        /// Fonte oficial: https://learn.microsoft.com/en-us/windows/win32/intl/table-of-geographical-locations
        /// </summary>
        public static int GetGeoIdFromLanguage(string language)
        {
            return language.ToUpper() switch
            {
                "PT-BR" => 32,    // Brasil (0x20)
                "EN-US" => 244,   // Estados Unidos (0xf4)
                "ES-ES" => 217,   // Espanha (0xd9)
                "FR-FR" => 84,    // França (0x54)
                "DE-DE" => 94,    // Alemanha (0x5e)
                "IT-IT" => 118,   // Itália (0x76)
                "JA-JP" => 122,   // Japão (0x7a)
                "KO-KR" => 134,   // Coreia (0x86)
                "ZH-CN" => 45,    // China (0x2d)
                "ZH-TW" => 237,   // Taiwan (0xed)
                "RU-RU" => 203,   // Rússia (0xcb)
                "AR-SA" => 205,   // Arábia Saudita (0xcd)
                _ => 32           // Fallback para Brasil
            };
        }

        /// <summary>
        /// Mapeia código de idioma para fuso horário Windows
        /// Use 'tzutil /l' para listar todos os fusos válidos
        /// </summary>
        public static string GetTimeZoneFromLanguage(string language)
        {
            return language.ToUpper() switch
            {
                "PT-BR" => "E. South America Standard Time",  // Brasil (BRT)
                "EN-US" => "Eastern Standard Time",           // EUA (EST)
                "ES-ES" => "Romance Standard Time",           // Espanha (CET)
                "FR-FR" => "Romance Standard Time",           // França (CET)
                "DE-DE" => "W. Europe Standard Time",         // Alemanha (CET)
                "IT-IT" => "W. Europe Standard Time",         // Itália (CET)
                "JA-JP" => "Tokyo Standard Time",             // Japão (JST)
                "KO-KR" => "Korea Standard Time",             // Coreia (KST)
                "ZH-CN" => "China Standard Time",             // China (CST)
                "ZH-TW" => "Taipei Standard Time",            // Taiwan (TST)
                "RU-RU" => "Russian Standard Time",           // Rússia (MSK)
                "AR-SA" => "Arab Standard Time",              // Arábia Saudita (AST)
                _ => "E. South America Standard Time"         // Fallback para Brasil
            };
        }

        /// <summary>
        /// Gera um arquivo autounattend.xml usando a biblioteca Ookii.AnswerFile
        /// </summary>
        public static void GenerateAutounattendXml(string outputPath, bool bypassRequirements = true, bool localAccount = true, bool disablePrivacy = true, string? userName = "Usuario", string? password = null, bool fullAuto = true, bool disableDefender = false, bool autoLogon = true, bool remoteDesktop = false, string language = "pt-BR", string timeZone = "E. South America Standard Time", string[]? commands = null,
            bool showAllEditions = false, bool disableBitlocker = true, bool disableHibernate = false, bool disableCopilot = true, bool removeEdge = false, bool removeCortana = true, bool removeOneDrive = false, bool disableSpotlight = true, bool disableNews = true, bool disableChat = true,
            bool disableAutoUpdate = false, bool disableDeliveryOpt = true, bool delayUpdates = false, bool longPaths = true, bool disableLocation = true, bool disableActivity = true, bool disableAdID = true, bool disableErrorReporting = true, bool disableInkWorkspace = false,
            bool disableSmartScreen = false, bool disableDefenderSandbox = false, bool disableUAC = false, bool hideEula = true, bool hideOEM = true, bool hideWireless = true, bool hideOnlineAccount = true, bool protectYourPC = true, string computerName = "",
            bool removeXbox = true, bool removeMaps = true, bool removeMail = true, bool removeWeather = true, bool removeSports = true, bool removeMoney = true, bool removePeople = true, bool removeSkype = true, bool removeGroove = true, bool removeMovies = true, bool removeFeedback = true, bool removeGetStarted = true, bool remove3DViewer = true, bool removePaint3D = true)
        {
            try
            {
                var options = new AnswerFileOptions
                {
                    // Instalação manual (usuário seleciona disco/partição durante setup)
                    InstallOptions = new ManualInstallOptions(),

                    // Configurações de idioma e região
                    Language = language,
                    InputLocale = GetInputLocaleFromLanguage(language),
                    GeoID = GetGeoIdFromLanguage(language),
                    TimeZone = timeZone,
                    ProcessorArchitecture = "amd64",

                    // OOBE
                    HideEULAPage = hideEula,
                    HideOEMRegistrationScreen = hideOEM,
                    HideWirelessSetupInOOBE = hideWireless,
                    HideOnlineAccountScreens = hideOnlineAccount,
                    ProtectYourPC = protectYourPC ? 1 : 3
                };

                // Adicionar conta local se especificado
                if (localAccount && !string.IsNullOrEmpty(userName))
                {
                    var credential = new LocalCredential(
                        userName,
                        password ?? string.Empty, // Senha vazia se não especificada
                        "Administrators"
                    );
                    options.LocalAccounts.Add(credential);
                }

                // Desabilitar Windows Defender se solicitado
                if (disableDefender)
                {
                    options.EnableDefender = false;
                }

                // Desabilitar Cloud features se privacy desabilitado
                if (disablePrivacy)
                {
                    options.EnableCloud = false;
                }

                // Habilitar Área de Trabalho Remota se solicitado
                if (remoteDesktop)
                {
                    options.EnableRemoteDesktop = true;
                }

                // Configurar AutoLogon para instalação totalmente automática
                if (autoLogon && !string.IsNullOrEmpty(userName))
                {
                    var domainUser = new DomainUser(userName); // Usuário local (domain = null)
                    var credential = new DomainCredential(domainUser, password ?? string.Empty);
                    options.AutoLogon = new AutoLogonOptions(credential)
                    {
                        Count = 1
                    };
                }

                // Adicionar comandos pós-instalação se especificados
                if (commands != null && commands.Length > 0)
                {
                    foreach (var cmd in commands)
                    {
                        if (!string.IsNullOrWhiteSpace(cmd))
                        {
                            options.FirstLogonCommands.Add(cmd.Trim());
                        }
                    }
                }

                // Adicionar comandos de registry e tweaks

                // Típico: 10-20 comandos de registry
                var registryCommands = new List<string>(20);

                // Bypass de requisitos do Windows 11
                if (bypassRequirements)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassTPMCheck /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassStorageCheck /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassCPUCheck /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassRAMCheck /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassDiskCheck /t REG_DWORD /d 1 /f");
                }

                // Mostrar todas as edições do Windows
                if (showAllEditions)
                {
                    registryCommands.Add("cmd.exe /c del /f /q X:\\Sources\\ei.cfg");
                    registryCommands.Add("cmd.exe /c echo [Channel] > X:\\Sources\\ei.cfg");
                    registryCommands.Add("cmd.exe /c echo _Default >> X:\\Sources\\ei.cfg");
                    registryCommands.Add("cmd.exe /c echo [VL] >> X:\\Sources\\ei.cfg");
                    registryCommands.Add("cmd.exe /c echo 0 >> X:\\Sources\\ei.cfg");
                }

                // Bypass de Microsoft Account
                if (localAccount)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\OOBE\" /v BypassNRO /t REG_DWORD /d 1 /f");
                }

                // Desabilitar BitLocker
                if (disableBitlocker)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\BitLocker\" /v \"PreventDeviceEncryption\" /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\EnhancedStorageDevices\" /v TCGSecurityActivationDisabled /t REG_DWORD /d 1 /f");
                }

                // Desabilitar Hibernação
                if (disableHibernate)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\System\\CurrentControlSet\\Control\\Session Manager\\Power\" /v HibernateEnabled /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FlyoutMenuSettings\" /v ShowHibernateOption /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Windows Copilot
                if (disableCopilot)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsCopilot\" /v TurnOffWindowsCopilot /t REG_DWORD /d 1 /f");
                }

                // Desabilitar Cortana
                if (removeCortana)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\Software\\Policies\\Microsoft\\Windows\\Windows Search\" /v AllowCortana /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Windows Spotlight
                if (disableSpotlight)
                {
                    registryCommands.Add("reg.exe add \"HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent\" /v DisableWindowsSpotlightOnLockScreen /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent\" /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKEY_LOCAL_MACHINE\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent\" /v DisableWindowsSpotlightActiveUser /t REG_DWORD /d 1 /f");
                }

                // Desabilitar News and Interests
                if (disableNews)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\" /v AllowNewsAndInterests /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Chat/Teams
                if (disableChat)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Communications\" /v ConfigureChatAutoInstall /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\Windows Chat\" /v \"ChatIcon\" /t REG_DWORD /d 3 /f");
                }

                // Desabilitar atualizações automáticas
                if (disableAutoUpdate)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v NoAutoUpdate /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v AutoInstallMinorUpdates /t REG_DWORD /d 0 /f");
                }

                // Atrasar atualizações
                if (delayUpdates)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU\" /v AUOptions /t REG_DWORD /d 3 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\" /v DeferFeatureUpdates /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\" /v DeferFeatureUpdatesPeriodInDays /t REG_DWORD /d 365 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\" /v DeferQualityUpdates /t REG_DWORD /d 1 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\" /v DeferQualityUpdatesPeriodInDays /t REG_DWORD /d 365 /f");
                }

                // Desabilitar Delivery Optimization
                if (disableDeliveryOpt)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DeliveryOptimization\" /v DODownloadMode /t REG_DWORD /d 0 /f");
                }

                // Habilitar Long File Paths
                if (longPaths)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\" /v LongPathsEnabled /t REG_DWORD /d 1 /f");
                }

                // Desabilitar Location Tracking
                if (disableLocation)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\location\" /v Value /t REG_SZ /d Deny /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Sensor\\Overrides\\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}\" /v SensorPermissionState /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\lfsvc\\Service\\Configuration\" /v Status /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SYSTEM\\Maps\" /v AutoUpdateEnabled /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Activity History
                if (disableActivity)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\System\" /v EnableActivityFeed /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\System\" /v PublishUserActivities /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\System\" /v UploadUserActivities /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Advertising ID
                if (disableAdID)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\AdvertisingInfo\" /v DisabledByGroupPolicy /t REG_DWORD /d 1 /f");
                }

                // Desabilitar Windows Error Reporting
                if (disableErrorReporting)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\Windows Error Reporting\" /v Disabled /t REG_DWORD /d 1 /f");
                }

                // Desabilitar Windows Ink Workspace
                if (disableInkWorkspace)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\WindowsInkWorkspace\" /v AllowWindowsInkWorkspace /t REG_DWORD /d 0 /f");
                }

                // Desabilitar SmartScreen
                if (disableSmartScreen)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\" /v SmartScreenEnabled /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppHost\" /v EnableWebContentEvaluation /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Sandbox do Defender
                if (disableDefenderSandbox)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features\" /v TamperProtection /t REG_DWORD /d 0 /f");
                    registryCommands.Add("powershell.exe -Command \"Set-MpPreference -DisableRealtimeMonitoring $true\"");
                }

                // Desabilitar UAC
                if (disableUAC)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System\" /v EnableLUA /t REG_DWORD /d 0 /f");
                }

                // Desabilitar Telemetria
                if (disablePrivacy)
                {
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\DataCollection\" /v AllowTelemetry /t REG_DWORD /d 0 /f");
                    registryCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection\" /v AllowTelemetry /t REG_DWORD /d 0 /f");
                }

                // Adicionar comandos de registry ao FirstLogonCommands
                foreach (var cmd in registryCommands)
                {
                    options.FirstLogonCommands.Add(cmd);
                }

                // Configurar nome do computador se especificado
                if (!string.IsNullOrEmpty(computerName))
                {
                    options.ComputerName = computerName;
                }

                // Remover Edge se solicitado (requer script PowerShell)
                if (removeEdge)
                {
                    options.FirstLogonCommands.Add("powershell.exe -ExecutionPolicy Bypass -Command \"Invoke-WebRequest -Uri 'https://github.com/ShadowWhisperer/Remove-MS-Edge/blob/main/Remove-NoTerm.exe?raw=true' -OutFile '%TEMP%\\Remove-NoTerm.exe'\"");
                    options.FirstLogonCommands.Add("cmd.exe /c \"%TEMP%\\Remove-NoTerm.exe /silent /install\"");
                }

                // Remover Xbox Game Bar e App
                if (removeXbox)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Xbox*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Xbox* | Remove-AppxPackage\"");
                    options.FirstLogonCommands.Add("reg.exe add \"HKCU\\Software\\Microsoft\\GameBar\" /v AllowAutoGameMode /t REG_DWORD /d 0 /f");
                    options.FirstLogonCommands.Add("reg.exe add \"HKCU\\Software\\Microsoft\\GameBar\" /v AutoGameModeEnabled /t REG_DWORD /d 0 /f");
                }

                // Remover Maps
                if (removeMaps)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Maps*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Maps* | Remove-AppxPackage\"");
                }

                // Remover Mail and Calendar
                if (removeMail)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Mail*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Calendar*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Mail* | Remove-AppxPackage\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Calendar* | Remove-AppxPackage\"");
                }

                // Remover Weather
                if (removeWeather)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Weather*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Weather* | Remove-AppxPackage\"");
                }

                // Remover Sports
                if (removeSports)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Sports*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Sports* | Remove-AppxPackage\"");
                }

                // Remover Money
                if (removeMoney)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Money*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Money* | Remove-AppxPackage\"");
                }

                // Remover People
                if (removePeople)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*People*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *People* | Remove-AppxPackage\"");
                }

                // Remover Skype
                if (removeSkype)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Skype*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Skype* | Remove-AppxPackage\"");
                }

                // Remover Groove Music
                if (removeGroove)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*ZuneMusic*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *ZuneMusic* | Remove-AppxPackage\"");
                }

                // Remover Movies & TV
                if (removeMovies)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*ZuneVideo*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *ZuneVideo* | Remove-AppxPackage\"");
                }

                // Remover Feedback Hub
                if (removeFeedback)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*FeedbackHub*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *FeedbackHub* | Remove-AppxPackage\"");
                }

                // Remover Get Started Tips
                if (removeGetStarted)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*GetStarted*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *GetStarted* | Remove-AppxPackage\"");
                }

                // Remover 3D Viewer
                if (remove3DViewer)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*3DViewer*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *3DViewer* | Remove-AppxPackage\"");
                }

                // Remover Paint 3D
                if (removePaint3D)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Paint3D*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Paint3D* | Remove-AppxPackage\"");
                }

                // Remover Cortana
                if (removeCortana)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Microsoft.549981C3F5F10*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Microsoft.549981C3F5F10* | Remove-AppxPackage\"");
                }


                if (disablePrivacy)
                {
                    options.FirstLogonCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\Windows Search\" /v DisableWebSearch /t REG_DWORD /d 1 /f");
                    options.FirstLogonCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\Windows Search\" /v ConnectedSearchUseWeb /t REG_DWORD /d 0 /f");
                    options.FirstLogonCommands.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent\" /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f");
                    options.FirstLogonCommands.Add("reg.exe add \"HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager\" /v ContentDeliveryAllowed /t REG_DWORD /d 0 /f");
                    options.FirstLogonCommands.Add("reg.exe add \"HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager\" /v SilentInstalledAppsEnabled /t REG_DWORD /d 0 /f");
                }


                if (disablePrivacy || removeXbox)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'XblGameSaveTaskLogon' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'XblGameSaveTask' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'Consolidator' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'UsbCeip' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'DmClient' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-ScheduledTask -TaskName 'DmClientOnScenarioDownload' -ErrorAction SilentlyContinue | Disable-ScheduledTask\"");
                }

                // Remover OneDrive
                if (removeOneDrive)
                {
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*Microsoft.OneDriveSync*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *Microsoft.OneDriveSync* | Remove-AppxPackage\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxProvisionedPackage -Online | Where-Object {$_.PackageName -like '*OneDrive*'} | Remove-AppxProvisionedPackage -Online\"");
                    options.FirstLogonCommands.Add("powershell.exe -Command \"Get-AppxPackage *OneDrive* | Remove-AppxPackage\"");
                }

                // Gerar o arquivo usando o método estático
                AnswerFileGenerator.Generate(outputPath, options);

                Log($"Arquivo autounattend.xml gerado com sucesso em: {outputPath}");
                Log($"Configurações: Bypass={bypassRequirements}, LocalAccount={localAccount}, DisablePrivacy={disablePrivacy}, FullAuto={fullAuto}, ShowAllEditions={showAllEditions}, DisableBitlocker={disableBitlocker}, RemoveEdge={removeEdge}, RemoveCortana={removeCortana}, RemoveOneDrive={removeOneDrive}");
            }
            catch (Exception ex)
            {
                Log($"Erro ao gerar autounattend.xml: {ex.Message}");
                throw;
            }
        }

        // --- DISK ENGINE ---
        public static List<DiskInfo> GetDisks(bool filterWinboot = false, bool safeMode = false)
        {
            // Fast path: cache de 3s + IOCTL nativo via PartitionManager (18ms vs 340ms WMI)
            if (_diskCache != null && (DateTime.UtcNow - _diskCacheTime) < DiskCacheTtl)
            {
                // Retorna cópia filtrada do cache
                return FilterDisks(_diskCache, filterWinboot, safeMode);
            }
            try
            {
                var fast = TryGetDisksFast();
                if (fast != null && fast.Count > 0)
                {
                    _diskCache = fast;
                    _diskCacheTime = DateTime.UtcNow;
                    return FilterDisks(fast, filterWinboot, safeMode);
                }
            }
            catch { }

            // Típico: 1-4 discos em sistemas comuns
            var disks = new List<DiskInfo>(4);
            try
            {
                using var diskDriveQuery = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive");
                using var diskResults = diskDriveQuery.Get();
                foreach (ManagementObject diskDrive in diskResults)
                {
                    using (diskDrive)
                    {
                        var disk = new DiskInfo
                        {
                            Index = (uint)diskDrive["Index"],
                            Model = diskDrive["Model"]?.ToString() ?? "Desconhecido",
                            Interface = diskDrive["InterfaceType"]?.ToString() ?? "USB/SATA/NVMe",
                            Size = (ulong)diskDrive["Size"]
                        };

                        using var partitionQuery = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{diskDrive["DeviceID"]}'}} WHERE AssocClass=Win32_DiskDriveToDiskPartition");
                        using var partitionResults = partitionQuery.Get();
                        foreach (ManagementObject partition in partitionResults)
                        {
                            using (partition)
                            {
                                var partInfo = new PartitionInfo
                                {
                                    Index = (uint)partition["Index"],
                                    DiskIndex = disk.Index,
                                    Name = partition["Name"]?.ToString() ?? "Partição",
                                    Size = (ulong)partition["Size"]
                                };

                                using var logicalDiskQuery = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partition["DeviceID"]}'}} WHERE AssocClass=Win32_LogicalDiskToPartition");
                                using var logicalResults = logicalDiskQuery.Get();
                                foreach (ManagementObject logicalDisk in logicalResults)
                                {
                                    using (logicalDisk)
                                    {
                                        partInfo.DriveLetter = logicalDisk["DeviceID"]?.ToString() ?? string.Empty;
                                        partInfo.Label = logicalDisk["VolumeName"]?.ToString() ?? string.Empty;
                                        partInfo.FileSystem = logicalDisk["FileSystem"]?.ToString() ?? "RAW";
                                        partInfo.FreeSpace = (ulong)logicalDisk["FreeSpace"];
                                    }
                                }
                                disk.Partitions.Add(partInfo);
                            }
                        }
                        disks.Add(disk);
                    }
                }
            }
            catch (Exception ex) { Logger.Log($"Erro WinbootManager.GetDisks: {ex.Message}"); }
            // Cacheia resultado WMI também
            _diskCache = disks;
            _diskCacheTime = DateTime.UtcNow;
            return FilterDisks(disks, filterWinboot, safeMode);
        }

        private static List<DiskInfo>? TryGetDisksFast()
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var fast = PartitionManager.GetAllDisks();
                if (fast == null || fast.Count == 0) return null;
                var result = new List<DiskInfo>(fast.Count);
                foreach (var d in fast)
                {
                    var disk = new DiskInfo
                    {
                        Index = d.Index,
                        Model = d.Model,
                        Interface = d.MediaType ?? d.Interface,
                        Size = d.Size
                    };
                    foreach (var p in d.Partitions)
                    {
                        // Mapeia PartitionInfoEx -> PartitionInfo (compatível com Winboot)
                        disk.Partitions.Add(new PartitionInfo
                        {
                            Index = p.Index,
                            DiskIndex = p.DiskIndex != 0 ? p.DiskIndex : d.Index,
                            Name = p.IsUnallocated ? "Não Alocado" : $"Partição {p.Index}",
                            DriveLetter = p.DriveLetter,
                            Label = p.Label,
                            FileSystem = p.FileSystem,
                            Size = p.Size,
                            FreeSpace = p.FreeSpace
                        });
                    }
                    result.Add(disk);
                }
                sw.Stop();
                Logger.Log($"[WINBOOT] GetDisks FAST (IOCTL) em {sw.ElapsedMilliseconds}ms — {result.Count} discos");
                return result;
            }
            catch { return null; }
        }

        private static List<DiskInfo> FilterDisks(List<DiskInfo> source, bool filterWinboot, bool safeMode)
        {
            if (!filterWinboot) return new List<DiskInfo>(source);
            var filtered = new List<DiskInfo>(source.Count);
            foreach (var disk in source)
            {
                var copy = new DiskInfo { Index = disk.Index, Model = disk.Model, Interface = disk.Interface, Size = disk.Size };
                foreach (var p in disk.Partitions)
                {
                    if (p.Size < 20000000000) continue;
                    if (safeMode)
                    {
                        if (p.Label.Equals(WINBOOT_LABEL, StringComparison.OrdinalIgnoreCase) || p.Label.Equals("Winboot", StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else
                    {
                        string[] systemLabels = { "System", "Sistema", "Système", "Systemlaufwerk", "Sistema operativo", "Система", "系统", "システム", "시스템" };
                        if (systemLabels.Any(l => p.Label.Contains(l, StringComparison.OrdinalIgnoreCase))) continue;
                        string[] recoveryLabels = { "Recovery", "Recuperação", "Recuperación", "Récupération", "Wiederherstellung", "Ripristino", "Восстановление", "恢复", "復旧", "복구" };
                        if (recoveryLabels.Any(l => p.Label.Contains(l, StringComparison.OrdinalIgnoreCase))) continue;
                        string[] reservedLabels = { "Reserved", "Reservado", "Réservé", "Reserviert", "Riservato", "Зарезервировано", "保留", "予約", "예약" };
                        if (reservedLabels.Any(l => p.Label.Contains(l, StringComparison.OrdinalIgnoreCase))) continue;
                        if (p.Label.Equals(WINBOOT_LABEL, StringComparison.OrdinalIgnoreCase) || p.Label.Equals("Winboot", StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    copy.Partitions.Add(p);
                }
                filtered.Add(copy);
            }
            return filtered;
        }

        public static List<PartitionInfo> GetRemovablePartitions()
        {
             var allDisks = GetDisks(false);

             // Típico: 1-5 partições removíveis
             var candidates = new List<PartitionInfo>(5);

             foreach (var d in allDisks)
             {
                 foreach (var p in d.Partitions)
                 {
                     // FILTER: Safety (> 6GB)
                     if (p.Size < 6442450944) continue; // 6GB in bytes

                     // FILTER: Suspect Label
                     bool isSuspect = p.Label.Contains("Winboot", StringComparison.OrdinalIgnoreCase) ||
                                      p.Label.Contains("NAO_DELETAR", StringComparison.OrdinalIgnoreCase) ||
                                      p.Label.Contains("LUGIA", StringComparison.OrdinalIgnoreCase);

                     if (isSuspect)
                     {
                         candidates.Add(p);
                     }
                 }
             }
             return candidates;
        }

        // --- LOGGING ENGINE ---
        private static StringBuilder _logSession = new StringBuilder();
        public static event Action<string>? OnLogUpdate;
        public static event Action<string>? OnLogReplace;

        public static void Log(string message)
        {
            string logLine = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _logSession.AppendLine(logLine);
            OnLogUpdate?.Invoke(logLine);

            try
            {

                // LocalApplicationData não depende de Roaming e é mais seguro
                string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KitLugia", "Logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "Winboot.log"), logLine + Environment.NewLine);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        /// <summary>
        /// Log que substitui a última linha (ideal para progresso de download, evita flooding).
        /// </summary>
        public static void LogReplace(string message)
        {
            string logLine = $"[{DateTime.Now:HH:mm:ss}] {message}";
            var current = _logSession.ToString();
            _logSession.Clear();
            if (current.Length > 0)
            {
                int lastNewline = current.LastIndexOf('\n');
                if (lastNewline >= 0)
                    _logSession.Append(current.AsSpan(0, lastNewline + 1));
            }
            _logSession.AppendLine(logLine);
            OnLogReplace?.Invoke(logLine);
        }

        public static string GetSessionLog() => _logSession.ToString();

        // --- DRIVER MAGIC ---
        public static async Task<bool> ExportHostDrivers(string targetDir)
        {
            Log($"Exportando drivers do host para {targetDir}...");
            return await Task.Run(async () =>
            {
                try
                {
                    if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);

                    // Detectar DISM do host
                    string dismPath = Path.Combine(Environment.SystemDirectory, "dism.exe");
                    if (!File.Exists(dismPath))
                    {
                        Log("ERRO: DSM.exe não encontrado no System32.");
                        return false;
                    }

                    // Exportar drivers
                    var (code, output) = await RunProcessCaptured(dismPath, $"/online /export-driver /destination:\"{targetDir}\"");
                    if (code != 0)
                    {
                        Log($"ERRO ao exportar drivers: {output}");
                        return false;
                    }

                    Log("Exportação de drivers concluída com sucesso.");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"EXCEÇÃO ao exportar drivers: {ex.Message}");
                    return false;
                }
            });
        }

        // --- DIAGNOSTICS ---


        // --- BOOT SERVICE (RAMDISK — PARA ISOS/WIM LEGADO) ---

        /// <summary>
        /// Cria entrada BCD ramdisk (para boot de WIMs legados, usado pela WinbootPage antiX).
        /// Se fixedGuid for informado, reutiliza SEMPRE o mesmo GUID (entrada única, não acumula
        /// no boot manager) e NÃO adiciona ao displayorder (boot via /bootsequence one-time).
        /// </summary>
        public static async Task<string?> CreateRamdiskEntry(string description, string driveLetter, string wimPath, string sdiPath, bool skipCleanup = false, string? fixedGuid = null)
        {
            Log($"Configurando entrada BCD ramdisk: {description}...");
            string? createdGuid = null;
            bool createdEntry = false;
            string cleanDrive = NormalizeBootDriveLetter(driveLetter);
            string? normalizedWimPath = NormalizeBcdFilePath(wimPath);
            string? normalizedSdiPath = NormalizeBcdFilePath(sdiPath);
            string? normalizedFixedGuid = null;
            if (cleanDrive.Length != 1 || normalizedWimPath == null || normalizedSdiPath == null)
            {
                Log("ERRO: unidade, caminho WIM ou caminho SDI inválido. Nenhuma alteração BCD foi feita.");
                return null;
            }
            string wimFullPath = $"{cleanDrive}:\\{normalizedWimPath.TrimStart('\\')}";
            string sdiFullPath = $"{cleanDrive}:\\{normalizedSdiPath.TrimStart('\\')}";
            if (!File.Exists(wimFullPath) || !File.Exists(sdiFullPath))
            {
                Log($"ERRO: arquivo necessário ausente. WIM={File.Exists(wimFullPath)} ({wimFullPath}); SDI={File.Exists(sdiFullPath)} ({sdiFullPath}). Nenhuma alteração BCD foi feita.");
                return null;
            }
            if (!IsWimImage(wimFullPath))
            {
                Log($"ERRO: o arquivo selecionado não possui assinatura WIM válida: {wimFullPath}. Nenhuma alteração BCD foi feita.");
                return null;
            }
            if (!string.IsNullOrWhiteSpace(fixedGuid))
            {
                if (!Guid.TryParse(fixedGuid.Trim('{', '}'), out Guid parsedFixedGuid))
                {
                    Log("ERRO: fixedGuid não é um GUID válido.");
                    return null;
                }
                normalizedFixedGuid = "{" + parsedFixedGuid.ToString("D") + "}";
            }
            try
            {
                // Normaliza a letra da unidade: aceita "E" ou "E:" e garante "E:" (evita "E::")
                string part = cleanDrive + ":";
                string cleanDesc = SanitizeDescription(description);
                if (!cleanDesc.Contains("KitLugia", StringComparison.OrdinalIgnoreCase))
                    cleanDesc = "KitLugia_" + cleanDesc;
                string expectedWinload = IsEfiMode() ? "winload.efi" : "winload.exe";

                // GUIDs fixos são compartilhados por operações agendadas. Se já existirem,
                // só reutilizamos quando a configuração inteira já corresponde ao pedido.
                if (!string.IsNullOrWhiteSpace(normalizedFixedGuid))
                {
                    string fixedId = normalizedFixedGuid;
                    var (existingCode, existingOutput) = await RunBcdeditArgs("/enum", fixedId);
                    if (existingCode == 0)
                    {
                        var (optionsCode, optionsOutput) = await RunBcdeditArgs("/enum", "{ramdiskoptions}");
                        string expectedDevice = $"ramdisk=[{part}]{normalizedWimPath}";
                        if (Regex.Matches(existingOutput, Regex.Escape(expectedDevice), RegexOptions.IgnoreCase).Count >= 2 &&
                            existingOutput.Contains(expectedWinload, StringComparison.OrdinalIgnoreCase) &&
                            Regex.IsMatch(existingOutput, @"winpe\s+Yes", RegexOptions.IgnoreCase) &&
                            optionsCode == 0 && optionsOutput.Contains(normalizedSdiPath, StringComparison.OrdinalIgnoreCase) &&
                            optionsOutput.Contains($"partition={part}", StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"Entrada BCD fixa {fixedId} já está configurada e validada; reutilizando sem regravá-la.");
                            return fixedId;
                        }
                        throw new InvalidOperationException($"A entrada fixa {fixedId} já existe com parâmetros diferentes. Foi preservada sem qualquer alteração.");
                    }
                }

                // {ramdiskoptions} é compartilhado pela store. Só cria se ainda não existir.
                var (ramdiskEnumCode, currentOptions) = await RunBcdeditArgs("/enum", "{ramdiskoptions}");
                bool optionsMatch = ramdiskEnumCode == 0 &&
                    currentOptions.Contains(normalizedSdiPath, StringComparison.OrdinalIgnoreCase) &&
                    currentOptions.Contains($"partition={part}", StringComparison.OrdinalIgnoreCase);
                if (ramdiskEnumCode == 0 && !optionsMatch)
                {
                    var (allEntriesCode, allEntriesOutput) = await RunBcdeditArgs("/enum", "all");
                    if (allEntriesCode != 0)
                        throw new InvalidOperationException("Não foi possível enumerar os loaders existentes para verificar o objeto global {ramdiskoptions}. A alteração foi cancelada para não quebrar entradas desconhecidas.");
                    bool existingRamdiskLoader = allEntriesOutput.Contains("ramdisk=", StringComparison.OrdinalIgnoreCase);
                    if (existingRamdiskLoader)
                        throw new InvalidOperationException("A store já contém outros loaders RAMDisk que usam {ramdiskoptions} com outro SDI. Para não quebrar essas entradas, o Kit recusou alterar o objeto global compartilhado.");
                }
                if (ramdiskEnumCode != 0)
                {
                    var (createOptionsCode, createOptionsOutput) = await RunBcdeditArgs("/create", "{ramdiskoptions}", "/d", "KitLugia RAM Disk Options");
                    if (createOptionsCode != 0)
                        throw new InvalidOperationException($"Não foi possível localizar/criar {{ramdiskoptions}}: {createOptionsOutput}");
                }

                await RunBcdeditChecked("configurar dispositivo boot.sdi", "/set", "{ramdiskoptions}", "ramdisksdidevice", $"partition={part}");
                await RunBcdeditChecked("configurar caminho boot.sdi", "/set", "{ramdiskoptions}", "ramdisksdipath", normalizedSdiPath);

                string newGuid;
                if (!string.IsNullOrEmpty(normalizedFixedGuid))
                {
                    // Entrada fixa: se já existir, só reutiliza após confirmar que a store a conhece.
                    var (fxCode, fxOut) = await RunBcdeditArgs("/create", normalizedFixedGuid, "/d", cleanDesc, "/application", "osloader");
                    if (fxCode != 0)
                        throw new InvalidOperationException($"A entrada BCD fixa {normalizedFixedGuid} apareceu ou foi alterada entre a pré-validação e a criação. Foi preservada sem sobrescrita: {fxOut}");
                    else createdEntry = true;
                    newGuid = normalizedFixedGuid;
                }
                else
                {
                    // GUID gerado pelo Kit: não depende de localizar/interpretar texto de saída do BCDEdit.
                    newGuid = "{" + Guid.NewGuid().ToString("D") + "}";
                    var (createCode, createOutput) = await RunBcdeditArgs("/create", newGuid, "/d", cleanDesc, "/application", "osloader");
                    if (createCode != 0)
                        throw new InvalidOperationException($"Falha ao criar o loader RAMDisk {newGuid}: {createOutput}");
                    createdEntry = true;
                }

                createdGuid = newGuid;
                Log($"ID: {newGuid}");

                await RunBcdeditChecked("configurar device RAMDisk", "/set", newGuid, "device", $"ramdisk=[{part}]{normalizedWimPath},{{ramdiskoptions}}");
                await RunBcdeditChecked("configurar osdevice RAMDisk", "/set", newGuid, "osdevice", $"ramdisk=[{part}]{normalizedWimPath},{{ramdiskoptions}}");
                string winloadPath = IsEfiMode()
                    ? "\\windows\\system32\\boot\\winload.efi"
                    : "\\windows\\system32\\boot\\winload.exe";
                await RunBcdeditChecked("configurar carregador WinPE", "/set", newGuid, "path", winloadPath);
                await RunBcdeditChecked("configurar systemroot", "/set", newGuid, "systemroot", "\\windows");
                await RunBcdeditChecked("configurar detecthal", "/set", newGuid, "detecthal", "yes");
                await RunBcdeditChecked("configurar WinPE", "/set", newGuid, "winpe", "yes");
                await RunBcdeditChecked("configurar recoveryenabled", "/set", newGuid, "recoveryenabled", "No");

                var (verifyCode, verifyOutput) = await RunBcdeditArgs("/enum", newGuid);
                string expectedRamdiskDevice = $"ramdisk=[{part}]{normalizedWimPath}";
                if (verifyCode != 0 || Regex.Matches(verifyOutput, Regex.Escape(expectedRamdiskDevice), RegexOptions.IgnoreCase).Count < 2 ||
                    !verifyOutput.Contains(Path.GetFileName(winloadPath), StringComparison.OrdinalIgnoreCase) ||
                    !Regex.IsMatch(verifyOutput, @"winpe\s+Yes", RegexOptions.IgnoreCase))
                    throw new InvalidOperationException($"A releitura da entrada BCD {newGuid} não confirmou todas as propriedades essenciais: {verifyOutput}");

                if (string.IsNullOrEmpty(normalizedFixedGuid))
                {
                    // Entrada dinâmica: fica visível no menu de boot do Windows.
                    await RunBcdeditChecked("adicionar loader ao menu", "/displayorder", newGuid, "/addlast");

                    // Garante timeout para o menu aparecer e dar tempo de escolher
                    var (toCode, toOut) = await RunBcdeditArgs("/timeout", "10");
                    Log($"> bcdedit /timeout 10 (código {toCode})");
                    if (toCode != 0)
                        Log($"  Aviso: {toOut}");
                }

                if (!skipCleanup && !string.IsNullOrEmpty(description))
                    await CleanupOldRamdiskEntries(cleanDesc, newGuid);

                Log($"BCD: Entrada RAMDisk criada e relida com sucesso. GUID: {newGuid}");
                return newGuid;
            }
            catch (Exception ex)
            {
                if (createdEntry && !string.IsNullOrWhiteSpace(createdGuid))
                {
                    var (deleteCode, deleteOutput) = await RunBcdeditArgs("/delete", createdGuid, "/f");
                    if (deleteCode != 0) Log($"ERRO ao remover entrada parcial {createdGuid}: {deleteOutput}");
                }
                Log($"ERRO BCD ramdisk: {ex.Message}");
                return null;
            }
        }

        // --- BOOT SERVICE (FLAT DEPLOYMENT — SEM RAMDISK) ---

        /// <summary>
        /// Encontra GUIDs de entradas BCD cuja descrição (linha que contém TODAS as substrings)
        /// casa o filtro. Parsing independente de idioma — bcdedit localiza os cabeçalhos
        /// (identifier/Identificador, description/Descrição), então detecta linhas de
        /// identificador pelo GUID standalone de 36 chars no valor.
        /// </summary>
        private static async Task<List<string>> FindBcdGuidsByText(params string[] mustContain)
        {
            // ORACLE PRIMÁRIO: registry (BcdRegistry). Sem processo, sem locale, sem binário.
            // Se a projeção HKLM\BCD00000000 existir, o resultado dela é autoritativo
            // (inclusive quando é VAZIO — significa de fato "não há entradas").
            if (BcdRegistry.IsAvailable())
            {
                var viaRegistry = await BcdRegistry.FindGuidsByTextAsync(mustContain);
                Log($"[BCD] Leitura via registry: {viaRegistry.Count} entrada(s) casando " +
                    $"[{string.Join(" + ", mustContain)}]");
                foreach (var g in viaRegistry) Log($"[BCD]   {g}");
                return viaRegistry;
            }

            // FALLBACK: bcdedit /enum all (só quando a projeção em registry não existe).
            Log("[BCD] Projeção HKLM\\BCD00000000 indisponível — usando bcdedit /enum all (parsing multilíngue).");
            var result = new List<string>();
            try
            {
                var (enumCode, enumOut) = await RunProcessCaptured("bcdedit.exe", "/enum all");
                if (enumCode != 0) return result;

                string? currentGuid = null;
                foreach (var line in enumOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    // Linha de identificador: "<chave> {guid}" — GUID standalone de 36 chars
                    // (device ramdisk=[...],{ramdiskoptions} não casa: o valor não é só o GUID)
                    var guidMatch = Regex.Match(trimmed, @"^\S+\s+(\{[\dA-Fa-f-]{36}\})\s*$");
                    if (guidMatch.Success)
                    {
                        currentGuid = guidMatch.Groups[1].Value;
                        continue;
                    }

                    // Linha de descrição: contém o texto procurado (paths de device contêm
                    // KL_WINPE, nunca "KitLugia")
                    if (currentGuid != null && mustContain.Length > 0 &&
                        mustContain.All(k => trimmed.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Add(currentGuid);
                        currentGuid = null;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Aviso ao enumerar BCD: {ex.Message}");
            }
            return result;
        }

        /// <summary>
        /// Remove entradas BCD do KitLugia WinPE (chamado antes de criar nova para evitar duplicação).
        /// Reconhece qualquer descrição contendo "KitLugia" + "WinPE" (com espaços, underscores, hífens).
        /// Parsing independente de idioma (bcdedit localiza os cabeçalhos).
        /// </summary>
        private static async Task CleanupOldWinpeEntries()
        {
            try
            {
                var guids = await FindBcdGuidsByText("KitLugia", "WinPE");
                int removed = 0;
                foreach (var guid in guids)
                {
                    Log($"Removendo entrada BCD antiga: {guid} (KitLugia WinPE)");
                    await RunBcdeditLogged($"/delete {guid} /f");
                    removed++;
                }
                if (removed > 0) Log($"CleanupOldWinpeEntries: {removed} entradas removidas.");
            }
            catch (Exception ex)
            {
                Log($"Aviso ao limpar entradas BCD antigas: {ex.Message}");
            }
        }

        /// <summary>
        /// Remove entradas BCD ramdisk antigas (mesma descrição ou que apontem para {ramdiskoptions}),
        /// evitando duplicação no menu de boot ao re-rodar o WinbootPage.
        /// Parsing independente de idioma (bcdedit localiza os cabeçalhos).
        /// </summary>
        private static async Task CleanupOldRamdiskEntries(string description, string? preserveGuid = null)
        {
            try
            {
                string cleanDesc = SanitizeDescription(description);
                var (enumCode, enumOut) = await RunProcessCaptured("bcdedit.exe", "/enum all");
                if (enumCode != 0) return;

                int removed = 0;
                var lines = enumOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                string? currentGuid = null;
                string? currentDesc = null;
                bool usesRamdisk = false;

                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    var guidMatch = Regex.Match(trimmed, @"^\S+\s+(\{[\dA-Fa-f-]{36}\})\s*$");
                    if (guidMatch.Success)
                    {
                        // Fecha bloco anterior
                        if (currentGuid != null && !currentGuid.Equals(preserveGuid, StringComparison.OrdinalIgnoreCase) &&
                            ShouldDeleteRamdiskEntry(currentDesc, usesRamdisk, cleanDesc))
                        {
                            Log($"Removendo entrada BCD ramdisk antiga: {currentGuid} ({currentDesc})");
                            await RunBcdeditLogged($"/delete {currentGuid} /f");
                            removed++;
                        }
                        currentGuid = guidMatch.Groups[1].Value;
                        currentDesc = null;
                        usesRamdisk = false;
                        continue;
                    }

                    // Linha de device: contém "ramdisk=" (valor, não localizado)
                    if (trimmed.Contains("ramdisk=", StringComparison.OrdinalIgnoreCase))
                    {
                        usesRamdisk = true;
                    }
                    // Linha de descrição: contém "KitLugia" no valor
                    else if (trimmed.Contains("KitLugia", StringComparison.OrdinalIgnoreCase))
                    {
                        var descParts = trimmed.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                        currentDesc = descParts.Length > 1 ? descParts[1].Trim() : trimmed;
                    }
                }

                // Último bloco
                if (currentGuid != null && !currentGuid.Equals(preserveGuid, StringComparison.OrdinalIgnoreCase) &&
                    ShouldDeleteRamdiskEntry(currentDesc, usesRamdisk, cleanDesc))
                {
                    Log($"Removendo entrada BCD ramdisk antiga: {currentGuid} ({currentDesc})");
                    await RunBcdeditLogged($"/delete {currentGuid} /f");
                    removed++;
                }

                if (removed > 0) Log($"CleanupOldRamdiskEntries: {removed} entradas removidas.");
            }
            catch (Exception ex)
            {
                Log($"Aviso ao limpar entradas BCD ramdisk antigas: {ex.Message}");
            }
        }

        private static bool ShouldDeleteRamdiskEntry(string? desc, bool usesRamdisk, string cleanDesc)
        {
            if (string.IsNullOrEmpty(desc)) return false;
            bool sameDesc = SanitizeDescription(desc) == cleanDesc && !string.IsNullOrEmpty(cleanDesc);
            return !string.IsNullOrEmpty(cleanDesc)
                ? sameDesc && usesRamdisk
                : usesRamdisk && desc.Contains("KitLugia", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Remove TODAS as entradas BCD criadas pelo KitLugia (WinPE, shrink, flat).
        /// Público — usado pelo botão "Limpar BCD" na WinpeToolsPage.
        /// </summary>
        public static async Task<(bool ok, string msg)> CleanupAllBcdEntriesAsync()
        {
            try
            {
                Log("Limpando entradas BCD do KitLugia...");
                await CleanupOldWinpeEntries();
                await CleanupOldRamdiskEntries("");
                Log("Limpeza de entradas BCD concluída.");
                return (true, "Entradas BCD do KitLugia removidas. Se alguma ficar no menu de boot, reinicie o PC para o Boot Manager atualizar.");
            }
            catch (Exception ex)
            {
                Log($"Erro ao limpar entradas BCD: {ex.Message}");
                return (false, $"Erro ao limpar entradas BCD: {ex.Message}");
            }
        }

        public static async Task<string?> CreateLegacyBootSectorEntry(string description, string driveLetter, string binPath)
        {
            Log($"Configurando entradas BCD para Legacy BootSector: {description}...");
            try
            {
                // Remove entradas bootsector antigas do KitLugia (não acumula no menu de boot)
                var oldEntries = await FindBcdGuidsByText("KitLugia", "Linux");
                foreach (var old in oldEntries)
                {
                    Log($"Removendo entrada legacy antiga: {old}");
                    await RunProcessCaptured("bcdedit.exe", $"/delete {old} /f");
                }

                string createResult = await RunBcdeditLogged($"/create /d \"{description}\" /application bootsector");
                var match = Regex.Match(createResult, @"{[a-fA-F0-9-]+}");
                if (!match.Success) return null;

                string newGuid = match.Value;
                string cleanDrive = driveLetter.Replace(":", "");
                await RunBcdeditLogged($"/set {newGuid} device partition={cleanDrive}:");
                await RunBcdeditLogged($"/set {newGuid} path {binPath}");
                await RunBcdeditLogged($"/displayorder {newGuid} /addlast");

                Log("BCD: Configuração Legacy BootSector finalizada.");
                return newGuid;
            }
            catch (Exception ex)
            {
                Log($"ERRO BCD Legacy: {ex.Message}");
                return null;
            }
        }

        public static async Task<string?> CreateLegacyBootEntry(string driveLetter)
        {
            string drive = driveLetter.Replace(":", "");
            string[] legacyPaths = {
                $"{drive}:\\isolinux\\isolinux.bin",
                $"{drive}:\\boot\\isolinux\\isolinux.bin",
                $"{drive}:\\isolinux.bin",
                $"{drive}:\\ldlinux.sys"
            };

            string? found = null;
            foreach (var p in legacyPaths)
            {
                if (File.Exists(p)) { found = p; break; }
            }

            if (found == null)
            {
                Log("Nenhum bootloader Legacy encontrado (isolinux.bin/syslinux).");
                return null;
            }

            string relPath = found.Substring(2);
            return await CreateLegacyBootSectorEntry("KitLugia Linux", driveLetter, relPath);
        }

        // O fluxo UEFI direto está implementado em CreateDirectFirmwareBoot; não usa BCD bootsequence.

        private static string NormalizeBootDriveLetter(string? driveLetter)
        {
            string value = (driveLetter ?? string.Empty).Trim().TrimEnd('\\', '/').TrimEnd(':');
            return value.Length == 1 && char.IsLetter(value[0]) ? value.ToUpperInvariant() : string.Empty;
        }

        private static string? NormalizeBcdFilePath(string? path)
        {
            string value = (path ?? string.Empty).Trim().Replace('/', '\\');
            while (value.Contains("\\\\", StringComparison.Ordinal)) value = value.Replace("\\\\", "\\", StringComparison.Ordinal);
            if (value.Length < 2 || value.Any(c => char.IsControl(c) || c is ':' or '"' or '<' or '>' or '|' or '?' or '*' or ',' or '{' or '}') ||
                value.Split('\\').Any(segment => segment == "..")) return null;
            if (!value.StartsWith('\\')) value = "\\" + value;
            return value;
        }

        private static bool IsWimImage(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 8) return false;
                Span<byte> signature = stackalloc byte[8];
                stream.ReadExactly(signature);
                return signature.SequenceEqual(new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0x00, 0x00, 0x00 });
            }
            catch { return false; }
        }

        private static async Task<(int ExitCode, string Output)> RunBcdeditArgs(params string[] arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "bcdedit.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in arguments) psi.ArgumentList.Add(argument);
            using var process = Process.Start(psi);
            if (process == null) return (-1, "Não foi possível iniciar bcdedit.exe.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            Log($"> bcdedit {string.Join(" ", arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))} (código {process.ExitCode})");
            return (process.ExitCode, output);
        }

        private static async Task<string> RunBcdeditChecked(string operation, params string[] arguments)
        {
            var (code, output) = await RunBcdeditArgs(arguments);
            if (code != 0)
                throw new InvalidOperationException($"Falha ao {operation} (bcdedit exit code {code}): {output}");
            return output;
        }

        private static async Task<string> RunBcdeditLogged(string args)
        {
            var (code, output) = await RunProcessCaptured("bcdedit.exe", args);
            Log($"> bcdedit {args}");
            if (code != 0) Log($"[!] Alerta: Saída erro {code}: {output}");
            return output;
        }

        private static async Task<(int ExitCode, string Output)> RunProcessCaptured(string filename, string args, int timeoutMs = 0)
        {
            var psi = new ProcessStartInfo(filename, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "");

            var outputTask = proc.StandardOutput.ReadToEndAsync();
            var errorTask = proc.StandardError.ReadToEndAsync();
            var readTask = Task.WhenAll(outputTask, errorTask);

            if (timeoutMs > 0)
            {
                if (await Task.WhenAny(readTask, Task.Delay(timeoutMs)).ConfigureAwait(false) != readTask)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    Log($"TIMEOUT: Processo '{filename} {args}' excedeu {timeoutMs}ms e foi encerrado.");
                    return (-1, "TIMEOUT");
                }
            }
            else
            {
                await readTask.ConfigureAwait(false);
            }

            await proc.WaitForExitAsync().ConfigureAwait(false);
            return (proc.ExitCode, await outputTask.ConfigureAwait(false) + await errorTask.ConfigureAwait(false));
        }

        private static string SanitizeDescription(string description)
        {
            if (string.IsNullOrEmpty(description)) return "KitLugia_Entry";

            // Remove aspas e caracteres que quebram bcdedit e echo
            var sb = new System.Text.StringBuilder(description);
            sb.Replace("\"", "");
            sb.Replace("'", "");
            sb.Replace("`", "");
            sb.Replace(";", "");
            sb.Replace("(", "");
            sb.Replace(")", "");
            sb.Replace(" ", "_");
            return sb.ToString().Trim();
        }

        public struct BootFileInfo
        {
            public string WimPath;
            public string SdiPath;
            public string Description;
            public bool IsWim;
            public bool IsEfi;
            public string EfiPath;
            public string SafetyWarning; // Novo: Aviso se o Boot Manager pode bloquear
        }

        public static async Task<BootFileInfo?> DetectBootFile(string driveLetter)
        {
            return await Task.Run(() =>
            {
                string drive = NormalizeBootDriveLetter(driveLetter);
                if (drive.Length != 1) return (BootFileInfo?)null;

                // install.wim/esd é a imagem instalada, não um loader WinPE.
                // Sem sources\\boot.wim, não classificar um Windows source como mídia inicializável.
                if (!File.Exists($"{drive}:\\sources\\boot.wim") &&
                    (File.Exists($"{drive}:\\sources\\install.wim") || File.Exists($"{drive}:\\sources\\install.esd")))
                {
                    Log("ISO contém install.wim/esd, mas não sources\\boot.wim. Não há um loader WinPE válido para criar entrada BCD.");
                    return (BootFileInfo?)null;
                }
                
                // 1. Check for Standard Windows / WinPE
                string[] commonWims = { 
                    $"{drive}:\\sources\\boot.wim",
                    $"{drive}:\\SSTR\\strelec10x64Eng.wim", // Sergei Strelec
                    $"{drive}:\\SSTR\\strelec10x64.wim",
                    $"{drive}:\\SSTR\\strelec8x64.wim"
                };

                foreach (var wim in commonWims)
                {
                    if (File.Exists(wim))
                    {
                        string[] sdiCandidates =
                        {
                            $"{drive}:\\boot\\boot.sdi",
                            $"{drive}:\\SSTR\\boot.sdi",
                            $"{drive}:\\SSTR\\Boot\\boot.sdi",
                            $"{drive}:\\sources\\boot.sdi",
                            $"{drive}:\\boot.sdi"
                        };
                        string sdi = sdiCandidates.FirstOrDefault(File.Exists) ?? string.Empty;

                        return new BootFileInfo
                        {
                            WimPath = wim.Substring(2), // Just the path from root
                            SdiPath = string.IsNullOrEmpty(sdi) ? "" : sdi.Substring(2),
                            Description = wim.Contains("strelec", StringComparison.OrdinalIgnoreCase) ? "Sergei Strelec PE" : "KitLugia Winboot Setup",
                            IsWim = true
                        };
                    }
                }

                // 2. Check for Linux / Generic EFI / GRUB / ISOLINUX
                // Prioridade: Shim (Assinado) -> Grub (Nativo) -> Bootx64 (Genérico)
                string[] efiLoaders = {
                    $"{drive}:\\EFI\\ubuntu\\shimx64.efi",      // Ubuntu/Mint Signed
                    $"{drive}:\\EFI\\fedora\\shimx64.efi",      // Fedora Signed
                    $"{drive}:\\EFI\\debian\\shimx64.efi",      // Debian
                    $"{drive}:\\EFI\\opensuse\\shim.efi",       // OpenSUSE
                    $"{drive}:\\EFI\\CLOVER\\CLOVERX64.EFI",   // Clover
                    $"{drive}:\\EFI\\refind\\refind_x64.efi",   // rEFInd
                    $"{drive}:\\EFI\\BOOT\\grubx64.efi",        // Fallback Grub
                    $"{drive}:\\EFI\\BOOT\\BOOTX64.EFI"         // Generic Fallback
                };

                string[] legacyLoaders = {
                    $"{drive}:\\isolinux\\isolinux.bin",
                    $"{drive}:\\boot\\isolinux\\isolinux.bin",
                    $"{drive}:\\isolinux.bin"
                };
                
                // Generic check for Linux signature files
                string[] linuxSignatures = {
                    $"{drive}:\\casper\\vmlinuz",
                    $"{drive}:\\live\\vmlinuz",
                    $"{drive}:\\vmlinuz"
                };

                foreach (var linux in linuxSignatures)
                {
                    if (File.Exists(linux))
                    {
                        // Found Linux, now find best loader based on mode
                        bool isSystemEfi = IsEfiMode();
                        string? bestLoader = isSystemEfi
                            ? efiLoaders.FirstOrDefault(File.Exists)
                            : legacyLoaders.FirstOrDefault(File.Exists);
                        if (bestLoader == null)
                        {
                            Log($"Linux detectado, mas não há loader {(isSystemEfi ? "EFI" : "Legacy/ISOLINUX")} compatível com o modo de firmware atual.");
                            return (BootFileInfo?)null;
                        }
                        
                        string distro = "Linux (Genérico)";
                        if (File.Exists($"{drive}:\\.disk\\info")) distro = File.ReadAllText($"{drive}:\\.disk\\info");
                        else if (File.Exists($"{drive}:\\etc\\os-release")) distro = "Linux (OS-Release)";
                        else if (File.Exists($"{drive}:\\ubuntu")) distro = "Ubuntu";
                        else if (File.Exists($"{drive}:\\fedora")) distro = "Fedora";

                        return new BootFileInfo
                        {
                            Description = distro.Length > 30 ? distro.Substring(0, 30) : distro,
                            IsEfi = isSystemEfi,
                            IsWim = false,
                            EfiPath = bestLoader.Contains(":") ? bestLoader.Substring(2) : bestLoader,
                            SafetyWarning = "O Kit preservará os arquivos originais do GRUB/Syslinux e iniciará o loader detectado diretamente pelo firmware. A configuração interna ainda pode depender do UUID, label e layout original da mídia."
                        };
                    }
                }

                if (IsEfiMode()) foreach (var efi in efiLoaders)
                {
                    if (File.Exists(efi))
                    {
                        return new BootFileInfo
                        {
                            Description = "Generic EFI Bootloader",
                            IsEfi = true,
                            IsWim = false,
                            EfiPath = efi.Contains(":") ? efi.Substring(2) : efi,
                            SafetyWarning = "Foi encontrado apenas um EFI loader genérico. Isso não identifica a distribuição nem garante compatibilidade da ISO; se a entrada direta falhar, use o menu do firmware (F11/F12)."
                        };
                    }
                }

                if (!IsEfiMode()) foreach (var legacy in legacyLoaders)
                {
                    if (File.Exists(legacy))
                    {
                        return new BootFileInfo
                        {
                            Description = "Generic Legacy Bootloader",
                            IsEfi = false,
                            IsWim = false,
                            EfiPath = legacy.Substring(2),
                            SafetyWarning = "Loader Legacy/ISOLINUX detectado. A inicialização depende do modo BIOS/CSM e do suporte do firmware."
                        };
                    }
                }

                return (BootFileInfo?)null;
            });
        }

        public static async Task<BootFileInfo?> IdentifyIsoType(string isoPath)
        {
            Log($"Identificando conteúdo da ISO: {Path.GetFileName(isoPath)}...");
            return await Task.Run(async () =>
            {
                try
                {
                    // 1. RÁPIDO: 7zip listing (sem montar ISO, ~1-2s)
                    string? sevenZipPath = FindSevenZipPath();
                    if (!string.IsNullOrEmpty(sevenZipPath))
                    {
                        Log("Tentando detecção via 7zip (rápido)...");
                        var (listCode, listOutput) = await RunProcessCaptured(sevenZipPath, $"l \"{isoPath}\"");

                        if (listCode == 0 || listCode == 1)
                        {
                            BootFileInfo? info = AnalyzeSevenZipOutput(listOutput);
                            if (info != null)
                            {
                                Log($"✅ Detecção via 7zip: {info.Value.Description}");
                                return info;
                            }
                        }
                    }

                    // 2. FALLBACK: Montar ISO via PowerShell (mais lento, ~5-10s)
                    Log("7zip não identificou. Tentando montagem da ISO...");
                    var (mountCode, _) = await RunProcessCaptured("powershell.exe", $"-Command \"Mount-DiskImage -ImagePath '{isoPath}' -StorageType ISO -Access ReadOnly\"");

                    if (mountCode == 0)
                    {
                        // Reduzido de 1500ms para 800ms — o delay serve só para o mount estabilizar
                        await Task.Delay(800);

                        var (_, getLetterOutput) = await RunProcessCaptured("powershell.exe", $"-Command \"(Get-DiskImage -ImagePath '{isoPath}' | Get-Volume).DriveLetter\"");
                        string isoDrive = getLetterOutput.Trim().Replace("\r", "").Replace("\n", "");

                        BootFileInfo? info = null;
                        if (!string.IsNullOrEmpty(isoDrive) && isoDrive.Length >= 1)
                        {
                            info = await DetectBootFile(isoDrive);
                            Log($"Detecção via mount: {info?.Description ?? "Tipo Desconhecido"}");
                        }

                        await RunProcessCaptured("powershell.exe", $"-Command \"Dismount-DiskImage -ImagePath '{isoPath}'\"");
                        if (info != null) return info;
                    }
                    else
                    {
                        Log($"⚠️ Mount-DiskImage falhou (exit code {mountCode})");
                    }

                    Log($"❌ Não foi possível identificar a ISO");
                    return null;
                }
                catch (Exception ex)
                {
                    Log($"Erro na identificação: {ex.Message}");
                    return null;
                }
            });
        }

        private static BootFileInfo? AnalyzeSevenZipOutput(string output)
        {
            // Analisar output do 7zip para detectar tipo de ISO
            if (string.IsNullOrEmpty(output)) return null;

            string lower = output.ToLowerInvariant().Replace('\\', '/');

            // Detectar Tiny Core
            if (lower.Contains("corepure64") || lower.Contains("tinycore"))
            {
                return new BootFileInfo
                {
                    Description = "Tiny Core Linux",
                    IsWim = false,
                    IsEfi = true,
                    EfiPath = "EFI/BOOT/BOOTX64.EFI"
                };
            }

            // Detectar Strelec antes das regras genéricas de EFI.
            string[] strelecWims =
            {
                "sstr/strelec10x64eng.wim",
                "sstr/strelec10x64.wim",
                "sstr/strelec8x64.wim"
            };
            string? strelecWim = strelecWims.FirstOrDefault(lower.Contains);
            if (strelecWim != null)
            {
                return new BootFileInfo
                {
                    Description = "Sergei Strelec PE",
                    IsWim = true,
                    WimPath = "\\" + strelecWim.Replace('/', '\\')
                };
            }

            // Detectar Windows somente quando a ISO contém o WinPE de inicialização.
            if (lower.Contains("sources/boot.wim"))
            {
                return new BootFileInfo
                {
                    Description = "Windows ISO",
                    IsWim = true,
                    IsEfi = true,
                    EfiPath = "EFI/MICROSOFT/BOOT/BOOTMGFW.EFI",
                    WimPath = "\\sources\\boot.wim",
                    SdiPath = "\\boot\\boot.sdi"
                };
            }

            // Detectar Clover por assinatura própria; EFI/BOOT é comum em várias distros.
            if (lower.Contains("clover") || lower.Contains("efi/clover/"))
            {
                return new BootFileInfo
                {
                    Description = "Clover Bootloader",
                    IsWim = false,
                    IsEfi = true,
                    EfiPath = lower.Contains("efi/clover/cloverx64.efi") ? "EFI/CLOVER/CLOVERX64.EFI" : "EFI/BOOT/BOOTX64.EFI"
                };
            }

            // Detectar Linux genérico
            if (lower.Contains("isolinux.bin") || lower.Contains("vmlinuz") || lower.Contains("initrd"))
            {
                return new BootFileInfo
                {
                    Description = "Linux ISO",
                    IsWim = false,
                    IsEfi = true,
                    EfiPath = "EFI/BOOT/BOOTX64.EFI"
                };
            }

            // EFI genérico só depois de excluir Windows/WinPE e identificar as assinaturas conhecidas.
            if (lower.Contains("efi/boot/bootx64.efi") || lower.Contains("efi/boot/grubx64.efi") ||
                lower.Contains("efi/ubuntu/shimx64.efi") || lower.Contains("efi/fedora/shimx64.efi") ||
                lower.Contains("efi/debian/shimx64.efi") || lower.Contains("efi/clover/cloverx64.efi") ||
                lower.Contains("efi/refind/refind_x64.efi"))
            {
                string detectedEfiPath = new[]
                {
                    "EFI/ubuntu/shimx64.efi", "EFI/fedora/shimx64.efi", "EFI/debian/shimx64.efi",
                    "EFI/CLOVER/CLOVERX64.EFI", "EFI/refind/refind_x64.efi", "EFI/BOOT/grubx64.efi", "EFI/BOOT/BOOTX64.EFI"
                }.FirstOrDefault(candidate => lower.Contains(candidate.ToLowerInvariant())) ?? "EFI/BOOT/BOOTX64.EFI";
                return new BootFileInfo
                {
                    Description = "Generic EFI Bootloader",
                    IsWim = false,
                    IsEfi = true,
                    EfiPath = detectedEfiPath
                };
            }

            return null;
        }

        public static async Task<BootFileInfo?> ExtractFiles(string isoPath, string targetPath)
        {
            Log($"Extraindo ISO {isoPath} para {targetPath}...");

            return await Task.Run(async () =>
            {
                try
                {
                    // 1. Procurar 7z.exe em múltiplos locais
                    string? sevenZipPath = FindSevenZipPath();
                    
                    if (!string.IsNullOrEmpty(sevenZipPath))
                    {
                        Log($"7-Zip encontrado: {sevenZipPath}");
                        Log("Iniciando extração via 7-Zip...");
                        string args = $"x \"{isoPath}\" -o{targetPath} -y";
                        
                        var (extCode, extOut) = await RunProcessCaptured(sevenZipPath, args, timeoutMs: 300_000);
                        
                        // 7-Zip return codes: 0 = No error, 1 = Warning (non-fatal errors)
                        if (extCode == 0 || extCode == 1)
                        {
                            Log("Extração via 7-Zip concluída.");
                            return await DetectBootFile(targetPath);
                        }

                        Log($"7-Zip falhou (código {extCode}). Detalhes:");
                        foreach (var line in extOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            Log($"  7z> {line.Trim()}");
                    }
                    else
                    {
                        Log("7-Zip não encontrado em nenhum caminho. Tentando fallback...");
                    }

                    // 2. FALLBACK: montar ISO via PowerShell e copiar com robocopy
                    Log("Tentando fallback: Mount-DiskImage + robocopy...");
                    return await ExtractViaMountAndRobocopy(isoPath, targetPath);
                }
                catch (Exception ex)
                {
                    Log($"Falha na extração: {ex.Message}");
                    return null;
                }
            });
        }

        private static string? FindSevenZipPath()
        {
            // 1. Bundled 7z.exe (copiado pelo .csproj para o output/publish)
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string bundled = Path.Combine(baseDir, "Resources", "App", "7Zip", "7z.exe");
            if (File.Exists(bundled))
                return Path.GetFullPath(bundled);

            // 2. Mesmo diretório do assembly em execução (caso BaseDirectory seja diferente)
            string? asmDir = Path.GetDirectoryName(typeof(WinbootManager).Assembly.Location);
            if (asmDir != null)
            {
                string asmPath = Path.Combine(asmDir, "Resources", "App", "7Zip", "7z.exe");
                if (File.Exists(asmPath))
                    return Path.GetFullPath(asmPath);
            }

            // 3. 7-Zip instalado no sistema
            string[] systemPaths =
            {
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe",
            };
            foreach (var path in systemPaths)
            {
                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        private static async Task<BootFileInfo?> ExtractViaMountAndRobocopy(string isoPath, string targetPath)
        {
            bool wasMounted = false;
            try
            {
                string mountResult = await MountIso(isoPath);
                if (string.IsNullOrEmpty(mountResult))
                {
                    Log("Falha ao montar ISO via PowerShell.");
                    Log("Verifique: ISO corrompida? Permissão de administrador?");
                    return null;
                }

                wasMounted = true;
                string isoDrive = mountResult;
                Log($"ISO montada em {isoDrive}");

                // Criar diretório destino se não existir
                Directory.CreateDirectory(targetPath);

                // Usar robocopy para copiar tudo
                Log($"Copiando arquivos via robocopy de {isoDrive} para {targetPath}...");
                var (rc, ro) = await RunProcessCaptured("robocopy.exe",
                    $"\"{isoDrive}\" \"{targetPath}\" /E /R:2 /W:3 /NP /NDL /NFL",
                    timeoutMs: 300_000);

                // robocopy exit codes: 0-7 = success (files copied), 8+ = error
                if (rc >= 8)
                {
                    Log($"robocopy falhou (código {rc}):");
                    foreach (var line in ro.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        Log($"  robocopy> {line.Trim()}");

                    // Tentar xcopy como último recurso
                    Log("Tentando fallback final: xcopy...");
                    var (xc, xo) = await RunProcessCaptured("xcopy.exe",
                        $"\"{isoDrive}\" \"{targetPath}\" /E /I /H /Y",
                        timeoutMs: 300_000);
                    if (xc != 0)
                    {
                        Log($"xcopy falhou (código {xc}):");
                        foreach (var line in xo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            Log($"  xcopy> {line.Trim()}");
                        return null;
                    }
                }
                else
                {
                    Log($"robocopy concluído (código {rc}): arquivos copiados com sucesso.");
                }

                Log("Cópia via robocopy/xcopy concluída.");
                return await DetectBootFile(targetPath);
            }
            catch (Exception ex)
            {
                Log($"Falha no fallback de extração: {ex.Message}");
                return null;
            }
            finally
            {
                if (wasMounted)
                {
                    await DismountIso(isoPath);
                    Log("ISO desmontada.");
                }
            }
        }

        public static async Task<bool> ApplyCustomizations(string winbootDrive, bool bypassRequirements, bool localAccount, bool disablePrivacy, bool injectKit, bool autoCleanup, string? customXmlPath, string? userName, string? password, bool fullAuto, uint targetDisk, uint targetPartition, string? injectedFilesPath = null, bool safeMode = false, Func<string, Task<bool>>? downloadConfirmationCallback = null, string detectedLanguage = "pt-BR", string timeZone = "E. South America Standard Time",
            bool disableDefender = false, bool autoLogon = true, bool remoteDesktop = false, bool showAllEditions = false, bool disableBitlocker = true, bool disableHibernate = false, bool disableCopilot = true, bool removeEdge = false, bool removeCortana = true, bool removeOneDrive = false, bool disableSpotlight = true, bool disableNews = true, bool disableChat = true,
            bool disableAutoUpdate = false, bool disableDeliveryOpt = true, bool delayUpdates = false, bool longPaths = true, bool disableLocation = true, bool disableActivity = true, bool disableAdID = true, bool disableErrorReporting = true, bool disableInkWorkspace = false,
            bool disableSmartScreen = false, bool disableDefenderSandbox = false, bool disableUAC = false, bool hideEula = true, bool hideOEM = true, bool hideWireless = true, bool hideOnlineAccount = true, bool protectYourPC = true, string computerName = "",
            bool removeXbox = true, bool removeMaps = true, bool removeMail = true, bool removeWeather = true, bool removeSports = true, bool removeMoney = true, bool removePeople = true, bool removeSkype = true, bool removeGroove = true, bool removeMovies = true, bool removeFeedback = true, bool removeGetStarted = true, bool remove3DViewer = true, bool removePaint3D = true)
        {
            var modeText = safeMode ? "MODO SEGURO (Sem strings de texto - 100% universal)" : "PADRÃO";
            Log($"Aplicando customizações na unidade {winbootDrive} (Modo: {modeText})...");

            return await Task.Run(async () =>
            {
                try
                {
                    // 0. Gravar Alvo (Legacy)

                    // 1. Unattend.xml
                    string targetXml = Path.Combine(winbootDrive, "autounattend.xml");
                    
                    // Verificar se é ISO do KitLugia (preservar autounattend.xml existente)
                    bool isKitLugiaIso = File.Exists(Path.Combine(winbootDrive, ".kitlugia"));
                    
                    if (isKitLugiaIso && File.Exists(targetXml))
                    {
                        Log("ISO do KitLugia detectada. Preservando autounattend.xml existente mas patchando idioma/usuário.");
                        string xmlContent = File.ReadAllText(targetXml);
                        string patchedXml = PatchUnattendXml(xmlContent, userName ?? "", password, detectedLanguage);
                        File.WriteAllText(targetXml, patchedXml, Encoding.UTF8);
                        Log($"Autounattend.xml patchado: idioma={detectedLanguage} usuário={userName}");
                    }
                    else if (!string.IsNullOrEmpty(customXmlPath) && File.Exists(customXmlPath))
                    {
                        Log($"Custom XML detectado: {customXmlPath} — patchando idioma/usuário.");
                        string xmlContent = File.ReadAllText(customXmlPath);
                        string patchedXml = PatchUnattendXml(xmlContent, userName ?? "", password, detectedLanguage);
                        File.WriteAllText(targetXml, patchedXml, Encoding.UTF8);
                        Log($"Arquivo Unattend customizado importado/patchado: idioma={detectedLanguage} usuário={userName}");
                    }
                    else
                    {

                        // Isso garante XML válido, validado e mais fácil de manter
                        GenerateAutounattendXml(targetXml, 
                            bypassRequirements: bypassRequirements, 
                            localAccount: localAccount, 
                            disablePrivacy: disablePrivacy, 
                            userName: userName, 
                            password: password, 
                            fullAuto: fullAuto, 
                            language: detectedLanguage, 
                            timeZone: timeZone,
                            disableDefender: disableDefender,
                            autoLogon: autoLogon,
                            remoteDesktop: remoteDesktop,
                            commands: null,
                            showAllEditions: showAllEditions,
                            disableBitlocker: disableBitlocker,
                            disableHibernate: disableHibernate,
                            disableCopilot: disableCopilot,
                            removeEdge: removeEdge,
                            removeCortana: removeCortana,
                            removeOneDrive: removeOneDrive,
                            disableSpotlight: disableSpotlight,
                            disableNews: disableNews,
                            disableChat: disableChat,
                            disableAutoUpdate: disableAutoUpdate,
                            disableDeliveryOpt: disableDeliveryOpt,
                            delayUpdates: delayUpdates,
                            longPaths: longPaths,
                            disableLocation: disableLocation,
                            disableActivity: disableActivity,
                            disableAdID: disableAdID,
                            disableErrorReporting: disableErrorReporting,
                            disableInkWorkspace: disableInkWorkspace,
                            disableSmartScreen: disableSmartScreen,
                            disableDefenderSandbox: disableDefenderSandbox,
                            disableUAC: disableUAC,
                            hideEula: hideEula,
                            hideOEM: hideOEM,
                            hideWireless: hideWireless,
                            hideOnlineAccount: hideOnlineAccount,
                            protectYourPC: protectYourPC,
                            computerName: computerName,
                            removeXbox: removeXbox,
                            removeMaps: removeMaps,
                            removeMail: removeMail,
                            removeWeather: removeWeather,
                            removeSports: removeSports,
                            removeMoney: removeMoney,
                            removePeople: removePeople,
                            removeSkype: removeSkype,
                            removeGroove: removeGroove,
                            removeMovies: removeMovies,
                            removeFeedback: removeFeedback,
                            removeGetStarted: removeGetStarted,
                            remove3DViewer: remove3DViewer,
                            removePaint3D: removePaint3D);
                        
                        Log($"Arquivo autounattend.xml gerado via Ookii.AnswerFile (Idioma: {detectedLanguage}).");
                    }


                    // 2. Injeção de Arquivos (KitLugia + Scripts)
                    string setupDir = Path.Combine(winbootDrive, "_KitLugiaSetup");
                    Directory.CreateDirectory(setupDir);

                    // E2B METHODOLOGY: Se for um perfil E2B, precisamos da estrutura \_ISO\E2B para o FiraDisk
                    string e2bBaseDir = Path.Combine(winbootDrive, "_ISO", "E2B");
                    string firaDiskDir = Path.Combine(e2bBaseDir, "FIRADISK");
                    
                    
                    // Estrutura para Injeção de Arquivos do Usuário
                    if (!string.IsNullOrEmpty(injectedFilesPath) && Directory.Exists(injectedFilesPath))
                    {
                        Log($"Preparando injeção de arquivos de: {injectedFilesPath}");
                        string injectedTarget = Path.Combine(setupDir, "Injected");
                        Directory.CreateDirectory(injectedTarget);
                        CopyDirectory(injectedFilesPath, injectedTarget);
                    }
                    
                    Log("Preparando estrutura de compatibilidade Easy2Boot (_ISO/E2B)...");
                    Directory.CreateDirectory(firaDiskDir);

                    // PATH PORTABILIDADE: Sempre usar a pasta local do App
                    string goodiesPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "BootGoodies");
                    
                    if (!Directory.Exists(goodiesPath))
                    {
                        // Fallback apenas para debug/dev se não foi compilado ainda
                        string projectRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
                        goodiesPath = Path.Combine(projectRoot, "KitLugia.Core", "Resources", "BootGoodies");
                    }

                    if (Directory.Exists(Path.Combine(goodiesPath, "E2B_FiraDisk")))
                    {
                        Log("Copiando ferramentas FiraDisk/E2B para a partição...");
                        CopyDirectory(Path.Combine(goodiesPath, "E2B_FiraDisk"), firaDiskDir);
                    }

                    if (injectKit || autoCleanup)
                    {
                        if (injectKit)
                        {
                            Log("Injetando arquivos do KitLugia para auto-instalação...");
                            string appSource = AppDomain.CurrentDomain.BaseDirectory;
                            CopyDirectory(appSource, Path.Combine(setupDir, "App"));
                        }


                        string dotnetRuntimeSource = Path.Combine(goodiesPath, "dotnet-runtime.exe");

                        if (!File.Exists(dotnetRuntimeSource))
                        {
                            Log("Instalador offline do .NET Runtime não encontrado.");
                            Log("O KitLugia pode baixar automaticamente o .NET Desktop Runtime 8.0 (~50MB) para instalação offline.");

                            // Pergunta ao usuário se deseja baixar (se callback fornecido)
                            bool shouldDownload = true;
                            if (downloadConfirmationCallback != null)
                            {
                                try
                                {
                                    shouldDownload = await downloadConfirmationCallback(
                                        "O instalador do .NET Desktop Runtime 8.0 não foi encontrado localmente.\n\n" +
                                        "Deseja baixar automaticamente (~50MB)?\n\n" +
                                        "- Sim: Baixa automaticamente e salva para uso futuro\n" +
                                        "- Não: O Winboot tentará instalar via winget na primeira inicialização (requer internet)"
                                    );
                                }
                                catch (Exception ex)
                                {
                                    Log($"⚠️ Erro ao obter confirmação de download: {ex.Message}");
                                    Log("Baixando automaticamente...");
                                }
                            }
                            else
                            {
                                Log("Callback não fornecido. Baixando automaticamente...");
                            }

                            if (shouldDownload)
                            {
                                Log("Iniciando download automático...");
                                try
                                {
                                    // URL direto do Microsoft CDN para .NET Desktop Runtime 8.0.15 x64 (LTS)
                                    string dotnetUrl = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0.15/windowsdesktop-runtime-8.0.15-win-x64.exe";
                                    string tempDownloadPath = Path.Combine(Path.GetTempPath(), "windowsdesktop-runtime-8.0.15-win-x64.exe");

                                    Log($"Baixando .NET Runtime de: {dotnetUrl}");
                                    Log("Isso pode levar alguns minutos (tamanho aproximado: 50MB)...");

                                    using (var http = new System.Net.Http.HttpClient())
                                    using (var response = await http.GetAsync(dotnetUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
                                    using (var inStream = await response.Content.ReadAsStreamAsync())
                                    using (var outStream = new FileStream(tempDownloadPath, FileMode.Create, FileAccess.Write))
                                    {
                                        response.EnsureSuccessStatusCode();
                                        await inStream.CopyToAsync(outStream);
                                    }

                                    // Copia para Resources para uso futuro
                                    File.Copy(tempDownloadPath, dotnetRuntimeSource, true);
                                    Log("✅ .NET Runtime baixado com sucesso e salvo em Resources!");

                                    // Limpa arquivo temporário
                                    try { File.Delete(tempDownloadPath); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                                }
                                catch (Exception ex)
                                {
                                    Log($"⚠️ Falha ao baixar .NET Runtime automaticamente: {ex.Message}");
                                    Log("O Winboot prosseguirá normalmente e tentará instalar via winget na primeira inicialização (requer internet).");
                                }
                            }
                            else
                            {
                                Log("Download cancelado pelo usuário.");
                                Log("O Winboot prosseguirá normalmente e tentará instalar via winget na primeira inicialização (requer internet).");
                            }
                        }
                        else
                        {
                            Log("✅ Instalador offline do .NET Runtime encontrado localmente.");
                        }

                        // Copiar instalador offline do .NET Runtime para a partição Winboot
                        if (File.Exists(dotnetRuntimeSource))
                        {
                            Log("Copiando instalador offline do .NET Runtime 8.0 para a partição Winboot...");
                            File.Copy(dotnetRuntimeSource, Path.Combine(setupDir, "dotnet-runtime.exe"), true);
                        }
                        else
                        {
                            Log("AVISO: Instalador offline do .NET Runtime não disponível. O Winboot tentará instalar via winget (requer internet).");
                        }

                        if (autoCleanup)
                        {
                            Log("Gerando script de auto-limpeza (Cleanup)...");
                            // Script de limpeza PERSISTENTE (Tenta até conseguir)
                            string cleanupBat = "@echo off\n" +
                                              "echo Buscando unidade LugiaBoot para limpeza...\n" +
                                              ":search\n" +
                                              "set TARGET_DRIVE=\n" +
                                              "for %%i in (C D E F G H I J K L M N O P Q R S T U V W X Y Z) do (\n" +
                                              "  if exist \"%%i:\\_KitLugiaSetup\\first_logon.bat\" set TARGET_DRIVE=%%i\n" +
                                              ")\n" +
                                              "if \"%TARGET_DRIVE%\"==\"\" (\n" +
                                              "  echo Unidade nao encontrada ou ja removida.\n" +
                                              "  exit\n" +
                                              ")\n" +
                                              "echo Unidade detectada: %TARGET_DRIVE%. Tentando remover...\n" +
                                              ":retry\n" +
                                              "(echo select volume %TARGET_DRIVE%\n" +
                                              " echo delete partition override\n" +
                                              " echo select volume c\n" +
                                              " echo extend\n" +
                                              " echo exit) > %temp%\\dp_clean.txt\n" +
                                              "diskpart /s %temp%\\dp_clean.txt > nul 2>&1\n" +
                                              "if exist \"%TARGET_DRIVE%:\\_KitLugiaSetup\\first_logon.bat\" (\n" +
                                              "  echo Falha ao remover (particao em uso). Tentando novamente em 10s...\n" +
                                              "  timeout /t 10 > nul\n" +
                                              "  goto retry\n" +
                                              ")\n" +
                                              "echo Sucesso! Particao removida e espaco restaurado.\n" +
                                          "echo Removendo atalhos de instalacao...\n" +
                                          "if exist \"%userprofile%\\Desktop\\Restaurar_Espaco_Lugia.lnk\" del /f /q \"%userprofile%\\Desktop\\Restaurar_Espaco_Lugia.lnk\"\n" +
                                          "echo Removendo entrada de boot (BCD)...\n" +
                                          "powershell -NoProfile -ExecutionPolicy Bypass -Command \"bcdedit /enum all | Out-String -Stream | ForEach-Object { $l=$_.Trim(); if ($l -match '^\\S+\\s+(\\{[\\dA-Fa-f-]{36}\\})\\s*$') { $g=$matches[1] }; if ($g -and $l -match 'KitLugia' -and $l -match 'Winboot') { bcdedit /delete $g /f > $null 2>&1; $g=$null } }\"\n" +
                                          "schtasks /delete /tn \"KitLugiaCleanup\" /f > nul 2>&1\n" +
                                          "echo Limpeza concluida. A pasta " + KitLugiaInstallPath + " foi mantida conforme solicitado.\n" +
                                          "timeout /t 3 > nul\n" +
                                          "exit";
                            File.WriteAllText(Path.Combine(setupDir, "cleanup.bat"), cleanupBat);
                            
                            // Arquivo de aviso para o usuário não deletar na tela de formatação
                            File.WriteAllText(Path.Combine(winbootDrive, "!!!_NAO_DELETER_ESTA_PARTICAO_!!!.txt"), "ESTA PARTICAO CONTEM OS ARQUIVOS DE INSTALACAO DO WINDOWS. SE VOCE DELETER ELA, A INSTALACAO VAI FALHAR!");
                        }


                        // 2.1. Script de Primeiro Logon que orquestra tudo
                        StringBuilder sb = new StringBuilder();
                        // Nome do executavel do APP dentro da pasta de instalacao
                        // (o app e' copiado inteiro, entao mantem o nome do arquivo).
                        string appExeFileName = "";
                        try
                        {
                            string appExePath = AppPaths.GetAppExePathForRegistration();
                            if (!string.IsNullOrEmpty(appExePath))
                                appExeFileName = Path.GetFileName(appExePath);
                        }
                        catch { }
                        if (string.IsNullOrWhiteSpace(appExeFileName))
                            appExeFileName = AppPaths.AppExeFileName;
                        sb.AppendLine("@echo off");
                        sb.AppendLine("TITLE KitLugia - Finalizando Configuracao");
                        sb.AppendLine("color 0E");
                        sb.AppendLine("echo =========================================");
                        sb.AppendLine("echo   KITLUGIA AUTOMATION - NAO FECHE ESTA JANELA");
                        sb.AppendLine("echo =========================================");
                        sb.AppendLine("echo Aplicando ajustes finais no sistema...");

                        // Verificar e instalar .NET Desktop Runtime 8.0 se necessário (usando instalador offline)
                        sb.AppendLine("echo Verificando requisitos de sistema (.NET 8)...");
                        sb.AppendLine("reg query \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\" /s | findstr \".NET Desktop Runtime 8\" > nul 2>&1");
                        sb.AppendLine("if errorlevel 1 (");
                        sb.AppendLine("  echo .NET Desktop Runtime 8.0 nao encontrado. Instalando...");
                        sb.AppendLine("  if exist \"%~dp0dotnet-runtime.exe\" (");
                        sb.AppendLine("    echo Executando instalador offline, isso pode levar alguns minutos...");
                        sb.AppendLine("    \"%~dp0dotnet-runtime.exe\" /install /quiet /norestart");
                        sb.AppendLine("    echo .NET Desktop Runtime 8.0 instalado com sucesso.");
                        sb.AppendLine("  ) else (");
                        sb.AppendLine("    echo AVISO: Instalador offline nao encontrado. Tentando via winget...");
                        sb.AppendLine("    winget install Microsoft.DotNet.DesktopRuntime.8 --silent --accept-package-agreements --accept-source-agreements");
                        sb.AppendLine("  )");
                        sb.AppendLine(") else (");
                        sb.AppendLine("  echo .NET Desktop Runtime 8.0 ja esta instalado.");
                        sb.AppendLine(")");

                        sb.AppendLine("timeout /t 5 > nul");
                        
                        if (injectKit)
                        {
                            sb.AppendLine("echo Instalando KitLugia (Robocopy Mode)...");
                            sb.AppendLine($"if not exist \"{KitLugiaInstallPath}\" mkdir \"{KitLugiaInstallPath}\"");
                            sb.AppendLine($"robocopy \"%~dp0App\" \"{KitLugiaInstallPath}\" /E /R:3 /W:5 /MT /NP");
                            
                            // Copiar o script de limpeza para o C: para execução persistente e segura
                            if (autoCleanup)
                            {
                                sb.AppendLine($"copy /Y \"%~dp0cleanup.bat\" \"{KitLugiaInstallPath}\\cleanup.bat\"");
                            }

                            // Criar Atalhos no Desktop via PowerShell
                            sb.AppendLine("echo Criando atalhos na Area de Trabalho...");
                            string psLaunch = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Desktop')+'\\KitLugia.lnk');$s.TargetPath='{KitLugiaInstallPath}\\{appExeFileName}';$s.WorkingDirectory='{KitLugiaInstallPath}';$s.Save()";
                            sb.AppendLine($"powershell -NoProfile -Command \"{psLaunch}\"");
                        }

                        // Mover arquivos injetados para o Desktop Público
                        sb.AppendLine("if exist \"%~dp0Injected\" (");
                        sb.AppendLine("  echo Movendo arquivos injetados para Area de Trabalho Publica...");
                        sb.AppendLine("  if not exist \"C:\\Users\\Public\\Desktop\\Injected_Files\" mkdir \"C:\\Users\\Public\\Desktop\\Injected_Files\"");
                        sb.AppendLine("  robocopy \"%~dp0Injected\" \"C:\\Users\\Public\\Desktop\\Injected_Files\" /E /R:3 /W:5 /MT /NP");
                        sb.AppendLine(")");
                        
                        if (autoCleanup)
                        {
                            // Atalho para Cleanup Manual se falhar o automático
                            string psCleanup = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Desktop')+'\\Restaurar_Espaco_Lugia.lnk');$s.TargetPath='{KitLugiaInstallPath}\\cleanup.bat';$s.IconLocation='C:\\Windows\\System32\\shell32.dll,238';$s.Save()";
                            sb.AppendLine($"powershell -NoProfile -Command \"{psCleanup}\"");

                            sb.AppendLine("echo Iniciando limpeza automatica (Modo Persistente)...");
                            // Tenta limpar na hora via o script local no C:
                            sb.AppendLine($"start /min \"\" cmd /c \"call {KitLugiaInstallPath}\\cleanup.bat\"");
                            
                            // Agendar tarefa persistente de limpeza (SYSTEM) para o Logon
                            // Roda o script que está no C:, que não será deletado
                            sb.AppendLine("echo Agendando limpeza persistente no proximo logon...");
                            sb.AppendLine($"schtasks /create /tn \"KitLugiaCleanup\" /tr \"cmd /c \\\"{KitLugiaInstallPath}\\cleanup.bat\\\"\" /sc onlogon /rl highest /f");
                        }
                        
                        if (injectKit)
                        {
                            sb.AppendLine("echo Abrindo KitLugia...");
                            sb.AppendLine($"start \"\" \"{KitLugiaInstallPath}\\{appExeFileName}\"");
                        }

                        sb.AppendLine("echo Concluido! Esta janela fechara em instantes.");
                        sb.AppendLine("timeout /t 5 > nul");
                        sb.AppendLine("exit");
                        File.WriteAllText(Path.Combine(setupDir, "first_logon.bat"), sb.ToString());
                    }

                    // 3. Bypass via Registro (para WinPE)
                    if (bypassRequirements)
                    {
                        // Reforço de confiabilidade: Injeção direta no registro via WinPE (bypass.reg)
                        // Isso garante o bypass mesmo se o XML falhar em ser lido pelo Setup
                        string regContent = "Windows Registry Editor Version 5.00\r\n\r\n" +
                                          "[HKEY_LOCAL_MACHINE\\SYSTEM\\Setup\\LabConfig]\r\n" +
                                          "\"BypassTPMCheck\"=dword:00000001\r\n" +
                                          "\"BypassSecureBootCheck\"=dword:00000001\r\n" +
                                          "\"BypassRAMCheck\"=dword:00000001\r\n" +
                                          "\"BypassCPUCheck\"=dword:00000001\r\n" +
                                          "\"BypassStorageCheck\"=dword:00000001\r\n" +
                                          "\"BypassDiskCheck\"=dword:00000001\r\n" +
                                          "\"BypassNRO\"=dword:00000001\r\n";
                        File.WriteAllText(Path.Combine(winbootDrive, "bypass.reg"), regContent, Encoding.UTF8);
                        
                        // Script de auxílio para execução manual se precisarem shif+f10
                        string manualBypass = "@echo off\r\nregedit /s X:\\bypass.reg\r\nexit";
                        File.WriteAllText(Path.Combine(winbootDrive, "fix_tpm.bat"), manualBypass);

                        // --- BypassNRO.cmd (Win11 25H2 build 26200.8737+ / Jul 2026) ---
                        // A Microsoft removeu o BypassNRO.cmd ORIGINAL do OS a partir do build 26200.5516 (Mar 2025).
                        // Porém, em releases STABLE 25H2 (build 26200.x, incluindo 26200.8737), este arquivo
                        // AINDA é detectado se estiver presente. Recriamos ele em C:\Windows\System32\ para que
                        // o comando "oobe\bypassnro" (Shift+F10) funcione — o cmd.exe está em \System32\oobe\
                        // e resolve "..\bypassnro" = C:\Windows\System32\bypassnro.cmd.
                        //
                        // NOTA: Em 25H2, o método MAIS CONFIÁVEL é "start ms-cxh:localonly" (não requer reboot).
                        // Este comando abre diretamente o diálogo de criação de conta local. Criamos também
                        // o script OobeLocalOnly.cmd para esta alternativa.
                        string oemSystem32 = Path.Combine(winbootDrive, "sources", "$OEM$", "$$", "System32");
                        Directory.CreateDirectory(oemSystem32);
                        File.WriteAllText(Path.Combine(oemSystem32, "BypassNRO.cmd"),
                            "@echo off\r\n" +
                            "reg add HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\OOBE /v BypassNRO /t REG_DWORD /d 1 /f\r\n" +
                            "shutdown /r /t 0\r\n", Encoding.UTF8);
                        Logger.Log("✅ BypassNRO.cmd recriado em $OEM$\\$$\\System32\\ para Win11 25H2+");

                        // --- OobeLocalOnly.cmd (Win11 25H2+): Método ms-cxh:localonly ---
                        // A partir do 25H2, o método preferido é "start ms-cxh:localonly" que abre o diálogo
                        // de criação de conta local sem necessidade de reboot. Funciona em builds 26120+.
                        // NOTA: Só foi removido no Insider build 26220.6772+ (Out 2025). No stable 26200.x funciona.
                        File.WriteAllText(Path.Combine(oemSystem32, "OobeLocalOnly.cmd"),
                            "@echo off\r\n" +
                            "echo ============================================================\r\n" +
                            "echo  Metodo alternativo para pular conta Microsoft no OOBE\r\n" +
                            "echo ============================================================\r\n" +
                            "echo.\r\n" +
                            "echo  Opcao 1 - Criar conta local diretamente (recomendado):\r\n" +
                            "start ms-cxh:localonly\r\n" +
                            "echo.\r\n" +
                            "echo  Se a opcao 1 nao funcionar, execute manualmente:\r\n" +
                            "echo    reg add HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\OOBE /v BypassNRO /t REG_DWORD /d 1 /f\r\n" +
                            "echo    shutdown /r /t 0\r\n" +
                            "echo.\r\n" +
                            "echo  Metodo enterprise (suportado oficialmente):\r\n" +
                            "echo    Use unattend.xml com HideOnlineAccountScreens=true\r\n" +
                            "echo ============================================================\r\n" +
                            "pause\r\n", Encoding.UTF8);
                        Logger.Log("✅ OobeLocalOnly.cmd criado em $OEM$\\$$\\System32\\ para Win11 25H2+");
                    }

                    // 4. Atalho de Restauração na Área de Trabalho (via $OEM$)
                    if (autoCleanup)
                    {
                         try
                         {
                             // Estrutura: sources/$OEM$/$1/Users/Public/Desktop/
                             string oemPath = Path.Combine(winbootDrive, "sources", "$OEM$", "$1", "Users", "Public", "Desktop");
                             Directory.CreateDirectory(oemPath);
                             
                             string restoreBatContent = "@echo off\r\n" +
                                                       "echo ====================================================\r\n" +
                                                       "echo    RESTAURACAO DE ESPACO - KITLUGIA\r\n" +
                                                       "echo ====================================================\r\n" +
                                                       "echo.\r\n" +
                                                       "echo Este script irá remover a partição de instalação do Windows (8GB)\r\n" +
                                                       "echo e devolver o espaço para o seu Disco Local (C:).\r\n" +
                                                       "echo.\r\n" +
                                                       "pause\r\n" +
                                                       "echo Buscando unidade LugiaBoot...\r\n" +
                                                       "set TARGET_DRIVE=\r\n" +
                                                       "for %%i in (C D E F G H I J K L M N O P Q R S T U V W X Y Z) do (\r\n" +
                                                       "  if exist \"%%i:\\_KitLugiaSetup\\first_logon.bat\" set TARGET_DRIVE=%%i\r\n" +
                                                       ")\r\n" +
                                                       "if \"%TARGET_DRIVE%\"==\"\" (\r\n" +
                                                       "  echo ERRO: Partição de instalação não encontrada!\r\n" +
                                                       "  pause\r\n" +
                                                       "  exit\r\n" +
                                                       ")\r\n" +
                                                       "echo Unidade encontrada: %TARGET_DRIVE%\r\n" +
                                                       "(echo select volume %TARGET_DRIVE%\r\n" +
                                                       " echo delete partition override\r\n" +
                                                       " echo select volume c\r\n" +
                                                       " echo extend\r\n" +
                                                       " echo exit) > %temp%\\dp_restore.txt\r\n" +
                                                       "diskpart /s %temp%\\dp_restore.txt\r\n" +
                                                       "echo.\r\n" +
                                                       "echo Sucesso! Espaço restaurado.\r\n" +
                                                       "pause\r\n" +
                                                       "del \"%~f0\""; // Deleta o próprio script após sucesso

                             File.WriteAllText(Path.Combine(oemPath, "Restaurar_Espaco_Lugia.bat"), restoreBatContent, Encoding.GetEncoding(850));
                             Log("Atalho de restauração criado em $OEM$ (Desktop Público).");
                         }
                         catch (Exception ex)
                         {
                             Log($"Aviso: Falha ao criar atalho OEM: {ex.Message}");
                         }
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    Log($"ERRO ao aplicar customizações: {ex.Message}");
                    return false;
                }
            });
        }

        // Implementação antiga preservada apenas para referência; o fluxo atual nunca modifica grub.cfg/syslinux.cfg automaticamente.
        private static async Task<bool> PatchLinuxConfigLegacy(string driveLetter)
        {
            Log("Iniciando varredura e patch de configurações Linux (Turbo Boot)...");
            return await Task.Run(() =>
            {
                try
                {
                    int patchedCount = 0;
                    string drive = driveLetter.Replace(":", "");
                    
                    // 1. GRUB.CFG Patching
                    // Procura em locais comuns: /boot/grub/, /EFI/BOOT/, /EFI/ubuntu/, /
                    // (enumeração resiliente: não aborta na 1ª pasta protegida)
                    var grubFiles = Directory.GetFiles($"{drive}:\\", "grub.cfg", new System.IO.EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = System.IO.FileAttributes.ReparsePoint
                    });
                    
                    foreach (var grub in grubFiles)
                    {
                        try
                        {
                        // Limpar atributo somente leitura se existir
                        File.SetAttributes(grub, FileAttributes.Normal);
                        
                        string content = File.ReadAllText(grub);
                        bool changed = false;

                        // Padrão 1: search --fs-uuid ... -> search --label KITLUGIA
                        // Isso faz o GRUB procurar pela etiqueta da partição em vez do UUID da ISO original
                        if (Regex.IsMatch(content, @"search\s+--no-floppy\s+--fs-uuid\s+--set=root\s+[a-fA-F0-9-]+"))
                        {
                            Log($"Patching UUID search in {grub}...");
                            content = Regex.Replace(content, @"search\s+--no-floppy\s+--fs-uuid\s+--set=root\s+[a-fA-F0-9-]+", 
                                $"search --no-floppy --set=root --label {WINBOOT_LABEL}");
                            changed = true;
                        }
                        else if (content.Contains("--fs-uuid"))
                        {
                             Log($"Patching generic UUID search in {grub}...");
                             content = Regex.Replace(content, @"--fs-uuid\s+[a-fA-F0-9-]{10,}", $"--label {WINBOOT_LABEL}");
                             changed = true;
                        }

                        // Padrão 2: cdrom-detect (Debian/Kali)
                        // Tenta forçar a montagem da nossa partição
                        if (content.Contains("cdrom-detect/try-usb=true")) 
                        {
                            // Já tem, não faz nada
                        }
                        else if (content.Contains("vmlinuz"))
                        {
                            // Adiciona parâmetros de boot USB amigáveis
                            Log($"Adicionando parâmetros USB-Live ao kernel em {grub}...");
                            content = content.Replace("quiet splash", $"quiet splash cdrom-detect/try-usb=true ignore_uuid root=LABEL={WINBOOT_LABEL}");
                            changed = true;
                        }

                        if (changed)
                        {
                            File.SetAttributes(grub, FileAttributes.Normal);
                            File.WriteAllText(grub, content);
                            patchedCount++;
                        }
                        }
                        catch (Exception ex)
                        {
                            // Um .cfg travado/somente-leitura não pode abortar o patch dos demais
                            Log($"⚠️ grub.cfg ilegível/inválido ignorado: {grub} ({ex.Message})");
                        }
                    }

                    // 2. ISOLINUX / SYSLINUX Patching (enumeração resiliente)
                    var syslinuxFiles = Directory.GetFiles($"{drive}:\\", "*.cfg", new System.IO.EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = System.IO.FileAttributes.ReparsePoint
                    })
                                        .Where(f => f.EndsWith("isolinux.cfg", StringComparison.OrdinalIgnoreCase) || f.EndsWith("syslinux.cfg", StringComparison.OrdinalIgnoreCase));
                    
                    foreach (var cfg in syslinuxFiles)
                    {
                        try
                        {
                        File.SetAttributes(cfg, FileAttributes.Normal);
                        string content = File.ReadAllText(cfg);
                        bool changed = false;

                        // Substitui label=... por label=KITLUGIA
                        if (Regex.IsMatch(content, @"root=live:CDLABEL=[^ ]+"))
                        {
                             Log($"Patching Live Label in {cfg}...");
                             content = Regex.Replace(content, @"root=live:CDLABEL=[^ ]+", $"root=live:LABEL={WINBOOT_LABEL}");
                             changed = true;
                        }

                        if (changed)
                        {
                            File.SetAttributes(cfg, FileAttributes.Normal);
                            File.WriteAllText(cfg, content);
                            patchedCount++;
                        }
                        }
                        catch (Exception ex)
                        {
                            // Um .cfg travado/somente-leitura não pode abortar o patch dos demais
                            Log($"⚠️ cfg isolinux/syslinux ilegível ignorado: {cfg} ({ex.Message})");
                        }
                    }

                    Log($"Turbo Boot: {patchedCount} arquivos de configuração foram adaptados para USB.");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"Erro no Patch Linux: {ex.Message}");
                    return false; // Não é fatal, o usuário ainda pode tentar o boot
                }
            });
        }

        /// <summary>LEGACY: implementação BCD baseada em clone de {bootmgr}; mantida apenas como referência, sem callers.</summary>
        // Implementação antiga BCD/{bootmgr}; mantida privada e sem callers para impedir seu uso acidental.
        private static async Task<string?> CreateDirectNvramBootLegacy(string winbootDrive, string linuxDescription)
        {
            Log("Criando Entrada de Boot EFI Direta (NVRAM/BCD)...");

            string drive = winbootDrive.Replace(":", "");
            string bootDir = $"{drive}:\\EFI\\BOOT";

            // 1. Encontrar o bootloader principal do Linux
            string[] possibleLoaders = {
                $"{drive}:\\EFI\\BOOT\\BOOTX64.EFI",
                $"{drive}:\\EFI\\BOOT\\grubx64.efi",
                $"{drive}:\\EFI\\ubuntu\\shimx64.efi",
                $"{drive}:\\EFI\\ubuntu\\grubx64.efi"
            };

            string? targetEfi = possibleLoaders.FirstOrDefault(File.Exists);
            if (targetEfi == null)
            {
                Log("ERRO: Nenhum Bootloader EFI encontrado na imagem Linux!");
                return null;
            }

            // Pega apenas o caminho relativo para o BCD (ex: \EFI\BOOT\BOOTX64.EFI)
            string relativePath = targetEfi.Substring(2);
            Log($"Bootloader EFI detectado: {relativePath}");

            // 1.5. Remover bridges Linux antigos do KitLugia (não acumula no menu de boot)
            var oldBridges = await FindBcdGuidsByText("Linux", "(");
            foreach (var old in oldBridges)
            {
                Log($"Removendo bridge Linux antigo: {old}");
                await RunProcessCaptured("bcdedit.exe", $"/delete {old} /f");
            }

            // 2. Criar entrada copiando o bootmgr atual
            string cleanDesc = SanitizeDescription(linuxDescription);
            string bridgeDescription = $"Linux ({cleanDesc})";

            Log("Clonando BCD mgr...");
            var (copyExit, copyOut) = await RunProcessCaptured("bcdedit.exe", $"/copy {{bootmgr}} /d \"{bridgeDescription}\"");

            var match = Regex.Match(copyOut, @"{[a-fA-F0-9-]+}");
            string guid = match.Success ? match.Value : "";

            if (string.IsNullOrEmpty(guid))
            {
                Log("ERRO: Falha ao clonar BCD.");
                return null;
            }

            Log($"Entrada BCD criada: {guid}");

            // 3. Apontar o Device para a nossa partição Linux
            await RunProcessCaptured("bcdedit.exe", $"/set {guid} device partition={drive}:");
            await RunProcessCaptured("bcdedit.exe", $"/set {guid} path {relativePath}");

            // 4. Inserir no Menu do Windows (Tela Azul normal) como fallback
            await RunProcessCaptured("bcdedit.exe", $"/displayorder {guid} /addlast");

            // 5. Injetar na NVRAM da Placa Mãe (Bootsequence)
            Log("Injetando ordem na BIOS / NVRAM (Bootsequence direto)...");
            var (fwExit, fwOut) = await RunProcessCaptured("bcdedit.exe", $"/set {{fwbootmgr}} bootsequence {guid}");

            if (fwExit == 0)
                Log($"SUCESSO: O Computador iniciará o Linux automaticamente pelo Firmware!");
            else
                Log($"Aviso: A placa-mãe não suporta fwbootmgr dinâmico. Você poderá escolher no submenu do Windows. Erro: {fwOut}");

            return guid;
        }

        private sealed record FirmwarePartitionInfo(int PartitionNumber, long OffsetBytes, long SizeBytes,
            string PartitionGuid, int LogicalSectorSize, string FileSystem);

        private static async Task<FirmwarePartitionInfo> GetFirmwarePartitionInfoAsync(string driveLetter)
        {
            string drive = NormalizeBootDriveLetter(driveLetter);
            if (drive.Length != 1) throw new ArgumentException("Letra de unidade inválida.");

            const string script = "$ErrorActionPreference='Stop'; $p=Get-Partition -DriveLetter $env:KL_WINBOOT_DRIVE -ErrorAction Stop; $d=Get-Disk -Number $p.DiskNumber -ErrorAction Stop; $v=Get-Volume -Partition $p -ErrorAction Stop; if($d.PartitionStyle -ne 'GPT'){throw 'A partição do carregador não está em disco GPT.'}; Write-Output ('{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}' -f [int]$p.DiskNumber,[int]$p.PartitionNumber,[int64]$p.Offset,[int64]$p.Size,[string]$p.Guid,[int]$d.LogicalSectorSize,[string]$d.PartitionStyle,[string]$v.FileSystem)";
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-NonInteractive");
            process.StartInfo.ArgumentList.Add("-Command");
            process.StartInfo.ArgumentList.Add(script);
            process.StartInfo.Environment["KL_WINBOOT_DRIVE"] = drive;
            if (!process.Start()) throw new InvalidOperationException("Não foi possível consultar a partição EFI.");

            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("A consulta da partição EFI excedeu 20 segundos.");
            }

            string output = await stdout.ConfigureAwait(false);
            string error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Consulta da partição {drive}: falhou: {error} {output}");
            string? row = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(line => line.Trim().Split('|').Length == 8);
            if (row == null) throw new InvalidDataException("PowerShell não retornou os dados estruturados da partição.");
            string[] fields = row.Trim().Split('|');
            if (!int.TryParse(fields[1], out int partitionNumber) ||
                !long.TryParse(fields[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long offset) ||
                !long.TryParse(fields[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long size) ||
                !Guid.TryParse(fields[4].Trim('{', '}'), out Guid partitionGuid) ||
                !int.TryParse(fields[5], out int sectorSize) || partitionNumber <= 0 || offset < 0 || size <= 0 || sectorSize <= 0 ||
                offset % sectorSize != 0 || size % sectorSize != 0)
                throw new InvalidDataException("Identidade GPT ou geometria da partição inválida.");
            string fileSystem = fields[7].Trim();
            if (!fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"A partição {drive}: usa {fileSystem}, mas o boot EFI direto exige FAT32 para leitura nativa pelo firmware. O Kit não tentará inicializar GRUB de NTFS/exFAT.");
            return new FirmwarePartitionInfo(partitionNumber, offset, size, partitionGuid.ToString("D"), sectorSize, fileSystem);
        }

        private static bool IsCompatibleEfiImage(string path, out string reason)
        {
            reason = "";
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var reader = new BinaryReader(stream);
                if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D)
                { reason = "Cabeçalho DOS inválido."; return false; }
                stream.Position = 0x3C;
                int peOffset = reader.ReadInt32();
                if (peOffset < 0x40 || peOffset > stream.Length - 6)
                { reason = "Offset PE inválido."; return false; }
                stream.Position = peOffset;
                if (reader.ReadUInt32() != 0x00004550)
                { reason = "Assinatura PE inválida."; return false; }
                ushort machine = reader.ReadUInt16();
                stream.Position = peOffset + 20;
                ushort optionalHeaderSize = reader.ReadUInt16();
                stream.Position = peOffset + 24 + 68;
                if (optionalHeaderSize < 70 || stream.Position + 2 > stream.Length)
                { reason = "Cabeçalho opcional PE truncado."; return false; }
                ushort subsystem = reader.ReadUInt16();
                if (subsystem != 10)
                { reason = $"O arquivo PE não é um EFI Application (subsystem={subsystem})."; return false; }
                ushort expected = RuntimeInformation.OSArchitecture switch
                {
                    Architecture.X64 => 0x8664,
                    Architecture.X86 => 0x014c,
                    Architecture.Arm64 => 0xAA64,
                    _ => 0
                };
                if (expected == 0 || machine != expected)
                { reason = $"Arquitetura incompatível (PE 0x{machine:X4}; Windows {RuntimeInformation.OSArchitecture})."; return false; }
                return true;
            }
            catch (Exception ex) { reason = ex.GetBaseException().Message; return false; }
        }

        /// <summary>Cria uma entrada de firmware Boot#### real e agenda BootNext uma única vez.</summary>
        public static async Task<string?> CreateDirectFirmwareBoot(string winbootDrive, string linuxDescription)
        {
            int createdBootNumber = -1;
            int? previousBootNext = null;
            bool bootNextCaptured = false;
            bool bootNextChanged = false;
            try
            {
                string drive = NormalizeBootDriveLetter(winbootDrive);
                if (drive.Length != 1) throw new ArgumentException("Letra da unidade Winboot inválida.");
                if (!HopFirmware.IsUefi()) throw new InvalidOperationException("O Windows não foi iniciado em modo UEFI.");
                previousBootNext = HopFirmware.BootNext();
                bootNextCaptured = true;
                if (previousBootNext is int pending)
                    throw new InvalidOperationException($"Já existe BootNext pendente (Boot{pending:X4}); não será sobrescrito.");

                string[] candidates =
                {
                    $"{drive}:\\EFI\\ubuntu\\shimx64.efi",
                    $"{drive}:\\EFI\\fedora\\shimx64.efi",
                    $"{drive}:\\EFI\\debian\\shimx64.efi",
                    $"{drive}:\\EFI\\opensuse\\shim.efi",
                    $"{drive}:\\EFI\\CLOVER\\CLOVERX64.EFI",
                    $"{drive}:\\EFI\\refind\\refind_x64.efi",
                    $"{drive}:\\EFI\\BOOT\\grubx64.efi",
                    $"{drive}:\\EFI\\ubuntu\\grubx64.efi",
                    $"{drive}:\\EFI\\BOOT\\BOOTX64.EFI"
                };
                string? loader = candidates.FirstOrDefault(File.Exists);
                if (loader == null) throw new FileNotFoundException("Nenhum carregador EFI suportado foi encontrado.");
                if (!IsCompatibleEfiImage(loader, out string imageError))
                    throw new InvalidDataException($"O carregador EFI não passou na validação: {imageError}");

                string relativePath = loader.Substring(2).Replace('/', '\\');
                if (!relativePath.StartsWith('\\') || relativePath.Contains("..", StringComparison.Ordinal))
                    throw new InvalidDataException("Caminho EFI relativo inválido.");

                FirmwarePartitionInfo partition = await GetFirmwarePartitionInfoAsync(drive).ConfigureAwait(false);
                long startLba = partition.OffsetBytes / partition.LogicalSectorSize;
                long sizeLba = partition.SizeBytes / partition.LogicalSectorSize;
                if (sizeLba <= 0) throw new InvalidDataException("Tamanho da partição em setores inválido.");

                HopFirmware.CheckAccess();
                if (!HopFirmware.BootNextSticks())
                    throw new InvalidOperationException("O firmware não confirmou permissão para gravar BootNext.");

                string description = "KitLugia Winboot EFI: " + SanitizeDescription(linuxDescription);
                createdBootNumber = HopFirmware.CreateBootEntry(description, partition.PartitionNumber,
                    startLba, sizeLba, partition.PartitionGuid, relativePath);
                Log($"Entrada EFI criada: Boot{createdBootNumber:X4}, partição GPT {partition.PartitionGuid}, {relativePath}");

                BootEntry? createdEntry = HopFirmware.ListEntries().FirstOrDefault(entry => entry.Number == createdBootNumber);
                if (createdEntry == null || !string.Equals(createdEntry.PartitionGuid, "{" + partition.PartitionGuid + "}", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(createdEntry.Path, relativePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A releitura de Boot#### não corresponde à partição GPT e ao caminho EFI solicitados.");

                if (HopFirmware.BootNext() is int changedByOtherTool)
                    throw new InvalidOperationException($"Outro processo definiu BootNext=Boot{changedByOtherTool:X4} durante a preparação. O Kit não irá sobrescrevê-lo.");
                bootNextChanged = true;
                HopFirmware.SetBootNext(createdBootNumber);
                if (HopFirmware.BootNext() != createdBootNumber)
                    throw new InvalidOperationException("A releitura de BootNext não confirmou a entrada criada.");

                foreach (int old in HopFirmware.FindEntries("KitLugia Winboot EFI:").Where(n => n != createdBootNumber))
                {
                    try { HopFirmware.DeleteBootEntry(old, clearBootNext: false); Log($"Entrada UEFI antiga do Kit removida: Boot{old:X4}"); }
                    catch (Exception cleanupError) { Log($"Aviso ao remover Boot{old:X4}: {cleanupError.Message}"); }
                }

                if (HopFirmware.BootNext() != createdBootNumber)
                    throw new InvalidOperationException("BootNext foi alterado depois da primeira confirmação; o Kit cancelou a operação.");

                Log($"BootNext confirmado para Boot{createdBootNumber:X4}. A entrada Boot#### permanece gravada; a exibição no menu depende do firmware.");
                return $"UEFI:Boot{createdBootNumber:X4}";
            }
            catch (Exception ex)
            {
                Log($"Falha ao preparar entrada UEFI: {ex.GetBaseException().Message}");
                if (createdBootNumber >= 0)
                {
                    try { HopFirmware.DeleteBootEntry(createdBootNumber); }
                    catch (Exception cleanupError) { Log($"Rollback não removeu Boot{createdBootNumber:X4}: {cleanupError.Message}"); }
                }
                try
                {
                    if (bootNextCaptured && bootNextChanged)
                    {
                        if (HopFirmware.BootNext() == createdBootNumber)
                        {
                            if (previousBootNext.HasValue) HopFirmware.SetBootNext(previousBootNext.Value);
                            else HopFirmware.ClearBootNext();
                        }
                        else Log("BootNext já não aponta para a entrada desta operação; preservando o valor definido por outro processo.");
                    }
                }
                catch (Exception restoreError) { Log($"Falha ao restaurar BootNext: {restoreError.Message}"); }
                return null;
            }
        }

        private static async Task<string?> MountEspAsync()
        {
            for (char letter = 'S'; letter <= 'Z'; letter++)
            {
                string drive = $"{letter}:";
                try
                {
                    if (new DriveInfo(drive).IsReady) continue;
                }
                catch
                {
                    // Drive não existe, pode ser usada
                }

                var (exit, output) = await RunProcessCaptured("mountvol", $"{drive} /S");
                if (exit != 0) continue;

                if (Directory.Exists($"{drive}\\EFI"))
                {
                    Log($"ESP montada em {drive}");
                    return drive;
                }
            }
            Log("AVISO: Nenhuma letra disponível para montar o ESP.");
            return null;
        }

        private static async Task DismountEspAsync(string drive)
        {
            await RunProcessCaptured("mountvol", $"{drive} /D");
            Log($"ESP desmontada ({drive})");
        }

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                string target = Path.Combine(targetDir, Path.GetFileName(file));
                try { File.Copy(file, target, true); }
                catch (Exception ex) { Log($"Erro ao copiar arquivo {file} → {target}: {ex.Message}"); }
            }
            foreach (var directory in Directory.GetDirectories(sourceDir))
            {
                string target = Path.Combine(targetDir, Path.GetFileName(directory));
                CopyDirectory(directory, target);
            }
        }


        public class BcdEntry
        {
            public string Guid { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public string Reason { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public bool IsCritical { get; set; } = false;
        }

        public static async Task<List<BcdEntry>> ScanBcdEntriesAsync()
        {
            Log("Escaneando entradas do menu de Boot (KitLugia & Linux)...");

            // Típico: 5-15 entradas de boot
            var entries = new List<BcdEntry>(15);

            return await Task.Run(async () =>
            {
                try
                {
                    var (enumCode, enumOutput) = await RunProcessCaptured("bcdedit.exe", "/enum all /v").ConfigureAwait(false);

                    if (enumCode != 0)
                    {
                        Log($"FALHA BCDEDIT: {enumOutput}");
                        return entries;
                    }


                    string[] descriptionPatterns = {
                        @"(description|descriç[ãa]o|descricao|beschreibung|descripción|description)\s+(KitLugia|Generic|Linux|Sergei|Winboot|Multi-ISO)",
                        @"(description|descriç[ãa]o|descricao|beschreibung|descripción|description)\s+.*\b(KITLUGIA|LUGIA)\b",
                        @"(description|descriç[ãa]o|descricao|beschreibung|descripción|description)\s+.*\b(WINBOOT)\b"
                    };


                    var winbootPartitions = GetDisks(false, false).SelectMany(d => d.Partitions)
                        .Where(p => p.Label.Contains("KITLUGIA", StringComparison.OrdinalIgnoreCase) ||
                                   p.Label.Contains("Winboot", StringComparison.OrdinalIgnoreCase))
                        .Select(p => p.DriveLetter.Replace(":", ""))
                        .ToList();

                    string[] blocks = enumOutput.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);

                    foreach (string block in blocks)
                    {
                        string? guid = null;
                        var guidMatch = Regex.Match(block, @"(identifier|identificador)\s+({[a-fA-F0-9-]+})", RegexOptions.IgnoreCase);
                        if (guidMatch.Success)
                        {
                            guid = guidMatch.Groups[2].Value;
                        }

                        // Segurança Absoluta (marcar OS base como crítico)
                        bool isCritical = false;
                        if (guid != null && (guid.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{current}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{default}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{fwbootmgr}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{memdiag}", StringComparison.OrdinalIgnoreCase)))
                        {
                            isCritical = true;
                        }

                        // Extrai descrição
                        string description = "Sem descrição";
                        var descMatch = Regex.Match(block, @"(description|descriç[ãa]o|descricao)\s+(.+)", RegexOptions.IgnoreCase);
                        if (descMatch.Success)
                        {
                            description = descMatch.Groups[2].Value.Trim();
                        }

                        // Extrai tipo de aplicação
                        string type = "Desconhecido";
                        var appMatch = Regex.Match(block, @"application\s+(\w+)", RegexOptions.IgnoreCase);
                        if (appMatch.Success)
                        {
                            type = appMatch.Groups[1].Value;
                        }

                        bool shouldInclude = false;
                        string? reason = null;

                        // Estratégia 1: Busca por descrições
                        foreach (var pattern in descriptionPatterns)
                        {
                            if (Regex.IsMatch(block, pattern, RegexOptions.IgnoreCase))
                            {
                                shouldInclude = true;
                                reason = "Descrição KitLugia/Linux";
                                break;
                            }
                        }

                        // Estratégia 2: Busca por device que aponta para partição Winboot
                        if (!shouldInclude && winbootPartitions.Count > 0)
                        {
                            var deviceMatch = Regex.Match(block, @"(device|dispositivo)\s+partition=([A-Z]:)", RegexOptions.IgnoreCase);
                            if (deviceMatch.Success)
                            {
                                string driveLetter = deviceMatch.Groups[2].Value;
                                if (winbootPartitions.Contains(driveLetter.Replace(":", "")))
                                {
                                    shouldInclude = true;
                                    reason = $"Aponta para partição Winboot ({driveLetter})";
                                }
                            }
                        }

                        // Estratégia 3: Busca por ramdisksdidevice (entradas WIM)
                        if (!shouldInclude && winbootPartitions.Count > 0)
                        {
                            var ramdiskMatch = Regex.Match(block, @"ramdisksdidevice\s+partition=([A-Z]:)", RegexOptions.IgnoreCase);
                            if (ramdiskMatch.Success)
                            {
                                string driveLetter = ramdiskMatch.Groups[1].Value;
                                if (winbootPartitions.Contains(driveLetter.Replace(":", "")))
                                {
                                    shouldInclude = true;
                                    reason = $"Ramdisk aponta para Winboot ({driveLetter})";
                                }
                            }
                        }

                        // Estratégia 4: Busca por application bootsector (Legacy)
                        if (!shouldInclude)
                        {
                            var appMatch2 = Regex.Match(block, @"application\s+bootsector", RegexOptions.IgnoreCase);
                            if (appMatch2.Success)
                            {
                                var deviceMatch = Regex.Match(block, @"(device|dispositivo)\s+partition=([A-Z]:)", RegexOptions.IgnoreCase);
                                if (deviceMatch.Success)
                                {
                                    string driveLetter = deviceMatch.Groups[2].Value;
                                    if (winbootPartitions.Contains(driveLetter.Replace(":", "")))
                                    {
                                        shouldInclude = true;
                                        reason = $"Bootsector aponta para Winboot ({driveLetter})";
                                    }
                                }
                            }
                        }

                        // Incluir se encontrou pelo menos uma estratégia OU se for crítico (para mostrar ao usuário)
                        if ((shouldInclude && guid != null) || isCritical)
                        {
                            entries.Add(new BcdEntry
                            {
                                Guid = guid ?? "",
                                Description = description,
                                Reason = reason ?? (isCritical ? "Entrada crítica do sistema" : ""),
                                Type = type,
                                IsCritical = isCritical
                            });
                        }
                    }

                    Log($"Escaneamento BCD concluído. {entries.Count} entradas encontradas.");
                    return entries;
                }
                catch (Exception ex)
                {
                    Log($"Erro ao escanear BCD: {ex.Message}");
                    return entries;
                }
            });
        }

        public static async Task<bool> CleanBcdEntriesAsync(List<string>? guidsToDelete = null)
        {
            if (guidsToDelete == null || guidsToDelete.Count == 0)
            {
                Log("Nenhuma entrada para remover.");
                return true;
            }

            Log($"Limpando {guidsToDelete.Count} entradas do menu de Boot...");
            return await Task.Run(async () =>
            {
                try
                {
                    foreach (string guid in guidsToDelete)
                    {
                        // Não deletar entradas críticas do sistema
                        if (guid.Equals("{bootmgr}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{current}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{default}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{fwbootmgr}", StringComparison.OrdinalIgnoreCase) ||
                            guid.Equals("{memdiag}", StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"⚠️ Pulando entrada crítica: {guid}");
                            continue;
                        }

                        Log($"Removendo entrada BCD: {guid}");
                        await RunProcessCaptured("bcdedit.exe", $"/delete {guid} /f");
                    }

                    // Limpa também o bootsequence se houver algo travado lá
                    await RunProcessCaptured("bcdedit.exe", "/set {fwbootmgr} displayorder {bootmgr} /addfirst");
                    await RunProcessCaptured("bcdedit.exe", "/deletevalue {fwbootmgr} bootsequence");

                    // Limpa também o displayorder do bootmgr para remover referências fantasma
                    await RunProcessCaptured("bcdedit.exe", "/deletevalue {bootmgr} displayorder");

                    Log($"Limpeza BCD concluída. {guidsToDelete.Count} entradas removidas.");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"Erro ao limpar BCD: {ex.Message}");
                    return false;
                }
            });
        }

        public static async Task<List<BcdEntry>> ScanWinbootForCleanup()
        {
            Log("Escaneando Winboot para limpeza...");
            return await ScanBcdEntriesAsync();
        }

        public static async Task<bool> RemoveWinboot(PartitionInfo? specificTarget = null, bool safeMode = false, List<string>? customGuids = null)
        {
            Log(customGuids != null ? $"Iniciando remoção do Winboot ({customGuids.Count} GUIDs customizados)..." : "Iniciando remoção do Winboot...");
            return await Task.Run(async () =>
            {
                // Tenta iniciar VDS (Safe Mode Fix)
                try {
                    await RunProcessCaptured("sc", "config vds start= demand");
                    await RunProcessCaptured("net", "start vds");
                } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                try
                {
                    // 1. Remover entradas do BCD
                    if (customGuids != null)
                    {
                        // Remove GUIDs customizados (selecionados pelo usuário)
                        await CleanBcdEntriesAsync(customGuids);
                    }
                    else
                    {
                        // Modo automático: remove tudo
                        await CleanBcdEntriesAsync();
                    }

                    // 2. Destruir Partição Alvo
                    StringBuilder dpScript = new StringBuilder();
                    
                    if (specificTarget != null)
                    {

                        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.Replace(":", "");
                        if (specificTarget.DriveLetter.Replace(":", "").Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"❌ ERRO CRÍTICO: Tentando deletar partição do sistema {specificTarget.DriveLetter}. Operação abortada.");
                            return false;
                        }
                        
                        // Remoção Direta via Seleção do Usuário
                         Log($"Removendo ALVO SELECIONADO: Volume {specificTarget.DriveLetter} ({specificTarget.Label})...");
                         // Tenta pegar o numero do volume usando diskpart filter (mais seguro que confiar no index antigo)
                         dpScript.AppendLine($"select volume {specificTarget.DriveLetter.Replace(":", "")}");
                         dpScript.AppendLine("delete partition override");
                    }
                    else
                    {
                         // Modo Varredura (Legacy / Auto)
                        Log("Escaneando volumes para limpeza automática...");
                        string listScript = "list volume\nexit";
                        string listPath = Path.Combine(Path.GetTempPath(), "list_vol_cleanup.txt");
                        File.WriteAllText(listPath, listScript);
                        var (listCode, listOutput) = await RunProcessCaptured("diskpart.exe", $"/s \"{listPath}\"");
                        File.Delete(listPath);


                        if (listCode != 0)
                        {
                            Log($"Aviso: Diskpart list volume falhou com ExitCode {listCode}. Continuando mesmo assim...");
                        }

                        string volPattern = @"Volume\s+(\d+)\s+([A-Z])?\s+(Winboot|LUGIA_BOOT|NAO_DELETAR)";
                        var volMatches = Regex.Matches(listOutput, volPattern, RegexOptions.IgnoreCase);

                        if (volMatches.Count == 0)
                        {
                            Log("Nenhuma partição Winboot encontrada para remoção automática.");
                        }

                        foreach (Match m in volMatches)
                        {
                            string volNum = m.Groups[1].Value;
                            string volLetter = m.Groups[2].Value;
                            

                            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.Replace(":", "");
                            if (!string.IsNullOrEmpty(volLetter) && volLetter.Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                            {
                                Log($"❌ ERRO CRÍTICO: Volume {volNum} ({volLetter}) parece ser o volume do sistema. Pulando.");
                                continue;
                            }
                            
                            Log($"Agendando remoção do Volume {volNum}...");
                            dpScript.AppendLine($"select volume {volNum}");
                            dpScript.AppendLine("delete partition override");
                        }
                    }


                    // 3. Tentar estender a unidade principal (C: ou a primeira com letra)
                    var disks = GetDisks(false, safeMode);
                    string? sourceLetter = null;
                    foreach(var d in disks)
                    {
                        // Filter out partitions that should not be considered for extension
                        var filteredPartitions = d.Partitions.Where(p =>
                            p.Size >= 3000000000 && // Skip partitions smaller than 3GB (e.g., MSR/EFI)
                            !p.Name.Contains("Reserved", StringComparison.OrdinalIgnoreCase) &&
                            !p.Label.Equals(WINBOOT_LABEL, StringComparison.OrdinalIgnoreCase) &&
                            !p.Label.Equals("Winboot", StringComparison.OrdinalIgnoreCase)
                        ).ToList();

                        var cPart = filteredPartitions.FirstOrDefault(p => p.DriveLetter.Equals("C:", StringComparison.OrdinalIgnoreCase));
                        if (cPart != null) { sourceLetter = "C"; break; }
                        sourceLetter = filteredPartitions.FirstOrDefault(p => !string.IsNullOrEmpty(p.DriveLetter))?.DriveLetter.Replace(":", "");
                        if (sourceLetter != null) break;
                    }

                    if (!string.IsNullOrEmpty(sourceLetter))
                    {
                        Log($"Estendendo unidade principal: {sourceLetter}");
                        dpScript.AppendLine($"select volume {sourceLetter}");
                        dpScript.AppendLine("extend");
                    }
                    dpScript.AppendLine("exit");

                    if (dpScript.Length > 10) // "exit" + newline is 6
                    {
                        string scriptPath = Path.Combine(Path.GetTempPath(), "cleanup_winboot_dp.txt");
                        File.WriteAllText(scriptPath, dpScript.ToString());
                        var (dpCode, dpOutput) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");
                        Log(dpOutput);
                        File.Delete(scriptPath);


                        if (dpCode != 0)
                        {
                            Log($"Aviso: Diskpart cleanup falhou com ExitCode {dpCode}. Continuando mesmo assim...");
                        }
                    }

                    // 4. Restaurar Windows Boot Manager original no ESP (se rEFInd estiver presente)
                    Log("Verificando se rEFInd está instalado no ESP...");
                    var (espOk, espMsg) = BootloaderPackager.RestoreEspBoot();
                    if (espOk)
                        Log($"ESP restaurado: {espMsg}");
                    else
                        Log($"ESP: {espMsg}");

                    Log("Processo de limpeza concluído.");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"ERRO na remoção: {ex.Message}");
                    return false;
                }
            });
        }

        public static async Task<bool> CreateBootPartition(string sourceDriveLetter, int sizeMb, string label, bool multiIso = false, bool safeMode = false, string? isoPath = null, Action<double, string>? progressCallback = null, Func<string, Task<bool>>? promptCallback = null, Func<string, Task<bool>>? noWinpeFallbackCallback = null)
        {
            Log($"Iniciando criação de partição no disco de origem {sourceDriveLetter} (Multi-ISO: {multiIso})...");

            return await Task.Run(async () =>
            {

                var sysDrive = Path.GetPathRoot(Environment.SystemDirectory)?.Replace(":", "");
                if (sourceDriveLetter.Replace(":", "").Equals(sysDrive, StringComparison.OrdinalIgnoreCase))
                {
                    Log($"❌ ERRO CRÍTICO: Tentando criar partição Winboot na partição do sistema {sourceDriveLetter}.");
                    Log("❌ Isso pode causar problemas de boot e instabilidade.");
                    Log("❌ Use uma partição de dados (D:, E:, etc) para criar o Winboot.");
                    return false;
                }
                
                // 0. VDS (Safe Mode Fix) — somente iniciar se VDS não estiver rodando (evita overhead)
                if (safeMode)
                {
                    try 
                    {
                        await RunProcessCaptured("sc", "config vds start= demand");
                        await RunProcessCaptured("net", "start vds");
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }

                // 1. AUTO-CLEANUP: Detectar e remover Winboot existente (evita boot duplicado)
                Log("Verificando se já existe uma partição Winboot anterior...");
                var existingPartitions = GetRemovablePartitions();

                if (existingPartitions.Count > 0)
                {
                    Log($"Encontrada(s) {existingPartitions.Count} partição(ões) Winboot existente(s).");
                    

                    var validWinbootPartitions = existingPartitions.Where(p =>
                        !string.IsNullOrEmpty(p.Label) && (
                            p.Label.Contains("KITLUGIA", StringComparison.OrdinalIgnoreCase) ||
                            p.Label.Contains("Winboot", StringComparison.OrdinalIgnoreCase) ||
                            p.Label.Contains("Multi-ISO", StringComparison.OrdinalIgnoreCase) ||
                            p.Label.Contains("PE", StringComparison.OrdinalIgnoreCase)
                        )
                    ).ToList();
                    
                    if (validWinbootPartitions.Count != existingPartitions.Count)
                    {
                        Log($"⚠️ AVISO: {existingPartitions.Count - validWinbootPartitions.Count} partição(ões) não parecem ser Winboot e NÃO serão deletadas.");
                        Log("⚠️ Somente partições com labels contendo 'KITLUGIA', 'Winboot', 'Multi-ISO' ou 'PE' serão removidas.");
                    }
                    
                    if (validWinbootPartitions.Any())
                    {
                        Log($"Removendo {validWinbootPartitions.Count} partição(ões) Winboot legítima(s) antes de criar nova...");
                        
                        // Limpa BCD primeiro
                        var (enumCode, enumOutput) = await RunProcessCaptured("bcdedit.exe", "/enum all");
                        string bcdPattern = @"(identifier|identificador)\s+({[a-fA-F0-9-]+})[\s\S]*?description\s+(KitLugia Winboot Setup|Sergei Strelec PE|Generic Multi-ISO / Linux|Generic EFI Bootloader)";
                        var bcdMatches = Regex.Matches(enumOutput, bcdPattern, RegexOptions.IgnoreCase);
                        foreach (Match m in bcdMatches)
                        {
                            string guid = m.Groups[2].Value;
                            Log($"Removendo entrada BCD antiga: {guid}");
                            await RunProcessCaptured("bcdedit.exe", $"/delete {guid} /f");
                        }

                        // Deleta cada partição antiga e estende o volume de origem
                        foreach (var oldPart in validWinbootPartitions)
                        {
                            string letter = oldPart.DriveLetter.Replace(":", "");
                            if (string.IsNullOrEmpty(letter)) continue;
                            

                            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.Replace(":", "");
                            if (letter.Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                            {
                                Log($"❌ ERRO CRÍTICO: Tentando deletar partição do sistema {letter}:. Operação abortada.");
                                continue;
                            }
                            
                            Log($"Deletando partição antiga: {letter}: ({oldPart.Label})");
                            StringBuilder cleanScript = new StringBuilder();
                            cleanScript.AppendLine($"select volume {letter}");
                            cleanScript.AppendLine("delete partition override");
                            cleanScript.AppendLine($"select volume {sourceDriveLetter}");
                            cleanScript.AppendLine("extend");
                            cleanScript.AppendLine("exit");

                            string cleanPath = Path.Combine(Path.GetTempPath(), "winboot_cleanup_dp.txt");
                            File.WriteAllText(cleanPath, cleanScript.ToString());
                            var (cleanExit, cleanOut) = await RunProcessCaptured("diskpart.exe", $"/s \"{cleanPath}\"");
                            Log(cleanOut);
                            File.Delete(cleanPath);


                            if (cleanExit != 0)
                            {
                                Log($"Aviso: Diskpart cleanup anterior falhou com ExitCode {cleanExit}. Continuando mesmo assim...");
                            }
                        }
                        Log("Limpeza de Winboot anterior concluída. Espaço restaurado.");
                    }
                    else
                    {
                        Log("⚠️ Nenhuma partição Winboot legítima encontrada para deletar. Continuando...");
                    }
                }

                // 2. DETECÇÃO MBR/GPT ROBUSTA via PowerShell
                bool isGpt = false;
                try
                {
                    // Descobre o PartitionStyle do disco de origem (Remove : se houver)
                    string cleanLetter = sourceDriveLetter.Replace(":", "");
                    var (psExit, psOutput) = await RunProcessCaptured("powershell.exe", 
                        $"-Command \"Get-Disk -Number ((Get-Partition -DriveLetter '{cleanLetter}').DiskNumber) | Select-Object -ExpandProperty PartitionStyle\"");
                    
                    string style = psOutput.Trim();
                    Log($"PowerShell Disk Style: {style}");
                    if (style.Equals("GPT", StringComparison.OrdinalIgnoreCase))
                    {
                        isGpt = true;
                    }
                }
                catch (Exception ex)
                {
                    Log($"Aviso na detecção PS: {ex.Message}. Usando fallback WMI.");
                    // Fallback WMI
                    try {
                        string wimId = sourceDriveLetter.EndsWith(":") ? sourceDriveLetter : sourceDriveLetter + ":";
                        using (var searcher = new ManagementObjectSearcher(
                            $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{wimId}'}} WHERE AssocClass=Win32_LogicalDiskToPartition"))
                        {
                            foreach (ManagementObject partition in searcher.Get())
                            {
                                using (partition)
                                {
                                    string partType = partition["Type"]?.ToString() ?? "";
                                    if (partType.Contains("GPT", StringComparison.OrdinalIgnoreCase)) isGpt = true;
                                    break;
                                }
                            }
                        }
                    } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
                Log($"Tipo de partição consolidado: {(isGpt ? "GPT (UEFI)" : "MBR (Legacy BIOS)")}");

                // 3. CRIAR PARTIÇÃO (Script Resiliente)
                bool isSystemEfi = IsEfiMode();


                Log($"🔧 Tentando criar partição de {sizeMb}MB ({sizeMb / 1024}GB)...");

                // Se já existe uma área não alocada contígua suficiente no disco alvo
                // (por exemplo, criada pelo shrink sem WinPE no reboot anterior), use-a
                // diretamente em vez de reduzir o volume uma segunda vez.
                uint targetDiskIndex = 0;
                bool hasTargetDisk = false;
                bool hasEnoughUnallocated = false;
                try
                {
                    var targetDisks = PartitionManager.GetAllDisks();
                    var targetDisk = targetDisks.FirstOrDefault(d => d.Partitions.Any(p =>
                        string.Equals(p.DriveLetter?.TrimEnd(':'), sourceDriveLetter.Trim().TrimEnd(':'), StringComparison.OrdinalIgnoreCase)));
                    if (targetDisk != null)
                    {
                        targetDiskIndex = targetDisk.Index;
                        hasTargetDisk = true;
                        ulong neededBytes = checked((ulong)sizeMb * 1024UL * 1024UL);
                        hasEnoughUnallocated = targetDisk.Partitions.Any(p => p.IsUnallocated && p.Size >= neededBytes);
                    }
                }
                catch (Exception ex) { Log($"Aviso ao verificar espaço não alocado existente: {ex.Message}"); }

                StringBuilder script = new StringBuilder();
                script.AppendLine("rescan");
                if (hasEnoughUnallocated && hasTargetDisk)
                {
                    Log($"Usando espaço não alocado existente no disco {targetDiskIndex} ({sizeMb} MB necessários).");
                    script.AppendLine($"select disk {targetDiskIndex}");
                    script.AppendLine($"create partition primary size={sizeMb}");
                }
                else
                {
                    script.AppendLine($"select volume {sourceDriveLetter}");
                    script.AppendLine($"shrink desired={sizeMb} minimum={sizeMb}");
                    script.AppendLine("create partition primary");
                }
                
                string fs = multiIso ? "fat32" : "ntfs";
                script.AppendLine($"format quick fs={fs} label=\"{WINBOOT_LABEL}\"");
                
                // CRÍTICO: 'assign' ANTES de 'active' para garantir letra mesmo se o firmware reclamar
                script.AppendLine("assign"); 

                // MBR 'active' SAFETY:
                // SÓ aplicamos 'active' se o disco for REMOVÍVEL (Pendrive).
                // NUNCA aplicamos em discos fixos (SSD/HDD) para não sequestrar o boot do host.
                bool isRemovable = false;
                try {
                    var disks = GetDisks(false, safeMode);
                    var targetDisk = disks.FirstOrDefault(d => d.Partitions.Any(p => p.DriveLetter.Equals(sourceDriveLetter, StringComparison.OrdinalIgnoreCase)));
                    if (targetDisk != null && (targetDisk.Interface.Contains("USB", StringComparison.OrdinalIgnoreCase) || targetDisk.Interface.Contains("Removable", StringComparison.OrdinalIgnoreCase))) {
                        isRemovable = true;
                    }
                } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                if (!isGpt && !isSystemEfi && isRemovable)
                {
                    Log("Disco MBR e REMOVÍVEL Detectado: Aplicando 'active' na partição.");
                    script.AppendLine("active"); 
                }
                else
                {
                    Log("Segurança MBR: Pulando 'active' para disco fixo ou sistema UEFI.");
                }

                script.AppendLine("exit");

                string scriptPath = Path.Combine(Path.GetTempPath(), "winboot_create_dp.txt");
                File.WriteAllText(scriptPath, script.ToString());

                Log("Executando Script Diskpart (Etapa 1: Criação e Formatação)...");
                var (exitCode, output) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");
                Log("--- DISKPART OUTPUT ---");
                Log(output);


                // ExitCode 0 = sucesso, != 0 = erro (independente do idioma)
                if (exitCode != 0)
                {
                    Log($"❌ ERRO CRÍTICO: Diskpart falhou com ExitCode {exitCode}. A partição não foi criada.");
                    Log($"");
                    Log($"⚠️ CAUSA: O Windows impõe limites no shrink devido a arquivos imóveis (pagefile.sys, hiberfil.sys, shadow copies)");
                    Log($"");
                    Log($"💡 Compact OS: compactar o sistema pode liberar espaço suficiente para o shrink");

                    if (noWinpeFallbackCallback != null)
                    {
                        bool scheduled = await noWinpeFallbackCallback(
                            $"O Windows não conseguiu reduzir {sourceDriveLetter} para abrir {sizeMb / 1024.0:F1} GB para a instalação.\n\n" +
                            "Deseja preparar o shrink profundo sem WinPE? O Kit tentará liberar os bloqueios e reiniciará o PC; " +
                            "depois do reboot, volte ao WinBoot e inicie a criação novamente.");
                        if (scheduled)
                        {
                            Log("Shrink sem WinPE agendado após falha da redução normal. O usuário deverá retomar a criação do WinBoot após reiniciar.");
                            try { File.Delete(scriptPath); } catch { }
                            return false;
                        }
                    }

                    if (promptCallback != null)
                    {
                        bool useCompact = await promptCallback("O shrink falhou devido a arquivos imóveis.\n\nUsar Compact OS para liberar espaço? Isso compactará os arquivos do Windows usando compact.exe /CompactOS:always e NÃO PODE SER INTERROMPIDO.\n\nO processo pode levar vários minutos e o sistema NÃO DEVE SER DESLIGADO.");
                        if (useCompact)
                        {
                            Log($"");
                            Log($"🔄 Executando Compact OS (/CompactOS:always) — NÃO INTERROMPA...");
                            progressCallback?.Invoke(0, "Executando Compact OS — NÃO DESLIGUE O COMPUTADOR...");
                            var (compactExit, compactOut) = await RunProcessCaptured("compact.exe", "/CompactOS:always", timeoutMs: 600_000);
                            Log($"--- COMPACT OS OUTPUT ---");
                            Log(compactOut);
                            if (compactExit == 0)
                            {
                                Log($"✅ Compact OS concluído. Retentando shrink...");
                                progressCallback?.Invoke(50, "Compact OS concluído. Retentando shrink...");
                                var (retryExit, retryOut) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");
                                Log($"--- DISKPART (RETRY) OUTPUT ---");
                                Log(retryOut);
                                if (retryExit == 0)
                                {
                                    Log("Diskpart (retry) concluído com sucesso.");
                                    // Fall through to continue normal flow
                                    goto AfterDiskpart;
                                }
                                else
                                {
                                    Log($"❌ Diskpart ainda falhou após Compact OS (ExitCode {retryExit}).");
                                }
                            }
                            else
                            {
                                Log($"❌ Compact OS falhou (ExitCode {compactExit}). Não foi possível liberar espaço.");
                            }
                        }
                        else
                        {
                            Log("Usuário recusou Compact OS.");
                        }
                    }

                    Log($"");
                    Log($"💡 SOLUÇÃO: Use o método de shrink da página de Partições com o modo atômico ativado");
                    try { File.Delete(scriptPath); } catch { }
                    return false;
                }
                AfterDiskpart:

                try { File.Delete(scriptPath); } catch { }

                Log("Diskpart concluído com sucesso (ExitCode 0).");

                // Aguardar WMI estabilizar (reduzido de 2000ms para 1000ms)
                await System.Threading.Tasks.Task.Delay(1000);

                // 4. VERIFICAÇÃO E CORREÇÃO DE LETRA (Crítico)
                // Cache de disks — evita chamar GetDisks() múltiplas vezes
                var cachedDisks = GetDisks(false, safeMode);

                bool hasLetter = false;
                var targetPartition = cachedDisks.SelectMany(d => d.Partitions)
                                              .FirstOrDefault(p => p.Label.Equals(WINBOOT_LABEL, StringComparison.OrdinalIgnoreCase));
                hasLetter = targetPartition != null && !string.IsNullOrEmpty(targetPartition.DriveLetter);

                if (!hasLetter)
                {
                    Log("Aviso: Diskpart não confirmou atribuição de letra. Tentando atribuição forçada...");
                    StringBuilder fixScript = new StringBuilder();
                    fixScript.AppendLine("rescan");
                    fixScript.AppendLine("list volume");
                    fixScript.AppendLine("exit");
                    
                    File.WriteAllText(scriptPath, fixScript.ToString());
                    var (listCode, listOut) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");

                    if (listCode != 0)
                    {
                        Log($"Aviso: Diskpart list volume falhou com ExitCode {listCode}. Não foi possível forçar atribuição de letra.");
                    }
                    else
                    {
                        var match = Regex.Match(listOut, @"Volume\s+(\d+)\s+\w\s+" + WINBOOT_LABEL, RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            string volNum = match.Groups[1].Value;
                            Log($"Volume {WINBOOT_LABEL} encontrado como {volNum}. Forçando atribuição...");
                            File.WriteAllText(scriptPath, $"select volume {volNum}\nassign\nexit");
                            var (assignCode, assignOut) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");

                            if (assignCode != 0)
                            {
                                Log($"Aviso: Diskpart assign falhou com ExitCode {assignCode}. A partição pode não ter letra.");
                            }
                        }
                    }
                    File.Delete(scriptPath);
                    // Re-escaneia apenas se a atribuição forçada foi necessária
                    cachedDisks = GetDisks(false, safeMode);
                }

                // Aguardar estabilização reduzido (reduzido de 1000ms para 500ms)
                await System.Threading.Tasks.Task.Delay(500);

                // Reutiliza cache de disks
                var createdPart = cachedDisks.SelectMany(d => d.Partitions)
                                            .FirstOrDefault(p => p.Label.Equals(WINBOOT_LABEL, StringComparison.OrdinalIgnoreCase));

                if (createdPart == null || string.IsNullOrEmpty(createdPart.DriveLetter))
                {
                    Log($"❌ ERRO CRÍTICO: A partição não foi criada.");
                    Log($"");
                    Log($"⚠️ CAUSA: O Windows impõe limites no shrink devido a arquivos imóveis (pagefile.sys, hiberfil.sys, shadow copies)");
                    Log($"");
                    Log($"💡 SOLUÇÃO: Use o método de shrink da página de Partições com o modo atômico ativado");
                    return false;
                }

                Log($"Partição Winboot pronta em {createdPart.DriveLetter}");

                return true;
            });
        }




        /// <summary>
        /// Injeta o comando de instalação do KitLugia em um XML Unattend existente.
        /// Procura pela seção FirstLogonCommands e adiciona se necessário.
        /// </summary>
        private static string PatchUnattendXml(string xml, string userName, string? password, string? language = null)
        {
            try
            {
                // 0. PATCH DE IDIOMA (garante que autounattend pré-pronto mude automaticamente - 100%)
                if (!string.IsNullOrEmpty(language))
                {
                    string inputLocale = GetInputLocaleFromLanguage(language);
                    // SystemLocale, UILanguage, UserLocale são simples
                    xml = Regex.Replace(xml, @"<SystemLocale>.*?</SystemLocale>", $"<SystemLocale>{language}</SystemLocale>", RegexOptions.Singleline);
                    xml = Regex.Replace(xml, @"<UserLocale>.*?</UserLocale>", $"<UserLocale>{language}</UserLocale>", RegexOptions.Singleline);
                    // UILanguage tem 2 ocorrências (International-Core e SetupUILanguage) — patcha todas
                    xml = Regex.Replace(xml, @"<UILanguage>.*?</UILanguage>", $"<UILanguage>{language}</UILanguage>", RegexOptions.Singleline);
                    xml = Regex.Replace(xml, @"<InputLocale>.*?</InputLocale>", $"<InputLocale>{inputLocale}</InputLocale>", RegexOptions.Singleline);
                    // TimeZone também se já houver no XML
                    try { string tz = GetTimeZoneFromLanguage(language); xml = Regex.Replace(xml, @"<TimeZone>.*?</TimeZone>", $"<TimeZone>{tz}</TimeZone>", RegexOptions.Singleline); } catch { }
                }

                // 1. PATCH DE USUÁRIO (Súrgico - Apenas dentro de LocalAccounts)
                if (!string.IsNullOrEmpty(userName))
                {
                    // Regex mais inteligente que procura o contexto de conta local
                    // Altera o Nome e DisplayName apenas se tiver um Password ou LocalAccount por perto
                    xml = Regex.Replace(xml, @"(<LocalAccount.*?>.*?<Name>).*?(</Name>)", $"$1{userName}$2", RegexOptions.Singleline);
                    xml = Regex.Replace(xml, @"(<LocalAccount.*?>.*?<DisplayName>).*?(</DisplayName>)", $"$1{userName}$2", RegexOptions.Singleline);
                    
                    if (!string.IsNullOrEmpty(password))
                    {
                        xml = Regex.Replace(xml, @"(<Password>.*?<Value>).*?(</Value>)", $"$1{password}$2", RegexOptions.Singleline);
                    }
                    
                    // Fallback genérico para <Username> se for conta simples
                    xml = Regex.Replace(xml, @"(<Username>).*?(</Username>)", $"$1{userName}$2", RegexOptions.Singleline);
                }

                // 2. INJEÇÃO DE COMANDO (Garantir que o KitLugia rode)
                // Usamos um loop de varredura de drivers para encontrar o first_logon.bat na partição KITLUGIA
                string robustCommand = "cmd /c \"for %i in (C D E F G H I J K L M N O P Q R S T U V W X Y Z) do (if exist %i:\\_KitLugiaSetup\\first_logon.bat (call %i:\\_KitLugiaSetup\\first_logon.bat &amp; exit))\"";

                if (xml.Contains("</FirstLogonCommands>"))
                {
                    string commandNode = "\n        <SynchronousCommand wcm:action=\"add\">\n" +
                                         "          <Order>99</Order>\n" +
                                         $"          <CommandLine>{robustCommand}</CommandLine>\n" +
                                         "          <Description>KitLugia Setup</Description>\n" +
                                         "        </SynchronousCommand>\n      ";
                    xml = xml.Replace("</FirstLogonCommands>", commandNode + "</FirstLogonCommands>");
                }
                else if (xml.Contains("</component>"))
                {
                     string fullSection = "\n      <FirstLogonCommands>\n" +
                                          "        <SynchronousCommand wcm:action=\"add\">\n" +
                                          "          <Order>99</Order>\n" +
                                          $"          <CommandLine>{robustCommand}</CommandLine>\n" +
                                          "          <Description>KitLugia Setup</Description>\n" +
                                          "        </SynchronousCommand>\n" +
                                          "      </FirstLogonCommands>\n    ";
                     
                     // Inserir antes do fechamento do component pass oobeSystem (amd64_Microsoft-Windows-Shell-Setup)
                     if (xml.Contains("Microsoft-Windows-Shell-Setup"))
                     {
                         // Tenta achar o fim do componente shell setup
                         int shellIndex = xml.IndexOf("Microsoft-Windows-Shell-Setup");
                         int endCompIndex = xml.IndexOf("</component>", shellIndex);
                         if (endCompIndex > 0)
                         {
                             xml = xml.Insert(endCompIndex, fullSection);
                         }
                     }
                }

                return xml;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return xml; }
        }

        public class AutomationProfile
        {
            public string FriendlyName { get; set; } = "Desconhecido";
            public string Description { get; set; } = "";
            public string FileName { get; set; } = "";
            public string FullPath { get; set; } = "";
            public bool IsDanger { get; set; }
            public bool IsRecommended { get; set; }
        }

        public static List<AutomationProfile> GetAutomationProfiles()
        {

            // Típico: 2-10 perfis de automação
            var profiles = new List<AutomationProfile>(10);
            
            // Perfil padrão (Gerador Interno)
            profiles.Add(new AutomationProfile 
            { 
                FriendlyName = "Personalizado (Gerador Interno)", 
                Description = "Crie sua própria automação usando as caixas de seleção acima.",
                FileName = null!
            });

            string goodiesPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "BootGoodies", "E2B_Unattend");
            
            // Portabilidade Garantida: Tenta pasta local primeiro, depois fallback de dev
            if (!Directory.Exists(goodiesPath))
            {
                string projectRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
                goodiesPath = Path.Combine(projectRoot, "KitLugia.Core", "Resources", "BootGoodies", "E2B_Unattend");
            }

            if (Directory.Exists(goodiesPath))
            {
                try
                {
                    var files = Directory.GetFiles(goodiesPath, "*.xml");
                    foreach (var f in files)
                    {
                        string name = Path.GetFileName(f);
                        var profile = new AutomationProfile { FileName = name, FullPath = f };

                        // Traduções e descrições solicitadas pelo usuário
                        if (name.Contains("Win11_Pro_ContaLocal_SemTPM"))
                        {
                            profile.FriendlyName = "Windows 11 Pro - Conta Local e Sem TPM";
                            profile.Description = "Instala Win11 Pro pulando TPM/SecureBoot e forçando conta local.";
                        }
                        else if (name.Contains("Win11_Pro_SemBloatware_ContaLocal"))
                        {
                            profile.FriendlyName = "⭐ Win11Pro RECOMENDADO Limpo";
                            profile.Description = "Instalação otimizada sem apps inúteis e com conta local.";
                            profile.IsRecommended = true;
                        }
                        else if (name.Contains("WinLite10 - Windows 10 Pro"))
                        {
                            profile.FriendlyName = "Windows 10 Pro Lite (Otimizado)";
                            profile.Description = "Versão extremamente leve e rápida do Windows 10 Pro.";
                        }
                        else if (name.Contains("Win11_Pular_Requisitos_Geral"))
                        {
                            profile.FriendlyName = "Windows 11 - Pular Todos Requisitos";
                            profile.Description = "Ignora TPM 2.0, RAM, CPU e SecureBoot em qualquer versão.";
                        }
                        else if (name.Contains("Utilman - Hack Windows"))
                        {
                            profile.FriendlyName = "Hack de Recuperação (Utilman)";
                            profile.Description = "Substitui 'Acessibilidade' pelo CMD para resetar senhas.";
                        }
                        else if (name.Contains("ZZDANGER_Auto_WipeDisk0_Win10ProUS"))
                        {
                            profile.FriendlyName = "⚠️ AUTO-WIPE: Apagar Disco 0 (PERIGOSO)";
                            profile.Description = "Limpa o Disco 0 INTEIRO e instala o Win10 automaticamente.";
                            profile.IsDanger = true;
                        }
                        else if (name.Contains("No key (choose a version to install)"))
                        {
                            profile.FriendlyName = "Sem Chave - Menu de Versão";
                            profile.Description = "Não pede chave e deixa você escolher Pro/Home no menu.";
                        }
                        else if (name.Contains("SDI_CHOCO"))
                        {
                            profile.FriendlyName = "E2B: Instalação + Drivers + Softwares";
                            profile.Description = "Usa SDI para drivers e Chocolatey para apps comuns.";
                        }
                        else
                        {
                            profile.FriendlyName = "E2B: " + name.Replace(".xml", "");
                            profile.Description = "Script de automação avançada importado do Easy2Boot.";
                        }

                        profiles.Add(profile);
                    }
                }
                catch (Exception ex) { Log($"Erro ao carregar perfis de automação: {ex.Message}"); }
            }
            else
            {
                Log("Aviso: Diretório de BootGoodies não encontrado para carregar perfis E2B.");
            }

            return profiles;
        }

        // --- ADAPTIVE SIZING ---

        public static long GetDirectorySize(string path)
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return 0;
            
            // Se for arquivo único (ex: single file publish)
            if (File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            {
                return new FileInfo(path).Length;
            }

            long size = 0;
            try
            {
                // Arquivos na raiz
                var fileQuery = Directory.EnumerateFiles(path);
                foreach (var file in fileQuery)
                {
                    size += new FileInfo(file).Length;
                }
                // Subpastas (recursivo)
                var dirQuery = Directory.EnumerateDirectories(path);
                foreach (var dir in dirQuery)
                {
                    size += GetDirectorySize(dir);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            return size;
        }

        public static int CalculateRequiredSizeGB(string? userInjectedPath = null, string? isoPath = null)
        {
            try 
            {
                long baseSize = 4L * 1024 * 1024 * 1024; // 4GB Base (WinPE + Boot Files + Small ISO)
                
                // Tamanho do App (KitLugia + Runtime)
                long appSize = GetDirectorySize(AppDomain.CurrentDomain.BaseDirectory);
                
                // Tamanho dos Goodies (Se externo)
                string goodiesPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "BootGoodies");
                if (!Directory.Exists(goodiesPath))
                {
                    // Fallback Dev
                    string projectRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
                    goodiesPath = Path.Combine(projectRoot, "KitLugia.Core", "Resources", "BootGoodies");
                }
                long goodiesSize = GetDirectorySize(goodiesPath);

                // Tamanho da Injeção do Usuário
                long injectedSize = 0;
                if (!string.IsNullOrEmpty(userInjectedPath) && Directory.Exists(userInjectedPath))
                {
                    injectedSize = GetDirectorySize(userInjectedPath);
                }

                // O baseline já reservava 2GB para uma ISO pequena. Acrescenta-se somente
                // o excedente da ISO selecionada, com 10% de margem para diferenças entre
                // tamanho do container e conteúdo extraído.
                long isoAdditional = 0;
                if (!string.IsNullOrWhiteSpace(isoPath) && File.Exists(isoPath))
                {
                    long isoBytes = new FileInfo(isoPath).Length;
                    long beyondSmallIso = Math.Max(0, isoBytes - 2L * 1024 * 1024 * 1024);
                    isoAdditional = (long)Math.Ceiling(beyondSmallIso * 1.10);
                }

                // Buffer de Segurança: 2GB (updates, logs, temporários)
                long bufferSize = 2L * 1024 * 1024 * 1024;

                long totalBytes = checked(baseSize + appSize + goodiesSize + injectedSize + isoAdditional + bufferSize);

                // Converter para GB arredondado para cima
                double gb = (double)totalBytes / (1024 * 1024 * 1024);
                int totalGB = (int)Math.Ceiling(gb);
                
                // Mínimo 8GB para evitar problemas
                return Math.Max(8, totalGB);
            }
            catch
            {
                // Se a ISO puder ser lida, não subdimensiona silenciosamente para 8GB.
                if (!string.IsNullOrWhiteSpace(isoPath) && File.Exists(isoPath))
                {
                    long isoGb = (long)Math.Ceiling(new FileInfo(isoPath).Length / (double)(1024L * 1024 * 1024));
                    return (int)Math.Min(int.MaxValue, Math.Max(8L, isoGb + 6));
                }
                return 8;
            }
        }

        // --- IN-PLACE UPGRADE (UPDATE) ENGINE ---

        public static async Task<bool> StartInPlaceUpgrade(string isoPath, int index, string targetEditionId)
        {
            Log($"Iniciando Atualização In-place (ISO: {Path.GetFileName(isoPath)}, Index: {index})...");
            
            try 
            {
                // 1. Montar ISO
                string driveLetter = await MountIso(isoPath);
                if (string.IsNullOrEmpty(driveLetter))
                {
                    Log("Erro: Não foi possível montar a ISO.");
                    return false;
                }

                string setupPath = Path.Combine(driveLetter, "setup.exe");
                if (!File.Exists(setupPath)) setupPath = Path.Combine(driveLetter, "sources", "setup.exe");

                if (!File.Exists(setupPath))
                {
                    Log("Erro: setup.exe não encontrado na ISO.");
                    await DismountIso(isoPath);
                    return false;
                }

                // 2. Backup da EditionID atual
                string currentEditionId = GetCurrentEditionId();
                Log($"EditionID atual: {currentEditionId} -> Alvo: {targetEditionId}");

                // 3. Spoof EditionID no Registro (Burlar trava de edição)
                SetEditionId(targetEditionId);

                // 4. Rodar o setup com bypass de requisitos (/product server)
                Log("Lançando Setup do Windows (Ignorando Requisitos)...");
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = setupPath,
                    Arguments = "/product server",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                Process? p = Process.Start(psi);
                if (p != null)
                {
                    Log("Setup iniciado. O KitLugia aguardará o término para restaurar o registro.");
                    
                    // Task para monitorar o processo e restaurar o registro quando fechar
                    _ = Task.Run(async () => {
                        try
                        {
                            await p.WaitForExitAsync();
                            Log("Setup do Windows fechado. Restaurando EditionID original...");
                            SetEditionId(currentEditionId);
                            await DismountIso(isoPath);
                            Log("Processo de atualização finalizado.");
                        }
                        catch (Exception ex)
                        {
                            Log($"Erro no pós-setup: {ex.Message}");
                        }
                    });
                    
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log($"Erro crítico na atualização: {ex.Message}");
            }

            return false;
        }

        public struct WimEditionInfo
        {
            public int Index;
            public string Name;
            public string Architecture;
            public string EditionId;
            public string Version;

            public override string ToString() => $"{Name} ({Architecture} - {Version})";
        }

        // Parse colon-delimited key-value pairs from DISM output (locale-independent)
        private static List<string> ParseDismColonValues(string output)
        {
            var values = new List<string>();
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(line.Trim(), @"^(.+?)\s*:\s*(.+)$");
                if (!m.Success) continue;
                string key = m.Groups[1].Value.Trim();
                string val = m.Groups[2].Value.Trim();
                // Skip section header lines (e.g. "Details for image : install.wim")
                if (key.Contains("for image") || key.IndexOf("information", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (string.IsNullOrEmpty(val)) continue;
                values.Add(val);
            }
            return values;
        }

        // Parse wimlib info output: extracts values from key-value pairs (key: value format)
        private static List<string> ParseWimlibInfoValues(string output)
        {
            var values = new List<string>();
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // wimlib uses "key: value" format (colon, not equals)
                var m = Regex.Match(line.Trim(), @"^(.+?):\s+(.+)$");
                if (!m.Success) continue;
                string key = m.Groups[1].Value.Trim();
                string val = m.Groups[2].Value.Trim();
                // Skip section headers and metadata
                if (key.Contains("for image") || key.Contains("information", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("Image Count") || key.Contains("Version") || string.IsNullOrEmpty(val)) continue;
                values.Add(val);
            }
            return values;
        }

        public static async Task<List<WimEditionInfo>> GetIsoEditions(string isoPath)
        {
            var editions = new List<WimEditionInfo>();
            string drive = "";
            try 
            {
                drive = await MountIso(isoPath);
                if (string.IsNullOrEmpty(drive)) return editions;

                string wimPath = Path.Combine(drive, "sources", "install.wim");
                if (!File.Exists(wimPath)) wimPath = Path.Combine(drive, "sources", "install.esd");

                if (File.Exists(wimPath))
                {
                    // Usa wimlib-imagex (mais rápido que DISM, sem montagem)
                    string? wimlibPath = WinpeBuilder.FindBundledWimlib();
                    if (wimlibPath != null && File.Exists(wimlibPath))
                    {
                        var (_, output) = await RunProcessCaptured(wimlibPath, $"info \"{wimPath}\"");
                        if (string.IsNullOrEmpty(output))
                        {
                            Log("wimlib info retornou vazio.");
                            return editions;
                        }

                        // Parse wimlib output: each image starts with "Index: N"
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int currentIdx = 0;
                        string currentName = "";
                        foreach (var line in lines)
                        {
                            var idxMatch = Regex.Match(line.Trim(), @"^Index:\s+(\d+)$");
                            if (idxMatch.Success)
                            {
                                // Save previous entry if exists
                                if (currentIdx > 0 && !string.IsNullOrEmpty(currentName))
                                {
                                    editions.Add(new WimEditionInfo { Index = currentIdx, Name = currentName });
                                }
                                currentIdx = int.Parse(idxMatch.Groups[1].Value);
                                currentName = "";
                                continue;
                            }
                            if (currentIdx > 0 && string.IsNullOrEmpty(currentName))
                            {
                                var nameMatch = Regex.Match(line.Trim(), @"^Name:\s+(.+)$");
                                if (nameMatch.Success)
                                {
                                    currentName = nameMatch.Groups[1].Value.Trim();
                                }
                            }
                        }
                        // Save last entry
                        if (currentIdx > 0 && !string.IsNullOrEmpty(currentName))
                        {
                            editions.Add(new WimEditionInfo { Index = currentIdx, Name = currentName });
                        }
                    }
                    else
                    {
                        // Fallback: DISM (se wimlib não disponível)
                        Log("wimlib não encontrado, usando DISM como fallback...");
                        var (_, output) = await RunProcessCaptured("dism.exe", $"/Get-ImageInfo /ImageFile:\"{wimPath}\"");
                        var blocks = output.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var block in blocks)
                        {
                            var vals = ParseDismColonValues(block);
                            if (vals.Count < 2) continue;
                            if (!int.TryParse(vals[0], out int idx)) continue;
                            var info = new WimEditionInfo { Index = idx, Name = vals[1] };
                            editions.Add(info);
                        }
                    }
                }
            }
            catch (Exception ex) { Log($"Erro ao ler edições da ISO: {ex.Message}"); }
            finally { if (!string.IsNullOrEmpty(drive)) await DismountIso(isoPath); }
            
            return editions;
        }

        public static async Task<string> MountIso(string isoPath)
        {
            if (string.IsNullOrWhiteSpace(isoPath))
                return "";

            string fullPath;
            try { fullPath = Path.GetFullPath(isoPath); }
            catch (Exception ex)
            {
                Log($"Caminho de ISO inválido: {ex.Message}");
                return "";
            }
            if (!File.Exists(fullPath))
                return "";

            string safePath = fullPath.Replace("'", "''");
            string script = $"Mount-DiskImage -ImagePath '{safePath}' -PassThru | Get-Volume | Select-Object -ExpandProperty DriveLetter";
            string drv = await RunPowerShell(script);
            drv = drv.Trim();
            return drv.Length == 1 ? drv + ":" : "";
        }

        public static async Task DismountIso(string isoPath)
        {
            if (string.IsNullOrWhiteSpace(isoPath))
                return;

            string fullPath;
            try { fullPath = Path.GetFullPath(isoPath); }
            catch (Exception ex)
            {
                Log($"Caminho de ISO inválido para desmontagem: {ex.Message}");
                return;
            }
            string safePath = fullPath.Replace("'", "''");
            await RunPowerShell($"Dismount-DiskImage -ImagePath '{safePath}'");
        }

        private static async Task<string> RunPowerShell(string script)
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            process.Start();
            var readTask = process.StandardOutput.ReadToEndAsync();
            if (await Task.WhenAny(readTask, Task.Delay(30000)) != readTask)
            {
                try { process.Kill(); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                return "";
            }
            return await readTask;
        }

        public static string GetCurrentEditionId()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                return key?.GetValue("EditionID")?.ToString() ?? "Professional";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return "Professional"; }
        }

        public static void SetEditionId(string editionId)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", true);
                if (key != null)
                {
                    key.SetValue("EditionID", editionId);
                    Log($"Registro: EditionID alterado para {editionId}");
                }
            }
            catch (Exception ex) { Log($"Erro ao modificar EditionID no registro: {ex.Message}"); }
        }

        public static async Task<string?> LocateWinreWim()
        {
            Log("Localizando 'Doador' para Ponte (Winre/Boot.wim)...");
            
            // 1. Check common paths
            var paths = new List<string> {
                @"C:\Recovery\WindowsRE\winre.wim",
                @"C:\Windows\System32\Recovery\winre.wim"
            };
            foreach (var p in paths) if (File.Exists(p)) return p;

            // 2. ULTIMATE RECOURSE: Extract from local ISO
            return await FindWimInLocalIsos();
        }

        /// <summary>
        /// Busca recursivamente por qualquer .wim válido (>10MB) no diretório.
        /// Usado como fallback quando a extração do 7z não coloca o WIM no local esperado.
        /// </summary>
        private static string? FindWimRecursive(string directory)
        {
            try
            {
                if (!Directory.Exists(directory)) return null;
                foreach (var f in Directory.GetFiles(directory, "*.wim", new System.IO.EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = System.IO.FileAttributes.ReparsePoint
                }))
                    if (new FileInfo(f).Length > 10 * 1024 * 1024) return f;
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Tenta extrair archive 7z usando 7z.exe. Se falhar, tenta Expand-Archive (PowerShell).
        /// Busca recursivamente por .wim ao final. Loga exit code + stderr para debug.
        /// </summary>
        private static async Task<(bool success, string? wimPath)> TryExtract7z(string sevenZip, string archivePath, string outputDir)
        {
            string? foundWim = null;
            try
            {
                Log($"Extraindo: {archivePath}");
                var (extCode, extOut) = await RunProcessCaptured(sevenZip,
                    $"x \"{archivePath}\" -o{outputDir} -y", 180000);
                if (!string.IsNullOrWhiteSpace(extOut))
                    Log($"7z output: {extOut.Trim()}");
                if (extCode == 0)
                {
                    Log($"7z concluído (código {extCode}). Verificando WIM...");
                    foundWim = FindWimRecursive(outputDir);
                    if (foundWim != null)
                    {
                        Log($"WIM extraído com sucesso: {foundWim}");
                        return (true, foundWim);
                    }
                    Log("WIM não encontrado mesmo com código 0. Busca recursiva falhou.");
                }
                else
                    Log($"7z retornou código {extCode}. Tentando fallback...");
            }
            catch (Exception ex)
            {
                Log($"Exceção ao executar 7z: {ex.Message}");
            }

            // fallback: tenta via PowerShell (útil em máquinas sem 7z no PATH)
            try
            {
                var (psCode, psOut) = await RunProcessCaptured("powershell.exe",
                    $"-NoProfile -Command \"& {{ try {{ " +
                    $"$ext = '{outputDir}'; " +
                    $"if ('{archivePath}'.EndsWith('.zip')) {{ Expand-Archive -Path '{archivePath}' -DestinationPath $ext -Force; }} " +
                    $"else {{ & '{sevenZip}' x '{archivePath}' -o'$ext' -y }} " +
                    $"Write-Output 'OK' }} catch {{ Write-Error $_ }}}}\"", 180000);
                if (psCode == 0 && psOut?.Contains("OK") == true)
                {
                    Log("Fallback PowerShell concluído.");
                    foundWim = FindWimRecursive(outputDir) ?? foundWim;
                    if (foundWim != null)
                    {
                        Log($"WIM extraído via PowerShell: {foundWim}");
                        return (true, foundWim);
                    }
                }
                else
                    Log($"Fallback PowerShell falhou (código {psCode}): {psOut?.Trim()}");
            }
            catch (Exception ex)
            {
                Log($"Exceção no fallback PowerShell: {ex.Message}");
            }

            foundWim = FindWimRecursive(outputDir) ?? foundWim;
            return (foundWim != null, foundWim);
        }

        private static async Task<string?> FindWimInLocalIsos()
        {
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] searchPaths = { Path.Combine(userProfile, "Downloads"), Path.Combine(userProfile, "Desktop") };
                foreach (var folder in searchPaths.Where(Directory.Exists))
                {
                    var isos = Directory.GetFiles(folder, "*Strelec*.iso");
                    foreach (var iso in isos)
                    {
                        var (code, output) = await RunProcessCaptured("powershell.exe", $"-Command \"Mount-DiskImage -ImagePath '{iso}'\"");
                        if (code == 0)
                        {
                            await Task.Delay(2000);
                            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.CDRom && d.IsReady))
                            {
                                string wimPath = Path.Combine(drive.RootDirectory.FullName, "sources", "boot.wim");
                                if (File.Exists(wimPath))
                                {
                                    string cachePath = Path.Combine(Path.GetTempPath(), "kitlugia_donor_boot.wim");
                                    File.Copy(wimPath, cachePath, true);
                                    await RunProcessCaptured("powershell.exe", $"-Command \"Dismount-DiskImage -ImagePath '{iso}'\"");
                                    return cachePath;
                                }
                            }
                            await RunProcessCaptured("powershell.exe", $"-Command \"Dismount-DiskImage -ImagePath '{iso}'\"");
                        }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            return null;
        }

        private static string GetStrelecDistroPath(string description)
        {
            if (description.Contains("Ubuntu", StringComparison.OrdinalIgnoreCase)) return "\\Linux\\ubuntu";
            if (description.Contains("Kali", StringComparison.OrdinalIgnoreCase)) return "\\Linux\\kalilinux2019";
            if (description.Contains("Fedora", StringComparison.OrdinalIgnoreCase)) return "\\Linux\\fedora";
            if (description.Contains("Debian", StringComparison.OrdinalIgnoreCase)) return "\\Linux\\debian";
            return "\\Linux\\generic";
        }

        // ═══════════════════════════════════════════════════════════════════
        // PRE-SHRINK OPTIMIZER
        // Resolve o problema de discos pequenos onde o Diskpart não consegue
        // liberar espaço suficiente para criar a partição de instalação.
        // Estratégia: limpar arquivos que bloqueiam o shrink antes de tentar.
        // ═══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Resultado da análise de pré-shrink.
        /// </summary>
        public class PreShrinkAnalysis
        {
            public long FreeSpaceGB { get; set; }
            public long EstimatedGainGB { get; set; }
            public bool HibernationEnabled { get; set; }
            public bool PagefileOnC { get; set; }
            public bool SystemRestoreEnabled { get; set; }
            public bool VSSSnapshotsExist { get; set; }
            public long HibernationSizeGB { get; set; }
            public long PagefileSizeGB { get; set; }
            public long VSSSnapshotsSizeGB { get; set; }
            public List<string> Recommendations { get; set; } = new();
        }

        /// <summary>
        /// Analisa o disco C: e retorna o que pode ser feito para liberar espaço
        /// antes de tentar o shrink. Útil para o cenário de disco pequeno.
        /// </summary>
        public static PreShrinkAnalysis AnalyzeForPreShrink(string driveLetter = "C:")
        {
            var analysis = new PreShrinkAnalysis();
            string drive = driveLetter.TrimEnd('\\').TrimEnd(':');

            try
            {
                // Espaço livre atual
                var driveInfo = new DriveInfo(drive);
                analysis.FreeSpaceGB = driveInfo.AvailableFreeSpace / (1024L * 1024 * 1024);

                // Verificar hibernação
                string hiberfil = $@"{drive}:\hiberfil.sys";
                if (File.Exists(hiberfil))
                {
                    analysis.HibernationEnabled = true;
                    analysis.HibernationSizeGB = new FileInfo(hiberfil).Length / (1024L * 1024 * 1024);
                    analysis.EstimatedGainGB += analysis.HibernationSizeGB;
                    analysis.Recommendations.Add($"Desativar hibernação libera ~{analysis.HibernationSizeGB} GB (hiberfil.sys)");
                }

                // Verificar pagefile
                string pagefile = $@"{drive}:\pagefile.sys";
                if (File.Exists(pagefile))
                {
                    analysis.PagefileOnC = true;
                    analysis.PagefileSizeGB = new FileInfo(pagefile).Length / (1024L * 1024 * 1024);
                    // Pagefile não pode ser removido completamente, mas pode ser reduzido
                    if (analysis.PagefileSizeGB > 4)
                    {
                        analysis.EstimatedGainGB += analysis.PagefileSizeGB - 2; // Mantém 2GB mínimo
                        analysis.Recommendations.Add($"Reduzir pagefile libera ~{analysis.PagefileSizeGB - 2} GB");
                    }
                }

                // Verificar VSS snapshots (System Restore)
                string vssOutput = SystemUtils.RunExternalProcess("vssadmin", "list shadows /for=C:", hidden: true);
                if (!string.IsNullOrEmpty(vssOutput) && vssOutput.Contains("Shadow Copy Volume"))
                {
                    analysis.VSSSnapshotsExist = true;
                    analysis.VSSSnapshotsSizeGB = 2; // Estimativa conservadora
                    analysis.EstimatedGainGB += analysis.VSSSnapshotsSizeGB;
                    analysis.Recommendations.Add("Limpar pontos de restauração libera ~2 GB (VSS snapshots)");
                }

                // Verificar System Restore
                string srOutput = SystemUtils.RunExternalProcess("powershell",
                    $"-NoProfile -Command \"(Get-ComputerRestorePoint -ErrorAction SilentlyContinue) -ne $null\"",
                    hidden: true);
                analysis.SystemRestoreEnabled = srOutput?.Trim().Equals("True", StringComparison.OrdinalIgnoreCase) == true;

                if (analysis.Recommendations.Count == 0)
                    analysis.Recommendations.Add("Disco já está otimizado para shrink.");
            }
            catch (Exception ex)
            {
                Log($"PreShrinkAnalysis: {ex.Message}");
            }

            return analysis;
        }

        /// <summary>
        /// Executa a otimização pré-shrink: desativa hibernação, limpa VSS,
        /// e executa defrag para mover arquivos imóveis.
        /// Retorna quantos GB foram liberados.
        /// </summary>
        public static async Task<(long FreedGB, List<string> Log)> RunPreShrinkOptimizer(
            string driveLetter = "C:",
            bool disableHibernation = true,
            bool clearVSS = true,
            bool runDefrag = false,
            Action<string>? progress = null)
        {
            var log = new List<string>();
            long freedGB = 0;
            string drive = driveLetter.TrimEnd('\\').TrimEnd(':');

            progress?.Invoke("Iniciando otimização pré-shrink...");

            // 1. Desativar hibernação (libera hiberfil.sys — geralmente 4-16 GB)
            if (disableHibernation)
            {
                try
                {
                    progress?.Invoke("Desativando hibernação (libera hiberfil.sys)...");
                    string hiberfil = $@"{drive}:\hiberfil.sys";
                    long beforeSize = File.Exists(hiberfil) ? new FileInfo(hiberfil).Length : 0;

                    SystemUtils.RunExternalProcess("powercfg", "-h off", hidden: true);
                    await System.Threading.Tasks.Task.Delay(1000);

                    if (!File.Exists(hiberfil) && beforeSize > 0)
                    {
                        long freed = beforeSize / (1024L * 1024 * 1024);
                        freedGB += freed;
                        log.Add($"✅ Hibernação desativada: {freed} GB liberados");
                    }
                    else
                    {
                        log.Add("ℹ️ Hibernação já estava desativada ou hiberfil.sys não encontrado");
                    }
                }
                catch (Exception ex)
                {
                    log.Add($"⚠️ Erro ao desativar hibernação: {ex.Message}");
                }
            }

            // 2. Limpar VSS snapshots (System Restore points)
            if (clearVSS)
            {
                try
                {
                    progress?.Invoke("Limpando pontos de restauração (VSS)...");
                    SystemUtils.RunExternalProcess("vssadmin", "delete shadows /for=C: /all /quiet", hidden: true);
                    await System.Threading.Tasks.Task.Delay(500);
                    freedGB += 2; // Estimativa conservadora
                    log.Add("✅ Pontos de restauração limpos (~2 GB liberados)");
                }
                catch (Exception ex)
                {
                    log.Add($"⚠️ Erro ao limpar VSS: {ex.Message}");
                }
            }

            // 3. Limpar arquivos temporários do Windows
            try
            {
                progress?.Invoke("Limpando arquivos temporários...");
                string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                string userTemp = Path.GetTempPath();

                long tempFreed = 0;
                foreach (var dir in new[] { winTemp, userTemp })
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.EnumerateFiles(dir, "*", new System.IO.EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = System.IO.FileAttributes.ReparsePoint
                    }))
                    {
                        try { var fi = new FileInfo(file); tempFreed += fi.Length; File.Delete(file); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
                long tempGB = tempFreed / (1024L * 1024 * 1024);
                freedGB += tempGB;
                log.Add($"✅ Temporários limpos: {tempFreed / (1024L * 1024):N0} MB liberados");
            }
            catch (Exception ex)
            {
                log.Add($"⚠️ Erro ao limpar temporários: {ex.Message}");
            }

            // 4. Limpar cache do Windows Update
            try
            {
                progress?.Invoke("Limpando cache do Windows Update...");
                string wuCache = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "SoftwareDistribution", "Download");
                if (Directory.Exists(wuCache))
                {
                    long wuFreed = 0;
                    foreach (var file in Directory.EnumerateFiles(wuCache, "*", new System.IO.EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = System.IO.FileAttributes.ReparsePoint
                    }))
                    {
                        try { var fi = new FileInfo(file); wuFreed += fi.Length; File.Delete(file); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                    long wuGB = wuFreed / (1024L * 1024 * 1024);
                    freedGB += wuGB;
                    log.Add($"✅ Cache Windows Update: {wuFreed / (1024L * 1024):N0} MB liberados");
                }
            }
            catch (Exception ex)
            {
                log.Add($"⚠️ Erro ao limpar WU cache: {ex.Message}");
            }

            // 5. Defrag (opcional — move arquivos imóveis para o início do disco)
            if (runDefrag)
            {
                try
                {
                    progress?.Invoke($"Executando defrag em {drive}: (pode demorar)...");
                    // /U = mostra progresso, /V = verbose, /X = consolida espaço livre
                    SystemUtils.RunExternalProcess("defrag", $"{drive}: /U /X", hidden: false, waitForExit: false);
                    log.Add($"✅ Defrag iniciado em {drive}: (aguarde conclusão antes de shrink)");
                }
                catch (Exception ex)
                {
                    log.Add($"⚠️ Erro ao iniciar defrag: {ex.Message}");
                }
            }

            // 6. Verificar espaço livre após otimização
            try
            {
                var driveInfo = new DriveInfo(drive);
                long freeAfterGB = driveInfo.AvailableFreeSpace / (1024L * 1024 * 1024);
                log.Add($"📊 Espaço livre após otimização: {freeAfterGB} GB");
                progress?.Invoke($"Otimização concluída. Espaço livre: {freeAfterGB} GB");
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return (freedGB, log);
        }

        /// <summary>
        /// Verifica se há espaço suficiente para criar a partição de instalação.
        /// Se não houver, sugere executar o pre-shrink optimizer.
        /// </summary>
        public static (bool HasEnoughSpace, long FreeGB, long RequiredGB, string Message)
            CheckSpaceForInstallation(string driveLetter = "C:", int requiredGB = 12)
        {
            try
            {
                var driveInfo = new DriveInfo(driveLetter.TrimEnd('\\').TrimEnd(':'));
                long freeGB = driveInfo.AvailableFreeSpace / (1024L * 1024 * 1024);

                if (freeGB >= requiredGB)
                    return (true, freeGB, requiredGB,
                        $"✅ Espaço suficiente: {freeGB} GB livres (necessário: {requiredGB} GB)");

                // Analisa o que pode ser liberado
                var analysis = AnalyzeForPreShrink(driveLetter);
                long potentialFree = freeGB + analysis.EstimatedGainGB;

                if (potentialFree >= requiredGB)
                    return (false, freeGB, requiredGB,
                        $"⚠️ Espaço insuficiente ({freeGB} GB), mas é possível liberar ~{analysis.EstimatedGainGB} GB.\n" +
                        $"Execute o Otimizador Pré-Shrink antes de continuar.\n" +
                        string.Join("\n", analysis.Recommendations.Select(r => $"  • {r}")));

                return (false, freeGB, requiredGB,
                    $"❌ Espaço insuficiente: {freeGB} GB livres (necessário: {requiredGB} GB).\n" +
                    $"Mesmo após otimização, o ganho estimado é de apenas {analysis.EstimatedGainGB} GB.\n" +
                    $"Considere liberar espaço manualmente ou usar outro disco.");
            }
            catch (Exception ex)
            {
                return (false, 0, requiredGB, $"Erro ao verificar espaço: {ex.Message}");
            }
        }

        // ======================================================================
        // WINPE RUNTIME: PREPARAR PARTIÇÃO A E BOTAR NO WINPE
        // ======================================================================

        /// <summary>
        /// Fase 1 (Windows): Prepara WinPE via RAMDISK com paths curtos (C:\KL_WINPE\,
        /// sem espaços). boot.wim + boot.sdi + shrink_config.ini em C:\KL_WINPE\.
        /// </summary>
        public static async Task<(bool ok, string msg)> PrepareWinpeBoot(CancellationToken ct = default)
        {
            try
            {
                Log("========== PREPARANDO WINPE RAMDISK (C:\\KL_WINPE\\) ==========");

                string klWinpe = @"C:\KL_WINPE";
                Directory.CreateDirectory(klWinpe);
                string wimPath = Path.Combine(klWinpe, "boot.wim");
                string sdiPath = Path.Combine(klWinpe, "boot.sdi");

                // 1. Obter WinPE base (cache → GitHub → WinRE)
                Log("[1/4] Resolvendo WinPE base...");
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(wimPath))
                {
                    Log("WinPE base não encontrado. Baixando...");
                    var (baseOk, baseMsg, baseWim) = await WinpeBuilder.DownloadWinpeBaseAsync();
                    if (!baseOk || string.IsNullOrEmpty(baseWim))
                    {
                        Log($"Download falhou ({baseMsg}). Tentando WinRE...");
                        var (wrOk, wrMsg, wrWim) = await WinpeBuilder.UseWinreAsBaseAsync();
                        if (!wrOk || string.IsNullOrEmpty(wrWim))
                            return (false, $"Não foi possível obter WinPE base. Download: {baseMsg} | WinRE: {wrMsg}");
                        baseWim = wrWim;
                    }
                    Log($"Copiando base para {wimPath}");
                    File.Copy(baseWim!, wimPath, true);
                }

                // 2. Resolver boot.sdi
                Log("[2/4] Resolvendo boot.sdi...");
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(sdiPath))
                {
                    string? resolvedSdi = WinpeBuilder.ResolveBootSdi();
                    if (!string.IsNullOrEmpty(resolvedSdi))
                        File.Copy(resolvedSdi, sdiPath, true);
                    else
                        return (false, "boot.sdi não encontrado. Copie de C:\\Windows\\Boot\\DVD\\PCAT\\boot.sdi");
                }

                // 3. Customizar boot.wim com startnet.cmd (sem winpeshl.ini)
                Log("[3/4] Customizando boot.wim...");
                ct.ThrowIfCancellationRequested();

                string basePrepped = Path.Combine(klWinpe, "boot_base.wim");
                if (File.Exists(basePrepped))
                {
                    Log("boot_base.wim em cache encontrado. Copiando sem recustomizar...");
                    File.Copy(basePrepped, wimPath, true);
                }
                else
                {
                    string startnetContent = RamdiskStartnetCmd();
                    bool customOk = await WinpeBuilder.CustomizeWinpeWimFlatAsync(wimPath, startnetContent);
                    if (!customOk)
                        Log("Aviso: customização do boot.wim falhou. Usando startnet.cmd padrão.");
                    else
                        Log("boot.wim customizado com startnet.cmd e fundo azul removido.");

                    // Cache da primeira customização (evita DISM em próximas execuções)
                    try
                    {
                        File.Copy(wimPath, basePrepped, true);
                        Log($"boot_base.wim salvo em cache: {basePrepped}");
                    }
                    catch (Exception cacheEx)
                    {
                        Log($"Aviso: não foi possível salvar cache: {cacheEx.Message}");
                    }
                }

                // 4. Criar entrada BCD ramdisk (paths sem espaços)
                Log("[4/4] Criando entrada BCD ramdisk...");
                ct.ThrowIfCancellationRequested();
                string? guid = await CreateRamdiskEntry(
                    "KitLugia WinPE - Shrink", "C",
                    "\\KL_WINPE\\boot.wim",
                    "\\KL_WINPE\\boot.sdi");
                if (guid == null)
                    return (false, "Falha ao criar entrada BCD ramdisk para o WinPE.");

                Log($"\n✅ WinPE ramdisk preparado! GUID: {guid}");
                Log($"   boot.wim: {wimPath}");
                Log($"   boot.sdi:  {sdiPath}");
                Log($"   Use 'ScheduleWinpeShrink' para configurar o shrink e reiniciar.");

                return (true, $"WinPE ramdisk pronto em {klWinpe}. GUID: {guid}");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao preparar WinPE: {ex.Message}");
            }
        }

        /// <summary>
        /// Prepara WinPE a partir de um ISO customizado (sem shrink, só teste).
        /// Copia boot.wim do ISO para C:\KL_WINPE\custom_boot.wim, resolve boot.sdi,
        /// cria entrada BCD ramdisk e configura /bootsequence one-time.
        /// </summary>
        public static async Task<(bool ok, string msg, string? guid)> PrepareCustomWinpeBoot(string isoBootWimPath)
        {
            try
            {
                Log("========== PREPARANDO CUSTOM WINPE (ISO) ==========");

                string klWinpe = @"C:\KL_WINPE";
                Directory.CreateDirectory(klWinpe);

                // Copia boot.wim customizado
                string destWim = Path.Combine(klWinpe, "custom_boot.wim");
                File.Copy(isoBootWimPath, destWim, true);
                Log($"boot.wim custom copiado: {destWim}");

                // Resolve boot.sdi se necessário
                string sdiPath = Path.Combine(klWinpe, "boot.sdi");
                if (!File.Exists(sdiPath))
                {
                    string? resolvedSdi = WinpeBuilder.ResolveBootSdi();
                    if (!string.IsNullOrEmpty(resolvedSdi))
                        File.Copy(resolvedSdi, sdiPath, true);
                    else
                        return (false, "boot.sdi não encontrado. Copie de C:\\Windows\\Boot\\DVD\\PCAT\\boot.sdi", null);
                }

                // Cria entrada BCD (sem limpar entradas existentes do shrink)
                string? guid = await CreateRamdiskEntry(
                    "KitLugia WinPE Test", "C",
                    "\\KL_WINPE\\custom_boot.wim",
                    "\\KL_WINPE\\boot.sdi",
                    skipCleanup: true);

                if (guid == null)
                    return (false, "Falha ao criar entrada BCD para o WinPE custom.", null);

                // Configura bootsequence one-time
                await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                var (bsCode, _) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {guid}");
                Log($"Bootsequence configurado para Custom WinPE (código {bsCode}).");

                Log($"Custom WinPE pronto! GUID: {guid}");
                return (true, $"Custom WinPE pronto. GUID: {guid}\nO sistema será reiniciado em 10s para testar o WinPE.", guid);
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao preparar Custom WinPE: {ex.Message}", null);
            }
        }

        /// <summary>
        /// Remove entrada BCD do Custom WinPE (descrição "KitLugia WinPE Test")
        /// e deleta C:\KL_WINPE\custom_boot.wim.
        /// </summary>
        public static async Task<bool> RemoveCustomWinpe()
        {
            Log("=== Removendo Custom WinPE ===");
            int removed = 0;

            try
            {
                var guids = await FindBcdGuidsByText("KitLugia", "WinPE Test");
                foreach (var guid in guids)
                {
                    Log($"Removendo entrada BCD custom: {guid}");
                    var (delCode, _) = await RunProcessCaptured("bcdedit.exe", $"/delete {guid} /f");
                    if (delCode == 0) removed++;
                }
                Log($"Removidas {removed} entradas BCD custom WinPE.");
            }
            catch (Exception ex)
            {
                Log($"Aviso ao limpar BCD custom: {ex.Message}");
            }

            // Remove custom_boot.wim
            try
            {
                string customWim = @"C:\KL_WINPE\custom_boot.wim";
                if (File.Exists(customWim))
                {
                    File.Delete(customWim);
                    Log("custom_boot.wim deletado.");
                }
            }
            catch (Exception ex)
            {
                Log($"Aviso ao deletar custom_boot.wim: {ex.Message}");
            }

            return removed > 0;
        }

        /// <summary>
        /// startnet.cmd para RAMDISK: tenta X:\shrink_config.ini (injetado no WIM);
        /// fallback: unroll de volumes 1-10 com assign letter=Z.
        /// </summary>
        private static string RamdiskStartnetCmd(int embedDiskN = 0, int embedPartN = 0, long embedShrinkMB = 0)
        {
            long shrinkMb = embedShrinkMB > 0 ? embedShrinkMB : 10000;
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal enabledelayedexpansion");
            sb.AppendLine("wpeinit");
            sb.AppendLine("echo KitLugia WinPE - Shrink (RAMDISK)");
            sb.AppendLine("ping -n 5 127.0.0.1 > nul");
            sb.AppendLine();
sb.AppendLine("set SHRINK_MB=" + shrinkMb);
            sb.AppendLine();
            sb.AppendLine("rem --- METODO UNICO: scan por KL_SHRINK_TARGET.dat em todas as partiçoes ---");
            sb.AppendLine("rem O host grava o marcador na raiz do drive alvo antes de agendar. O WinPE");
            sb.AppendLine("rem descobre DISK/PART pelos numeros que o PROPRIO diskpart reporta durante");
            sb.AppendLine("rem o scan - nunca confia no WMI do host (discrepancia DISK/PART e o normal).");
            sb.AppendLine("echo Scanning for KL_SHRINK_TARGET.dat marker...");
            sb.AppendLine("set DISK_N=0");
            sb.AppendLine("set PART_N=0");
            sb.AppendLine("for /l %%d in (0,1,3) do (");
            sb.AppendLine("  for /l %%p in (1,1,8) do (");
            sb.AppendLine("    echo select disk %%d > X:\\mk.txt");
            sb.AppendLine("    echo select partition %%p >> X:\\mk.txt");
            sb.AppendLine("    echo assign letter=Z >> X:\\mk.txt");
            sb.AppendLine("    diskpart /s X:\\mk.txt >nul 2>&1");
            sb.AppendLine("    if exist Z:\\KL_SHRINK_TARGET.dat (");
            sb.AppendLine("      for /f \"tokens=1,2 delims==\" %%a in (Z:\\KL_SHRINK_TARGET.dat) do (");
            sb.AppendLine("        if /i \"%%a\"==\"SHRINK_MB\" set SHRINK_MB=%%b");
            sb.AppendLine("      )");
            sb.AppendLine("      set DISK_N=%%d & set PART_N=%%p");
            sb.AppendLine("      echo select volume Z > X:\\mr.txt");
            sb.AppendLine("      echo remove letter=Z >> X:\\mr.txt");
            sb.AppendLine("      diskpart /s X:\\mr.txt >nul 2>&1");
            sb.AppendLine("      echo Found marker: DISK=%%d PART=%%p SHRINK=!SHRINK_MB!");
            sb.AppendLine("      goto :run");
            sb.AppendLine("    )");
            sb.AppendLine("    echo select volume Z > X:\\mr.txt 2>nul");
            sb.AppendLine("    echo remove letter=Z >> X:\\mr.txt");
            sb.AppendLine("    diskpart /s X:\\mr.txt >nul 2>&1");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();
            sb.AppendLine("rem --- Nenhum marcador encontrado, erro + reboot ---");
            sb.AppendLine("echo ERROR: KL_SHRINK_TARGET.dat nao encontrado em nenhuma particao. Rebooting... > X:\\result.log");
            sb.AppendLine("echo Status: FAIL >> X:\\result.log");
            sb.AppendLine("wpeutil reboot");
            sb.AppendLine();
            sb.AppendLine(":run");
            sb.AppendLine("if \"!PART_N!\"==\"0\" ( echo ERROR: Target partition not found. Rebooting... & wpeutil reboot )");
            sb.AppendLine("echo select disk !DISK_N! > X:\\s.txt");
            sb.AppendLine("echo select partition !PART_N! >> X:\\s.txt");
            sb.AppendLine("echo assign letter=Z >> X:\\s.txt");
            sb.AppendLine("echo shrink desired=!SHRINK_MB! >> X:\\s.txt");
            sb.AppendLine("echo remove letter=Z >> X:\\s.txt");
            sb.AppendLine("diskpart /s X:\\s.txt");
            sb.AppendLine("echo Shrink done. Writing persistent log...");
            sb.AppendLine("echo [KitLugia WinPE Shrink] > X:\\result.log");
            sb.AppendLine("echo Status: OK >> X:\\result.log");
            sb.AppendLine("echo Disk: !DISK_N! Part: !PART_N! Size: !SHRINK_MB!MB >> X:\\result.log");
            sb.AppendLine("echo select disk !DISK_N! > X:\\l.txt");
            sb.AppendLine("echo select partition !PART_N! >> X:\\l.txt");
            sb.AppendLine("echo assign letter=Z >> X:\\l.txt");
            sb.AppendLine("diskpart /s X:\\l.txt >nul 2>&1");
            sb.AppendLine("if exist Z:\\ (");
            sb.AppendLine("  copy /y X:\\result.log Z:\\KitLugia_WinPE_Log.txt >nul");
            sb.AppendLine("  if exist Z:\\KL_SHRINK_TARGET.dat del /f /q Z:\\KL_SHRINK_TARGET.dat >nul 2>&1");
            sb.AppendLine("  echo select volume Z > X:\\lr.txt");
            sb.AppendLine("  echo remove letter=Z >> X:\\lr.txt");
            sb.AppendLine("  diskpart /s X:\\lr.txt >nul 2>&1");
            sb.AppendLine("  echo Log saved to Z:\\KitLugia_WinPE_Log.txt");
            sb.AppendLine(") else (");
            sb.AppendLine("  echo WARNING: Could not reassign Z: for persistent log");
            sb.AppendLine(")");
            sb.AppendLine("echo Rebooting...");
            sb.AppendLine("wpeutil reboot");
            return sb.ToString();
        }

        /// <summary>
        /// Gera o script PowerShell do shrink (shrink.ps1) — usa o módulo Storage
        /// (Get-PartitionSupportedSize / Resize-Partition) em vez de diskpart.
        /// Muito mais confiável: objetos estruturados, erros claros, sem parsing pt-BR/en-US.
        /// O startnet.cmd gerado chama este script; diskpart fica apenas como fallback.
        /// </summary>
        private static string GenerateShrinkPs1(int embedDiskN, int embedPartN, long embedShrinkMB)
        {
            // PS1 com UI em tela cheia (estilo PreOS do EaseUS): tela preta, cabecalho do Kit
            // no topo, painel de informacoes, etapas com status e log ao vivo.
            // Roda via winpeshl.ini [LaunchApps] - sem cmd, sem shell, sem menu WinRE.
            // TUDO em ASCII (o arquivo e gravado com Encoding.ASCII) e SEM aspas duplas
            // no PS1 (aspas simples do PowerShell) para nao precisar de escape no C#.
            var sb = new StringBuilder();
            sb.Append(@"# ============================================================
#  KitLugia WinPE Shrink - UI em tela cheia (estilo PreOS)
# ============================================================
$ErrorActionPreference = 'Stop'
$LogFile = 'C:\KitLugia_WinPE_Log.txt'
try { $Host.UI.RawUI.WindowTitle = 'KitLugia - Operacao de Disco' } catch { }
try { mode con: cols=110 lines=40 | Out-Null } catch { }

$script:Info = [ordered]@{
    Alvo       = 'procurando...'
    Tamanho    = '-'
    Pedido     = '-'
    Encolhivel = '-'
    Resultado  = '-'
}
$script:Steps = New-Object System.Collections.Generic.List[object]
$script:Logs  = New-Object System.Collections.Generic.List[string]
$script:FinalMsg  = ''
$script:FinalOk   = $false
$script:Countdown = ''

$Result = [ordered]@{
    Tool = 'powershell-storage'; Status = 'STARTED';
    Disk = $null; Part = $null; RequestedMB = $null; ActualMB = $null;
    Error = $null; Timestamp = (Get-Date -Format s)
}

function Add-Step([string]$t) {
    $script:Steps.Add([pscustomobject]@{ T = $t; S = ' '; D = '' }) | Out-Null
}
function Set-Step([int]$i, [string]$s, [string]$d) {
    $script:Steps[$i].S = $s
    if ($d) { $script:Steps[$i].D = $d }
    Draw
}
function Write-Log([string]$m) {
    $line = ('[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $m)
    $script:Logs.Add($line)
    while ($script:Logs.Count -gt 10) { $script:Logs.RemoveAt(0) }
    try { Add-Content -Path $LogFile -Value $line -ErrorAction SilentlyContinue } catch { }
    Draw
}
function Draw {
    try { Clear-Host } catch { }
    $w = 100
    $r = '=' * $w
    Write-Host ''
    Write-Host $r -ForegroundColor DarkCyan
    Write-Host ('   KITLUGIA  -  OPERACAO DE DISCO  (WinPE)').PadRight($w) -ForegroundColor White
    Write-Host $r -ForegroundColor DarkCyan
    Write-Host ''
    foreach ($k in $script:Info.Keys) {
        Write-Host ('   {0}: {1}' -f ('' + $k).PadRight(11), $script:Info[$k]).PadRight($w) -ForegroundColor Gray
    }
    Write-Host ''
    foreach ($s in $script:Steps) {
        $tag = ('[' + $s.S + ']').PadRight(8)
        $c = 'Gray'
        if ($s.S -eq 'OK')   { $c = 'Green' }
        if ($s.S -eq 'ERRO') { $c = 'Red' }
        if ($s.S -eq '..')   { $c = 'Yellow' }
        $txt = ('   {0}{1}' -f $tag, $s.T)
        if ($s.D) { $txt = $txt + '  -  ' + $s.D }
        Write-Host $txt.PadRight($w) -ForegroundColor $c
    }
    Write-Host ''
    Write-Host ('   log:').PadRight($w) -ForegroundColor DarkGray
    foreach ($l in $script:Logs) {
        Write-Host ('   ' + $l).PadRight($w) -ForegroundColor DarkGray
    }
    if ($script:FinalMsg) {
        Write-Host ''
        $c = 'Yellow'; if ($script:FinalOk) { $c = 'Green' }
        Write-Host ('   ' + $script:FinalMsg).PadRight($w) -ForegroundColor $c
    }
    if ($script:Countdown) {
        Write-Host ('   ' + $script:Countdown).PadRight($w) -ForegroundColor Cyan
    }
}
function Save-And-Reboot([bool]$ok) {
    try {
        $Result.Timestamp = (Get-Date -Format s)
        $Result | ConvertTo-Json | Set-Content -Path 'C:\KitLugia_Shrink_Result.json' -Force
        $winVol = Get-Volume -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (Test-Path (Join-Path $_.Path 'Windows\System32\config\SOFTWARE')) }
        if ($winVol) {
            $Result | ConvertTo-Json | Set-Content -Path (Join-Path $winVol.Path 'KitLugia_Shrink_Result.json') -Force
            Remove-Item -Force (Join-Path $winVol.Path 'KL_SHRINK_TARGET.dat') -ErrorAction SilentlyContinue
        }
    } catch { Write-Log ('Aviso ao salvar resultado: ' + $_) }
    Set-Step 5 'OK'
    Set-Step 6 '..'
    for ($i = 10; $i -ge 1; $i--) {
        $script:Countdown = ('reiniciando em {0}s...' -f $i)
        Draw
        Start-Sleep 1
    }
    wpeutil reboot
}

# ---- etapas fixas (0..6) ----
Add-Step 'wpeinit / ambiente WinPE'
Add-Step 'Modulo Storage'
Add-Step 'Alvo (disco / particao)'
Add-Step 'Espaco encolhivel (querymax)'
Add-Step 'Encolhendo particao'
Add-Step 'Gravando resultado'
Add-Step 'Reiniciando'
Set-Step 0 'OK'

try {
    Import-Module Storage -ErrorAction Stop
    Set-Step 1 'OK'
    Write-Log 'Modulo Storage carregado.'
} catch {
    Set-Step 1 'ERRO'
    Write-Log ('FATAL: modulo Storage indisponivel: ' + $_)
    $Result.Status = 'NO_STORAGE_MODULE'; $Result.Error = ('' + $_)
    $script:FinalOk = $false
    $script:FinalMsg = 'ERRO: modulo Storage ausente neste WinPE. Nada foi alterado.'
    Save-And-Reboot $false
    exit 1
}

# ---- 1. Resolver alvo: embed > X:\shrink_config.ini > marcador > scan Windows ----
Set-Step 2 '..'
$diskN = {embedDisk}; $partN = {embedPart}; $shrinkMb = {embedMb}
$source = 'embedded'

if ($partN -le 0 -or $shrinkMb -le 0) {
    Write-Log 'Valores embed incompletos - lendo X:\shrink_config.ini...'
    if (Test-Path 'X:\shrink_config.ini') {
        Get-Content 'X:\shrink_config.ini' | ForEach-Object {
            $k,$v = $_ -split '=',2
            switch ($k) {
                'DISK_N'    { if ([int]$v -ge 0) { $diskN = [int]$v } }
                'PART_N'    { if ([int]$v -gt 0) { $partN = [int]$v } }
                'SHRINK_MB' { if ([long]$v -gt 0) { $shrinkMb = [long]$v } }
            }
        }
        $source = 'config-ini'
    }
}

if ($partN -le 0) {
    Write-Log 'Ainda sem alvo - procurando KL_SHRINK_TARGET.dat nos volumes...'
    foreach ($vol in (Get-Volume -ErrorAction SilentlyContinue | Where-Object DriveLetter)) {
        $marker = ('{0}:\KL_SHRINK_TARGET.dat' -f $vol.DriveLetter)
        if (Test-Path $marker) {
            $p = Get-Partition -DriveLetter $vol.DriveLetter -ErrorAction SilentlyContinue
            if ($p) { $diskN = $p.DiskNumber; $partN = $p.PartitionNumber }
            Get-Content $marker | ForEach-Object {
                $k,$v = $_ -split '=',2
                if ($k -eq 'SHRINK_MB') { $shrinkMb = [long]$v }
            }
            $source = 'marker'
            break
        }
    }
}

if ($partN -le 0) {
    Write-Log 'Ultimo recurso: escaneando por particao Windows...'
    foreach ($p in (Get-Partition -ErrorAction SilentlyContinue)) {
        try {
            $vol = $p | Get-Volume -ErrorAction SilentlyContinue
            if ($vol -and (Test-Path (Join-Path $vol.Path 'Windows\System32\config\SOFTWARE'))) {
                $diskN = $p.DiskNumber; $partN = $p.PartitionNumber; $source = 'scan-windows'
                break
            }
        } catch { }
    }
}

$Result.Disk = $diskN; $Result.Part = $partN; $Result.RequestedMB = $shrinkMb
Write-Log ('Alvo resolvido via ' + $source + ' : disco=' + $diskN + ' part=' + $partN + ' shrink=' + $shrinkMb + 'MB')

if ($partN -le 0) {
    Set-Step 2 'ERRO' 'nenhuma particao alvo encontrada'
    $Result.Status = 'NO_TARGET'; $Result.Error = 'nenhuma particao alvo encontrada'
    $script:FinalOk = $false
    $script:FinalMsg = 'ERRO: nenhuma particao alvo encontrada. Nada foi alterado.'
    Save-And-Reboot $false
    exit 1
}

$script:Info['Alvo'] = ('Disco {0}, Particao {1}' -f $diskN, $partN)
Set-Step 2 'OK'
# ---- 2. Validar com querymax REAL ----
Set-Step 3 '..'
try {
    $partition = Get-Partition -DiskNumber $diskN -PartitionNumber $partN -ErrorAction Stop
    $supported = $partition | Get-PartitionSupportedSize -ErrorAction Stop
    $curSize   = [long]$partition.Size
    $sizeMin   = [long]$supported.SizeMin
    $maxShrinkBytes = $curSize - $sizeMin
    $maxShrinkMb     = [math]::Floor($maxShrinkBytes / 1MB)

    $script:Info['Tamanho']    = ('{0:N1} GB' -f ($curSize / 1GB))
    $script:Info['Encolhivel'] = ('{0} MB' -f $maxShrinkMb)
    $script:Info['Pedido']     = ('{0} MB' -f $shrinkMb)
    Write-Log ('Particao: ' + [math]::Round($curSize/1GB,1) + ' GB | Minimo pos-shrink: ' + [math]::Round($sizeMin/1GB,1) + ' GB | Encolhivel: ' + $maxShrinkMb + ' MB')
    Set-Step 3 'OK'
} catch {
    Set-Step 3 'ERRO'
    Write-Log ('FATAL ao consultar particao: ' + $_)
    $Result.Status = 'QUERY_FAIL'; $Result.Error = ('' + $_)
    $script:FinalOk = $false
    $script:FinalMsg = 'ERRO ao consultar a particao. Nada foi alterado.'
    Save-And-Reboot $false
    exit 1
}

if ($maxShrinkMb -lt 100) {
    Write-Log 'FATAL: espaco encolhivel insuficiente (<100 MB).'
    $Result.Status = 'INSUFFICIENT_SPACE'; $Result.Error = ('encolhivel=' + $maxShrinkMb + 'MB < 100MB')
    $script:FinalOk = $false
    $script:FinalMsg = ('ERRO: espaco encolhivel insuficiente (' + $maxShrinkMb + ' MB). Nada foi alterado.')
    Save-And-Reboot $false
    exit 1
}

$actualShrinkMb = [math]::Min($shrinkMb, $maxShrinkMb)
if ($actualShrinkMb -lt $shrinkMb) {
    Write-Log ('AVISO: pediu ' + $shrinkMb + 'MB mas so da ' + $actualShrinkMb + 'MB. Encolhendo o maximo possivel.')
}
$script:Info['Pedido'] = ('{0} MB (maximo real: {1} MB)' -f $shrinkMb, $actualShrinkMb)

$newSizeBytes = $curSize - ($actualShrinkMb * 1MB)

# ---- 3. Executar o shrink ----
Set-Step 4 '..' ('encolhendo para {0:N1} GB...' -f ($newSizeBytes / 1GB))
try {
    Resize-Partition -DiskNumber $diskN -PartitionNumber $partN -Size $newSizeBytes -ErrorAction Stop
} catch {
    Set-Step 4 'ERRO'
    Write-Log ('FATAL no Resize-Partition: ' + $_)
    $Result.Status = 'RESIZE_FAIL'; $Result.Error = ('' + $_)
    $script:FinalOk = $false
    $script:FinalMsg = 'ERRO ao encolher a particao. Verifique o log.'
    Save-And-Reboot $false
    exit 1
}

# ---- 4. Verificar resultado ----
$after = Get-Partition -DiskNumber $diskN -PartitionNumber $partN
$delta = [math]::Round(($curSize - [long]$after.Size) / 1MB)
Write-Log ('SUCESSO: particao reduziu ' + $delta + ' MB (pedido: ' + $shrinkMb + 'MB).')
Set-Step 4 'OK' ('reduziu ' + $delta + ' MB')

$Result.Status = 'OK'; $Result.ActualMB = $delta
$script:Info['Resultado'] = ('-{0} MB (pedido: {1} MB)' -f $delta, $shrinkMb)
$script:FinalOk = $true
$script:FinalMsg = ('CONCLUIDO: particao reduziu ' + $delta + ' MB.')

# ---- 5. Gravar resultado + reboot ----
Set-Step 5 '..'
Save-And-Reboot $true
");
            // Rede de seguranca definitiva: se o script sair por QUALQUER caminho que nao
            // passou por Save-And-Reboot (ex.: excecao fora do try, Ctrl+C, host matando),
            // o finally garante o reboot. Sem isso o PE ficaria na tela cheia para sempre
            // (winpeshl so' continua quando o processo termina - doc oficial).
            sb.Append(@"
finally {
    if (-not $script:FinalOk) {
        Write-Log 'finalizacao de emergencia: reiniciando para nao deixar o PE parado.'
    }
    Start-Sleep 3
    wpeutil reboot
}
");
            return sb.ToString()
                .Replace("{embedDisk}", embedDiskN.ToString())
                .Replace("{embedPart}", embedPartN.ToString())
                .Replace("{embedMb}", embedShrinkMB.ToString());
        }

        /// <summary>
        /// Fase 2 (dentro do WinPE): Continua o shrink com a partição offline
        /// </summary>
        public static async Task<(bool ok, string msg)> ContinueShrinkInWinpe(string targetDrive, long targetSizeMB, CancellationToken ct = default)
        {
            try
            {
                Log("========== CONTINUANDO SHRINK NO WINPE (FASE 2) ==========");
                string drive = targetDrive.Replace(":", "");

                // Diskpart script completo
                var dp = new StringBuilder();
                dp.AppendLine($"select volume {drive}");

                // Tenta shrink querymax primeiro
                dp.AppendLine("shrink querymax");

                // Executa o shrink
                dp.AppendLine($"shrink desired={targetSizeMB}");

                // Cria partição B
                dp.AppendLine("create partition primary");
                dp.AppendLine("format fs=ntfs quick label=KITLUGIA_BOOT");
                dp.AppendLine("assign letter=B");
                dp.AppendLine("exit");

                string scriptPath = Path.Combine(Path.GetTempPath(), "winpe_shrink.txt");
                File.WriteAllText(scriptPath, dp.ToString());
                var (code, output) = await RunProcessCaptured("diskpart.exe", $"/s \"{scriptPath}\"");
                File.Delete(scriptPath);

                Log($"Diskpart concluído (código {code})");
                Log(output);

                return (code == 0, output);
            }
            catch (Exception ex)
            {
                return (false, $"Erro no shrink WinPE: {ex.Message}");
            }
        }

        /// <summary>
        /// Verifica se o WinPE ramdisk está pronto (C:\KL_WINPE\boot.wim existe).
        /// </summary>
        public static bool IsWinpeReady()
        {
            try { return File.Exists(@"C:\KL_WINPE\boot.wim"); }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        /// <summary>
        /// Remove todos os artefatos do WinPE: entradas BCD ramdisk, pasta C:\KL_WINPE\, config e marcadores.
        /// </summary>
        public static async Task<bool> RemoveWinpeAsync()
        {
            Log("=== Removendo WinPE ===");
            int removed = 0;

            // 1. Remove TODAS as entradas BCD KitLugia WinPE (qualquer formato: espaços, underscores, hífens)
            try
            {
                var guids = await FindBcdGuidsByText("KitLugia", "WinPE");
                foreach (var guid in guids)
                {
                    Log($"Removendo entrada BCD: {guid}");
                    var (delCode, _) = await RunProcessCaptured("bcdedit.exe", $"/delete {guid} /f");
                    if (delCode == 0) removed++;
                    else Log($"  Aviso: falha ao deletar {guid} (código {delCode})");
                }

                // Só remove {ramdiskoptions} se NENHUMA outra entrada KitLugia WinPE restar
                // (se falhou ao remover alguma, mantém {ramdiskoptions} para não quebrar o boot)
                var (checkCode, checkOut) = await RunProcessCaptured("bcdedit.exe", "/enum all");
                if (checkCode == 0 && !checkOut.Contains("KitLugia", StringComparison.OrdinalIgnoreCase))
                {
                    var (rcCode, _) = await RunProcessCaptured("bcdedit.exe", "/delete {ramdiskoptions} /f");
                    if (rcCode == 0) Log("{ramdiskoptions} removido.");
                }
                Log($"Removidas {removed} entradas BCD KitLugia WinPE.");
            }
            catch (Exception ex)
            {
                Log($"Aviso ao limpar BCD: {ex.Message}");
            }

            // 5. Restaura timeout original do BCD
            try
            {
                if (File.Exists(BcdTimeoutSaveFile))
                {
                    string savedTimeout = await File.ReadAllTextAsync(BcdTimeoutSaveFile);
                    if (int.TryParse(savedTimeout.Trim(), out int timeoutVal))
                    {
                        var (rtCode, _) = await RunProcessCaptured("bcdedit.exe", $"/timeout {timeoutVal}");
                        Log($"Timeout BCD restaurado para {timeoutVal}s (código {rtCode}).");
                    }
                    File.Delete(BcdTimeoutSaveFile);
                }
            }
            catch (Exception ex)
            {
                Log($"Aviso ao restaurar timeout BCD: {ex.Message}");
            }

            // 6. Deleta C:\KL_WINPE\
            try
            {
                if (Directory.Exists(@"C:\KL_WINPE"))
                {
                    Directory.Delete(@"C:\KL_WINPE\", true);
                    Log(@"C:\KL_WINPE\ deletado.");
                }
            }
            catch (Exception ex)
            {
                Log($"Aviso ao deletar KL_WINPE: {ex.Message}");
            }

            // 3. Deleta config em Program Files
            try
            {
                string cfgDir = Path.Combine(KitLugiaInstallPath, "WinPE");
                if (Directory.Exists(cfgDir))
                {
                    var cfgFiles = Directory.GetFiles(cfgDir, "*.*");
                    foreach (var f in cfgFiles)
                    {
                        try { File.Delete(f); Log($"Deletado: {f}"); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Aviso ao limpar config: {ex.Message}");
            }

            // 4. Limpa marcadores KL_SHRINK_TARGET.dat em todas as unidades
            CleanupShrinkMarker();

            Log("=== Remocao WinPE concluida ===");
            return true;
        }

        private static string WinpeConfigDir => Path.Combine(KitLugiaInstallPath, "WinPE");
        private static string WinpeConfigIni => Path.Combine(WinpeConfigDir, "shrink_config.ini");
        private static string WinpeBootWim => Path.Combine(WinpeConfigDir, "boot.wim");
        private static string WinpeBootSdi => Path.Combine(WinpeConfigDir, "boot.sdi");

        /// <summary>
        /// Escreve o arquivo de config no mesmo diretório do boot.wim, agenda o boot via WinPE e reinicia.
        /// O boot.wim deve existir (criado por PrepareWinpeBoot).
        /// </summary>
        // Detecta DISK_N e PART_N de uma letra de unidade via diskpart.
        /// <summary>
        /// Coleta múltiplos identificadores de partição via wmic + diskpart + vol + DriveInfo.
        /// Usa wmic Win32_LogicalDiskToPartition (fim-to-fim associativo, sem parsing frágil de tabela textual).
        /// PART_OFFSET é o identificador físico mais confiável — nunca muda entre Windows e WinPE.
        /// </summary>
        private static (int disk, int part, long offset, long size, string serial, string label) GetDiskPartitionInfo(string driveLetter)
        {
            int disk = -1, part = -1;
            long offset = 0, size = 0;
            string serial = "", label = "", dl = driveLetter.Replace(":", "").Trim();
            long knownSize = 0;

            // 0: DriveInfo → tamanho total da partição
            try { knownSize = new DriveInfo($"{dl}\\").TotalSize; Log($"GetDiskPartitionInfo: DriveInfo size={knownSize}"); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // 1: WMI → método primário para DISK_N/PART_N + metadados
            // Usa ASSOCIATORS OF: Win32_LogicalDisk → Win32_DiskPartition (funciona mesmo se o volume já tem letra C:)
            try
            {
                var scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                Log($"GetDiskPartitionInfo: consultando WMI para letra {dl}:");

                // 1a: ASSOCIATORS → obtém disco/partição física a partir da letra da unidade
                using (var searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery($"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID=\"{dl}:\"}} WHERE AssocClass=Win32_LogicalDiskToPartition")))
                {
                    foreach (ManagementObject dp in searcher.Get())
                    {
                        var di = dp["DiskIndex"];
                        var idx = dp["Index"];
                        if (di != null) disk = Convert.ToInt32(di);
                        if (idx != null) part = Convert.ToInt32(idx) + 1; // Index é 0-based
                        var so = dp["StartingOffset"];
                        if (so != null) offset = Convert.ToInt64(so);
                        var sz = dp["Size"];
                        if (sz != null) size = Convert.ToInt64(sz);
                        Log($"GetDiskPartitionInfo (WMI associators): DISK={disk} PART={part} Offset={offset} Size={size}");
                        break;
                    }
                }

                // 1b: Win32_LogicalDisk → VolumeSerialNumber e VolumeName
                using (var searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery($"SELECT * FROM Win32_LogicalDisk WHERE DeviceID = \"{dl}:\"")))
                {
                    foreach (ManagementObject lo in searcher.Get())
                    {
                        var sn = lo["VolumeSerialNumber"];
                        if (sn != null) serial = sn.ToString() ?? "";
                        var nm = lo["VolumeName"];
                        if (nm != null) label = nm.ToString() ?? "";
                        Log($"GetDiskPartitionInfo (WMI logical): Serial={serial} Label={label}");
                        break;
                    }
                }
            }
            catch (Exception wmiEx)
            {
                Log($"GetDiskPartitionInfo: WMI exception: {wmiEx.Message}");
            }

            // 2: Fallback DISKPART SCAN (se WMI falhou)
            // Nota: assign letter=Z funciona no WinPE (volume sem letra), mas FALHA no Windows live
            // porque o volume já tem letra C:. Este fallback é útil apenas se WMI não estiver disponível.
            if (disk < 0 || part < 0)
            {
                Log("GetDiskPartitionInfo: WMI falhou, tentando fallback diskpart scan...");
                try
                {
                    // Tenta limpar Z: residual antes de começar
                    RunDiskpartScript("select volume Z\r\nremove letter=Z\r\n");
                    for (int d = 0; d <= 7; d++)
                    {
                        for (int p = 1; p <= 8; p++)
                        {
                            RunDiskpartScript($"select disk {d}\r\nselect partition {p}\r\nassign letter=Z\r\n");
                            if (System.IO.Directory.Exists(@"Z:\") && System.IO.File.Exists(@"Z:\Windows\System32\config\SOFTWARE"))
                            {
                                disk = d; part = p;
                                Log($"GetDiskPartitionInfo (diskpart fallback): Windows encontrado DISK={d} PART={p}");
                                RunDiskpartScript("select volume Z\r\nremove letter=Z\r\n");
                                d = 99; break;
                            }
                            RunDiskpartScript("select volume Z\r\nremove letter=Z\r\n");
                        }
                        if (d == 99) break;
                    }
                }
                catch (Exception scanEx)
                {
                    Log($"GetDiskPartitionInfo: diskpart fallback exception: {scanEx.Message}");
                }
            }

            // Fallback size
            if (size == 0) size = knownSize;

            Log($"GetDiskPartitionInfo final: {dl}: -> DISK={disk} PART={part} OFFSET={offset} SIZE={size} SERIAL={serial} LABEL=\"{label}\"");
            return (disk, part, offset, size, serial, label);
        }

        /// <summary>
        /// Executa um script diskpart curto e descarta saída.
        /// </summary>
        private static void RunDiskpartScript(string script)
        {
            try
            {
                string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kl_gpi_tmp.txt");
                System.IO.File.WriteAllText(path, script);
                var psi = new System.Diagnostics.ProcessStartInfo("diskpart.exe", $"/s \"{path}\"")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc != null) { proc.StandardOutput.ReadToEnd(); proc.WaitForExit(15000); }
                try { System.IO.File.Delete(path); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private static async Task<(int disk, int part, long offset, long size, string serial, string label)> GetDiskPartitionInfoAsync(string driveLetter)
        {
            return await Task.Run(() => GetDiskPartitionInfo(driveLetter));
        }

        /// <summary>
        /// Salva o timeout BCD original antes de modificá-lo.
        /// Usado para restaurar após remoção do WinPE.
        /// </summary>
        private static async Task SaveOriginalBcdTimeout()
        {
            try
            {
                var dir = Path.GetDirectoryName(BcdTimeoutSaveFile);
                if (dir != null) Directory.CreateDirectory(dir);

                var (code, output) = await RunProcessCaptured("bcdedit.exe", "/enum {bootmgr}");
                if (code == 0)
                {
                    // Ex: "timeout            0"
                    var match = Regex.Match(output, @"timeout\s+(\d+)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        string val = match.Groups[1].Value;
                        await File.WriteAllTextAsync(BcdTimeoutSaveFile, val);
                        Log($"Timeout original do BCD salvo: {val}s");
                        return;
                    }
                }
                // Se não encontrar timeout (padrão não definido), assume 0
                await File.WriteAllTextAsync(BcdTimeoutSaveFile, "0");
                Log("Timeout BCD não encontrado em {bootmgr}, assumindo 0.");
            }
            catch (Exception ex)
            {
                Log($"Aviso ao salvar timeout BCD: {ex.Message}");
            }
        }

        /// <summary>
        /// Verifica que TUDO está no lugar ANTES de agendar o reboot. Sem isso, o
        /// Windows reinicia, o WinPE sobe e nao encontra o script/config — e o usuario
        /// vebo uma tela preta sem nenhuma explicacao.
        ///
        /// Inspirado no CUILogic::StartPreOSTask do EaseUS (IsFileValid + CheckRecoverDataValid):
        /// se algo invalido, ele NAO reinicia e mostra o erro.
        ///
        /// Implementado em 03/10/2026 (docs/KITLUGIA_PREOS_GAPS.md §4, item B).
        /// </summary>
        public static async Task<(bool ok, string report)> PreOSPreflightAsync(
            string wimPath,
            string bcdGuid,
            string targetDrive,
            string? markerPath = null)
        {
            var fails = new List<string>();
            var warns = new List<string>();
            string drive = targetDrive.Replace(":", string.Empty).Trim();

            // 1. O WIM existe, tem conteudo e abre?
            try
            {
                if (!File.Exists(wimPath))
                {
                    fails.Add($"WIM nao encontrado: {wimPath}");
                }
                else
                {
                    var fi = new FileInfo(wimPath);
                    if (fi.Length < 1024)
                        fails.Add($"WIM corrompido/truncado ({fi.Length} bytes): {wimPath}");
                    else
                    {
                        await using var fs = File.OpenRead(wimPath);
                        var magic = new byte[8];
                        int read = await fs.ReadAsync(magic, 0, 8);
                        // Assinatura WIM = "MSWIM\0\0" em ASCII
                        string sig = Encoding.ASCII.GetString(magic, 0, Math.Max(read, 0));
                        if (!sig.StartsWith("MSWIM", StringComparison.Ordinal))
                            fails.Add($"Arquivo nao parece um WIM (assinatura invalida: '{sig}').");
                    }
                }
            }
            catch (Exception ex)
            {
                fails.Add($"Falha ao ler o WIM: {ex.Message}");
            }

            // 2. O boot.sdi existe? Sem ele o ramdisk nao inicializa.
            string sdi = Path.Combine(Path.GetDirectoryName(wimPath) ?? @"C:\KL_WINPE", "boot.sdi");
            if (!File.Exists(sdi))
                fails.Add($"boot.sdi nao encontrado: {sdi} (o ramdisk nao inicializa sem ele)");

            // 3. A entrada BCD realmente existe? (leitura por registry = sem locale, sem processo)
            if (!string.IsNullOrWhiteSpace(bcdGuid))
            {
                bool exists = await BcdRegistry.EntryExistsAsync(bcdGuid);
                if (!exists && BcdRegistry.IsAvailable())
                    fails.Add($"Entrada BCD {bcdGuid} nao foi criada (verifique o log de bcdedit).");
                else if (!exists)
                    warns.Add($"Nao foi possivel confirmar a entrada BCD {bcdGuid} (registry indisponivel).");
            }
            else
            {
                warns.Add("Nenhum GUID de BCD informado — a entrada pode nao ter sido criada.");
            }

            // 4. O marcador no drive alvo esta legivel? (e' o que o startnet.cmd procura)
            if (!string.IsNullOrWhiteSpace(markerPath))
            {
                try
                {
                    if (!File.Exists(markerPath))
                        warns.Add($"Marcador ainda ausente: {markerPath} (o WinPE pode cair no volume errado)");
                    else if (new FileInfo(markerPath).Length == 0)
                        warns.Add($"Marcador vazio: {markerPath}");
                }
                catch (Exception ex)
                {
                    warns.Add($"Nao foi possivel verificar o marcador: {ex.Message}");
                }
            }

            // 5. O volume alvo existe agora?
            try
            {
                if (drive.Length > 0 && !Directory.Exists($@"{drive}:\"))
                    warns.Add($"O drive {drive}: nao esta disponivel agora (pode ser normal se for o proprio C: do WinPE).");
            }
            catch { /* drive invalido: apenas segue */ }

            // Relatorio
            string report;
            if (fails.Count > 0)
            {
                report = "PREFLIGHT FALHOU — o reboot foi cancelado:\n"
                    + string.Join("\n", fails.Select(f => "  [X] " + f))
                    + (warns.Count > 0 ? "\nAvisos:\n" + string.Join("\n", warns.Select(w => "  [!] " + w)) : string.Empty);
            }
            else
            {
                report = "Preflight OK ("
                    + $"WIM {new FileInfo(wimPath).Length / 1024 / 1024} MB"
                    + $", boot.sdi presente, entrada BCD {(string.IsNullOrWhiteSpace(bcdGuid) ? "n/d" : "confirmada")}"
                    + (warns.Count > 0 ? ", " + warns.Count + " aviso(s)" : string.Empty)
                    + ").";
                if (warns.Count > 0)
                    report += "\n" + string.Join("\n", warns.Select(w => "  [!] " + w));
            }

            Log("[PREFLIGHT] " + report.Replace("\n", " | "));
            return (fails.Count == 0, report);
        }

        public static async Task<(bool ok, string msg)> ScheduleWinpeShrink(string targetDrive, long shrinkMB)
        {
            try
            {
                string klWinpe = @"C:\KL_WINPE";
                string configIni = Path.Combine(klWinpe, "shrink_config.ini");
                string wimFile = "boot.wim";
                string wimPath = Path.Combine(klWinpe, wimFile);
                string bcdDesc = "KitLugia WinPE - Shrink";

                // 1. Verifica se o WIM existe (com fallback recursivo) — auto-prepara se ausente
                if (!File.Exists(wimPath))
                {
                    string? found = FindWimRecursive(klWinpe);
                    if (found != null)
                    {
                        Log($"WIM esperado não encontrado em {wimPath}, mas encontrado em: {found}");
                        wimPath = found;
                    }
                    else
                    {
                        Log("WinPE nao preparado. Preparando automaticamente (baixar/criar boot.wim)...");
                        var (prepOk, prepMsg) = await PrepareWinpeBoot();
                        if (!prepOk)
                            return (false, $"WinPE ausente e falha ao preparar automaticamente: {prepMsg}");
                        if (!File.Exists(wimPath))
                            return (false, $"WinPE preparado, mas {wimFile} nao encontrado em {klWinpe}.");
                        Log("WinPE preparado automaticamente com sucesso.");
                    }
                }
                WinpeBuilder.EnsureFileWritable(wimPath);

                // 2. Detecta múltiplos identificadores da partição
                string drive = targetDrive.Replace(":", "").Trim();
                var (disk, part, offset, size, serial, label) = await GetDiskPartitionInfoAsync(drive);
                if (disk < 0 || part < 0)
                    return (false, $"Não foi possível detectar o disco/partição física para {drive}: usando WMI e fallback. Verifique se {drive}: é uma partição NTFS válida.");
                long shrinkMB64 = shrinkMB;

                // 3a. Limpa marcadores antigos + grava novo marcador KL_SHRINK_TARGET.dat na raiz do drive alvo
                CleanupShrinkMarker();
                try
                {
                    string markerPath = $@"{drive}:\{ShrinkMarkerFile}";
                    await File.WriteAllTextAsync(markerPath, $"SHRINK_MB={shrinkMB}\nDISK={disk}\nPART={part}\n");
                    Log($"Marcador escrito: {markerPath}");
                }
                catch (Exception mex)
                {
                    Log($"Aviso: não foi possível escrever marcador no drive {drive}: {mex.Message}");
                }

                // 3b. Escreve shrink_config.ini no HD (backup)
                string configContent = $"DISK_N={disk}\nPART_N={part}\nPART_OFFSET={offset}\nPART_SIZE={size}\nOS_TYPE=winpe\n";
                if (!string.IsNullOrEmpty(serial))
                    configContent += $"VOL_SERIAL={serial}\n";
                if (!string.IsNullOrEmpty(label))
                    configContent += $"VOL_LABEL={label}\n";
                configContent += $"SHRINK_MB={shrinkMB64}\n";
                await File.WriteAllTextAsync(configIni, configContent);
                Log($"Config escrito: DISK_N={disk} PART_N={part} OFFSET={offset} SIZE={size} SHRINK={shrinkMB}MB OS=winpe");

                Log("Config + marcador escritos. Injetando script de shrink no WIM...");

                // 3c. NOVO FLUXO: montar o WIM 1× e fazer TODA a verificação/injeção dentro da
                //     montagem — ANTES do reboot. O usuário sabe na hora se o PowerShell Storage
                //     está disponível; sem surpresa dentro do WinPE (onde não há rede nem ajuda).
                string shrinkScript = RamdiskStartnetCmd(disk, part, (int)shrinkMB64);
                string ps1Script = GenerateShrinkPs1(disk, part, shrinkMB64);
                string scriptName = "startnet.cmd";

                var prepResult = await WinpeBuilder.PrepareShrinkWinpeAsync(
                    wimPath, shrinkScript, ps1Script, configContent, scriptName);

                if (!prepResult.PowerShellAvailable)
                {
                    return (false,
                        "AVISO: este boot.wim NÃO tem PowerShell/módulo Storage.\n\n" +
                        $"O Kit tentaria usar diskpart como fallback (menos confiável).\n" +
                        "Recomendado: baixe o WinPE-base mais recente (botão Baixar WinPE) " +
                        "que já inclui WinPE-PowerShell + Storage.\n\n" +
                        $"Detalhe técnico: {prepResult.Detail}");
                }

                Log($"Preparação completa: PowerShell={prepResult.PowerShellAvailable}, " +
                    $"Storage={prepResult.StorageModuleAvailable}, PS1 injetado={prepResult.Ps1Injected}, " +
                    $"startnet={prepResult.StartnetInjected}, config={prepResult.ConfigInjected}, " +
                    $"winpeshl={prepResult.WinpeshlInjected}.");

                // 4. Configurar bootsequence via BCD ramdisk
                string? shrinkBcdGuid = null;
                try
                {
                    // Usa o nome real do arquivo (pode ser diferente se FindWimRecursive resolveu)
                    string bcdWimName = Path.GetFileName(wimPath);
                    string? guid = await CreateRamdiskEntry(
                        bcdDesc, "C",
                        $"\\KL_WINPE\\{bcdWimName}",
                        "\\KL_WINPE\\boot.sdi",
                        fixedGuid: ShrinkBcdGuid);
                    shrinkBcdGuid = guid;
                    if (guid != null)
                    {
                        var (bsCode, _) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {guid}");
                        Log($"Bootsequence configurado para WinPE (código {bsCode}).");
                        if (bsCode != 0)
                        {
                            // Fallback: bootsequence falhou → adiciona ao menu com timeout para seleção manual
                            Log("Bootsequence falhou; adicionando entrada ao menu de boot como fallback.");
                            await SaveOriginalBcdTimeout();
                            await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                            await RunProcessCaptured("bcdedit.exe", $"/displayorder {guid} /addlast");
                        }
                    }
                }
                catch (Exception bcdEx)
                {
                    Log($"Aviso: não foi possível configurar bootsequence: {bcdEx.Message}");
                    Log($"O usuário precisará selecionar '{bcdDesc}' manualmente no boot.");
                }

                // 4b. PREFLIGHT — não agenda reboot se algo estiver faltando.
                //     Sem isso o Windows reinicia, o WinPE sobe e não acha script/config:
                //     o usuário vê uma tela preta sem nenhuma explicação (docs/KITLUGIA_PREOS_GAPS.md §4).
                var (preOk, preReport) = await PreOSPreflightAsync(
                    wimPath,
                    shrinkBcdGuid ?? string.Empty,
                    drive,
                    $@"{drive}:\{ShrinkMarkerFile}");
                if (!preOk)
                {
                    return (false,
                        "Não foi possível agendar o shrink.\n\n" + preReport +
                        "\n\nNada foi agendado e o PC NÃO vai reiniciar. " +
                        "Rode o botão LIMPAR BCD e tente novamente.");
                }
                Log("[PREFLIGHT] " + preReport);

                // 5. Agenda reboot
                Log("Reiniciando em 10 segundos...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("shutdown", "/r /t 10 /c \"KitLugia Shrink\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var _p = System.Diagnostics.Process.Start(psi);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });

                return (true, $"WinPE configurado. DISK_N={disk} PART_N={part} OFFSET={offset} SHRINK={shrinkMB}MB. O sistema será reiniciado em 10s para executar o shrink.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao agendar shrink: {ex.Message}");
            }
        }

        /// <summary>
        /// GUID fixo da entrada BCD de boot do modo TESTE do shell (Explorer++).
        /// Reusado a cada execucao - nunca acumula entradas no boot manager.
        /// </summary>
        public const string TestShellBcdGuid = "{9f7c8d2e-4a5b-4c6d-8e9f-0123456789ab}";

        /// <summary>
        /// GUID fixo da entrada BCD de boot DIRETO no instalador (Windows Setup da ISO).
        /// Reusado a cada execucao - nunca acumula entradas no boot manager.
        /// </summary>
        public const string InstallerBcdGuid = "{5b7d9f1e-3c4a-4e6b-8d2f-9a1c2b3d4e5f}";

        /// <summary>
        /// startnet.cmd da CONVERSÃO MBR/GPT via WinPE (estilo EaseUS PreOS: opera com o
        /// Windows offline, sem volume em uso).
        /// Identificação do disco: 1) pela ASSINATURA/GUID gravada no marcador (robusto —
        /// o número do disco no WinPE pode diferir do host); 2) fallback para o número do
        /// host com aviso no log. Depois: diskpart convert + verificação + log persistente.
        /// Regras cmd.exe: sem parênteses em echo dentro de bloco, ASCII puro.
        /// </summary>
        private static string RamdiskConvertStartnetCmd(string convertTo, string diskSig)
        {
            string target = convertTo.Trim().ToLowerInvariant() == "mbr" ? "mbr" : "gpt";
            // A assinatura vai para o findstr: só hex, sem risco de injeção.
            string sig = new string(diskSig.Where(c => Uri.IsHexDigit(c) || c == '-').ToArray());
            if (string.IsNullOrEmpty(sig)) sig = "SEM-ASSINATURA";
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal enabledelayedexpansion");
            sb.AppendLine("wpeinit");
            sb.AppendLine("echo KitLugia WinPE - Disk Convert MBR-GPT - RAMDISK");
            sb.AppendLine("ping -n 5 127.0.0.1 > nul");
            sb.AppendLine();
            sb.AppendLine("set CCONV=" + target);
            sb.AppendLine("set CSIG=" + sig);
            sb.AppendLine("set CDISK=");
            sb.AppendLine("set MDL=");
            sb.AppendLine();
            sb.AppendLine("rem --- Acha o marcador KL_CONVERT_TARGET.dat em qualquer volume ---");
            sb.AppendLine("echo Scanning for KL_CONVERT_TARGET.dat marker...");
            sb.AppendLine("for %%v in (C D E F G H I J K L M N O P Q R S T U V W X Y Z) do (");
            sb.AppendLine("  if exist %%v:\\KL_CONVERT_TARGET.dat set MDL=%%v");
            sb.AppendLine(")");
            sb.AppendLine("if not defined MDL goto :nomarker");
            sb.AppendLine("echo Found marker on !MDL!:");
            sb.AppendLine("for /f \"tokens=1,2 delims==\" %%a in (!MDL!:\\KL_CONVERT_TARGET.dat) do (");
            sb.AppendLine("  if /i \"%%a\"==\"CONVERT\" set CCONV=%%b");
            sb.AppendLine("  if /i \"%%a\"==\"DISK\" set CDISK=%%b");
            sb.AppendLine(")");
            sb.AppendLine("echo Convert=!CCONV! DiskHint=!CDISK! Sig=!CSIG!");
            sb.AppendLine();
            sb.AppendLine("rem --- Identifica o disco pela assinatura via uniqueid ---");
            sb.AppendLine("for /l %%d in (0,1,7) do (");
            sb.AppendLine("  echo select disk %%d > X:\\uid.txt");
            sb.AppendLine("  echo uniqueid disk >> X:\\uid.txt");
            sb.AppendLine("  diskpart /s X:\\uid.txt > X:\\uid_%%d.txt 2>&1");
            sb.AppendLine("  findstr /i /c:\"!CSIG!\" X:\\uid_%%d.txt >nul 2>&1");
            sb.AppendLine("  if not errorlevel 1 set CDISK=%%d");
            sb.AppendLine(")");
            sb.AppendLine("if not defined CDISK goto :nodisk");
            sb.AppendLine("echo Target disk: !CDISK!");
            sb.AppendLine();
            sb.AppendLine("rem --- Converte via diskpart ---");
            sb.AppendLine("echo select disk !CDISK! > X:\\conv.txt");
            sb.AppendLine("echo convert !CCONV! >> X:\\conv.txt");
            sb.AppendLine("diskpart /s X:\\conv.txt > X:\\conv_out.txt 2>&1");
            sb.AppendLine("type X:\\conv_out.txt");
            sb.AppendLine("findstr /i /c:\"successfully converted\" X:\\conv_out.txt >nul 2>&1");
            sb.AppendLine("if errorlevel 1 goto :convfail");
            sb.AppendLine("echo [KitLugia WinPE Convert] > X:\\result.log");
            sb.AppendLine("echo Status: OK >> X:\\result.log");
            sb.AppendLine("echo Disk: !CDISK! Target: !CCONV! >> X:\\result.log");
            sb.AppendLine("goto :savelog");
            sb.AppendLine();
            sb.AppendLine(":convfail");
            sb.AppendLine("echo [KitLugia WinPE Convert] > X:\\result.log");
            sb.AppendLine("echo Status: FAIL >> X:\\result.log");
            sb.AppendLine("echo Disk: !CDISK! Target: !CCONV! >> X:\\result.log");
            sb.AppendLine("goto :savelog");
            sb.AppendLine();
            sb.AppendLine(":nodisk");
            sb.AppendLine("echo [KitLugia WinPE Convert] > X:\\result.log");
            sb.AppendLine("echo Status: FAIL >> X:\\result.log");
            sb.AppendLine("echo Reason: disk not identified >> X:\\result.log");
            sb.AppendLine("goto :savelog");
            sb.AppendLine();
            sb.AppendLine(":nomarker");
            sb.AppendLine("echo [KitLugia WinPE Convert] > X:\\result.log");
            sb.AppendLine("echo Status: FAIL >> X:\\result.log");
            sb.AppendLine("echo Reason: marker not found >> X:\\result.log");
            sb.AppendLine("goto :savelog");
            sb.AppendLine();
            sb.AppendLine(":savelog");
            sb.AppendLine("if defined MDL copy /y X:\\result.log !MDL!:\\KitLugia_Convert_Log.txt >nul 2>&1");
            sb.AppendLine("if defined MDL if exist !MDL!:\\KL_CONVERT_TARGET.dat del /f /q !MDL!:\\KL_CONVERT_TARGET.dat >nul 2>&1");
            sb.AppendLine("echo Rebooting...");
            sb.AppendLine("wpeutil reboot");
            return sb.ToString();
        }

        /// <summary>
        /// Agenda a CONVERSÃO MBR/GPT no WinPE (reboot + diskpart com Windows offline).
        /// Para discos que o Windows em execução não libera (disco do sistema / em uso) —
        /// o equivalente ao PreOS do EaseUS. BitLocker, dinâmico, &gt;2 TiB e offline
        /// continuam bloqueados (nem o WinPE resolve esses).
        /// Mesmo padrão testado do shrink: WIM + startnet + marcador + BCD ramdisk com
        /// GUID fixo + bootsequence + preflight + reboot 10 s.
        /// </summary>
        public static async Task<(bool ok, string msg)> ScheduleWinpeConvertAsync(uint diskNumber, string target)
        {
            try
            {
                string tgt = target.Trim().ToLowerInvariant() == "mbr" ? "mbr" : "gpt";
                string klWinpe = @"C:\KL_WINPE";
                string wimPath = Path.Combine(klWinpe, "boot.wim");

                // 1. WIM (mesmo auto-prepare do shrink).
                if (!File.Exists(wimPath))
                {
                    string? found = FindWimRecursive(klWinpe);
                    if (found != null)
                    {
                        Log($"WIM esperado não encontrado em {wimPath}, mas encontrado em: {found}");
                        wimPath = found;
                    }
                    else
                    {
                        Log("WinPE nao preparado. Preparando automaticamente (baixar/criar boot.wim)...");
                        var (prepOk, prepMsg) = await PrepareWinpeBoot();
                        if (!prepOk)
                            return (false, $"WinPE ausente e falha ao preparar automaticamente: {prepMsg}");
                        if (!File.Exists(wimPath))
                            return (false, "WinPE preparado, mas boot.wim nao encontrado em C:\\KL_WINPE.");
                    }
                }
                WinpeBuilder.EnsureFileWritable(wimPath);

                // 2. Elegibilidade (leitura pura): só o que o WinPE resolve.
                var plan = KitLugia.Core.DiskConverterManager.Analyze(
                    diskNumber,
                    tgt == "mbr" ? KitLugia.Core.DiskStyle.Mbr : KitLugia.Core.DiskStyle.Gpt);
                var (eligible, whyNot) = KitLugia.Core.DiskConverterManager.IsWinPeConvertEligible(plan);
                if (!eligible)
                    return (false, $"Conversão via WinPE recusada: {whyNot}");

                // 3. Marcador KL_CONVERT_TARGET.dat no C: (sempre existe no host).
                string markerContent =
                    $"CONVERT={tgt}\nDISK={diskNumber}\nSIGNATURE={plan.CurrentSignature}\n";
                try
                {
                    await File.WriteAllTextAsync(@"C:\" + ConvertMarkerFile, markerContent);
                    Log($"Marcador escrito: C:\\{ConvertMarkerFile}");
                }
                catch (Exception mex)
                {
                    return (false, $"Não foi possível gravar o marcador em C:\\ ({mex.Message}).");
                }

                // 4. Injeta o startnet de conversão no WIM.
                Log("Injetando script de conversão no WIM...");
                bool scriptOk = await WinpeBuilder.UpdateWimWithScriptAsync(
                    wimPath, RamdiskConvertStartnetCmd(tgt, plan.CurrentSignature), "startnet.cmd");
                if (!scriptOk)
                    Log("Aviso: nao foi possivel injetar startnet.cmd de conversão via wimlib.");

                // 5. Entrada BCD ramdisk (GUID fixo, sem acumular) + bootsequence.
                string? convGuid = null;
                try
                {
                    string? guid = await CreateRamdiskEntry(
                        "KitLugia WinPE - Convert MBR/GPT", "C",
                        $"\\KL_WINPE\\{Path.GetFileName(wimPath)}",
                        "\\KL_WINPE\\boot.sdi",
                        fixedGuid: ConvertBcdGuid);
                    convGuid = guid;
                    if (guid != null)
                    {
                        var (bsCode, _) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {guid}");
                        Log($"Bootsequence configurado para WinPE convert (código {bsCode}).");
                        if (bsCode != 0)
                        {
                            Log("Bootsequence falhou; adicionando entrada ao menu de boot como fallback.");
                            await SaveOriginalBcdTimeout();
                            await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                            await RunProcessCaptured("bcdedit.exe", $"/displayorder {guid} /addlast");
                        }
                    }
                }
                catch (Exception bcdEx)
                {
                    Log($"Aviso: não foi possível configurar bootsequence: {bcdEx.Message}");
                }

                // 6. Preflight (não agenda reboot se algo faltar).
                var (preOk, preReport) = await PreOSPreflightAsync(
                    wimPath, convGuid ?? string.Empty, "C", @"C:\" + ConvertMarkerFile);
                if (!preOk)
                {
                    return (false,
                        "Não foi possível agendar a conversão.\n\n" + preReport +
                        "\n\nNada foi agendado e o PC NÃO vai reiniciar.");
                }
                Log("[PREFLIGHT] " + preReport);

                // 7. Reboot 10 s.
                Log("Reiniciando em 10 segundos...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("shutdown", "/r /t 10 /c \"KitLugia Convert\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var _p = System.Diagnostics.Process.Start(psi);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });

                return (true, $"Conversão para {tgt.ToUpper()} agendada no WinPE (disco {diskNumber}). O sistema será reiniciado em 10s; o log ficará em C:\\KitLugia_Convert_Log.txt.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao agendar conversão no WinPE: {ex.Message}");
            }
        }

        /// <summary>
        /// startnet.cmd para o modo TESTE: se existir KL_SHRINK_TARGET.dat o shrink
        /// agendado roda primeiro (marcador); sem marcador, lanca Explorer++ como
        /// shell grafico do WinPE (modo GUI de inspecao manual).
        /// Regras cmd.exe: sem parenteses dentro de echo de blocos, ASCII puro.
        /// </summary>
        private static string TestShellStartnetCmd()
        {
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal enabledelayedexpansion");
            sb.AppendLine("wpeinit");
            sb.AppendLine("echo KitLugia WinPE - Test Mode");
            sb.AppendLine("ping -n 3 127.0.0.1 > nul");
            sb.AppendLine();
            sb.AppendLine("set SHRINK_MB=0");
            sb.AppendLine("set DISK_N=0");
            sb.AppendLine("set PART_N=0");
            sb.AppendLine();
            sb.AppendLine("rem --- Scan por KL_SHRINK_TARGET.dat (shrink agendado roda primeiro) ---");
            sb.AppendLine("echo Scanning for KL_SHRINK_TARGET.dat marker...");
            sb.AppendLine("for /l %%d in (0,1,3) do (");
            sb.AppendLine("  for /l %%p in (1,1,8) do (");
            sb.AppendLine("    echo select disk %%d > X:\\mk.txt");
            sb.AppendLine("    echo select partition %%p >> X:\\mk.txt");
            sb.AppendLine("    echo assign letter=Z >> X:\\mk.txt");
            sb.AppendLine("    diskpart /s X:\\mk.txt >nul 2>&1");
            sb.AppendLine("    if exist Z:\\KL_SHRINK_TARGET.dat (");
            sb.AppendLine("      for /f \"tokens=1,2 delims==\" %%a in (Z:\\KL_SHRINK_TARGET.dat) do (");
            sb.AppendLine("        if /i \"%%a\"==\"SHRINK_MB\" set SHRINK_MB=%%b");
            sb.AppendLine("      )");
            sb.AppendLine("      set DISK_N=%%d & set PART_N=%%p");
            sb.AppendLine("      echo select volume Z > X:\\mr.txt");
            sb.AppendLine("      echo remove letter=Z >> X:\\mr.txt");
            sb.AppendLine("      diskpart /s X:\\mr.txt >nul 2>&1");
            sb.AppendLine("      echo Found marker: DISK=%%d PART=%%p SHRINK=!SHRINK_MB! - running shrink first.");
            sb.AppendLine("      goto :run");
            sb.AppendLine("    )");
            sb.AppendLine("    echo select volume Z > X:\\mr.txt 2>nul");
            sb.AppendLine("    echo remove letter=Z >> X:\\mr.txt");
            sb.AppendLine("    diskpart /s X:\\mr.txt >nul 2>&1");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();
            sb.AppendLine("rem --- Sem marcador: shell direto ---");
            sb.AppendLine("goto :shell");
            sb.AppendLine();
            sb.AppendLine(":run");
            sb.AppendLine("rem --- Shrink agendado (mesmo fluxo do SCHEDULE, marker-only) ---");
            sb.AppendLine("echo Running scheduled shrink...");
            sb.AppendLine("echo select disk !DISK_N! > X:\\s.txt");
            sb.AppendLine("echo select partition !PART_N! >> X:\\s.txt");
            sb.AppendLine("echo assign letter=Z >> X:\\s.txt");
            sb.AppendLine("echo shrink desired=!SHRINK_MB! >> X:\\s.txt");
            sb.AppendLine("echo remove letter=Z >> X:\\s.txt");
            sb.AppendLine("diskpart /s X:\\s.txt");
            sb.AppendLine("echo Shrink done. Writing persistent log...");
            sb.AppendLine("echo [KitLugia WinPE Shrink] > X:\\result.log");
            sb.AppendLine("echo Status: OK >> X:\\result.log");
            sb.AppendLine("echo select disk !DISK_N! > X:\\l.txt");
            sb.AppendLine("echo select partition !PART_N! >> X:\\l.txt");
            sb.AppendLine("echo assign letter=Z >> X:\\l.txt");
            sb.AppendLine("diskpart /s X:\\l.txt >nul 2>&1");
            sb.AppendLine("if exist Z:\\ (");
            sb.AppendLine("  copy /y X:\\result.log Z:\\KitLugia_WinPE_Log.txt >nul");
            sb.AppendLine("  if exist Z:\\KL_SHRINK_TARGET.dat del /f /q Z:\\KL_SHRINK_TARGET.dat >nul 2>&1");
            sb.AppendLine("  echo select volume Z > X:\\lr.txt");
            sb.AppendLine("  echo remove letter=Z >> X:\\lr.txt");
            sb.AppendLine("  diskpart /s X:\\lr.txt >nul 2>&1");
            sb.AppendLine("  echo Log saved to Z:\\KitLugia_WinPE_Log.txt");
            sb.AppendLine(") else (");
            sb.AppendLine("  echo WARNING: Could not reassign Z: for persistent log");
            sb.AppendLine(")");
            sb.AppendLine("goto :shell");
            sb.AppendLine();
            sb.AppendLine(":shell");
            sb.AppendLine("rem --- Lanca o Explorer++ (file manager do WinPE) ---");
            sb.AppendLine("set OSDRV=X");
            sb.AppendLine("if exist C:\\Windows\\System32\\Explorer++.exe set OSDRV=C");
            sb.AppendLine("if exist !OSDRV!:\\Windows\\System32\\Explorer++.exe goto :assign_drives");
            sb.AppendLine("echo ERROR: Explorer++.exe not found in WIM.");
            sb.AppendLine("echo Expected in Windows\\System32. Rebooting...");
            sb.AppendLine("wpeutil reboot");
            sb.AppendLine("exit /b 1");
            sb.AppendLine();
            sb.AppendLine(":assign_drives");
            sb.AppendLine("rem --- Atribui letras D-K a particoes dos discos 0-1 ---");
            sb.AppendLine("echo Assigning drive letters...");
            sb.AppendLine("echo select disk 0 > X:\\dp.txt");
            sb.AppendLine("echo select partition 1 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=D >> X:\\dp.txt");
            sb.AppendLine("echo select disk 0 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 2 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=E >> X:\\dp.txt");
            sb.AppendLine("echo select disk 0 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 3 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=F >> X:\\dp.txt");
            sb.AppendLine("echo select disk 0 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 4 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=G >> X:\\dp.txt");
            sb.AppendLine("echo select disk 0 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 5 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=H >> X:\\dp.txt");
            sb.AppendLine("echo select disk 1 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 1 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=I >> X:\\dp.txt");
            sb.AppendLine("echo select disk 1 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 2 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=J >> X:\\dp.txt");
            sb.AppendLine("echo select disk 1 >> X:\\dp.txt");
            sb.AppendLine("echo select partition 3 >> X:\\dp.txt");
            sb.AppendLine("echo assign letter=K >> X:\\dp.txt");
            sb.AppendLine("diskpart /s X:\\dp.txt >nul 2>&1");
            sb.AppendLine("echo Drive letters assigned.");
            sb.AppendLine();
            sb.AppendLine(":launch");
            sb.AppendLine("echo Starting Explorer++ file manager...");
            sb.AppendLine("start \"\" !OSDRV!:\\Windows\\System32\\Explorer++.exe");
            sb.AppendLine("echo Explorer++ launched. Use cmd to run tools.");
            sb.AppendLine("exit /b 0");
            return sb.ToString();
        }

        /// <summary>
        /// Modo TESTE (botao TESTAR): injeta Explorer++.exe no boot.wim e agenda o
        /// reboot via bootsequence one-time (GUID fixo, sem poluir o menu do boot).
        /// O WinPE boota e o startnet.cmd lanca Explorer++ como shell grafico.
        /// Se um shrink agendado existir (marcador), o shrink roda primeiro.
        /// </summary>
        public static async Task<(bool ok, string msg)> ScheduleTestWinpeShell()
        {
            try
            {
                Log("========== AGENDANDO TESTE DO SHELL (EXPLORER++ + KIT) VIA WINPE ==========");
                string klWinpe = @"C:\KL_WINPE";
                string wimPath = Path.Combine(klWinpe, "boot.wim");

                // 1. WIM com fallback recursivo + auto-prepare (mesmo padrao do shrink)
                if (!File.Exists(wimPath))
                {
                    string? found = FindWimRecursive(klWinpe);
                    if (found != null)
                    {
                        Log($"WIM esperado nao encontrado em {wimPath}, mas encontrado em: {found}");
                        wimPath = found;
                    }
                    else
                    {
                        Log("WinPE nao preparado. Preparando automaticamente (baixar/criar boot.wim)...");
                        var (prepOk, prepMsg) = await PrepareWinpeBoot();
                        if (!prepOk)
                            return (false, $"WinPE ausente e falha ao preparar automaticamente: {prepMsg}");
                        if (!File.Exists(wimPath))
                            return (false, "WinPE preparado, mas boot.wim nao encontrado em C:\\KL_WINPE.");
                        Log("WinPE preparado automaticamente com sucesso.");
                    }
                }
                WinpeBuilder.EnsureFileWritable(wimPath);

                // 2. Explorer++: resolve localmente e injeta no WIM
                bool injOk = await WinpeBuilder.InjectExplorerPlusPlusIntoWimAsync(wimPath);
                if (!injOk)
                    return (false, "Falha ao injetar Explorer++.exe no WIM (wimlib indisponivel ou arquivo ausente).");

                // 3. Script de teste no WIM (marcador de shrink primeiro; senao shell)
                bool scriptOk = await WinpeBuilder.UpdateWimWithScriptAsync(wimPath, TestShellStartnetCmd(), "startnet.cmd");
                if (!scriptOk)
                    Log("Aviso: nao foi possivel injetar startnet.cmd de teste via wimlib.");

                // 4. Bootsequence one-time via BCD ramdisk (GUID fixo, nao acumula no menu)
                await CleanupOldWinpeEntries();
                try
                {
                    string? guid = await CreateRamdiskEntry(
                        "KitLugia WinPE - Shell Test (Explorer++)", "C",
                        $"\\KL_WINPE\\{Path.GetFileName(wimPath)}",
                        "\\KL_WINPE\\boot.sdi",
                        fixedGuid: TestShellBcdGuid);
                    if (guid != null)
                    {
                        var (bsCode, _) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {guid}");
                        Log($"Bootsequence configurado (codigo {bsCode}).");
                        if (bsCode != 0)
                        {
                            Log("Bootsequence falhou; adicionando entrada ao menu de boot como fallback.");
                            await SaveOriginalBcdTimeout();
                            await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                            await RunProcessCaptured("bcdedit.exe", $"/displayorder {guid} /addlast");
                        }
                    }
                }
                catch (Exception bcdEx)
                {
                    Log($"Aviso: nao foi possivel configurar bootsequence: {bcdEx.Message}");
                }

                // 5. Reboot
                Log("Reiniciando em 10 segundos...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("shutdown", "/r /t 10 /c \"KitLugia Shell Test\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var _p = System.Diagnostics.Process.Start(psi);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });

                return (true, "Modo TESTE configurado: WinPE bootara com Explorer++ como file manager. O sistema sera reiniciado em 10s.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao agendar teste do shell: {ex.Message}");
            }
        }

        /// <summary>
        /// Agenda boot DIRETO no instalador do Windows (Setup) a partir de uma ISO:
        /// sem criar particoes nem abrir o WinPE comum - util para testar ISOs.
        /// 1. Monta a ISO (estilo Titus, sem extrair com 7z) e copia Sources\ para
        ///    C:\KL_WINPE\InstallISO\ (robocopy nativo; o WinPE nao herda a montagem do host).
        /// 2. Exporta a imagem de Setup (index 2) do boot.wim para um WIM UNICO
        ///    (elimina ambiguidade de indice no boot ramdisk) via wimlib, marcado
        ///    bootable (--boot) - sem o flag o bootmgr falha com 0xc0000487.
        /// 3. Instala startnet.cmd + winpeshl.ini na imagem ([LaunchApps] -> cmd /k startnet.cmd;
        ///    sem o ini o winpeshl lanca o shim X:\setup.exe direto e o nosso script nunca roda):
        ///    o script roda wpeinit (PnP - sem ele o Setup nao ve discos), varre as letras de
        ///    drive do WinPE (NAO sao as do host!) procurando o install.wim copiado e lanca o
        ///    shim setup.exe da raiz com /installfrom dinamico. Se houver RAM suficiente, o
        ///    install.wim e copiado para X:\sources (RAMDISK) e o /installfrom aponta para la -
        ///    a particao de origem do disco pode ser excluida na tela do Setup (instalacao limpa);
        ///    sem RAM, fallback automatico para a fonte do disco.
        /// 4. Bootsequence one-time via BCD ramdisk (GUID fixo, nao acumula) + reboot 10s.
        /// </summary>
        public static async Task<(bool ok, string msg)> ScheduleBootInstallerAsync(string isoPath, bool optimizeEsd = false)
        {
            try
            {
                Log("========== AGENDANDO BOOT DIRETO NO INSTALADOR (ISO) ==========");
                if (string.IsNullOrEmpty(isoPath) || !File.Exists(isoPath))
                    return (false, $"ISO nao encontrada: {isoPath}");

                string klWinpe = @"C:\KL_WINPE";
                string installRoot = Path.Combine(klWinpe, "InstallISO");
                string sourcesDir = Path.Combine(installRoot, "Sources");
                string installerBootWim = Path.Combine(klWinpe, "installer_boot.wim");
                string installerBootSdi = Path.Combine(klWinpe, "installer_boot.sdi");

                // 1. Monta a ISO e copia Sources para o disco (o WinPE e outro ambiente:
                //    a montagem do host nao persiste no boot, por isso a copia)
                Log($"Montando ISO {Path.GetFileName(isoPath)}...");
                var (mOk, mMsg, mDrive) = await IsoEditorManager.MountIso(isoPath);
                if (!mOk || string.IsNullOrEmpty(mDrive))
                    return (false, $"Falha ao montar a ISO: {mMsg}");
                string isoDrive = mDrive.TrimEnd('\\', ':') + ":\\";

                try
                {
                    Log("Copiando Sources da ISO para o disco (robocopy)...");
                    Directory.CreateDirectory(sourcesDir);
                    var (rcCode, rcOut) = await RunProcessCaptured("robocopy.exe",
                        $"\"{isoDrive}sources\" \"{sourcesDir}\" /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NP /MT:8");
                    if (rcCode > 7)
                        return (false, $"Falha ao copiar Sources da ISO (robocopy codigo {rcCode}): {rcOut}");
                    Log($"Sources copiados (robocopy codigo {rcCode}).");

                    // boot.sdi: o da propria ISO; fallback: o do WinPE preparado
                    string isoSdi = isoDrive + "boot\\boot.sdi";
                    if (File.Exists(isoSdi))
                    {
                        try { File.Copy(isoSdi, installerBootSdi, true); } catch { }
                    }
                    if (!File.Exists(installerBootSdi) && File.Exists(Path.Combine(klWinpe, "boot.sdi")))
                    {
                        try { File.Copy(Path.Combine(klWinpe, "boot.sdi"), installerBootSdi, true); } catch { }
                    }
                }
                finally
                {
                    await IsoEditorManager.DismountIso(isoPath);
                }

                if (!File.Exists(installerBootSdi))
                    return (false, "boot.sdi nao encontrado na ISO nem em C:\\KL_WINPE\\boot.sdi.");

                // 2. boot.wim: exige a imagem de Setup (index 2) e exporta para WIM unico
                string srcBootWim = Path.Combine(sourcesDir, "boot.wim");
                if (!File.Exists(srcBootWim))
                    return (false, "sources\\boot.wim nao encontrado na ISO copiada.");

                var (anOk, anMsg, editions) = await IsoEditorManager.AnalyzeWimAsync(srcBootWim);
                if (!anOk || editions.Count < 2)
                    return (false, $"boot.wim invalido para instalacao: {anMsg} (a imagem de Setup/PE nao foi encontrada).");

                Log($"Exportando imagem 2 (Setup) do boot.wim para WIM unico (lzx, marcada bootable)...");
                var (exOk, exMsg, _) = await IsoEditorManager.ExportSingleEditionAsync(srcBootWim, 2, installerBootWim, "lzx", markBootable: true);
                if (!exOk)
                    return (false, $"Falha ao exportar a imagem de Setup: {exMsg}");
                WinpeBuilder.EnsureFileWritable(installerBootWim);

                // 2.5 O Sources\boot.wim ORIGINAL so servia para o export - o
                //     installer_boot.wim ja e o WIM de boot do ramdisk e o Setup
                //     nao usa o boot.wim da midia. Deletar economiza ~600 MB no
                //     disco (medicao real na 25H2: 597 MB).
                try
                {
                    if (File.Exists(srcBootWim))
                    {
                        long srcBootSize = new FileInfo(srcBootWim).Length;
                        File.Delete(srcBootWim);
                        Log($"Sources\\boot.wim original removido apos o export (-{srcBootSize / 1024 / 1024} MB) - o installer_boot.wim e o WIM de boot.");
                    }
                }
                catch (Exception bEx) { Log($"Aviso: nao foi possivel remover Sources\\boot.wim original: {bEx.Message}"); }

                // Verificacao: o WIM precisa estar marcado como bootable
                // (BootIndex != 0) para o bootmgr achar a imagem no boot ramdisk -
                // sem --boot o wimlib grava 0 e o boot falha com 0xc0000487.
                // O BootIndex NAO fica no header fixo nem como <BOOTINDEX> no XML
                // (verificado no wimlib 1.14.5: o elemento nao e gravado mesmo com
                // --boot) - o wimlib info reporta "Boot Index: N" e e a fonte confiavel.
                try
                {
                    var wimlibExe = WinpeBuilder.FindBundledWimlib();
                    if (wimlibExe != null)
                    {
                        var (biOk, biOut) = await RunProcessCaptured(wimlibExe, $"info \"{installerBootWim}\"");
                        var biMatch = System.Text.RegularExpressions.Regex.Match(biOut, @"Boot\s+Index:\s*(\d+)");
                        if (biMatch.Success)
                            Log($"Verificacao WIM exportado: BootIndex={biMatch.Groups[1].Value} (via wimlib info; com --boot deve ser 1).");
                        else
                            Log("Verificacao WIM exportado: Boot Index nao reportado pelo wimlib info - conferir que o boot usa a imagem unica (Setup).");
                    }
                }
                catch { }

                // 3. install.wim: se a ISO so tem install.esd, renomeia (ESD e WIM com
                //    compressao solid - o formato e detectado pelo conteudo)
                string installWim = Path.Combine(sourcesDir, "install.wim");
                string installEsd = Path.Combine(sourcesDir, "install.esd");
                if (!File.Exists(installWim) && File.Exists(installEsd))
                {
                    Log("ISO contem install.esd - renomeando para install.wim (formato WIM compativel).");
                    try { File.Move(installEsd, installWim); } catch (Exception mvEx) { Log($"Aviso: nao foi possivel renomear install.esd: {mvEx.Message}"); }
                }
                if (!File.Exists(installWim))
                    return (false, "install.wim/install.esd nao encontrado em Sources.");

                // 3.5 Otimizacao ESD (solid LZMS): converte o install.wim para ESD
                //     (compressao solid) - medicao real na 25H2: 6,77 GB -> 5,01 GB
                //     (economia ~1,76 GB / 26%, ~8 min). O Setup aceita via /installfrom
                //     (formato detectado pelo conteudo, o nome .wim nao importa - o proprio
                //     fluxo ja renomeia install.esd -> install.wim). Sem isso a fonte em RAM
                //     precisa de ~11 GB; com ESD, ~7,5-8 GB - roda em VM de 8 GB.
                if (optimizeEsd)
                {
                    try
                    {
                        WinpeBuilder.EnsureFileWritable(installWim);
                        long beforeBytes = new FileInfo(installWim).Length;
                        var wimlibExe2 = WinpeBuilder.FindBundledWimlib();
                        if (wimlibExe2 == null)
                        {
                            Log("Otimizacao ESD pulada: wimlib-imagex nao encontrado no kit.");
                        }
                        else
                        {
                            // O optimize reescreve o WIM no proprio arquivo (temp no mesmo
                            // volume) - precisa de ~6 GB livres extras durante a conversao.
                            string driveRoot = Path.GetPathRoot(installWim) ?? @"C:\";
                            long freeBytes = new DriveInfo(driveRoot).AvailableFreeSpace;
                            if (freeBytes < (6L * 1024 * 1024 * 1024))
                            {
                                Log($"Otimizacao ESD pulada: espaco livre insuficiente em {driveRoot} ({freeBytes / 1024 / 1024 / 1024} GB < 6 GB necessarios).");
                            }
                            else
                            {
                                Log("Convertendo install.wim para ESD (solid LZMS) - pode levar ~8-10 min...");
                                var sw = System.Diagnostics.Stopwatch.StartNew();
                                var (eCode, eOut) = await RunProcessCaptured(wimlibExe2, $"optimize \"{installWim}\" --solid");
                                sw.Stop();
                                long afterBytes = File.Exists(installWim) ? new FileInfo(installWim).Length : 0;
                                if (eCode == 0)
                                    Log($"ESD otimizado: {beforeBytes / 1024.0 / 1024 / 1024:0.00} GB -> {afterBytes / 1024.0 / 1024 / 1024:0.00} GB (economia {Math.Max(0, beforeBytes - afterBytes) / 1024.0 / 1024 / 1024:0.00} GB) em {sw.Elapsed.TotalMinutes:0.0} min.");
                                else
                                    Log($"Aviso: otimizacao ESD falhou (codigo {eCode}): {eOut.Trim()} - usando install.wim original.");
                            }
                        }
                    }
                    catch (Exception esdEx) { Log($"Aviso: otimizacao ESD: {esdEx.Message}"); }
                }

                // 4. startnet.cmd: o WinPE nao enxerga o C: do host (as letras sao
                //    atribuidas em outra ordem) - o script varre as letras procurando
                //    o install.wim copiado e lanca o setup.exe com /installfrom dinamico.
                //    O startnet.cmd original da midia (que roda wpeinit - confirmado na
                //    25H2: o arquivo e literalmente 'wpeinit') e SUBSTITUIDO; por isso o
                //    script novo chama wpeinit explicitamente no topo (sem ele o PnP nao
                //    roda e o Setup nao ve nenhum disco). O winpeshl.ini INJETADO pelo
                //    IsoEditorManager.InstallSetupStartnetAsync ([LaunchApps] -> cmd /k
                //    startnet.cmd) garante que o winpeshl lanca ESTE script (sem ele o
                //    winpeshl lanca o shim X:\setup.exe direto e o script nunca roda).
                //    Apos o scan, o script tenta copiar o install.wim para X:\sources
                //    (RAMDISK): se couber, o /installfrom aponta para a RAM e a particao
                //    de origem do disco pode ser excluida no Setup (instalacao limpa);
                //    senao, fallback para a fonte do disco (nao excluir a particao).
                //    CRUCIAL: o setup a lancar e o SHIM da raiz do WIM (%SystemDrive%\setup.exe,
                //    333 KB), NAO o sources\setup.exe. Na midia real o winpeshl (sem
                //    winpeshl.ini) procura %SystemDrive%\$Windows.~BT\sources\setup.exe e
                //    %SystemDrive%\setup.exe - e o idx 2 TEM setup.exe na raiz (confirmado
                //    por wimlib dir na 25H2). O shim prepara o ambiente que o Setup exige
                //    (strings dele: PrepareVolumeAccessPath/CreateVolumeAccessPath com
                //    DefineDosDevice p/ volumes sem letra, GetSystemDiskNumber, env var
                //    ORIGINAL_SETUP_WORKINGDIR_ENV_VAR, mutex Global\Microsoft.Windows.Setup,
                //    FirstUX) e RELANCA o sources\setup.exe repassando os args (formato
                //    "/%s /%s:%s /%s:\"%s\" %s"). Lancar o sources\setup.exe direto faz o
                //    Setup abrir CRU, sem a enumeracao de discos preparada pelo shim -
                //    era a causa raiz de "zero discos" na tela de selecao.
                string scriptPath = Path.Combine(Path.GetTempPath(), "kitlugia_installer_startnet.cmd");
                try
                {
                    string script =
                        "@echo off\r\n" +
                        "rem KitLugia Boot Instalador - localiza o install.wim copiado pelo host.\r\n" +
                        "rem As letras de drive do WinPE nao sao as mesmas do host: varre todas.\r\n" +
                        "rem wpeinit e obrigatorio: sem ele o PnP nao roda e o Setup nao ve NENHUM disco\r\n" +
                        "rem (o startnet.cmd original da midia 25H2 e literalmente 'wpeinit').\r\n" +
                        "wpeinit\r\n" +
                        "set WPEINIT_RC=%errorlevel%\r\n" +
                        "setlocal EnableDelayedExpansion\r\n" +
                        "set ISODRV=\r\n" +
                        "set ISOFILE=install.wim\r\n" +
                        "for %%d in (Z Y W V U T R Q P O N M L K J I H G F E D C) do (\r\n" +
                        "  if exist \"%%d:\\KL_WINPE\\InstallISO\\Sources\\install.wim\" set ISODRV=%%d\r\n" +
                        "  if exist \"%%d:\\KL_WINPE\\InstallISO\\Sources\\install.esd\" set ISODRV=%%d\r\n" +
                        "  if exist \"%%d:\\KL_WINPE\\InstallISO\\Sources\\install.esd\" set ISOFILE=install.esd\r\n" +
                        ")\r\n" +
                        "if defined ISODRV (\r\n" +
                        "  echo [KitLugia] install.wim encontrado em !ISODRV!: - iniciando Setup > !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  echo [KitLugia] wpeinit exit code: !WPEINIT_RC! >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  echo [KitLugia] Diagnostico - diskpart list disk: >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  echo list disk > %SystemDrive%\\diag_diskpart.txt\r\n" +
                        "  diskpart /s %SystemDrive%\\diag_diskpart.txt >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  if exist %SystemDrive%\\Windows\\System32\\wpeinit.log copy /y %SystemDrive%\\Windows\\System32\\wpeinit.log !ISODRV!:\\KL_WINPE\\wpeinit.log\r\n" +
                        "  if exist %SystemDrive%\\Windows\\System32\\winpeshl.log copy /y %SystemDrive%\\Windows\\System32\\winpeshl.log !ISODRV!:\\KL_WINPE\\winpeshl.log\r\n" +
                        "  rem === FONTE EM RAM X: - permite EXCLUIR a particao do disco na tela do Setup ===\r\n" +
                        "  rem O RAMDISK do WinPE cresce dinamicamente ate a RAM disponivel; se nao\r\n" +
                        "  rem comportar o install.wim, o fallback usa a fonte do disco - nao excluir.\r\n" +
                        "  set RAMSRC=\r\n" +
                        "  if not exist \"X:\\sources\\!ISOFILE!\" (\r\n" +
                        "    if not exist X:\\sources mkdir X:\\sources\r\n" +
                        "    echo [KitLugia] Copiando !ISOFILE! para o RAMDISK X: - pode demorar alguns minutos... >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "    copy /y \"!ISODRV!:\\KL_WINPE\\InstallISO\\Sources\\!ISOFILE!\" \"X:\\sources\\!ISOFILE!\" >nul\r\n" +
                        "    if exist \"X:\\sources\\!ISOFILE!\" (\r\n" +
                        "      set RAMSRC=X:\\sources\\!ISOFILE!\r\n" +
                        "      echo [KitLugia] Fonte em RAM X: - a particao do disco pode ser excluida na tela do Setup. >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "    ) else (\r\n" +
                        "      echo [KitLugia] RAM insuficiente - usando a fonte do disco, nao excluir a particao de origem. >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "    )\r\n" +
                        "  ) else (\r\n" +
                        "    set RAMSRC=X:\\sources\\!ISOFILE!\r\n" +
                        "    echo [KitLugia] Fonte ja presente em RAM X:. >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  )\r\n" +
                        "  rem === Bypass TPM/CPU/SecureBoot/RAM: o Setup le estas chaves na checagem de HW ===\r\n" +
                        "  rem (aplicadas no registry do WinPE ativo ANTES de lancar o setup.exe)\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassTPMCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassSecureBootCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassCPUCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassRAMCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassStorageCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassDiskCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "  echo [KitLugia] Bypass TPM 2.0/CPU/SecureBoot aplicado ao registry do WinPE. >> !ISODRV!:\\KL_WINPE\\installer_boot_log.txt\r\n" +
                        "  if defined RAMSRC (\r\n" +
                        "    start \"\" \"%SystemDrive%\\setup.exe\" /installfrom:!RAMSRC!\r\n" +
                        "  ) else (\r\n" +
                        "    start \"\" \"%SystemDrive%\\setup.exe\" /installfrom:!ISODRV!:\\KL_WINPE\\InstallISO\\Sources\\!ISOFILE!\r\n" +
                        "  )\r\n" +
                        "rem === Bypass TPM/CPU/SecureBoot (ramo sem /installfrom) ===\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassTPMCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassSecureBootCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassCPUCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassRAMCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassStorageCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
                        "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassDiskCheck /t REG_DWORD /d 1 /f >nul 2>&1\r\n" +
"  )\r\n" +
                        ") else (\r\n" +
                        "  echo [KitLugia] install.wim/esd NAO encontrado em nenhum volume - Setup sem /installfrom > %SystemDrive%\\installer_boot_log.txt\r\n" +
                        "  start \"\" \"%SystemDrive%\\setup.exe\"\r\n" +
                        ")\r\n";
                    File.WriteAllText(scriptPath, script, System.Text.Encoding.ASCII);
                }
                catch (Exception scrEx)
                {
                    return (false, $"Falha ao criar startnet.cmd: {scrEx.Message}");
                }

                Log("Instalando startnet.cmd (scan de drives + shim setup.exe da raiz com /installfrom) na imagem de Setup...");
                bool injOk = await IsoEditorManager.InstallSetupStartnetAsync(installerBootWim, 1, scriptPath);
                if (!injOk)
                    Log("Aviso: nao foi possivel instalar o startnet.cmd (wimlib) - o Setup pode pedir a midia manualmente.");
                try { File.Delete(scriptPath); } catch { }

                // 5. Bootsequence one-time via BCD ramdisk (GUID fixo, nao acumula no menu)
                await CleanupOldWinpeEntries();
                try
                {
                    string? guid = await CreateRamdiskEntry(
                        "KitLugia - Boot Instalador (ISO)", "C",
                        "\\KL_WINPE\\installer_boot.wim",
                        "\\KL_WINPE\\installer_boot.sdi",
                        fixedGuid: InstallerBcdGuid);
                    if (guid != null)
                    {
                        var (bsCode, _) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {guid}");
                        Log($"Bootsequence configurado (codigo {bsCode}).");
                        if (bsCode != 0)
                        {
                            Log("Bootsequence falhou; adicionando entrada ao menu de boot como fallback.");
                            await SaveOriginalBcdTimeout();
                            await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                            await RunProcessCaptured("bcdedit.exe", $"/displayorder {guid} /addlast");
                        }
                    }
                }
                catch (Exception bcdEx)
                {
                    Log($"Aviso: nao foi possivel configurar bootsequence: {bcdEx.Message}");
                }

                // 6. Reboot
                Log("Reiniciando em 10 segundos...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("shutdown", "/r /t 10 /c \"KitLugia Boot Instalador\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var _p = System.Diagnostics.Process.Start(psi);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });

                return (true, "Boot no instalador configurado: o PC reiniciara em 10s e entrara direto no Windows Setup da ISO (instalador grafico, pronto para testar a imagem).");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao agendar boot do instalador: {ex.Message}");
            }
        }

        /// <summary>
        /// Caminho persistente onde logs gerados pelo WinPE são copiados (X:\KitLugiaPE\*.log → C:\KitLugia_WinPE_Log.txt).
        /// O startnet.cmd do WinPE deve grave aqui também (X: é volátil, então gravamos um mirror em C:).
        /// </summary>
        public static string WinpePersistentLogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia", "WinPE", "last_run.log");

        /// <summary>
        /// Nome do arquivo marcador que o WinPE usa para identificar o drive alvo do shrink.
        /// Gravado na raiz do drive selecionado antes do reboot, procurado pelo startnet.cmd no WinPE.
        /// </summary>
        public const string ShrinkMarkerFile = "KL_SHRINK_TARGET.dat";

        /// <summary>
        /// GUID fixo da entrada BCD de boot do WinPE Shrink.
        /// Entrada ÚNICA reutilizada a cada agendamento (não acumula entradas no boot manager).
        /// Boot via /bootsequence one-time; sem displayorder, então não fica no menu do Windows.
        /// </summary>
        private const string ShrinkBcdGuid = "{2c9f4b6a-1e7d-4a8f-9c3b-5f6d7e8a9b0c}";

        /// <summary>
        /// GUID fixo da entrada BCD do Fresh Install + Preservacao.
        /// Entrada UNICA reutilizada a cada agendamento (nao acumula no boot manager).
        /// Boot via /bootsequence one-time; sem displayorder, entao nao fica no menu do Windows.
        /// </summary>
        private const string ReinstallBcdGuid = "{4d3e5f7a-2b8c-4d9e-8f0a-1c2d3e4f5a6b}";

        /// <summary>
        /// Marcador da CONVERSÃO MBR/GPT via WinPE (mesmo padrão do shrink).
        /// Contém CONVERT=gpt|mbr + DISK=N + SIGNATURE=... (rastreabilidade; a identificação
        /// primária no WinPE é pela assinatura/GUID do disco, não pelo número).
        /// </summary>
        public const string ConvertMarkerFile = "KL_CONVERT_TARGET.dat";

        /// <summary>
        /// GUID fixo da entrada BCD da conversão via WinPE (entrada única, sem acumular).
        /// </summary>
        private const string ConvertBcdGuid = "{6c8e0f2a-4d5e-4f1a-9b2c-6d3e4f5a6b7c}";

        /// <summary>
        /// Marcador na raiz da particao ALVO do Fresh Install (o WinPE procura por ele
        /// para confirmar que achou a particao certa — mesmo padrao do KL_SHRINK_TARGET.dat).
        /// </summary>
        public const string ReinstallMarkerFile = "KL_REINSTALL_PRESERVE.dat";

        /// <summary>
        /// Log persistente do Fresh Install gravado na raiz da particao alvo
        /// (viram C:\ depois do reboot, lido pelo ReadAllWinpeLogs).
        /// </summary>
        public const string ReinstallLogFile = "KitLugia_FreshInstall_Log.txt";

        private static readonly string BcdTimeoutSaveFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KitLugia", "bcd_timeout.txt");

        /// <summary>
        /// Limpa arquivos marcadores de shrink em todas as unidades montadas.
        /// Chamado após o usuário verificar os logs ou antes de um novo shrink.
        /// </summary>
        public static void CleanupShrinkMarker()
        {
            try
            {
                foreach (var di in DriveInfo.GetDrives())
                {
                    if (di.IsReady && di.DriveType == DriveType.Fixed)
                    {
                        string marker = Path.Combine(di.RootDirectory.FullName, ShrinkMarkerFile);
                        try { if (File.Exists(marker)) { File.Delete(marker); Log($"Marcador removido: {marker}"); } } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        /// <summary>
        /// Lê todos os arquivos de log WinPE disponíveis em locais conhecidos (X:\KitLugiaPE\*.log, C:\KitLugia_WinPE_Log.txt, LocalAppData).
        /// Retorna um dicionário { caminho, conteúdo }.
        /// </summary>
        public static Dictionary<string, string> ReadAllWinpeLogs()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] candidates =
            {
                WinpePersistentLogPath,
                Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "KitLugia_WinPE_Log.txt"),
                @"X:\KitLugiaPE\result.log",
                @"X:\KitLugiaPE\shrink_result.log",
            };
            foreach (var path in candidates)
            {
                try
                {
                    if (File.Exists(path) && !result.ContainsKey(path))
                        result[path] = File.ReadAllText(path);
                }
                catch { /* ignora */ }
            }
            // Log persistente do Fresh Install: gravado na raiz da particao alvo (letra variavel).
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;
                    string fiLog = Path.Combine(drive.RootDirectory.FullName, ReinstallLogFile);
                    try
                    {
                        if (File.Exists(fiLog) && !result.ContainsKey(fiLog))
                            result[fiLog] = File.ReadAllText(fiLog);
                    }
                    catch { /* volume inacessivel ou protegido */ }
                }
            }
            catch { /* ignora */ }
            // NOTA: CleanupShrinkMarker NÃO é chamado aqui para não remover o marcador
            // antes do WinPE ter chance de usá-lo. O WinPE apaga o marcador após o shrink.
            return result;
        }

        /// <summary>
        /// Detecta edições disponíveis em um ISO do Windows (install.wim/install.esd).
        /// </summary>
        public static async Task<List<string>> DetectIsoEditions(string isoPath)
        {
            Log($"Detectando edicoes no ISO: {isoPath}");
            var editions = new List<string>();

            try
            {
                string extractDir = Path.Combine(Path.GetTempPath(), "KitLugia", "IsoCheck");
                Directory.CreateDirectory(extractDir);

                // Mount ISO
                var (mc, mo) = await RunProcessCaptured("powershell.exe",
                    $"-NoProfile -Command \"Mount-DiskImage -ImagePath '{isoPath}' -StorageType ISO\"");
                if (mc != 0)
                {
                    Log($"Falha ao montar ISO: {mo}");
                    editions.Add("1 - Windows Pro (fallback)");
                    return editions;
                }

                await Task.Delay(2000);

                try
                {
                    // Get drive letter
                    var (lc, lo) = await RunProcessCaptured("powershell.exe",
                        $"-NoProfile -Command \"(Get-DiskImage -ImagePath '{isoPath}' | Get-Volume).DriveLetter\"");
                    string driveLetter = (lc == 0 ? lo?.Trim() : null) ?? "";
                    if (string.IsNullOrEmpty(driveLetter) || driveLetter.Length > 2)
                    {
                        editions.Add("1 - Windows Pro (fallback)");
                        return editions;
                    }

                    char letter = driveLetter[0];
                    string installWim = $@"{letter}:\sources\install.wim";
                    string installEsd = $@"{letter}:\sources\install.esd";
                    string? wimFile = File.Exists(installWim) ? installWim : File.Exists(installEsd) ? installEsd : null;

                    if (wimFile == null)
                    {
                        editions.Add("1 - Windows Pro (fallback)");
                        return editions;
                    }

                    // Get image info using dism
                    var (ec, edout) = await RunProcessCaptured("dism.exe",
                        $"/Get-WimInfo /WimFile:\"{wimFile}\"");
                    if (ec == 0 && !string.IsNullOrEmpty(edout))
                    {
                        var lines = edout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int currentIndex = 0;
                        string currentName = "";

                        foreach (var line in lines)
                        {
                            if (line.Trim().StartsWith("Index :"))
                                int.TryParse(line.Split(':')[1].Trim(), out currentIndex);
                            else if (line.Trim().StartsWith("Name :"))
                                currentName = line.Split(':')[1].Trim();
                            else if (line.Trim().StartsWith("Description :") && currentIndex > 0)
                            {
                                editions.Add($"{currentIndex} - {currentName}");
                                currentIndex = 0;
                                currentName = "";
                            }
                        }
                    }

                    if (editions.Count == 0)
                        editions.Add("1 - Windows Pro (fallback)");
                }
                finally
                {
                    await RunProcessCaptured("powershell.exe",
                        $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{isoPath}'\"");
                }
            }
            catch (Exception ex)
            {
                Log($"Erro ao detectar edicoes: {ex.Message}");
                editions.Add("1 - Windows Pro (fallback)");
            }

            return editions;
        }

        /// <summary>
        /// Resolve a particao alvo (disco/particao/espaco) por letra usando a enumeracao
        /// moderna (PartitionManager.GetAllDisks — IOCTL nativo primeiro, Storage API, legado).
        /// </summary>
        private static (int disk, int part, ulong size, ulong free, string fs) FindTargetPartition(string driveLetter)
        {
            string dl = driveLetter.Trim().TrimEnd(':');
            try
            {
                var disks = PartitionManager.GetAllDisks();
                foreach (var d in disks)
                {
                    var p = d.Partitions.FirstOrDefault(x =>
                        !x.IsUnallocated &&
                        x.DriveLetter.Equals(dl + ":", StringComparison.OrdinalIgnoreCase));
                    if (p != null)
                        return ((int)d.Index, (int)p.Index, p.Size, p.FreeSpace, p.FileSystem);
                }
                Log($"FindTargetPartition: letra {dl}: nao encontrada nas {disks.Count} discos enumerados.");
            }
            catch (Exception ex)
            {
                Log($"FindTargetPartition: {ex.Message}");
            }
            return (0, 0, 0, 0, "");
        }

        /// <summary>
        /// Resolve a particao EFI/System (ESP) para o bcdboot no WinPE.
        /// Prioridade: GPT EFI (type/label), depois flag de sistema/BOOT nativa.
        /// </summary>
        private static (int disk, int part) FindEfiPartition()
        {
            try
            {
                var disks = PartitionManager.GetAllDisks();
                foreach (var d in disks)
                {
                    foreach (var p in d.Partitions)
                    {
                        if (p.IsUnallocated) continue;
                        bool isEfi =
                            p.Type.Contains("EFI", StringComparison.OrdinalIgnoreCase) ||
                            p.Label.Contains("EFI", StringComparison.OrdinalIgnoreCase) ||
                            p.Type.Contains("System", StringComparison.OrdinalIgnoreCase);
                        if (isEfi)
                            return ((int)d.Index, (int)p.Index);
                    }
                    // MBR: particao ativa (BOOT flag)
                    foreach (var p in d.Partitions)
                    {
                        if (!p.IsUnallocated && (p.IsBootFlag || p.IsSystemFlag))
                            return ((int)d.Index, (int)p.Index);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"FindEfiPartition: {ex.Message}");
            }
            return (0, 0);
        }

        /// <summary>
        /// Agenda o fresh install com preservação de dados via WinPE.
        /// Salva config, extrai ISO, exporta drivers, cria custom boot.wim com startnet.cmd, agenda reboot.
        /// </summary>
        public static async Task<(bool ok, string msg)> ScheduleReinstallPreserve(PreservationOptions options)
        {
            Log("=== ScheduleReinstallPreserve ===");
            Log($"Alvo: {options.TargetDrive}: | ISO: {options.IsoPath} | Edicao: {options.EditionIndex}");

            try
            {
                string targetDrive = options.TargetDrive.Trim().TrimEnd(':');
                if (string.IsNullOrEmpty(targetDrive))
                    return (false, "Particao alvo invalida.");

                string rootDrive = Path.GetPathRoot(Environment.SystemDirectory)?.Replace(":\\", "") ?? "C";
                string targetRoot = $"{targetDrive}:\\";

                // 0. Resolve disco/particao alvo + ESP pela enumeracao moderna (PartitionManager)
                var (tDisk, tPart, _, tFree, tFs) = FindTargetPartition(targetDrive);
                Log($"Particao alvo resolvida: DISK={tDisk} PART={tPart} FS={tFs} livre={(tFree / (1024.0 * 1024 * 1024)):F1} GB");
                if (tDisk <= 0 || tPart <= 0)
                    return (false, $"Nao foi possivel resolver a particao {targetDrive}: via enumeracao. Verifique se a letra esta montada.");
                bool canExtractHost = tFree == 0 || tFree >= 8UL * 1024 * 1024 * 1024;
                if (!canExtractHost)
                    Log($"Aviso: espaco livre baixo ({tFree / (1024.0 * 1024 * 1024):F1} GB). O host nao extraira o ISO; o WinPE deletara o Windows antigo e extraira do ISO original.");

                var (eDisk, ePart) = FindEfiPartition();
                Log($"ESP resolvida: DISK={eDisk} PART={ePart}");

                // 1. Config + drivers NA PARTICao ALVO (o WinPE ve sem depender do C: host)
                string configDir = Path.Combine(targetRoot, "KL_REINSTALL");
                Directory.CreateDirectory(configDir);
                string configJson = System.Text.Json.JsonSerializer.Serialize(options);
                File.WriteAllText(Path.Combine(configDir, "config.json"), configJson);

                if (options.PreserveDrivers)
                {
                    string driverDir = Path.Combine(configDir, "Drivers");
                    Directory.CreateDirectory(driverDir);
                    Log("Exportando drivers do host para " + driverDir);
                    await ExportHostDrivers(driverDir);
                }

                // 2. Extrai ISO para a raiz da particao ALVO (WindowsInstallation)
                string installDir = Path.Combine(targetRoot, "WindowsInstallation");
                if (!string.IsNullOrEmpty(options.IsoPath) && File.Exists(options.IsoPath) && canExtractHost)
                {
                    string wimInDir = Path.Combine(installDir, "sources", "install.wim");
                    string esdInDir = Path.Combine(installDir, "sources", "install.esd");
                    if (!File.Exists(wimInDir) && !File.Exists(esdInDir))
                    {
                        Log($"Extraindo install.wim/esd do ISO para {installDir}...");
                        string? sevenZip = FindSevenZipPath();
                        if (sevenZip != null)
                        {
                            var (extCode, extOut) = await RunProcessCaptured(sevenZip,
                                $"x \"{options.IsoPath}\" -o{installDir} -y sources\\install.wim sources\\install.esd");
                            if (File.Exists(wimInDir) || File.Exists(esdInDir))
                            {
                                Log($"install.wim/esd extraido com sucesso para {installDir} (codigo {extCode}).");
                            }
                            else
                            {
                                Log($"Extracao seletiva vazia (codigo {extCode}): {extOut}");
                                Log("Extraindo ISO completo como fallback...");
                                var (fullCode, fullOut) = await RunProcessCaptured(sevenZip,
                                    $"x \"{options.IsoPath}\" -o{installDir} -y");
                                if (File.Exists(wimInDir) || File.Exists(esdInDir))
                                    Log($"ISO extraido por completo para {installDir} (codigo {fullCode}).");
                                else
                                    Log($"Aviso: extracao completa retornou {fullCode}: {fullOut}");
                            }
                        }
                        else
                        {
                            Log("Aviso: 7z nao encontrado para extracao do ISO; WinPE tentara montagem.");
                        }
                    }
                    else
                    {
                        Log($"WIM/ESD ja existe em {installDir}; pulando extracao.");
                    }
                }

                // 3. Gera startnet.cmd com DISK/PART/ESP embutidos
                string startnetContent = RamdiskReinstallPreserveStartnetCmd(options, configDir, targetDrive, tDisk, tPart, eDisk, ePart);

                // 4. Cria custom boot.wim com o startnet.cmd do fresh install
                string klWinpe = @"C:\KL_WINPE";
                string customWim = Path.Combine(klWinpe, "reinstall_boot.wim");
                string baseWim = Path.Combine(klWinpe, "boot.wim");

                if (!File.Exists(baseWim))
                {
                    Log("WinPE nao preparado. Preparando automaticamente (baixar/criar boot.wim)...");
                    var (prepOk, prepMsg) = await PrepareWinpeBoot();
                    if (!prepOk)
                        return (false, $"WinPE ausente e falha ao preparar automaticamente: {prepMsg}");
                    if (!File.Exists(baseWim))
                        return (false, $"WinPE preparado, mas boot.wim nao encontrado em {klWinpe}.");
                    Log("WinPE preparado automaticamente com sucesso.");
                }

                if (File.Exists(customWim))
                    File.Delete(customWim);
                File.Copy(baseWim, customWim);

                bool injected = await WinpeBuilder.CustomizeWinpeWimFlatAsync(customWim, startnetContent);
                if (!injected)
                    Log("Aviso: falha ao injetar startnet.cmd; usando boot.wim padrao.");

                bool wimlibInjected = await WinpeBuilder.InjectWimlibIntoWimAsync(customWim);
                if (wimlibInjected)
                    Log("wimlib-imagex injetado no custom boot.wim para apply acelerado.");
                else
                    Log("wimlib nao injetado; startnet.cmd usara DISM como fallback.");

                bool sevenZipInjected = await WinpeBuilder.Inject7zIntoWimAsync(customWim);
                if (sevenZipInjected)
                    Log("7z.exe injetado no custom boot.wim para extracao do ISO dentro do WinPE.");
                else
                    Log("7z nao injetado; o WinPE dependera do install.wim pre-extraido ou montagem manual do ISO.");

                // 5. Marcador na raiz da particao ALVO (fallback de deteccao no WinPE)
                string markerFile = Path.Combine(targetRoot, ReinstallMarkerFile);
                File.WriteAllText(markerFile,
                    $"TARGET_DRIVE={targetDrive}\r\n" +
                    $"TARGET_DISK={tDisk}\r\n" +
                    $"TARGET_PARTITION={tPart}\r\n" +
                    $"ESP_DISK={eDisk}\r\n" +
                    $"ESP_PARTITION={ePart}\r\n" +
                    $"EDITION_INDEX={options.EditionIndex}\r\n" +
                    $"CONFIG_DIR=KL_REINSTALL");

                // Log persistente: apaga execucao anterior para comecar limpo
                try { if (File.Exists(Path.Combine(targetRoot, ReinstallLogFile))) File.Delete(Path.Combine(targetRoot, ReinstallLogFile)); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                // 6. Entrada BCD unica (GUID fixo) + bootsequence one-time
                try
                {
                    string? bcdGuid = await CreateRamdiskEntry(
                        "KitLugia - Fresh Install + Preservacao", rootDrive,
                        @"\KL_WINPE\reinstall_boot.wim", @"\KL_WINPE\boot.sdi",
                        fixedGuid: ReinstallBcdGuid);
                    if (bcdGuid == null)
                    {
                        Log("Falha ao criar entrada para custom boot.wim; usando base.");
                        bcdGuid = await CreateRamdiskEntry(
                            "KitLugia - Fresh Install + Preservacao", rootDrive,
                            @"\KL_WINPE\boot.wim", @"\KL_WINPE\boot.sdi",
                            fixedGuid: ReinstallBcdGuid);
                        if (bcdGuid == null)
                            return (false, "Falha ao criar entrada de boot WinPE.");
                    }

                    var (bsCode, bsOut) = await RunProcessCaptured("bcdedit.exe", $"/bootsequence {bcdGuid}");
                    Log($"Bootsequence Fresh Install configurado (codigo {bsCode}): {bsOut}");
                    if (bsCode != 0)
                    {
                        Log("Bootsequence falhou; adicionando entrada ao menu com timeout como fallback.");
                        await SaveOriginalBcdTimeout();
                        await RunProcessCaptured("bcdedit.exe", "/timeout 10");
                        await RunProcessCaptured("bcdedit.exe", $"/displayorder {bcdGuid} /addlast");
                    }
                }
                catch (Exception bcdEx)
                {
                    Log($"Aviso: nao foi possivel configurar bootsequence: {bcdEx.Message}");
                }

                // 5b. PREFLIGHT — nao agenda reboot se o WIM/SDI/BCD nao estiverem prontos.
                //     Mesmo padrao do shrink (docs/KITLUGIA_PREOS_GAPS.md §4, item B).
                {
                    string reinstallWim = File.Exists(customWim) ? customWim : baseWim;
                    var (preOk, preReport) = await PreOSPreflightAsync(
                        reinstallWim, ReinstallBcdGuid, targetDrive ?? "C");
                    if (!preOk)
                    {
                        return (false,
                            "Nao foi possivel agendar o Fresh Install.\n\n" + preReport +
                            "\n\nNada foi agendado e o PC NAO vai reiniciar.");
                    }
                    Log("[PREFLIGHT] " + preReport);
                }

                // 6. Agenda reboot (mesmo padrao do shrink)
                Log("Reiniciando em 10 segundos...");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("shutdown", "/r /t 10 /c \"KitLugia Fresh Install\"")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using var _p = System.Diagnostics.Process.Start(psi);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                });

                Log($"Reinstall/Preserve agendado. DISK={tDisk} PART={tPart} ESP={eDisk}/{ePart} GUID={ReinstallBcdGuid}");
                return (true, $"Operacao agendada com sucesso!\n\n" +
                    $"Reboot para WinPE configurado (entrada unica, nao acumula no menu).\n" +
                    $"O sistema sera reiniciado em 10s para executar o fresh install.\n" +
                    $"Alvo: {targetDrive}: (Disco {tDisk}, Particao {tPart})\n" +
                    $"Log persistente: {targetDrive}:\\{ReinstallLogFile}");
            }
            catch (Exception ex)
            {
                Log($"Erro: {ex.Message}");
                return (false, $"Erro: {ex.Message}");
            }
        }

        /// <summary>
        /// Gera o conteudo do startnet.cmd para o Fresh Install + Preservacao de Dados.
        /// Script completo WinPE que faz: backup → DISM Apply → merge registry → restore → reboot.
        /// Deteccao de particao: DISK/PART embutidos (enumeracao do host) com CONFIRMACAO pelo
        /// marcador KL_REINSTALL_PRESERVE.dat + fallback scan por marcador (metodo que sempre funciona).
        /// Log persistente em Z:\KitLugia_FreshInstall_Log.txt (Status: OK/FAIL).
        /// </summary>
        private static string RamdiskReinstallPreserveStartnetCmd(PreservationOptions options, string configDir, string targetDrive, int tDisk, int tPart, int eDisk, int ePart)
        {
            var sb = new StringBuilder();
            string isoPathEscaped = options.IsoPath.Replace("'", "''");

            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal enabledelayedexpansion");
            sb.AppendLine();
            sb.AppendLine("rem =============================================");
            sb.AppendLine("rem  KitLugia - Fresh Install + Preservacao");
            sb.AppendLine("rem  startnet.cmd (gerado automaticamente)");
            sb.AppendLine("rem =============================================");
            sb.AppendLine();
            sb.AppendLine("wpeinit");
            sb.AppendLine("ping -n 3 127.0.0.1 > nul");
            sb.AppendLine();

            // === CONFIG (embedded by C# generator) ===
            sb.AppendLine("rem === CONFIGURACAO ===");
            sb.AppendLine($"set CFG_DRIVE={targetDrive}");
            sb.AppendLine($"set CFG_EDITION={options.EditionIndex}");
            sb.AppendLine($"set CFG_PRESERVE_USERS={(options.PreserveUsers ? "1" : "0")}");
            sb.AppendLine($"set CFG_PRESERVE_PROGRAM_FILES={(options.PreserveProgramFiles ? "1" : "0")}");
            sb.AppendLine($"set CFG_PRESERVE_REGISTRY={(options.PreserveRegistry ? "1" : "0")}");
            sb.AppendLine($"set CFG_PRESERVE_PERSONALIZATION={(options.PreservePersonalization ? "1" : "0")}");
            sb.AppendLine($"set CFG_PRESERVE_DRIVERS={(options.PreserveDrivers ? "1" : "0")}");
            string isoFile = string.IsNullOrEmpty(options.IsoPath) ? "" : Path.GetFileName(options.IsoPath) ?? "";
            sb.AppendLine($"set CFG_ISO_FILE={isoFile}");
            sb.AppendLine($"set CFG_TARGET_DISK={tDisk}");
            sb.AppendLine($"set CFG_TARGET_PARTITION={tPart}");
            sb.AppendLine($"set CFG_ESP_DISK={eDisk}");
            sb.AppendLine($"set CFG_ESP_PARTITION={ePart}");
            sb.AppendLine("rem CFG_CONFIG_DIR e calculado apos a deteccao da letra WIN (nao fixo em Z:)");
            sb.AppendLine();

            sb.AppendLine("echo =============================================");
            sb.AppendLine("echo  KitLugia - Fresh Install + Preservacao");
            sb.AppendLine("echo =============================================");
            sb.AppendLine();

            // === Find target partition: embedded numbers first, marker fallback ===
            sb.AppendLine("rem === DETECTAR PARTICAO === ");
            sb.AppendLine("echo Procurando particao alvo (marcador KL_REINSTALL_PRESERVE.dat)...");
            sb.AppendLine("set PART_OK=0");
            sb.AppendLine("if not \"!CFG_TARGET_PARTITION!\"==\"0\" (");
            sb.AppendLine("  echo Alvo embutido: DISK=!CFG_TARGET_DISK! PART=!CFG_TARGET_PARTITION!. Tentando letras livres Z Y W...");
            sb.AppendLine("  for %%L in (Z Y W V U T R Q P O N M L K J I H G F E D C) do (");
            sb.AppendLine("    if not defined WIN (");
            sb.AppendLine("      if not exist %%L:\\ (");
            sb.AppendLine("        echo select disk !CFG_TARGET_DISK! > X:\\p.txt");
            sb.AppendLine("        echo select partition !CFG_TARGET_PARTITION! >> X:\\p.txt");
            sb.AppendLine("        echo assign letter=%%L >> X:\\p.txt");
            sb.AppendLine("        diskpart /s X:\\p.txt >nul 2>&1");
            sb.AppendLine("        if exist %%L:\\KL_REINSTALL_PRESERVE.dat (");
            sb.AppendLine("          set WIN=%%L");
            sb.AppendLine("        ) else (");
            sb.AppendLine("          echo select volume %%L > X:\\unlz.txt");
            sb.AppendLine("          echo remove letter=%%L >> X:\\unlz.txt");
            sb.AppendLine("          diskpart /s X:\\unlz.txt >nul 2>&1");
            sb.AppendLine("        )");
            sb.AppendLine("      )");
            sb.AppendLine("    )");
            sb.AppendLine("  )");
            sb.AppendLine("  if defined WIN (");
            sb.AppendLine("    echo Alvo embutido confirmado: montado como !WIN!:");
            sb.AppendLine("    set PART_OK=1");
            sb.AppendLine("  ) else (");
            sb.AppendLine("    echo Alvo embutido nao confirmado; scan por marcador em todos os discos...");
            sb.AppendLine("    set SCNL=");
            sb.AppendLine("    for %%L in (Z Y W V U T R Q P O N M L K J I H G F E D C) do (");
            sb.AppendLine("      if not defined SCNL if not exist %%L:\\ set SCNL=%%L");
            sb.AppendLine("    )");
            sb.AppendLine("    for /l %%d in (0,1,4) do (");
            sb.AppendLine("      for /l %%p in (1,1,10) do (");
            sb.AppendLine("        if not defined WIN (");
            sb.AppendLine("          echo select disk %%d > X:\\find_kl.txt");
            sb.AppendLine("          echo select partition %%p >> X:\\find_kl.txt");
            sb.AppendLine("          echo assign letter=!SCNL! >> X:\\find_kl.txt");
            sb.AppendLine("          diskpart /s X:\\find_kl.txt >nul 2>&1");
            sb.AppendLine("          if exist !SCNL!:\\KL_REINSTALL_PRESERVE.dat (");
            sb.AppendLine("            set WIN=!SCNL!");
            sb.AppendLine("            set PART_OK=1");
            sb.AppendLine("            goto :part_found");
            sb.AppendLine("          )");
            sb.AppendLine("          echo select volume !SCNL! > X:\\unlk.txt 2>nul");
            sb.AppendLine("          echo remove letter=!SCNL! >> X:\\unlk.txt");
            sb.AppendLine("          diskpart /s X:\\unlk.txt >nul 2>&1");
            sb.AppendLine("        )");
            sb.AppendLine("      )");
            sb.AppendLine("    )");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine(":part_found");
            sb.AppendLine("if not \"!PART_OK!\"==\"1\" (");
            sb.AppendLine("  echo ERRO: Particao alvo nao encontrada - marcador KL_REINSTALL_PRESERVE.dat ausente.");
            sb.AppendLine("  echo Status: FAIL - particao alvo nao encontrada > X:\\KitLugia_FreshInstall_Log.txt");
            sb.AppendLine("  echo O marcador deve estar na raiz da particao onde o fresh install sera aplicado.");
            sb.AppendLine("  pause");
            sb.AppendLine("  exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine();

            // Work drive + persistent log
            sb.AppendLine("if not defined WIN set WIN=Z");
            sb.AppendLine("set \"SAFE=!WIN!:\\!\"");
            sb.AppendLine("set PLOG=!WIN!:\\KitLugia_FreshInstall_Log.txt");
            sb.AppendLine("set \"CFG_CONFIG_DIR=!WIN!:\\KL_REINSTALL\"");
            sb.AppendLine("echo [%date% %time%] Inicio - particao alvo montada como !WIN!: (DISK=!CFG_TARGET_DISK! PART=!CFG_TARGET_PARTITION!) >> \"!PLOG!\"");
            sb.AppendLine();

            // === PHASE 1: BACKUP ===
            sb.AppendLine("rem ===== FASE 1/5 - BACKUP ===== ");
            sb.AppendLine("echo.");
            sb.AppendLine("echo ===== FASE 1/5 - BACKUP DE DADOS ===== ");
            sb.AppendLine();
            sb.AppendLine("if exist !SAFE! (");
            sb.AppendLine("  echo Backup anterior encontrado em !SAFE!; renomeando para nao abortar...");
            sb.AppendLine("  set BKOLD=_old_!RANDOM!");
            sb.AppendLine("  ren \"!SAFE!\" \"!BKOLD!\" >nul 2>&1");
            sb.AppendLine("  if exist !SAFE! (");
            sb.AppendLine("    echo ERRO: nao foi possivel renomear !SAFE!.");
            sb.AppendLine("    echo Status: FAIL - backup anterior nao pode ser renomeado >> \"!PLOG!\"");
            sb.AppendLine("    pause");
            sb.AppendLine("    exit /b 1");
            sb.AppendLine("  ) else (");
            sb.AppendLine("    echo Backup anterior mantido como !WIN!:\\!BKOLD! para recuperacao manual.");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine("mkdir !SAFE!");
            sb.AppendLine();

            // 1.1 Move Users
            sb.AppendLine("if \"!CFG_PRESERVE_USERS!\"==\"1\" (");
            sb.AppendLine("  echo [1/7] Movendo Users...");
            sb.AppendLine("  robocopy !WIN!\\Users !SAFE!\\Users /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine(")");
            sb.AppendLine();

            // 1.2 Move ProgramData
            sb.AppendLine("echo [2/7] Movendo ProgramData...");
            sb.AppendLine("robocopy !WIN!\\ProgramData !SAFE!\\ProgramData /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine();

            // 1.3 Move Program Files (optional)
            sb.AppendLine("if \"!CFG_PRESERVE_PROGRAM_FILES!\"==\"1\" (");
            sb.AppendLine("  echo [3/7] Movendo Program Files...");
            sb.AppendLine("  robocopy \"!WIN!\\Program Files\" \"!SAFE!\\Program Files\" /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine("  if exist \"!WIN!\\Program Files (x86)\" (");
            sb.AppendLine("    robocopy \"!WIN!\\Program Files (x86)\" \"!SAFE!\\Program Files (x86)\" /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            // 1.4 Export registry hives
            sb.AppendLine("if \"!CFG_PRESERVE_REGISTRY!\"==\"1\" (");
            sb.AppendLine("  echo [4/7] Exportando registry...");
            sb.AppendLine("  mkdir !SAFE!\\reg");
            sb.AppendLine("  reg save HKLM\\SOFTWARE !SAFE!\\reg\\OLD_SOFTWARE");
            sb.AppendLine("  reg save HKLM\\SYSTEM !SAFE!\\reg\\OLD_SYSTEM");
            sb.AppendLine("  reg save HKLM\\SAM !SAFE!\\reg\\OLD_SAM");
            sb.AppendLine(")");
            sb.AppendLine();

            // 1.5 Export personalization (HKCU for all users)
            sb.AppendLine("if \"!CFG_PRESERVE_PERSONALIZATION!\"==\"1\" (");
            sb.AppendLine("  echo [5/7] Exportando personalizacao...");
            sb.AppendLine("  mkdir !SAFE!\\reg");
            sb.AppendLine("  rem Exporta HKCU de cada usuario via NTUSER.DAT");
            sb.AppendLine("  for /d %%u in (!SAFE!\\Users\\*) do (");
            sb.AppendLine("    if exist \"%%u\\NTUSER.DAT\" (");
            sb.AppendLine("      reg load HKLM\\TempUser \"%%u\\NTUSER.DAT\" >nul 2>&1");
            sb.AppendLine("      if not errorlevel 1 (");
            sb.AppendLine("        reg export \"HKLM\\TempUser\\Control Panel\\Desktop\" \"!SAFE!\\reg\\%%~nxu_desktop.reg\" >nul 2>&1");
            sb.AppendLine("        reg export \"HKLM\\TempUser\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\" \"!SAFE!\\reg\\%%~nxu_explorer.reg\" >nul 2>&1");
            sb.AppendLine("        reg export \"HKLM\\TempUser\\Software\\Microsoft\\Windows\\CurrentVersion\\Themes\" \"!SAFE!\\reg\\%%~nxu_themes.reg\" >nul 2>&1");
            sb.AppendLine("        reg export \"HKLM\\TempUser\\Software\\Google\" \"!SAFE!\\reg\\%%~nxu_google.reg\" >nul 2>&1");
            sb.AppendLine("        reg export \"HKLM\\TempUser\\Software\\Mozilla\" \"!SAFE!\\reg\\%%~nxu_mozilla.reg\" >nul 2>&1");
            sb.AppendLine("        reg unload HKLM\\TempUser");
            sb.AppendLine("      )");
            sb.AppendLine("    )");
            sb.AppendLine("  )");
            sb.AppendLine("  rem Exporta redes WiFi");
            sb.AppendLine("  netsh wlan export profile folder=!SAFE!\\WiFi >nul 2>&1");
            sb.AppendLine(")");
            sb.AppendLine();

            // 1.6 Export drivers
            sb.AppendLine("if \"!CFG_PRESERVE_DRIVERS!\"==\"1\" (");
            sb.AppendLine("  echo [6/7] Exportando drivers...");
            sb.AppendLine("  if exist \"!CFG_CONFIG_DIR!\\Drivers\" (");
            sb.AppendLine("    xcopy /e /i /y \"!CFG_CONFIG_DIR!\\Drivers\" !SAFE!\\Drivers >nul");
            sb.AppendLine("  ) else (");
            sb.AppendLine("    mkdir !SAFE!\\Drivers");
            sb.AppendLine("    dism /online /export-driver /destination:!SAFE!\\Drivers");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            // 1.7 Move root items + fonts + hosts
            sb.AppendLine("echo [7/7] Coletando itens avulsos e fontes...");
            sb.AppendLine("copy !WIN!\\Windows\\System32\\drivers\\etc\\hosts !SAFE!\\hosts.txt /y >nul 2>&1");
            sb.AppendLine("robocopy !WIN!\\Windows\\Fonts !SAFE!\\Fonts /e /move /r:0 /np >nul 2>&1");
            sb.AppendLine("mkdir !SAFE!\\_root");
            sb.AppendLine("for /d %%i in (!WIN!\\*) do (");
            sb.AppendLine("  set \"name=%%~nxi\"");
            sb.AppendLine("  for %%e in (Windows Users \"Program Files\" \"Program Files (x86)\" ProgramData \"System Volume Information\" \"$Recycle.Bin\" Recovery ESD Recovery WindowsInstallation) do if /i \"!name!\"==\"%%~e\" set name=_skip");
            sb.AppendLine("  if not \"!name!\"==\"_skip\" (");
            sb.AppendLine("    robocopy \"%%i\" \"!SAFE!\\_root\\%%~nxi\" /copyall /b /xj /e /move /r:0 /np >nul");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("echo Backup concluido em !SAFE!");
            sb.AppendLine();

            // === LIBERAR ESPACO: REMOVER WINDOWS ANTIGO ===
            sb.AppendLine("rem ===== LIBERAR ESPACO - REMOVER WINDOWS ANTIGO =====");
            sb.AppendLine("echo.");
            sb.AppendLine("echo ===== LIBERANDO ESPACO: REMOVENDO WINDOWS ANTIGO =====");
            sb.AppendLine("rd /s /q !WIN!\\Windows 2>nul");
            sb.AppendLine("if not \"!CFG_PRESERVE_USERS!\"==\"1\" rd /s /q !WIN!\\Users 2>nul");
            sb.AppendLine("if not \"!CFG_PRESERVE_PROGRAM_FILES!\"==\"1\" (");
            sb.AppendLine("  rd /s /q \"!WIN!\\Program Files\" 2>nul");
            sb.AppendLine("  rd /s /q \"!WIN!\\Program Files (x86)\" 2>nul");
            sb.AppendLine(")");
            sb.AppendLine("rd /s /q !WIN!\\ProgramData 2>nul");
            sb.AppendLine("rd /s /q !WIN!\\Recovery 2>nul");
            sb.AppendLine("rd /s /q !WIN!\\ESD 2>nul");
            sb.AppendLine("echo Windows antigo removido. Espaco liberado.");
            sb.AppendLine();

            // === PHASE 2: APPLY WINDOWS ===
            sb.AppendLine("rem ===== FASE 2/5 - APLICAR WINDOWS =====");
            sb.AppendLine("echo.");
            sb.AppendLine("echo ===== FASE 2/5 - APLICAR WINDOWS =====");
            sb.AppendLine();

            sb.AppendLine("set WIM_FILE=");
            sb.AppendLine("if exist \"!WIN!\\WindowsInstallation\\sources\\install.wim\" set \"WIM_FILE=!WIN!\\WindowsInstallation\\sources\\install.wim\"");
            sb.AppendLine("if exist \"!WIN!\\WindowsInstallation\\sources\\install.esd\" set \"WIM_FILE=!WIN!\\WindowsInstallation\\sources\\install.esd\"");
            sb.AppendLine();

            sb.AppendLine("if \"!WIM_FILE!\"==\"\" (");
            sb.AppendLine("  echo WIM/ESD nao encontrado em WindowsInstallation.");
            sb.AppendLine("  if not \"!CFG_ISO_FILE!\"==\"\" (");
            sb.AppendLine("    echo Procurando o ISO !CFG_ISO_FILE! em todas as letras para extrair...");
            sb.AppendLine("    for %%d in (C D E F G H I J K L M N) do (");
            sb.AppendLine("      for /f \"delims=\" %%f in ('dir /b /s \"%%d:\\!CFG_ISO_FILE!\" 2^>nul') do (");
            sb.AppendLine("        if exist \"X:\\Windows\\System32\\7z.exe\" (");
            sb.AppendLine("          echo Extraindo install.wim de \"%%f\"...");
            sb.AppendLine("          X:\\Windows\\System32\\7z.exe x \"%%f\" -o\"!WIN!\\WindowsInstallation\" sources\\install.wim sources\\install.esd -y >nul 2>&1");
            sb.AppendLine("        ) else (");
            sb.AppendLine("          echo 7z.exe nao disponivel no WinPE; nao foi possivel extrair o ISO.");
            sb.AppendLine("        )");
            sb.AppendLine("      )");
            sb.AppendLine("    )");
            sb.AppendLine("  )");
            sb.AppendLine("  if exist \"!WIN!\\WindowsInstallation\\sources\\install.wim\" set \"WIM_FILE=!WIN!\\WindowsInstallation\\sources\\install.wim\"");
            sb.AppendLine("  if exist \"!WIN!\\WindowsInstallation\\sources\\install.esd\" set \"WIM_FILE=!WIN!\\WindowsInstallation\\sources\\install.esd\"");
            sb.AppendLine("  echo Tentando montar ISO em letras de unidade...");
            sb.AppendLine("  for %%d in (D E F G H I J K L M N) do (");
            sb.AppendLine("    if exist \"%%d:\\sources\\install.wim\" set \"WIM_FILE=%%d:\\sources\\install.wim\"");
            sb.AppendLine("    if exist \"%%d:\\sources\\install.esd\" set \"WIM_FILE=%%d:\\sources\\install.esd\"");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("if \"!WIM_FILE!\"==\"\" (");
            sb.AppendLine("  echo.");
            sb.AppendLine("  echo ===========================================");
            sb.AppendLine("  echo  NENHUM install.wim/install.esd ENCONTRADO!");
            sb.AppendLine("  echo ===========================================");
            sb.AppendLine("  echo.");
            sb.AppendLine("  echo Monte o ISO manualmente e pressione qualquer tecla.");
            sb.AppendLine("  pause");
            sb.AppendLine("  for %%d in (D E F G H I J K L M N) do (");
            sb.AppendLine("    if exist \"%%d:\\sources\\install.wim\" set \"WIM_FILE=%%d:\\sources\\install.wim\"");
            sb.AppendLine("    if exist \"%%d:\\sources\\install.esd\" set \"WIM_FILE=%%d:\\sources\\install.esd\"");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("if \"!WIM_FILE!\"==\"\" (");
            sb.AppendLine("  echo Ainda sem WIM. Abortando.");
            sb.AppendLine("  pause");
            sb.AppendLine("  exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine();

            // Create skeleton directories
            sb.AppendLine("echo Criando estrutura fantasma...");
            sb.AppendLine("mkdir !WIN!\\Windows\\System32\\config 2>nul");
            sb.AppendLine("mkdir !WIN!\\Users\\Default 2>nul");
            sb.AppendLine("mkdir !WIN!\\ProgramData 2>nul");
            sb.AppendLine("mkdir \"!WIN!\\Program Files\" 2>nul");
            sb.AppendLine("mkdir \"!WIN!\\Program Files (x86)\" 2>nul");
            sb.AppendLine();

            // Apply image (try wimlib first if available - 2-5x faster than DISM)
            sb.AppendLine("echo Aplicando Windows (indice !CFG_EDITION!)...");
            sb.AppendLine("echo Origem: \"!WIM_FILE!\"");
            sb.AppendLine("if exist X:\\Windows\\System32\\wimlib-imagex.exe (");
            sb.AppendLine("  echo wimlib-imagex detectado. Usando apply acelerado...");
            sb.AppendLine("  X:\\Windows\\System32\\wimlib-imagex.exe apply \"!WIM_FILE!\" !CFG_EDITION! !WIN!\\");
            sb.AppendLine("  if errorlevel 1 (");
            sb.AppendLine("    echo wimlib falhou. Tentando DISM como fallback...");
            sb.AppendLine("    dism /Apply-Image /ImageFile:\"!WIM_FILE!\" /Index:!CFG_EDITION! /ApplyDir:!WIN!\\");
            sb.AppendLine("  )");
            sb.AppendLine(") else (");
            sb.AppendLine("  dism /Apply-Image /ImageFile:\"!WIM_FILE!\" /Index:!CFG_EDITION! /ApplyDir:!WIN!\\");
            sb.AppendLine(")");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("  echo.");
            sb.AppendLine("  echo ERRO ao aplicar imagem Windows. Tentando novamente com indice 1...");
            sb.AppendLine("  if exist X:\\Windows\\System32\\wimlib-imagex.exe (");
            sb.AppendLine("    X:\\Windows\\System32\\wimlib-imagex.exe apply \"!WIM_FILE!\" 1 !WIN!\\");
            sb.AppendLine("  ) else (");
            sb.AppendLine("    dism /Apply-Image /ImageFile:\"!WIM_FILE!\" /Index:1 /ApplyDir:!WIN!\\");
            sb.AppendLine("  )");
            sb.AppendLine("  if errorlevel 1 (");
            sb.AppendLine("    echo ERRO fatal ao aplicar imagem. Verifique o WIM/ESD.");
            sb.AppendLine("    echo Status: FAIL - aplicacao da imagem >> \"!PLOG!\"");
            sb.AppendLine("    pause");
            sb.AppendLine("    exit /b 1");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine("echo Windows aplicado com sucesso.");
            sb.AppendLine();

            // === PHASE 3: REGISTRY MERGE ===
            sb.AppendLine("rem ===== FASE 3/5 - MERGE DE REGISTRY =====");
            sb.AppendLine("if \"!CFG_PRESERVE_REGISTRY!\"==\"1\" (");
            sb.AppendLine("  echo.");
            sb.AppendLine("  echo ===== FASE 3/5 - MERGE DE REGISTRY =====");
            sb.AppendLine("  call :merge_registry");
            sb.AppendLine(")");
            sb.AppendLine();

            // === PHASE 4: RESTORE ===
            sb.AppendLine("rem ===== FASE 4/5 - RESTAURAR DADOS =====");
            sb.AppendLine("echo.");
            sb.AppendLine("echo ===== FASE 4/5 - RESTAURAR DADOS =====");
            sb.AppendLine();

            sb.AppendLine("if \"!CFG_PRESERVE_USERS!\"==\"1\" (");
            sb.AppendLine("  echo Restaurando Users...");
            sb.AppendLine("  robocopy !SAFE!\\Users !WIN!\\Users /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("echo Restaurando ProgramData...");
            sb.AppendLine("robocopy !SAFE!\\ProgramData !WIN!\\ProgramData /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine();

            sb.AppendLine("if \"!CFG_PRESERVE_PROGRAM_FILES!\"==\"1\" (");
            sb.AppendLine("  echo Restaurando Program Files...");
            sb.AppendLine("  if exist \"!SAFE!\\Program Files\" (");
            sb.AppendLine("    robocopy \"!SAFE!\\Program Files\" \"!WIN!\\Program Files\" /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine("  )");
            sb.AppendLine("  if exist \"!SAFE!\\Program Files (x86)\" (");
            sb.AppendLine("    robocopy \"!SAFE!\\Program Files (x86)\" \"!WIN!\\Program Files (x86)\" /copyall /b /xj /e /move /r:0 /np");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("if \"!CFG_PRESERVE_DRIVERS!\"==\"1\" (");
            sb.AppendLine("  echo Restaurando drivers...");
            sb.AppendLine("  if exist !SAFE!\\Drivers (");
            sb.AppendLine("    mkdir !WIN!\\Windows\\System32\\DriverStore 2>nul");
            sb.AppendLine("    dism /image:!WIN!\\ /Add-Driver /Driver:!SAFE!\\Drivers /Recurse");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("echo Restaurando fontes...");
            sb.AppendLine("robocopy !SAFE!\\Fonts !WIN!\\Windows\\Fonts /e /move /r:0 /np >nul 2>&1");
            sb.AppendLine();

            sb.AppendLine("copy !SAFE!\\hosts.txt !WIN!\\Windows\\System32\\drivers\\etc\\hosts /y >nul 2>&1");
            sb.AppendLine();

            sb.AppendLine("echo Restaurando itens avulsos...");
            sb.AppendLine("robocopy !SAFE!\\_root !WIN!\\ /copyall /b /xj /e /move /r:0 /np >nul 2>&1");
            sb.AppendLine();

            sb.AppendLine("if exist !SAFE!\\WiFi (");
            sb.AppendLine("  echo Restaurando WiFi...");
            sb.AppendLine("  for %%x in (!SAFE!\\WiFi\\*.xml) do (");
            sb.AppendLine("    netsh wlan add profile filename=\"%%x\" >nul 2>&1");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("if exist !WIN!\\WindowsInstallation (");
            sb.AppendLine("  rd /s /q !WIN!\\WindowsInstallation 2>nul");
            sb.AppendLine(")");
            sb.AppendLine();

            // === PHASE 5: BOOTLOADER + REBOOT ===
            sb.AppendLine("rem ===== FASE 5/5 - BOOTLOADER + REBOOT =====");
            sb.AppendLine("echo.");
            sb.AppendLine("echo ===== FASE 5/5 - CONFIGURAR BOOTLOADER =====");
            sb.AppendLine();

            sb.AppendLine("echo Configurando bootloader...");
            sb.AppendLine("set BCDOK=0");
            sb.AppendLine("set ESPL=");
            sb.AppendLine("for %%L in (S T R Q P O N M L K J I H G F E D C) do (");
            sb.AppendLine("  if not defined ESPL if not exist %%L:\\ set ESPL=%%L");
            sb.AppendLine(")");
            sb.AppendLine("if not defined ESPL (");
            sb.AppendLine("  echo ERRO: nenhuma letra livre para montar a ESP.");
            sb.AppendLine("  set ESPL=S");
            sb.AppendLine(")");
            sb.AppendLine("if not \"!CFG_ESP_PARTITION!\"==\"0\" (");
            sb.AppendLine("  echo select disk !CFG_ESP_DISK! > X:\\esp_bcd.txt");
            sb.AppendLine("  echo select partition !CFG_ESP_PARTITION! >> X:\\esp_bcd.txt");
            sb.AppendLine("  echo assign letter=!ESPL! >> X:\\esp_bcd.txt");
            sb.AppendLine("  diskpart /s X:\\esp_bcd.txt >nul 2>&1");
            sb.AppendLine("  if exist !ESPL!:\\EFI (");
            sb.AppendLine("    echo ESP embutida confirmada: DISK=!CFG_ESP_DISK! PART=!CFG_ESP_PARTITION! montada como !ESPL!:");
            sb.AppendLine("    bcdboot !WIN!\\Windows /s !ESPL!:");
            sb.AppendLine("    set BCDOK=1");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine("if \"!BCDOK!\"==\"0\" (");
            sb.AppendLine("  echo ESP embutida nao confirmada; scan por particao EFI...");
            sb.AppendLine("  for /l %%d in (0,1,3) do (");
            sb.AppendLine("    for /l %%p in (1,1,10) do (");
            sb.AppendLine("      if not defined BCDOK (");
            sb.AppendLine("        echo select disk %%d > X:\\esp_bcd.txt");
            sb.AppendLine("        echo select partition %%p >> X:\\esp_bcd.txt");
            sb.AppendLine("        echo assign letter=!ESPL! >> X:\\esp_bcd.txt");
            sb.AppendLine("        diskpart /s X:\\esp_bcd.txt >nul 2>&1");
            sb.AppendLine("        if exist !ESPL!:\\EFI (");
            sb.AppendLine("          echo Particao EFI encontrada como !ESPL!:");
            sb.AppendLine("          bcdboot !WIN!\\Windows /s !ESPL!:");
            sb.AppendLine("          set BCDOK=1");
            sb.AppendLine("          goto :bcd_done");
            sb.AppendLine("        )");
            sb.AppendLine("        echo select volume !ESPL! > X:\\espr.txt 2>nul");
            sb.AppendLine("        echo remove letter=!ESPL! >> X:\\espr.txt");
            sb.AppendLine("        diskpart /s X:\\espr.txt >nul 2>&1");
            sb.AppendLine("      )");
            sb.AppendLine("    )");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine(":bcd_done");
            sb.AppendLine("if \"!BCDOK!\"==\"0\" (");
            sb.AppendLine("  echo EFI nao encontrada. Tentando bcdboot direto no Windows.");
            sb.AppendLine("  bcdboot !WIN!\\Windows /s !WIN!:");
            sb.AppendLine(")");
            sb.AppendLine();

            // Cleanup marker + config + unassign
            sb.AppendLine("del /f /q !WIN!\\KL_REINSTALL_PRESERVE.dat 2>nul");
            sb.AppendLine("if exist !WIN!\\KL_REINSTALL rd /s /q !WIN!\\KL_REINSTALL 2>nul");
            sb.AppendLine("echo select volume !WIN! > X:\\unlz.txt");
            sb.AppendLine("echo remove letter=!WIN! >> X:\\unlz.txt");
            sb.AppendLine("diskpart /s X:\\unlz.txt >nul 2>&1");
            sb.AppendLine();
            sb.AppendLine("echo [%date% %time%] Status: OK >> \"!PLOG!\"");

            sb.AppendLine("echo.");
            sb.AppendLine("echo =============================================");
            sb.AppendLine("echo  OPERACAO CONCLUIDA COM SUCESSO!");
            sb.AppendLine("echo  Remova qualquer midia e pressione qualquer");
            sb.AppendLine("echo  tecla para reiniciar no Windows novo.");
            sb.AppendLine("echo =============================================");
            sb.AppendLine("pause");
            sb.AppendLine("wpeutil reboot");
            sb.AppendLine();

            // === SUBROUTINES ===
            sb.AppendLine();
            sb.AppendLine("rem ===== SUBROTINA: MERGE DE REGISTRY =====");
            sb.AppendLine(":merge_registry");
            sb.AppendLine("echo Carregando registries para merge...");
            sb.AppendLine();

            sb.AppendLine("reg load HKLM\\NewSft !WIN!\\Windows\\System32\\config\\SOFTWARE");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("  echo ERRO: Nao foi possivel carregar novo registry - NewSft. Merge abortado.");
            sb.AppendLine("  goto :eof");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("reg load HKLM\\OldSft !SAFE!\\reg\\OLD_SOFTWARE");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("  echo ERRO: Nao foi possivel carregar registry antigo - OldSft. Merge abortado.");
            sb.AppendLine("  reg unload HKLM\\NewSft");
            sb.AppendLine("  goto :eof");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("echo Exportando ambos os registries...");
            sb.AppendLine("reg export HKLM\\OldSft !SAFE!\\reg\\old_full.reg >nul 2>&1");
            sb.AppendLine("reg export HKLM\\NewSft !SAFE!\\reg\\new_full.reg >nul 2>&1");
            sb.AppendLine();

            sb.AppendLine("echo Filtrando keys Microsoft do registry antigo...");
            sb.AppendLine("rem Remove linhas de keys Microsoft\\* mas preserva App Paths, Uninstall e WOW6432Node correspondente");
            sb.AppendLine("if exist !SAFE!\\reg\\old_full.reg (");
            sb.AppendLine("  findstr /v /i /c:\"\\\\Microsoft\\\\\" !SAFE!\\reg\\old_full.reg > !SAFE!\\reg\\old_filtered.reg");
            sb.AppendLine(") else (");
            sb.AppendLine("  echo old_full.reg nao encontrado. Criando filtrado vazio.");
            sb.AppendLine("  type nul > !SAFE!\\reg\\old_filtered.reg");
            sb.AppendLine(")");
            sb.AppendLine();

            sb.AppendLine("echo Exportando excecoes Microsoft (App Paths, Uninstall)...");
            sb.AppendLine("reg export \"HKLM\\OldSft\\Microsoft\\Windows\\CurrentVersion\\App Paths\" !SAFE!\\reg\\exc_apppaths.reg >nul 2>&1");
            sb.AppendLine("reg export \"HKLM\\OldSft\\Microsoft\\Windows\\CurrentVersion\\Uninstall\" !SAFE!\\reg\\exc_uninstall.reg >nul 2>&1");
            sb.AppendLine("reg export \"HKLM\\OldSft\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\App Paths\" !SAFE!\\reg\\exc_apppaths32.reg >nul 2>&1");
            sb.AppendLine("reg export \"HKLM\\OldSft\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\" !SAFE!\\reg\\exc_uninstall32.reg >nul 2>&1");
            sb.AppendLine();

            sb.AppendLine("echo Aplicando merge...");
            sb.AppendLine("reg import !SAFE!\\reg\\old_filtered.reg");
            sb.AppendLine("if exist !SAFE!\\reg\\exc_apppaths.reg reg import !SAFE!\\reg\\exc_apppaths.reg");
            sb.AppendLine("if exist !SAFE!\\reg\\exc_uninstall.reg reg import !SAFE!\\reg\\exc_uninstall.reg");
            sb.AppendLine("if exist !SAFE!\\reg\\exc_apppaths32.reg reg import !SAFE!\\reg\\exc_apppaths32.reg");
            sb.AppendLine("if exist !SAFE!\\reg\\exc_uninstall32.reg reg import !SAFE!\\reg\\exc_uninstall32.reg");
            sb.AppendLine();

            sb.AppendLine("echo Limpando...");
            sb.AppendLine("reg unload HKLM\\OldSft");
            sb.AppendLine("reg unload HKLM\\NewSft");
            sb.AppendLine();

            sb.AppendLine("echo Merge de registry concluido! Keys de programa preservadas no Windows novo.");
            sb.AppendLine("goto :eof");

            return sb.ToString();
        }
    }
}
