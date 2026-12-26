using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Where results are written. The caller of the UDP interface can only suggest a label, never a path.
    /// Text is built and written on a worker thread; finished files appear under their final name at once.
    /// </summary>
    internal static class ProfileFiles
    {
        public static readonly string Root = ChooseRoot();

        /// <summary>Last write error, shown in later replies (the reply that started the write has already gone).</summary>
        public static volatile string LastError;

        private static string ChooseRoot()
        {
            string custom = Environment.GetEnvironmentVariable("BVE_DEV_BRIDGE_PROFILE_DIR");
            try
            {
                if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathRooted(custom) && !custom.StartsWith(@"\\", StringComparison.Ordinal))
                    return Path.GetFullPath(custom);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BveDevBridge", "profiles");
        }

        public static string NewFolder(string kind, string label)
        {
            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "_" + kind;
            string safe = SafeLabel(label);
            return Path.Combine(Root, safe.Length == 0 ? name : name + "_" + safe);
        }

        internal static string SafeLabel(string label)
        {
            var sb = new StringBuilder();
            foreach (char ch in label ?? "")
            {
                if (sb.Length == 40) break;
                sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');
            }
            return sb.ToString().Trim('_');
        }

        public static void WriteInBackground(string folder, IDictionary<string, Func<string>> files)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    foreach (KeyValuePair<string, Func<string>> f in files)
                    {
                        string path = Path.Combine(folder, f.Key);
                        bool csv = f.Key.EndsWith(".csv", StringComparison.Ordinal);
                        File.WriteAllText(path + ".tmp", f.Value(), new UTF8Encoding(csv)); // BOM only for CSV: Excel needs it to read Japanese keys
                        File.Move(path + ".tmp", path);
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.GetType().Name + ": " + ex.Message;
                }
            });
        }

        public static string Json(object value)
            => new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 32 }.Serialize(value);

        public static string Csv(string[] header, IEnumerable<object[]> rows)
        {
            var sb = new StringBuilder(1 << 16);
            sb.AppendLine(string.Join(",", header));
            foreach (object[] row in rows) sb.AppendLine(string.Join(",", row.Select(Cell)));
            return sb.ToString();
        }

        internal static string Cell(object value)
        {
            if (value == null) return "";
            string s = value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value.ToString();
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
