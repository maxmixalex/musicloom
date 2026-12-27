using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicLoom.Core.Synchronization;

// A destination can be a hard link even when both roots and every path
// component are distinct. In-place tag writes are safe only for a lone link.
internal static class AudioFileLinks
{
    public static bool IsSingleLink(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle file = File.OpenHandle(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int fileStandardInfo = 1;
            return GetFileInformationByHandleEx(
                file, fileStandardInfo, out FileStandardInfo info, 24) != 0
                && info.NumberOfLinks == 1;
        }

        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100; // AT_FDCWD
            const uint linkCount = 4; // STATX_NLINK
            try
            {
                return Statx(currentDirectory, path, 0, linkCount, out StatxInfo info) == 0
                    && (info.Mask & linkCount) != 0 && info.NumberOfLinks == 1;
            }
            catch (EntryPointNotFoundException)
            {
                // Older libc. Fall back to replacing the destination atomically.
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileStandardInfo
    {
        [FieldOffset(16)] public uint NumberOfLinks;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out FileStandardInfo info, uint size);

    // Unlike struct stat, the statx layout is independent of the Linux ABI.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxInfo
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint NumberOfLinks;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(
        int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out StatxInfo info);
}
