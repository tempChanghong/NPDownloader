using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NPDownloader.Core;

namespace NPDownloader.App
{
    internal static class HostPipePeer
    {
        private const uint QueryLimitedInformation = 0x1000;
        private const uint StillActive = 259;

        internal static SafeProcessHandle Authenticate(SafePipeHandle pipe, int session)
        {
            try
            {
                var expectedPath = InnoInstallation.Detect()?.GetHostExecutablePath();
                if (expectedPath is null || !WindowsInstallAccess.IsProtectedFile(expectedPath))
                    throw new UpdatePipeException("HOST_UNVERIFIED");
                return MatchProcess(pipe, session, expectedPath);
            }
            catch (Exception error) when (error is UpdateException or IOException or UnauthorizedAccessException or
                SecurityException or ArgumentException or NotSupportedException or InvalidOperationException or EntryPointNotFoundException)
            {
                throw new UpdatePipeException("HOST_UNVERIFIED");
            }
        }

        private static SafeProcessHandle MatchProcess(SafePipeHandle pipe, int session, string expectedPath)
        {
            if (!GetNamedPipeServerProcessId(pipe, out uint pid) || pid == 0 ||
                !GetNamedPipeServerSessionId(pipe, out uint serverSession) || serverSession != (uint)session)
                throw new UpdatePipeException("HOST_UNVERIFIED");

            var handle = OpenProcess(QueryLimitedInformation, false, pid);
            bool authenticated = false;
            try
            {
                var image = new StringBuilder(32768);
                int length = image.Capacity;
                authenticated = !handle.IsInvalid && QueryFullProcessImageName(handle, 0, image, ref length) &&
                    string.Equals(Path.GetFullPath(image.ToString()), expectedPath, StringComparison.OrdinalIgnoreCase) &&
                    GetExitCodeProcess(handle, out uint exitCode) && exitCode == StillActive &&
                    GetNamedPipeServerProcessId(pipe, out uint checkedPid) && checkedPid == pid;
                if (!authenticated) throw new UpdatePipeException("HOST_UNVERIFIED");
                return handle;
            }
            finally
            {
                if (!authenticated) handle.Dispose();
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint serverSessionId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    }
}
