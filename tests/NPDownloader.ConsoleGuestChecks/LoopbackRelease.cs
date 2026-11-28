using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class LoopbackRelease : IDisposable
{
    private readonly string _directory;
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly Task _server;
    private int _badSignatureRequests;
    private int _exeRequests;
    private volatile bool _stopping;
    internal volatile bool Corrupt;
    internal Uri Address { get; }
    internal string CertificateHash => _certificate.GetCertHashString();
    internal int BadSignatureRequests => Volatile.Read(ref _badSignatureRequests);
    internal int ExeRequests => Volatile.Read(ref _exeRequests);
    internal ConcurrentQueue<string> Errors { get; } = new();

    internal LoopbackRelease(string directory, string pfx)
    {
        _directory = directory;
        _certificate = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Address = new Uri($"https://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _server = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_stopping)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                client.ReceiveTimeout = client.SendTimeout = 12000;
                using var tls = new SslStream(client.GetStream(), false);
                tls.AuthenticateAsServer(_certificate, false, SslProtocols.Tls12, false);
                using var reader = new StreamReader(tls, Encoding.ASCII, false, 4096, true);
                string first = reader.ReadLine();
                if (first is null) continue;
                string header;
                do { header = reader.ReadLine(); } while (!string.IsNullOrEmpty(header));
                string[] parts = first.Split(' ');
                if (parts.Length != 3 || parts[0] != "GET") throw new InvalidDataException("Expected a fixture GET.");
                string file = parts[1].TrimStart('/');
                switch (file)
                {
                    case "console-release.json":
                    case "console-installer.json":
                        SendFile(tls, file, "application/json");
                        break;
                    case "console-installer.json.sig":
                        byte[] signature = File.ReadAllBytes(Path.Combine(_directory, file));
                        if (Corrupt)
                        {
                            Interlocked.Increment(ref _badSignatureRequests);
                            signature[0] ^= 0x01;
                        }
                        SendHeader(tls, "200 OK", "application/octet-stream", signature.Length);
                        tls.Write(signature, 0, signature.Length);
                        break;
                    case "NPEduConsole-0.99.0-win-x64-setup.exe":
                        Interlocked.Increment(ref _exeRequests);
                        SendFile(tls, file, "application/octet-stream");
                        break;
                    default:
                        SendHeader(tls, "404 Not Found", "text/plain", 0);
                        break;
                }
                tls.Flush();
            }
            catch (Exception error) when (error is SocketException or IOException or AuthenticationException or ObjectDisposedException)
            {
                if (!_stopping) Errors.Enqueue(error.Message);
            }
        }
    }

    private void SendFile(SslStream tls, string file, string type)
    {
        using var body = File.OpenRead(Path.Combine(_directory, file));
        SendHeader(tls, "200 OK", type, body.Length);
        body.CopyTo(tls);
    }

    private static void SendHeader(SslStream tls, string status, string type, long size)
    {
        byte[] bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {size}\r\nConnection: close\r\n\r\n");
        tls.Write(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        _stopping = true;
        _listener.Stop();
        _server.Wait(TimeSpan.FromSeconds(5));
        _certificate.Dispose();
    }
}
