using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace KitLugia.Core
{
    /// <summary>
    /// Re-registers only Windows system DLLs that actually export DllRegisterServer.
    /// Each registration runs in its own low-priority regsvr32 process so a faulty DLL
    /// cannot hang the Kit process or prevent the remaining candidates from being tried.
    /// </summary>
    public static class SystemDllRegistrationRepair
    {
        private const int PerDllTimeoutMs = 5000;
        private const int TotalBudgetMs = 120000;
        private const int DelayBetweenDllsMs = 100;

        public static void Execute()
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var roots = new List<(string Directory, string Regsvr32, string Architecture)>
            {
                (Path.Combine(windows, "System32"), Path.Combine(windows, "System32", "regsvr32.exe"), "64 bits")
            };

            if (Environment.Is64BitOperatingSystem)
                roots.Add((Path.Combine(windows, "SysWOW64"), Path.Combine(windows, "SysWOW64", "regsvr32.exe"), "32 bits"));
            else
                roots[0] = (roots[0].Directory, roots[0].Regsvr32, "32 bits");

            var candidates = new List<(string Path, string Regsvr32, string Architecture)>();
            int inspected = 0;
            foreach (var root in roots)
            {
                if (!Directory.Exists(root.Directory) || !File.Exists(root.Regsvr32))
                {
                    Logger.Log($"[DLL-REG] Diretório/ferramenta ausente; ignorando arquitetura {root.Architecture}: {root.Directory}");
                    continue;
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(root.Directory, "*.dll", SearchOption.TopDirectoryOnly); }
                catch (Exception ex)
                {
                    Logger.Log($"[DLL-REG] Não foi possível enumerar {root.Directory}: {ex.Message}");
                    continue;
                }

                foreach (string file in files)
                {
                    inspected++;
                    try
                    {
                        if (ExportsDllRegisterServer(file))
                            candidates.Add((file, root.Regsvr32, root.Architecture));
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[DLL-REG] DLL inválida/ilegível ignorada: {Path.GetFileName(file)} ({ex.Message})");
                    }
                }
            }

            candidates.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path));
            Logger.Log($"[DLL-REG] Inspecionadas {inspected} DLLs; {candidates.Count} exportam DllRegisterServer. Iniciando fila sequencial com prioridade baixa.");
            if (candidates.Count == 0)
            {
                Logger.Log("[DLL-REG] Nenhuma DLL elegível encontrada. Nenhuma alteração foi feita.");
                return;
            }

            var timer = Stopwatch.StartNew();
            int success = 0, failed = 0, timedOut = 0, skippedByBudget = 0;
            foreach (var candidate in candidates)
            {
                if (timer.ElapsedMilliseconds >= TotalBudgetMs)
                {
                    skippedByBudget = candidates.Count - success - failed - timedOut;
                    Logger.Log($"[DLL-REG] Limite global de {TotalBudgetMs / 1000}s atingido. {skippedByBudget} DLL(s) restantes ignoradas.");
                    break;
                }

                string name = Path.GetFileName(candidate.Path);
                var attempt = RegisterOne(candidate.Regsvr32, candidate.Path);
                if (attempt.TimedOut)
                {
                    timedOut++;
                    Logger.Log($"[DLL-REG][TIMEOUT] {candidate.Architecture} {name}: excedeu {PerDllTimeoutMs}ms; processo encerrado e fila continuada.");
                    if (attempt.ProcessStillRunning)
                    {
                        skippedByBudget = candidates.Count - success - failed - timedOut;
                        Logger.Log($"[DLL-REG][ABORTADO] Não foi possível confirmar o encerramento de {name}; fila interrompida para não acumular processos travados. {skippedByBudget} DLL(s) não tentadas.");
                        break;
                    }
                }
                else if (attempt.ExitCode == 0)
                {
                    success++;
                    Logger.Log($"[DLL-REG][OK] {candidate.Architecture} {name} ({attempt.ElapsedMs}ms).");
                }
                else
                {
                    failed++;
                    Logger.Log($"[DLL-REG][IGNORADA] {candidate.Architecture} {name}: regsvr32 retornou {attempt.ExitCode} ({attempt.ElapsedMs}ms).");
                }

                if (timer.ElapsedMilliseconds < TotalBudgetMs)
                    System.Threading.Thread.Sleep(DelayBetweenDllsMs);
            }

            Logger.Log($"[DLL-REG][RESUMO] Sucesso: {success}; falhas ignoradas: {failed}; timeouts encerrados: {timedOut}; ignoradas pelo limite global: {skippedByBudget}; analisadas: {inspected}; candidatas: {candidates.Count}; duração: {timer.Elapsed.TotalSeconds:F1}s.");
        }

        private static (int ExitCode, bool TimedOut, bool ProcessStillRunning, long ElapsedMs) RegisterOne(string regsvr32, string dllPath)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = regsvr32,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        ArgumentList = { "/s", dllPath }
                    }
                };

                if (!process.Start()) return (-1, false, false, stopwatch.ElapsedMilliseconds);
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception ex) { Logger.Log($"[DLL-REG] Não foi possível reduzir prioridade de {Path.GetFileName(dllPath)}: {ex.Message}"); }

                if (!process.WaitForExit(PerDllTimeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception ex) { Logger.Log($"[DLL-REG] Falha ao encerrar {Path.GetFileName(dllPath)} após timeout: {ex.Message}"); }
                    bool exited = false;
                    try { exited = process.WaitForExit(1500); } catch { }
                    return (-1, true, !exited, stopwatch.ElapsedMilliseconds);
                }

                return (process.ExitCode, false, false, stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Logger.Log($"[DLL-REG] Não foi possível iniciar registro de {Path.GetFileName(dllPath)}: {ex.Message}");
                return (-1, false, false, stopwatch.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// Reads the PE export table without loading the DLL or running its DllMain.
        /// Supports both PE32 and PE32+ so a 64-bit Kit can inspect 32-bit DLLs too.
        /// </summary>
        public static bool ExportsDllRegisterServer(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            if (stream.Length < 256 || reader.ReadUInt16() != 0x5A4D) return false;

            stream.Position = 0x3C;
            int peOffset = reader.ReadInt32();
            if (peOffset < 64 || peOffset > stream.Length - 256) return false;
            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return false;
            reader.ReadUInt16(); // Machine
            ushort sectionCount = reader.ReadUInt16();
            stream.Position += 12; // timestamp + symbol table pointer + symbol count
            ushort optionalHeaderSize = reader.ReadUInt16();
            stream.Position += 2; // characteristics
            long optionalStart = stream.Position;
            ushort magic = reader.ReadUInt16();
            int directoryOffset = magic == 0x20B ? 112 : magic == 0x10B ? 96 : -1;
            if (directoryOffset < 0 || optionalHeaderSize < directoryOffset + 8) return false;

            stream.Position = optionalStart + directoryOffset;
            uint exportRva = reader.ReadUInt32();
            uint exportSize = reader.ReadUInt32();
            if (exportRva == 0 || exportSize < 40) return false;

            long sectionTable = optionalStart + optionalHeaderSize;
            var sections = new List<(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize)>();
            stream.Position = sectionTable;
            for (int i = 0; i < sectionCount; i++)
            {
                if (stream.Position + 40 > stream.Length) return false;
                stream.Position += 8;
                uint virtualSize = reader.ReadUInt32();
                uint virtualAddress = reader.ReadUInt32();
                uint rawSize = reader.ReadUInt32();
                uint rawPointer = reader.ReadUInt32();
                sections.Add((virtualAddress, virtualSize, rawPointer, rawSize));
                stream.Position += 16;
            }

            bool TryOffset(uint rva, out long offset)
            {
                foreach (var section in sections)
                {
                    uint span = Math.Max(section.VirtualSize, section.RawSize);
                    if (rva >= section.VirtualAddress && (ulong)rva < (ulong)section.VirtualAddress + span)
                    {
                        ulong raw = (ulong)section.RawPointer + (rva - section.VirtualAddress);
                        if (raw < (ulong)stream.Length && raw < (ulong)section.RawPointer + section.RawSize)
                        {
                            offset = (long)raw;
                            return true;
                        }
                    }
                }
                offset = 0;
                return false;
            }

            if (!TryOffset(exportRva, out long exportOffset) || exportOffset + 40 > stream.Length) return false;
            stream.Position = exportOffset + 24;
            uint numberOfNames = reader.ReadUInt32();
            stream.Position += 4; // AddressOfFunctions
            uint namesRva = reader.ReadUInt32();
            if (numberOfNames == 0 || numberOfNames > 100000 || !TryOffset(namesRva, out long namesOffset)) return false;

            for (uint i = 0; i < numberOfNames; i++)
            {
                long entryOffset = namesOffset + (long)i * 4;
                if (entryOffset + 4 > stream.Length) return false;
                stream.Position = entryOffset;
                uint nameRva = reader.ReadUInt32();
                if (!TryOffset(nameRva, out long nameOffset)) continue;
                stream.Position = nameOffset;
                var name = new StringBuilder(64);
                for (int j = 0; j < 64 && stream.Position < stream.Length; j++)
                {
                    byte value = reader.ReadByte();
                    if (value == 0) break;
                    name.Append((char)value);
                }
                if (string.Equals(name.ToString(), "DllRegisterServer", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
