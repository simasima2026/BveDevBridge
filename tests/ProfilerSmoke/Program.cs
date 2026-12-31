using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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

    private class FakeModel
    {
        public int Drawn;
        [MethodImpl(MethodImplOptions.NoInlining)] public void Draw(object provider, bool translucent) => Drawn++;
    }

    private static object drawnLast;
    private static void SeeDraw(object __instance) => drawnLast = __instance;

    private static void DrawingIsRedirected()
    {
        System.Reflection.MethodInfo draw = typeof(FakeModel).GetMethod("Draw");
        FakeModel a = new FakeModel(), b = new FakeModel(), hidden = new FakeModel(), other = new FakeModel(), trial = new FakeModel();
        void DrawAll() { foreach (FakeModel m in new[] { a, b, hidden, other }) { m.Drawn = 0; } trial.Drawn = 0; foreach (FakeModel m in new[] { a, b, hidden, other }) { m.Draw(null, false); m.Draw(null, true); } }
        bool Counts(int na, int nb, int nh, int no, int nt) => a.Drawn == na && b.Drawn == nb && hidden.Drawn == nh && other.Drawn == no && trial.Drawn == nt;

        var profiler = new HarmonyLib.Harmony("test.later");
        profiler.Patch(draw, new HarmonyLib.HarmonyMethod(typeof(Program), nameof(SeeDraw)) { priority = HarmonyLib.Priority.Last });
        var pairs = new Dictionary<object, object> { { a, trial }, { b, trial }, { hidden, null } };
        BveDevBridge.Trial.DrawSwap.Set(draw, pairs);
        DrawAll();
        Check(Counts(0, 0, 0, 2, 4), "two models show the trial, one is hidden, one is untouched");
        b.Draw(null, false);
        Check(ReferenceEquals(drawnLast, trial), "a hook with low priority sees what is really drawn");
        BveDevBridge.Trial.DrawSwap.Visible = false;
        DrawAll();
        Check(Counts(2, 2, 2, 2, 0), "originals while the trial is switched off");
        BveDevBridge.Trial.DrawSwap.Visible = true;
        pairs.Remove(a);
        BveDevBridge.Trial.DrawSwap.Set(draw, pairs);
        DrawAll();
        Check(Counts(2, 0, 0, 2, 2) && BveDevBridge.Trial.DrawSwap.Installed, "one trial taken away");
        BveDevBridge.Trial.DrawSwap.Set(draw, new Dictionary<object, object>());
        DrawAll();
        Check(Counts(2, 2, 2, 2, 0) && !BveDevBridge.Trial.DrawSwap.Installed, "nothing left to redirect");
        Check(HarmonyLib.Harmony.GetPatchInfo(draw).Prefixes.Count == 1, "only the other hook is left");
        profiler.UnpatchAll("test.later");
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
        DrawingIsRedirected();
        FilesAppearComplete();
        WalkFindsWhatHolds(int.MaxValue);
        WalkFindsWhatHolds(0);
        WalkRunsNoCode();
        WalkStopsAtItsLimits();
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
            Check(ProfileFiles.RealPath(folder).EndsWith(Path.GetFileName(folder)) && Directory.Exists(ProfileFiles.RealPath(folder)), "the reported folder exists");
            Check(ProfileFiles.WithoutPrefix(@"\\?\C:\a") == @"C:\a" && ProfileFiles.WithoutPrefix(@"\\?\UNC\s\a") == @"\\s\a" && ProfileFiles.WithoutPrefix("/a") == "/a", "path prefix");
            Check(Directory.GetFiles(folder, "*.tmp").Length == 0 && ProfileFiles.LastError == null, "no temporary file stays");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    /// <summary>Writes the machine code for stubs.c, which runs it.</summary>
    private struct Inner { public int A; public object Held; }

    private struct Outer { public long B; public Inner Inner; public Inner? Maybe; }

    private class Base { private object hidden; public Base(object o) { hidden = o; } public bool Has => hidden != null; }

    private sealed class Derived : Base { public Derived(object o) : base(o) { } }

    private sealed class Part { public object Next; public byte[] Data; }

    private sealed class Host
    {
        public event Action<string> Opened;
        public Part Current;
        public object Any;
        public WeakReference Weak;
        public void Leak(Part old) => Opened += s => old.Next = s;
        public void Raise() => Opened?.Invoke("");
    }

    private static Dictionary<string, object> Walk(object root, IEnumerable<object> targets, object current, int compileAfter)
    {
        var walk = new ObjectWalk(TimeSpan.FromSeconds(20), compileAfter: compileAfter);
        int i = 0;
        foreach (object t in targets) walk.AddTarget("t" + i++, t);
        walk.AddCurrent(current);
        walk.AddRoot("root", root);
        return walk.Run();
    }

    private static string PathOf(Dictionary<string, object> result, string name = "t0")
        => (string)((List<Dictionary<string, object>>)result["held"]).FirstOrDefault(h => (string)h["object"] == name)?["path"];

    private static void WalkFindsWhatHolds(int compileAfter)
    {
        object old = new Part();
        // The case this was made for: an event handler that keeps what it captured.
        var host = new Host { Current = new Part() };
        host.Leak(new Part());
        host.Leak((Part)old);
        string path = PathOf(Walk(host, new[] { old }, null, compileAfter));
        Check(path != null && path.StartsWith("root > Program+Host.Opened {") && path.Contains("Leak") && path.Contains("[1]") && path.EndsWith(".old"), "event handler: " + path);

        // Places a reference can hide in.
        foreach (object place in new object[]
        {
            new[] { null, old }, new object[,] { { null, old } }, new List<object> { old }, new Dictionary<int, object> { { 7, old } }, new Dictionary<object, int> { { old, 7 } },
            new Derived(old), new Outer { B = 1, Inner = new Inner { A = 1, Held = old } }, new Outer { Maybe = new Inner { Held = old } }, new[] { default, new Outer { Inner = new Inner { Held = old } } },
            new[] { new Outer { Maybe = new Inner { Held = old } } }, new Outer[,] { { default, new Outer { Maybe = new Inner { Held = old } } } }, new KeyValuePair<object, int>?[] { null, new KeyValuePair<object, int>(old, 1) },
            Tuple.Create(1, old), new Queue<object>(new[] { old }), new Func<string>(old.ToString),
        })
            Check(PathOf(Walk(new Host { Any = place }, new[] { old }, null, compileAfter)) != null, "not found in " + place.GetType());

        // Only a weak reference: nothing holds it.
        Dictionary<string, object> weak = Walk(new Host { Weak = new WeakReference(old) }, new[] { old }, null, compileAfter);
        Check(PathOf(weak) == null && ((List<string>)weak["not_found"]).Single() == "t0" && (bool)weak["complete"], "weak reference");

        // Through the open scenario only as a last resort, and what both use is not counted for the closed one.
        var shared = new Part { Data = new byte[200000] };
        var closed = new Part { Next = new object[] { shared, new Part { Data = new byte[300000] } } };
        host = new Host { Current = new Part { Next = new object[] { shared, closed } } };
        path = PathOf(Walk(host, new[] { closed }, host.Current, compileAfter));
        Check(path == "root > Program+Host.Current > Program+Part.Next > [1]", "through the open scenario: " + path);
        host.Any = new List<object> { new object[] { closed } };
        Dictionary<string, object> r = Walk(host, new object[] { closed }, host.Current, compileAfter);
        Check(PathOf(r).StartsWith("root > Program+Host.Any > List<Object>._items"), "around the open scenario: " + PathOf(r));
        double Size(string part) => (double)((Dictionary<string, object>)r[part])["mb_estimated"];
        Check(Size("current_scenario") == 0.2 && Size("only_in_closed_scenarios") == 0.3 && Size("outside_scenarios") == 0, "sizes by owner");
        var large = (List<Dictionary<string, object>>)r["large_objects"];
        Check(large.Count == 2 && ((string)large[0]["at"]).EndsWith("[] > Program+Part.Data (Byte[])") && (string)large[0]["in"] == "only_in_closed_scenarios", "large arrays: " + large[0]["at"]);

        // Long chains and cycles.
        Part first = new Part(), last = first;
        for (int i = 0; i < 200000; i++) last = (Part)(last.Next = new Part());
        last.Next = first;
        r = Walk(first, new object[] { last }, null, compileAfter);
        Check((int)r["objects"] == 200001 && PathOf(r).StartsWith("root > ") && PathOf(r).Contains(" ... ") && PathOf(r).Length <= 750, "chain: " + PathOf(r));
    }

    private static class Touchy
    {
        public static readonly object Value = new object();
        static Touchy() { ran = true; }
    }

    private static class Quiet { public static object Kept; }

    private static bool ran;

    private static void WalkRunsNoCode()
    {
        var old = new Part();
        Quiet.Kept = old;
        var walk = new ObjectWalk(TimeSpan.FromSeconds(20));
        walk.AddTarget("t0", old);
        walk.AddStaticFields(new[] { typeof(Program).Assembly }, t => false);
        Check(PathOf(walk.Run()) == "static Program+Quiet.Kept" && !ran, "static field, static constructor untouched");
        Quiet.Kept = null;
        Check(Touchy.Value != null && ran, "the constructor would have been noticed");
    }

    private static void WalkStopsAtItsLimits()
    {
        object[] many = Enumerable.Range(0, 100000).Select(i => (object)new Part { Next = new Part() }).ToArray();
        var walk = new ObjectWalk(TimeSpan.FromSeconds(20), maxObjects: 1000);
        walk.AddRoot("root", many);
        Dictionary<string, object> r = walk.Run();
        Check(!(bool)r["complete"] && (int)r["objects"] < 110000, "object limit");
        walk = new ObjectWalk(TimeSpan.Zero);
        walk.AddRoot("root", many);
        Check(!(bool)walk.Run()["complete"], "time limit");
    }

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
