using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace KitLugia.Core
{
    /// <summary>
    /// Batch directory metadata from rust_native.dll. This helper never
    /// deletes files; callers retain all cleanup policy and use managed
    /// enumeration whenever the native path is unavailable or incomplete.
    /// </summary>
    internal static unsafe class NativeCleanupEnumerator
    {
        // Covers common high-cardinality temp folders while keeping the
        // unmanaged batch bounded (about 4.3 MiB at this record layout).
        private const int Capacity = 8192;

        [StructLayout(LayoutKind.Sequential)]
        private struct EntryRaw
        {
            public uint Attributes;
            public ulong Size;
            public ulong LastWriteFileTime;
            public ushort NameLength;
            public ushort Reserved;
            public fixed char Name[260];
        }

        internal readonly record struct Entry(
            string Name,
            FileAttributes Attributes,
            long Size,
            DateTime LastWriteTime)
        {
            public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
        }

        [DllImport("rust_native.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "cleanup_enumerate_dir_ffi", CharSet = CharSet.Unicode)]
        private static extern int EnumerateDirectory(string path, EntryRaw* output, int capacity);

        public static bool TryEnumerate(string path, out List<Entry> entries)
        {
            entries = new List<Entry>();
            EntryRaw* buffer = null;
            try
            {
                buffer = (EntryRaw*)Marshal.AllocHGlobal(sizeof(EntryRaw) * Capacity);
                int count = EnumerateDirectory(path, buffer, Capacity);
                // -2 means the directory exceeded the bounded batch. Fall back
                // to the managed iterator rather than return a partial listing.
                if (count < 0 || count > Capacity)
                    return false;

                entries.Capacity = count;
                for (int i = 0; i < count; i++)
                {
                    EntryRaw raw = buffer[i];
                    int nameLength = Math.Min(raw.NameLength, (ushort)260);
                    string name = new string(buffer[i].Name, 0, nameLength);
                    DateTime lastWrite = DateTime.MinValue;
                    if (raw.LastWriteFileTime != 0)
                    {
                        try { lastWrite = DateTime.FromFileTimeUtc(unchecked((long)raw.LastWriteFileTime)).ToLocalTime(); }
                        catch (ArgumentOutOfRangeException) { return false; }
                    }

                    entries.Add(new Entry(
                        name,
                        (FileAttributes)raw.Attributes,
                        raw.Size > long.MaxValue ? long.MaxValue : (long)raw.Size,
                        lastWrite));
                }
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException
                or EntryPointNotFoundException or MarshalDirectiveException or OutOfMemoryException
                or SEHException or ArgumentException)
            {
                entries.Clear();
                return false;
            }
            finally
            {
                if (buffer != null)
                    Marshal.FreeHGlobal((IntPtr)buffer);
            }
        }
    }
}
