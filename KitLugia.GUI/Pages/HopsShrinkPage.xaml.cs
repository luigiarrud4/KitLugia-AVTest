using KitLugia.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MessageBox = System.Windows.MessageBox;

namespace KitLugia.GUI.Pages
{
    public partial class HopsShrinkPage : Page
    {
        private List<DiskInfoEx> _disks = new();
        private bool _loading;
        private PartitionInfoEx? SelectedPartition => CmbPartition.SelectedItem as PartitionInfoEx;
        private DiskInfoEx? SelectedDisk => CmbDisk.SelectedItem as DiskInfoEx;

        public HopsShrinkPage()
        {
            InitializeComponent();
            Loaded += async (_, _) => await LoadDisksAsync();
        }

        private async Task LoadDisksAsync()
        {
            _loading = true;
            try
            {
                SetBusy("Enumerando discos físicos...");
                int previousDisk = SelectedDisk?.Index is uint oldIndex ? (int)oldIndex : -1;
                uint previousPartition = SelectedPartition?.Index ?? uint.MaxValue;
                _disks = await Task.Run(() => PartitionManager.GetAllDisks()) ?? new List<DiskInfoEx>();
                CmbDisk.ItemsSource = _disks;
                int diskIndex = _disks.FindIndex(d => (int)d.Index == previousDisk);
                CmbDisk.SelectedIndex = diskIndex >= 0 ? diskIndex : (_disks.Count > 0 ? 0 : -1);
                PopulatePartitions(SelectedDisk, previousPartition);
                WriteOutput($"Inventário atualizado: {_disks.Count} disco(s) físico(s), {_disks.Sum(d => d.Partitions?.Count(p => !p.IsUnallocated) ?? 0)} partição(ões) detectadas.");
            }
            catch (Exception ex)
            {
                WriteOutput("Falha ao enumerar discos: " + ex.Message);
                SetBusy("Falha ao carregar discos");
            }
            finally
            {
                _loading = false;
                UpdateSelectionSummary();
                if (TxtStatus.Text == "Enumerando discos físicos...") SetBusy("Pronto");
            }
        }

        private void CmbDisk_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            PopulatePartitions(SelectedDisk, uint.MaxValue);
            UpdateSelectionSummary();
        }

        private void PopulatePartitions(DiskInfoEx? disk, uint preferredPartition)
        {
            if (disk == null)
            {
                CmbPartition.ItemsSource = null;
                return;
            }
            var parts = disk.Partitions?.Where(p => !p.IsUnallocated).OrderBy(p => p.StartingOffset).ToList() ?? new List<PartitionInfoEx>();
            CmbPartition.ItemsSource = parts;
            int preferred = preferredPartition == uint.MaxValue
                ? -1
                : parts.FindIndex(p => p.Index == preferredPartition);
            int windowsVolume = parts.FindIndex(p => string.Equals(p.DriveLetter?.TrimEnd(':'), "C", StringComparison.OrdinalIgnoreCase));
            CmbPartition.SelectedIndex = preferred >= 0 ? preferred : (windowsVolume >= 0 ? windowsVolume : (parts.Count > 0 ? 0 : -1));
        }

