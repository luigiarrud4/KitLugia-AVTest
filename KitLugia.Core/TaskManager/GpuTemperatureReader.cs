using System;
using System.Runtime.InteropServices;

namespace KitLugia.Core.TaskManager
{
    /// <summary>
    /// Lê a temperatura principal de um adaptador WDDM pela mesma interface D3DKMT
    /// usada pelo Gerenciador de Tarefas do Windows. O driver fornece décimos de °C.
    /// </summary>
    public static class GpuTemperatureReader
    {
        private const uint AdapterPerfDataQueryType = 62; // KMTQAITYPE_ADAPTERPERFDATA (WDDM 2.4+)

        [StructLayout(LayoutKind.Explicit, Size = 0x40)]
        private struct AdapterPerfData
        {
            [FieldOffset(0x00)] public uint PhysicalAdapterIndex;
            [FieldOffset(0x08)] public ulong MemoryFrequency;
            [FieldOffset(0x10)] public ulong MaxMemoryFrequency;
            [FieldOffset(0x18)] public ulong MaxMemoryFrequencyOverclock;
            [FieldOffset(0x20)] public ulong MemoryBandwidth;
            [FieldOffset(0x28)] public ulong PcieBandwidth;
            [FieldOffset(0x30)] public uint FanRpm;
            [FieldOffset(0x34)] public uint Power;
            [FieldOffset(0x38)] public uint Temperature;
            [FieldOffset(0x3C)] public byte PowerStateOverride;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OpenAdapterFromLuid
        {
            public Luid AdapterLuid;
            public uint AdapterHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct QueryAdapterInfo
        {
            public uint AdapterHandle;
            public uint Type;
            public IntPtr PrivateDriverData;
            public uint PrivateDriverDataSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CloseAdapter
        {
            public uint AdapterHandle;
        }

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapterFromLuid data);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo data);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTCloseAdapter(ref CloseAdapter data);

        /// <summary>
        /// Consulta a temperatura do adaptador identificado pelo LUID DXGI.
        /// Retorna false quando o driver/SO não oferece a consulta ou o sensor não está disponível.
        /// </summary>
        public static bool TryRead(uint luidLowPart, int luidHighPart, out double temperatureC)
        {
            temperatureC = -1;
            if (!OperatingSystem.IsWindows()) return false;

            uint adapterHandle = 0;
            IntPtr output = IntPtr.Zero;
            try
            {
                var open = new OpenAdapterFromLuid
                {
                    AdapterLuid = new Luid { LowPart = luidLowPart, HighPart = luidHighPart }
                };
                if (D3DKMTOpenAdapterFromLuid(ref open) != 0 || open.AdapterHandle == 0)
                    return false;

                adapterHandle = open.AdapterHandle;
                int dataSize = Marshal.SizeOf<AdapterPerfData>();
                output = Marshal.AllocHGlobal(dataSize);
                Marshal.Copy(new byte[dataSize], 0, output, dataSize);

                var query = new QueryAdapterInfo
                {
                    AdapterHandle = adapterHandle,
                    Type = AdapterPerfDataQueryType,
                    PrivateDriverData = output,
                    PrivateDriverDataSize = (uint)dataSize
                };
                if (D3DKMTQueryAdapterInfo(ref query) != 0)
                    return false;

                // D3DKMT_ADAPTER_PERFDATA.Temperature: ULONG @ 0x38, unidade = 0,1 °C.
                var data = Marshal.PtrToStructure<AdapterPerfData>(output);
                uint deciCelsius = data.Temperature;
                if (deciCelsius == 0 || deciCelsius > 2000)
                    return false;

                temperatureC = deciCelsius / 10.0;
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (BadImageFormatException) { return false; }
            catch { return false; }
            finally
            {
                if (output != IntPtr.Zero)
                {
                    try { Marshal.FreeHGlobal(output); } catch { }
                }
                if (adapterHandle != 0)
                {
                    try
                    {
                        var close = new CloseAdapter { AdapterHandle = adapterHandle };
                        D3DKMTCloseAdapter(ref close);
                    }
                    catch { }
                }
            }
        }

        public static bool TryRead(GpuAdapter adapter, out double temperatureC)
        {
            if (adapter == null)
            {
                temperatureC = -1;
                return false;
            }
            return TryRead(adapter.LuidLow, unchecked((int)adapter.LuidHigh), out temperatureC);
        }
    }
}
