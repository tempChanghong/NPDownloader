using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    internal static class Wire
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        internal static JavaScriptSerializer Json() => new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 8 };

        internal static async Task<Dictionary<string, object>> ReadAsync(TextReader input)
        {
            var line = new StringBuilder();
            var ch = new char[1];
            while (line.Length < 16384)
            {
                if (await input.ReadAsync(ch, 0, 1).ConfigureAwait(false) == 0) throw new EndOfStreamException();
                if (ch[0] == '\n') return Json().Deserialize<Dictionary<string, object>>(line.ToString()) ?? throw Invalid();
                line.Append(ch[0]);
            }
            throw Invalid();
        }

        internal static string Text(Dictionary<string, object> item, string key) =>
            item.TryGetValue(key, out var value) && value is string text ? text : throw Invalid();

        internal static void Keys(Dictionary<string, object> item, params string[] keys)
        {
            if (item.Count != keys.Length || !keys.All(item.ContainsKey)) throw Invalid();
        }

        internal static UpdateException Invalid() => new UpdateException("INVALID_REQUEST");
        internal static string Version4(string text)
        {
            if (!Version.TryParse(text, out var v) || v.Revision < 0 || v.ToString(4) != text ||
                new[] {v.Major, v.Minor, v.Build, v.Revision}.Any(part => part > 65535)) throw Invalid();
            return text;
        }

        internal static Guid Operation(Dictionary<string,object> row)
        {
            if (!Guid.TryParseExact(Text(row,"operationId"), "D", out var id) || id == Guid.Empty) throw Invalid();
            return id;
        }
    }

    internal static class WorkerReleaseSource
    {
        internal static ReleaseSource Read(Dictionary<string,object> plan, string key, string requiredVersion)
        {
            if (!(plan[key] is Dictionary<string,object> row)) throw Wire.Invalid();
            Wire.Keys(row, "version", "url", "sha256", "sizeBytes");
            if (Wire.Text(row,"version") != requiredVersion ||
                !(row["sizeBytes"] is int || row["sizeBytes"] is long)) throw Wire.Invalid();
            return new ReleaseSource(requiredVersion, Wire.Text(row, "sha256"), Wire.Text(row, "url"), Convert.ToInt64(row["sizeBytes"]));
        }
    }
}
