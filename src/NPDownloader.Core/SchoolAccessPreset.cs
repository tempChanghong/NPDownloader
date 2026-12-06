#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    public sealed class SchoolAccessDraft
    {
        public SchoolAccessDraft(string backendUrl, string schoolName, string? schoolCode)
        { BackendUrl = backendUrl; SchoolName = schoolName; SchoolCode = schoolCode; }
        public string BackendUrl { get; }
        public string SchoolName { get; }
        public string? SchoolCode { get; }
    }

    /// <summary>
    /// Immutable view of what the two products can read on this machine. Captured from the real
    /// registry/ProgramData for the UI, but constructed directly by tests so delivery decisions
    /// never need a live installation.
    /// </summary>
    internal sealed class SchoolAccessDeliverySnapshot
    {
        internal SchoolAccessDeliverySnapshot(bool hasPending, string? schoolName, bool isHttps,
            bool toolsInstalled, bool toolsSupportsProvisioning, bool toolsDelivered,
            bool banjianInstalled, bool banjianSupportsProvisioning, bool banjianDelivered,
            string? deliveredToolsSchoolName = null, string? deliveredBanjianSchoolName = null,
            bool deliveredSamePreset = false)
        {
            HasPending = hasPending;
            SchoolName = schoolName;
            IsHttps = isHttps;
            ToolsInstalled = toolsInstalled;
            ToolsSupportsProvisioning = toolsSupportsProvisioning;
            ToolsDelivered = toolsDelivered;
            BanjianInstalled = banjianInstalled;
            BanjianSupportsProvisioning = banjianSupportsProvisioning;
            BanjianDelivered = banjianDelivered;
            DeliveredToolsSchoolName = deliveredToolsSchoolName;
            DeliveredBanjianSchoolName = deliveredBanjianSchoolName;
            DeliveredSamePreset = deliveredSamePreset;
        }

        internal bool HasPending { get; }
        internal string? SchoolName { get; }
        internal bool IsHttps { get; }
        internal bool ToolsInstalled { get; }
        internal bool ToolsSupportsProvisioning { get; }
        internal bool ToolsDelivered { get; }
        internal bool BanjianInstalled { get; }
        internal bool BanjianSupportsProvisioning { get; }
        internal bool BanjianDelivered { get; }
        internal string? DeliveredToolsSchoolName { get; }
        internal string? DeliveredBanjianSchoolName { get; }
        internal bool DeliveredSamePreset { get; }
    }

    public static class SchoolAccessPreset
    {
        private const int Limit = 8192;
        private const int MaxEnvelopeLength = 10923;
        private const string DraftName = "school-access-v1.json";

        public static SchoolAccessDraft Read(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 1 or > Limit) throw Invalid();
            byte[] bytes = new byte[(int)file.Length];
            int count = 0;
            while (count < bytes.Length)
            {
                int read = file.Read(bytes, count, bytes.Length - count);
                if (read == 0) throw Invalid();
                count += read;
            }
            return Parse(bytes);
        }

        public static SchoolAccessDraft Create(string backendUrl, string schoolName, string? schoolCode) =>
            Validate(new SchoolAccessDraft(backendUrl, schoolName, string.IsNullOrWhiteSpace(schoolCode) ? null : schoolCode));

        public static void Export(SchoolAccessDraft draft, string path)
        {
            draft = Validate(draft);
            if (!Path.IsPathRooted(path))
                throw new IOException("请选择保存配置文件的位置。");
            path = Path.GetFullPath(path);
            const string suffix = ".np-school.json";
            string fileName = Path.GetFileName(path);
            if (fileName.Length <= suffix.Length || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("请使用以 .np-school.json 结尾的文件名。");
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("保存位置已有同名文件，请另选文件名。");
            Write(draft, path, replace: false);
        }

        public static void SaveForTools(SchoolAccessDraft draft)
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(profile)) throw new IOException("无法定位当前 Windows 用户的应用目录。");
            Save(draft, Path.Combine(profile, "NPDownloader"));
        }

        public static string ReadDeliveryStatus() => FormatDeliveryStatus(CaptureDeliverySnapshot());

        /// <summary>
        /// Delivers to the products that still need this preset. A dual product delivery uses a
        /// single elevated Worker invocation; a product that already matches, cannot provision,
        /// or cannot accept the address scheme is left untouched.
        /// </summary>
        public static void UseOnThisDevice(SchoolAccessDraft draft)
        {
            draft = Validate(draft);
            SaveForTools(draft);
            UseOnThisDevice(draft, CaptureDeliverySnapshot, DeliverToTargets);
        }

        internal static SchoolAccessDeviceTarget UseOnThisDevice(SchoolAccessDraft draft,
            Func<SchoolAccessDraft, SchoolAccessDeliverySnapshot> inspect,
            Action<SchoolAccessDeviceTarget, string> deliver)
        {
            draft = Validate(draft);
            SchoolAccessDeviceTarget targets = TargetsToWrite(inspect(draft));
            if (targets == SchoolAccessDeviceTarget.None) return targets;
            deliver(targets, Encode(draft));
            var after = inspect(draft);
            if ((targets & SchoolAccessDeviceTarget.NpeDuTools) != 0 && !after.ToolsDelivered)
                throw new IOException("未能核对 NPEduTools 的设备级预设，当前配置已暂存。");
            if ((targets & SchoolAccessDeviceTarget.Banjian) != 0 && !after.BanjianDelivered)
                throw new IOException("未能核对 Banjian 的设备级预设，当前配置已暂存。");
            return targets;
        }

        internal static bool IsHttps(SchoolAccessDraft draft) =>
            draft.BackendUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        internal static string? PendingInstallerEnvelope() => ReadPending() is { } draft ? Encode(draft) : null;

        /// <summary>
        /// Banjian's installer only understands the machine-wide HTTPS preset. The NPEduTools
        /// installer continues to receive any valid preset through PendingInstallerEnvelope().
        /// </summary>
        internal static string? PendingHttpsInstallerEnvelope() => PendingHttpsInstallerEnvelope(null);

        internal static string? PendingHttpsInstallerEnvelope(string? profileRoot) =>
            ReadPending(profileRoot) is { } draft && IsHttps(draft) ? Encode(draft) : null;

        internal static SchoolAccessDeliverySnapshot CaptureDeliverySnapshot() =>
            CaptureDeliverySnapshot(ReadPending());

        internal static SchoolAccessDeliverySnapshot CaptureDeliverySnapshot(SchoolAccessDraft? pending)
        {
            bool toolsInstalled = WindowsLocalSoftware.HasInstalledTools();
            bool toolsSupported = toolsInstalled && WindowsLocalSoftware.InstalledToolsSupportProvisioning();
            bool banjianInstalled = WindowsBanjianInstallPlatform.HasInstalledBanjian();
            bool banjianSupported = banjianInstalled && WindowsBanjianInstallPlatform.InstalledBanjianSupportsProvisioning();
            var toolsPreset = ReadDevicePreset();
            var banjianPreset = ReadBanjianDevicePreset();
            string? deliveredToolsName = toolsSupported ? toolsPreset?.SchoolName : null;
            string? deliveredBanjianName = banjianSupported && banjianPreset is not null && IsHttps(banjianPreset)
                ? banjianPreset.SchoolName
                : null;
            bool deliveredSame = toolsSupported && banjianSupported &&
                toolsPreset is not null && banjianPreset is not null &&
                IsHttps(banjianPreset) && SamePreset(toolsPreset, banjianPreset);
            return new SchoolAccessDeliverySnapshot(
                pending is not null, pending?.SchoolName, pending is not null && IsHttps(pending),
                toolsInstalled, toolsSupported, pending is not null && SamePreset(pending, toolsPreset),
                banjianInstalled, banjianSupported, pending is not null && SamePreset(pending, banjianPreset),
                deliveredToolsName, deliveredBanjianName, deliveredSame);
        }

        internal static SchoolAccessDeviceTarget TargetsToWrite(SchoolAccessDeliverySnapshot snapshot)
        {
            if (!snapshot.HasPending) return SchoolAccessDeviceTarget.None;
            SchoolAccessDeviceTarget targets = SchoolAccessDeviceTarget.None;
            if (snapshot.ToolsInstalled && snapshot.ToolsSupportsProvisioning && !snapshot.ToolsDelivered)
                targets |= SchoolAccessDeviceTarget.NpeDuTools;
            if (snapshot.BanjianInstalled && snapshot.BanjianSupportsProvisioning && snapshot.IsHttps &&
                !snapshot.BanjianDelivered)
                targets |= SchoolAccessDeviceTarget.Banjian;
            return targets;
        }

        internal static string FormatDeliveryStatus(SchoolAccessDeliverySnapshot snapshot)
        {
            if (!snapshot.HasPending)
            {
                if (snapshot.DeliveredSamePreset && snapshot.DeliveredToolsSchoolName is { Length: > 0 } bothName)
                    return $"已交付到本机 · {bothName}。NPEduTools 与 Banjian 均可读取。";
                if (snapshot.DeliveredToolsSchoolName is { Length: > 0 } toolsName &&
                    snapshot.DeliveredBanjianSchoolName is { Length: > 0 } banjianName)
                    return $"已交付到本机。NPEduTools（{toolsName}）与 Banjian（{banjianName}）已分别写入。";
                if (snapshot.DeliveredToolsSchoolName is { Length: > 0 } onlyTools)
                    return $"已交付到本机 · {onlyTools}。NPEduTools 首次设置可读取。";
                if (snapshot.DeliveredBanjianSchoolName is { Length: > 0 } onlyBanjian)
                    return $"已交付到本机 · {onlyBanjian}。Banjian 启动登录时可读取。";
                return "";
            }
            string name = snapshot.SchoolName ?? "";

            bool toolsReadable = snapshot.ToolsInstalled && snapshot.ToolsSupportsProvisioning && snapshot.ToolsDelivered;
            bool banjianReadable = snapshot.BanjianInstalled && snapshot.BanjianSupportsProvisioning &&
                snapshot.IsHttps && snapshot.BanjianDelivered;
            bool toolsNeedsWrite = snapshot.ToolsInstalled && snapshot.ToolsSupportsProvisioning && !snapshot.ToolsDelivered;
            bool banjianNeedsWrite = snapshot.BanjianInstalled && snapshot.BanjianSupportsProvisioning &&
                snapshot.IsHttps && !snapshot.BanjianDelivered;
            bool banjianHttpBlocked = snapshot.BanjianInstalled && !snapshot.IsHttps;
            bool toolsUnsupported = snapshot.ToolsInstalled && !snapshot.ToolsSupportsProvisioning;
            bool banjianUnsupported = snapshot.BanjianInstalled && !snapshot.BanjianSupportsProvisioning;

            if (!snapshot.ToolsInstalled && !snapshot.BanjianInstalled)
                return $"已为当前 Windows 账号暂存 · {name}。安装支持预填的 NPEduTools 或 Banjian 时交付。";

            if (toolsReadable && banjianReadable)
                return $"已交付到本机 · {name}。NPEduTools 与 Banjian 均可读取。";

            if (toolsReadable)
            {
                string suffix = banjianHttpBlocked
                    ? "仅 NPEduTools 已写入；Banjian 当前仅支持 HTTPS，请改用 https:// 地址后重试。"
                    : banjianUnsupported
                        ? "仅 NPEduTools 已写入；当前 Banjian 安装不支持设备级预填。"
                        : banjianNeedsWrite ? "Banjian 仍待交付，请重新执行“用于本机”。" : "";
                return $"已交付到本机 · {name}。NPEduTools 首次设置可读取。" + suffix;
            }

            if (banjianReadable)
            {
                string suffix = toolsUnsupported
                    ? "仅 Banjian 已写入；当前 NPEduTools 安装未确认支持跨账号预填。"
                    : toolsNeedsWrite ? "NPEduTools 仍待交付，请重新执行“用于本机”。" : "";
                return $"已交付到本机 · {name}。Banjian 启动登录时可读取。" + suffix;
            }

            if (banjianHttpBlocked && !toolsNeedsWrite)
            {
                string note = toolsUnsupported ? "当前 NPEduTools 安装未确认支持跨账号预填。" : "";
                return $"已暂存 · {name}（HTTP 地址不适用于仅支持 HTTPS 的 Banjian，未写入设备级预设）。" +
                    note + "请改用 https:// 地址后重试。";
            }

            if (toolsNeedsWrite && banjianNeedsWrite)
                return $"已暂存 · {name}。请重新交付到本机（NPEduTools 与 Banjian）。";

            if (toolsNeedsWrite)
            {
                if (banjianHttpBlocked)
                    return $"已暂存 · {name}。请交付给 NPEduTools；Banjian 当前仅支持 HTTPS，未写入设备级预设。" +
                        "请改用 https:// 地址后重试。";
                if (banjianUnsupported)
                    return $"已暂存 · {name}。请交付给 NPEduTools；当前 Banjian 安装不支持设备级预填。";
                return $"已暂存 · {name}。请重新交付给 NPEduTools。";
            }

            if (banjianNeedsWrite)
            {
                if (toolsUnsupported)
                    return $"已暂存 · {name}。请交付给 Banjian；当前 NPEduTools 安装未确认支持跨账号预填。";
                return $"已暂存 · {name}。请重新交付给 Banjian。";
            }

            if (toolsUnsupported && banjianUnsupported)
                return $"已为当前 Windows 账号暂存 · {name}。当前 NPEduTools 与 Banjian 安装均未确认支持设备级预填。";
            if (toolsUnsupported)
                return $"已为当前 Windows 账号暂存 · {name}。当前安装未确认支持跨账号预填。";
            if (banjianUnsupported)
                return $"已为当前 Windows 账号暂存 · {name}。当前 Banjian 安装不支持设备级预填。";
            if (banjianHttpBlocked)
                return $"已暂存 · {name}（HTTP 地址不适用于仅支持 HTTPS 的 Banjian，未写入设备级预设）。" +
                    "请改用 https:// 地址后重试。";
            return $"已暂存 · {name}。请重新交付到本机。";
        }

        internal static SchoolAccessDraft? ReadDevicePreset()
        {
            return ReadProtectedDevicePreset("NPEduTools");
        }

        internal static SchoolAccessDraft? ReadBanjianDevicePreset()
        {
            return ReadProtectedDevicePreset("Banjian");
        }

        private static SchoolAccessDraft? ReadProtectedDevicePreset(string product)
        {
            try
            {
                string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (common.Length == 0) return null;
                string path = Path.Combine(common, product, "Provisioning", DraftName);
                return WindowsInstallAccess.IsProtectedFile(path) ? TryRead(path) : null;
            }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return null; }
        }

        private static SchoolAccessDraft? ReadPending(string? profileRoot = null)
        {
            string profile = profileRoot ??
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return profile.Length == 0 ? null : TryRead(Path.Combine(profile, "NPDownloader", DraftName));
        }

        private static SchoolAccessDraft? TryRead(string path)
        {
            try { return Read(path); }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return null; }
        }

        private static bool SamePreset(SchoolAccessDraft left, SchoolAccessDraft? right) =>
            right is not null && left.BackendUrl == right.BackendUrl && left.SchoolName == right.SchoolName &&
            left.SchoolCode == right.SchoolCode;

        internal static string Encode(SchoolAccessDraft draft)
        {
            string envelope = Convert.ToBase64String(Serialize(Validate(draft)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (envelope.Length > MaxEnvelopeLength) throw Invalid();
            return envelope;
        }

        internal static SchoolAccessDraft DecodeEnvelope(string envelope)
        {
            if (string.IsNullOrEmpty(envelope) || envelope.Length > MaxEnvelopeLength) throw Invalid();
            foreach (char character in envelope)
                if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                    throw Invalid();
            string base64 = envelope.Replace('-', '+').Replace('_', '/');
            int remainder = base64.Length % 4;
            if (remainder == 1) throw Invalid();
            if (remainder == 2) base64 += "==";
            else if (remainder == 3) base64 += "=";
            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64); }
            catch (FormatException) { throw Invalid(); }
            if (bytes.Length is < 1 or > Limit) throw Invalid();
            return Parse(bytes);
        }

        internal static byte[] SerializeCanonical(SchoolAccessDraft draft) => Serialize(Validate(draft));

        internal static void Save(SchoolAccessDraft draft, string root)
        {
            draft = Validate(draft);
            root = FileSafety.DirectoryPath(root);
            Directory.CreateDirectory(root);
            using var directories = new WindowsFileLease(root);
            Write(draft, FileSafety.Member(root, DraftName), replace: true);
        }

        private static SchoolAccessDraft Parse(byte[] bytes)
        {
            if (bytes.Length is < 1 or > Limit) throw Invalid();
            try
            {
                using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    bytes, System.Xml.XmlDictionaryReaderQuotas.Max);
                var root = System.Xml.Linq.XElement.Load(reader);
                var fields = root.Elements().ToArray();
                if ((string?)root.Attribute("type") != "object" ||
                    fields.Select(field => field.Name.LocalName).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
                    fields.Any(field => field.Name.NamespaceName.Length != 0 || field.HasElements ||
                        field.Name.LocalName is not ("schemaVersion" or "backendUrl" or "schoolName" or "schoolCode")))
                    throw Invalid();
                var schema = root.Element("schemaVersion");
                if (schema?.Value != "1" || (string?)schema.Attribute("type") != "number") throw Invalid();
                string? Field(string key, bool optional = false)
                {
                    var field = root.Element(key);
                    if (optional && (field is null || (string?)field.Attribute("type") == "null")) return null;
                    if ((string?)field?.Attribute("type") != "string") throw Invalid();
                    return field!.Value;
                }
                return Validate(new SchoolAccessDraft(Field("backendUrl")!, Field("schoolName")!, Field("schoolCode", true)));
            }
            catch (Exception error) when (error is System.Xml.XmlException or ArgumentException) { throw Invalid(); }
        }

        private static void Write(SchoolAccessDraft draft, string path, bool replace)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".school-access-" + Guid.NewGuid().ToString("N") + ".tmp");
            byte[] bytes = Serialize(draft);
            bool created = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (replace && File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                created = false;
            }
            catch (IOException) when (!replace && (File.Exists(path) || Directory.Exists(path)))
            { throw new IOException("保存位置已有同名文件，请另选文件名。"); }
            finally { if (created) File.Delete(temporary); }
        }

        private static byte[] Serialize(SchoolAccessDraft draft) => new UTF8Encoding(false, true).GetBytes(
            new JavaScriptSerializer().Serialize(new
            {
                schemaVersion = 1, backendUrl = draft.BackendUrl, schoolName = draft.SchoolName, schoolCode = draft.SchoolCode
            }));

        private static SchoolAccessDraft Validate(SchoolAccessDraft draft)
        {
            string address = draft.BackendUrl.Trim(), name = draft.SchoolName.Trim();
            string? code = draft.SchoolCode?.Trim();
            if (address.Length is < 1 or > 2048 || Forbidden(address) ||
                address.Any(char.IsWhiteSpace) || address.IndexOfAny(new[] { '\\', '?', '#' }) >= 0 ||
                !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
                uri.Scheme is not ("https" or "http") || uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
                uri.AbsolutePath != "/" || address.Substring(address.IndexOf("://", StringComparison.Ordinal) + 3).TrimEnd('/').Contains("/"))
                throw new IOException("请输入学校后端的根地址。可以包含端口，不能包含子路径、账号密码或链接参数。");
            if (name.Length is < 1 or > 191 || Forbidden(name))
                throw new IOException("请输入 1 至 191 个可显示字符作为学校名称。");
            if (code != null && !Regex.IsMatch(code, @"\A[A-Za-z0-9._:-]{1,64}\z", RegexOptions.CultureInvariant))
                throw new IOException("校码为可选项。填写时可使用至多 64 个字母、数字、点、下划线、冒号或连字符。");
            return new SchoolAccessDraft(uri.GetLeftPart(UriPartial.Authority), name, code);
        }

        private static bool Forbidden(string value) => value.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

        private static void DeliverToTargets(SchoolAccessDeviceTarget targets, string envelope)
        {
            if (targets == SchoolAccessDeviceTarget.NpeDuTools)
                WindowsLocalSoftware.DeliverSchoolAccess(envelope);
            else if (targets == SchoolAccessDeviceTarget.Banjian)
                WindowsBanjianInstallPlatform.DeliverBanjianSchoolAccess(envelope);
            else if (targets == (SchoolAccessDeviceTarget.NpeDuTools | SchoolAccessDeviceTarget.Banjian))
                DeliverToBothProducts(envelope);
            else
                throw new IOException("设备级预设交付目标无效。");
        }

        private static void DeliverToBothProducts(string envelope)
        {
            string worker = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NPDownloader.Worker.exe");
            if (!WindowsInstallAccess.IsProtectedFile(worker)) throw new UpdateException("UNSAFE_LOCATION");
            using var directories = new WindowsFileLease(Path.GetDirectoryName(worker)!);
            using var file = WindowsFileLease.ProtectFile(worker);
            using var process = Process.Start(new ProcessStartInfo(worker,
                "--provision-school-access " + envelope + " --targets npedutools,banjian")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory
            }) ?? throw new UpdateException("OPERATION_UNCONFIRMED");
            process.WaitForExit();
            if (process.ExitCode == 0) return;
            throw new IOException(process.ExitCode switch
            {
                2 => "设备级预设交付参数无效。",
                4 => "Banjian 仅支持 HTTPS 地址，未写入设备级预设。",
                _ => "设备级预设未完整交付，请稍后重试。"
            });
        }

        private static IOException Invalid() => new("学校配置文件无效。请核对学校名称、校码和后端地址。");
    }
}
