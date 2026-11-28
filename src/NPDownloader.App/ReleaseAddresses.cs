using System;

namespace NPDownloader.App
{
    internal static class ReleaseAddresses
    {
        private const string PublicRoot = "https://storage.newfires.top/";

        internal static string? ToolsCatalog(string? configured) =>
            Resolve(configured, PublicRoot + "npedutools/software.json");

        internal static string? ConsoleManifest(string? configured) =>
            Resolve(configured, PublicRoot + "npeduconsole/console-release.json");

        private static string? Resolve(string? configured, string defaultAddress)
        {
            if (string.IsNullOrWhiteSpace(configured)) return defaultAddress;
            return string.Equals(configured, "disabled", StringComparison.OrdinalIgnoreCase) ? null : configured;
        }
    }
}
