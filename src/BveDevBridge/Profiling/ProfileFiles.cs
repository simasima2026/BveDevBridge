using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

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

        /// <summary>Creates the folder of one measurement. Returns where it really is.</summary>
        public static string NewFolder(string kind, string label)
        {
            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "_" + kind;
            string safe = SafeLabel(label);
            string folder = Path.Combine(Root, safe.Length == 0 ? name : name + "_" + safe);
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return folder; } // reported by the write that follows
            return RealPath(folder);
        }

        /// <summary>
        /// Windows redirects what a program in a store package writes below AppData, and BVE belongs to the package when the
        /// packaged app started it. Explorer does not see the redirected files under the path that was asked for.
        /// </summary>
        internal static string RealPath(string folder)
        {
            const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
            try
            {
                using (SafeFileHandle handle = CreateFileW(folder, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return folder;
                    var path = new StringBuilder(1024);
                    uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
                    return length == 0 || length >= path.Capacity ? folder : WithoutPrefix(path.ToString());
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return folder; }
        }

        internal static string WithoutPrefix(string path)
            => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path.Substring(8) : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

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

        public static void WriteInBackground(string folder, IDictionary<string, Func<string>> files) => ThreadPool.QueueUserWorkItem(_ => Write(folder, files));

        public static void Write(string folder, IDictionary<string, Func<string>> files)
        {
            lock (WriteGate) // two writers of one file would use the same .tmp
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    foreach (KeyValuePair<string, Func<string>> f in files)
                    {
                        string path = Path.Combine(folder, f.Key);
                        bool csv = f.Key.EndsWith(".csv", StringComparison.Ordinal);
                        File.WriteAllText(path + ".tmp", f.Value(), new UTF8Encoding(csv)); // BOM only for CSV: Excel needs it to read Japanese keys
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(path + ".tmp", path);
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        private static readonly object WriteGate = new object();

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
