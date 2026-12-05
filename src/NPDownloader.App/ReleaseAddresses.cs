using System;

namespace NPDownloader.App
{
    internal static class ReleaseAddresses
    {
        private const string PublicRoot = "https://storage.newfires.top/";
        private const string BanjianPreviewCatalog = PublicRoot + "banjian/preview/banjian-installer.json";

        internal static string? ToolsCatalog(string? configured) =>
            Resolve(configured, PublicRoot + "npedutools/software.json");

        internal static string? ConsoleManifest(string? configured) =>
            Resolve(configured, PublicRoot + "npeduconsole/console-release.json");

        internal static string? BanjianManifest(string? configured) =>
            Resolve(configured, BanjianPreviewCatalog);

        internal static Uri? BanjianPreviewPage(string? configured) =>
            string.Equals(BanjianManifest(configured), BanjianPreviewCatalog, StringComparison.Ordinal)
                ? new Uri("https://github.com/tempChanghong/Banjian/releases")
                : null;

        internal static Uri? SelfUpgradeManifest(string? configured)
        {
            string? address = Resolve(configured, PublicRoot + "npdownloader/stable/latest.json");
            return Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
                url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
                url.AbsolutePath.EndsWith("/stable/latest.json", StringComparison.Ordinal) ? url : null;
        }

        private static string? Resolve(string? configured, string defaultAddress)
        {
            if (string.IsNullOrWhiteSpace(configured)) return defaultAddress;
            return string.Equals(configured, "disabled", StringComparison.OrdinalIgnoreCase) ? null : configured;
        }
    }
}
