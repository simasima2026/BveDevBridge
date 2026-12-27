using System;
using System.Collections.Generic;
using System.Linq;
using BveTypes.ClassWrappers;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Weak references to the main objects of every loaded scenario. When they are still alive long after the scenario was
    /// closed and .NET has run full collections since, something still refers to them. Weak references do not keep anything alive.
    /// </summary>
    internal sealed class LoadedObjects
    {
        private sealed class Load
        {
            public int Generation;
            public string Scenario;
            public int Gen2AtClose = -1; // -1 while the scenario is open
            public Dictionary<string, WeakReference> Parts;
            public List<WeakReference> Models;
        }

        private const int Kept = 12;
        private readonly List<Load> loads = new List<Load>();

        public void Loaded(Scenario scenario, string path, int generation)
        {
            var parts = new Dictionary<string, WeakReference>();
            void Add(string name, Func<object> read)
            {
                object o;
                try { o = read(); }
                catch (Exception) { return; } // a part that this BVE version does not have
                if (o != null) parts[name] = new WeakReference(o);
            }
            Add("scenario", () => scenario.Src);
            Add("map", () => scenario.Map.Src);
            Add("map_structures", () => scenario.Map.Structures.Src);
            Add("object_drawer", () => scenario.ObjectDrawer.Src);
            Add("structure_blocks", () => scenario.ObjectDrawer.StructureDrawer.Blocks.Src);
            Add("vehicle", () => scenario.Vehicle.Src);
            var models = new List<WeakReference>();
            try { foreach (KeyValuePair<string, Model> m in scenario.Map.StructureModels) if (m.Value != null) models.Add(new WeakReference(m.Value.Src)); }
            catch (Exception) { models.Clear(); }
            loads.Add(new Load { Generation = generation, Scenario = System.IO.Path.GetFileName(path ?? ""), Parts = parts, Models = models });
            if (loads.Count > Kept) loads.RemoveAt(0);
        }

        public void Closed()
        {
            foreach (Load l in loads) if (l.Gen2AtClose < 0) l.Gen2AtClose = GC.CollectionCount(2);
        }

        /// <summary>Objects of the open scenario. A reload of the map alone keeps the models, so a closed load can share them.</summary>
        private HashSet<object> InUse() => new HashSet<object>(loads.Where(l => l.Gen2AtClose < 0).SelectMany(l => l.Parts.Values.Concat(l.Models)).Select(w => w.Target).Where(o => o != null));

        /// <summary>Closed scenarios of which something is still in memory. Empty = nothing is held back.</summary>
        public List<Dictionary<string, object>> StillAlive()
        {
            var result = new List<Dictionary<string, object>>();
            HashSet<object> inUse = InUse();
            bool Left(WeakReference w) => w.Target is object o && !inUse.Contains(o);
            foreach (Load l in loads)
            {
                if (l.Gen2AtClose < 0) continue;
                List<string> alive = l.Parts.Where(p => Left(p.Value)).Select(p => p.Key).ToList();
                int models = l.Models.Count(Left);
                if (alive.Count == 0 && models == 0) continue;
                result.Add(new Dictionary<string, object>
                {
                    { "scenario", l.Scenario }, { "scenario_generation", l.Generation }, { "alive", alive }, { "models_alive", models }, { "models_loaded", l.Models.Count },
                    { "gen2_collections_since_close", GC.CollectionCount(2) - l.Gen2AtClose },
                });
            }
            return result;
        }

        /// <summary>Tells the walk which objects should be gone and which belong to the open scenario.</summary>
        public void Describe(ObjectWalk walk)
        {
            HashSet<object> inUse = InUse();
            foreach (object o in inUse) walk.AddCurrent(o);
            foreach (Load l in loads)
            {
                if (l.Gen2AtClose < 0) continue;
                string load = "load " + l.Generation + ": ";
                foreach (KeyValuePair<string, WeakReference> p in l.Parts) if (p.Value.Target is object part && !inUse.Contains(part)) walk.AddTarget(load + p.Key, part);
                foreach (WeakReference m in l.Models) if (m.Target is object model && !inUse.Contains(model)) walk.AddTarget(load + "models", model);
            }
        }
    }
}
