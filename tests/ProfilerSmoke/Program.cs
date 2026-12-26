using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using BveDevBridge;
using BveDevBridge.Profiling;

namespace System.Web.Script.Serialization
{
    /// <summary>Only .NET Framework has the real one.</summary>
    internal sealed class JavaScriptSerializer
    {
        public int MaxJsonLength { get; set; }
        public int RecursionLimit { get; set; }
        public string Serialize(object value) => System.Text.Json.JsonSerializer.Serialize(value);
    }
}

internal static class Program
{
    private static int checks;

    private static void Check(bool condition, string message)
    {
        checks++;
        if (!condition) throw new Exception("FAILED: " + message);
    }

    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "stubs") return WriteStubs(args[1]);
        StatisticsAreNearestRank();
        DiffTakesOnlyCommonNumbers();
        TextureSizes();
        IdentityIndexFindsByReference();
        IdentityIndexAllocatesNothing();
        FastReaders();
        TablesAndCsv();
        FilesAppearComplete();
        Console.WriteLine(checks + " checks passed");
        return 0;
    }

    private static void StatisticsAreNearestRank()
    {
        double[] v = Enumerable.Range(1, 100).Select(i => (double)i).Reverse().ToArray();
        Dictionary<string, object> d = Statistics.Describe(v);
        Check((double)d["mean"] == 50.5 && (double)d["median"] == 50 && (double)d["p95"] == 95 && (double)d["p99"] == 99 && (double)d["max"] == 100, "1..100");
        Check(Statistics.Percentile(new[] { 7.0 }, 99) == 7, "single value");
        Check((double)Statistics.Describe(new double[0])["max"] == 0, "no value must not give NaN");
    }

    private static void DiffTakesOnlyCommonNumbers()
    {
        var a = new Dictionary<string, object> { { "x", 1L }, { "gone", 5 }, { "text", "a" }, { "none", null }, { "in", new Dictionary<string, object> { { "y", 1.5 } } }, { "flag", true } };
        var b = new Dictionary<string, object> { { "x", 4 }, { "new", 5 }, { "text", "b" }, { "none", 3 }, { "in", new Dictionary<string, object> { { "y", 1.0 } } }, { "flag", false } };
        Dictionary<string, object> d = SnapshotDiff.Delta(a, b);
        Check(d.Count == 2 && (double)d["x"] == 3 && (double)((Dictionary<string, object>)d["in"])["y"] == -0.5, "diff");
    }

    private static void TextureSizes()
    {
        Check(ResourceSize.TextureBytes(21, 256, 256, 1) == 256 * 256 * 4, "A8R8G8B8");
        Check(ResourceSize.TextureBytes(21, 256, 256, 9) == 4 * (65536 + 16384 + 4096 + 1024 + 256 + 64 + 16 + 4 + 1), "full mip chain");
        Check(ResourceSize.TextureBytes(0x31545844, 256, 128, 1) == 256 * 128 / 2, "DXT1");
        Check(ResourceSize.TextureBytes(0x35545844, 2, 2, 2) == 32, "DXT5 levels are at least one 4 x 4 block");
        Check(ResourceSize.TextureBytes(9999, 16, 16, 1) == null, "unknown formats stay unknown");
        Check(ResourceSize.HasAlpha(21) && !ResourceSize.HasAlpha(22), "alpha formats");
    }

    private static void IdentityIndexFindsByReference()
    {
        object[] keys = Enumerable.Range(0, 5000).Select(i => (object)new Equal()).ToArray();
        var index = new IdentityIndex(keys.Length);
        for (int i = 0; i < keys.Length; i++) Check(index.TryAdd(keys[i], i), "add");
        Check(!index.TryAdd(keys[3], 9) && !index.TryAdd(new Equal(), 9) && !index.TryAdd(null, 1), "present, full and null are refused");
        for (int i = 0; i < keys.Length; i++) Check(index.Find(keys[i]) == i, "find");
        Check(index.Find(new Equal()) == -1 && index.Count == keys.Length, "unknown object");
    }

    private sealed class Equal
    {
        public override bool Equals(object o) => true;
        public override int GetHashCode() => 1;
    }

    private static void IdentityIndexAllocatesNothing()
    {
        object key = new object();
        var index = new IdentityIndex(10);
        index.TryAdd(key, 1);
        index.Find(key);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100000; i++) index.Find(key);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "lookups must not allocate");
    }

    private class Sample
    {
        private readonly int number = 42;
        private readonly string text = "abc";
        internal double Value => number / 2.0;
        internal static int Shared => 1;
        public override string ToString() => text;
    }

    private static void FastReaders()
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var s = new Sample();
        Check(FastAccess.Field<int>(typeof(Sample).GetField("number", any))(s) == 42, "field");
        Check((string)FastAccess.Field<object>(typeof(Sample).GetField("text", any))(s) == "abc", "reference field as object");
        Check(FastAccess.Getter<double>(typeof(Sample).GetProperty("Value", any).GetGetMethod(true))(s) == 21, "getter");
        Check(FastAccess.Field<long>(typeof(Sample).GetField("number", any)) == null && FastAccess.Getter<int>(typeof(Sample).GetProperty("Shared", any).GetGetMethod(true)) == null
            && FastAccess.Field<int>(null) == null, "other shapes are refused instead of misread");
    }

    private static void TablesAndCsv()
    {
        Table<KeyValuePair<string, int?>> table = new Table<KeyValuePair<string, int?>>().Column("name", r => r.Key).Column("n", r => r.Value);
        var rows = new Dictionary<string, int?> { { "a,b", 1 }, { "q\"q", 3 }, { "none", null }, { "c", 2 } };
        Check(table.Csv(rows).Replace("\r", "") == "name,n\n\"a,b\",1\n\"q\"\"q\",3\nnone,\nc,2\n", "csv quoting");
        Check(string.Join("|", table.Top(rows, "n", 3).Select(r => r["name"])) == "q\"q|c|a,b", "ranking");
        try { table.Top(rows, "x", 1); Check(false, "unknown column"); }
        catch (BridgeException ex) { Check(ex.Code == "BAD_REQUEST" && ex.Message.Contains("name, n"), "unknown column names the choices"); }
        Check(ProfileFiles.Cell(1.5) == "1.5" && ProfileFiles.SafeLabel(@"..\..\熊谷 A/B") == "熊谷_A_B", "labels cannot leave the folder");
    }

    private static void FilesAppearComplete()
    {
        string folder = Path.Combine(Path.GetTempPath(), "BveDevBridge-profile-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProfileFiles.WriteInBackground(folder, new Dictionary<string, Func<string>> { { "a.csv", () => "鍵" }, { "summary.json", () => ProfileFiles.Json(new Dictionary<string, object> { { "k", 1 } }) } });
            var clock = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(folder, "summary.json")) && clock.Elapsed.TotalSeconds < 10) Thread.Sleep(10);
            byte[] csv = File.ReadAllBytes(Path.Combine(folder, "a.csv"));
            Check(csv[0] == 0xEF && File.ReadAllBytes(Path.Combine(folder, "summary.json"))[0] == '{', "BOM only in CSV files");
            Check(Directory.GetFiles(folder, "*.tmp").Length == 0 && ProfileFiles.LastError == null, "no temporary file stays");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    /// <summary>Writes the machine code for stubs.c, which runs it.</summary>
    private static int WriteStubs(string folder)
    {
        Directory.CreateDirectory(folder);
        for (int i = 0; i < D3D9Stubs.Hooks.Length; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, "x64_" + i + ".bin"), D3D9Stubs.Build(i, true, 0x123456780000));
            File.WriteAllBytes(Path.Combine(folder, "x86_" + i + ".bin"), D3D9Stubs.Build(i, false, 0x20000000));
        }
        return 0;
    }
}
