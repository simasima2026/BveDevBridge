using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Memory at chosen moments and the difference between two of them. Automatic snapshots (start-up, before / after a load,
    /// after closing) hold process, GC and object counts; the texture and mesh lists are only read on request.
    /// Never forces a garbage collection.
    /// </summary>
    internal sealed class MemorySnapshots
    {
        private sealed class Snapshot
        {
            public int Id;
            public Dictionary<string, object> Data;
            public Dictionary<string, TextureInfo> Textures; // null when resources were not read
            public Dictionary<string, long> Meshes;
        }

        private struct TextureInfo { public long Bytes; public string Text; }

        private const int Kept = 40;
        private readonly List<Snapshot> list = new List<Snapshot>();
        private readonly ProcessStats stats;
        private int nextId = 1;

        public LoadedObjects Scenarios { get; } = new LoadedObjects();

        public MemorySnapshots(ProcessStats stats) { this.stats = stats; }

        public Dictionary<string, object> Take(string label, bool automatic, string scenario, int generation, ResourceInventory resources, Dictionary<string, object> counters)
        {
            var data = new Dictionary<string, object>
            {
                { "id", nextId }, { "label", label }, { "automatic", automatic }, { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                { "scenario", System.IO.Path.GetFileName(scenario ?? "") }, { "scenario_generation", generation },
                { "process", stats.Detailed() },
                { "gc", new Dictionary<string, object> {
                    { "heap_mb", GC.GetTotalMemory(false) >> 20 }, { "gen0_collections", GC.CollectionCount(0) }, { "gen1_collections", GC.CollectionCount(1) },
                    { "gen2_collections", GC.CollectionCount(2) }, { "server_gc", GCSettings.IsServerGC }, { "latency_mode", GCSettings.LatencyMode.ToString() } } },
                { "d3d_objects", resources?.D3DObjects ?? ResourceInventory.CountObjects() },
            };
            data["closed_scenarios_still_in_memory"] = Scenarios.StillAlive();
            var snapshot = new Snapshot { Id = nextId++, Data = data };
            if (counters != null) data["system_counters"] = counters;
            if (resources != null)
            {
                Dictionary<string, object> summary = resources.Summary();
                data["resources"] = new Dictionary<string, object> { { "models", summary["models"] }, { "meshes", summary["meshes"] }, { "textures", summary["textures"] } };
                snapshot.Textures = resources.Textures.ToDictionary(t => t.Pointer.ToString("x") + "/" + t.Width + "x" + t.Height + "/" + t.Format, t => new TextureInfo
                {
                    Bytes = t.Bytes ?? 0, Text = t.Width + "x" + t.Height + " " + t.Format + " " + (t.Models.Count == 0 ? "(not used by a model)" : t.FirstModels),
                });
                snapshot.Meshes = resources.Models.Where(m => m.MeshPointer != 0).GroupBy(m => m.MeshPointer)
                    .ToDictionary(g => g.Key.ToString("x") + "/" + g.First().Vertices + "/" + g.First().Faces, g => g.First().VertexBytes + g.First().IndexBytes);
            }
            list.Add(snapshot);
            if (list.Count > Kept) list.RemoveAt(list.FindIndex(s => s.Data["automatic"] is bool a && a) is int i && i >= 0 ? i : 0);
            return data;
        }

        public List<Dictionary<string, object>> List() => list.Select(s => new Dictionary<string, object>
        {
            { "id", s.Id }, { "label", s.Data["label"] }, { "automatic", s.Data["automatic"] }, { "time", s.Data["time"] }, { "scenario", s.Data["scenario"] },
            { "has_resources", s.Textures != null }, { "private_mb", ((Dictionary<string, object>)s.Data["process"])["private_mb"] },
            { "gc_heap_mb", ((Dictionary<string, object>)s.Data["gc"])["heap_mb"] },
        }).ToList();

        private Snapshot Find(int id) => list.Find(s => s.Id == id) ?? throw new BridgeException(BridgeException.Codes.NotFound, "No memory snapshot " + id);

        public Dictionary<string, object> Diff(int from, int to)
        {
            Snapshot a = Find(from), b = Find(to);
            var d = new Dictionary<string, object> { { "from", Head(a) }, { "to", Head(b) } };
            foreach (string part in new[] { "process", "gc", "d3d_objects", "resources", "system_counters" })
                if (a.Data.TryGetValue(part, out object x) && b.Data.TryGetValue(part, out object y))
                    d[part] = SnapshotDiff.Delta((IDictionary<string, object>)x, (IDictionary<string, object>)y);
            // A type that is absent on one side counts as zero.
            var oldObjects = (Dictionary<string, object>)a.Data["d3d_objects"];
            var newObjects = (Dictionary<string, object>)b.Data["d3d_objects"];
            d["d3d_objects"] = oldObjects.Keys.Union(newObjects.Keys).ToDictionary(k => k,
                k => (object)((newObjects.TryGetValue(k, out object n) ? (int)n : 0) - (oldObjects.TryGetValue(k, out object o) ? (int)o : 0)));
            if (a.Textures != null && b.Textures != null)
            {
                List<string> added = b.Textures.Keys.Where(k => !a.Textures.ContainsKey(k)).ToList(), gone = a.Textures.Keys.Where(k => !b.Textures.ContainsKey(k)).ToList();
                List<string> same = a.Textures.Keys.Where(b.Textures.ContainsKey).ToList();
                d["textures"] = new Dictionary<string, object>
                {
                    { "new", added.Count }, { "new_mb_estimated", ResourceInventory.Mb(added.Sum(k => b.Textures[k].Bytes)) },
                    { "gone", gone.Count }, { "gone_mb_estimated", ResourceInventory.Mb(gone.Sum(k => a.Textures[k].Bytes)) },
                    { "in_both", same.Count }, { "in_both_mb_estimated", ResourceInventory.Mb(same.Sum(k => a.Textures[k].Bytes)) },
                    { "largest_new", added.OrderByDescending(k => b.Textures[k].Bytes).Take(10).Select(k => b.Textures[k].Text).ToList() },
                };
                int sameMeshes = a.Meshes.Keys.Count(b.Meshes.ContainsKey);
                d["meshes"] = new Dictionary<string, object> { { "new", b.Meshes.Count - sameMeshes }, { "gone", a.Meshes.Count - sameMeshes }, { "in_both", sameMeshes } };
            }
            d["closed_scenarios_still_in_memory"] = b.Data["closed_scenarios_still_in_memory"]; // at the later snapshot
            d["note"] = "in_both = same address and same size in both snapshots; an address can be reused after a release. "
                + "A rise of private memory or of the GC heap alone is not proof of a leak: compare several full reloads of the same scenario.";
            return d;
        }

        private static Dictionary<string, object> Head(Snapshot s) => new Dictionary<string, object>
            { { "id", s.Id }, { "label", s.Data["label"] }, { "time", s.Data["time"] }, { "scenario", s.Data["scenario"] }, { "scenario_generation", s.Data["scenario_generation"] } };
    }
}
