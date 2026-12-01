using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace KitLugia.Core
{
    [SupportedOSPlatform("windows")]
    public enum BootableMediaMode
    {
        RawIso,       // Extract ISO files to USB (not a sector-by-sector raw image write)
        WindowsBoot,  // Copy official Windows ISO boot files and verify BIOS/UEFI structure
        WinPE         // Create WinPE/RE recovery drive
    }

    [SupportedOSPlatform("windows")]
    public class DriveEntry
    {
        public uint DiskNumber { get; set; }
        public string DriveLetter { get; set; } = "";
        public string Label { get; set; } = "";
        public long Size { get; set; }
        public string BusType { get; set; } = "";
    }

    [SupportedOSPlatform("windows")]
    public class BootableMediaOptions
    {
        public string FileSystem { get; set; } = "FAT32";
        public string Label { get; set; } = "KITLUGIA";
        public bool UseGPT { get; set; } = false;
        public bool QuickFormat { get; set; } = true;
    }

    [SupportedOSPlatform("windows")]
    public static class BootableMediaManager
    {
        #region Win32 Raw Disk Access

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

        private enum STORAGE_BUS_TYPE
        {
            BusTypeUnknown = 0x00,
            BusTypeScsi = 0x01,
            BusTypeAtapi = 0x02,
            BusTypeAta = 0x03,
            BusType1394 = 0x04,
            BusTypeSsa = 0x05,
            BusTypeFibre = 0x06,
            BusTypeUsb = 0x07,
            BusTypeRAID = 0x08,
            BusTypeiScsi = 0x09,
            BusTypeSas = 0x0A,
            BusTypeSata = 0x0B,
            BusTypeSd = 0x0C,
            BusTypeMmc = 0x0D,
            BusTypeVirtual = 0x0E,
            BusTypeFileBackedVirtual = 0x0F,
            BusTypeSpaces = 0x10,
            BusTypeNvme = 0x11,
            BusTypeSCM = 0x12,
            BusTypeUfs = 0x13,
            BusTypeMax = 0x14,
            BusTypeMaxReserved = 0x7F
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public uint PropertyId;
            public uint QueryType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
            public byte[] AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_DESCRIPTOR
        {
            public uint Version;
            public uint Size;
            public byte DeviceType;
            public byte DeviceTypeModifier;
            [MarshalAs(UnmanagedType.U1)]
            public bool RemovableMedia;
            [MarshalAs(UnmanagedType.U1)]
            public bool CommandQueueing;
            public uint VendorIdOffset;
            public uint ProductIdOffset;
            public uint ProductRevisionOffset;
            public uint SerialNumberOffset;
            public STORAGE_BUS_TYPE BusType;
            public uint RawPropertiesLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
            public byte[] RawDeviceProperties;
        }

        #endregion

        /// <summary>
        /// Lists all physical drives suitable for bootable media using the same
        /// approach as Rufus/Ventoy: enumerate \\.\PhysicalDriveX and query bus type.
        /// Returns drive letters mapped to physical drives.
        /// </summary>
        public static List<DriveEntry> GetUsbDrives()
        {
            var result = new List<DriveEntry>();
            var systemDrive = Environment.SystemDirectory[0].ToString();

            for (uint diskNum = 0; diskNum < 64; diskNum++)
            {
                try
                {
                    string physicalPath = $@"\\.\PhysicalDrive{diskNum}";
                    using var handle = CreateFile(physicalPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

                    if (handle.IsInvalid) continue;

                    // Query bus type
                    var query = new STORAGE_PROPERTY_QUERY
                    {
                        PropertyId = 0, // StorageDeviceProperty
                        QueryType = 0,  // PropertyStandardQuery
                        AdditionalParameters = new byte[1]
                    };

                    int querySize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
                    IntPtr queryPtr = Marshal.AllocHGlobal(querySize);
                    Marshal.StructureToPtr(query, queryPtr, false);

                    int descSize = Marshal.SizeOf<STORAGE_DEVICE_DESCRIPTOR>() + 256;
                    IntPtr descPtr = Marshal.AllocHGlobal(descSize);
                    // Zero-initialize the memory
                    for (int i = 0; i < descSize; i++) Marshal.WriteByte(descPtr, i, 0);
                    uint bytesReturned;

                    bool success = DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY,
                        queryPtr, (uint)querySize, descPtr, (uint)descSize, out bytesReturned, IntPtr.Zero);

                    Marshal.FreeHGlobal(queryPtr);

                    if (!success)
                    {
                        Marshal.FreeHGlobal(descPtr);
                        continue;
                    }

                    var descriptor = Marshal.PtrToStructure<STORAGE_DEVICE_DESCRIPTOR>(descPtr);
                    Marshal.FreeHGlobal(descPtr);

                    // Não basta o volume não ser C:. Discos SATA/NVMe internos de
                    // dados também podem ter letras e não devem aparecer como mídia USB.
                    if (descriptor.BusType != STORAGE_BUS_TYPE.BusTypeUsb)
                        continue;

                    // Get drive letters for this physical disk
                    string driveLetter = GetDriveLetterForDisk(diskNum);
                    if (string.IsNullOrEmpty(driveLetter)) continue;

                    // Skip system drive
                    if (driveLetter[0].ToString() == systemDrive) continue;

                    try
                    {
                        var di = new DriveInfo(driveLetter);
                        if (!di.IsReady) continue;
                        if (di.DriveType == DriveType.CDRom) continue;

                        result.Add(new DriveEntry
                        {
                            DiskNumber = diskNum,
                            DriveLetter = driveLetter,
                            Label = di.VolumeLabel,
                            Size = di.TotalSize,
                            BusType = descriptor.BusType.ToString()
                        });
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); continue; }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); continue; }
            }

            return result.OrderBy(r => r.DriveLetter).ToList();
        }

        private static string GetDriveLetterForDisk(uint diskNumber)
        {
            char[] driveLetters = new char[256];
            uint len = (uint)driveLetters.Length;

            // Use QueryDosDevice to find drive letters for physical drives
            // Simpler: iterate A:-Z: and check which physical disk they belong to
            for (char letter = 'A'; letter <= 'Z'; letter++)
            {
                string volume = $"{letter}:";
                try
                {
                    int volDiskNum = GetPhysicalDiskNumber(volume);
                    if (volDiskNum == (int)diskNumber)
                    {
                        var di = new DriveInfo(volume);
                        if (di.DriveType != DriveType.CDRom && di.DriveType != DriveType.Network)
                            return volume;
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); continue; }
            }

            return "";
        }

        /// <summary>
        /// Gets the physical disk number for a drive letter (e.g., "D:" -> 1).
        /// </summary>
        public static int GetPhysicalDiskNumber(string driveLetter)
        {
            string volumePath = $@"\\.\{driveLetter.TrimEnd(':')}:";
            using var handle = CreateFile(volumePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

            if (handle.IsInvalid) return -1;

            uint bytesReturned;
            var storageDeviceNumber = new byte[32];
            GCHandle pinned = GCHandle.Alloc(storageDeviceNumber, GCHandleType.Pinned);

            try
            {
                bool success = DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER,
                    IntPtr.Zero, 0, pinned.AddrOfPinnedObject(), (uint)storageDeviceNumber.Length,
                    out bytesReturned, IntPtr.Zero);

                if (success && bytesReturned >= 12)
                {
                    return BitConverter.ToInt32(storageDeviceNumber, 8);
                }
            }
            finally
            {
                pinned.Free();
            }

            return -1;
        }

        /// <summary>
        /// Formats a USB drive with the specified options using diskpart.
        /// </summary>
        public static async Task<(bool Success, string Message)> FormatDrive(string driveLetter,
            BootableMediaOptions options)
        {
            options ??= new BootableMediaOptions();
            try
            {
                string letter = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
                if (letter.Length != 1 || letter[0] is < 'A' or > 'Z')
                    return (false, "Letra de unidade inválida.");
                if (letter.Equals(Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', ':'), StringComparison.OrdinalIgnoreCase))
                    return (false, "A unidade do Windows em execução não pode ser formatada.");

                string fileSystem = (options.FileSystem ?? "").Trim().ToUpperInvariant();
                if (fileSystem is not ("NTFS" or "FAT32" or "FAT" or "EXFAT"))
                    return (false, "Sistema de arquivos inválido.");
                string label = options.Label ?? "";
                if (label.Length > 32 || label.Any(char.IsControl) || label.Contains('"'))
                    return (false, "Rótulo inválido (máximo 32 caracteres, sem aspas ou controles).");

                // A letra precisa pertencer a um disco reconhecido como USB; nunca
                // permita que esta rotina de limpeza receba um volume interno por engano.
                int diskNumber = GetPhysicalDiskNumber(letter + ":");
                if (diskNumber < 0 || !GetUsbDrives().Any(d => d.DiskNumber == (uint)diskNumber &&
                    (d.DriveLetter ?? "").Trim().TrimEnd(':').Equals(letter, StringComparison.OrdinalIgnoreCase)))
                    return (false, $"A unidade {letter}: não foi identificada como volume de um dispositivo USB.");

                var diskInfo = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == (uint)diskNumber);
                if (diskInfo == null || diskInfo.IsSystemDisk || diskInfo.IsBootDisk)
                    return (false, $"O disco {diskNumber} não pôde ser validado como não-sistema/não-boot.");

                string formatArgs = $"format fs={fileSystem} label=\"{label}\"" + (options.QuickFormat ? " quick" : "");
                var diskpartScript = $@"select disk {diskNumber}
clean
{(options.UseGPT ? "convert gpt" : "convert mbr")}
create partition primary
{formatArgs}
assign letter={letter}
{(options.UseGPT ? "" : "active")}
exit";

                string scriptPath = Path.Combine(Path.GetTempPath(), $"kitformat-{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllTextAsync(scriptPath, diskpartScript);
                    var (exitCode, output, error) = await Task.Run(() =>
                        ProcessRunner.Run("diskpart", $"/s \"{scriptPath}\"", 60000));
                    if (exitCode != 0)
                        return (false, $"Falha ao formatar (código {exitCode}): {(string.IsNullOrWhiteSpace(error) ? output : error)}");

                    string root = letter + ":\\";
                    if (!Directory.Exists(root))
                        return (false, $"DiskPart terminou, mas a unidade {root} não foi recriada/atribuída.");
                    try
                    {
                        string actualFs = new DriveInfo(root).DriveFormat;
                        if (!actualFs.Equals(fileSystem, StringComparison.OrdinalIgnoreCase))
                            return (false, $"Sistema de arquivos inesperado em {root}: {actualFs} (esperado {fileSystem}).");
                    }
                    catch (Exception verifyEx)
                    {
                        return (false, $"Não foi possível verificar a formatação de {root}: {verifyEx.Message}");
                    }

                    return (true, $"Drive {letter}: formatado como {fileSystem}.");
                }
                finally
                {
                    try { File.Delete(scriptPath); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            }
            catch (Exception ex)
            {
                return (false, $"Erro: {ex.Message}");
            }
        }

        /// <summary>
        /// Extracts the mounted ISO contents to a validated USB drive. This is a file-copy
        /// workflow, not a sector-by-sector raw image writer; boot files are verified after copy.
        /// </summary>
        /// <summary>
        /// Detects the type of ISO: "Windows", "Ubuntu", "Debian", "Fedora", "Linux", or "Other".
        /// Examines ISO contents using a mounted volume.
        /// </summary>
        public static async Task<string> DetectIsoType(string isoPath)
        {
            try
            {
                string mountPoint = await WinbootManager.MountIso(isoPath);
                if (string.IsNullOrEmpty(mountPoint))
                    return "Other";

                try
                {
                    // Windows: has sources/install.wim or install.esd
                    if (Directory.Exists(Path.Combine(mountPoint, "sources")))
                    {
                        if (File.Exists(Path.Combine(mountPoint, "sources", "install.wim")) ||
                            File.Exists(Path.Combine(mountPoint, "sources", "install.esd")) ||
                            File.Exists(Path.Combine(mountPoint, "sources", "boot.wim")))
                            return "Windows";
                    }

                    // Ubuntu/Linux: has casper, live, dists, isolinux
                    if (Directory.Exists(Path.Combine(mountPoint, "casper")))
                        return "Ubuntu";
                    if (Directory.Exists(Path.Combine(mountPoint, "live")))
                        return "Linux";
                    if (Directory.Exists(Path.Combine(mountPoint, "dists")) &&
                        Directory.Exists(Path.Combine(mountPoint, "pool")))
                        return "Debian";
                    if (Directory.Exists(Path.Combine(mountPoint, "EFI")) &&
                        Directory.Exists(Path.Combine(mountPoint, "isolinux")))
                        return "Linux";
                    if (File.Exists(Path.Combine(mountPoint, "isolinux", "isolinux.bin")))
                        return "Linux";
                    if (Directory.Exists(Path.Combine(mountPoint, "EFI", "boot")))
                        return "Other";

                    return "Other";
                }
                finally
                {
                    await WinbootManager.DismountIso(isoPath);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return "Other"; }
        }

        /// <summary>
        /// Executa bootsect.exe se disponível. Útil para boot BIOS legacy.
        /// Se não encontrado, apenas loga aviso (UEFI continua funcionando).
        /// </summary>
        private static async Task<(bool Success, string Message)> RunBootsectIfAvailable(string arguments)
        {
            string? bootsectPath = FindBootsectPath();
            if (bootsectPath != null)
            {
                var (exitCode, output, error) = await Task.Run(() => ProcessRunner.Run(bootsectPath, arguments, 30000));
                if (exitCode != 0)
                {
                    string details = string.IsNullOrWhiteSpace(error) ? output : error;
                    Logger.Log($"[BOOTSECT] Falha exit={exitCode}: {details}");
                    return (false, $"bootsect falhou (código {exitCode}): {details}");
                }
                return (true, "");
            }
            else
            {
                Logger.Log("[BOOTSECT] bootsect.exe não encontrado (instale Windows ADK para boot BIOS legacy). " +
                           "Boot UEFI continua funcionando normalmente.");
                return (true, "bootsect.exe não encontrado; etapa opcional ignorada.");
            }
        }

        private static (bool Uefi, bool Bios) DetectBootFiles(string driveRoot)
        {
            string root = driveRoot.EndsWith("\\", StringComparison.Ordinal) ? driveRoot : driveRoot + "\\";
            bool uefi = File.Exists(Path.Combine(root, "EFI", "BOOT", "BOOTX64.EFI")) ||
                        File.Exists(Path.Combine(root, "EFI", "BOOT", "BOOTIA32.EFI"));
            bool bios = File.Exists(Path.Combine(root, "bootmgr")) &&
                        File.Exists(Path.Combine(root, "boot", "BCD"));
            return (uefi, bios);
        }

        /// <summary>
        /// Localiza bootsect.exe no Windows ADK ou no PATH.
        /// Retorna o caminho completo ou null se não encontrado.
        /// </summary>
        private static string? FindBootsectPath()
        {
            // 1. Verificar se está no PATH
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "where.exe",
                    Arguments = "bootsect.exe",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                });
                if (proc != null)
                {
                    string output = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(5000);
                    if (proc.ExitCode == 0 && !string.IsNullOrEmpty(output))
                    {
                        string firstMatch = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                        if (File.Exists(firstMatch))
                            return firstMatch;
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // 2. Caminhos comuns do Windows ADK
            string[] adkCandidates =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "Windows Kits", "10", "Assessment and Deployment Kit",
                    "Windows Preinstallation Environment", "bootsect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "Windows Kits", "10", "Assessment and Deployment Kit",
                    "Deployment and Imaging Tools", "bootsect.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Windows Kits", "10", "Assessment and Deployment Kit",
                    "Windows Preinstallation Environment", "bootsect.exe"),
            };

            foreach (var path in adkCandidates)
            {
                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        private static char FindFreeDriveLetter(char start = 'K')
        {
            var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
            for (char c = start; c <= 'Z'; c++)
            {
                if (!used.Contains(c))
                    return c;
            }
            return 'Z';
        }

        /// <summary>
        /// Legacy dual-ISO workflow. Disabled until an actual ISO loader and
        /// safe removable-disk confirmation are implemented.
        /// </summary>
        public static async Task<(bool Success, string Message)> CreateDualBootDrive(
            List<string> isoPaths, string driveLetter,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            // O fluxo anterior executava `clean` no disco selecionado e depois
            // chamava bcdboot apontando para <ESP>:\Windows. Além de apagar todas
            // as partições sem confirmar que o alvo era removível, BCD não carrega
            // ISOs arbitrárias. Desabilitar antes de tocar no disco até existir um
            // bootloader ISO real e uma confirmação/identificação de dispositivo.
            await Task.CompletedTask;
            return (false, "Dual-boot de ISOs não está implementado com um carregador funcional. Nenhuma alteração foi feita no disco.");
        }

        /// <summary>
        /// Computes SHA256 hash of a file for verification.
        /// </summary>
        public static async Task<string> ComputeHash(string filePath)
        {
            try
            {
                return await Task.Run(() => NativeSha256.ComputeHash(filePath) ?? "")
                    .ConfigureAwait(false);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return ""; }
        }

        /// <summary>
        /// DD Image Mode: writes ISO directly to physical disk sector-by-sector (like Rufus DD mode).
        /// Required for ISOs that can't be extracted via mount+copy (e.g., some Linux/BSD ISOs).
        /// </summary>
        public static async Task<(bool Success, string Message)> WriteImageDD(string isoPath,
            string driveLetter, IProgress<(double Percent, string Status)>? progress = null)
        {
            if (!File.Exists(isoPath))
                return (false, "Arquivo ISO não encontrado.");

            int diskNumber = GetPhysicalDiskNumber(driveLetter);
            if (diskNumber < 0)
                return (false, "Não foi possível identificar o disco físico.");

            progress?.Report((5.0, "Preparando para escrita RAW (DD mode)..."));

            string physicalPath = $@"\\.\PhysicalDrive{diskNumber}";
            long totalBytes = new FileInfo(isoPath).Length;
            const int bufferSize = 4 * 1024 * 1024; // 4MB buffer

            try
            {
                using var isoStream = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
                using var diskStream = new FileStream(physicalPath, FileMode.Open, FileAccess.Write, FileShare.Write, bufferSize, FileOptions.WriteThrough);

                long bytesWritten = 0;
                byte[] buffer = new byte[bufferSize];

                while (bytesWritten < totalBytes)
                {
                    int read = await isoStream.ReadAsync(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    await diskStream.WriteAsync(buffer, 0, read);
                    bytesWritten += read;
                    progress?.Report((5.0 + (bytesWritten * 85.0 / totalBytes), $"Escrevendo setores... {bytesWritten / 1048576:N0} MB"));
                }

                progress?.Report((92.0, "Sincronizando disco..."));
                diskStream.Flush();
                return (true, $"ISO escrita em modo DD. {bytesWritten / 1048576:N0} MB escritos em {driveLetter}.");

            }
            catch (UnauthorizedAccessException)
            {
                return (false, "Acesso negado ao disco físico. Execute como Administrador.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro na escrita DD: {ex.Message}");
            }
        }

        public static async Task<(bool Success, string Message)> WriteIsoRaw(string isoPath,
            string driveLetter, BootableMediaOptions? options = null,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            options ??= new BootableMediaOptions();

            if (!File.Exists(isoPath))
                return (false, "ISO não encontrada.");

            int diskNumber = GetPhysicalDiskNumber(driveLetter);
            if (diskNumber < 0)
                return (false, "Não foi possível identificar o disco físico.");

            progress?.Report((0.0, "Formatando drive..."));

            // 1. Format the drive
            var formatResult = await FormatDrive(driveLetter, options);
            if (!formatResult.Success)
                return formatResult;

            // 2. Mount ISO and copy files
            progress?.Report((10.0, "Montando ISO..."));
            string mountPoint = await WinbootManager.MountIso(isoPath);
            if (string.IsNullOrEmpty(mountPoint))
                return (false, "Falha ao montar a ISO.");

            try
            {
                progress?.Report((20.0, "Copiando arquivos da ISO..."));

                // Copy all files from ISO to USB
                var (exitCode, _, error) = await Task.Run(() =>
                    ProcessRunner.Run("robocopy", $@"""{mountPoint}"" ""{driveLetter}\"" /E /NJH /NFL /NDL /NP", 120000));

                if (exitCode < 0 || exitCode >= 8)
                    return (false, $"Falha ao copiar: {error}");

                progress?.Report((60.0, "Aplicando boot sector..."));

                if (!options.UseGPT)
                {
                    var bootsect = await RunBootsectIfAvailable($"/nt60 {driveLetter} /force /mbr");
                    if (!bootsect.Success) return (false, bootsect.Message);
                }

                var bootFiles = DetectBootFiles(driveLetter + "\\");
                if (!bootFiles.Uefi && !bootFiles.Bios)
                    return (false, "Os arquivos de boot BIOS/UEFI esperados não foram encontrados na ISO copiada.");
                if (options.UseGPT && !bootFiles.Uefi)
                    return (false, "A mídia selecionada não contém carregador UEFI, necessário para o modo GPT.");
                if (!bootFiles.Uefi && bootFiles.Bios && FindBootsectPath() == null)
                    return (false, "A ISO contém arquivos BIOS, mas bootsect.exe não está disponível para gravar o setor de boot.");

                progress?.Report((90.0, "Finalizando..."));
            }
            finally
            {
                await WinbootManager.DismountIso(isoPath);
            }

            progress?.Report((100.0, "Concluído!"));
            return (true, $"Drive {driveLetter} criado com sucesso a partir da ISO.");
        }

        /// <summary>
        /// Creates a Windows installation USB by copying and verifying the boot
        /// files already present in the official ISO.
        /// </summary>
        public static async Task<(bool Success, string Message)> CreateWindowsBootable(
            string isoPath, string driveLetter, BootableMediaOptions? options = null,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            options ??= new BootableMediaOptions();

            if (!File.Exists(isoPath))
                return (false, "ISO não encontrada.");

            progress?.Report((0.0, "Formatando drive USB..."));
            var formatResult = await FormatDrive(driveLetter, options);
            if (!formatResult.Success) return formatResult;

            progress?.Report((15.0, "Montando ISO..."));
            string mountPoint = await WinbootManager.MountIso(isoPath);
            if (string.IsNullOrEmpty(mountPoint))
                return (false, "Falha ao montar ISO.");

            try
            {
                progress?.Report((25.0, "Copiando arquivos do Windows..."));
                var (exitCode, _, error) = await Task.Run(() =>
                    ProcessRunner.Run("robocopy", $@"""{mountPoint}"" ""{driveLetter}\"" /E /NJH /NFL /NDL /NP", 120000));

                if (exitCode < 0 || exitCode >= 8)
                    return (false, $"Falha na cópia: {error}");

                progress?.Report((50.0, "Aplicando boot sector (bootsect)..."));
                if (!options.UseGPT)
                {
                    var bootsect = await RunBootsectIfAvailable($"/nt60 {driveLetter} /force /mbr");
                    if (!bootsect.Success) return (false, bootsect.Message);
                }

                progress?.Report((65.0, "Verificando arquivos de boot..."));
                var bootFiles = DetectBootFiles(driveLetter + "\\");
                bool windowsUefi = bootFiles.Uefi && File.Exists(Path.Combine(driveLetter + "\\", "EFI", "Microsoft", "Boot", "BCD"));
                if (options.UseGPT ? !windowsUefi : (!windowsUefi && !bootFiles.Bios))
                    return (false, "A ISO copiada não contém uma estrutura de boot Windows válida para o modo selecionado.");
                if (!windowsUefi && bootFiles.Bios && FindBootsectPath() == null)
                    return (false, "A ISO contém arquivos BIOS, mas bootsect.exe não está disponível para gravar o setor de boot.");

                progress?.Report((90.0, "Finalizando..."));
            }
            finally
            {
                await WinbootManager.DismountIso(isoPath);
            }

            progress?.Report((100.0, "Concluído"));
            return (true, $"Windows bootável criado em {driveLetter}.");
        }

        /// <summary>
        /// WinPE creation requires ADK/MakeWinPEMedia and a correctly generated
        /// ramdisk BCD. This legacy entry point fails safely without formatting.
        /// </summary>
        public static async Task<(bool Success, string Message)> CreateWinPEDrive(
            string driveLetter, string? winreWimPath = null,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            await Task.CompletedTask;
            return (false, "A criação de WinPE exige os arquivos de boot e a BCD de ramdisk gerados pelo Windows ADK/MakeWinPEMedia. Copiar WinRE.wim e executar bcdboot na pasta sources não cria um dispositivo inicializável. Nenhuma alteração foi feita no drive.");
        }

        /// <summary>
        /// Legacy generic-ISO multiboot entry point. Disabled until a GRUB build
        /// with loopback/ISO modules and per-ISO boot recipes is bundled.
        /// </summary>
        public static async Task<(bool Success, string Message)> CreateMultiBootDrive(
            List<string> isoPaths, string driveLetter, BootableMediaOptions? options = null,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            await Task.CompletedTask;
            return (false, "O modo Multi-boot ainda não instala um GRUB2 com suporte loopback/ISO nem gera entradas específicas para cada sistema. Copiar os arquivos e executar bootsect não cria um menu inicializável. Nenhuma alteração foi feita no drive.");
        }
    }
}
