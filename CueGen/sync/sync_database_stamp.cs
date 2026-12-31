using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CueGen.Sync
{
    internal static class SyncDatabaseStamp
    {
        public static string Read(string path)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    const uint fields = 0x3c1; // TYPE | MTIME | CTIME | INO | SIZE
                    const int atFdcwd = -100, noFollow = 0x100;
                    if (statx(atFdcwd, path, noFollow, fields, out var stat) == 0
                        && (stat.Mask & fields) == fields && (stat.Mode & 0xf000) == 0x8000 && stat.Inode != 0)
                        return FormattableString.Invariant($"{stat.DeviceMajor}:{stat.DeviceMinor}:{stat.Inode}:{stat.Size}:{stat.ModifiedSeconds}:{stat.ModifiedNanos}:{stat.ChangedSeconds}:{stat.ChangedNanos}");
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                        return null;
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    const int fileIdInfo = 18;
                    if (GetFileInformationByHandleEx(stream.SafeFileHandle, fileIdInfo, out var id, (uint)Marshal.SizeOf<WindowsFileId>())
                        && (id.Low != 0 || id.High != 0))
                        return FormattableString.Invariant($"{id.Volume}:{id.Low}:{id.High}:{file.Length}:{file.LastWriteTimeUtc.Ticks}");
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException
                || e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                // No reliable metadata: do the normal check instead.
            }
            return null;
        }

        // Linux's fixed-width statx ABI; only map the fields used here.
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct LinuxStat
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(28)] public ushort Mode;
            [FieldOffset(32)] public ulong Inode;
            [FieldOffset(40)] public ulong Size;
            [FieldOffset(96)] public long ChangedSeconds;
            [FieldOffset(104)] public uint ChangedNanos;
            [FieldOffset(112)] public long ModifiedSeconds;
            [FieldOffset(120)] public uint ModifiedNanos;
            [FieldOffset(136)] public uint DeviceMajor;
            [FieldOffset(140)] public uint DeviceMinor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileId
        {
            public ulong Volume, Low, High;
        }

        [DllImport("libc", ExactSpelling = true)]
        private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
            uint mask, out LinuxStat stat);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
            out WindowsFileId info, uint size);
    }
}
