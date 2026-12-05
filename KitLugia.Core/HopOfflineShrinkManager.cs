using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace KitLugia.Core;

/// <summary>
/// Integra o shrink offline do hop (MIT) ao KitLugia. O Windows prepara a tarefa,
/// mas a realocação NTFS ocorre num initramfs Linux mínimo, iniciado uma única vez
/// pelo UEFI BootNext. Não usa WinPE e não modifica pagefile, hibernação ou VSS.
/// </summary>
public static class HopOfflineShrinkManager
{
    private const string ImageUrl = "https://github.com/Arjun-Ingole/hop/releases/download/shrink-1/hop-shrink.zip";
    private const string ImageSha256 = "0643FBC16905D26719C090F2A52AB64B9AF6EA8BF6C95CE438492CF5BF4F483A";
    private const string EmbeddedImageResource = "KitLugia.Core.Resources.HopShrink.hop-shrink.zip";
    private static readonly IReadOnlyDictionary<string, string> ImageFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["shimx64.efi"] = "351E131D3C4A636704E9CAE7D1296BAF8A05BECA9922CFEBBFA48933C9BF1AD3",
        ["grubx64.efi"] = "937365096BCB96B6A1FD79C772D11460E0A8CC0031B6596AF7A9AD28C7DCD02F",
        ["vmlinuz"] = "CF54563ED16A752EAF7D458026A8D654D4B775D923A018270EF348AB204D9503",
        ["initrd.img"] = "B0882D34580D220339788F853006304F1C99734D8A7E5E17D5D5649F13EA21F9"
    };

    // O initramfs upstream grava o resultado em EFI/hop-shrink/result.txt.
    // Mantemos o caminho do projeto original e recusamos sobrescrever uma instalação hop existente.
    private const string EspFolder = @"EFI\hop-shrink";
    private const string EntryMarker = "(KitLugia hop NTFS shrink)";
    private const string EfiSystemPartitionType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KitLugia", "HopShrink");
    private static readonly string StatePath = Path.Combine(DataDir, "pending.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public sealed class OperationState
    {
        public string Id { get; set; } = "";
        public string Drive { get; set; } = "";
        public string PartitionGuid { get; set; } = "";
        public int DiskNumber { get; set; }
        public int PartitionNumber { get; set; }
        public long StartLba { get; set; }
        public long OriginalBytes { get; set; }
        public long NewBytes { get; set; }
        public string EspGuid { get; set; } = "";
        public int EspDiskNumber { get; set; }
        public int EspPartitionNumber { get; set; }
        public long EspStartLba { get; set; }
        public long EspSizeLba { get; set; }
        public int BootNumber { get; set; } = -1;
        public int WindowsBootNumber { get; set; } = -1;
        public int[] OriginalBootOrder { get; set; } = Array.Empty<int>();
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed class PartitionData
    {
        public int DiskNumber { get; set; }
        public int PartitionNumber { get; set; }
        public long Offset { get; set; }
        public long Size { get; set; }
        public string Guid { get; set; } = "";
        public string GptType { get; set; } = "";
        public string FileSystem { get; set; } = "";
        public long SizeRemaining { get; set; }
        public string PartitionStyle { get; set; } = "";
        public string BusType { get; set; } = "";
        public string DiskHealthStatus { get; set; } = "";
        public string DiskOperationalStatus { get; set; } = "";
        public int LogicalSectorSize { get; set; }
        public bool DiskOffline { get; set; }
        public bool DiskReadOnly { get; set; }
        public bool DiskClustered { get; set; }
        public bool Dirty { get; set; }
        public bool OnBattery { get; set; }
        public bool PendingUpdate { get; set; }
        public string BitLockerState { get; set; } = "Unknown";
    }

    public static bool HasPendingOperation => File.Exists(StatePath);

    /// <summary>
    /// Para WinBoot: converte o tamanho desejado da nova partição em redução adicional,
    /// descontando o espaço não alocado que já existe imediatamente após o volume.
    /// </summary>
    public static async Task<(bool Ok, string Message)> PrepareForSpaceAsync(string driveLetter, long wantedSpaceMb,
        Action<double, string>? progress = null, CancellationToken cancellationToken = default)
    {
        string drive = NormalizeDrive(driveLetter);
        if (drive.Length != 1 || wantedSpaceMb <= 0)
            return (false, "Unidade ou tamanho desejado inválido.");
        try
        {
            string ps = $@"$ErrorActionPreference='Stop'; $p=Get-Partition -DriveLetter '{drive}'; $next=Get-Partition -DiskNumber $p.DiskNumber | Where-Object Offset -gt $p.Offset | Sort-Object Offset | Select-Object -First 1; $limit=if($next){{$next.Offset}}else{{(Get-Disk -Number $p.DiskNumber).Size - 2MB}}; [math]::Max([int64]0,[int64]($limit-($p.Offset+$p.Size)))";
            string raw = await RunPowerShellAsync(ps, cancellationToken).ConfigureAwait(false);
            if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long tailFree))
                return (false, "Não foi possível medir o espaço não alocado contíguo após a partição.");

            long wantedBytes = checked(wantedSpaceMb * 1024L * 1024L);
            long deficit = wantedBytes - tailFree;
            if (deficit <= 0)
                return (false, $"Já existem {tailFree / 1024 / 1024:N0} MB não alocados após {drive}:. Atualize a lista de discos e tente criar a partição novamente; não é necessário reduzir NTFS.");

            long shrinkMb = (deficit + 1024L * 1024L - 1) / (1024L * 1024L);
            var result = await PrepareAsync(drive, shrinkMb, progress, cancellationToken).ConfigureAwait(false);
            if (!result.Ok) return result;
            return (true, result.Message + $"\n\nEspaço solicitado ao WinBoot: {wantedSpaceMb:N0} MB. Já disponível no fim do disco: {tailFree / 1024 / 1024:N0} MB. Redução adicional planejada: {shrinkMb:N0} MB.");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HOP-SHRINK] Falha ao calcular espaço para WinBoot: {ex}");
            return (false, $"Não foi possível calcular a redução necessária para o WinBoot: {ex.Message}");
        }
    }

    /// <summary>Faz preflight completo, instala o payload verificado na ESP e agenda BootNext.</summary>
    public static async Task<(bool Ok, string Message)> PrepareAsync(string driveLetter, long shrinkMb,
        Action<double, string>? progress = null, CancellationToken cancellationToken = default)
    {
        string drive = NormalizeDrive(driveLetter);
        if (drive.Length != 1 || shrinkMb < 256)
            return (false, "Informe uma unidade válida e uma redução de pelo menos 256 MB.");
        if (!OperatingSystem.IsWindows() || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            return (false, "Execute o KitLugia como administrador para preparar a entrada UEFI.");
        if (!HopFirmware.IsUefi())
            return (false, "Este método requer inicialização UEFI. Em BIOS/Legacy não é possível iniciar o shrink hop.");
        if (HopFirmware.BootNext() != null)
            return (false, "O firmware já tem uma inicialização única (BootNext) agendada por outro processo. Conclua ou cancele essa operação antes de preparar o shrink.");
        if (HasPendingOperation)
            return (false, "Já existe uma operação hop pendente. Abra PartitionsPage após iniciar o Windows para consultar/limpar o resultado.");

        string? espMount = null;
        OperationState? state = null;
        bool firmwareEntryAttempted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(5, "Validando NTFS, GPT, BitLocker e energia...");
            PartitionData target = await GetPartitionDataAsync(drive, cancellationToken).ConfigureAwait(false);
            string? blocker = ValidateTarget(target, drive, shrinkMb);
            if (blocker != null) return (false, blocker);

            long shrinkBytes = checked(shrinkMb * 1024L * 1024L);
            long newBytes = target.Size - shrinkBytes;
            newBytes = newBytes / (1024L * 1024L) * (1024L * 1024L);
            if (newBytes <= 0 || newBytes < target.Size - target.SizeRemaining + 5L * 1024 * 1024 * 1024)
                return (false, "A redução deixaria menos de 5 GB de margem além dos dados usados. Libere espaço ou reduza o tamanho solicitado.");

            progress?.Invoke(15, "Baixando o mecanismo hop oficial...");
            string imageFolder = await GetVerifiedImageAsync(progress, cancellationToken).ConfigureAwait(false);

            progress?.Invoke(35, "Localizando a partição EFI do Windows...");
            PartitionData esp = await GetSystemEspAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(esp.Guid) || esp.LogicalSectorSize <= 0 ||
                !string.Equals(esp.PartitionStyle, "GPT", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(esp.GptType, EfiSystemPartitionType, StringComparison.OrdinalIgnoreCase))
                return (false, "A partição EFI do sistema não pôde ser identificada com segurança.");

            int[] originalBootOrder = HopFirmware.BootOrderNumbers();
            if (originalBootOrder.Length == 0)
                return (false, "O firmware não expõe uma BootOrder válida. Não é possível garantir o retorno automático ao Windows.");
            var windowsEntries = HopFirmware.ListEntries();
            BootEntry? windowsBoot = windowsEntries.FirstOrDefault(e =>
                e.Path?.Replace('/', '\\').EndsWith(@"\EFI\Microsoft\Boot\bootmgfw.efi", StringComparison.OrdinalIgnoreCase) == true &&
                string.Equals(e.PartitionGuid, esp.Guid, StringComparison.OrdinalIgnoreCase));
            windowsBoot ??= windowsEntries.FirstOrDefault(e =>
                e.Path?.Replace('/', '\\').EndsWith(@"\EFI\Microsoft\Boot\bootmgfw.efi", StringComparison.OrdinalIgnoreCase) == true);
            if (windowsBoot == null)
                return (false, "Não encontrei uma entrada UEFI do Windows Boot Manager. O shrink foi cancelado para não deixar o PC sem retorno automático ao Windows.");

            espMount = await MountEspAsync(cancellationToken).ConfigureAwait(false);
            if (espMount == null) return (false, "Não foi possível montar a partição EFI. Nenhuma alteração foi feita no volume NTFS.");

            string destination = Path.Combine(espMount, EspFolder);
            if (Directory.Exists(destination))
                return (false, "A pasta EFI\\hop-shrink já existe na ESP. Para não sobrescrever uma instalação hop ou dados de outra operação, o KitLugia cancelou sem alterar o disco.");
            string[] names = ImageFiles.Keys.ToArray();
            long required = names.Sum(n => new FileInfo(Path.Combine(imageFolder, n)).Length) + 2 * 1024 * 1024;
            long available = new DriveInfo(espMount).AvailableFreeSpace;
            if (available < required)
                return (false, $"A partição EFI tem {available / 1024 / 1024} MB livres; são necessários {required / 1024 / 1024} MB.");

            long sector = target.LogicalSectorSize;
            if (sector <= 0 || target.Offset % sector != 0 || target.Size % sector != 0)
                return (false, "O alinhamento/sector size do volume não é suportado pelo shrink hop.");

            state = new OperationState
            {
                Id = Guid.NewGuid().ToString("N")[..12], Drive = drive,
                PartitionGuid = target.Guid, DiskNumber = target.DiskNumber, PartitionNumber = target.PartitionNumber,
                StartLba = target.Offset / sector, OriginalBytes = target.Size, NewBytes = newBytes,
                EspGuid = esp.Guid, EspDiskNumber = esp.DiskNumber, EspPartitionNumber = esp.PartitionNumber,
                EspStartLba = esp.Offset / esp.LogicalSectorSize, EspSizeLba = esp.Size / esp.LogicalSectorSize,
                WindowsBootNumber = windowsBoot.Number, OriginalBootOrder = originalBootOrder
            };

            Directory.CreateDirectory(DataDir);
            await File.WriteAllTextAsync(StatePath, JsonSerializer.Serialize(state, JsonOptions), cancellationToken).ConfigureAwait(false);
            progress?.Invoke(55, "Copiando e conferindo os arquivos de boot na ESP...");
            Directory.CreateDirectory(destination);
            foreach (string name in names)
            {
                string source = Path.Combine(imageFolder, name);
                string targetPath = Path.Combine(destination, name);
                File.Copy(source, targetPath, true);
                if (!await HasSha256Async(targetPath, ImageFiles[name], cancellationToken).ConfigureAwait(false))
                    throw new InvalidDataException($"A cópia de {name} na ESP não passou na verificação SHA-256.");
            }

            string grubConfig = BuildGrubConfig(state);
            await File.WriteAllTextAsync(Path.Combine(destination, "grub.cfg"), grubConfig, Encoding.ASCII, cancellationToken).ConfigureAwait(false);

            progress?.Invoke(75, "Criando entrada UEFI temporária...");
            HopFirmware.CheckAccess();
            if (!HopFirmware.BootNextSticks())
                throw new InvalidOperationException("O firmware não permite gravar BootNext de forma confiável. Nenhuma operação de disco será iniciada.");
            firmwareEntryAttempted = true;
            state.BootNumber = HopFirmware.CreateBootEntry(
                $"KitLugia — NTFS Shrink {EntryMarker}", esp.PartitionNumber,
                state.EspStartLba, state.EspSizeLba, esp.Guid, "\\" + EspFolder.Replace('/', '\\') + "\\shimx64.efi");
            await File.WriteAllTextAsync(StatePath, JsonSerializer.Serialize(state, JsonOptions), cancellationToken).ConfigureAwait(false);
            if (!HopFirmware.MoveInBootOrder(state.WindowsBootNumber, first: true))
                throw new InvalidOperationException("O firmware não confirmou o Windows Boot Manager como primeira opção de retorno.");
            HopFirmware.SetBootNext(state.BootNumber);

            progress?.Invoke(90, "Verificando BootNext e agendando reinicialização...");
            if (HopFirmware.BootNext() != state.BootNumber)
                throw new InvalidOperationException("O firmware não confirmou BootNext. O Windows não será reiniciado.");

            var shutdown = new ProcessStartInfo("shutdown.exe", "/r /t 30 /c \"KitLugia: shrink NTFS offline hop\"")
            { UseShellExecute = false, CreateNoWindow = true };
            using Process? process = Process.Start(shutdown);
            if (process == null) throw new InvalidOperationException("Não foi possível iniciar o reinício do Windows.");
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException($"shutdown.exe recusou o reinício (código {process.ExitCode}).");

            progress?.Invoke(100, "Shrink hop preparado. O PC reiniciará em 30 segundos.");
            return (true,
                $"Shrink hop preparado para {drive}: — {shrinkMb:N0} MB.\n\n" +
                "O computador reiniciará uma vez para um Linux mínimo assinado, que executará ntfsresize e realocará os arquivos NTFS. " +
                "O reinício está agendado para 30 segundos; depois, ele retornará ao Windows. Não usa WinPE, não apaga pontos de restauração e não desativa pagefile/hibernação.\n\n" +
                "Não desligue o computador durante a operação. Faça backup antes de continuar.");
        }
        catch (OperationCanceledException) { return (false, "Operação cancelada antes do início do shrink."); }
        catch (Exception ex)
        {
            Logger.Log($"[HOP-SHRINK] Falha ao preparar: {ex}");
            bool firmwareClean = !firmwareEntryAttempted;
            if (firmwareEntryAttempted) try
            {
                if (state?.BootNumber >= 0) HopFirmware.DeleteBootEntry(state.BootNumber);
                else foreach (int number in HopFirmware.FindEntries(EntryMarker)) HopFirmware.DeleteBootEntry(number);
                if (state?.OriginalBootOrder.Length > 0 && !HopFirmware.RestoreBootOrder(state.OriginalBootOrder))
                    throw new InvalidOperationException("Não foi possível restaurar a BootOrder original.");
            }
            catch (Exception cleanupError)
            {
                firmwareClean = false;
                Logger.Log($"[HOP-SHRINK] Não foi possível reverter a entrada UEFI: {cleanupError.Message}");
            }
            if (firmwareClean && espMount != null)
            {
                try
                {
                    string folder = Path.Combine(espMount, EspFolder);
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                }
                catch { }
            }
            if (firmwareClean)
                try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
            return (false, firmwareClean
                ? $"Falha ao preparar shrink hop: {ex.Message}\nO volume NTFS não foi reduzido."
                : $"Falha ao preparar shrink hop: {ex.Message}\nNão foi possível reverter a entrada UEFI; mantive os arquivos e o estado na ESP para não deixar uma entrada de boot apontando para arquivos ausentes. O volume NTFS não foi reduzido.");
        }
        finally
        {
            if (espMount != null) await DismountEspAsync(espMount).ConfigureAwait(false);
        }
    }

    /// <summary>Conclui/limpa o resultado deixado pelo initramfs depois que o Windows voltou.</summary>
    public static async Task<(bool Found, bool Success, string Message)> CompletePendingAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(StatePath)) return (false, false, "");
        OperationState? state;
        try { state = JsonSerializer.Deserialize<OperationState>(await File.ReadAllTextAsync(StatePath, cancellationToken).ConfigureAwait(false), JsonOptions); }
        catch (Exception ex) { return (true, false, $"O estado hop está ilegível: {ex.Message}. Não removi arquivos da ESP."); }
        if (state == null || state.BootNumber < 0) return (true, false, "A operação hop foi interrompida durante a preparação. Verifique o estado antes de limpar.");

        string? espMount = null;
        try
        {
            espMount = await MountEspAsync(cancellationToken).ConfigureAwait(false);
            if (espMount == null) return (true, false, "O shrink hop está pendente, mas não consegui montar a ESP para ler o resultado.");
            string resultPath = Path.Combine(espMount, EspFolder, "result.txt");
            if (!File.Exists(resultPath)) return (true, false, "Ainda não há resultado do hop na ESP. Se o PC acabou de reiniciar, abra novamente após o próximo boot; não execute outro shrink.");
            string[] lines = await File.ReadAllLinesAsync(resultPath, cancellationToken).ConfigureAwait(false);
            if (lines.Length < 2 || lines[0] != "id " + state.Id)
                return (true, false, "O resultado na ESP não corresponde a esta tentativa. Mantive o estado e os arquivos para diagnóstico.");

            PartitionData current = await GetPartitionDataByGuidAsync(state.PartitionGuid, cancellationToken).ConfigureAwait(false);
            bool exactSize = current.Size == state.NewBytes;
            bool sameStart = current.LogicalSectorSize > 0 && current.Offset / current.LogicalSectorSize == state.StartLba;
            bool unchanged = current.Size == state.OriginalBytes;
            bool success = exactSize && sameStart && lines[1].StartsWith("ok ", StringComparison.Ordinal);
            string detail = lines[1];
            if (success)
            {
                try
                {
                    string check = await RunPowerShellAsync(
                        $"$ErrorActionPreference='Stop'; Repair-Volume -DriveLetter '{state.Drive}' -Scan | Out-String",
                        cancellationToken).ConfigureAwait(false);
                    detail += "\nTamanho confirmado pelo Windows. Verificação NTFS: " + (string.IsNullOrWhiteSpace(check) ? "concluída" : check.Trim());
                }
                catch (Exception scanError)
                {
                    detail += "\nTamanho confirmado pelo Windows, mas a verificação online não pôde ser executada: " + scanError.Message +
                              $". Faça uma verificação manual com chkdsk {state.Drive}: /scan.";
                }
            }
            else if (lines[1].StartsWith("partial:", StringComparison.Ordinal) || (!unchanged && !exactSize))
            {
                detail += "\nA operação parou em estado parcial ou o tamanho difere do planejado. Não tente outro shrink. Execute chkdsk " + state.Drive + ": /f e preserve o relatório.";
            }
            else if (!sameStart)
                detail += "\nO início da partição não corresponde ao LBA original. Preserve o relatório e não execute outra operação de disco.";
            else if (unchanged)
                detail += "\nA partição permaneceu no tamanho original; nenhum espaço foi liberado.";
            else
                detail += "\nO tamanho observado não corresponde ao plano; intervenção manual é necessária.";

            try
            {
                Directory.CreateDirectory(DataDir);
                await File.WriteAllTextAsync(Path.Combine(DataDir, "last-result.txt"),
                    $"Attempt: {state.Id}\r\nDrive: {state.Drive}:\r\nOriginal bytes: {state.OriginalBytes}\r\nObserved bytes: {current.Size}\r\n" +
                    $"Result: {lines[1]}\r\n\r\n{string.Join(Environment.NewLine, lines.Skip(2))}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.Log($"[HOP-SHRINK] Não foi possível salvar o relatório local: {ex.Message}"); }

            try { HopFirmware.DeleteBootEntry(state.BootNumber); }
            catch (Exception ex)
            {
                Logger.Log($"[HOP-SHRINK] Não foi possível remover entrada UEFI: {ex.Message}");
                return (true, false, $"{(success ? "Shrink concluído" : "Shrink não confirmado")} em {state.Drive}:.\\n{detail}\\n\\nA limpeza da entrada UEFI falhou. Mantive o payload EFI e o estado; não selecione a entrada KitLugia hop manualmente.");
            }
            if (state.OriginalBootOrder.Length > 0 && !HopFirmware.RestoreBootOrder(state.OriginalBootOrder))
                return (true, false, $"{(success ? "Shrink concluído" : "Shrink não confirmado")} em {state.Drive}:.\\n{detail}\\n\\nA BootOrder original não pôde ser restaurada. Mantive o estado para tentar novamente; o Windows Boot Manager permanece priorizado.");
            string folderToRemove = Path.Combine(espMount, EspFolder);
            try { if (Directory.Exists(folderToRemove)) Directory.Delete(folderToRemove, true); } catch (Exception ex) { Logger.Log($"[HOP-SHRINK] Limpeza ESP pendente: {ex.Message}"); }
            try { File.Delete(StatePath); } catch { }
            Logger.Log($"[HOP-SHRINK] Resultado: {success}; {state.Drive}: {state.OriginalBytes} -> {current.Size}; {detail}");
            return (true, success, success ? $"Shrink concluído em {state.Drive}:.\n{detail}" : $"Shrink não confirmado em {state.Drive}:.\n{detail}");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HOP-SHRINK] Falha ao concluir: {ex}");
            return (true, false, $"Não consegui validar/concluir o resultado hop: {ex.Message}. Os dados de recuperação foram preservados.");
        }
        finally { if (espMount != null) await DismountEspAsync(espMount).ConfigureAwait(false); }
    }

    /// <summary>
    /// Cancela uma preparação cujo BootNext já foi consumido, mas cujo initramfs
    /// não deixou resultado. Só libera a tarefa se a partição ainda tiver o
    /// tamanho e o início originais; nunca tenta desfazer uma alteração parcial.
    /// </summary>
    public static async Task<(bool Ok, string Message)> CancelPendingWithoutResultAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(StatePath)) return (false, "Não há operação hop pendente.");
        OperationState? state;
        try { state = JsonSerializer.Deserialize<OperationState>(await File.ReadAllTextAsync(StatePath, cancellationToken).ConfigureAwait(false), JsonOptions); }
        catch (Exception ex) { return (false, $"O estado hop está ilegível e foi preservado: {ex.Message}"); }
        if (state == null || state.BootNumber < 0) return (false, "O estado não contém uma entrada UEFI válida; preserve os arquivos para diagnóstico.");

        int? bootNext = HopFirmware.BootNext();
        if (bootNext == state.BootNumber) return (false, "A inicialização hop ainda está agendada no firmware. Não cancelei.");
        if (bootNext != null) return (false, "Existe outro BootNext agendado no firmware. Não alterei as entradas.");

        string? espMount = null;
        try
        {
            espMount = await MountEspAsync(cancellationToken).ConfigureAwait(false);
            if (espMount == null) return (false, "Não consegui montar a ESP; mantive o estado e a entrada UEFI.");
            string folder = Path.Combine(espMount, EspFolder);
            if (File.Exists(Path.Combine(folder, "result.txt")))
                return (false, "Já existe um resultado do hop. Use a validação normal em vez de cancelar.");

            PartitionData current = await GetPartitionDataByGuidAsync(state.PartitionGuid, cancellationToken).ConfigureAwait(false);
            bool sameStart = current.LogicalSectorSize > 0 && current.Offset / current.LogicalSectorSize == state.StartLba;
            if (current.Size != state.OriginalBytes || !sameStart)
                return (false, "O tamanho ou início da partição mudou. Pode ter ocorrido uma operação parcial; preserve os dados e execute chkdsk antes de qualquer outra tentativa.");

            try { HopFirmware.DeleteBootEntry(state.BootNumber); }
            catch (Exception ex) { return (false, $"Não consegui remover a entrada UEFI; mantive os arquivos: {ex.Message}"); }
            if (state.OriginalBootOrder.Length > 0 && !HopFirmware.RestoreBootOrder(state.OriginalBootOrder))
                return (false, "Não consegui restaurar a BootOrder original. Mantive o estado para tentar novamente.");

            Directory.CreateDirectory(DataDir);
            await File.WriteAllTextAsync(Path.Combine(DataDir, "last-result.txt"),
                $"Attempt: {state.Id}\r\nResult: cancelled before a result was written\r\nPartition size unchanged: {current.Size}\r\n",
                cancellationToken).ConfigureAwait(false);
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception ex) { Logger.Log($"[HOP-SHRINK] Limpeza da ESP após cancelamento: {ex.Message}"); }
            try { File.Delete(StatePath); } catch { }
            return (true, "Entrada UEFI temporária removida e BootOrder original restaurada. O tamanho da partição permaneceu igual; como o Linux não registrou resultado, execute chkdsk " + state.Drive + ": /scan antes de tentar outro shrink.");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HOP-SHRINK] Falha ao cancelar operação sem resultado: {ex}");
            return (false, $"Não consegui cancelar com segurança: {ex.Message}. O estado foi preservado.");
        }
        finally { if (espMount != null) await DismountEspAsync(espMount).ConfigureAwait(false); }
    }

    private static string? ValidateTarget(PartitionData p, string drive, long shrinkMb)
    {
        if (!string.Equals(p.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)) return $"A unidade {drive}: precisa ser NTFS; o hop não redimensiona {p.FileSystem}.";
        if (!string.Equals(p.PartitionStyle, "GPT", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(p.Guid)) return "O shrink hop requer uma partição GPT com GUID válido.";
        if (new[] { "USB", "SD", "RAID", "ISCSI", "VIRTUAL", "FILEBACKEDVIRTUAL" }.Contains(p.BusType, StringComparer.OrdinalIgnoreCase))
            return $"O tipo de barramento {p.BusType} não é suportado pelo shrink hop (use um disco interno básico).";
        if (p.DiskOffline || p.DiskReadOnly || p.DiskClustered ||
            !string.Equals(p.DiskHealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase) ||
            !p.DiskOperationalStatus.Contains("Online", StringComparison.OrdinalIgnoreCase))
            return "O disco não está em estado básico/online/saudável e gravável. O KitLugia recusou a operação.";
        if (p.BitLockerState != "FullyDecrypted") return "BitLocker/Criptografia do dispositivo precisa estar totalmente descriptografada. O hop não tenta contornar criptografia.";
        if (p.Dirty) return $"O volume {drive}: está marcado para verificação. Execute chkdsk {drive}: /f, reinicie e tente novamente.";
        if (p.PendingUpdate) return "O Windows tem uma atualização pendente (WinSxS\\pending.xml). Reinicie e conclua a atualização antes do shrink.";
        if (p.OnBattery) return "Conecte o carregador antes de reduzir a partição. A perda de energia durante o resize pode danificar o volume.";
        long bytes = checked(shrinkMb * 1024L * 1024L);
        if (bytes >= p.Size || bytes > p.SizeRemaining) return "O tamanho solicitado excede o espaço livre/total disponível na partição.";
        if (p.LogicalSectorSize <= 0 || p.Offset % p.LogicalSectorSize != 0) return "Geometria/alinhamento de disco não suportado.";
        return null;
    }

    private static async Task<PartitionData> GetPartitionDataAsync(string drive, CancellationToken ct)
    {
        string ps = $@"$ErrorActionPreference='Stop'; $p=Get-Partition -DriveLetter '{drive}'; $d=Get-Disk -Number $p.DiskNumber; $v=Get-Volume -DriveLetter '{drive}'; $b='Unknown'; if (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue) {{ $bl=Get-BitLockerVolume -MountPoint '{drive}:'; if ($bl) {{ $b=[string]$bl.VolumeStatus }} }}; $w=Get-CimInstance Win32_Volume -Filter ""DriveLetter='{drive}:'""; $bat=Get-CimInstance Win32_Battery -ErrorAction SilentlyContinue | Where-Object BatteryStatus -eq 1; [pscustomobject]@{{DiskNumber=$p.DiskNumber;PartitionNumber=$p.PartitionNumber;Offset=$p.Offset;Size=$p.Size;Guid=[string]$p.Guid;GptType=[string]$p.GptType;FileSystem=[string]$v.FileSystemType;SizeRemaining=$v.SizeRemaining;PartitionStyle=[string]$d.PartitionStyle;BusType=[string]$d.BusType;DiskHealthStatus=[string]$d.HealthStatus;DiskOperationalStatus=[string]($d.OperationalStatus -join ',');DiskOffline=[bool]$d.IsOffline;DiskReadOnly=[bool]$d.IsReadOnly;DiskClustered=[bool]$d.IsClustered;LogicalSectorSize=$d.LogicalSectorSize;Dirty=[bool]$w.DirtyBitSet;OnBattery=[bool]$bat;PendingUpdate=[bool](Test-Path ($env:SystemRoot+'\WinSxS\pending.xml'));BitLockerState=$b}} | ConvertTo-Json -Compress";
        return JsonSerializer.Deserialize<PartitionData>(await RunPowerShellAsync(ps, ct).ConfigureAwait(false), JsonOptions)
            ?? throw new InvalidOperationException("O PowerShell não retornou os dados da partição.");
    }

    private static async Task<PartitionData> GetSystemEspAsync(CancellationToken ct)
    {
        string ps = $@"$ErrorActionPreference='Stop'; $p=Get-Partition | Where-Object {{ $_.GptType -eq '{EfiSystemPartitionType}' -and $_.IsSystem }} | Select-Object -First 1; if (!$p) {{ throw 'ESP do Windows não encontrada' }}; $d=Get-Disk -Number $p.DiskNumber; [pscustomobject]@{{DiskNumber=$p.DiskNumber;PartitionNumber=$p.PartitionNumber;Offset=$p.Offset;Size=$p.Size;Guid=[string]$p.Guid;GptType=[string]$p.GptType;PartitionStyle=[string]$d.PartitionStyle;BusType=[string]$d.BusType;LogicalSectorSize=$d.LogicalSectorSize}} | ConvertTo-Json -Compress";
        return JsonSerializer.Deserialize<PartitionData>(await RunPowerShellAsync(ps, ct).ConfigureAwait(false), JsonOptions)
            ?? throw new InvalidOperationException("A ESP não retornou metadados.");
    }

    private static async Task<PartitionData> GetPartitionDataByGuidAsync(string guid, CancellationToken ct)
    {
        string escaped = guid.Replace("'", "''");
        string ps = $@"$ErrorActionPreference='Stop'; $matches=@(Get-Partition | Where-Object {{ [string]$_.Guid -eq '{escaped}' }}); if ($matches.Count -ne 1) {{ throw 'O GUID original não identifica exatamente uma partição' }}; $p=$matches[0]; $d=Get-Disk -Number $p.DiskNumber; [pscustomobject]@{{Size=$p.Size;Offset=$p.Offset;DiskNumber=$p.DiskNumber;PartitionNumber=$p.PartitionNumber;Guid=[string]$p.Guid;LogicalSectorSize=$d.LogicalSectorSize}} | ConvertTo-Json -Compress";
        return JsonSerializer.Deserialize<PartitionData>(await RunPowerShellAsync(ps, ct).ConfigureAwait(false), JsonOptions)
            ?? throw new InvalidOperationException("Não foi possível confirmar o tamanho pós-shrink.");
    }

    private static async Task<string> GetVerifiedImageAsync(Action<double, string>? progress, CancellationToken ct)
    {
        string cache = Path.Combine(DataDir, "image");
        string folder = Path.Combine(cache, "hop-shrink");
        if (await VerifyImageFolderAsync(folder, ct).ConfigureAwait(false)) return folder;
        Directory.CreateDirectory(cache);
        string zip = Path.Combine(cache, "hop-shrink.zip");

        // Preferimos o payload incluído no próprio KitLugia para funcionar offline.
        // O download oficial permanece como contingência para builds sem o recurso embutido.
        await using (Stream? embedded = typeof(HopOfflineShrinkManager).Assembly.GetManifestResourceStream(EmbeddedImageResource))
        {
            if (embedded != null)
            {
                progress?.Invoke(20, "Extraindo imagem hop integrada ao KitLugia...");
                string temporaryZip = zip + ".embedded.tmp";
                try
                {
                    await using (var output = new FileStream(temporaryZip, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true))
                        await embedded.CopyToAsync(output, ct).ConfigureAwait(false);
                    if (!await HasSha256Async(temporaryZip, ImageSha256, ct).ConfigureAwait(false))
                        throw new InvalidDataException("O recurso hop embutido no KitLugia não passou na verificação SHA-256. Nenhum arquivo será executado.");
                    File.Move(temporaryZip, zip, true);
                }
                finally
                {
                    try { if (File.Exists(temporaryZip)) File.Delete(temporaryZip); } catch { }
                }
            }
            else
            {
                progress?.Invoke(20, "Baixando imagem oficial do hop (fallback)...");
                using HttpResponseMessage response = await Http.GetAsync(ImageUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
        }
        if (!await HasSha256Async(zip, ImageSha256, ct).ConfigureAwait(false))
            throw new InvalidDataException("O ZIP oficial do hop não passou na verificação SHA-256. O conteúdo não será executado.");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        ZipFile.ExtractToDirectory(zip, cache, true);
        if (!await VerifyImageFolderAsync(folder, ct).ConfigureAwait(false))
            throw new InvalidDataException("Um ou mais arquivos da imagem hop não correspondem aos hashes fixados.");
        return folder;
    }

    private static async Task<bool> VerifyImageFolderAsync(string folder, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) return false;
        foreach (var pair in ImageFiles)
        {
            string file = Path.Combine(folder, pair.Key);
            if (!File.Exists(file) || !await HasSha256Async(file, pair.Value, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }

    private static async Task<bool> HasSha256Async(string path, string expected, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        byte[] hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildGrubConfig(OperationState s)
    {
        string part = s.PartitionGuid.Trim('{', '}').ToLowerInvariant();
        string esp = s.EspGuid.Trim('{', '}').ToLowerInvariant();
        string line = $"hop.part={part} hop.start={s.StartLba} hop.was={s.OriginalBytes} hop.size={s.NewBytes} hop.esp={esp} hop.id={s.Id} hop.drive={s.Drive} quiet loglevel=3";
        return "set superusers=\"hop\"\nset timeout=0\nmenuentry 'KitLugia: realocar e reduzir NTFS' --unrestricted {\n" +
               $"    linux /{EspFolder.Replace('\\', '/')}/vmlinuz {line}\n" +
               $"    initrd /{EspFolder.Replace('\\', '/')}/initrd.img\n}}\n";
    }

    private static async Task<string?> MountEspAsync(CancellationToken ct)
    {
        var assigned = DriveInfo.GetDrives()
            .Select(d => d.Name.TrimEnd('\\', ':'))
            .Where(n => n.Length == 1)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (char letter = 'S'; letter <= 'Z'; letter++)
        {
            ct.ThrowIfCancellationRequested();
            if (assigned.Contains(letter.ToString())) continue;
            string drive = letter + ":";
            var (code, _) = await RunProcessAsync("mountvol.exe", $"{drive} /S", ct).ConfigureAwait(false);
            if (code == 0 && Directory.Exists(drive + @"\EFI")) return drive + "\\";
        }
        return null;
    }

    private static async Task DismountEspAsync(string root)
    {
        string drive = root.TrimEnd('\\');
        await RunProcessAsync("mountvol.exe", drive + " /D", CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<string> RunPowerShellAsync(string script, CancellationToken ct)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var (code, output) = await RunProcessAsync("powershell.exe", "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, ct).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(output) ? $"PowerShell terminou com código {code}." : output.Trim());
        return output.Trim();
    }

    private static async Task<(int Code, string Output)> RunProcessAsync(string file, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException($"Não foi possível iniciar {file}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, (await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false)));
    }

    private static string NormalizeDrive(string value) => (value ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
}
