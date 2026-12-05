using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task VerifyRunningToolsUpgradeAsync(string home, RSA key, Release old, Release legacyTarget)
    {
        // Save an inert PE with a real FileDescription resource so both Windows' version reader
        // and the exact executable bytes covered by the release signature are exercised.
        const string fixtureFile = "running-upgrade-fixture.dll";
        string fixtureDescription = "NPEduTools Setup - Local Upgrade 1".PadRight(60, ' ');
        var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("RunningUpgradeFixture"),
            AssemblyBuilderAccess.RunAndSave, home);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyTitleAttribute).GetConstructor(new[] { typeof(string) }),
            new object[] { fixtureDescription }));
        assembly.DefineVersionInfoResource();
        assembly.DefineDynamicModule("Fixture", fixtureFile);
        assembly.Save(fixtureFile);
        var target = new Release(Path.Combine(home, "running-tools-target"), New, key, extra: true,
            File.ReadAllBytes(Path.Combine(home, fixtureFile)));
        using var signed = new PackageVerifier(key.ToXmlString(false)).Verify(target.Folder);
        Check(FileVersionInfo.GetVersionInfo(signed.InstallerPath).FileDescription == fixtureDescription &&
            signed.SupportsRunningUpgrade, "the verified PE did not accept the fixed-width Inno version description");

        string root = Path.Combine(home, "running-tools-install");
        var platform = new LocalPlatform(root, old, target) { ToolsRunning = true };
        platform.SeedRegisteredInstallation();
        var installed = platform.Inspect().Installation;
        var launch = WindowsLocalSoftware.CreateInstallStartInfo(signed.InstallerPath, installed, null, true);
        Check(launch.UseShellExecute && launch.Verb == "runas" && launch.Arguments.Contains(" /NOCLOSEAPPLICATIONS") &&
            launch.Arguments.EndsWith(" /NPLOCALUPGRADE=1", StringComparison.Ordinal) &&
            launch.Arguments.Contains(" /DIR=\"" + installed.Root + "\""),
            "compatible upgrade did not preserve elevation, original install path and native busy checks");
        Check(!WindowsLocalSoftware.CreateInstallStartInfo(signed.InstallerPath, null, null, true).Arguments.Contains("/NPLOCALUPGRADE"),
            "first install opted into the running upgrade handshake");

        const string catalog = "https://pilot.example.invalid/running-tools.json";
        const string bundle = "https://pilot.example.invalid/running-tools.npupdate.zip";
        byte[] package = Bundle(legacyTarget);
        bool becameBusy = false;
        var service = new LocalSoftwareService(catalog, key.ToXmlString(false), Path.Combine(home, "running-tools-cache"), platform,
            () => new FixtureTransport((request, token) =>
            {
                if (request.RequestUri.AbsoluteUri == catalog)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(new JavaScriptSerializer().Serialize(new
                        { releases = new[] { new { version = New, url = bundle, sha256 = Hash(package), sizeBytes = package.Length } } }))
                    });
                if (becameBusy) platform.Blocked = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
            }));
        var token = CancellationToken.None;
        var progress = new CaptureProgress<int>();

        var snapshot = await service.ReadAsync(token);
        var legacyInstall = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(snapshot.WaitingForToolsExit && !snapshot.CanStartInstall && legacyInstall.Message.Contains("完整退出") &&
            platform.InstallRequests == 0, "legacy Tools entered automatic shutdown or lost the manual exit guidance");
        platform.SupportsRunningUpgrade = true;
        snapshot = await service.ReadAsync(token);
        var legacyPackage = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(snapshot.CanStartInstall && legacyPackage.Message.Contains("完整退出") && platform.InstallRequests == 0,
            "old target enrolled in automatic shutdown");

        package = Bundle(target);
        snapshot = await service.ReadAsync(token);
        becameBusy = true;
        Check(!(await service.InstallAsync(snapshot.Latest, Old, progress, token)).Succeeded && platform.InstallRequests == 0,
            "another maintenance operation appearing during download did not stop the installer");
        becameBusy = platform.Blocked = false;
        Check(!(await service.UninstallAsync(Old, token)).Succeeded && platform.Uninstalls == 0,
            "automatic upgrade also unblocked uninstall");
        platform.DeclineWindows = true;
        Check((await service.InstallAsync(snapshot.Latest, Old, progress, token)).Outcome == LocalSoftwareOutcome.CanceledBeforeNative &&
            platform.LastLocalUpgrade && platform.InstallRequests == 1 && platform.Installs == 0,
            "UAC cancel triggered installation or retried the handoff");
        platform.DeclineWindows = false;
        platform.InstallExit = WindowsLocalSoftware.RestartUnconfirmedExitCode;
        platform.HideRegistrationAfterInstall = true;
        var unverified = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(unverified.Outcome == LocalSoftwareOutcome.NeedsInspection && !unverified.RestartUnconfirmed &&
            platform.LastLocalUpgrade && platform.Installs == 1 && platform.InstallRequests == 2,
            "the installer exit code claimed that an unverified update was complete");
        platform.HideRegistrationAfterInstall = platform.Unknown = false;
        var recovered = await service.RecheckAsync(unverified, token);
        Check(recovered.Succeeded && recovered.RestartUnconfirmed && recovered.ObservedVersion == New &&
            recovered.Message.Contains("请打开 NPEduTools") && platform.InstallRequests == 2,
            "rechecking did not reconcile installed files and retain the original restart warning without relaunching");

        platform.SeedRegisteredInstallation();
        string media = Path.Combine(home, "running-tools.npupdate.zip");
        File.WriteAllBytes(media, package);
        using var preview = (await service.PreviewLocalUpdateAsync(media, Old, progress, token)).Preview;
        Check(preview?.SupportsRunningUpgrade == true, "compatible local package did not expose verified upgrade capability");
        var local = await service.InstallLocalUpdateAsync(preview, token);
        Check(local.Succeeded && local.RestartUnconfirmed && local.ObservedVersion == New &&
            platform.LastLocalUpgrade && platform.Installs == 2 && platform.InstallRequests == 3,
            "the compatible local update did not reach the same handoff and verify installed files despite an unconfirmed restart");
        Console.WriteLine("PASS running Tools upgrades negotiate verified cloud/local installer handoff and preserve UAC, legacy and busy gates.");
    }
}
