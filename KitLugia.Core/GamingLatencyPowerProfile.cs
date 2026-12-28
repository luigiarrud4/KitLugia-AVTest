using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace KitLugia.Core
{
    /// <summary>
    /// Ajuste reversível e suportado do Core Parking no plano de energia ativo.
    /// Só altera o valor AC; não muda o perfil DC nem grava chaves globais de timer.
    /// </summary>
    public static class GamingLatencyPowerProfile
    {
        private static readonly Guid ProcessorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00");
        private static readonly Guid CoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");
        private const uint ErrorSuccess = 0;
        private const uint FullUnparked = 100;
        private const uint WindowsDefaultParking = 4;

        private static readonly string BackupPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KitLugia", "gaming_latency_power_backup.json");

        public static bool HasPendingAdjustment => File.Exists(BackupPath);

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        private sealed class Backup
        {
            public string SchemeGuid { get; set; } = "";
            public uint OriginalAcValue { get; set; }
            public uint AppliedAcValue { get; set; }
            public DateTime SavedAtUtc { get; set; }
        }

        public sealed record State(Guid Scheme, uint AcMinCores, bool IsOnAcPower);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerReadACValueIndex(IntPtr userRootPowerKey, ref Guid schemeGuid,
            ref Guid subgroupGuid, ref Guid settingGuid, out uint acValueIndex);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerWriteACValueIndex(IntPtr userRootPowerKey, ref Guid schemeGuid,
            ref Guid subgroupGuid, ref Guid settingGuid, uint acValueIndex);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        public static bool TryReadCurrentState(out State? state, out string message)
        {
            state = null;
            try
            {
                if (!TryGetActiveScheme(out Guid scheme, out message)) return false;
                Guid subgroup = ProcessorSubgroup;
                Guid setting = CoreParkingMinCores;
                uint result = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint acValue);
                if (result != ErrorSuccess)
                {
                    message = $"PowerReadACValueIndex falhou (código {result}).";
                    return false;
                }

                bool onAc = GetSystemPowerStatus(out var power) && power.ACLineStatus == 1;
                state = new State(scheme, acValue, onAc);
                message = $"Plano {scheme:B}; Core Parking mínimo AC={acValue}%; alimentação={(onAc ? "AC" : "bateria/desconhecida")}.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Não foi possível consultar Core Parking: {ex.Message}";
                return false;
            }
        }

        public static bool TryApplyAcLowLatency(out bool changed, out string message)
        {
            changed = false;
            if (!TryReadCurrentState(out var state, out message) || state == null)
                return false;

            if (!state.IsOnAcPower)
            {
                message = "Ajuste não aplicado: o computador está na bateria ou o estado da alimentação é desconhecido. O Kit preserva o perfil de energia.";
                return false;
            }

            if (state.AcMinCores >= FullUnparked)
            {
                message = "Core Parking mínimo AC já está em 100%; não há alteração necessária.";
                return true;
            }

            if (File.Exists(BackupPath))
            {
                message = "Já existe um backup de Core Parking pendente. Reverta o ajuste anterior antes de criar outro.";
                return false;
            }

            var backup = new Backup
            {
                SchemeGuid = state.Scheme.ToString("D"),
                OriginalAcValue = state.AcMinCores,
                AppliedAcValue = FullUnparked,
                SavedAtUtc = DateTime.UtcNow
            };

            try
            {
                string? directory = Path.GetDirectoryName(BackupPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                string temp = BackupPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(backup));
                File.Move(temp, BackupPath, true);

                Guid scheme = state.Scheme;
                Guid subgroup = ProcessorSubgroup;
                Guid setting = CoreParkingMinCores;
                uint write = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, FullUnparked);
                if (write != ErrorSuccess)
                    throw new InvalidOperationException($"PowerWriteACValueIndex falhou (código {write}).");

                uint apply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                if (apply != ErrorSuccess)
                    throw new InvalidOperationException($"PowerSetActiveScheme falhou (código {apply}).");

                uint read = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint verified);
                if (read != ErrorSuccess || verified != FullUnparked)
                    throw new InvalidOperationException("O Windows não confirmou Core Parking AC em 100% após a gravação.");

                changed = true;
                message = $"Core Parking AC ajustado e confirmado em {FullUnparked}%. O valor original ({state.AcMinCores}%) foi salvo para reversão. O perfil de bateria não foi alterado.";
                return true;
            }
            catch (Exception ex)
            {
                TryRestoreBackup(out string restoreMessage);
                message = $"Falha ao aplicar o ajuste de Core Parking: {ex.Message}. {restoreMessage}";
                return false;
            }
        }

        public static bool TryRestore(out string message)
        {
            if (!File.Exists(BackupPath))
            {
                message = "Nenhum ajuste automático de Core Parking está pendente para reverter.";
                return true;
            }
            return TryRestoreBackup(out message);
        }

        /// <summary>
        /// Reativa o Core Parking pelo controle manual quando o plano já estava em 100%
        /// antes do Kit (sem backup). Usa 4%, o valor dos planos Equilibrado e Alto
        /// desempenho desta máquina, e confirma a leitura do plano ativo.
        /// </summary>
        public static bool TryEnableCoreParkingDefault(out bool changed, out string message)
        {
            changed = false;
            if (!TryReadCurrentState(out var state, out message) || state == null)
                return false;

            if (state.AcMinCores < FullUnparked)
            {
                message = $"Core Parking já está ativo no plano AC ({state.AcMinCores}%).";
                return true;
            }

            try
            {
                Guid scheme = state.Scheme;
                Guid subgroup = ProcessorSubgroup;
                Guid setting = CoreParkingMinCores;
                uint write = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, WindowsDefaultParking);
                if (write != ErrorSuccess)
                    throw new InvalidOperationException($"PowerWriteACValueIndex falhou (código {write}).");

                uint apply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                if (apply != ErrorSuccess)
                    throw new InvalidOperationException($"PowerSetActiveScheme falhou (código {apply}).");

                uint read = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint verified);
                if (read != ErrorSuccess || verified != WindowsDefaultParking)
                    throw new InvalidOperationException("O Windows não confirmou a reativação do Core Parking.");

                changed = true;
                message = $"Core Parking reativado em {WindowsDefaultParking}%. O plano já estava em 100% e não havia backup do Kit; o perfil de bateria não foi alterado.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Falha ao reativar Core Parking: {ex.Message}";
                return false;
            }
        }

        private static bool TryRestoreBackup(out string message)
        {
            try
            {
                var backup = JsonSerializer.Deserialize<Backup>(File.ReadAllText(BackupPath))
                    ?? throw new InvalidDataException("Backup vazio ou inválido.");
                if (!Guid.TryParse(backup.SchemeGuid, out Guid scheme))
                    throw new InvalidDataException("GUID do plano salvo é inválido.");

                Guid subgroup = ProcessorSubgroup;
                Guid setting = CoreParkingMinCores;
                uint readCurrent = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint currentValue);
                if (readCurrent != ErrorSuccess)
                    throw new InvalidOperationException($"Não foi possível ler o valor atual antes da reversão (código {readCurrent}).");

                if (currentValue == backup.OriginalAcValue)
                {
                    File.Delete(BackupPath);
                    message = "O plano já estava no valor original; nenhum ajuste precisou ser revertido.";
                    return true;
                }

                if (currentValue != backup.AppliedAcValue)
                {
                    message = $"O Core Parking foi alterado externamente para {currentValue}% depois do ajuste do Kit. O Kit preservou esse valor e manteve o backup para revisão manual.";
                    return false;
                }

                uint write = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, backup.OriginalAcValue);
                if (write != ErrorSuccess)
                    throw new InvalidOperationException($"PowerWriteACValueIndex falhou (código {write}).");

                if (TryGetActiveScheme(out Guid active, out _) && active == scheme)
                {
                    uint apply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                    if (apply != ErrorSuccess)
                        throw new InvalidOperationException($"PowerSetActiveScheme falhou (código {apply}).");
                }

                uint read = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint verified);
                if (read != ErrorSuccess || verified != backup.OriginalAcValue)
                    throw new InvalidOperationException("O Windows não confirmou a restauração do valor original.");

                File.Delete(BackupPath);
                message = $"Core Parking restaurado ao valor AC original ({backup.OriginalAcValue}%). O perfil DC permaneceu intacto.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Falha ao restaurar Core Parking: {ex.Message}. O backup foi preservado para nova tentativa.";
                return false;
            }
        }

        private static bool TryGetActiveScheme(out Guid scheme, out string message)
        {
            scheme = Guid.Empty;
            IntPtr pointer = IntPtr.Zero;
            try
            {
                uint result = PowerGetActiveScheme(IntPtr.Zero, out pointer);
                if (result != ErrorSuccess || pointer == IntPtr.Zero)
                {
                    message = $"PowerGetActiveScheme falhou (código {result}).";
                    return false;
                }
                scheme = Marshal.PtrToStructure<Guid>(pointer);
                message = "";
                return true;
            }
            finally
            {
                if (pointer != IntPtr.Zero) LocalFree(pointer);
            }
        }
    }
}
