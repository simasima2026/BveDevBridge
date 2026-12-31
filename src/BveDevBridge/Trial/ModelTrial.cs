using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BveDevBridge.Profiling;
using BveTypes;
using BveTypes.ClassWrappers;
using SlimDX.Direct3D9;

namespace BveDevBridge.Trial
{
    /// <summary>
    /// Shows edited .x files in the running scenario without reading the scenario again. The edited file is loaded as one more
    /// model with BVE's own reader and drawn wherever BVE draws the original. Both stay in memory until the trial is taken away.
    /// </summary>
    internal sealed class ModelTrial
    {
        private sealed class Entry
        {
            public string Original;               // path that the scenario read
            public string File;                   // path that is shown instead, null = hidden
            public Model Model;
            public DateTime FileTimeUtc;
            public List<object> Sources;          // BVE's models that came from the original path
            public List<string> Keys;
            public Dictionary<string, object> Before, After;
            public double LoadMs;

            public Dictionary<string, object> Describe()
            {
                var d = new Dictionary<string, object>
                {
                    { "original", Original }, { "keys", Keys.Take(8).ToList() }, { "key_count", Keys.Count }, { "models_replaced", Sources.Count },
                    { "hidden", File == null }, { "before", Before },
                };
                if (File == null) return d;
                if (!string.Equals(File, Original, StringComparison.OrdinalIgnoreCase)) d["file"] = File;
                d["after"] = After;
                d["read_ms"] = Math.Round(LoadMs, 1);
                d["file_is_newer_than_trial"] = System.IO.File.Exists(File) && System.IO.File.GetLastWriteTimeUtc(File) != FileTimeUtc;
                return d;
            }
        }

        public const int MaxEntries = 500;
        private readonly BveTypeSet types;
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public ModelTrial(BveTypeSet types) => this.types = types;

        public int Count => entries.Count;

        // ---------- which models ----------
        /// <summary>All of BVE's models by the file they came from: structures (and with them signals) and other trains.</summary>
        private static Dictionary<string, Entry> Loaded(Scenario scenario)
        {
            var found = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<object>(MapQueries.ReferenceEqualityComparer.Instance);
            void Add(object source, string key)
            {
                string path = ModelFiles.Find(source)?.Path;
                if (path == null) return;
                path = Normal(path);
                if (!found.TryGetValue(path, out Entry e)) found[path] = e = new Entry { Original = path, Sources = new List<object>(), Keys = new List<string>() };
                if (key != null) e.Keys.Add(key);
                if (seen.Add(source)) e.Sources.Add(source);
            }
            foreach (KeyValuePair<string, Model> kv in scenario.Map.StructureModels)
                if (kv.Value != null) Add(kv.Value.Src, kv.Key);
            foreach (KeyValuePair<string, TrainInfo> kv in scenario.Map.TrainInfos)
            {
                if (kv.Value?.Structures == null) continue;
                foreach (Structure s in kv.Value.Structures)
                    if (s?.Model != null) Add(s.Model.Src, null);
            }
            return found;
        }

        private static string Normal(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return path; }
        }

        private static Entry Choose(Dictionary<string, Entry> loaded, string structure, string path)
        {
            if ((structure == null) == (path == null)) throw new BridgeException(BridgeException.Codes.BadRequest, "Give either structure (a key of the structure list) or path (the .x file that the scenario read)");
            if (path != null)
            {
                return loaded.TryGetValue(Normal(path), out Entry e) ? e : throw new BridgeException(BridgeException.Codes.NotFound, "No model of this scenario came from " + path);
            }
            foreach (Entry e in loaded.Values)
                if (e.Keys.Any(k => string.Equals(k, structure, StringComparison.OrdinalIgnoreCase))) return e;
            throw new BridgeException(BridgeException.Codes.NotFound, "The structure list has no key '" + structure + "' with a model from an .x file");
        }

        // ---------- commands ----------
        public Dictionary<string, object> Load(Scenario scenario, string structure, string path, string file)
        {
            Entry e = Choose(Loaded(scenario), structure, path);
            string wanted = file == null ? e.Original : Normal(file);
            if (!Path.IsPathRooted(wanted) || wanted.StartsWith(@"\\", StringComparison.Ordinal) || !wanted.EndsWith(".x", StringComparison.OrdinalIgnoreCase))
                throw new BridgeException(BridgeException.Codes.BadRequest, "file must be the absolute path of a local .x file");
            Read(e, wanted);
            Put(e);
            Apply();
            return e.Describe();
        }

