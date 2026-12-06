#nullable enable
using System;
using System.IO;
using System.Linq;
using NPDownloader.Core;

internal static partial class Program
{
    private static void VerifySchoolAccessDelivery(string home)
    {
        VerifyBanjianInstallArguments();
        VerifySchoolAccessEnvelope(home);
        VerifySchoolAccessStatusAndTargets();
        VerifyDevicePresetWriter(home);
    }

    private static void VerifyBanjianInstallArguments()
    {
        var notInstalled = new BanjianMachineState("NOT_INSTALLED");
        var installed = new BanjianMachineState("INSTALLED", "1.0.0-rc.1");
        const string root = @"C:\Program Files\Banjian";
        const string log = @"C:\stage\setup.log";

        string first = WindowsBanjianInstallPlatform.CreateInstallArguments(notInstalled, root, log, "ENV-123");
        Check(first.IndexOf(" /NPSCHOOLACCESS=ENV-123", StringComparison.Ordinal) >= 0 &&
              first.IndexOf(" /DIR=", StringComparison.Ordinal) < 0,
            "first Banjian install did not receive the HTTPS school preset");
        Check(WindowsBanjianInstallPlatform.CreateInstallArguments(notInstalled, root, log, null)
                  .IndexOf("/NPSCHOOLACCESS=", StringComparison.Ordinal) < 0,
            "first Banjian install received a null preset");
        Check(WindowsBanjianInstallPlatform.CreateInstallArguments(notInstalled, root, log, "")
                  .IndexOf("/NPSCHOOLACCESS=", StringComparison.Ordinal) < 0,
            "first Banjian install received an empty preset");
        string update = WindowsBanjianInstallPlatform.CreateInstallArguments(installed, root, log, "ENV-123");
        Check(update.IndexOf(" /DIR=\"" + root + "\"", StringComparison.Ordinal) >= 0 &&
              update.IndexOf("/NPSCHOOLACCESS=", StringComparison.Ordinal) < 0,
            "Banjian update or reinstall overwrote the device-level preset");
        Check(first.EndsWith(" /LOG=\"" + log + "\"", StringComparison.Ordinal) &&
              update.EndsWith(" /LOG=\"" + log + "\"", StringComparison.Ordinal),
            "Banjian install arguments lost the setup log");
    }

