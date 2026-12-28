// RustParity - prova que a mudanca no rust_native.dll (cache de padroes +
// guard de panic + comparacao Unicode) NAO quebrou nada, e que a
// divergencia Rust-vs-C# na Confidence foi eliminada.
//
// Compara o DLL NOVO com o DLL ANTIGO (backup) nos mesmos casos:
//   1) Confidence: o FFI tem de devolver a MESMA pontuacao que o C#
//      (OrdinalIgnoreCase) daria - inclusive em NOMES COM ACENTO, onde o
//      codigo antigo (eq_ignore_ascii_case + fatiamento por byte) errava.
//   2) reg_scan_ffi: os mesmos nomes de chave para os mesmos alvos.
//   3) mft_scan_ffi: a mesma contagem de entradas (a logica do mft.rs nao
//      mudou - so o wrapper de panic).
//   4) Seguranca: export chamado com ponteiro NULL / buffer pequeno nao
//      pode derrubar o processo (com panic=abort, um panic MATAVA o app).
//
// Os dois DLLs nao podem ser carregados no mesmo processo (mesmo nome de
// arquivo). Por isso o harness roda em DOIS modos: "old" e "new", cada um
// com seu DLL ao lado, e o runner compara os dumps.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class Program
{
    const string RustDll = "rust_native.dll";
    const uint IoctlDiskUpdateProperties = 0x00070140;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode,
        IntPtr inputBuffer, uint inputSize, IntPtr outputBuffer, uint outputSize,
        out uint bytesReturned, IntPtr overlapped);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int confidence_generate_ffi(string displayName, string folderName);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int regex_match_ffi(string text, string pattern);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int regex_capture_ffi(string text, string pattern,
        [MarshalAs(UnmanagedType.Bool)] bool caseInsensitive, char[] outBuf, int outCapacity);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int glob_match_ffi(string pattern, string path);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int reg_scan_ffi(string root, string display, string install, string excl, int mode, IntPtr outBuf, int outCap);

    [DllImport(RustDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int probe_boundary_ffi(string a, string b);

    // Casos de paridade da Confidence. O esperado e calculado com a MESMA
    // semantica do C# (StringComparison.OrdinalIgnoreCase).
    static readonly (string disp, string folder)[] CasosConfianca =
    {
        ("7-Zip", "7-Zip"),                       // exato
        ("Adobe AIR", "Adobe AIR"),               // exato
        ("Foo Launcher", "Foo"),                  // prefixo
        ("Foo", "Foo Launcher"),                  // prefixo inverso
        ("Display Driver Uninstaller", "Microsoft ME Display"), // NAO deve casar (falso positivo conhecido)
        ("Café Editor", "Café Editor"),           // exato COM ACENTO
        ("café editor", "CAFÉ EDITOR"),           // exato com acento + caixa
        ("Café Editor", "Café"),                  // prefixo com acento
        ("Café Editor", "Café Editor"),           // prefixo multi-byte
        ("Ünicorn Tool", "Ünicorn Tool"),         // exato com U-diaerese
        ("Ünicorn Tool", "Ünicorn"),              // prefixo multi-byte
        ("Österreich", "Österreich"),             // exato com O-diaerese
    };

    // Replica da ORDEM exata do C# (Confidence.Generate, DeepUninstaller.cs):
    //   1) igualdade OrdinalIgnoreCase  -> 100
    //   2) nome da pasta < 4 chars (fora match exato) -> 0
    //   3) display comeca com folder   -> 90
    //   4) folder comeca com display   -> 85
    //   5) fora dos 3 ramos diretos: a heuristica fuzzy decide -> -1
    // A ordem importa: o Rust antigo (ASCII-only) devolvia 70 onde o C#
    // devolvia 100 em nome com acento - divergencia REAL de resultado.
    static int EsperadoCSharp(string disp, string folder)
    {
        if (string.IsNullOrEmpty(disp) || string.IsNullOrEmpty(folder)) return 0;
        if (disp.Equals(folder, StringComparison.OrdinalIgnoreCase)) return 100;
        string folderTrimmed = folder.Trim().Trim('.', ' ');
        if (folderTrimmed.Length < 4) return 0;
        if (disp.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return 90;
        if (folder.StartsWith(disp, StringComparison.OrdinalIgnoreCase)) return 85;
        return -1;
    }

    static int RunBootMediaSafetyProbe()
    {
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        string probeImage = Path.Combine(Path.GetTempPath(), "kitlugia-dd-guard-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            File.WriteAllBytes(probeImage, new byte[] { 0x4B, 0x4C, 0x44, 0x44 });
            var result = KitLugia.Core.BootableMediaManager.WriteImageDD(probeImage, systemDrive).GetAwaiter().GetResult();
            bool blocked = !result.Success && result.Message.Contains("Windows", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"dd_system_disk_guard\t{(blocked ? "OK" : "FAIL")}\t{result.Message}");

            var pathMethod = typeof(KitLugia.Core.BootableMediaManager).GetMethod("GetDiskNumbersForPath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            object pathResult = pathMethod?.Invoke(null, new object[] { Environment.SystemDirectory });
            var pathType = pathResult?.GetType();
            bool pathResolved = (bool)(pathType?.GetField("Success")?.GetValue(pathResult) ?? pathType?.GetField("Item1")?.GetValue(pathResult) ?? false);
            object pathDisks = pathType?.GetField("DiskNumbers")?.GetValue(pathResult) ?? pathType?.GetField("Item3")?.GetValue(pathResult);
            var systemDisk = KitLugia.Core.PartitionManager.GetAllDisks().FirstOrDefault(d => d.IsSystemDisk);
            bool sourcePathMapped = pathResolved && systemDisk != null && pathDisks is HashSet<uint> ids && ids.Contains(systemDisk.Index);
            Console.WriteLine($"source_path_volume_resolution\t{(sourcePathMapped ? "OK" : "FAIL")}");
            return blocked && sourcePathMapped ? 0 : 1;
        }
        finally
        {
            try { File.Delete(probeImage); } catch { }
        }
    }

    static int RunBootMediaEnumerationProbe()
    {
        var disks = KitLugia.Core.BootableMediaManager.GetUsbPhysicalDisks();
        Console.WriteLine($"usb_physical_disks\t{disks.Count}");
        foreach (var disk in disks)
            Console.WriteLine($"disk={disk.DiskNumber}\tbus={disk.BusType}\tletter={(string.IsNullOrWhiteSpace(disk.DriveLetter) ? "(none)" : disk.DriveLetter)}\tsize={disk.Size}\tprotected={disk.IsProtected}\tmodel={disk.Model}");
        bool onlyUsb = disks.All(d => d.BusType.Equals("USB", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"usb_enumeration_bus_filter\t{(onlyUsb ? "OK" : "FAIL")}");
        return onlyUsb ? 0 : 1;
    }

    static int RunBootMediaVolumeLockProbe(uint diskNumber)
    {
        var managerType = typeof(KitLugia.Core.BootableMediaManager);
        var lockMethod = managerType.GetMethod("LockAndDismountDiskVolumes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var releaseMethod = managerType.GetMethod("ReleaseLockedVolumes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        if (lockMethod == null || releaseMethod == null)
        {
            Console.WriteLine("volume_lock_probe\tFAIL\tprivate test hooks not found");
            return 1;
        }

        object result = lockMethod.Invoke(null, new object[] { diskNumber })!;
        var resultType = result.GetType();
        bool success = (bool)(resultType.GetField("Success")?.GetValue(result) ?? resultType.GetField("Item1")?.GetValue(result) ?? false);
        string message = (resultType.GetField("Message")?.GetValue(result) ?? resultType.GetField("Item2")?.GetValue(result)) as string ?? "";
        object handles = resultType.GetField("Handles")?.GetValue(result) ?? resultType.GetField("Item3")?.GetValue(result);
        try
        {
            Console.WriteLine($"volume_lock_probe\t{(success ? "OK" : "FAIL")}\tdisk={diskNumber}\t{message}");
            return success ? 0 : 1;
        }
        finally
        {
            if (handles != null) releaseMethod.Invoke(null, new[] { handles });
        }
    }

    static int RunBootMediaDdStreamProbe(string imagePath)
    {
        if (!File.Exists(imagePath))
        {
            Console.WriteLine($"dd_stream_probe\tFAIL\timage not found: {imagePath}");
            return 1;
        }

        string targetPath = Path.Combine(Path.GetTempPath(), "kitlugia-dd-stream-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            var method = typeof(KitLugia.Core.BootableMediaManager).GetMethod(
                "WriteAndVerifyImageStreamsAsync", BindingFlags.NonPublic | BindingFlags.Static);
            if (method == null)
            {
                Console.WriteLine("dd_stream_probe\tFAIL\tstream pipeline hook not found");
                return 1;
            }

            long size = new FileInfo(imagePath).Length;
            object result;
            using (var source = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                4 * 1024 * 1024, FileOptions.SequentialScan))
            using (var target = new FileStream(targetPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4 * 1024 * 1024, FileOptions.SequentialScan))
            {
                var task = (Task)method.Invoke(null, new object[] { source, target, size, null, CancellationToken.None, 0L })!;
                task.GetAwaiter().GetResult();
                result = task.GetType().GetProperty("Result")!.GetValue(task)!;
            }

            var resultType = result.GetType();
            bool success = (bool)(resultType.GetField("Success") ?? resultType.GetField("Item1"))!.GetValue(result)!;
            string message = (string)(resultType.GetField("Message") ?? resultType.GetField("Item2"))!.GetValue(result)!;
            bool exactLength = new FileInfo(targetPath).Length == size;
            Console.WriteLine($"dd_stream_probe\t{(success && exactLength ? "OK" : "FAIL")}\t{message}");
            Console.WriteLine($"dd_stream_target\t{targetPath}\tbytes={new FileInfo(targetPath).Length}\tlength_match={exactLength}");
            return success && exactLength ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"dd_stream_probe\tFAIL\t{ex.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
        }
    }

    static (int ExitCode, string Output, string Error) RunProbeProcess(string fileName, string arguments, int timeoutMs = 60000)
    {
        using var process = new System.Diagnostics.Process();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(true); } catch { }
            return (-1, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    static int RunBootMediaPhysicalVhdProbe(string imagePath)
    {
        string fullImage = Path.GetFullPath(imagePath);
        if (!File.Exists(fullImage))
        {
            Console.WriteLine($"physical_vhd_probe\tFAIL\timage not found: {fullImage}");
            return 1;
        }

        long imageBytes = new FileInfo(fullImage).Length;
        int maximumMiB = checked((int)Math.Ceiling(imageBytes / 1048576d) + 128);
        string vhdPath = Path.Combine(Path.GetTempPath(), "kitlugia-physical-test-" + Guid.NewGuid().ToString("N") + ".vhdx");
        string diskpartPath = Path.Combine(Path.GetTempPath(), "kitlugia-diskpart-" + Guid.NewGuid().ToString("N") + ".txt");
        List<SafeFileHandle> lockedVolumes = new();
        bool success = false;

        try
        {
            // The only destructive target in this probe is a brand-new VHDX created below.
            string diskpartScript = string.Join(Environment.NewLine, new[]
            {
                $"create vdisk file=\"{vhdPath}\" maximum={maximumMiB} type=expandable",
                $"select vdisk file=\"{vhdPath}\"",
                "attach vdisk",
                "create partition primary",
                "format fs=ntfs quick label=KLDDTEST",
                "assign",
                "exit"
            });
            File.WriteAllText(diskpartPath, diskpartScript, Encoding.ASCII);
            var diskpart = RunProbeProcess("diskpart.exe", $"/s \"{diskpartPath}\"", 120000);
            Console.WriteLine($"physical_vhd_diskpart\t{(diskpart.ExitCode == 0 ? "OK" : "FAIL")}\texit={diskpart.ExitCode}");
            if (diskpart.ExitCode != 0)
            {
                Console.WriteLine(diskpart.Error + diskpart.Output);
                return 1;
            }

            string escapedVhd = vhdPath.Replace("'", "''");
            string queryScript = $"$d = Get-DiskImage -ImagePath '{escapedVhd}' | Get-Disk; if ($null -eq $d) {{ exit 3 }}; '{{0}}|{{1}}|{{2}}|{{3}}|{{4}}' -f $d.Number,$d.BusType,$d.Size,$d.IsBoot,$d.IsSystem";
            var query = RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{queryScript}\"");
            string row = query.Output.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            string[] fields = row.Split('|');
            if (query.ExitCode != 0 || fields.Length != 5 ||
                !uint.TryParse(fields[0], out uint diskNumber) ||
                !fields[1].Equals("File Backed Virtual", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(fields[2], out long diskBytes) || diskBytes <= imageBytes ||
                !bool.TryParse(fields[3], out bool isBoot) || isBoot ||
                !bool.TryParse(fields[4], out bool isSystem) || isSystem)
            {
                Console.WriteLine($"physical_vhd_identity\tFAIL\t{query.Error}{query.Output}");
                return 1;
            }
            Console.WriteLine($"physical_vhd_identity\tOK\tdisk={diskNumber}\tbus={fields[1]}\tbytes={diskBytes}");

            var pathMethod = typeof(KitLugia.Core.BootableMediaManager).GetMethod("GetDiskNumbersForPath", BindingFlags.NonPublic | BindingFlags.Static);
            object pathResult = pathMethod?.Invoke(null, new object[] { fullImage });
            var pathType = pathResult?.GetType();
            bool sourceResolved = (bool)(pathType?.GetField("Success")?.GetValue(pathResult) ?? pathType?.GetField("Item1")?.GetValue(pathResult) ?? false);
            object sourceDiskObject = pathType?.GetField("DiskNumbers")?.GetValue(pathResult) ?? pathType?.GetField("Item3")?.GetValue(pathResult);
            if (!sourceResolved || sourceDiskObject is not IEnumerable<uint> sourceDisks || sourceDisks.Contains(diskNumber))
            {
                Console.WriteLine("physical_vhd_source_isolation\tFAIL\timage source disk could not be resolved or overlaps target");
                return 1;
            }
            Console.WriteLine("physical_vhd_source_isolation\tOK");

            var managerType = typeof(KitLugia.Core.BootableMediaManager);
            var lockMethod = managerType.GetMethod("LockAndDismountDiskVolumes", BindingFlags.NonPublic | BindingFlags.Static);
            var releaseMethod = managerType.GetMethod("ReleaseLockedVolumes", BindingFlags.NonPublic | BindingFlags.Static);
            object lockResult = lockMethod?.Invoke(null, new object[] { diskNumber });
            var lockType = lockResult?.GetType();
            bool lockOk = (bool)(lockType?.GetField("Success")?.GetValue(lockResult) ?? lockType?.GetField("Item1")?.GetValue(lockResult) ?? false);
            string lockMessage = (lockType?.GetField("Message")?.GetValue(lockResult) ?? lockType?.GetField("Item2")?.GetValue(lockResult)) as string ?? "";
            object handleList = lockType?.GetField("Handles")?.GetValue(lockResult) ?? lockType?.GetField("Item3")?.GetValue(lockResult);
            if (!lockOk || releaseMethod == null || handleList is not List<SafeFileHandle> handles)
            {
                Console.WriteLine($"physical_vhd_volume_lock\tFAIL\t{lockMessage}");
                return 1;
            }
            lockedVolumes = handles;
            Console.WriteLine("physical_vhd_volume_lock\tOK");

            var nativeType = typeof(KitLugia.Core.PartitionManager).Assembly.GetType("KitLugia.Core.NativeDiskIo");
            var openMethod = nativeType?.GetMethod("OpenDisk", BindingFlags.NonPublic | BindingFlags.Static);
            var deviceNumberMethod = nativeType?.GetMethod("GetDeviceNumber", BindingFlags.NonPublic | BindingFlags.Static);
            var storageMethod = nativeType?.GetMethod("GetStorageProperties", BindingFlags.NonPublic | BindingFlags.Static);
            var sizeMethod = nativeType?.GetMethod("GetDiskSize", BindingFlags.NonPublic | BindingFlags.Static);
            using var identityHandle = openMethod?.Invoke(null, new object[] { diskNumber, true }) as SafeFileHandle;
            if (identityHandle == null || identityHandle.IsInvalid)
            {
                Console.WriteLine("physical_vhd_native_open\tFAIL\tNativeDiskIo.OpenDisk could not open target");
                return 1;
            }

            object[] deviceArgs = { identityHandle, null };
            object[] storageArgs = { identityHandle, null, null, null };
            object[] sizeArgs = { identityHandle, 0L };
            bool deviceOk = (bool)(deviceNumberMethod?.Invoke(null, deviceArgs) ?? false);
            bool storageOk = (bool)(storageMethod?.Invoke(null, storageArgs) ?? false);
            bool sizeOk = (bool)(sizeMethod?.Invoke(null, sizeArgs) ?? false);
            uint nativeNumber = (uint)(deviceArgs[1]?.GetType().GetField("DeviceNumber")?.GetValue(deviceArgs[1]) ?? uint.MaxValue);
            string nativeBus = storageArgs[3] as string ?? "";
            long nativeSize = sizeArgs[1] is long n ? n : 0;
            if (!deviceOk || nativeNumber != diskNumber || !storageOk ||
                !nativeBus.Equals("File Backed", StringComparison.OrdinalIgnoreCase) ||
                !sizeOk || nativeSize != diskBytes)
            {
                Console.WriteLine($"physical_vhd_native_identity\tFAIL\tdisk={nativeNumber}\tbus={nativeBus}\tsize={nativeSize}");
                return 1;
            }
            Console.WriteLine("physical_vhd_native_open\tOK\tnumber/bus/size confirmed via NativeDiskIo");

            string physicalPath = $@"\\.\PhysicalDrive{diskNumber}";
            object transferResult;
            var transferMethod = managerType.GetMethod("WriteAndVerifyImageStreamsAsync", BindingFlags.NonPublic | BindingFlags.Static);
            if (transferMethod == null)
            {
                Console.WriteLine("physical_vhd_stream_pipeline\tFAIL\tshared stream method not found");
                return 1;
            }
            using (var source = new FileStream(fullImage, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan))
            using (var destination = new FileStream(physicalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 4 * 1024 * 1024, FileOptions.WriteThrough))
            {
                var task = (Task)transferMethod.Invoke(null, new object[] { source, destination, imageBytes, null, CancellationToken.None, 0L })!;
                task.GetAwaiter().GetResult();
                transferResult = task.GetType().GetProperty("Result")!.GetValue(task)!;
                destination.Flush(true);
            }
            var transferType = transferResult.GetType();
            bool transferOk = (bool)(transferType.GetField("Success") ?? transferType.GetField("Item1"))!.GetValue(transferResult)!;
            string transferMessage = (string)(transferType.GetField("Message") ?? transferType.GetField("Item2"))!.GetValue(transferResult)!;
            Console.WriteLine($"physical_vhd_write_readback\t{(transferOk ? "OK" : "FAIL")}\t{transferMessage}");
            if (!transferOk) return 1;

            releaseMethod.Invoke(null, new object[] { lockedVolumes });
            lockedVolumes = new List<SafeFileHandle>();
            bool refreshed = DeviceIoControl(identityHandle, IoctlDiskUpdateProperties, IntPtr.Zero, 0,
                IntPtr.Zero, 0, out _, IntPtr.Zero);
            Console.WriteLine($"physical_vhd_update_properties\t{(refreshed ? "OK" : "WARN")}\tIOCTL_DISK_UPDATE_PROPERTIES");
            success = true;
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"physical_vhd_probe\tFAIL\t{ex.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            if (lockedVolumes.Count > 0)
            {
                try
                {
                    var release = typeof(KitLugia.Core.BootableMediaManager).GetMethod("ReleaseLockedVolumes", BindingFlags.NonPublic | BindingFlags.Static);
                    release?.Invoke(null, new object[] { lockedVolumes });
                }
                catch { }
            }
            try { if (File.Exists(diskpartPath)) File.Delete(diskpartPath); } catch { }
            if (File.Exists(vhdPath))
            {
                string escapedVhd = vhdPath.Replace("'", "''");
                RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"Dismount-DiskImage -ImagePath '{escapedVhd}' -ErrorAction SilentlyContinue\"");
                var status = RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"(Get-DiskImage -ImagePath '{escapedVhd}' -ErrorAction SilentlyContinue).Attached\"");
                bool stillAttached = status.Output.Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
                if (!stillAttached)
                {
                    try { File.Delete(vhdPath); } catch (Exception ex) { Console.WriteLine($"physical_vhd_cleanup\tWARN\t{ex.Message}"); }
                }
                else
                {
                    Console.WriteLine($"physical_vhd_cleanup\tWARN\tVHDX remains attached; manual cleanup required: {vhdPath}");
                }
            }
            if (!success)
                Console.WriteLine("physical_vhd_probe_cleanup\tcompleted\tno physical disk is targeted by this harness");
        }
    }

    static int RunWinpeBuilderPreflightProbe()
    {
        string root = Path.Combine(Path.GetTempPath(), "kitlugia-winpe-builder-probe-" + Guid.NewGuid().ToString("N"));
        string media = Path.Combine(root, "media");
        string output = Path.Combine(root, "should-not-exist.iso");
        try
        {
            Directory.CreateDirectory(Path.Combine(media, "sources"));
            File.WriteAllBytes(Path.Combine(media, "sources", "boot.wim"), new byte[] { 0x4D, 0x53, 0x57, 0x49 });
            var result = KitLugia.Core.WinpeBuilder.BuildIsoNoAdk(media, output).GetAwaiter().GetResult();
            bool refusedUnsafeMedia = !result.ok &&
                result.log.Contains("etfsboot.com e efisys.bin", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(output);
            Console.WriteLine($"winpe_builder_missing_boot_sectors\t{(refusedUnsafeMedia ? "OK" : "FAIL")}\t{result.log}");
            return refusedUnsafeMedia ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"winpe_builder_preflight\tFAIL\t{ex.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    static object TupleValue(object tuple, string name, int item)
        => tuple.GetType().GetField(name)?.GetValue(tuple) ?? tuple.GetType().GetField("Item" + item)?.GetValue(tuple);

    static int RunUefiNtfsVhdProbe()
    {
        string root = Path.Combine(Path.GetTempPath(), "kitlugia-uefi-ntfs-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        bool allPassed = true;
        try
        {
            var managerType = typeof(KitLugia.Core.BootableMediaManager);
            var scriptMethod = managerType.GetMethod("BuildUefiNtfsDiskPartScript", BindingFlags.NonPublic | BindingFlags.Static);
            var writeMethod = managerType.GetMethod("WriteUefiNtfsImageToDiskAsync", BindingFlags.NonPublic | BindingFlags.Static);
            var imageMethod = managerType.GetMethod("OpenUefiNtfsImage", BindingFlags.NonPublic | BindingFlags.Static);
            var queryLayoutMethod = managerType.GetMethod("QueryUefiNtfsPartitionLayout", BindingFlags.NonPublic | BindingFlags.Static);
            var nativeType = typeof(KitLugia.Core.PartitionManager).Assembly.GetType("KitLugia.Core.NativeDiskIo");
            var openNativeDisk = nativeType?.GetMethod("OpenDisk", BindingFlags.NonPublic | BindingFlags.Static);
            var getNativeLayout = nativeType?.GetMethod("GetDriveLayout", BindingFlags.NonPublic | BindingFlags.Static);
            if (scriptMethod == null || writeMethod == null || imageMethod == null || queryLayoutMethod == null || openNativeDisk == null || getNativeLayout == null)
                throw new InvalidOperationException("UEFI:NTFS test hooks not found.");

            using (var embedded = (Stream)imageMethod.Invoke(null, null)!)
            {
                if (embedded.Length != 1024 * 1024)
                    throw new InvalidDataException($"Embedded image length is {embedded.Length}, expected 1048576.");
                string embeddedHash = Convert.ToHexString(SHA256.HashData(embedded));
                string upstreamPath = Path.GetFullPath(Path.Combine("ThirdParty", "Rufus", "res", "uefi", "uefi-ntfs.img"));
                string upstreamHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(upstreamPath)));
                if (!embeddedHash.Equals(upstreamHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Embedded UEFI:NTFS image differs from the pinned Rufus submodule source.");
                Console.WriteLine($"uefi_ntfs_embedded_image\tOK\t1048576 bytes; SHA256={embeddedHash}");
            }

            foreach (bool useGpt in new[] { false, true })
            {
                string scheme = useGpt ? "GPT" : "MBR";
                string vhdPath = Path.Combine(root, "uefi-ntfs-" + scheme.ToLowerInvariant() + ".vhdx");
                string createScript = Path.Combine(root, "create-" + scheme + ".txt");
                string formatScript = Path.Combine(root, "format-" + scheme + ".txt");
                string detachScript = Path.Combine(root, "detach-" + scheme + ".txt");
                uint diskNumber = uint.MaxValue;
                char letter = '\0';
                bool attached = false;
                try
                {
                    File.WriteAllText(createScript, string.Join(Environment.NewLine, new[]
                    {
                        $"create vdisk file=\"{vhdPath}\" maximum=128 type=expandable",
                        $"select vdisk file=\"{vhdPath}\"", "attach vdisk", "exit"
                    }), Encoding.ASCII);
                    var created = RunProbeProcess("diskpart.exe", $"/s \"{createScript}\"", 120000);
                    if (created.ExitCode != 0) throw new InvalidOperationException("VHDX create/attach failed: " + created.Error + created.Output);
                    attached = true;

                    string escaped = vhdPath.Replace("'", "''");
                    string queryScript = $"$d = Get-DiskImage -ImagePath '{escaped}' | Get-Disk; if ($null -eq $d) {{ exit 3 }}; '{{0}}|{{1}}|{{2}}|{{3}}|{{4}}' -f $d.Number,$d.BusType,$d.Size,$d.IsBoot,$d.IsSystem";
                    var query = RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{queryScript}\"");
                    string row = query.Output.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                    string[] fields = row.Split('|');
                    if (query.ExitCode != 0 || fields.Length != 5 || !uint.TryParse(fields[0], out diskNumber) ||
                        !fields[1].Equals("File Backed Virtual", StringComparison.OrdinalIgnoreCase) ||
                        !long.TryParse(fields[2], out long diskBytes) || diskBytes != 128L * 1024 * 1024 ||
                        !bool.TryParse(fields[3], out bool isBoot) || isBoot ||
                        !bool.TryParse(fields[4], out bool isSystem) || isSystem)
                        throw new InvalidOperationException("VHD identity was not confirmed: " + query.Error + query.Output);
                    Console.WriteLine($"uefi_ntfs_{scheme.ToLowerInvariant()}_vhd_identity\tOK\tdisk={diskNumber}\tbytes={diskBytes}");

                    var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
                    letter = Enumerable.Range('D', 'Z' - 'D' + 1).Select(n => (char)n).FirstOrDefault(c => !used.Contains(c));
                    if (letter == '\0') throw new InvalidOperationException("No free drive letter available for VHD test.");

                    string script = (string)scriptMethod.Invoke(null, new object[]
                    {
                        diskNumber, (ulong)diskBytes, useGpt, letter.ToString(), "KLUEFI", 0u, true
                    })!;
                    File.WriteAllText(formatScript, script, Encoding.ASCII);
                    var formatted = RunProbeProcess("diskpart.exe", $"/s \"{formatScript}\"", 120000);
                    if (formatted.ExitCode != 0 || formatted.Output.Contains("DiskPart has encountered an error", StringComparison.OrdinalIgnoreCase) || formatted.Output.Contains("Virtual Disk Service error", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("DiskPart layout failed: " + formatted.Error + formatted.Output);

                    object layoutResult = queryLayoutMethod.Invoke(null, new object[] { diskNumber })!;
                    bool layoutOk = (bool)TupleValue(layoutResult, "Success", 1)!;
                    string layoutError = (string)TupleValue(layoutResult, "Message", 2)!;
                    string style = (string)TupleValue(layoutResult, "Style", 3)!;
                    long actualSize = (long)TupleValue(layoutResult, "DiskSize", 4)!;
                    if (!layoutOk || actualSize != diskBytes || !style.Equals(scheme, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Partition layout query failed: " + layoutError + $" style={style}, size={actualSize}");
                    var partitions = ((System.Collections.IEnumerable)TupleValue(layoutResult, "Partitions", 5)!).Cast<object>()
                        .OrderBy(p => (long)p.GetType().GetProperty("Offset")!.GetValue(p)!).ToList();
                    if (partitions.Count != 2)
                        throw new InvalidOperationException($"Expected 2 partitions, got {partitions.Count}; DiskPart: {formatted.Output}");
                    long mainLength = 125L * 1024 * 1024;
                    long auxOffset = 126L * 1024 * 1024;
                    long mainOffset = (long)partitions[0].GetType().GetProperty("Offset")!.GetValue(partitions[0])!;
                    long mainSize = (long)partitions[0].GetType().GetProperty("Size")!.GetValue(partitions[0])!;
                    long actualAuxOffset = (long)partitions[1].GetType().GetProperty("Offset")!.GetValue(partitions[1])!;
                    long auxSize = (long)partitions[1].GetType().GetProperty("Size")!.GetValue(partitions[1])!;
                    string mainType = (string)partitions[0].GetType().GetProperty("Type")!.GetValue(partitions[0])!;
                    string auxType = (string)partitions[1].GetType().GetProperty("Type")!.GetValue(partitions[1])!;
                    string mainGpt = (string)partitions[0].GetType().GetProperty("GptType")!.GetValue(partitions[0])!;
                    string auxGpt = (string)partitions[1].GetType().GetProperty("GptType")!.GetValue(partitions[1])!;
                    string auxMbr = (string)partitions[1].GetType().GetProperty("MbrType")!.GetValue(partitions[1])!;
                    string auxLetter = (string)partitions[1].GetType().GetProperty("DriveLetter")!.GetValue(partitions[1])!;
                    bool mainActive = (bool)partitions[0].GetType().GetProperty("IsActive")!.GetValue(partitions[0])!;
                    bool layoutValid = partitions.Count == 2 &&
                        mainOffset == 1024L * 1024 && mainSize == mainLength && actualAuxOffset == auxOffset &&
                        auxSize >= 1024L * 1024 && string.IsNullOrWhiteSpace(auxLetter) &&
                        (useGpt ? mainGpt.Equals("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase) &&
                                  auxGpt.Equals("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase)
                                : (auxMbr is "239" or "0xEF") && mainActive);
                    if (!layoutValid) throw new InvalidOperationException($"Invalid layout: count={partitions.Count}; main={mainType}/{mainGpt}; aux={auxType}/{auxGpt}; mbr={auxMbr}; letter={auxLetter}");
                    if (useGpt)
                    {
                        using var nativeHandle = openNativeDisk.Invoke(null, new object[] { diskNumber, false }) as SafeFileHandle;
                        object[] nativeArgs = { nativeHandle!, 2u, null };
                        bool nativeOk = (bool)(getNativeLayout.Invoke(null, nativeArgs) ?? false);
                        var nativePartitions = nativeOk
                            ? ((System.Collections.IEnumerable)nativeArgs[2]!).Cast<object>().Where(p => (long)p.GetType().GetField("Length")!.GetValue(p)! > 0).ToList()
                            : new List<object>();
                        bool noDriveLetterAttribute = nativePartitions.Any(p =>
                            (long)p.GetType().GetField("StartingOffset")!.GetValue(p)! == auxOffset &&
                            (ulong)p.GetType().GetField("GptAttributes")!.GetValue(p)! == 0x8000000000000000UL);
                        if (!noDriveLetterAttribute) throw new InvalidOperationException("GPT auxiliary partition lacks native NO_DRIVE_LETTER attribute.");
                    }

                    var task = (Task)writeMethod.Invoke(null, new object[]
                    {
                        diskNumber, auxOffset, 1024L * 1024, diskBytes, true, null, CancellationToken.None
                    })!;
                    task.GetAwaiter().GetResult();
                    object result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                    bool writeOk = (bool)TupleValue(result, "Success", 1)!;
                    string writeMessage = (string)TupleValue(result, "Message", 2)!;
                    if (!writeOk) throw new InvalidOperationException(writeMessage);

                    using (var disk = new FileStream($@"\\.\PhysicalDrive{diskNumber}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        disk.Position = auxOffset;
                        byte[] bootSector = new byte[512];
                        disk.ReadExactly(bootSector);
                        string volumeLabel = Encoding.ASCII.GetString(bootSector, 43, 11).TrimEnd();
                        if (volumeLabel != "RUFUS_BOOT" || bootSector[510] != 0x55 || bootSector[511] != 0xAA)
                            throw new InvalidDataException($"UEFI:NTFS FAT boot sector signature/label mismatch: label='{volumeLabel}', sig={bootSector[510]:X2}{bootSector[511]:X2}, first={BitConverter.ToString(bootSector, 0, 16)}.");
                    }

                    using (var refreshHandle = openNativeDisk.Invoke(null, new object[] { diskNumber, true }) as SafeFileHandle)
                    {
                        if (refreshHandle == null || refreshHandle.IsInvalid ||
                            !DeviceIoControl(refreshHandle, IoctlDiskUpdateProperties, IntPtr.Zero, 0,
                                IntPtr.Zero, 0, out _, IntPtr.Zero))
                            throw new InvalidOperationException("IOCTL_DISK_UPDATE_PROPERTIES failed after writing UEFI:NTFS.");
                    }
                    object finalLayout = queryLayoutMethod.Invoke(null, new object[] { diskNumber })!;
                    bool finalLayoutOk = (bool)TupleValue(finalLayout, "Success", 1)!;
                    var finalPartitions = ((System.Collections.IEnumerable)TupleValue(finalLayout, "Partitions", 5)!).Cast<object>()
                        .OrderBy(p => (long)p.GetType().GetProperty("Offset")!.GetValue(p)!).ToList();
                    string finalAuxLetter = (string)finalPartitions[1].GetType().GetProperty("DriveLetter")!.GetValue(finalPartitions[1])!;
                    if (!finalLayoutOk || !string.IsNullOrWhiteSpace(finalAuxLetter))
                        throw new InvalidOperationException($"Auxiliary partition received a drive letter after disk layout refresh: '{finalAuxLetter}'.");

                    Console.WriteLine($"uefi_ntfs_{scheme.ToLowerInvariant()}_layout\tOK\tmain={mainType};aux={auxType};offset={auxOffset};no_letter=true");
                    Console.WriteLine($"uefi_ntfs_{scheme.ToLowerInvariant()}_image_write\tOK\t{writeMessage}; FAT12 label/signature verified; no letter after layout refresh");
                }
                catch (Exception ex)
                {
                    allPassed = false;
                    Console.WriteLine($"uefi_ntfs_{scheme.ToLowerInvariant()}_probe\tFAIL\t{ex.GetBaseException().Message}");
                }
                finally
                {
                    if (attached && diskNumber != uint.MaxValue)
                    {
                        if (letter != '\0')
                        {
                            File.WriteAllText(detachScript, string.Join(Environment.NewLine, new[]
                            {
                                $"select disk {diskNumber}", "select partition 1", $"remove letter={letter} noerr", "exit"
                            }), Encoding.ASCII);
                            RunProbeProcess("diskpart.exe", $"/s \"{detachScript}\"", 30000);
                        }
                        string escaped = vhdPath.Replace("'", "''");
                        RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"Dismount-DiskImage -ImagePath '{escaped}' -ErrorAction SilentlyContinue\"");
                        var state = RunProbeProcess("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"(Get-DiskImage -ImagePath '{escaped}' -ErrorAction SilentlyContinue).Attached\"");
                        if (!state.Output.Trim().Equals("True", StringComparison.OrdinalIgnoreCase))
                        {
                            try { if (File.Exists(vhdPath)) File.Delete(vhdPath); } catch { allPassed = false; }
                        }
                        else
                        {
                            allPassed = false;
                            Console.WriteLine($"uefi_ntfs_{scheme.ToLowerInvariant()}_cleanup\tWARN\tVHD remains attached: {vhdPath}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            allPassed = false;
            Console.WriteLine($"uefi_ntfs_probe\tFAIL\t{ex.GetBaseException().Message}");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine($"uefi_ntfs_vhd_suite\t{(allPassed ? "OK" : "FAIL")}");
        return allPassed ? 0 : 1;
    }

    static int RunBootMediaWinbootIsoProbe(string imagePath)
    {
        try
        {
            var identified = KitLugia.Core.WinbootManager.IdentifyIsoType(imagePath).GetAwaiter().GetResult();
            Console.WriteLine($"winboot_iso_identification\t{(identified.HasValue ? "OK" : "FAIL")}\t{identified?.Description ?? "not identified"}");
            if (!identified.HasValue) return 1;

            string mountedDrive = KitLugia.Core.WinbootManager.MountIso(imagePath).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(mountedDrive))
            {
                Console.WriteLine("winboot_iso_mount\tFAIL\tMountIso returned no drive letter");
                return 1;
            }

            try
            {
                var boot = KitLugia.Core.WinbootManager.DetectBootFile(mountedDrive).GetAwaiter().GetResult();
                bool hasWim = boot.HasValue && boot.Value.IsWim && !string.IsNullOrWhiteSpace(boot.Value.WimPath);
                bool hasSdi = boot.HasValue && !string.IsNullOrWhiteSpace(boot.Value.SdiPath) &&
                    File.Exists(mountedDrive + boot.Value.SdiPath);
                Console.WriteLine($"winboot_boot_file_detection\t{(hasWim && hasSdi ? "OK" : "FAIL")}\t" +
                    $"wim={boot?.WimPath ?? "(none)"}\tsdi={boot?.SdiPath ?? "(none)"}");
                return hasWim && hasSdi ? 0 : 1;
            }
            finally
            {
                KitLugia.Core.WinbootManager.DismountIso(imagePath).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"winboot_iso_probe\tFAIL\t{ex.GetBaseException().Message}");
            try { KitLugia.Core.WinbootManager.DismountIso(imagePath).GetAwaiter().GetResult(); } catch { }
            return 1;
        }
    }

    static int RunBootFirmwareSafetyProbe()
    {
        try
        {
            var partitionGuid = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
            const string description = "KitLugia EFI Probe";
            const string efiPath = "\\EFI\\ubuntu\\shimx64.efi";
            byte[] option = KitLugia.Core.HopFirmware.LoadOption(description, 3, 2048, 65536, partitionGuid, efiPath);

            bool header = option.Length > 80 && BitConverter.ToUInt32(option, 0) == 1;
            int pathLength = BitConverter.ToUInt16(option, 4);
            int descriptionEnd = 6;
            while (descriptionEnd + 1 < option.Length && (option[descriptionEnd] != 0 || option[descriptionEnd + 1] != 0))
                descriptionEnd += 2;
            string actualDescription = Encoding.Unicode.GetString(option, 6, descriptionEnd - 6);
            int node = descriptionEnd + 2;
            bool hardDriveNode = option[node] == 0x04 && option[node + 1] == 0x01 && BitConverter.ToUInt16(option, node + 2) == 42;
            int actualPartition = (int)BitConverter.ToUInt32(option, node + 4);
            long actualStart = (long)BitConverter.ToUInt64(option, node + 8);
            long actualSize = (long)BitConverter.ToUInt64(option, node + 16);
            var actualGuid = new Guid(option.Skip(node + 24).Take(16).ToArray());
            bool gptSignature = option[node + 40] == 0x02 && option[node + 41] == 0x02;
            int fileNode = node + 42;
            int fileNodeLength = BitConverter.ToUInt16(option, fileNode + 2);
            string actualPath = Encoding.Unicode.GetString(option, fileNode + 4, fileNodeLength - 4).TrimEnd('\0');
            bool endNode = option[^4] == 0x7F && option[^3] == 0xFF && BitConverter.ToUInt16(option, option.Length - 2) == 4;
            bool valid = header && pathLength == option.Length - node && actualDescription == description &&
                hardDriveNode && actualPartition == 3 && actualStart == 2048 && actualSize == 65536 &&
                actualGuid == partitionGuid && gptSignature && actualPath == efiPath && endNode;
            Console.WriteLine($"uefi_load_option_encoding\t{(valid ? "OK" : "FAIL")}\tbytes={option.Length}; path={actualPath}; partition={actualPartition}");

            int[] reordered = KitLugia.Core.HopFirmware.Reordered(new[] { 1, 2, 3 }, 3, first: true);
            bool orderValid = reordered.SequenceEqual(new[] { 3, 1, 2 });
            Console.WriteLine($"uefi_bootorder_reorder\t{(orderValid ? "OK" : "FAIL")}\t{string.Join(',', reordered)}");

            var normalizePath = typeof(KitLugia.Core.WinbootManager).GetMethod("NormalizeBcdFilePath",
                BindingFlags.NonPublic | BindingFlags.Static);
            string normalizedPath = (string)normalizePath.Invoke(null, new object[] { "WinPE Folder\\boot image.wim" });
            object rejectedComma = normalizePath.Invoke(null, new object[] { "\\bad,name.wim" });
            bool pathValidation = normalizedPath == "\\WinPE Folder\\boot image.wim" && rejectedComma == null;
            Console.WriteLine($"bcd_path_argument_validation\t{(pathValidation ? "OK" : "FAIL")}\tspaces preserved as one argument; BCD delimiter rejected");

            var isWimImage = typeof(KitLugia.Core.WinbootManager).GetMethod("IsWimImage",
                BindingFlags.NonPublic | BindingFlags.Static);
            string tempWim = Path.Combine(Path.GetTempPath(), "kitlugia-wim-signature-" + Guid.NewGuid().ToString("N") + ".wim");
            try
            {
                File.WriteAllBytes(tempWim, new byte[] { 0x4D, 0x53, 0x57, 0x49, 0x4D, 0, 0, 0 });
                bool acceptedWim = (bool)isWimImage.Invoke(null, new object[] { tempWim });
                File.WriteAllBytes(tempWim, new byte[] { 0x4D, 0x5A, 0, 0, 0, 0, 0, 0 });
                bool rejectedNonWim = !(bool)isWimImage.Invoke(null, new object[] { tempWim });
                bool wimSignature = acceptedWim && rejectedNonWim;
                Console.WriteLine($"wim_signature_preflight\t{(wimSignature ? "OK" : "FAIL")}\tMSWIM accepted; unrelated header rejected");
                pathValidation &= wimSignature;
            }
            finally { try { File.Delete(tempWim); } catch { } }

            var analyzeIso = typeof(KitLugia.Core.WinbootManager).GetMethod("AnalyzeSevenZipOutput",
                BindingFlags.NonPublic | BindingFlags.Static);
            object windowsIso = analyzeIso.Invoke(null, new object[] { "Path = sources\\boot.wim" });
            object strelecIso = analyzeIso.Invoke(null, new object[] { "Path = SSTR\\strelec10x64Eng.wim" });
            object genericEfiIso = analyzeIso.Invoke(null, new object[] { "Path = EFI\\BOOT\\GRUBX64.EFI" });
            object installOnlyIso = analyzeIso.Invoke(null, new object[] { "Path = sources/install.wim" });
            bool isoClassifications = windowsIso is KitLugia.Core.WinbootManager.BootFileInfo winInfo && winInfo.IsWim &&
                strelecIso is KitLugia.Core.WinbootManager.BootFileInfo strelecInfo && strelecInfo.IsWim &&
                genericEfiIso is KitLugia.Core.WinbootManager.BootFileInfo genericInfo && !genericInfo.IsWim && genericInfo.Description == "Generic EFI Bootloader" && genericInfo.EfiPath == "EFI/BOOT/grubx64.efi" &&
                installOnlyIso == null;
            Console.WriteLine($"iso_boot_type_classification\t{(isoClassifications ? "OK" : "FAIL")}\tboot.wim/Strelec=RAMDisk; generic EFI=EFI; install.wim alone=not bootable");
            pathValidation &= isoClassifications;

            string missingName = "KL_BOOT_PROBE_MISSING_" + Guid.NewGuid().ToString("N") + ".wim";
            string refusedDrive = KitLugia.Core.WinbootManager.CreateRamdiskEntry("Safety Probe", "?", "\\" + missingName, "\\missing.sdi")
                .GetAwaiter().GetResult();
            string refusedFiles = KitLugia.Core.WinbootManager.CreateRamdiskEntry("Safety Probe", "C", "\\" + missingName, "\\missing.sdi")
                .GetAwaiter().GetResult();
            string refusedTraversal = KitLugia.Core.WinbootManager.CreateRamdiskEntry("Safety Probe", "C", "\\..\\outside.wim", "\\missing.sdi")
                .GetAwaiter().GetResult();
            bool preflightValid = refusedDrive == null && refusedFiles == null && refusedTraversal == null;
            Console.WriteLine($"winboot_preflight_rejection\t{(preflightValid ? "OK" : "FAIL")}\tinvalid drive, missing WIM/SDI and traversal rejected before BCD write");
            return valid && orderValid && pathValidation && preflightValid ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"uefi_boot_safety_probe\tFAIL\t{ex.GetBaseException().Message}");
            return 1;
        }
    }

    static int RunBootMediaLinuxIsoProbe(string imagePath)
    {
        if (!File.Exists(imagePath))
        {
            Console.WriteLine($"linux_iso_probe\tFAIL\tISO não encontrada: {imagePath}");
            return 1;
        }
        string mountedDrive = "";
        try
        {
            var identified = KitLugia.Core.WinbootManager.IdentifyIsoType(imagePath).GetAwaiter().GetResult();
            Console.WriteLine($"linux_iso_identification\t{(identified.HasValue ? "OK" : "FAIL")}\t{identified?.Description ?? "não identificada"}");
            if (!identified.HasValue || identified.Value.IsWim) return 1;

            mountedDrive = KitLugia.Core.WinbootManager.MountIso(imagePath).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(mountedDrive))
            {
                Console.WriteLine("linux_iso_mount\tFAIL\tMountIso não retornou unidade");
                return 1;
            }
            var boot = KitLugia.Core.WinbootManager.DetectBootFile(mountedDrive).GetAwaiter().GetResult();
            bool detected = boot.HasValue && !boot.Value.IsWim && !string.IsNullOrWhiteSpace(boot.Value.EfiPath);
            string loaderPath = detected ? mountedDrive.TrimEnd('\\') + boot.Value.EfiPath.Replace('/', '\\') : "";
            bool loaderExists = detected && File.Exists(loaderPath);
            var validator = typeof(KitLugia.Core.WinbootManager).GetMethod("IsCompatibleEfiImage",
                BindingFlags.NonPublic | BindingFlags.Static);
            object[] validationArgs = { loaderPath, null };
            bool imageValid = loaderExists && validator != null && (bool)validator.Invoke(null, validationArgs);
            string validationReason = validationArgs[1] as string ?? "validator unavailable";
            Console.WriteLine($"linux_iso_loader_detection\t{(detected ? "OK" : "FAIL")}\t{boot?.Description ?? "não detectada"}; efi={boot?.EfiPath ?? "(none)"}; exists={loaderExists}");
            Console.WriteLine($"linux_iso_efi_pe_validation\t{(imageValid ? "OK" : "FAIL")}\t{validationReason}");
            return detected && loaderExists && imageValid ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"linux_iso_probe\tFAIL\t{ex.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            try { if (!string.IsNullOrWhiteSpace(mountedDrive)) KitLugia.Core.WinbootManager.DismountIso(imagePath).GetAwaiter().GetResult(); } catch { }
        }
    }

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("boot-firmware-safety", StringComparison.OrdinalIgnoreCase))
            return RunBootFirmwareSafetyProbe();
        if (args.Length > 1 && args[0].Equals("boot-media-linux-iso", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaLinuxIsoProbe(args[1]);
        if (args.Length > 0 && args[0].Equals("boot-media-safety", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaSafetyProbe();
        if (args.Length > 0 && args[0].Equals("boot-media-enumeration", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaEnumerationProbe();
        if (args.Length > 1 && args[0].Equals("boot-media-volume-lock", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(args[1], out uint volumeLockDisk))
            return RunBootMediaVolumeLockProbe(volumeLockDisk);
        if (args.Length > 1 && args[0].Equals("boot-media-dd-stream", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaDdStreamProbe(args[1]);
        if (args.Length > 1 && args[0].Equals("boot-media-dd-physical-vhd", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaPhysicalVhdProbe(args[1]);
        if (args.Length > 0 && args[0].Equals("winpe-builder-preflight", StringComparison.OrdinalIgnoreCase))
            return RunWinpeBuilderPreflightProbe();
        if (args.Length > 0 && args[0].Equals("boot-media-uefi-ntfs-vhd", StringComparison.OrdinalIgnoreCase))
            return RunUefiNtfsVhdProbe();
        if (args.Length > 1 && args[0].Equals("boot-media-winboot-iso", StringComparison.OrdinalIgnoreCase))
            return RunBootMediaWinbootIsoProbe(args[1]);

        string mode = args.Length > 0 ? args[0] : "new";
        string outFile = args.Length > 1 ? args[1] : $"parity_{mode}.txt";
        var sb = new StringBuilder();

        sb.AppendLine($"# modo={mode} dll={Path.GetFullPath(RustDll)}");
        sb.AppendLine($"# hash={HashDll()}");

        // ---- 1) Confidence: o FFI tem de concordar com o C# ----
        sb.AppendLine("## confidence");
        int divergencias = 0;
        foreach (var (disp, folder) in CasosConfianca)
        {
            int got = confidence_generate_ffi(disp, folder);
            int esp = EsperadoCSharp(disp, folder);
            // -1 = fora dos ramos diretos (fuzzy decide): nao da para comparar
            bool compativel = (esp == -1) || (got == esp) ||
                              (esp == 0 && got == 0);
            if (!compativel) divergencias++;
            sb.AppendLine($"conf\t{disp}\t{folder}\t{got}\t{esp}\t{(compativel ? "OK" : "DIVERGE")}");
        }
        sb.AppendLine($"conf_divergencias\t{divergencias}");

        // ---- 2) regex/glob: resultado tem de ser o mesmo ----
        sb.AppendLine("## regex");
        string[] textos = { "test", "Test 123", "path/to/file.exe", "Café", "", "aaa" };
        string[] padroes = { "^test$", @"\d+", @"\s+", "(?i)café", "^$", "[a-z]+" };
        foreach (var t in textos)
            foreach (var p in padroes)
                sb.AppendLine($"regex\t{t}\t{p}\t{regex_match_ffi(t, p)}");

        // BOOL do P/Invoke e 4 bytes. O Rust precisa receber i32 (nao bool C de 1 byte),
        // inclusive no target x86. Verifica os dois ramos para detectar regressao de ABI.
        var captureBuf = new char[64];
        int captureInsensitive = regex_capture_ffi("AbC", "(abc)", true, captureBuf, captureBuf.Length);
        string captureValue = new string(captureBuf.TakeWhile(c => c != '\0').ToArray());
        int captureSensitive = regex_capture_ffi("AbC", "(abc)", false, new char[64], 64);
        bool captureAbiOk = captureInsensitive == 2 && captureValue == "AbC" && captureSensitive == 0;
        sb.AppendLine($"regex_capture_bool_abi\t{(captureAbiOk ? "OK" : "FAIL")}\tinsensitive={captureInsensitive}\tvalue={captureValue}\tsensitive={captureSensitive}");
        if (!captureAbiOk) divergencias++;

        // Guardas de regressão sem tocar em serviços reais: entradas inválidas devem
        // ser rejeitadas antes de qualquer chamada ao SCM/Registro/Task Scheduler.
        var badServiceName = KitLugia.Core.BackgroundProcessManager.ToggleServiceState("svc' ; exit 9; '", "auto");
        var badServiceMode = KitLugia.Core.BackgroundProcessManager.ToggleServiceState("wuauserv", "unknown-mode");
        var badServicePreset = KitLugia.Core.BackgroundProcessManager.ApplyServicePreset("unknown-preset");
        var badTaskPreset = KitLugia.Core.BackgroundProcessManager.ApplyTaskPreset("unknown-preset");
        bool serviceGuardsOk = !badServiceName.Success && !badServiceMode.Success &&
                               !badServicePreset.Success && !badTaskPreset.Success;
        sb.AppendLine($"service_input_guards\t{(serviceGuardsOk ? "OK" : "FAIL")}");
        if (!serviceGuardsOk) divergencias++;

        bool systemUtilsRunAsOk = true;
        if (KitLugia.Core.SystemUtils.IsRunningAsAdministrator())
        {
            string syncRunAs = KitLugia.Core.SystemUtils.RunExternalProcess("cmd.exe", "/c echo systemutils-runas-ok", hidden: true, waitForExit: true, runAs: true);
            string asyncRunAs = KitLugia.Core.SystemUtils.RunExternalProcessAsync("cmd.exe", "/c echo systemutils-runas-async-ok", hidden: true, waitForExit: true, runAs: true).GetAwaiter().GetResult();
            systemUtilsRunAsOk = syncRunAs.Contains("systemutils-runas-ok", StringComparison.OrdinalIgnoreCase) &&
                                 asyncRunAs.Contains("systemutils-runas-async-ok", StringComparison.OrdinalIgnoreCase);
        }
        sb.AppendLine($"systemutils_runas_capture\t{(systemUtilsRunAsOk ? "OK" : "FAIL")}");
        if (!systemUtilsRunAsOk) divergencias++;

        var invalidFormat = KitLugia.Core.BootableMediaManager.FormatDrive("not-a-drive", new KitLugia.Core.BootableMediaOptions()).GetAwaiter().GetResult();
        var disabledDualIso = KitLugia.Core.BootableMediaManager.CreateDualBootDrive(new List<string> { "fake.iso" }, "Z:").GetAwaiter().GetResult();
        var disabledMultiIso = KitLugia.Core.BootableMediaManager.CreateMultiBootDrive(new List<string> { "fake.iso" }, "Z:").GetAwaiter().GetResult();
        var disabledWinPe = KitLugia.Core.BootableMediaManager.CreateWinPEDrive("Z:", "fake.wim").GetAwaiter().GetResult();
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        string ddProbeImage = Path.Combine(Path.GetTempPath(), "kitlugia-dd-guard-" + Guid.NewGuid().ToString("N") + ".img");
        bool ddSystemDiskGuardOk;
        try
        {
            File.WriteAllBytes(ddProbeImage, new byte[] { 0x4B, 0x4C, 0x44, 0x44 });
            var ddSystemDiskAttempt = KitLugia.Core.BootableMediaManager.WriteImageDD(ddProbeImage, systemDrive).GetAwaiter().GetResult();
            ddSystemDiskGuardOk = !ddSystemDiskAttempt.Success && ddSystemDiskAttempt.Message.Contains("Windows", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(ddProbeImage); } catch { }
        }
        bool bootMediaGuardsOk = !invalidFormat.Success && !disabledDualIso.Success && !disabledMultiIso.Success && !disabledWinPe.Success && ddSystemDiskGuardOk;
        sb.AppendLine($"boot_media_safety_guards\t{(bootMediaGuardsOk ? "OK" : "FAIL")}");
        if (!bootMediaGuardsOk) divergencias++;

        bool protectedSystemDelete = !KitLugia.Core.PartitionManager.DeletePartition(0, 1, systemDrive, forceDelete: true).GetAwaiter().GetResult();
        sb.AppendLine($"partition_force_delete_guard\t{(protectedSystemDelete ? "OK" : "FAIL")}");
        if (!protectedSystemDelete) divergencias++;

        // Prefixo de pasta sem limite de componente não pode classificar FooBar
        // como parte da instalação Foo (risco de apagar dados de outro app).
        string safetyRoot = Path.Combine(Path.GetTempPath(), "KitLugia-SafetyProbe-" + Guid.NewGuid().ToString("N"));
        string installRoot = Path.Combine(safetyRoot, "Foo");
        string siblingFile = Path.Combine(safetyRoot, "FooBar", "other.dat");
        var insideSafety = KitLugia.Core.DeepUninstaller.ClassifyFileSafety("Foo", installRoot, Path.Combine(installRoot, "app.dat"));
        var siblingSafety = KitLugia.Core.DeepUninstaller.ClassifyFileSafety("Foo", installRoot, siblingFile);
        bool pathBoundaryOk = insideSafety == KitLugia.Core.CleanupSafety.Safe && siblingSafety != KitLugia.Core.CleanupSafety.Safe;
        sb.AppendLine($"cleanup_path_boundary\t{(pathBoundaryOk ? "OK" : "FAIL")}\tinside={insideSafety}\tsibling={siblingSafety}");
        if (!pathBoundaryOk) divergencias++;

        // Backup de diretório deve preservar a árvore relativa (inclusive subpastas).
        // O método é privado; invocação por reflexão mantém a API pública inalterada.
        string backupFixture = Path.Combine(Path.GetTempPath(), "KitLugia-BackupProbe-" + Guid.NewGuid().ToString("N"));
        string backupResult = null;
        bool backupTreeOk = false;
        try
        {
            Directory.CreateDirectory(Path.Combine(backupFixture, "nested"));
            File.WriteAllBytes(Path.Combine(backupFixture, "nested", "probe.bin"), new byte[] { 1, 2, 3, 4, 5 });
            var backupMethod = typeof(KitLugia.Core.DeepUninstaller).GetMethod("BackupFileItem", BindingFlags.NonPublic | BindingFlags.Static);
            backupResult = backupMethod?.Invoke(null, new object[] { backupFixture }) as string;
            string copiedProbe = string.IsNullOrEmpty(backupResult) ? "" : Path.Combine(backupResult, "nested", "probe.bin");
            backupTreeOk = File.Exists(copiedProbe) && new FileInfo(copiedProbe).Length == 5;
        }
        catch { backupTreeOk = false; }
        finally
        {
            try { if (!string.IsNullOrEmpty(backupResult) && Directory.Exists(backupResult)) Directory.Delete(backupResult, true); } catch { }
            try { if (Directory.Exists(backupFixture)) Directory.Delete(backupFixture, true); } catch { }
        }
        sb.AppendLine($"cleanup_backup_tree\t{(backupTreeOk ? "OK" : "FAIL")}");
        if (!backupTreeOk) divergencias++;

        sb.AppendLine("## glob");
        (string pat, string path)[] globs =
        {
            ("*.exe", "app.exe"), ("*.exe", "app.txt"), ("**/*.dll", "a/b/c.dll"),
            ("app*", "app.exe"), ("?.txt", "a.txt"), ("*.EXE", "app.exe"),
        };
        foreach (var (p, f) in globs)
            sb.AppendLine($"glob\t{p}\t{f}\t{glob_match_ffi(p, f)}");

        // ---- 3) reg_scan: os mesmos resultados ----
        sb.AppendLine("## reg");
        foreach (var alvo in new[] { "7-Zip", "Mozilla", "Notepad" })
        {
            var r = KitLugia.Core.NativeRegistry.Scan(
                "HKEY_LOCAL_MACHINE\\SOFTWARE", alvo, "", null, 0);
            sb.AppendLine($"reg\t{alvo}\t{r?.Count ?? -1}\t{string.Join("|", (r ?? new List<string>()).OrderBy(x => x))}");
        }

        // ---- 4) seguranca: ponteiro NULL / buffer pequeno nao pode matar o processo ----
        sb.AppendLine("## safety");
        try
        {
            int r1 = reg_scan_ffi("HKEY_LOCAL_MACHINE\\SOFTWARE", "x", "", "", 0, IntPtr.Zero, 0);
            sb.AppendLine($"safety\treg_null\t{r1}");
        }
        catch (Exception ex) { sb.AppendLine($"safety\treg_null\tEXC:{ex.GetType().Name}"); }

        try
        {
            // buffer de 4 bytes para uma string longa: deve devolver erro, nao quebrar
            var buf = Marshal.AllocHGlobal(4);
            int r2 = reg_scan_ffi("HKEY_LOCAL_MACHINE\\SOFTWARE", "7-Zip", "", "", 0, buf, 2);
            Marshal.FreeHGlobal(buf);
            sb.AppendLine($"safety\treg_small\t{r2}");
        }
        catch (Exception ex) { sb.AppendLine($"safety\treg_small\tEXC:{ex.GetType().Name}"); }

        try
        {
            int r3 = probe_boundary_ffi(null, null);
            sb.AppendLine($"safety\tprobe_null\t{r3}");
        }
        catch (Exception ex) { sb.AppendLine($"safety\tprobe_null\tEXC:{ex.GetType().Name}"); }

        // ---- 5) MFT: a contagem de entradas tem de ser a MESMA (a logica do
        //         mft.rs nao mudou - so o wrapper de panic) ----
        sb.AppendLine("## mft");
        try
        {
            // Caminhos ABSOLUTOS, como o PortableAppScanner usa (o
            // Path.GetPathRoot de um caminho relativo devolve "" e o MFT
            // nao acha o volume).
            string up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] prefixos =
            {
                Path.Combine(up, "AppData", "Local"),
                Path.Combine(up, "AppData", "Roaming"),
                Path.Combine(up, "Desktop"),
                Path.Combine(up, "Downloads"),
                Path.Combine(up, "Documents"),
            };
            var t0 = DateTime.Now;
            var res = KitLugia.Core.NativeMft.ScanAllVolumes(prefixos);
            var ms = (DateTime.Now - t0).TotalMilliseconds;
            if (res == null)
            {
                sb.AppendLine("mft\tNULL");
            }
            else
            {
                foreach (var v in res)
                {
                    sb.AppendLine($"mft\t{v.VolumeRoot}\tfailed={v.VolumeFailed}\terr={v.ErrorCode}\t" +
                                  $"entries={v.Entries.Length}\tprefixes={string.Join("|", v.PrefixRecs.Select(p => p.ToString("X8")))}");
                }
                sb.AppendLine($"mft_total\t{res.Sum(r => r.Entries.Length)}\t{ms:F0}ms");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"mft\tEXC\t{ex.GetType().Name}\t{ex.Message}");
        }

        File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"gravado: {Path.GetFullPath(outFile)} ({sb.Length} bytes)");
        return 0;
    }

    static string HashDll()
    {
        try
        {
            var p = Path.Combine(AppContext.BaseDirectory, RustDll);
            using var fs = File.OpenRead(p);
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return "?"; }
    }
}