        private void CmbPartition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loading) UpdateSelectionSummary();
        }

        private void UpdateSelectionSummary()
        {
            var disk = SelectedDisk;
            var part = SelectedPartition;
            if (disk == null)
            {
                TxtDiskInfo.Text = "Nenhum disco detectado";
                TxtTarget.Text = "Atualize a lista ou verifique as permissões do KitLugia.";
                return;
            }
            TxtDiskInfo.Text = $"Disco {disk.Index} · {disk.Model} · {disk.SizeString} · {disk.Interface} · {disk.PartitionStyle} · Saúde: {(string.IsNullOrWhiteSpace(disk.Health) ? "não informada" : disk.Health)}";
            if (part == null)
            {
                TxtTarget.Text = "Este disco não possui partições selecionáveis.";
                return;
            }
            string letter = string.IsNullOrWhiteSpace(part.DriveLetter) ? "sem letra" : part.DriveLetter.TrimEnd(':') + ":";
            TxtTarget.Text = $"Disco {part.DiskIndex} · Partição {part.Index} · {letter} · {part.Label} · {part.FileSystem} · {part.SizeString} · {part.FreeSpaceString} · Início: {part.StartingOffset:N0} bytes";
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadDisksAsync();

        private char? GetNtfsDrive()
        {
            var part = SelectedPartition;
            var disk = SelectedDisk;
            if (disk == null || part == null || part.IsUnallocated || part.DiskIndex != disk.Index)
            {
                MessageBox.Show("Selecione uma partição real do disco físico escolhido.", "Hop Shrink", MessageBoxButton.OK, MessageBoxImage.Information);
                return null;
            }
            if (!string.Equals(part.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(part.DriveLetter))
            {
                MessageBox.Show("A ação exige uma partição NTFS montada com letra de unidade. EFI, Recovery, RAW e partições sem letra não são alvos válidos.", "Hop Shrink", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            if (disk.HealthIsBad)
            {
                MessageBox.Show($"O disco {disk.Index} reporta saúde '{disk.Health}'. As operações foram bloqueadas para evitar agravar uma falha física.", "Saúde do disco", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
            return char.ToUpperInvariant(part.DriveLetter.TrimEnd(':')[0]);
        }

        private async void Diagnose_Click(object sender, RoutedEventArgs e)
        {
            var drive = GetNtfsDrive();
            if (drive == null) return;
            SetBusy($"Analisando {drive}: (somente leitura)...");
            try
            {
                var report = await ShrinkDiagnostics.AnalyzeAsync(drive.Value);
                TxtLimit.Text = report.Ok
                    ? $"Limite online do Windows: {report.MaxShrinkMb:N0} MB · Espaço livre: {report.FreePercent} · Bloqueador: {report.Blocker?.FilePath ?? "não identificado"}"
                    : "Diagnóstico indisponível: " + report.Error;
                WriteOutput(report.ToText());
            }
            catch (Exception ex) { WriteOutput("Diagnóstico falhou: " + ex); }
            finally { SetBusy("Pronto"); }
        }

        private async void InspectMft_Click(object sender, RoutedEventArgs e)
        {
            var drive = GetNtfsDrive();
            if (drive == null) return;
            SetBusy($"Inspecionando metadados de {drive}: (somente leitura)...");
            try
            {
                string description = await Task.Run(() => NtfsMover.Describe(drive.Value.ToString(), "$Mft::$BITMAP"));
                WriteOutput("INSPEÇÃO $MFT::$BITMAP — SOMENTE LEITURA\n" + description + "\nNenhum cluster foi movido.");
            }
            catch (Exception ex) { WriteOutput("Não foi possível inspecionar $MFT::$BITMAP: " + ex.Message); }
            finally { SetBusy("Pronto"); }
        }

        private async void PrepareHop_Click(object sender, RoutedEventArgs e)
        {
            var drive = GetNtfsDrive();
            if (drive == null) return;
            if (!long.TryParse(TxtShrinkMb.Text, out long mb) || mb < 256)
            {
                MessageBox.Show("Informe uma redução de pelo menos 256 MB.", "Hop Shrink", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var part = SelectedPartition!;
            long freeMb = (long)(part.FreeSpace / (1024 * 1024));
            if (mb > freeMb - 512)
            {
                MessageBox.Show($"O pedido é {mb:N0} MB, mas o espaço livre reportado é {freeMb:N0} MB. Reduza o pedido para deixar uma margem de pelo menos 512 MB.", "Espaço insuficiente", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var confirm = MessageBox.Show(
                $"Preparar Hop offline para {drive}: no disco {part.DiskIndex}, partição {part.Index}?\n\nRedução: {mb:N0} MB.\n\nO processo configura uma entrada UEFI temporária e reinicia uma vez. Não desativa pagefile/hibernação nem apaga VSS. Faça backup e mantenha o computador ligado à energia.\n\nContinuar?",
                "Confirmar redução Hop", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            SetBusy("Preparando ambiente Hop integrado...");
            try
            {
                var result = await HopOfflineShrinkManager.PrepareAsync(drive.Value.ToString(), mb,
                    (pct, message) => Dispatcher.Invoke(() => { SetBusy($"{pct:F0}% · {message}"); WriteOutput(message); }));
                WriteOutput(result.Message);
                MessageBox.Show(result.Message, result.Ok ? "Hop preparado" : "Preparação Hop falhou", MessageBoxButton.OK,
                    result.Ok ? MessageBoxImage.Information : MessageBoxImage.Error);
            }
            catch (Exception ex) { WriteOutput("Preparação Hop falhou: " + ex); }
            finally { SetBusy("Pronto"); }
        }

        private async void MoveMft_Click(object sender, RoutedEventArgs e)
        {
            var drive = GetNtfsDrive();
            if (drive == null) return;
            var part = SelectedPartition!;
            var disk = SelectedDisk!;
            string target = $"{drive}: (Disco {disk.Index}, partição {part.Index})";
            var first = MessageBox.Show(
                $"EXPERIMENTO DE ALTO RISCO\n\nAlvo: {target}\n\nO KitLugia tentará mover clusters de $MFT::$BITMAP com o Windows em execução. Uma falha, travamento ou desligamento pode corromper NTFS, tornar a unidade inacessível e causar perda de dados. O resultado não é garantido e não há rollback seguro.\n\nSó continue em VM descartável com snapshot e backup integral. Não execute no disco de produção.",
                "⚠️ Movimento experimental de metadados NTFS", MessageBoxButton.YesNo, MessageBoxImage.Error, MessageBoxResult.No);
            if (first != MessageBoxResult.Yes) return;
            var second = MessageBox.Show(
                $"ÚLTIMA CONFIRMAÇÃO\n\nVocê confirmou que {target} é uma VM descartável, que existe snapshot restaurável e que aceita perder o conteúdo desse volume se o NTFS falhar?\n\nO método não apaga VSS intencionalmente; uma corrupção do volume pode, ainda assim, tornar arquivos e pontos de restauração inacessíveis.",
                "Risco de perda de dados", MessageBoxButton.YesNo, MessageBoxImage.Stop, MessageBoxResult.No);
            if (second != MessageBoxResult.Yes) return;
            SetBusy($"Movendo $MFT::$BITMAP em {drive}: — não interrompa...");
            try
            {
                var result = await Task.Run(() =>
                {
                    long moved = NtfsMover.MoveDown(drive.Value.ToString(), "$Mft::$BITMAP", 0.5, 900);
                    return (Moved: moved, Failure: NtfsMover.LastFailure);
                });
                WriteOutput($"EXPERIMENTO CONCLUÍDO — {target}\nClusters movidos: {result.Moved:N0}\nDetalhes/recusas: {(string.IsNullOrWhiteSpace(result.Failure) ? "nenhuma informada" : result.Failure)}\n\nO resultado não garante que o limite de redução aumentou. Faça nova análise e verifique o volume.");
            }
            catch (Exception ex) { WriteOutput("EXPERIMENTO FALHOU: " + ex); }
            finally { SetBusy("Pronto"); }
        }

        private void SetBusy(string text) => TxtStatus.Text = text;
        private void WriteOutput(string text)
        {
            Dispatcher.Invoke(() =>
            {
                if (!string.IsNullOrWhiteSpace(TxtOutput.Text)) TxtOutput.AppendText(Environment.NewLine + Environment.NewLine);
                TxtOutput.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}");
                TxtOutput.ScrollToEnd();
            });
        }
    }
}
