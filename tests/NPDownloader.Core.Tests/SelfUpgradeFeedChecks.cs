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
                    if (path == CloudFixtureManifest && mode == "gone")
                    {
                        SendFixtureHeader(stream, 410, 0);
                        continue;
                    }
                    if (path == CloudFixtureManifest)
                    {
                        byte[] envelope = File.ReadAllBytes(Path.Combine(root, mode is "partial" or "altered" ? "available.json" : mode + ".json"));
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

    private static void SendFixtureHeader(Stream stream, int status, int size)
    {
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Fixture\r\nContent-Length: {size}\r\nConnection: close\r\n\r\n");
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
            var feed = new SelfUpgradeFeed(uri, publisher, root, transport, () => now);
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
            Mode("withdrawn");
            await RejectCloud(() => feed.RequireCurrentAsync(release, default), "SELF_CLOUD_CHANGED");
            int assetRequests = CountAssets();
            Mode("available");
            var reopened = new SelfUpgradeFeed(uri, publisher, root, transport, () => now);
            await RejectCloud(() => reopened.DownloadAsync(release, Path.Combine(root, "replay.exe"), null, default), "SELF_CLOUD_REPLAY");
            Check(CountAssets() == assetRequests, "withdrawal persists and rejects old pointer before asset GET");
            Mode("replacement");
            await RejectCloud(() => reopened.ReadAsync(default), "SELF_CLOUD_REPLAY");
            Console.WriteLine($"PASS {Checks} NPDownloader signed loopback HTTPS checks");
            return 0;

            int CountAssets() => Array.FindAll(File.ReadAllLines(Path.Combine(root, "requests.txt")),
                line => line.EndsWith(CloudFixtureAsset, StringComparison.Ordinal)).Length;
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
