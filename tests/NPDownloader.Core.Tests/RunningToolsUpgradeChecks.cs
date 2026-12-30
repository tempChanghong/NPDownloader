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
        string Runtime(params (string, string, int, int, int)[] instances) => WindowsLocalSoftware.ClassifyRuntime(home, 7, instances);
        var app = ("NPEduTools.App", Path.Combine(home, @"app\NPEduTools.App.exe"), 7, 11, 1);
        var host = ("NPEduTools.Host", Path.Combine(home, @"app\host\NPEduTools.Host.exe"), 7, 12, 1);
        Check(Runtime() is null && Runtime(app, host) == WindowsLocalSoftware.RunningHint, "idle or owned pair misclassified");
        var probe = (host.Item1, host.Item2, 7, 13, 12);
        Check(Runtime(app, probe, host, (host.Item1, host.Item2, 7, 14, 12)) == WindowsLocalSoftware.RunningHint,
            "ClassIsland child processes were counted as duplicate Host instances");
        foreach (var hint in new[] { Runtime(app), Runtime(host), Runtime(app, host, host),
            Runtime(app, host, (host.Item1, host.Item2, 7, 13, 1)), Runtime(app, host, probe, (host.Item1, host.Item2, 7, 14, 13)),
            Runtime(app, (host.Item1, host.Item2, 8, 12, 1)), Runtime(app, (host.Item1, null, 7, 12, 1)),
            Runtime(host, (app.Item1, home + @"-copy\app\NPEduTools.App.exe", 7, 11, 1)) })
            Check(hint == WindowsLocalSoftware.RuntimeHint, "ambiguous runtime permitted automatic handoff");
        Check(Runtime(app, host, ("NPEduTools.Recorder", "recorder.exe", 7, 15, 1))?.Contains("录制") == true,
            "active recording tool not identified");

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
        var id = Guid.NewGuid();
        var traced = WindowsLocalSoftware.CreateInstallStartInfo(signed.InstallerPath, installed, null, true, id);
        Check(traced.Arguments.Contains(" /NPUPGRADEID=" + id.ToString("N")) &&
            !WindowsLocalSoftware.CreateInstallStartInfo(signed.InstallerPath, installed, null, false, id).Arguments.Contains("NPUPGRADEID"),
            "diagnostics must belong to an opted-in upgrade");
        Check(WindowsLocalSoftware.PreparationFailure(id, Guid.NewGuid().ToString("N") + ":BUSY") == null &&
            WindowsLocalSoftware.PreparationFailure(id, id.ToString("N") + ":COMPLETE") == null &&
            WindowsLocalSoftware.PreparationFailure(id, id.ToString("N") + ":BUSY\nsecret") == null,
            "a stale, successful or untrusted receipt influenced failure guidance");
        var same = new InnoInstallation(root, New);
        Check(!WindowsLocalSoftware.CheckInstallHandoff(new LocalInstallation("INSTALLED", same, null, "UNMANAGED", true), same, signed),
            "same-version repair requested a running upgrade");
        Reject(() => WindowsLocalSoftware.CheckInstallHandoff(new LocalInstallation("INSTALLED", same,
            WindowsLocalSoftware.RunningHint, "UNMANAGED", true), same, signed), "same-version repair stopped a running classroom");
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
        Check(snapshot.WaitingForToolsExit && !snapshot.CanStartInstall && legacyInstall.Message.Contains("本机旧版") &&
            platform.InstallRequests == 0, "legacy Tools entered automatic shutdown or lost the manual exit guidance");
        platform.SupportsRunningUpgrade = true;
        snapshot = await service.ReadAsync(token);
        var legacyPackage = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(snapshot.CanStartInstall && legacyPackage.Message.Contains("安装包不支持") && platform.InstallRequests == 0,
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
        Check(local.UpgradeDiagnostic.Contains("本地导入") && local.UpgradeDiagnostic.Contains("SETUP_201"),
            "import lost its source and recovery code");
        platform.SeedRegisteredInstallation();
        platform.InstallExit = 0;
        int probes = 0;
        foreach (var (stage, guidance) in new[] { ("BUSY", "录课"), ("POLICY", "管理验证"),
            ("DRAFT", "ClassIsland"), ("WINDOW", "窗口"), ("RECORDING", "录像"),
            ("STUDY", "自习"), ("ACTIVITY", "课堂操作"), ("RUNTIME", "会话"),
            ("RECOVERY", "守护恢复"), ("SNAPSHOT", "占用"), ("NO_REPLY", "原桌面"), ("EXPIRED", "重新发起"), ("EXIT_TIMEOUT", "未及时退出"),
            ("TIMEOUT", "超时"), ("UNAVAILABLE", "原桌面"), ("CHECK_RELEASE", "组件") })
        {
            probes = 0;
            bool late = stage is "RECOVERY" or "CHECK_RELEASE" or "EXIT_TIMEOUT" or "SNAPSHOT";
            service.ReadHostVersionAsync = _ => { probes++; return Task.FromResult(New); };
            platform.HandoffFailure = WindowsLocalSoftware.PreparationFailure(id, id.ToString("N") + ":" + stage);
            var failed = await service.InstallAsync(snapshot.Latest, Old, progress, token);
            Check(failed.Outcome == LocalSoftwareOutcome.NeedsInspection && failed.Message.Contains(guidance) &&
                failed.UpgradeDiagnostic.Contains("LOCAL_UPGRADE_" + stage) && failed.ObservedVersion == Old,
                "handoff lost its reason or installed on " + stage);
            int requests = platform.InstallRequests;
            Check(probes == (late ? 1 : 0) && (!late || failed.HostReady == false), "wrong Host accepted on rollback");
            service.ReadHostVersionAsync = _ => { probes++; return Task.FromResult(Old); };
            var inspected = await service.RecheckAsync(failed, token);
            Check(!inspected.Succeeded && inspected.Message.Contains(guidance) && (!late || inspected.HostReady == true) &&
                platform.InstallRequests == requests && probes == (late ? 2 : 0), "inspection repeated or lost a failed handoff");
        }
        probes = 0;
        service.ReadHostVersionAsync = _ => { probes++; return Task.FromResult(New); };
        platform.HandoffFailure = null;
        platform.InstallExit = 7;
        var generic = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(!generic.Succeeded && generic.Message.Contains("未返回具体") && probes == 0,
            "older Setup was assigned a fabricated classroom failure");
        platform.InstallExit = 0;
        var confirmed = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        Check(confirmed.Succeeded && !confirmed.RestartUnconfirmed && probes == 1 &&
            confirmed.UpgradeDiagnostic.Contains("在线更新") && confirmed.UpgradeDiagnostic.Contains("HOST_OK"),
            "verified running update did not check the restored Host");
        foreach (var version in new[] { Old, null, "canceled", New })
        {
            platform.SeedRegisteredInstallation();
            platform.InstallExit = version == New ? WindowsLocalSoftware.RestartUnconfirmedExitCode : 0;
            service.ReadHostVersionAsync = _ => version switch
            {
                null => throw new TimeoutException(),
                "canceled" => throw new OperationCanceledException(),
                _ => Task.FromResult(version)
            };
            var result = await service.InstallAsync(snapshot.Latest, Old, progress, token);
            Check(result.Succeeded && result.RestartUnconfirmed && result.Message.Contains("无需重复安装"),
                "stale Host, timeout or incomplete task restoration was presented as a clean restart");
            if (result.HostReady == false)
            {
                int requests = platform.InstallRequests;
                service.ReadHostVersionAsync = _ => Task.FromResult(New);
                platform.ToolsRunning = false;
                var missingPair = await service.RecheckAsync(result, token);
                Check(missingPair.RestartUnconfirmed && platform.InstallRequests == requests,
                    "a pipe reply without the desktop pair cleared a restart warning");
                platform.ToolsRunning = true;
                var rechecked = await service.RecheckAsync(result, token);
                Check(rechecked.Succeeded && !rechecked.RestartUnconfirmed && result.RestartUnconfirmed &&
                    rechecked.UpgradeDiagnostic.Contains("HOST_OK") && !rechecked.UpgradeDiagnostic.Contains("HOST_PENDING") &&
                    platform.InstallRequests == requests, "slow Host recovery should clear only the pipe warning without reinstalling");
            }
        }
        platform.SeedRegisteredInstallation();
        platform.InstallExit = WindowsLocalSoftware.RestartUnconfirmedExitCode;
        service.ReadHostVersionAsync = _ => throw new TimeoutException();
        var bothPending = await service.InstallAsync(snapshot.Latest, Old, progress, token);
        int previousRequests = platform.InstallRequests;
        service.ReadHostVersionAsync = _ => Task.FromResult(New);
        var onlyTasksPending = await service.RecheckAsync(bothPending, token);
        Check(onlyTasksPending.RestartUnconfirmed && onlyTasksPending.HostReady == true &&
            onlyTasksPending.Message.Contains("登录启动登记") && platform.InstallRequests == previousRequests,
            "a late matching pipe reply must not clear Setup's original desktop/task warning");
        Console.WriteLine("PASS running Tools upgrades negotiate verified cloud/local handoff, correlated errors, restored Host and busy gates.");
    }
}
