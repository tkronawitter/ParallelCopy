using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ParallelCopy.Core
{
    internal enum SameFileVerdict
    {
        Different,
        Same
    }

    /// <summary>
    /// Identity of an open file as the file system reports it: volume serial
    /// number plus file ID, and the resolved final path. Two paths name the same
    /// file when both handles report the same volume serial and the same
    /// non-zero file ID - this catches every alias a path compare misses
    /// (8.3 names, UNC paths to a local share, mapped and subst drives,
    /// symbolic links, junctions, hard links).
    ///
    /// A file ID of 0 means "unknown": MS-FSCC requires a server whose file
    /// system has no stable ID to return 0; all ones (FILE_INVALID_FILE_ID)
    /// is treated the same way. The two identities are read moments apart
    /// within one run, never persisted, so reuse of an ID after a delete
    /// (allowed by the documentation) could at worst refuse a valid copy -
    /// it can never let the source be overwritten.
    /// </summary>
    internal sealed class FileIdentity
    {
        /// <summary>64-bit volume serial from FILE_ID_INFO; 0 if unavailable.</summary>
        public ulong IdInfoVolumeSerial { get; }

        /// <summary>128-bit file ID from FILE_ID_INFO; null if unavailable or all zero.</summary>
        public byte[] FileId128 { get; }

        /// <summary>32-bit volume serial from BY_HANDLE_FILE_INFORMATION.</summary>
        public uint VolumeSerial64 { get; }

        /// <summary>64-bit file index from BY_HANDLE_FILE_INFORMATION; 0 if unavailable.</summary>
        public ulong FileIndex64 { get; }

        /// <summary>GetFinalPathNameByHandle result; null if unavailable.</summary>
        public string FinalPath { get; }

        private FileIdentity(ulong volumeSerial128, byte[] fileId128, uint volumeSerial64, ulong fileIndex64, string finalPath)
        {
            IdInfoVolumeSerial = volumeSerial128;
            FileId128 = fileId128;
            VolumeSerial64 = volumeSerial64;
            FileIndex64 = fileIndex64;
            FinalPath = finalPath;
        }

        public bool HasFileId => FileId128 != null || FileIndex64 != 0;

        public static FileIdentity FromHandle(SafeFileHandle handle)
        {
            ulong vol128 = 0;
            byte[] id128 = null;
            if (NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileIdInfoClass,
                    out NativeMethods.FILE_ID_INFO idInfo, (uint)Marshal.SizeOf(typeof(NativeMethods.FILE_ID_INFO))))
            {
                if (idInfo.FileId != null && idInfo.FileId.Any(b => b != 0) && idInfo.FileId.Any(b => b != 0xFF))
                {
                    vol128 = idInfo.VolumeSerialNumber;
                    id128 = idInfo.FileId;
                }
            }

            uint vol64 = 0;
            ulong idx64 = 0;
            if (NativeMethods.GetFileInformationByHandle(handle, out NativeMethods.BY_HANDLE_FILE_INFORMATION info))
            {
                vol64 = info.VolumeSerialNumber;
                idx64 = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                // ReFS reports FILE_INVALID_FILE_ID (all ones) when the ID does
                // not fit 64 bits. Every such file would compare equal, so it
                // counts as unknown, like 0.
                if (idx64 == ulong.MaxValue)
                    idx64 = 0;
            }

            return new FileIdentity(vol128, id128, vol64, idx64, GetFinalPath(handle));
        }

        /// <summary>
        /// Opens <paramref name="path"/> for attribute access only and reads its
        /// identity. Returns null, with the Win32 error in
        /// <paramref name="win32Error"/>, if the file cannot be opened at all.
        /// </summary>
        public static FileIdentity FromPath(string path, out int win32Error)
        {
            using (var handle = NativeMethods.CreateFile(path, NativeMethods.FILE_READ_ATTRIBUTES,
                       NativeMethods.FILE_SHARE_ALL, IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return null;
                }
                win32Error = 0;
                return FromHandle(handle);
            }
        }

        /// <summary>
        /// Same when both report the same volume and file ID. The 128-bit ID is
        /// used when both sides have it (ReFS needs it: its 64-bit index is not
        /// unique); otherwise the 64-bit index. Without an ID on both sides the
        /// resolved final paths are compared, and <paramref name="usedFallback"/>
        /// is set so the caller can say the identity check was not possible.
        /// </summary>
        public static SameFileVerdict Compare(FileIdentity a, FileIdentity b, out bool usedFallback)
        {
            usedFallback = false;

            if (a.FileId128 != null && b.FileId128 != null)
            {
                return a.IdInfoVolumeSerial == b.IdInfoVolumeSerial && a.FileId128.SequenceEqual(b.FileId128)
                    ? SameFileVerdict.Same
                    : SameFileVerdict.Different;
            }

            if (a.FileIndex64 != 0 && b.FileIndex64 != 0)
            {
                return a.VolumeSerial64 == b.VolumeSerial64 && a.FileIndex64 == b.FileIndex64
                    ? SameFileVerdict.Same
                    : SameFileVerdict.Different;
            }

            usedFallback = true;
            if (a.FinalPath != null && b.FinalPath != null &&
                string.Equals(a.FinalPath, b.FinalPath, StringComparison.OrdinalIgnoreCase))
                return SameFileVerdict.Same;
            return SameFileVerdict.Different;
        }

        /// <summary>
        /// Volume serial and file ID as one string for the checkpoint; null when
        /// the file system reports no ID. The two ID kinds carry a prefix, so a
        /// 128-bit ID never equals a 64-bit one by accident.
        /// </summary>
        public string ToPersistentId()
        {
            if (FileId128 != null)
                return "128:" + IdInfoVolumeSerial.ToString("X16") + ":" + BitConverter.ToString(FileId128).Replace("-", "");
            if (FileIndex64 != 0)
                return "64:" + VolumeSerial64.ToString("X8") + ":" + FileIndex64.ToString("X16");
            return null;
        }

        public override string ToString()
        {
            if (FileId128 != null)
                return "vol=" + IdInfoVolumeSerial.ToString("X16") + " id=" + BitConverter.ToString(FileId128).Replace("-", "");
            if (FileIndex64 != 0)
                return "vol=" + VolumeSerial64.ToString("X8") + " idx=" + FileIndex64.ToString("X16");
            return "no file id, path=" + (FinalPath ?? "?");
        }

        private static string GetFinalPath(SafeFileHandle handle)
        {
            var sb = new StringBuilder(512);
            uint len = NativeMethods.GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, 0);
            if (len == 0)
                return null;
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 1);
                len = NativeMethods.GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, 0);
                if (len == 0 || len >= sb.Capacity)
                    return null;
            }
            return sb.ToString();
        }
    }
}
