using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;
using NPDownloader.Core;

internal static partial class Program
{
    private const string ConsoleRegistration = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NovarkPower.NPEduConsole.CurrentUser_is1";
    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string InstallPath => Path.Combine(LocalData, "Programs", "NPEduConsole");
    private static string ConsoleSettings => Path.Combine(LocalData, "NPEduConsole");
    private static string OperationPath => Path.Combine(LocalData, "NPDownloader", "SoftwareCenter", "Console");
    private static string AttemptFile => Path.Combine(OperationPath, "attempt.json");
    private static string NativeLog => Path.Combine(OperationPath, "uninstall.log");
    private static string ServerFile => Path.Combine(ConsoleSettings, "last-server.txt");
    private static string RequestFile => Path.Combine(ConsoleSettings, "staff-configuration-requests", "guest-fixture.json");

    private static int RunUninstallFixture(string[] args)
    {
        if (args.Length != 3) return 2;
        var identity = WindowsIdentity.GetCurrent();
        try
        {
            VerifyGuest(identity);
            string media = Path.GetFullPath(args[1]);
            _output = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(_output);
            if (args[0] == "--uninstall-partner-install" || args[0] == "--uninstall-partner-check")
            {
                if (args[0] == "--uninstall-partner-install") InstallConsole(media, "partner");
                CapturePartnerState(identity, media);
            }
            else
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
                var completion = args[0] switch
                {
                    "--uninstall-actor" => RunUninstallActor(media),
                    "--uninstall-run" => VerifyUninstallLifecycle(media, identity),
                    _ => throw new ArgumentException("Unexpected uninstall harness mode.")
                };
                var frame = new DispatcherFrame();
                completion.ContinueWith(_ => app.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                Dispatcher.PushFrame(frame);
                completion.GetAwaiter().GetResult();
            }
            Save("PASSED", identity);
            return 0;
        }
        catch (Exception error)
        {
            if (_output is not null) Save("FAILED", identity, error.ToString());
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { CloseCard(); }
    }

    private static ConsoleDownloadService OfflineConsole(string media) => new(null,
        () => throw new InvalidOperationException("This uninstall fixture should not access the network."),
        Path.Combine(media, "bundled"), File.ReadAllText(Path.Combine(media, "publisher.xml")));

    private static void InstallConsole(string media, string profileName)
    {
        Check(!Directory.Exists(InstallPath) && !Directory.Exists(ConsoleSettings), "clean profile before real Console install");
        string setup = Path.Combine(media, "NPEduConsole-0.99.0-win-x64-setup.exe");
        using var installer = Process.Start(new ProcessStartInfo(setup, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=\"" +
            Path.Combine(_output, "console-install.log") + "\"") { UseShellExecute = false });
        Check(installer.WaitForExit(90000) && installer.ExitCode == 0, "real Console installer completed under standard user");
        Directory.CreateDirectory(Path.GetDirectoryName(RequestFile));
        File.WriteAllText(ServerFile, "https://127.0.0.1:1/" + profileName);
        File.WriteAllText(RequestFile, "{\"fixture\":\"" + profileName + "\"}");
    }

    private static void CapturePartnerState(WindowsIdentity user, string media)
    {
        var service = OfflineConsole(media).Installer;
        var install = service.ReadLocal();
        Check(install.State == "INSTALLED" && install.Version == DisplayNext &&
            service.PreviewUninstall().Target?.WindowsUser == user.Name, "partner has its own actual registered Console install");
        using var entry = Registry.CurrentUser.OpenSubKey(ConsoleRegistration);
        File.WriteAllText(Path.Combine(_output, "partner-state.json"), new JavaScriptSerializer().Serialize(new
        {
            user = user.Name, sid = user.User.Value, path = InstallPath, install.Version,
            registryVersion = entry.GetValue("DisplayVersion"), registration = entry.GetValue("UninstallString"),
            executable = Digest(Path.Combine(InstallPath, AppFile)), server = Digest(ServerFile), request = Digest(RequestFile)
        }));
    }

    private static async Task VerifyUninstallLifecycle(string media, WindowsIdentity identity)
    {
        InstallConsole(media, "primary");
        var service = OfflineConsole(media);
        var installer = service.Installer;
        Check(installer.ReadLocal().Version == DisplayNext, "primary profile sees its own installed version");
        string appDigest = Digest(Path.Combine(InstallPath, AppFile));
        string serverDigest = Digest(ServerFile);
        string requestDigest = Digest(RequestFile);

        string portableZip = Path.Combine(_output, "saved-portable.zip");
        var saved = await service.SaveBuiltInAsync(portableZip, new Progress<int>(), CancellationToken.None);
        Check(saved.Succeeded && Digest(portableZip) == Digest(Path.Combine(media, "bundled", "NPEduConsole.zip")),
            "real portable ZIP was saved before uninstall");
        string zipDigest = Digest(portableZip);
        string portable = Path.Combine(LocalData, "ConsoleUninstallFixture-portable");
        ZipFile.ExtractToDirectory(portableZip, portable);

        using var portableApp = StartConsoleWindow(Path.Combine(portable, AppFile));
        try
        {
            using (var active = StartConsoleWindow(Path.Combine(InstallPath, AppFile)))
            {
                try
                {
                    ShowCard(service);
                    await OpenUninstallPreview();
                    await Wait(() => !_card.IsBusy && Text("FeedbackText").Contains("正在运行"), "installed app busy refusal");
                    Check(!File.Exists(AttemptFile) && !File.Exists(NativeLog) && Digest(Path.Combine(InstallPath, AppFile)) == appDigest &&
                        !active.HasExited, "running installed app blocks launch and is left intact");
                    Capture("busy-700");
                    CloseCard();
                }
                finally { CloseConsoleWindow(active); }
            }

            ShowCard(service);
            await OpenUninstallPreview();
            await Wait(() => ConfirmButton().IsVisible, "same-card confirmation");
            Check(!Primary().IsVisible && !MoreButton().IsVisible && !((ToggleButton)_card.FindName("PortableToggle")).IsVisible,
                "confirmation replaces the existing action row");
            Check(Text("UninstallTargetText").Contains(identity.Name) && Text("UninstallTargetText").Contains(DisplayNext) &&
                !ConfirmButton().IsDefault, "confirmation names exact Windows user and installed version");
            Capture("confirmation-700");
            Capture("confirmation-1024", wide: true);
            Click((Button)_card.FindName("CancelUninstallButton"));
            await Wait(() => !ConfirmButton().IsVisible, "cancel confirmation");
            Check(!File.Exists(AttemptFile) && !File.Exists(NativeLog), "cancel creates no native attempt");

            await OpenUninstallPreview();
            await Wait(() => ConfirmButton().IsVisible, "stale-target preview");
            using (var entry = Registry.CurrentUser.OpenSubKey(ConsoleRegistration, writable: true))
            {
                string original = (string)entry.GetValue("UninstallString");
                try
                {
                    entry.SetValue("UninstallString", "\"" + Path.Combine(portable, AppFile) + "\"");
                    Click(ConfirmButton());
                    await Wait(() => !_card.IsBusy && Text("FeedbackText").Contains("已变化"), "stale target rejected");
                    Check(!File.Exists(AttemptFile) && !File.Exists(NativeLog) && !portableApp.HasExited,
                        "changed HKCU uninstall command outside the fixed install directory never executes");
                }
                finally { entry.SetValue("UninstallString", original); }
            }
            CloseCard();

            string actorOutput = Path.Combine(_output, "actor");
            using (var actor = Process.Start(new ProcessStartInfo(typeof(Program).Assembly.Location,
                "--uninstall-actor \"" + media + "\" \"" + actorOutput + "\"") { UseShellExecute = false, CreateNoWindow = true }))
            {
                try
                {
                    string beforeClose = null;
                    await Wait(() =>
                    {
                        if (actor.HasExited) throw new InvalidOperationException("Uninstall card actor exited before native handoff.");
                        beforeClose = ReadNativeLog();
                        return File.Exists(AttemptFile) && beforeClose.Contains("/SECONDPHASE=");
                    }, "original Inno second phase");
                    string original = File.ReadAllText(AttemptFile);
                    File.WriteAllText(Path.Combine(_output, "original-attempt.json"), original);
                    File.WriteAllText(Path.Combine(_output, "before-close.log"), beforeClose);
                    Check(beforeClose.Split('\n').Count(line => line.Contains("/SECONDPHASE=")) == 1 &&
                        !beforeClose.Contains("Log closed."), "closed its original card process while Inno phase two was still active");
                    actor.Kill();
                    Check(actor.WaitForExit(12000), "original Downloader card process exited before showing a result");

                    ShowCard(service);
                    await Wait(() => Primary().IsEnabled && Label() == "核对本机", "reopen displays original pending receipt");
                    Check(File.ReadAllText(AttemptFile).Contains(AttemptId(original)) && !UninstallButton().IsVisible,
                        "reopen kept the same operation ID and offered no duplicate uninstall");
                    Capture("pending-700");

                    var clock = Stopwatch.StartNew();
                    while (installer.ReadLocal().Pending && clock.Elapsed < TimeSpan.FromSeconds(20))
                    {
                        if (Primary().IsEnabled && Label() == "核对本机") Click(Primary());
                        await Task.Delay(180);
                    }
                    await Wait(() => !_card.IsBusy, "read-only reconciliation");
                    var reconciled = installer.ReadLocal();
                    string native = ReadNativeLog();
                    File.WriteAllText(Path.Combine(_output, "original-uninstall.log"), native);
                    Check(reconciled.State == "NOT_INSTALLED" && !reconciled.Pending &&
                        Text("FeedbackText").Contains("已核实卸载") && !UninstallButton().IsVisible,
                        "read-only verification resolved original operation with native completion evidence");
                    Check(native.Split('\n').Count(line => line.Contains("/SECONDPHASE=")) == 1 && native.Contains("Log closed."),
                        "exactly one native uninstall command completed across process restart");
                    Check(!Directory.Exists(InstallPath) && Registry.CurrentUser.OpenSubKey(ConsoleRegistration) is null,
                        "only the current user's installed registration and files are gone");
                    Check(!portableApp.HasExited && Digest(portableZip) == zipDigest &&
                        Digest(ServerFile) == serverDigest && Digest(RequestFile) == requestDigest,
                        "school server, pending request and portable ZIP hashes remained unchanged; portable app kept running");
                    Capture("uninstalled-700");
                }
                finally
                {
                    if (!actor.HasExited) { actor.Kill(); actor.WaitForExit(12000); }
                }
            }
        }
        finally { CloseConsoleWindow(portableApp); }
    }

    private static async Task RunUninstallActor(string media)
    {
        ShowCard(OfflineConsole(media));
        await OpenUninstallPreview();
        await Wait(() => ConfirmButton().IsVisible, "child original confirmation");
        Click(ConfirmButton());
        await Task.Delay(TimeSpan.FromSeconds(30));
        throw new TimeoutException("The parent did not close the original card.");
    }

    private static Button UninstallButton() => (Button)_card.FindName("UninstallActionButton");
    private static ToggleButton MoreButton() => (ToggleButton)_card.FindName("MoreToggle");

    private static async Task OpenUninstallPreview()
    {
        var more = MoreButton();
        await Wait(() => more.IsEnabled && more.IsVisible, "installed card has the More action");
        Check(!UninstallButton().IsVisible, "native uninstall is tucked away before expansion");
        ((IToggleProvider)new ToggleButtonAutomationPeer(more).GetPattern(PatternInterface.Toggle)).Toggle();
        await Wait(() => UninstallButton().IsEnabled && UninstallButton().IsVisible, "expanded uninstall action");
        Click(UninstallButton());
    }
    private static Button ConfirmButton() => (Button)_card.FindName("ConfirmUninstallButton");
    private static string AttemptId(string saved) => (string)new JavaScriptSerializer()
        .Deserialize<Dictionary<string, object>>(saved)["Folder"];

    private static string ReadNativeLog()
    {
        try
        {
            using var file = new FileStream(NativeLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return ""; }
        catch (DirectoryNotFoundException) { return ""; }
        catch (IOException) { return ""; }
    }

    private delegate bool VisitWindow(IntPtr window, IntPtr state);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(IntPtr desktop, VisitWindow visitor, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static Process StartConsoleWindow(string executable)
    {
        var process = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false });
        var clock = Stopwatch.StartNew();
        while (!process.HasExited && FindConsoleWindow(process.Id) == IntPtr.Zero && clock.Elapsed < TimeSpan.FromSeconds(25))
            Thread.Sleep(100);
        Check(!process.HasExited && FindConsoleWindow(process.Id) != IntPtr.Zero, "real Console window opened from " + executable);
        return process;
    }

    private static void CloseConsoleWindow(Process process)
    {
        if (process.HasExited) return;
        IntPtr window = FindConsoleWindow(process.Id);
        Check(window != IntPtr.Zero && PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero) && process.WaitForExit(12000),
            "test-only Console window closed normally");
    }

    private static IntPtr FindConsoleWindow(int pid)
    {
        IntPtr result = IntPtr.Zero;
        var caption = new StringBuilder(128);
        EnumDesktopWindows(GetThreadDesktop(GetCurrentThreadId()), (window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != pid || GetWindowText(window, caption, caption.Capacity) == 0 ||
                !caption.ToString().StartsWith("NPEduConsole ", StringComparison.Ordinal)) return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }
}