    private static void VerifySchoolAccessEnvelope(string home)
    {
        string profile = Path.Combine(home, "https-pending");
        var https = SchoolAccessPreset.Create("https://backend.school.invalid:8443/", "HTTPS 学校", "NP01");
        SchoolAccessPreset.Save(https, Path.Combine(profile, "NPDownloader"));
        string? envelope = SchoolAccessPreset.PendingHttpsInstallerEnvelope(profile);
        Check(envelope is not null && envelope.Length <= 10923 &&
              envelope.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'),
            "HTTPS pending preset was not a bounded URL-safe envelope");
        var decoded = SchoolAccessPreset.DecodeEnvelope(envelope!);
        Check(decoded.BackendUrl == https.BackendUrl && decoded.SchoolName == https.SchoolName &&
              decoded.SchoolCode == https.SchoolCode,
            "installer envelope did not round-trip through DecodeEnvelope");

        var http = SchoolAccessPreset.Create("http://backend.school.invalid/", "HTTP 学校", null);
        SchoolAccessPreset.Save(http, Path.Combine(profile, "NPDownloader"));
        Check(SchoolAccessPreset.PendingHttpsInstallerEnvelope(profile) is null,
            "HTTP pending preset was handed to the Banjian installer");

        string valid = SchoolAccessPreset.Encode(https);
        foreach (string invalid in new[]
        {
            "", "=", "abc=", "a", "AAAA+AAA", "AAAA/AAA", "not base64!",
            new string('A', 10924), Convert.ToBase64String(new byte[9000]).Replace('+', '-').Replace('/', '_').TrimEnd('=')
        })
            Reject(() => SchoolAccessPreset.DecodeEnvelope(invalid), "invalid installer envelope was accepted");
        Check(SchoolAccessPreset.DecodeEnvelope(valid).SchoolCode == "NP01", "valid envelope was rejected");

        const string invalidJson = "{\"schemaVersion\":1,\"backendUrl\":\"https://school.invalid/\",\"schoolName\":\"学校\",\"unexpected\":true}";
        string extraField = Convert.ToBase64String(Utf8.GetBytes(invalidJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Reject(() => SchoolAccessPreset.DecodeEnvelope(extraField), "envelope accepted an unexpected JSON field");
    }

    private static void VerifySchoolAccessStatusAndTargets()
    {
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(true, true, true, false, false, false)) ==
              "已交付到本机 · 联验学校。NPEduTools 首次设置可读取。",
            "NPEduTools-only delivery status is inaccurate");
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(false, false, false, true, true, true)) ==
              "已交付到本机 · 联验学校。Banjian 启动登录时可读取。",
            "Banjian-only delivery status is inaccurate");
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(true, true, true, true, true, true))
                  .IndexOf("NPEduTools 与 Banjian 均可读取", StringComparison.Ordinal) >= 0,
            "dual delivery status is inaccurate");
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(false, false, false, false, false, false)) ==
              "已为当前 Windows 账号暂存 · 联验学校。安装支持预填的 NPEduTools 或 Banjian 时交付。",
            "no-product delivery status is inaccurate");

        string unsupportedBoth = SchoolAccessPreset.FormatDeliveryStatus(Delivery(true, false, false, true, false, false));
        Check(unsupportedBoth.IndexOf("均未确认支持设备级预填", StringComparison.Ordinal) >= 0 &&
              unsupportedBoth.IndexOf("已交付到本机", StringComparison.Ordinal) < 0,
            "legacy dual install without provisioning support was reported inaccurately");
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(true, false, false, false, false, false))
                  .IndexOf("未确认支持跨账号预填", StringComparison.Ordinal) >= 0,
            "legacy NPEduTools install without provisioning support was reported inaccurately");
        Check(SchoolAccessPreset.FormatDeliveryStatus(Delivery(false, false, false, true, false, false))
                  .IndexOf("不支持设备级预填", StringComparison.Ordinal) >= 0,
            "legacy Banjian install without provisioning support was reported inaccurately");

        var machineOnlyTools = new SchoolAccessDeliverySnapshot(
            false, null, false, true, true, false, false, false, false,
            deliveredToolsSchoolName: "机器学校");
        Check(SchoolAccessPreset.FormatDeliveryStatus(machineOnlyTools) ==
              "已交付到本机 · 机器学校。NPEduTools 首次设置可读取。" &&
              SchoolAccessPreset.TargetsToWrite(machineOnlyTools) == SchoolAccessDeviceTarget.None,
            "machine-only NPEduTools preset without pending draft was not surfaced");
        var machineOnlyBanjian = new SchoolAccessDeliverySnapshot(
            false, null, false, false, false, false, true, true, false,
            deliveredBanjianSchoolName: "班笺学校");
        Check(SchoolAccessPreset.FormatDeliveryStatus(machineOnlyBanjian) ==
              "已交付到本机 · 班笺学校。Banjian 启动登录时可读取。" &&
              SchoolAccessPreset.TargetsToWrite(machineOnlyBanjian) == SchoolAccessDeviceTarget.None,
            "machine-only Banjian preset without pending draft was not surfaced");
        var machineBoth = new SchoolAccessDeliverySnapshot(
            false, null, false, true, true, false, true, true, false,
            deliveredToolsSchoolName: "同校", deliveredBanjianSchoolName: "同校", deliveredSamePreset: true);
        Check(SchoolAccessPreset.FormatDeliveryStatus(machineBoth) ==
              "已交付到本机 · 同校。NPEduTools 与 Banjian 均可读取。" &&
              SchoolAccessPreset.TargetsToWrite(machineBoth) == SchoolAccessDeviceTarget.None,
            "machine-only dual preset without pending draft was not surfaced");

        string httpBanjian = SchoolAccessPreset.FormatDeliveryStatus(
            Delivery(false, false, false, true, true, false, https: false));
        Check(httpBanjian.IndexOf("已暂存 · 联验学校（HTTP 地址不适用于仅支持 HTTPS 的 Banjian，未写入设备级预设）。",
                  StringComparison.Ordinal) >= 0 &&
              httpBanjian.IndexOf("https://", StringComparison.Ordinal) >= 0,
            "Banjian HTTP status did not explain the HTTPS-only restriction");

        Check(SchoolAccessPreset.TargetsToWrite(Delivery(true, true, false, true, true, false)) ==
              (SchoolAccessDeviceTarget.NpeDuTools | SchoolAccessDeviceTarget.Banjian),
            "dual product decision did not request both targets");
        Check(SchoolAccessPreset.TargetsToWrite(Delivery(true, true, false, true, true, false, https: false)) ==
              SchoolAccessDeviceTarget.NpeDuTools,
            "HTTP decision wrote a Banjian preset");
        Check(SchoolAccessPreset.TargetsToWrite(Delivery(true, true, true, true, true, false)) ==
              SchoolAccessDeviceTarget.Banjian,
            "already delivered NPEduTools was requested again");
        Check(SchoolAccessPreset.TargetsToWrite(Delivery(true, false, false, true, false, false)) ==
              SchoolAccessDeviceTarget.None,
            "unsupported installations were requested for delivery");
        Check(SchoolAccessPreset.TargetsToWrite(Delivery(true, true, true, true, true, true)) ==
              SchoolAccessDeviceTarget.None,
            "already delivered products were requested again");

        var draft = SchoolAccessPreset.Create("https://both.school.invalid:8443/", "双产品学校", "BOTH-1");
        var before = Delivery(true, true, false, true, true, false, name: "双产品学校");
        var after = Delivery(true, true, true, true, true, true, name: "双产品学校");
        int inspections = 0, deliveries = 0;
        SchoolAccessDeviceTarget sent = SchoolAccessDeviceTarget.None;
        string? sentEnvelope = null;
        var targets = SchoolAccessPreset.UseOnThisDevice(draft,
            _ => inspections++ == 0 ? before : after,
            (value, envelope) => { deliveries++; sent = value; sentEnvelope = envelope; });
        Check(targets == (SchoolAccessDeviceTarget.NpeDuTools | SchoolAccessDeviceTarget.Banjian) &&
              deliveries == 1 && sent == (SchoolAccessDeviceTarget.NpeDuTools | SchoolAccessDeviceTarget.Banjian) &&
              inspections == 2 && sentEnvelope == SchoolAccessPreset.Encode(draft),
            "dual product delivery used more than one elevation");

        var httpDraft = SchoolAccessPreset.Create("http://tools.school.invalid/", "仅工具学校", null);
        before = Delivery(true, true, false, true, true, false, https: false, name: "仅工具学校");
        after = Delivery(true, true, true, true, true, false, https: false, name: "仅工具学校");
        int httpInspections = 0;
        deliveries = 0;
        targets = SchoolAccessPreset.UseOnThisDevice(httpDraft,
            _ => httpInspections++ == 0 ? before : after,
            (value, _) => { deliveries++; sent = value; });
        Check(targets == SchoolAccessDeviceTarget.NpeDuTools && deliveries == 1 &&
              sent == SchoolAccessDeviceTarget.NpeDuTools,
            "HTTP preset was not limited to NPEduTools");

        int unnecessary = 0;
        targets = SchoolAccessPreset.UseOnThisDevice(draft, _ => after, (_, _) => unnecessary++);
        Check(targets == SchoolAccessDeviceTarget.None && unnecessary == 0,
            "already delivered preset raised an unnecessary elevation");
    }

    private static void VerifyDevicePresetWriter(string home)
    {
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            if (!new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                Console.WriteLine("SKIP device-level preset writer ACL checks (administrator privileges unavailable).");
                return;
            }
        }
        string root = Directory.CreateDirectory(Path.Combine(home, "device-preset")).FullName;
        var draft = SchoolAccessPreset.Create("https://device.school.invalid:9443/", "设备学校", "DEV-1");
        SchoolAccessDevicePresetWriter.Write(draft, SchoolAccessDeviceTarget.NpeDuTools, root,
            requireProtectedRoot: false);

        string product = Path.Combine(root, "NPEduTools");
        string provisioning = Path.Combine(product, "Provisioning");
        string preset = Path.Combine(provisioning, "school-access-v1.json");
        Check(File.Exists(preset) && !Directory.Exists(Path.Combine(root, "Banjian")),
            "NPEduTools-only write touched the Banjian directory");
        Check(WindowsInstallAccess.IsProtectedLeaf(product, directory: true) &&
              WindowsInstallAccess.IsProtectedLeaf(provisioning, directory: true) &&
              WindowsInstallAccess.IsProtectedLeaf(preset, directory: false),
            "device-level preset did not receive a protected administrator-owned ACL");

        string json = File.ReadAllText(preset, Utf8);
        Check(json.IndexOf("\"schemaVersion\":1", StringComparison.Ordinal) >= 0 &&
              json.IndexOf("\"backendUrl\":\"https://device.school.invalid:9443\"", StringComparison.Ordinal) >= 0,
            "device-level preset was not canonical v1 JSON");
        var read = SchoolAccessPreset.Read(preset);
        Check(read.SchoolName == "设备学校" && read.SchoolCode == "DEV-1",
            "device-level preset did not round-trip");
        Check(Directory.GetFiles(provisioning, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0,
            "device-level preset retained a temporary file");

        var replacement = SchoolAccessPreset.Create("https://device.school.invalid:9443/", "设备学校二", "DEV-2");
        SchoolAccessDevicePresetWriter.Write(replacement, SchoolAccessDeviceTarget.NpeDuTools, root,
            requireProtectedRoot: false);
        Check(SchoolAccessPreset.Read(preset) is { SchoolName: "设备学校二", SchoolCode: "DEV-2" } &&
              Directory.GetFiles(provisioning, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0,
            "device-level preset replacement was not atomic");

        string banjianRoot = Directory.CreateDirectory(Path.Combine(home, "device-preset-banjian")).FullName;
        SchoolAccessDevicePresetWriter.Write(replacement, SchoolAccessDeviceTarget.Banjian, banjianRoot,
            requireProtectedRoot: false);
        string banjianPreset = Path.Combine(banjianRoot, "Banjian", "Provisioning", "school-access-v1.json");
        Check(File.Exists(banjianPreset) && SchoolAccessPreset.Read(banjianPreset).SchoolCode == "DEV-2" &&
              !Directory.Exists(Path.Combine(banjianRoot, "NPEduTools")),
            "Banjian-only write touched the NPEduTools directory");

        var http = SchoolAccessPreset.Create("http://device.school.invalid/", "HTTP 设备学校", null);
        string httpRoot = Directory.CreateDirectory(Path.Combine(home, "device-preset-http")).FullName;
        try
        {
            SchoolAccessDevicePresetWriter.Write(http, SchoolAccessDeviceTarget.Banjian, httpRoot,
                requireProtectedRoot: false);
            throw new Exception("Banjian device writer accepted an HTTP preset");
        }
        catch (SchoolAccessProvisioningException error)
        { Check(error.ExitCode == 4, "Banjian HTTP rejection did not report the expected exit code"); }
        Check(!Directory.Exists(Path.Combine(httpRoot, "Banjian")) &&
              Directory.GetFiles(httpRoot, "*.tmp", SearchOption.AllDirectories).Length == 0,
            "rejected HTTP preset created a Banjian preset or temporary file");
    }

    private static SchoolAccessDeliverySnapshot Delivery(bool tools, bool toolsSupport, bool toolsDelivered,
        bool banjian, bool banjianSupport, bool banjianDelivered, bool https = true, string name = "联验学校") =>
        new SchoolAccessDeliverySnapshot(true, name, https, tools, toolsSupport, toolsDelivered,
            banjian, banjianSupport, banjianDelivered);
}