        /// <summary>Everything that was saved after BVE (or the trial before) has read it.</summary>
        public Dictionary<string, object> LoadChanged(Scenario scenario, double seconds)
        {
            var clock = Stopwatch.StartNew();
            var shown = new List<Dictionary<string, object>>();
            var failed = new List<Dictionary<string, object>>();
            int waiting = 0, looked = 0;
            foreach (Entry e in Loaded(scenario).Values)
            {
                looked++;
                entries.TryGetValue(e.Original, out Entry old);
                if (old != null && old.File == null) continue; // hidden on purpose
                string file = old?.File ?? e.Original;
                if (!File.Exists(file)) continue;
                DateTime written = File.GetLastWriteTimeUtc(file);
                if (old != null ? written == old.FileTimeUtc : !(written > ModelFiles.Find(e.Sources[0]).LoadedUtc)) continue;
                if (clock.Elapsed.TotalSeconds > seconds || entries.Count >= MaxEntries) { waiting++; continue; }
                try { Read(e, file); Put(e); shown.Add(e.Describe()); }
                catch (BridgeException ex) { failed.Add(new Dictionary<string, object> { { "original", e.Original }, { "error", ex.Message } }); }
            }
            Apply();
            return new Dictionary<string, object>
            {
                { "files_checked", looked }, { "shown", shown.Count }, { "failed", failed.Take(20).ToList() }, { "not_read_yet", waiting },
                { "seconds", Math.Round(clock.Elapsed.TotalSeconds, 2) }, { "models", shown.Take(20).ToList() },
            };
        }

        public Dictionary<string, object> Hide(Scenario scenario, string structure, string path)
        {
            Entry e = Choose(Loaded(scenario), structure, path);
            e.Before = Measure(Model.FromSource(e.Sources[0]));
            Put(e);
            Apply();
            return e.Describe();
        }

        public int Remove(string structure, string path)
        {
            if (structure == null && path == null) { int all = entries.Count; Clear(); return all; }
            Entry e = entries.Values.FirstOrDefault(x => path != null ? string.Equals(x.Original, Normal(path), StringComparison.OrdinalIgnoreCase) : x.Keys.Any(k => string.Equals(k, structure, StringComparison.OrdinalIgnoreCase)))
                ?? throw new BridgeException(BridgeException.Codes.NotFound, "There is no trial for this model");
            entries.Remove(e.Original);
            Apply();
            Release(e);
            return 1;
        }

        public Dictionary<string, object> List(int top) => new Dictionary<string, object>
        {
            { "trials", entries.Count }, { "visible", DrawSwap.Visible }, { "hook_installed", DrawSwap.Installed },
            { "models", entries.Values.Take(top).Select(e => e.Describe()).ToList() },
        };

        /// <summary>BVE draws its own models again; the ones read for the trial are released.</summary>
        public void Clear()
        {
            DrawSwap.Clear();
            foreach (Entry e in entries.Values) Release(e);
            entries.Clear();
        }

        // ---------- models ----------
        private void Read(Entry e, string file)
        {
            if (!File.Exists(file)) throw new BridgeException(BridgeException.Codes.NotFound, "File not found: " + file);
            DateTime written = File.GetLastWriteTimeUtc(file);
            long start = Stopwatch.GetTimestamp();
            Model model;
            try { model = Model.FromXFile(file); }
            catch (Exception ex)
            {
                Exception cause = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                throw new BridgeException(BridgeException.Codes.BadRequest, "BVE could not read " + Path.GetFileName(file) + ": " + cause.Message);
            }
            if (model == null) throw new BridgeException(BridgeException.Codes.BadRequest, "BVE could not read " + Path.GetFileName(file));
            e.LoadMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            e.File = file;
            e.FileTimeUtc = written;
            e.Model = model;
            e.After = Measure(model);
            e.Before = Measure(Model.FromSource(e.Sources[0]));
        }

        private void Put(Entry e)
        {
            entries.TryGetValue(e.Original, out Entry old);
            if (old == null && entries.Count >= MaxEntries) { Release(e); throw new BridgeException(BridgeException.Codes.OutOfRange, "Too many trials; read the scenario again instead"); }
            entries[e.Original] = e;
            if (old == null) return;
            Apply(); // first draw the new one, then release the one before
            Release(old);
        }

        private void Apply()
        {
            var pairs = new List<KeyValuePair<object, object>>();
            foreach (Entry e in entries.Values) foreach (object source in e.Sources) pairs.Add(new KeyValuePair<object, object>(source, e.Model?.Src));
            DrawSwap.Set(types.GetClassInfoOf<Model>().GetSourceMethodOf(nameof(Model.Draw)).Source, pairs);
        }

        private static void Release(Entry e)
        {
            Model model = e.Model;
            e.Model = null;
            if (model == null) return;
            try { model.Dispose(); }
            catch (Exception ex) { Trace.WriteLine("BveDevBridge: a trial model could not be released: " + ex.Message); }
        }

        private static Dictionary<string, object> Measure(Model model)
        {
            Mesh mesh = model.Mesh;
            return new Dictionary<string, object> { { "vertices", mesh?.VertexCount }, { "triangles", mesh?.FaceCount }, { "materials", model.Materials?.Length } };
        }
    }
}
