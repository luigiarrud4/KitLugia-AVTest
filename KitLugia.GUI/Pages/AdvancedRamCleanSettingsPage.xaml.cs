using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using KitLugia.Core;
using Application = System.Windows.Application;

namespace KitLugia.GUI.Pages
{
    public partial class AdvancedRamCleanSettingsPage : Page
    {
        private bool _isSavingSettings;
        private bool _isCleanedUp;
        private bool _loadCompleted;

        public AdvancedRamCleanSettingsPage()
        {
            InitializeComponent();
            _ = LoadSettingsAsync();
            CheckWindowsVersion();

            Unloaded += AdvancedRamCleanSettingsPage_Unloaded;

            SliderAutoReductLimit.ValueChanged += SliderAutoReductLimit_ValueChanged;
            SliderAutoReductInterval.ValueChanged += SliderAutoReductInterval_ValueChanged;
            SliderWarningLevel.ValueChanged += SliderWarningLevel_ValueChanged;
            SliderDangerLevel.ValueChanged += SliderDangerLevel_ValueChanged;
        }

        private void SliderAutoReductLimit_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            TxtAutoReductLimit.Text = $"{(int)e.NewValue}%";
        }

        private void SliderAutoReductInterval_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            TxtAutoReductInterval.Text = $"{(int)e.NewValue}s";
        }

        private void SliderWarningLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            TxtWarningLevel.Text = $"{(int)e.NewValue}%";
            if (SliderDangerLevel != null && SliderDangerLevel.Value <= e.NewValue)
                SliderDangerLevel.Value = Math.Min(SliderDangerLevel.Maximum, e.NewValue + 1);
        }

        private void SliderDangerLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            TxtDangerLevel.Text = $"{(int)e.NewValue}%";
            if (SliderWarningLevel != null && SliderWarningLevel.Value >= e.NewValue)
                SliderWarningLevel.Value = Math.Max(SliderWarningLevel.Minimum, e.NewValue - 1);
        }


        public void Cleanup()
        {
            _isCleanedUp = true;
            Unloaded -= AdvancedRamCleanSettingsPage_Unloaded;
            SliderAutoReductLimit.ValueChanged -= SliderAutoReductLimit_ValueChanged;
            SliderAutoReductInterval.ValueChanged -= SliderAutoReductInterval_ValueChanged;
            SliderWarningLevel.ValueChanged -= SliderWarningLevel_ValueChanged;
            SliderDangerLevel.ValueChanged -= SliderDangerLevel_ValueChanged;

            this.DataContext = null;
        }

        private void AdvancedRamCleanSettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            Cleanup();
        }
        
        private void CheckWindowsVersion()
        {
            var versionString = SystemInfo.GetWindowsVersionString();
            
            Logger.Log($"🖥️ Sistema detectado: {versionString}");
            
            // Desabilitar opções não suportadas
            if (!SystemInfo.IsFeatureSupported("RegistryCache"))
            {
                ChkRegistryCache.IsChecked = false;
                ChkRegistryCache.IsEnabled = false;
                Logger.Log("⚠️ Registry Cache desabilitado - não suportado nesta versão do Windows");
            }
            
            if (!SystemInfo.IsFeatureSupported("CombineMemoryLists"))
            {
                ChkCombineLists.IsChecked = false;
                ChkCombineLists.IsEnabled = false;
                Logger.Log("⚠️ Combine Memory Lists desabilitado - não suportado nesta versão do Windows");
            }
        }
        
        private async Task LoadSettingsAsync()
        {
            bool loadSucceeded = false;
            try
            {
            var data = await Task.Run<Dictionary<string, int>?>(() =>
            {
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\KitLugia\AdvancedRamClean");
                    if (key == null) return null;
                    return new Dictionary<string, int>
                    {
                        ["WorkingSet"] = ReadRegistryInt(key, "WorkingSet", 1),
                        ["SystemFileCache"] = ReadRegistryInt(key, "SystemFileCache", 1),
                        ["StandbyPriority0"] = ReadRegistryInt(key, "StandbyPriority0", 1),
                        ["StandbyList"] = ReadRegistryInt(key, "StandbyList", 0),
                        ["ModifiedList"] = ReadRegistryInt(key, "ModifiedList", 0),
                        ["CombineLists"] = ReadRegistryInt(key, "CombineLists", 1),
                        ["RegistryCache"] = ReadRegistryInt(key, "RegistryCache", 1),
                        ["ModifiedFileCache"] = ReadRegistryInt(key, "ModifiedFileCache", 1),
                        ["AutoReductLimit"] = Math.Clamp(ReadRegistryInt(key, "AutoReductLimit", 80), 50, 95),
                        ["AutoReductInterval"] = Math.Clamp(ReadRegistryInt(key, "AutoReductInterval", 30), 5, 120),
                        ["WarningLevel"] = Math.Clamp(ReadRegistryInt(key, "WarningLevel", 70), 50, 85),
                        ["DangerLevel"] = ReadRegistryInt(key, "DangerLevel", 90)
                    };
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
            });

            if (data == null || _isCleanedUp) return;

            data["DangerLevel"] = Math.Clamp(data["DangerLevel"], data["WarningLevel"] + 1, 95);

            ChkWorkingSet.IsChecked = data["WorkingSet"] == 1;
            ChkSystemFileCache.IsChecked = data["SystemFileCache"] == 1;
            ChkStandbyPriority0.IsChecked = data["StandbyPriority0"] == 1;
            ChkStandbyList.IsChecked = data["StandbyList"] == 1;
            ChkModifiedList.IsChecked = data["ModifiedList"] == 1;
            ChkCombineLists.IsChecked = data["CombineLists"] == 1;
            ChkRegistryCache.IsChecked = data["RegistryCache"] == 1;
            ChkModifiedFileCache.IsChecked = data["ModifiedFileCache"] == 1;
            SliderAutoReductLimit.Value = data["AutoReductLimit"];
            SliderAutoReductInterval.Value = data["AutoReductInterval"];
            SliderWarningLevel.Value = data["WarningLevel"];
            SliderDangerLevel.Value = data["DangerLevel"];
            TxtAutoReductLimit.Text = $"{data["AutoReductLimit"]}%";
            TxtAutoReductInterval.Text = $"{data["AutoReductInterval"]}s";
            TxtWarningLevel.Text = $"{data["WarningLevel"]}%";
            TxtDangerLevel.Text = $"{data["DangerLevel"]}%";
            CheckWindowsVersion();
            loadSucceeded = true;
            }
            catch (Exception ex)
            {
                Logger.LogError("AdvancedRamCleanSettingsPage.LoadSettings", ex.Message);
            }
            finally
            {
                // Salvar antes da carga terminar sobrescreveria o Registro com os valores do XAML
                _loadCompleted = loadSucceeded;
            }
        }
        
        private static int ReadRegistryInt(Microsoft.Win32.RegistryKey key, string name, int fallback)
        {
            try
            {
                object? value = key.GetValue(name);
                return value switch
                {
                    int i => i,
                    long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
                    string s when int.TryParse(s, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed) => parsed,
                    byte[] b when b.Length == 4 => BitConverter.ToInt32(b, 0),
                    _ => fallback
                };
            }
            catch { return fallback; }
        }

        private async Task<bool> SaveSettingsAsync()
        {
            var ws = ChkWorkingSet.IsChecked == true ? 1 : 0;
            var sfc = ChkSystemFileCache.IsChecked == true ? 1 : 0;
            var spo = ChkStandbyPriority0.IsChecked == true ? 1 : 0;
            var sl = ChkStandbyList.IsChecked == true ? 1 : 0;
            var ml = ChkModifiedList.IsChecked == true ? 1 : 0;
            var cl = ChkCombineLists.IsChecked == true ? 1 : 0;
            var rc = ChkRegistryCache.IsChecked == true ? 1 : 0;
            var mfc = ChkModifiedFileCache.IsChecked == true ? 1 : 0;
            var arl = (int)SliderAutoReductLimit.Value;
            var ari = (int)SliderAutoReductInterval.Value;
            var wl = Math.Clamp((int)SliderWarningLevel.Value, 50, 85);
            var dl = Math.Clamp((int)SliderDangerLevel.Value, wl + 1, 95);

            bool saved = await Task.Run(() =>
            {
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\KitLugia\AdvancedRamClean")
                        ?? throw new InvalidOperationException("Não foi possível abrir a chave de configurações de RAM.");
                    key.SetValue("WorkingSet", ws);
                    key.SetValue("SystemFileCache", sfc);
                    key.SetValue("StandbyPriority0", spo);
                    key.SetValue("StandbyList", sl);
                    key.SetValue("ModifiedList", ml);
                    key.SetValue("CombineLists", cl);
                    key.SetValue("RegistryCache", rc);
                    key.SetValue("ModifiedFileCache", mfc);
                    key.SetValue("AutoReductLimit", arl);
                    key.SetValue("AutoReductInterval", ari);
                    key.SetValue("WarningLevel", wl);
                    key.SetValue("DangerLevel", dl);

                    // Relê o estado real antes de anunciar sucesso
                    var expected = new (string Name, int Value)[]
                    {
                        ("WorkingSet", ws), ("SystemFileCache", sfc), ("StandbyPriority0", spo),
                        ("StandbyList", sl), ("ModifiedList", ml), ("CombineLists", cl),
                        ("RegistryCache", rc), ("ModifiedFileCache", mfc),
                        ("AutoReductLimit", arl), ("AutoReductInterval", ari),
                        ("WarningLevel", wl), ("DangerLevel", dl)
                    };
                    foreach (var (name, value) in expected)
                    {
                        if (ReadRegistryInt(key, name, -1) != value)
                        {
                            Logger.LogError("AdvancedRamCleanSettingsPage.SaveSettings", $"Valor não confirmado após gravação: {name}");
                            return false;
                        }
                    }

                    Logger.Log("✅ AdvancedRamCleanSettings: Configurações salvas");
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.LogError("AdvancedRamCleanSettingsPage.SaveSettings", $"Erro: {ex.Message}");
                    return false;
                }
            });

            if (!saved) return false;

            if (Application.Current.MainWindow is MainWindow mainWindow)
                mainWindow.TrayService?.ReloadAdvancedRamSettings();
            return true;
        }
        
        private void BtnRestoreDefault_Click(object sender, RoutedEventArgs e)
        {
            // Restaurar configurações padrão do MemReduct
            ChkWorkingSet.IsChecked = true;
            ChkSystemFileCache.IsChecked = true;
            ChkStandbyPriority0.IsChecked = true;
            ChkStandbyList.IsChecked = false;
            ChkModifiedList.IsChecked = false;
            ChkCombineLists.IsChecked = true;
            ChkRegistryCache.IsChecked = true;
            ChkModifiedFileCache.IsChecked = true;
            
            SliderAutoReductLimit.Value = 80;
            SliderAutoReductInterval.Value = 30;
            SliderWarningLevel.Value = 70;
            SliderDangerLevel.Value = 90;
            
            Logger.Log("🔄 AdvancedRamCleanSettings: Restaurado para padrão MemReduct");
        }
        
        private async void BtnAggressiveMode_Click(object sender, RoutedEventArgs e)
        {
            if (_isSavingSettings) return;
            _isSavingSettings = true;
            try
            {
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    var result = await mw.ShowConfirmationDialog("Este modo habilita a Modified Page List, que pode causar travamentos. Deseja continuar?");
                    if (!result) return;
                }
                
                ChkWorkingSet.IsChecked = true;
                ChkSystemFileCache.IsChecked = true;
                ChkStandbyPriority0.IsChecked = true;
                ChkStandbyList.IsChecked = true;
                ChkModifiedList.IsChecked = true;
                ChkCombineLists.IsChecked = true;
                ChkRegistryCache.IsChecked = true;
                ChkModifiedFileCache.IsChecked = true;
                
                Logger.Log("⚠️ AdvancedRamCleanSettings: Modo agressivo ativado");
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnAggressiveMode_Click", ex.Message);
            }
            finally { _isSavingSettings = false; }
        }
        
        private async void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (_isSavingSettings) return;
            if (!_loadCompleted)
            {
                if (Application.Current.MainWindow is MainWindow loadingWindow)
                    loadingWindow.ShowError("CONFIGURAÇÕES", "As configurações ainda estão sendo carregadas. Aguarde e tente novamente; nada foi salvo.");
                return;
            }
            _isSavingSettings = true;
            try
            {
                if (!await SaveSettingsAsync())
                {
                    if (Application.Current.MainWindow is MainWindow failedWindow)
                        failedWindow.ShowError("CONFIGURAÇÕES", "Não foi possível salvar as configurações avançadas de RAM. Verifique o log e tente novamente.");
                    return;
                }
                
                if (Application.Current.MainWindow is MainWindow mw)
                {
                    mw.ShowSuccess("CONFIGURAÇÕES", "Configurações avançadas de limpeza de RAM salvas com sucesso!");
                    mw.NavigateToPage(PageType.TraySettings);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("BtnSave_Click", ex.Message);
            }
            finally { _isSavingSettings = false; }
        }
        
        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current.MainWindow is MainWindow mw)
                mw.NavigateToPage(PageType.TraySettings);
        }
    }
}
