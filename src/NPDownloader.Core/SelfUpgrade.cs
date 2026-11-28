using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace NPDownloader.Core
{
    internal static class SelfUpgrade
    {
        internal const string Root = @"Software\NovarkPower\NPDownloader\SelfUpgrade";
        internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}_is1";
        internal const string Product = "NPDownloader.SelfUpgrade.WinX64.Handoff1";
        internal const string Resource = "NPDownloader.SelfUpgradeSigners.txt";
        internal const string Exe = "NPDownloader.exe";
        internal const string Worker = "NPDownloader.Worker.exe";
        internal const long MaxSize = 32 * 1024 * 1024;
        internal static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NPDownloader");
        internal static readonly string[] Components = { Exe, Worker, "NPDownloader.Core.dll" };

        internal static string RegisteredVersion()
        {
            using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hive.OpenSubKey(UninstallKey))
            {
                string path = (key?.GetValue("InstallLocation") as string)?.TrimEnd('\\');
                string version = key?.GetValue("DisplayVersion") as string;
                string exe = Path.Combine(Home, Exe);
                return FileSafety.SamePath(path, Home) && FileSafety.ValidVersion(version) &&
                    WindowsInstallAccess.IsProtectedFile(exe) ? version : null;
            }
        }

        internal static string VersionOnDisk()
        {
            string version = RegisteredVersion();
            return version != null && FileVersionInfo.GetVersionInfo(Path.Combine(Home, Exe)).FileVersion?.TrimEnd(' ') == version ? version : null;
        }

        internal static RegistryKey OpenAttempt(Guid id, bool writable)
        {
            using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                string path = Root + @"\Attempts\" + id.ToString("N");
                return writable ? hive.CreateSubKey(path) : hive.OpenSubKey(path);
            }
        }

        internal static string ProcessStamp(Process process) =>
            process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);

        internal static bool HaveSigners
        {
            get
            {
                using (var list = typeof(SelfUpgrade).Assembly.GetManifestResourceStream(Resource))
                    return list != null;
            }
        }

        internal static string CheckPackage(string path, string expectedHash, out string version)
        {
            if (!HaveSigners) throw new UpdateException("SELF_SIGNER_UNCONFIGURED");
            FileSafety.NoLinks(path);
            using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length <= 0 || file.Length > MaxSize) throw new UpdateException("SELF_PACKAGE_INVALID");
                string digest = FileSafety.Hash(file);
                if (expectedHash != null && !FileSafety.Names.Equals(expectedHash, digest))
                    throw new UpdateException("SELF_PACKAGE_CHANGED");
                string signer = Authenticode.SignerHash(path);
                using (var reader = new StreamReader(typeof(SelfUpgrade).Assembly.GetManifestResourceStream(Resource)))
                {
                    bool expected = false;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        expected |= FileSafety.Names.Equals(line.Trim(), signer);
                    if (!expected) throw new UpdateException("SELF_PUBLISHER_INVALID");
                }
                var info = FileVersionInfo.GetVersionInfo(path);
                version = info.FileVersion?.TrimEnd(' ');
                if (info.ProductName?.TrimEnd(' ') != Product || !FileSafety.ValidVersion(version))
                    throw new UpdateException("SELF_PRODUCT_INVALID");
                return digest;
            }
        }

        internal static void CopyPackage(string source, string target)
        {
            FileSafety.NoLinks(source);
            using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length <= 0 || input.Length > MaxSize) throw new UpdateException("SELF_PACKAGE_INVALID");
                // The Windows copy also carries Zone.Identifier when present.
                File.Copy(source, target, false);
            }
        }

        internal static bool AttemptProcessIsRunning(RegistryKey attempt, string prefix)
        {
            if (!int.TryParse(attempt.GetValue(prefix + "Pid") as string, out var pid) || pid <= 0) return false;
            string stamp = attempt.GetValue(prefix + "Stamp") as string;
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return !process.HasExited && ProcessStamp(process) == stamp;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return true; }
        }

        internal static string ReadOutcome(Guid operation, string digest, string original, string target, Guid? launch = null)
        {
            using (var key = OpenAttempt(operation, false))
            {
                if (key == null || !FileSafety.Names.Equals(key.GetValue("Digest") as string, digest) ||
                    (key.GetValue("Original") as string) != original || (key.GetValue("Target") as string) != target)
                    return "UNKNOWN";
                if (launch.HasValue && (key.GetValue("Launch") as string) != launch.Value.ToString("N")) return "UNKNOWN";
                string phase = key.GetValue("Phase") as string;
                if (phase == "BLOCKED" || phase == "READY" || phase == "STARTING" || phase == "ABORTED") return phase;
                if (phase == "APPLYING" && AttemptProcessIsRunning(key, "Setup")) return "IN_PROGRESS";
                var fields = (key.GetValue("Record") as string)?.Split('|');
                if (fields?.Length != 9 || fields[0] != "1" || fields[1] != original || fields[2] != target)
                    return "UNKNOWN";
                string installed = VersionOnDisk();
                int offset = installed == original ? 3 : installed == target ? 6 : 0;
                if (phase == "APPLIED" && FileSafety.ValidVersion(installed) && Version.Parse(installed) > Version.Parse(target))
                    return "APPLIED";
                if (offset == 0) return "NEEDS_REVIEW";
                for (int i = 0; i < Components.Length; i++)
                {
                    string path = Path.Combine(Home, Components[i]);
                    if (!WindowsInstallAccess.IsProtectedFile(path)) return "NEEDS_REVIEW";
                    using (var data = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        if (!FileSafety.Names.Equals(FileSafety.Hash(data), fields[offset + i])) return "NEEDS_REVIEW";
                }
                return offset == 6 ? "APPLIED" : (phase == "APPLIED" ? "NEEDS_REVIEW" : "ORIGINAL_INTACT");
            }
        }
    }

    internal static class Authenticode
    {
        private static readonly Guid VerifyAction = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

        internal static string SignerHash(string path)
        {
            var file = new TrustFile { Size = (uint)Marshal.SizeOf(typeof(TrustFile)), Path = path };
            IntPtr storage = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TrustFile)));
            Marshal.StructureToPtr(file, storage, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf(typeof(TrustData)), Ui = 2, Revocation = 1,
                Choice = 1, File = storage, Action = 1,
                // Cache-only retrieval keeps this operation local. Windows still checks signer, usage and chain.
                Flags = 0x1000 | 0x80 | 0x2000
            };
            Guid action = VerifyAction;
            try
            {
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
                    throw new UpdateException("SELF_SIGNATURE_INVALID");
                IntPtr provider = WTHelperProvDataFromStateData(data.State);
                IntPtr signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                IntPtr certificate = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                if (certificate == IntPtr.Zero) throw new UpdateException("SELF_SIGNATURE_INVALID");
                var entry = (ProviderCertificate)Marshal.PtrToStructure(certificate, typeof(ProviderCertificate));
                if (entry.Context == IntPtr.Zero) throw new UpdateException("SELF_SIGNATURE_INVALID");
                using (var leaf = new X509Certificate2(entry.Context))
                using (var bytes = new MemoryStream(leaf.RawData))
                    return FileSafety.Hash(bytes);
            }
            finally
            {
                data.Action = 2;
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                Marshal.DestroyStructure(storage, typeof(TrustFile));
                Marshal.FreeHGlobal(storage);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TrustFile
        {
            internal uint Size;
            [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
            internal IntPtr Handle, Subject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            internal uint Size;
            internal IntPtr PolicyData, SipData;
            internal uint Ui, Revocation, Choice;
            internal IntPtr File;
            internal uint Action;
            internal IntPtr State, Url;
            internal uint Flags, Context;
            internal IntPtr SignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderCertificate
        {
            internal uint Size;
            internal IntPtr Context;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counter, uint counterIndex);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
    }
}
