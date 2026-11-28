using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NPDownloader.Core
{
    internal sealed class WindowsFileLease : IDisposable
    {
        private const uint ReadDataAndAttributes = 0x81, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        private readonly Stack<SafeFileHandle> _directories = new Stack<SafeFileHandle>();

        internal WindowsFileLease(string directory)
        {
            directory = FileSafety.DirectoryPath(directory);
            var ancestry = new Stack<string>();
            for (var path = directory; Path.GetDirectoryName(path) != null; path = Path.GetDirectoryName(path))
                ancestry.Push(path);
            try
            {
                foreach (string path in ancestry)
                    _directories.Push(Open(path, FileShare.ReadWrite, true));
            }
            catch { Dispose(); throw; }
        }

        internal static SafeFileHandle ProtectFile(string path) => Open(path, FileShare.Read, false);

        internal static void MarkInternetDownload(string path)
        {
            const uint write = 0x40000000, createAlways = 2;
            using var streamHandle = CreateFile(path + ":Zone.Identifier", write, (uint)FileShare.Read,
                IntPtr.Zero, createAlways, OpenReparsePoint, IntPtr.Zero);
            if (streamHandle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            using var stream = new FileStream(streamHandle, FileAccess.Write);
            var marker = FileSafety.Utf8.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            stream.Write(marker, 0, marker.Length);
            stream.Flush(true);
        }

        private static SafeFileHandle Open(string path, FileShare sharing, bool directory)
        {
            var handle = CreateFile(path, ReadDataAndAttributes, (uint)sharing, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            if (!GetFileInformationByHandle(handle, out var information) ||
                (information.Attributes & FileAttributes.ReparsePoint) != 0 ||
                ((information.Attributes & FileAttributes.Directory) != 0) != directory)
            {
                handle.Dispose();
                throw new UpdateException("UNSAFE_LOCATION");
            }
            return handle;
        }

        public void Dispose()
        {
            while (_directories.Count != 0) _directories.Pop().Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            internal uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    }
}
