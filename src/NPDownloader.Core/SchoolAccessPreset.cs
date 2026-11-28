#nullable enable
using System;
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

    public static class SchoolAccessPreset
    {
        private const int Limit = 8192;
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
            catch (System.Xml.XmlException) { throw Invalid(); }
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

        public static string ReadDeliveryStatus()
        {
            var pending = ReadPending();
            var published = ReadDevicePreset();
            bool supported = WindowsLocalSoftware.InstalledToolsSupportProvisioning();
            if (supported && published is not null && (pending is null || SamePreset(pending, published)))
                return $"已交付到本机 · {published.SchoolName}。NPEduTools 首次设置可读取。";
            if (pending is null) return "";
            if (supported)
                return $"已暂存 · {pending.SchoolName}。请重新交付给 NPEduTools。";
            return WindowsLocalSoftware.HasInstalledTools()
                ? $"已为当前 Windows 账号暂存 · {pending.SchoolName}。当前安装未确认支持跨账号预填。"
                : $"已暂存 · {pending.SchoolName}。安装支持预填的 NPEduTools 时交付。";
        }

        public static void UseOnThisDevice(SchoolAccessDraft draft)
        {
            draft = Validate(draft);
            SaveForTools(draft);
            if (!WindowsLocalSoftware.InstalledToolsSupportProvisioning() || SamePreset(draft, ReadDevicePreset())) return;
            WindowsLocalSoftware.DeliverSchoolAccess(Encode(draft));
            if (!SamePreset(draft, ReadDevicePreset()))
                throw new IOException("未能核对设备级预设，当前配置已暂存。");
        }

        internal static string? PendingInstallerEnvelope() => ReadPending() is { } draft ? Encode(draft) : null;

        private static SchoolAccessDraft? ReadPending()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return profile.Length == 0 ? null : TryRead(Path.Combine(profile, "NPDownloader", DraftName));
        }

        private static SchoolAccessDraft? ReadDevicePreset()
        {
            try
            {
                string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (common.Length == 0) return null;
                string path = Path.Combine(common, "NPEduTools", "Provisioning", DraftName);
                return WindowsInstallAccess.IsProtectedFile(path) ? TryRead(path) : null;
            }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return null; }
        }

        private static SchoolAccessDraft? TryRead(string path)
        {
            try { return Read(path); }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return null; }
        }

        private static bool SamePreset(SchoolAccessDraft left, SchoolAccessDraft? right) =>
            right is not null && left.BackendUrl == right.BackendUrl && left.SchoolName == right.SchoolName &&
            left.SchoolCode == right.SchoolCode;

        internal static string Encode(SchoolAccessDraft draft) =>
            Convert.ToBase64String(Serialize(Validate(draft))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        internal static void Save(SchoolAccessDraft draft, string root)
        {
            draft = Validate(draft);
            root = FileSafety.DirectoryPath(root);
            Directory.CreateDirectory(root);
            using var directories = new WindowsFileLease(root);
            Write(draft, FileSafety.Member(root, DraftName), replace: true);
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
        private static IOException Invalid() => new("学校配置文件无效。请核对学校名称、校码和后端地址。");
    }
}
