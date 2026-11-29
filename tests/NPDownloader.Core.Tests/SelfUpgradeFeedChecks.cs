using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private const string CloudFixtureVersion = "1.0.0.2";
    private const string CloudFixtureName = "NPDownloader-1.0.0.2-win-x64-upgrade.exe";
    private const string CloudFixtureAsset = "/npdownloader/stable/releases/1.0.0.2/" + CloudFixtureName;
    private const string CloudFixtureManifest = "/npdownloader/stable/latest.json";
    private const string CloudToolsManifest = "/npedutools/software.json";
    private const string CloudConsoleZip = "/npeduconsole/console-release.json";
    private const string CloudConsoleInstaller = "/npeduconsole/console-installer.json";

    private static int ServeSelfUpgrade(string root, string pfx, int port)
    {
        using var leaf = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        File.WriteAllText(Path.Combine(root, "port.txt"), ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
        try
        {
            while (!File.Exists(Path.Combine(root, "stop.txt")))
            {
                if (!listener.Pending()) { Thread.Sleep(30); continue; }
                try
                {
                    using var connection = listener.AcceptTcpClient();
                    connection.ReceiveTimeout = connection.SendTimeout = 3000;
                    using var stream = new SslStream(connection.GetStream());
                    stream.AuthenticateAsServer(leaf, false, SslProtocols.Tls12, false);
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                    var request = reader.ReadLine()?.Split(' ');
                    if (request?.Length != 3 || request[0] != "GET") continue;
                    while (!string.IsNullOrEmpty(reader.ReadLine())) { }
                    string path = request[1];
                    string mode = File.ReadAllText(Path.Combine(root, "mode.txt")).Trim();
                    File.AppendAllLines(Path.Combine(root, "requests.txt"), new[] { mode + " " + path });
                    if (mode == "offline") continue;
                    if (mode is "limited" or "limited-date" or "limited-no-header" ||
                        mode == "limited-asset" && path == CloudFixtureAsset)
                    {
                        string retryAfter = mode switch
                        {
                            "limited-date" => File.ReadAllText(Path.Combine(root, "retry-date.txt")),
                            "limited-no-header" => "",
                            _ => "Retry-After: 2\r\n"
                        };
                        SendFixtureHeader(stream, 429, 0, retryAfter);
                        continue;
                    }
                    if (mode == "hold")
                    {
                        File.WriteAllText(Path.Combine(root, "held.txt"), "");
                        if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "release.txt")), 5000))
                            throw new IOException("Timed out waiting to release the fixture response.");
                        mode = "available";
                    }
                    if (path == CloudFixtureManifest && mode == "gone")
                    {
                        SendFixtureHeader(stream, 410, 0);
                        continue;
                    }
                    if (path == CloudFixtureManifest)
                    {
                        byte[] envelope = File.ReadAllBytes(Path.Combine(root,
                            mode is "partial" or "altered" or "limited-asset" ? "available.json" : mode + ".json"));
                        SendFixtureHeader(stream, 200, envelope.Length);
                        stream.Write(envelope, 0, envelope.Length);
                    }
                    else if (path == CloudFixtureAsset)
                    {
                        byte[] content = File.ReadAllBytes(Path.Combine(root, CloudFixtureName));
                        SendFixtureHeader(stream, 200, content.Length);
                        if (mode == "altered") content[0] ^= 1;
                        stream.Write(content, 0, mode == "partial" ? content.Length / 2 : content.Length);
                    }
                    else if (path is CloudToolsManifest or CloudConsoleZip or CloudConsoleInstaller or CloudConsoleInstaller + ".sig")
                    {
                        byte[] content = File.ReadAllBytes(Path.Combine(root, Path.GetFileName(path)));
                        SendFixtureHeader(stream, 200, content.Length);
                        stream.Write(content, 0, content.Length);
                    }
                    else SendFixtureHeader(stream, 404, 0);
                    stream.Flush();
                }
                catch (Exception error) when (error is IOException or AuthenticationException or SocketException)
                { Console.Error.WriteLine(error.Message); }
            }
        }
        finally { listener.Stop(); }
        return 0;
    }

    private static void SendFixtureHeader(Stream stream, int status, int size, string headers = "")
    {
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Fixture\r\nContent-Length: {size}\r\n{headers}Connection: close\r\n\r\n");
        stream.Write(header, 0, header.Length);
    }

    private static async Task<int> CheckSelfUpgradeHttps(string address)
    {
        string root = Path.Combine(Path.GetTempPath(), "NPDownloader-SelfFeed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string candidate = Path.Combine(root, "candidate.exe");
        string pfx = Path.Combine(root, "tls.pfx");
        Task server = null;
        try
        {
            using var releaseKey = new RSACryptoServiceProvider(3072) { PersistKeyInCsp = false };
            using var tlsKey = RSA.Create(2048);
            var tlsRequest = new CertificateRequest("CN=localhost", tlsKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            tlsRequest.CertificateExtensions.Add(san.Build());
            DateTimeOffset now = DateTimeOffset.UtcNow;
            using var cert = tlsRequest.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, ""));
            byte[] payload = Encoding.ASCII.GetBytes("inert download fixture bytes");
            File.WriteAllBytes(Path.Combine(root, CloudFixtureName), payload);
            Write("available", 1, "available", now, Hash(payload));
            Write("withdrawn", 2, "withdrawn", now, null);
            Write("replacement", 3, "available", now, Hash(new byte[] { 4 }));
            Write("expired", 4, "available", now.AddDays(-4), Hash(payload));
            Write("wrong-product", 5, "available", now, Hash(payload), product: "NPEduConsole");
            Write("foreign-path", 6, "available", now, Hash(payload), foreignPath: true);
            var corrupt = new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(root, "available.json")));
            byte[] signature = Convert.FromBase64String(corrupt["signature"]);
            signature[0] ^= 1;
            corrupt["signature"] = Convert.ToBase64String(signature);
            File.WriteAllText(Path.Combine(root, "bad.json"), new JavaScriptSerializer().Serialize(corrupt));
            Mode("bad");
            server = Task.Run(() => ServeSelfUpgrade(root, pfx, 0));
            string portFile = Path.Combine(root, "port.txt");
            for (int retry = 0; retry < 100 && (!File.Exists(portFile) || new FileInfo(portFile).Length == 0); retry++)
                await Task.Delay(30);
            var uri = new Uri(new Uri($"https://localhost:{File.ReadAllText(portFile).Trim()}"), CloudFixtureManifest);
            if (address != "localhost") throw new ArgumentException("The fixture only accepts localhost.");
            Func<HttpMessageHandler> transport = () => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
                    peer?.Thumbprint == cert.Thumbprint && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
            };
            string publisher = releaseKey.ToXmlString(false);
            var policyTime = now;
            var policyElapsed = TimeSpan.Zero;
            var requests = new CloudRequestPolicy(() => policyTime, () => policyElapsed);
            var feed = new SelfUpgradeFeed(uri, publisher, root, transport, () => now, requests);
            var serializer = new JavaScriptSerializer();
            var console = new ConsoleDownloadService(new Uri(uri, CloudConsoleZip).AbsoluteUri, transport, null, publisher, requests);
            var tools = new LocalSoftwareService(new Uri(uri, CloudToolsManifest).AbsoluteUri, publisher, Path.Combine(root, "tools-cache"),
                new LocalPlatform(root, null, null), transport, requests: requests);
            File.WriteAllText(Path.Combine(root, "software.json"), serializer.Serialize(new
            {
                releases = new[] { new { version = CloudFixtureVersion, url = new Uri(uri, "/npedutools/test.npupdate.zip").AbsoluteUri,
                    sha256 = Hash(payload), sizeBytes = payload.Length } }
            }));
            File.WriteAllText(Path.Combine(root, "console-release.json"), serializer.Serialize(new
            {
                schemaVersion = 1, platform = "win-x64", version = "0.1.0", fileName = "NPEduConsole-0.1.0-win-x64.zip",
                sizeBytes = payload.Length, sha256 = Hash(payload)
            }));
            byte[] consoleSetup = Utf8.GetBytes(serializer.Serialize(new
            {
                schemaVersion = 1, product = "NPEduConsole", kind = "inno-setup", platform = "win-x64",
                version = "0.1.0", fileVersion = "0.1.0.65535", fileName = "NPEduConsole-0.1.0-win-x64-setup.exe",
                sizeBytes = payload.Length, sha256 = Hash(payload), appSha256 = Hash(payload)
            }));
            File.WriteAllBytes(Path.Combine(root, "console-installer.json"), consoleSetup);
            File.WriteAllBytes(Path.Combine(root, "console-installer.json.sig"), releaseKey.SignData(consoleSetup, "SHA256"));
            await RejectCloud(() => feed.ReadAsync(default), "SELF_CLOUD_SIGNATURE");
            Mode("wrong-product");
            await RejectCloud(() => feed.ReadAsync(default), "SELF_CLOUD_MANIFEST");
            Mode("foreign-path");
            await RejectCloud(() => feed.ReadAsync(default), "SELF_CLOUD_MANIFEST");
            Mode("expired");
            await RejectCloud(() => feed.ReadAsync(default), "SELF_CLOUD_EXPIRED");
            Mode("available");
            var release = await feed.ReadAsync(default);
            Check(release.Version == CloudFixtureVersion, "HTTPS signed catalog accepted");
            int before = Count(CloudFixtureManifest);
            StartHold();
            var first = feed.ReadAsync(default);
            await WaitForHold();
            var second = feed.ReadAsync(default);
            using (var observer = new CancellationTokenSource())
            {
                var canceled = feed.ReadAsync(observer.Token);
                observer.Cancel();
                try { await canceled; throw new InvalidOperationException("Canceled check still returned a result."); }
                catch (OperationCanceledException) { }
            }
            EndHold("available");
            await Task.WhenAll(first, second);
            Check(Count(CloudFixtureManifest) == before + 1, "overlapping HTTPS checks use one GET and a canceled observer does not cancel the others");
            before = Count(CloudFixtureManifest);
            StartHold();
            Task<SelfUpgradeFeed.Release> afterCancel;
            using (var onlyObserver = new CancellationTokenSource())
            {
                var abandoned = feed.ReadAsync(onlyObserver.Token);
                await WaitForHold();
                onlyObserver.Cancel();
                afterCancel = feed.ReadAsync(default);
                try { await abandoned; throw new InvalidOperationException("Abandoned check still returned a result."); }
                catch (OperationCanceledException) { }
            }
            EndHold("available");
            Check((await afterCancel)?.Version == CloudFixtureVersion && Count(CloudFixtureManifest) == before + 2,
                "an explicit retry uses a new GET after the last observer cancels");
            await CheckSharedRead(CloudToolsManifest, async () => (await tools.ReadAsync(default)).Latest?.Version == CloudFixtureVersion);
            await CheckSharedRead(CloudConsoleZip, async () => (await console.ReadAsync(default)).Release?.Version == "0.1.0");
            await CheckSharedRead(CloudConsoleInstaller, async () => (await console.Installer.ReadCloudAsync(default)).Release?.Version == "0.1.0");
            Check(Count(CloudConsoleInstaller + ".sig") == 1, "concurrent Console setup previews share the signature GET");

            Mode("limited");
            before = Count();
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Mode("available");
            await RejectCloud(() => feed.RequireCurrentAsync(release, default), "CLOUD_RATE_LIMITED");
            Check((await tools.ReadAsync(default)).CatalogProblem == CloudRequestPolicy.RateLimitedMessage &&
                (await console.ReadAsync(default)).Problem == CloudRequestPolicy.RateLimitedMessage &&
                (await console.Installer.ReadCloudAsync(default)).Problem == CloudRequestPolicy.RateLimitedMessage &&
                Count() == before + 1, "Retry-After prevents all early requests on the same origin");
            var independentOrigin = new UriBuilder(uri) { Host = "127.0.0.1", Path = CloudConsoleZip }.Uri;
            var independentConsole = new ConsoleDownloadService(independentOrigin.AbsoluteUri, transport, null, null, requests);
            Check((await independentConsole.ReadAsync(default)).Release is not null && Count() == before + 2,
                "a mirror on a different origin can still be checked");
            policyElapsed += TimeSpan.FromSeconds(2);
            await feed.RequireCurrentAsync(release, default);
            Check(Count() == before + 3, "a new explicit request works after Retry-After");
            Mode("limited-date");
            // The trusted TLS response date is one hour ahead of the classroom clock.
            var edgeTime = policyTime.AddHours(1);
            File.WriteAllText(Path.Combine(root, "retry-date.txt"),
                $"Date: {edgeTime:R}\r\nRetry-After: {edgeTime.AddMinutes(4):R}\r\n");
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Mode("available");
            before = Count();
            policyTime = policyTime.AddHours(1);
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Check(Count() == before, "a forward clock correction cannot end an active Retry-After");
            policyElapsed += TimeSpan.FromMinutes(3);
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Check(Count() == before, "a long Retry-After date returns promptly and keeps the remaining cooldown");
            policyTime = now.AddHours(-1);
            policyElapsed += TimeSpan.FromMinutes(1);
            await feed.RequireCurrentAsync(release, default);
            Mode("limited-no-header");
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            policyElapsed += TimeSpan.FromSeconds(12);
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Mode("available");
            before = Count();
            policyElapsed += TimeSpan.FromSeconds(19);
            await RejectCloud(() => feed.ReadAsync(default), "CLOUD_RATE_LIMITED");
            Check(Count() == before, "missing Retry-After uses bounded increasing delays");
            policyElapsed += TimeSpan.FromSeconds(3);
            await feed.RequireCurrentAsync(release, default);
            Mode("limited-asset");
            before = Count(CloudFixtureAsset);
            await RejectCloud(() => feed.DownloadAsync(release, candidate, null, default), "CLOUD_RATE_LIMITED");
            Check(Count(CloudFixtureAsset) == before + 1 && !File.Exists(candidate) && !File.Exists(candidate + ".partial"),
                "a rate-limited EXE request runs once and leaves no package");
            policyElapsed += TimeSpan.FromSeconds(2);
            Mode("altered");
            await RejectCloud(() => feed.DownloadAsync(release, candidate, null, default), "INVALID_PACKAGE");
            Check(!File.Exists(candidate) && !File.Exists(candidate + ".partial"), "wrong bytes leave no candidate");
            Mode("partial");
            try { await feed.DownloadAsync(release, candidate, null, default); throw new InvalidOperationException("accepted a short download"); }
            catch (Exception error) when (error is UpdateException or IOException or HttpRequestException) { }
            Check(!File.Exists(candidate) && !File.Exists(candidate + ".partial"), "short response removes staging");
            Mode("available");
            await feed.DownloadAsync(release, candidate, null, default);
            Check(Hash(File.ReadAllBytes(candidate)) == Hash(payload), "retry read back exact asset bytes");
            Mode("gone");
            await RejectCloud(() => feed.RequireCurrentAsync(release, default), "SELF_CLOUD_CHANGED");
            before = Count(CloudFixtureManifest);
            StartHold();
            var oldPreview = feed.ReadAsync(default);
            await WaitForHold();
            var confirm = RejectCloud(() => feed.RequireCurrentAsync(release, default), "SELF_CLOUD_CHANGED");
            EndHold("withdrawn");
            await confirm;
            try { await oldPreview; }
            catch (UpdateException error) when (error.Code == "SELF_CLOUD_REPLAY") { }
            Check(Count(CloudFixtureManifest) == before + 2, "confirmation independently observes withdrawal during an ongoing preview");
            int assetRequests = Count(CloudFixtureAsset);
            Mode("available");
            var reopened = new SelfUpgradeFeed(uri, publisher, root, transport, () => now);
            await RejectCloud(() => reopened.DownloadAsync(release, Path.Combine(root, "replay.exe"), null, default), "SELF_CLOUD_REPLAY");
            Check(Count(CloudFixtureAsset) == assetRequests, "withdrawal persists and rejects old pointer before asset GET");
            Mode("replacement");
            await RejectCloud(() => reopened.ReadAsync(default), "SELF_CLOUD_REPLAY");
            Console.WriteLine($"PASS {Checks} NPDownloader signed loopback HTTPS checks");
            return 0;

            int Count(string path = "") => Array.FindAll(File.ReadAllLines(Path.Combine(root, "requests.txt")),
                line => line.EndsWith(path, StringComparison.Ordinal)).Length;
            async Task CheckSharedRead(string path, Func<Task<bool>> check)
            {
                int prior = Count(path);
                StartHold();
                var one = check();
                await WaitForHold();
                var two = check();
                // Tools inspects the local installation before joining the cloud check.
                if (path == CloudToolsManifest) await Task.Delay(100);
                EndHold("available");
                Check(await one && await two && Count(path) == prior + 1, path + " shares its live HTTPS check");
            }
            void StartHold()
            {
                File.Delete(Path.Combine(root, "held.txt"));
                File.Delete(Path.Combine(root, "release.txt"));
                Mode("hold");
            }
            async Task WaitForHold()
            {
                for (int attempt = 0; attempt < 100; ++attempt)
                {
                    if (File.Exists(Path.Combine(root, "held.txt"))) return;
                    await Task.Delay(25);
                }
                throw new InvalidOperationException("Fixture did not receive the held HTTPS request.");
            }
            void EndHold(string next)
            {
                Mode(next);
                File.WriteAllText(Path.Combine(root, "release.txt"), "");
            }
            void Mode(string mode) => File.WriteAllText(Path.Combine(root, "mode.txt"), mode);
            void Write(string name, int revision, string state, DateTimeOffset issued, string hash,
                string product = "NPDownloader", bool foreignPath = false)
            {
                var serializer = new JavaScriptSerializer();
                var fields = new Dictionary<string, object>
                {
                    ["schemaVersion"] = 1, ["product"] = product, ["kind"] = "self-upgrade",
                    ["platform"] = "win-x64", ["channel"] = "stable", ["revision"] = revision,
                    ["issuedAt"] = issued.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                    ["expiresAt"] = issued.AddDays(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), ["state"] = state
                };
                if (state == "available")
                {
                    fields["version"] = CloudFixtureVersion;
                    fields["objectKey"] = foreignPath ? "https://another.invalid/upgrade.exe" : CloudFixtureAsset.Substring("/npdownloader/stable/".Length);
                    fields["sizeBytes"] = payload.Length;
                    fields["sha256"] = hash;
                }
                byte[] bytes = Utf8.GetBytes(serializer.Serialize(fields));
                File.WriteAllText(Path.Combine(root, name + ".json"), serializer.Serialize(new
                {
                    payload = Convert.ToBase64String(bytes), signature = Convert.ToBase64String(releaseKey.SignData(bytes, "SHA256"))
                }));
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(root, "stop.txt"), "");
            if (server != null) await server;
            Directory.Delete(root, true);
        }
    }

    private static async Task RejectCloud(Func<Task> request, string expectedCode)
    {
        try { await request(); }
        catch (UpdateException error) when (error.Code == expectedCode) { Checks++; return; }
        throw new InvalidOperationException("Expected " + expectedCode);
    }
}
