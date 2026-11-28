using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static readonly List<string> Checks = new();
    private static string _output;
    private static ConsoleDownloadCard _card;
    private static Window _window;
    private const string DisplayFirst = "0.99.0-preview.1";
    private const string DisplayNext = "0.99.0";
    private const string AppFile = "NPEduConsole.App.exe";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 0 && args[0].StartsWith("--uninstall-", StringComparison.Ordinal))
            return RunUninstallFixture(args);
        if (args.Length != 4 || args[0] != "--isolated-guest") return 2;
        var identity = WindowsIdentity.GetCurrent();
        try
        {
            VerifyGuest(identity);
            string root = Path.GetFullPath(args[1]);
            _output = Path.GetFullPath(args[3]);
            Directory.CreateDirectory(_output);
            using var key = typeof(ConsoleDownloadCard).Assembly.GetManifestResourceStream("NPDownloader.Publisher.xml")
                ?? throw new InvalidOperationException("The packaged Downloader must carry its publisher key.");
            using var reader = new StreamReader(key);
            var publisher = reader.ReadToEnd();
            Check(publisher == File.ReadAllText(Path.Combine(root, "publisher.xml")), "packaged app carries the intended fixture publisher");
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
            var completion = RunAsync(root, Path.GetFullPath(args[2]), publisher);
            var frame = new DispatcherFrame();
            completion.ContinueWith(_ => application.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            Dispatcher.PushFrame(frame);
            completion.GetAwaiter().GetResult();
            Save("PASSED", identity);
            return 0;
        }
        catch (Exception error)
        {
            if (_output is not null) Save("FAILED", identity, error.GetBaseException().ToString());
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { CloseCard(); }
    }

    private static void VerifyGuest(WindowsIdentity identity)
    {
        if (!Environment.Is64BitProcess || identity.IsSystem || identity.Groups.Any(group => group.Value == "S-1-5-32-544"))
            throw new InvalidOperationException("Use a dedicated x64 guest standard user.");
        using var query = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
        using var machines = query.Get();
        if (!machines.Cast<ManagementBaseObject>().Any(machine => (machine["Manufacturer"] + " " + machine["Model"]).Contains("VMware")))
            throw new InvalidOperationException("This fixture starts real installers and requires the VMware guest.");
    }

    private static async Task RunAsync(string root, string downloaderSetup, string publisher)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string installedDownloader = Path.Combine(local, "NPDownloaderConsoleFixture", "installed");
        if (Directory.Exists(installedDownloader)) throw new InvalidOperationException("Use a fresh Downloader fixture profile.");
        using (var outer = Process.Start(new ProcessStartInfo(downloaderSetup,
            "/VERYSILENT /SP- /NORESTART /SUPPRESSMSGBOXES /LOG=\"" + Path.Combine(_output, "downloader-setup.log") + "\"")
            { UseShellExecute = false }))
        {
            if (!outer.WaitForExit(120000) || outer.ExitCode != 0)
                throw new InvalidOperationException("The real offline Downloader fixture setup failed.");
        }
        Check(Digest(typeof(ConsoleDownloadCard).Assembly.Location) == Digest(Path.Combine(installedDownloader, "NPDownloader.exe")) &&
            Digest(typeof(ConsoleDownloadService).Assembly.Location) == Digest(Path.Combine(installedDownloader, "NPDownloader.Core.dll")),
            "real offline Downloader setup installed the exact app and core exercised by the card fixture");
        string bundle = Path.Combine(installedDownloader, "bundled");
        string native = Path.Combine(local, "Programs", "NPEduConsole", AppFile);
        string profile = Path.Combine(local, "NPEduConsole");
        Check(!Directory.Exists(profile) && !File.Exists(native), "clean guest standard-user profile");

        int externalRequests = 0;
        var offline = new ConsoleDownloadService(null, () => { externalRequests++; throw new InvalidOperationException("Offline test made a network attempt."); }, bundle, publisher);
        Check(offline.Installer.ReadLocal().State == "NOT_INSTALLED" && offline.Installer.BuiltIn?.Version == DisplayFirst,
            "genuine built-in EXE ready and no registered install");
        var portable = Path.Combine(_output, "NPEduConsole-portable.zip");
        var export = await offline.SaveBuiltInAsync(portable, new Progress<int>(), CancellationToken.None);
        Check(export.Succeeded && Digest(portable) == Digest(Path.Combine(bundle, "NPEduConsole.zip")), "portable ZIP is independently exportable");
        ShowCard(offline);
        await Wait(() => Primary().IsEnabled && Label().Contains("安装内置"), "offline card action");
        Capture("offline-700");
        Click(Primary());
        await Wait(() => offline.Installer.ReadLocal().Version == DisplayFirst && !_card.IsBusy, "offline setup result");
        Check(externalRequests == 0 && File.Exists(native) && ConsoleSetupRelease.ReadFileVersion(native).Revision == 1,
            "card installed the real embedded preview with zero network requests");
        var oldDigest = Digest(native);
        var serverAddress = Path.Combine(profile, "last-server.txt");
        File.WriteAllText(serverAddress, "https://school-fixture.invalid/");
        var configurationHash = Digest(serverAddress);

        using var server = new LoopbackRelease(Path.Combine(root, "cloud-next"), Path.Combine(root, "loopback.pfx"));
        var online = new ConsoleDownloadService(new Uri(server.Address, "console-release.json").AbsoluteUri,
            () => new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (request, certificate, _, _) => request.RequestUri.IsLoopback &&
                    certificate is not null && certificate.GetCertHashString() == server.CertificateHash
            }, bundle, publisher);
        ShowCard(online);
        await Wait(() => Primary().IsEnabled && Label().Contains(DisplayNext), "signed update shown");
        Capture("upgrade-1024", wide: true);
        server.Corrupt = true;
        Click(Primary());
        await Wait(() => !_card.IsBusy && Text("FeedbackText").Contains("验签"), "bad signature feedback");
        Check(server.BadSignatureRequests > 0 && server.ExeRequests == 0 && Digest(native) == oldDigest &&
            online.Installer.ReadLocal().Version == DisplayFirst && !online.Installer.ReadLocal().Pending,
            "bad signature rejected after clicking an already offered version, with zero installer requests and no native write");
        Capture("bad-signature-700");

        server.Corrupt = false;
        await _card.RefreshAsync(clearFeedback: false);
        await Wait(() => Primary().IsEnabled && Label().Contains(DisplayNext), "verified update reoffered");
        Click(Primary());
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Wait(() => !_card.IsBusy && (online.Installer.ReadLocal().Version == DisplayNext ||
            !string.IsNullOrEmpty(Text("FeedbackText"))), "real cloud upgrade", 150);
        Check(online.Installer.ReadLocal().Version == DisplayNext, "Cloud update result: " + Text("FeedbackText"));
        Check(server.ExeRequests == 1 && server.BadSignatureRequests > 0 && server.Errors.Count == 0 &&
            ConsoleSetupRelease.ReadFileVersion(native).Revision == 65535 && Digest(native) != oldDigest &&
            Digest(serverAddress) == configurationHash && !online.Installer.ReadLocal().Pending,
            "card installed one signed update via pinned loopback HTTPS, at the original path with configuration intact");
        Check(Label().Contains("打开"), "confirmed current release offers Open");
        CloseCard();
        ShowCard(online);
        await Wait(() => Primary().IsEnabled && Label().Contains("打开"), "installed state survives reopening the card");
        Check(online.Installer.ReadLocal().Version == DisplayNext, "reopen identifies the installed HKCU executable version");
        Capture("installed-700");
    }

    private static void ShowCard(ConsoleDownloadService service)
    {
        CloseCard();
        _card = new ConsoleDownloadCard();
        _window = new Window { Content = _card, Width = 700, Height = 500, ShowInTaskbar = false, ShowActivated = false };
        _window.Show();
        _card.ApplyProductEmphasis(true);
        _card.ApplyResponsiveLayout(true);
        _card.Initialize(service);
    }

    private static void CloseCard()
    {
        _card?.DisposeView();
        _window?.Close();
        _card = null;
        _window = null;
    }

    private static Button Primary() => (Button)_card.FindName("PrimaryActionButton");
    private static string Label() => Primary().Content?.ToString() ?? "";
    private static string Text(string name) => ((TextBlock)_card.FindName(name)).Text;
    private static void Click(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task Wait(Func<bool> condition, string operation, int seconds = 75)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(operation + "; card: " + Label() + "; feedback: " + Text("FeedbackText"));
            await Task.Delay(150);
        }
    }

    private static void Capture(string name, bool wide = false)
    {
        _window.Width = wide ? 1024 : 700;
        _window.Height = wide ? 640 : 500;
        _card.ApplyResponsiveLayout(!wide);
        _window.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(_card.ActualWidth), (int)Math.Ceiling(_card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(_card);
        var output = new PngBitmapEncoder();
        output.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(_output, name + ".png"));
        output.Save(file);
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return FileSafety.Hash(stream);
    }

    private static void Check(bool condition, string claim)
    {
        if (!condition) throw new InvalidOperationException(claim);
        Checks.Add(claim);
        Console.WriteLine("PASS " + claim);
    }

    private static void Save(string status, WindowsIdentity identity, string error = null) =>
        File.WriteAllText(Path.Combine(_output, "result.json"), new JavaScriptSerializer().Serialize(new {
            status, user = identity.Name, session = System.Diagnostics.Process.GetCurrentProcess().SessionId,
            standardUser = !identity.Groups.Any(group => group.Value == "S-1-5-32-544"), checks = Checks, error
        }));
}
