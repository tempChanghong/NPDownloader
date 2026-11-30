#if DEBUG
using System;
using System.Net.Http;

namespace NPDownloader.Core
{
    public static class OfflineDebugSoftware
    {
        public static LocalSoftwareService Tools(string cachePath) =>
            new(null, null, cachePath, new InertPlatform(), NoNetwork);

        public static ConsoleDownloadService Console() => new(null, NoNetwork);

        private static HttpMessageHandler NoNetwork() =>
            throw new InvalidOperationException("The offline debugger does not open network connections.");

        private sealed class InertPlatform : ILocalSoftwarePlatform
        {
            public LocalInstallation Inspect() => new("NOT_INSTALLED");

            public int Install(VerifiedRelease release, InnoInstallation original, Action starting, Action started) =>
                throw new InvalidOperationException("Installation is unavailable in the offline debugger.");

            public int Uninstall(InnoInstallation installation, Action starting, Action started, Guid? uninstallAttempt = null) =>
                throw new InvalidOperationException("Uninstallation is unavailable in the offline debugger.");

            public void Open(InnoInstallation installation) =>
                throw new InvalidOperationException("Launching installed software is unavailable in the offline debugger.");
        }
    }
}
#endif
