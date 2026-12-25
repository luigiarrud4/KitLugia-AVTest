using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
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
        public string Model { get; set; } = "";
        public string SerialNumber { get; set; } = "";
        public bool IsProtected { get; set; }
    }

    [SupportedOSPlatform("windows")]
    public class BootableMediaOptions
    {
        public string FileSystem { get; set; } = "FAT32";
        public string Label { get; set; } = "KITLUGIA";
        public bool UseGPT { get; set; } = false;
        public bool QuickFormat { get; set; } = true;
        public uint AllocationUnitSize { get; set; } = 0;
        public string TargetSystem { get; set; } = "BIOS ou UEFI";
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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstVolumeW")]
        private static extern IntPtr FindFirstVolume(StringBuilder volumeName, uint bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextVolumeW")]
        private static extern bool FindNextVolume(IntPtr findHandle, StringBuilder volumeName, uint bufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindVolumeClose(IntPtr findHandle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNameW")]
        private static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, uint bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
        private static extern bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, StringBuilder volumeName, uint bufferLength);

        private const int ERROR_NO_MORE_FILES = 18;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        private const long UefiNtfsImageBytes = 1024L * 1024;
        private const ulong GptBasicDataNoDriveLetter = 0x8000000000000000UL;
        private static readonly Guid GptBasicDataType = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");

        private sealed record UefiNtfsPartitionInfo(int Number, long Offset, long Size,
            string Type, string GptType, string GptAttributes, string MbrType, string DriveLetter, bool IsActive);

        private static (bool Success, string Message, string Style, long DiskSize, List<UefiNtfsPartitionInfo> Partitions)
            QueryUefiNtfsPartitionLayout(uint diskNumber)
        {
            string scriptPath = Path.Combine(Path.GetTempPath(), $"kituefi-query-{Guid.NewGuid():N}.ps1");
            try
            {
                string script = $@"
$ErrorActionPreference = 'Stop'
$d = Get-Disk -Number {diskNumber} -ErrorAction Stop
Write-Output ('D|{{0}}|{{1}}' -f $d.PartitionStyle, $d.Size)
Get-Partition -DiskNumber {diskNumber} -ErrorAction Stop | Sort-Object Offset | ForEach-Object {{
    $letter = if ($null -eq $_.DriveLetter -or [int]$_.DriveLetter -eq 0) {{ '' }} else {{ [string]$_.DriveLetter }}
    $gptType = [string]$_.GptType
    $attributes = if ($null -ne $_.GptAttributes) {{ '0x{{0:X16}}' -f [UInt64]$_.GptAttributes }} else {{ '' }}
    $mbrType = [string]$_.MbrType
    Write-Output ('P|{{0}}|{{1}}|{{2}}|{{3}}|{{4}}|{{5}}|{{6}}|{{7}}|{{8}}' -f $_.PartitionNumber,$_.Offset,$_.Size,$_.Type,$gptType,$attributes,$mbrType,$letter,$_.IsActive)
}}";
                File.WriteAllText(scriptPath, script, Encoding.UTF8);
                var (exitCode, output, error) = ProcessRunner.Run("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"", 30000);
                if (exitCode != 0)
                    return (false, string.IsNullOrWhiteSpace(error) ? output : error, "", 0, new List<UefiNtfsPartitionInfo>());

                string style = "";
                long size = 0;
                var partitions = new List<UefiNtfsPartitionInfo>();
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] f = line.Trim().Split('|');
                    if (f.Length == 3 && f[0] == "D")
                    {
                        style = f[1];
                        long.TryParse(f[2], out size);
                    }
                    else if (f.Length == 10 && f[0] == "P" &&
                        int.TryParse(f[1], out int number) && long.TryParse(f[2], out long offset) &&
                        long.TryParse(f[3], out long length) && bool.TryParse(f[9], out bool isActive))
                    {
                        string gptType = Guid.TryParse(f[5], out Guid parsedType) ? parsedType.ToString("D") : f[5];
                        partitions.Add(new UefiNtfsPartitionInfo(number, offset, length,
                            f[4], gptType, f[6], f[7], f[8], isActive));
                    }
                }
                if (string.IsNullOrWhiteSpace(style) || size <= 0)
                    return (false, "PowerShell não retornou a identidade/layout do disco.", style, size, partitions);
                return (true, "", style, size, partitions);
            }
            catch (Exception ex)
            {
                return (false, ex.GetBaseException().Message, "", 0, new List<UefiNtfsPartitionInfo>());
            }
            finally
            {
                try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
            }
        }

        private static (bool Success, string Message) RemoveUefiNtfsAuxiliaryDriveLetter(
            uint diskNumber, int partitionNumber, string driveLetter)
        {
            string letter = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
            if (letter.Length != 1 || letter[0] is < 'A' or > 'Z')
                return (false, "Letra inesperada na partição auxiliar UEFI:NTFS.");
            string scriptPath = Path.Combine(Path.GetTempPath(), $"kituefi-remove-letter-{Guid.NewGuid():N}.ps1");
            try
            {
                string script = $"$ErrorActionPreference='Stop'; Remove-PartitionAccessPath -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} -AccessPath '{letter}:\\' -Confirm:$false -ErrorAction Stop";
                File.WriteAllText(scriptPath, script, Encoding.UTF8);
                var (exitCode, output, error) = ProcessRunner.Run("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"", 30000);
                return exitCode == 0
                    ? (true, "Letra removida da partição auxiliar UEFI:NTFS.")
                    : (false, string.IsNullOrWhiteSpace(error) ? output : error);
            }
            catch (Exception ex) { return (false, ex.GetBaseException().Message); }
            finally { try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { } }
        }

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

        /// <summary>
        /// Enumera discos USB físicos, inclusive discos RAW/sem partição ou sem letra.
        /// A identidade do disco é revalidada novamente antes de qualquer gravação.
        /// </summary>
        public static List<DriveEntry> GetUsbPhysicalDisks()
        {
            var result = new List<DriveEntry>();
            foreach (var disk in PartitionManager.GetAllDisks())
            {
                if (!string.Equals(disk.Interface, "USB", StringComparison.OrdinalIgnoreCase))
                    continue;

                var volumePartition = disk.Partitions.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DriveLetter));
                result.Add(new DriveEntry
                {
                    DiskNumber = disk.Index,
                    DriveLetter = volumePartition?.DriveLetter ?? "",
                    Label = volumePartition?.Label ?? (disk.PartitionStyle == "RAW" ? "Sem partições" : "Sem volume com letra"),
                    Size = disk.Size > long.MaxValue ? long.MaxValue : (long)disk.Size,
                    BusType = disk.Interface,
                    Model = disk.Model,
                    SerialNumber = disk.SerialNumber,
                    IsProtected = disk.IsSystemDisk || disk.IsBootDisk
                });
            }
            return result.OrderBy(d => d.DiskNumber).ToList();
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

        internal static Stream OpenUefiNtfsImage()
        {
            return typeof(BootableMediaManager).Assembly.GetManifestResourceStream("KitLugia.Core.uefi-ntfs.img")
                ?? throw new FileNotFoundException("A imagem oficial UEFI:NTFS não foi incorporada ao KitLugia.");
        }

        internal static string BuildUefiNtfsDiskPartScript(uint diskNumber, ulong diskSize,
            bool useGpt, string driveLetter, string label, uint allocationUnitSize = 0, bool quickFormat = true)
        {
            string letter = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
            if (letter.Length != 1 || letter[0] is < 'A' or > 'Z')
                throw new ArgumentException("Letra de unidade inválida.", nameof(driveLetter));
            if (string.IsNullOrWhiteSpace(label) || label.Length > 32 || label.Any(char.IsControl) || label.Contains('"'))
                throw new ArgumentException("Rótulo inválido.", nameof(label));
            if (allocationUnitSize != 0 && allocationUnitSize is not (4096 or 8192 or 16384 or 32768 or 65536))
                throw new ArgumentOutOfRangeException(nameof(allocationUnitSize));

            // Keep 1 MiB for the UEFI:NTFS image, 1 MiB at the beginning for
            // alignment and at least 1 MiB at the end for GPT backup metadata/alignment.
            ulong totalMiB = diskSize / 1048576UL;
            if (totalMiB < 4)
                throw new InvalidOperationException("O dispositivo é pequeno demais para NTFS + UEFI:NTFS.");
            ulong mainMiB = totalMiB - 3;
            ulong auxiliaryOffsetKiB = checked(1024UL + mainMiB * 1024UL);
            string format = $"format fs=NTFS label=\"{label}\"" +
                (allocationUnitSize > 0 ? $" unit={allocationUnitSize}" : "") +
                (quickFormat ? " quick" : "");

            var lines = new List<string>
            {
                $"select disk {diskNumber}",
                "clean",
                useGpt ? "convert gpt" : "convert mbr",
                $"create partition primary size={mainMiB} offset=1 align=1024"
            };
            if (!useGpt) lines.Add("active");
            lines.Add(format);
            lines.Add($"assign letter={letter}");
            lines.Add($"create partition primary size=1 offset={auxiliaryOffsetKiB} align=1024");
            if (useGpt)
            {
                lines.Add($"set id={GptBasicDataType:D}");
                lines.Add($"gpt attributes=0x{GptBasicDataNoDriveLetter:X16}");
            }
            else
            {
                lines.Add("set id=EF");
            }
            lines.Add("rescan");
            lines.Add("exit");
            return string.Join(Environment.NewLine, lines);
        }

        internal static async Task<(bool Success, string Message)> WriteUefiNtfsImageToDiskAsync(
            uint diskNumber, long partitionOffset, long partitionLength, long expectedDiskSize,
            bool allowFileBackedVirtualForTests = false,
            IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default,
            string? expectedModel = null, string? expectedSerialNumber = null)
        {
            if (partitionOffset < 0 || partitionLength < UefiNtfsImageBytes || expectedDiskSize <= 0 ||
                partitionOffset > expectedDiskSize - UefiNtfsImageBytes ||
                partitionLength > expectedDiskSize - partitionOffset)
                return (false, "Offset/tamanho da partição auxiliar UEFI:NTFS inválido.");

            try
            {
                using Stream image = OpenUefiNtfsImage();
                if (image.Length != UefiNtfsImageBytes)
                    return (false, $"Imagem UEFI:NTFS inválida: {image.Length:N0} bytes (esperado {UefiNtfsImageBytes:N0}).");

                using SafeFileHandle handle = NativeDiskIo.OpenDisk(diskNumber, write: true);
                if (handle.IsInvalid ||
                    !NativeDiskIo.GetDeviceNumber(handle, out var deviceNumber) || deviceNumber.DeviceNumber != diskNumber ||
                    !NativeDiskIo.GetStorageProperties(handle, out string actualModel, out string actualSerial, out string bus) ||
                    !NativeDiskIo.GetDiskSize(handle, out long actualDiskSize) || actualDiskSize != expectedDiskSize ||
                    (!string.IsNullOrWhiteSpace(expectedModel) && !string.Equals(actualModel, expectedModel, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(expectedSerialNumber) && !string.Equals(actualSerial, expectedSerialNumber, StringComparison.OrdinalIgnoreCase)) ||
                    !(bus.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                      (allowFileBackedVirtualForTests && bus.Equals("File Backed", StringComparison.OrdinalIgnoreCase))))
                    return (false, "Identidade, barramento ou capacidade do disco mudou antes da gravação UEFI:NTFS.");

                using var diskStream = new FileStream($@"\\.\PhysicalDrive{diskNumber}", FileMode.Open,
                    FileAccess.ReadWrite, FileShare.ReadWrite, 1024 * 1024, FileOptions.WriteThrough);
                var transfer = await WriteAndVerifyImageStreamsAsync(image, diskStream, image.Length,
                    progress, cancellationToken, partitionOffset).ConfigureAwait(false);
                if (!transfer.Success)
                    return transfer;
                diskStream.Flush(true);
                return (true, transfer.Message);
            }
            catch (OperationCanceledException)
            {
                return (false, "Gravação da partição UEFI:NTFS cancelada; a mídia não deve ser utilizada até ser recriada.");
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao instalar UEFI:NTFS: {ex.GetBaseException().Message}");
            }
        }

        private static async Task<(bool Success, string Message)> FormatDriveWithUefiNtfs(
            string driveLetter, BootableMediaOptions options, uint diskNumber, ulong diskSize,
            string? expectedModel, string? expectedSerialNumber,
            IProgress<(double Percent, string Status)>? progress, CancellationToken cancellationToken)
        {
            string letter = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
            string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', ':') ?? "";
            if (letter.Length != 1 || letter[0] is < 'A' or > 'Z' || letter.Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                return (false, "Letra de unidade inválida ou protegida.");

            var disk = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == diskNumber);
            if (disk == null || disk.IsSystemDisk || disk.IsBootDisk ||
                !disk.Interface.Equals("USB", StringComparison.OrdinalIgnoreCase) || disk.Size != diskSize ||
                (!string.IsNullOrWhiteSpace(expectedModel) && !string.Equals(disk.Model, expectedModel, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(expectedSerialNumber) && !string.Equals(disk.SerialNumber, expectedSerialNumber, StringComparison.OrdinalIgnoreCase)) ||
                !disk.Partitions.Any(p => string.Equals(p.DriveLetter?.TrimEnd('\\'), letter + ":", StringComparison.OrdinalIgnoreCase)))
                return (false, "O disco USB mudou ou não pôde ser validado antes do particionamento UEFI:NTFS.");

            string script;
            try
            {
                script = BuildUefiNtfsDiskPartScript(diskNumber, diskSize, options.UseGPT,
                    letter, options.Label, options.AllocationUnitSize, options.QuickFormat);
            }
            catch (Exception ex) { return (false, ex.Message); }

            string scriptPath = Path.Combine(Path.GetTempPath(), $"kituefi-ntfs-{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllTextAsync(scriptPath, script, cancellationToken).ConfigureAwait(false);
                using (var identityHandle = NativeDiskIo.OpenDisk(diskNumber, write: true))
                {
                    if (identityHandle.IsInvalid ||
                        !NativeDiskIo.GetDeviceNumber(identityHandle, out var deviceNumber) || deviceNumber.DeviceNumber != diskNumber ||
                        !NativeDiskIo.GetStorageProperties(identityHandle, out string currentModel, out string currentSerial, out string currentBus) ||
                        !NativeDiskIo.GetDiskSize(identityHandle, out long currentSize) || currentSize != checked((long)diskSize) ||
                        !currentBus.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(expectedModel) && !string.Equals(currentModel, expectedModel, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(expectedSerialNumber) && !string.Equals(currentSerial, expectedSerialNumber, StringComparison.OrdinalIgnoreCase)))
                        return (false, "A identidade física do USB mudou antes do DiskPart. Nenhuma partição foi criada.");
                }
                var (exitCode, output, error) = await Task.Run(() =>
                    ProcessRunner.Run("diskpart", $"/s \"{scriptPath}\"", 120000)).ConfigureAwait(false);
                if (exitCode != 0)
                    return (false, $"DiskPart falhou ao criar as partições UEFI:NTFS ({exitCode}): {(string.IsNullOrWhiteSpace(error) ? output : error)}");

                cancellationToken.ThrowIfCancellationRequested();
                var layoutResult = QueryUefiNtfsPartitionLayout(diskNumber);
                if (!layoutResult.Success || layoutResult.DiskSize != checked((long)diskSize) ||
                    !layoutResult.Style.Equals(options.UseGPT ? "GPT" : "MBR", StringComparison.OrdinalIgnoreCase))
                    return (false, "Não foi possível confirmar a tabela de partições criada: " + layoutResult.Message);

                var partitions = layoutResult.Partitions.OrderBy(p => p.Offset).ToList();
                ulong totalMiB = diskSize / 1048576UL;
                long expectedMainLength = checked((long)(totalMiB - 3) * 1048576L);
                long expectedAuxOffset = checked(1048576L + expectedMainLength);
                bool partitionTypesValid = partitions.Count == 2 &&
                    (options.UseGPT
                        ? partitions[0].GptType.Equals(GptBasicDataType.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                          partitions[1].GptType.Equals(GptBasicDataType.ToString("D"), StringComparison.OrdinalIgnoreCase)
                        : (partitions[0].MbrType is "7" or "0x07") && (partitions[1].MbrType is "239" or "0xEF") && partitions[0].IsActive);
                if (!partitionTypesValid || partitions[0].Offset != 1048576L ||
                    partitions[0].Size != expectedMainLength || partitions[1].Offset != expectedAuxOffset ||
                    partitions[1].Size < UefiNtfsImageBytes || partitions[1].Size > 2 * UefiNtfsImageBytes ||
                    !partitions[0].DriveLetter.Equals(letter, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrWhiteSpace(partitions[1].DriveLetter))
                    return (false, "O layout UEFI:NTFS não corresponde aos offsets, tipos ou atributos esperados. A mídia foi deixada sem validação.");
                if (options.UseGPT)
                {
                    using var layoutHandle = NativeDiskIo.OpenDisk(diskNumber, write: false);
                    if (layoutHandle.IsInvalid || !NativeDiskIo.GetDriveLayout(layoutHandle, out uint nativeStyle, out var nativeLayout) ||
                        nativeStyle != 1 || !nativeLayout.Any(p => p.Length == partitions[1].Size &&
                            p.StartingOffset == expectedAuxOffset && p.GptAttributes == GptBasicDataNoDriveLetter))
                        return (false, "A partição auxiliar GPT não possui o atributo NO_DRIVE_LETTER confirmado no layout nativo.");
                }
                string root = letter + ":\\";
                if (!Directory.Exists(root) || !new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                    return (false, "A partição principal NTFS não foi montada corretamente após o particionamento.");

                progress?.Report((18.0, "Gravando a partição auxiliar UEFI:NTFS..."));
                var write = await WriteUefiNtfsImageToDiskAsync(diskNumber, expectedAuxOffset,
                    partitions[1].Size, checked((long)diskSize), progress: null,
                    cancellationToken: cancellationToken, expectedModel: expectedModel,
                    expectedSerialNumber: expectedSerialNumber).ConfigureAwait(false);
                if (!write.Success)
                    return (false, write.Message);
                progress?.Report((20.0, "Partição auxiliar UEFI:NTFS gravada e verificada."));

                using var refreshHandle = NativeDiskIo.OpenDisk(diskNumber, write: true);
                bool refreshed = !refreshHandle.IsInvalid && DeviceIoControl(refreshHandle, IOCTL_DISK_UPDATE_PROPERTIES,
                    IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                if (!refreshed)
                    return (false, "A imagem UEFI:NTFS foi gravada, mas o Windows não confirmou a atualização do layout. Ejete e reconecte antes de usar.");

                var finalLayout = QueryUefiNtfsPartitionLayout(diskNumber);
                var finalAuxiliary = finalLayout.Partitions.OrderBy(p => p.Offset).Skip(1).FirstOrDefault();
                if (!finalLayout.Success || finalLayout.DiskSize != checked((long)diskSize) || finalAuxiliary == null)
                    return (false, "Não foi possível confirmar o estado final da partição auxiliar UEFI:NTFS.");
                if (!string.IsNullOrWhiteSpace(finalAuxiliary.DriveLetter))
                {
                    var removeLetter = RemoveUefiNtfsAuxiliaryDriveLetter(diskNumber, finalAuxiliary.Number, finalAuxiliary.DriveLetter);
                    if (!removeLetter.Success)
                        return (false, "A partição auxiliar recebeu uma letra e não foi possível removê-la: " + removeLetter.Message);
                    finalLayout = QueryUefiNtfsPartitionLayout(diskNumber);
                    finalAuxiliary = finalLayout.Partitions.OrderBy(p => p.Offset).Skip(1).FirstOrDefault();
                    if (!finalLayout.Success || finalAuxiliary == null || !string.IsNullOrWhiteSpace(finalAuxiliary.DriveLetter))
                        return (false, "A partição auxiliar UEFI:NTFS continuou com letra após a tentativa de remoção.");
                }
                if (options.UseGPT)
                {
                    using var finalHandle = NativeDiskIo.OpenDisk(diskNumber, write: false);
                    if (finalHandle.IsInvalid || !NativeDiskIo.GetDriveLayout(finalHandle, out uint finalStyle, out var finalNativeLayout) ||
                        finalStyle != 1 || !finalNativeLayout.Any(p => p.StartingOffset == finalAuxiliary.Offset &&
                            p.GptAttributes == GptBasicDataNoDriveLetter))
                        return (false, "O atributo GPT NO_DRIVE_LETTER não permaneceu aplicado após a gravação.");
                }

                return (true, $"Disco formatado como NTFS com partição auxiliar UEFI:NTFS ({UefiNtfsImageBytes:N0} bytes gravados e verificados). Se o Secure Boot bloquear o carregador, habilite certificados UEFI de terceiros no firmware.");
            }
            catch (OperationCanceledException)
            {
                return (false, "Criação UEFI:NTFS cancelada. O dispositivo pode conter partições incompletas; recrie a mídia antes de utilizá-la.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao criar mídia UEFI:NTFS: {ex.GetBaseException().Message}");
            }
            finally
            {
                try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
            }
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
                int maxLabelLength = fileSystem is "FAT" or "FAT32" ? 11 : fileSystem == "EXFAT" ? 15 : 32;
                if (label.Length > maxLabelLength || label.Any(char.IsControl) || label.Contains('"'))
                    return (false, $"Rótulo inválido para {fileSystem} (máximo {maxLabelLength} caracteres, sem aspas ou controles).");
                if (options.AllocationUnitSize != 0 && options.AllocationUnitSize is not (4096 or 8192 or 16384 or 32768 or 65536))
                    return (false, "Tamanho de cluster inválido. Use padrão, 4, 8, 16, 32 ou 64 KiB.");

                // Valida a letra diretamente nas partições do disco físico. GetUsbDrives
                // expõe só a primeira letra por disco e rejeitava partições USB adicionais.
                int diskNumber = GetPhysicalDiskNumber(letter + ":");
                if (diskNumber < 0)
                    return (false, $"A unidade {letter}: não foi identificada como volume de um dispositivo USB.");

                var diskInfo = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == (uint)diskNumber);
                bool selectedVolumeBelongsToUsb = diskInfo != null && diskInfo.Partitions.Any(p =>
                    string.Equals((p.DriveLetter ?? "").Trim().TrimEnd(':', '\\'), letter, StringComparison.OrdinalIgnoreCase));
                if (diskInfo == null || diskInfo.IsSystemDisk || diskInfo.IsBootDisk ||
                    !string.Equals(diskInfo.Interface, "USB", StringComparison.OrdinalIgnoreCase) || !selectedVolumeBelongsToUsb)
                    return (false, $"O disco {diskNumber} não pôde ser validado como não-sistema/não-boot.");

                // Revalida letra -> número, tamanho e identidade física imediatamente
                // antes de enviar o comando destrutivo `clean` ao DiskPart.
                int currentDiskNumber = GetPhysicalDiskNumber(letter + ":");
                var currentDiskInfo = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == (uint)diskNumber);
                if (currentDiskNumber != diskNumber || currentDiskInfo == null || currentDiskInfo.IsSystemDisk ||
                    currentDiskInfo.IsBootDisk || currentDiskInfo.Size != diskInfo.Size ||
                    !string.Equals(currentDiskInfo.Interface, "USB", StringComparison.OrdinalIgnoreCase) ||
                    !currentDiskInfo.Partitions.Any(p => string.Equals((p.DriveLetter ?? "").Trim().TrimEnd(':', '\\'), letter, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(diskInfo.SerialNumber) &&
                     !string.Equals(currentDiskInfo.SerialNumber, diskInfo.SerialNumber, StringComparison.OrdinalIgnoreCase)))
                    return (false, "A unidade USB mudou antes da formatação. Nenhum comando DiskPart foi executado.");

                string formatArgs = $"format fs={fileSystem} label=\"{label}\"" +
                    (options.AllocationUnitSize > 0 ? $" unit={options.AllocationUnitSize}" : "") +
                    (options.QuickFormat ? " quick" : "");
                string createPartition = options.UseGPT && fileSystem == "FAT32"
                    ? "create partition efi"
                    : "create partition primary";
                var diskpartScript = $@"select disk {diskNumber}
clean
{(options.UseGPT ? "convert gpt" : "convert mbr")}
{createPartition}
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
                        File.Exists(Path.Combine(root, "EFI", "BOOT", "BOOTIA32.EFI")) ||
                        File.Exists(Path.Combine(root, "EFI", "BOOT", "BOOTAA64.EFI")) ||
                        File.Exists(Path.Combine(root, "EFI", "BOOT", "BOOTARM.EFI"));
            bool bios = File.Exists(Path.Combine(root, "bootmgr")) &&
                        File.Exists(Path.Combine(root, "boot", "BCD"));
            return (uefi, bios);
        }

        private const long Fat32MaxFileBytes = 4L * 1024 * 1024 * 1024 - 1;

        /// <summary>
        /// FAT32 cannot store a single file larger than 4 GiB. For Windows install.wim,
        /// DISM can split it into Setup-compatible .swm chunks; other oversized files
        /// must be rejected before formatting the target.
        /// </summary>
        private static (bool Success, string Message, bool SplitInstallWim) CheckFat32IsoCompatibility(string mountPoint, string fileSystem)
        {
            if (!fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                return (true, "", false);

            try
            {
                string sources = Path.Combine(mountPoint, "sources");
                string installWim = Path.Combine(sources, "install.wim");
                bool splitInstallWim = File.Exists(installWim) && new FileInfo(installWim).Length > Fat32MaxFileBytes;

                var oversized = Directory.EnumerateFiles(mountPoint, "*", SearchOption.AllDirectories)
                    .Where(path => new FileInfo(path).Length > Fat32MaxFileBytes &&
                        !(splitInstallWim && path.Equals(installWim, StringComparison.OrdinalIgnoreCase)))
                    .Select(path => Path.GetRelativePath(mountPoint, path))
                    .Take(8)
                    .ToList();

                if (oversized.Count > 0)
                    return (false, "FAT32 não aceita arquivos maiores que 4 GiB. A imagem contém: " +
                        string.Join(", ", oversized) + (oversized.Count == 8 ? " (e possivelmente outros)" : "") +
                        ". Use NTFS ou uma imagem compatível.", false);

                return (true, "", splitInstallWim);
            }
            catch (Exception ex)
            {
                return (false, $"Não foi possível verificar os limites de arquivos da ISO: {ex.Message}", false);
            }
        }

        private static async Task<(bool Success, string Message)> SplitInstallWimAsync(
            string mountPoint, string targetDrive, IProgress<(double Percent, string Status)>? progress)
        {
            string sourceWim = Path.Combine(mountPoint, "sources", "install.wim");
            string destinationSwm = Path.Combine(targetDrive, "sources", "install.swm");
            string dismPath = Path.Combine(Environment.SystemDirectory, "dism.exe");
            if (!File.Exists(dismPath))
                return (false, "install.wim excede 4 GiB, mas o DISM do Windows não foi encontrado para dividi-lo.");

            progress?.Report((76.0, "Dividindo install.wim em arquivos .swm compatíveis com FAT32..."));
            var (exitCode, output, error) = await Task.Run(() => ProcessRunner.Run(dismPath,
                $"/English /Split-Image /ImageFile:\"{sourceWim}\" /SWMFile:\"{destinationSwm}\" /FileSize:3800", 1800000));
            if (exitCode != 0)
                return (false, $"O DISM não conseguiu dividir install.wim (código {exitCode}): {(string.IsNullOrWhiteSpace(error) ? output : error)}");

            var chunks = Directory.Exists(Path.GetDirectoryName(destinationSwm))
                ? Directory.GetFiles(Path.GetDirectoryName(destinationSwm)!, "install*.swm")
                : Array.Empty<string>();
            if (chunks.Length == 0 || chunks.Any(path => new FileInfo(path).Length > Fat32MaxFileBytes))
                return (false, "O DISM terminou, mas os arquivos install*.swm não passaram na verificação de tamanho.");

            return (true, $"install.wim dividido em {chunks.Length} arquivo(s) .swm.");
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
        private static (bool Success, string Message, DiskInfoEx? Disk) ValidateRawImageTarget(
            string isoPath, uint diskNumber, long imageSize)
        {
            if (imageSize <= 0)
                return (false, "A imagem está vazia ou tem tamanho inválido.", null);

            var disk = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == diskNumber);
            if (disk == null || disk.Size == 0 || disk.IsSystemDisk || disk.IsBootDisk)
                return (false, $"Gravação DD bloqueada: o disco {diskNumber} não foi validado como disco não-sistema/não-boot.", null);

            if (!string.Equals(disk.Interface, "USB", StringComparison.OrdinalIgnoreCase))
                return (false, $"Gravação DD bloqueada: o disco {diskNumber} não foi identificado no barramento USB.", null);

            if ((ulong)imageSize > disk.Size)
                return (false, $"A imagem ({imageSize:N0} bytes) é maior que o dispositivo ({disk.Size:N0} bytes). Nenhum dado foi gravado.", null);

            var sourceDisks = GetDiskNumbersForPath(isoPath);
            if (!sourceDisks.Success)
                return (false, sourceDisks.Message, null);
            if (sourceDisks.DiskNumbers.Contains(diskNumber))
                return (false, "A imagem está armazenada no próprio dispositivo de destino. Mova-a para outro disco antes de gravar.", null);

            return (true, "", disk);
        }

        /// <summary>
        /// Resolves a file path to all physical disks backing its volume. Uses the volume
        /// mount point rather than Path.GetPathRoot so directory-mounted volumes are
        /// detected too. UNC sources are remote and therefore cannot be on the USB target.
        /// </summary>
        private static (bool Success, string Message, HashSet<uint> DiskNumbers) GetDiskNumbersForPath(string filePath)
        {
            var disks = new HashSet<uint>();
            try
            {
                string fullPath = Path.GetFullPath(filePath);
                string root = Path.GetPathRoot(fullPath) ?? "";
                if (root.StartsWith("\\\\", StringComparison.Ordinal))
                    return (true, "", disks);

                var mountPoint = new StringBuilder(1024);
                if (!GetVolumePathName(fullPath, mountPoint, (uint)mountPoint.Capacity))
                    return (false, $"Não foi possível identificar o volume que contém {fullPath} (erro {Marshal.GetLastWin32Error()}).", disks);

                var volumeName = new StringBuilder(1024);
                if (!GetVolumeNameForVolumeMountPoint(mountPoint.ToString(), volumeName, (uint)volumeName.Capacity))
                    return (false, $"Não foi possível resolver o identificador do volume de origem (erro {Marshal.GetLastWin32Error()}).", disks);

                using var handle = CreateFile(volumeName.ToString().TrimEnd('\\'), GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle.IsInvalid)
                    return (false, $"Não foi possível abrir o volume de origem para identificar o disco (erro {Marshal.GetLastWin32Error()}).", disks);

                IntPtr buffer = Marshal.AllocHGlobal(8 + 24 * 64);
                try
                {
                    if (!DeviceIoControl(handle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, IntPtr.Zero, 0,
                        buffer, (uint)(8 + 24 * 64), out uint returned, IntPtr.Zero))
                        return (false, $"Não foi possível consultar os discos do volume de origem (erro {Marshal.GetLastWin32Error()}).", disks);

                    int count = Marshal.ReadInt32(buffer, 0);
                    if (count <= 0 || count > 64 || returned < 8 + count * 24)
                        return (false, "O volume de origem retornou uma lista de discos inválida.", disks);

                    for (int i = 0; i < count; i++)
                        disks.Add((uint)Marshal.ReadInt32(buffer, 8 + i * 24));
                }
                finally { Marshal.FreeHGlobal(buffer); }

                return (true, "", disks);
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao identificar o disco da imagem de origem: {ex.Message}", disks);
            }
        }

        /// <summary>
        /// Locks and dismounts every mounted volume whose extents touch the target disk.
        /// A spanned volume is rejected because it also depends on another physical disk.
        /// Handles remain open until the raw write finishes and are unlocked in finally.
        /// </summary>
        private static (bool Success, string Message, List<SafeFileHandle> Handles) LockAndDismountDiskVolumes(uint diskNumber)
        {
            var locked = new List<SafeFileHandle>();
            IntPtr findHandle = IntPtr.Zero;
            try
            {
                var name = new StringBuilder(1024);
                findHandle = FindFirstVolume(name, (uint)name.Capacity);
                if (findHandle == new IntPtr(-1))
                {
                    int error = Marshal.GetLastWin32Error();
                    return (false, $"Não foi possível enumerar volumes do Windows (erro {error}).", locked);
                }

                bool more = true;
                while (more)
                {
                    string volumeName = name.ToString();
                    bool touchesTarget = false;
                    bool touchesOtherDisk = false;
                    using (var queryHandle = CreateFile(volumeName.TrimEnd('\\'), GENERIC_READ,
                        FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                    {
                        if (queryHandle.IsInvalid)
                        {
                            int error = Marshal.GetLastWin32Error();
                            if (error is not (21 or 1112))
                                return FailAndRelease($"Não foi possível inspecionar o volume {volumeName} (erro {error}); a gravação foi cancelada porque não é possível confirmar se ele pertence ao disco de destino.");
                        }
                        else
                        {
                            IntPtr buffer = Marshal.AllocHGlobal(8 + 24 * 64);
                            try
                            {
                                if (DeviceIoControl(queryHandle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                                    IntPtr.Zero, 0, buffer, (uint)(8 + 24 * 64), out uint returned, IntPtr.Zero))
                                {
                                    int count = Marshal.ReadInt32(buffer, 0);
                                    if (count < 0 || count > 64 || returned < 8 + count * 24)
                                        return FailAndRelease($"A topologia do volume {volumeName} retornou extents inválidos.");

                                    for (int i = 0; i < count; i++)
                                    {
                                        uint extentDisk = (uint)Marshal.ReadInt32(buffer, 8 + i * 24);
                                        touchesTarget |= extentDisk == diskNumber;
                                        touchesOtherDisk |= extentDisk != diskNumber;
                                    }

                                }
                                else
                                {
                                    int error = Marshal.GetLastWin32Error();
                                    // ERROR_NOT_READY/NO_MEDIA em volumes sem mídia não implica
                                    // volume montado. Outros erros tornam a topologia inconclusiva.
                                    if (error is not (21 or 1112))
                                        return FailAndRelease($"Não foi possível consultar os discos do volume {volumeName} (erro {error}).");
                                }
                            }
                            finally { Marshal.FreeHGlobal(buffer); }
                        }
                    }

                    // The query handle must be closed before FSCTL_LOCK_VOLUME. Keeping
                    // our own query handle alive makes Windows reject the exclusive lock.
                    if (touchesTarget)
                    {
                        if (touchesOtherDisk)
                            return FailAndRelease($"O volume {volumeName} abrange mais de um disco físico. A gravação DD foi cancelada por segurança.");

                        var volumeHandle = CreateFile(volumeName.TrimEnd('\\'), GENERIC_READ | GENERIC_WRITE,
                            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                        if (volumeHandle.IsInvalid)
                        {
                            int error = Marshal.GetLastWin32Error();
                            volumeHandle.Dispose();
                            return FailAndRelease($"Não foi possível abrir o volume {volumeName} para bloqueio (erro {error}). Feche os programas que o utilizam.");
                        }

                        if (!DeviceIoControl(volumeHandle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0,
                            IntPtr.Zero, 0, out _, IntPtr.Zero))
                        {
                            int error = Marshal.GetLastWin32Error();
                            volumeHandle.Dispose();
                            return FailAndRelease($"O Windows não permitiu bloquear o volume {volumeName} (erro {error}). Feche os programas que o utilizam.");
                        }

                        if (!DeviceIoControl(volumeHandle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0,
                            IntPtr.Zero, 0, out _, IntPtr.Zero))
                        {
                            int error = Marshal.GetLastWin32Error();
                            DeviceIoControl(volumeHandle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                            volumeHandle.Dispose();
                            return FailAndRelease($"Não foi possível desmontar o volume {volumeName} (erro {error}). Nenhum setor foi escrito.");
                        }

                        locked.Add(volumeHandle);
                    }

                    name.Clear();
                    more = FindNextVolume(findHandle, name, (uint)name.Capacity);
                    if (!more && Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
                    {
                        int error = Marshal.GetLastWin32Error();
                        return FailAndRelease($"A enumeração de volumes falhou (erro {error}).");
                    }
                }

                FindVolumeClose(findHandle);
                findHandle = IntPtr.Zero;
                return (true, "", locked);

                (bool Success, string Message, List<SafeFileHandle> Handles) FailAndRelease(string message)
                {
                    ReleaseLockedVolumes(locked);
                    return (false, message, new List<SafeFileHandle>());
                }
            }
            catch (Exception ex)
            {
                ReleaseLockedVolumes(locked);
                return (false, $"Falha ao bloquear/desmontar volumes: {ex.Message}", new List<SafeFileHandle>());
            }
            finally
            {
                if (findHandle != IntPtr.Zero && findHandle != new IntPtr(-1))
                    FindVolumeClose(findHandle);
            }
        }

        private static void ReleaseLockedVolumes(List<SafeFileHandle> handles)
        {
            foreach (var handle in handles)
            {
                try
                {
                    if (!handle.IsInvalid && !handle.IsClosed)
                        DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }
                catch { }
                finally { handle.Dispose(); }
            }
            handles.Clear();
        }

        /// <summary>
        /// Shared DD data path. Kept separate from physical-disk discovery/locking so the
        /// exact write + flush + read-back pipeline can be exercised against a disposable
        /// file-backed stream without weakening the production USB/system-disk guards.
        /// Both streams must be seekable; destination must support read and write.
        /// </summary>
        internal static async Task<(bool Success, string Message)> WriteAndVerifyImageStreamsAsync(
            Stream source, Stream destination, long totalBytes,
            IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default, long destinationOffset = 0)
        {
            if (source == null || destination == null || !source.CanRead || !source.CanSeek ||
                !destination.CanRead || !destination.CanWrite || !destination.CanSeek)
                return (false, "Os streams de teste/gravação precisam permitir leitura, escrita e posicionamento.");
            if (totalBytes <= 0 || destinationOffset < 0 || source.Length - source.Position < totalBytes ||
                (destinationOffset > 0 && (destinationOffset > long.MaxValue - totalBytes || destination.Length < destinationOffset + totalBytes)))
                return (false, "A imagem de origem não contém a quantidade de bytes solicitada.");

            const int bufferSize = 4 * 1024 * 1024;
            long sourceStart = source.Position;
            long bytesWritten = 0;
            byte[] buffer = new byte[bufferSize];
            destination.Position = destinationOffset;

            while (bytesWritten < totalBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int wanted = (int)Math.Min(buffer.Length, totalBytes - bytesWritten);
                int read = await source.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                bytesWritten += read;
                progress?.Report((5.0 + bytesWritten * 82.0 / totalBytes,
                    $"Escrevendo setores... {bytesWritten / 1048576:N0} MB"));
            }

            if (bytesWritten != totalBytes)
                return (false, $"Gravação incompleta: {bytesWritten:N0} de {totalBytes:N0} bytes escritos.");

            progress?.Report((88.0, "Sincronizando disco..."));
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            source.Position = sourceStart;
            destination.Position = destinationOffset;

            progress?.Report((90.0, "Verificando os dados gravados no dispositivo..."));
            long verifiedBytes = 0;
            byte[] sourceBuffer = new byte[bufferSize];
            byte[] destinationBuffer = new byte[bufferSize];
            while (verifiedBytes < totalBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int wanted = (int)Math.Min(bufferSize, totalBytes - verifiedBytes);
                int sourceRead = await source.ReadAsync(sourceBuffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                int destinationRead = await destination.ReadAsync(destinationBuffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (sourceRead != wanted || destinationRead != wanted ||
                    !sourceBuffer.AsSpan(0, wanted).SequenceEqual(destinationBuffer.AsSpan(0, wanted)))
                    return (false, $"Falha na verificação de leitura após {verifiedBytes:N0} bytes. A mídia pode estar defeituosa ou a gravação foi alterada.");

                verifiedBytes += wanted;
                progress?.Report((90.0 + verifiedBytes * 9.0 / totalBytes,
                    $"Verificando dispositivo... {verifiedBytes / 1048576:N0} MB"));
            }

            return (true, $"{bytesWritten:N0} bytes escritos e verificados byte a byte.");
        }

        public static async Task<(bool Success, string Message)> WriteImageDD(string isoPath,
            string driveLetter, IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(isoPath))
                return (false, "Arquivo ISO não encontrado.");

            string systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', ':') ?? "";
            string requestedDrive = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/');
            if (requestedDrive.Equals(systemDrive, StringComparison.OrdinalIgnoreCase))
                return (false, "Gravação DD bloqueada: a unidade do Windows em execução não pode ser sobrescrita.");
            if (requestedDrive.Length != 1 || requestedDrive[0] is < 'A' or > 'Z')
                return (false, "Letra de unidade inválida para identificar o disco físico.");

            int diskNumber = GetPhysicalDiskNumber(requestedDrive + ":");
            if (diskNumber < 0)
                return (false, "Não foi possível identificar o disco físico de destino.");
            return await WriteImageDD(isoPath, (uint)diskNumber, progress, cancellationToken);
        }

        public static async Task<(bool Success, string Message)> WriteImageDD(string isoPath,
            uint diskNumber, IProgress<(double Percent, string Status)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(isoPath))
                return (false, "Arquivo de imagem não encontrado.");

            long totalBytes = new FileInfo(isoPath).Length;
            var target = ValidateRawImageTarget(isoPath, diskNumber, totalBytes);
            if (!target.Success)
                return (false, target.Message);

            progress?.Report((5.0, "Preparando para escrita RAW (DD mode)..."));

            string physicalPath = $@"\\.\PhysicalDrive{diskNumber}";
            List<SafeFileHandle> lockedVolumes = new();

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((7.0, "Bloqueando e desmontando volumes do dispositivo..."));
                var lockResult = LockAndDismountDiskVolumes(diskNumber);
                if (!lockResult.Success)
                    return (false, lockResult.Message);
                lockedVolumes = lockResult.Handles;

                // Reopen and interrogate the exact physical device handle immediately
                // before writing. This catches disk-number reuse/removal between the UI
                // selection and the destructive operation.
                using var identityHandle = NativeDiskIo.OpenDisk(diskNumber, write: true);
                if (identityHandle.IsInvalid ||
                    !NativeDiskIo.GetDeviceNumber(identityHandle, out var deviceNumber) || deviceNumber.DeviceNumber != diskNumber ||
                    !NativeDiskIo.GetStorageProperties(identityHandle, out var model, out var serial, out var bus) ||
                    !bus.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                    !NativeDiskIo.GetDiskSize(identityHandle, out long currentSize) || currentSize <= 0 ||
                    (ulong)currentSize != target.Disk!.Size ||
                    (!string.IsNullOrWhiteSpace(target.Disk.SerialNumber) && !string.IsNullOrWhiteSpace(serial) &&
                     !target.Disk.SerialNumber.Equals(serial, StringComparison.OrdinalIgnoreCase)))
                    return (false, "A identidade física do dispositivo mudou ou não pôde ser confirmada após bloquear os volumes. Nenhum setor foi escrito.");

                using (var isoStream = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan))
                using (var diskStream = new FileStream(physicalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 4 * 1024 * 1024, FileOptions.WriteThrough))
                {
                    var transfer = await WriteAndVerifyImageStreamsAsync(
                        isoStream, diskStream, totalBytes, progress, cancellationToken).ConfigureAwait(false);
                    if (!transfer.Success)
                        return transfer;
                    diskStream.Flush(true);
                }

                ReleaseLockedVolumes(lockedVolumes);
                bool layoutRefreshed = DeviceIoControl(identityHandle, IOCTL_DISK_UPDATE_PROPERTIES,
                    IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                progress?.Report((100.0, "Gravação DD concluída e verificada."));
                string refreshNote = layoutRefreshed
                    ? " O Windows atualizou o layout do disco."
                    : " O Windows não confirmou a atualização do layout; se o volume não aparecer, ejete e reconecte o dispositivo.";
                return (true, $"Imagem escrita e verificada em modo DD. {totalBytes / 1048576:N0} MB no disco {diskNumber} ({target.Disk!.Size:N0} bytes).{refreshNote}");

            }
            catch (OperationCanceledException)
            {
                return (false, "Gravação DD cancelada. O dispositivo pode conter uma imagem parcial; grave novamente a imagem completa antes de utilizá-lo.");
            }
            catch (UnauthorizedAccessException)
            {
                return (false, "Acesso negado ao disco físico. Execute como Administrador.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro na escrita DD: {ex.Message}");
            }
            finally
            {
                ReleaseLockedVolumes(lockedVolumes);
            }
        }

        public static async Task<(bool Success, string Message)> WriteIsoRaw(string isoPath,
            string driveLetter, BootableMediaOptions? options = null,
            IProgress<(double Percent, string Status)>? progress = null)
        {
            options ??= new BootableMediaOptions();

            if (!File.Exists(isoPath))
                return (false, "ISO não encontrada.");

            string letter = (driveLetter ?? "").Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
            if (letter.Length != 1 || letter[0] is < 'A' or > 'Z')
                return (false, "Letra de unidade inválida.");
            if (letter.Equals(Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', ':'), StringComparison.OrdinalIgnoreCase))
                return (false, "A unidade do Windows em execução não pode ser sobrescrita.");

            int diskNumber = GetPhysicalDiskNumber(letter + ":");
            if (diskNumber < 0)
                return (false, "Não foi possível identificar o disco físico de destino.");
            var targetDisk = PartitionManager.GetAllDisks().FirstOrDefault(d => d.Index == (uint)diskNumber);
            if (targetDisk == null || targetDisk.IsSystemDisk || targetDisk.IsBootDisk ||
                !targetDisk.Interface.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                !targetDisk.Partitions.Any(p => string.Equals(p.DriveLetter?.TrimEnd('\\'), letter + ":", StringComparison.OrdinalIgnoreCase)))
                return (false, "O destino não foi validado como volume de um disco USB removível e não protegido.");

            // Evita apagar a própria ISO, inclusive quando a origem está em um volume
            // montado dentro de uma pasta de outro volume.
            var sourceDisks = GetDiskNumbersForPath(isoPath);
            if (!sourceDisks.Success)
                return (false, sourceDisks.Message + " A formatação foi cancelada por segurança.");
            if (sourceDisks.DiskNumbers.Contains((uint)diskNumber))
                return (false, "A ISO está armazenada no próprio dispositivo que seria apagado. Mova-a para outro disco.");

            progress?.Report((5.0, "Montando ISO para validar compatibilidade antes de formatar..."));
            string mountPoint = await WinbootManager.MountIso(isoPath);
            if (string.IsNullOrEmpty(mountPoint))
                return (false, "Falha ao montar a ISO.");

            try
            {
                string fileSystem = (options.FileSystem ?? "FAT32").Trim().ToUpperInvariant();
                string targetSystem = (options.TargetSystem ?? "BIOS ou UEFI").Trim();
                if (targetSystem is not ("BIOS ou UEFI" or "Apenas UEFI"))
                    return (false, "Sistema alvo inválido.");
                bool uefiOnly = targetSystem == "Apenas UEFI";
                if (options.UseGPT && !uefiOnly)
                    return (false, "O esquema GPT deste criador é somente UEFI. Selecione 'Apenas UEFI' ou use MBR para compatibilidade BIOS/UEFI.");

                string isoSources = Path.Combine(mountPoint, "sources");
                bool isWindowsIso = File.Exists(Path.Combine(isoSources, "boot.wim")) ||
                    File.Exists(Path.Combine(isoSources, "install.wim")) ||
                    File.Exists(Path.Combine(isoSources, "install.esd"));
                if (fileSystem is not ("FAT32" or "NTFS"))
                    return (false, "Para criar mídia inicializável, use FAT32 ou NTFS. FAT/exFAT não são aceitos neste fluxo de boot.");

                long contentBytes = 0;
                foreach (string file in Directory.EnumerateFiles(mountPoint, "*", SearchOption.AllDirectories))
                    contentBytes = checked(contentBytes + new FileInfo(file).Length);
                ulong usableBytes = targetDisk.Size;
                if (fileSystem == "NTFS")
                {
                    if (targetDisk.Size / 1048576UL < 4)
                        return (false, "O dispositivo é pequeno demais para NTFS + UEFI:NTFS.");
                    usableBytes = (targetDisk.Size / 1048576UL - 3) * 1048576UL;
                    var sourceBoot = DetectBootFiles(mountPoint);
                    if (!sourceBoot.Uefi)
                        return (false, "NTFS com UEFI:NTFS exige um carregador UEFI válido dentro da ISO.");
                }
                if ((ulong)contentBytes > usableBytes)
                    return (false, $"O conteúdo da ISO ({contentBytes:N0} bytes) é maior que a capacidade utilizável da partição ({usableBytes:N0} bytes).");

                var compatibility = CheckFat32IsoCompatibility(mountPoint, fileSystem);
                if (!compatibility.Success)
                    return (false, compatibility.Message);

                progress?.Report((10.0, "Formatando o dispositivo USB..."));
                var formatResult = fileSystem == "NTFS"
                    ? await FormatDriveWithUefiNtfs(letter, options, (uint)diskNumber, targetDisk.Size,
                        targetDisk.Model, targetDisk.SerialNumber, progress, CancellationToken.None)
                    : await FormatDrive(letter, options);
                if (!formatResult.Success)
                    return formatResult;

                progress?.Report((20.0, "Copiando arquivos da ISO..."));

                string excludeInstallWim = compatibility.SplitInstallWim ? " /XF install.wim" : "";
                var (exitCode, _, error) = await Task.Run(() =>
                    ProcessRunner.Run("robocopy", $@"""{mountPoint}"" ""{letter}:\"" /E /NJH /NFL /NDL /NP{excludeInstallWim}", 600000));

                if (exitCode < 0 || exitCode >= 8)
                    return (false, $"Falha ao copiar: {error}");

                if (compatibility.SplitInstallWim)
                {
                    var split = await SplitInstallWimAsync(mountPoint, letter + ":\\", progress);
                    if (!split.Success) return split;
                    progress?.Report((84.0, split.Message));
                }

                progress?.Report((60.0, "Aplicando boot sector..."));

                if (!options.UseGPT && !uefiOnly)
                {
                    var bootsect = await RunBootsectIfAvailable($"/nt60 {letter}: /force /mbr");
                    if (!bootsect.Success) return (false, bootsect.Message);
                }

                var bootFiles = DetectBootFiles(letter + ":\\");
                if (!bootFiles.Uefi && !bootFiles.Bios)
                    return (false, "Os arquivos de boot BIOS/UEFI esperados não foram encontrados na ISO copiada.");
                if (uefiOnly && !bootFiles.Uefi)
                    return (false, "A ISO não contém carregador UEFI, mas o sistema alvo foi definido como Apenas UEFI.");
                bool windowsUefi = bootFiles.Uefi && File.Exists(Path.Combine(letter + ":\\", "EFI", "Microsoft", "Boot", "BCD"));
                if (isWindowsIso && (uefiOnly ? !windowsUefi : (!windowsUefi && !bootFiles.Bios)))
                    return (false, "A ISO Windows copiada não contém uma estrutura de boot UEFI/BIOS válida para o esquema selecionado.");
                if (!isWindowsIso && options.UseGPT && !bootFiles.Uefi)
                    return (false, "A mídia selecionada não contém carregador UEFI, necessário para o modo GPT.");
                if (!options.UseGPT && !uefiOnly && bootFiles.Bios && FindBootsectPath() == null)
                    return (false, "A ISO contém boot BIOS, mas bootsect.exe não está disponível para gravar o setor de boot. Instale o Windows ADK ou escolha mídia UEFI.");

                if (compatibility.SplitInstallWim && File.Exists(Path.Combine(letter + ":\\", "sources", "install.wim")))
                    return (false, "A mídia FAT32 ainda contém install.wim, que excede o limite de arquivo. A criação não foi validada.");

                progress?.Report((90.0, "Finalizando..."));
            }
            finally
            {
                await WinbootManager.DismountIso(isoPath);
            }

            progress?.Report((100.0, "Concluído!"));
            return (true, $"Drive {letter}: criado com sucesso a partir da ISO.");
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
            return await WriteIsoRaw(isoPath, driveLetter, options, progress);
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
