using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BveTypes;
using BveTypes.ClassWrappers;
using SlimDX;
using SlimDX.Direct3D9;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// One-time listing of the loaded models, meshes, textures and 25 m blocks. Read-only: it uses the SlimDX objects BVE
    /// already holds and never asks Direct3D for a new reference, so lifetimes and reference counts stay as they are.
    /// Byte sizes are computed from the descriptions; they are neither VRAM residency nor process memory.
    /// </summary>
    internal sealed class ResourceInventory
    {
        internal sealed class ModelEntry
        {
            public object Source;                 // cleared by ReleaseReferences
            public string Key, Origin, Path;
            public int Keys;
            public double? LoadMs;
            public int Instances, Deformed, InRange;
            public long MeshPointer;
            public int Vertices, Faces, Stride, IndexSize;
            public string MeshOptions;
            public int AttributeRanges = -1;
            public int Materials, Textured, Translucent, AlphaTextured;
            public readonly List<long> Textures = new List<long>();
            public long VertexBytes => (long)Vertices * Stride;
            public long IndexBytes => (long)Faces * 3 * IndexSize;
        }

        internal sealed class BlockEntry
        {
            public object Source;
            public int Index, Models, Unique, Deformed, NoModel;
            public long Triangles, Vertices, Materials;
            public bool InRange;
        }

        internal sealed class TextureEntry
        {
            public Texture Source;
            public long Pointer;
            public int Width, Height, Levels, FormatNumber, References;
            public string Format, Pool, Usage;
            public long? Bytes;
            public readonly HashSet<int> Models = new HashSet<int>();
            public string FirstModels;
            public ulong? Hash;
            public int SameContent;
        }

        public readonly List<ModelEntry> Models = new List<ModelEntry>();
        public readonly List<BlockEntry> Blocks = new List<BlockEntry>();
        public readonly List<TextureEntry> Textures = new List<TextureEntry>();
        public Dictionary<string, object> D3DObjects;
        public int Generation;
        public double CollectMs;
        public int BlockMin = -1, BlockMaxPlus1 = -1;
        public readonly List<string> Notes = new List<string>();
        private readonly IdentityIndex modelIndex = new IdentityIndex(1 << 17);

        public static ResourceInventory Collect(BveTypeSet types, Scenario scenario, int generation)
        {
            long start = Stopwatch.GetTimestamp();
            var inv = new ResourceInventory { Generation = generation };
            inv.ReadTextures();
            inv.ReadKeys(scenario.Map);
            inv.ReadTrains(scenario);
            inv.ReadBlocks(types, scenario.ObjectDrawer?.StructureDrawer);
            foreach (ModelEntry m in inv.Models) inv.ReadModel(m);
            inv.FinishBlocks();
            inv.FinishTextures();
            inv.CollectMs = Math.Round((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency, 1);
            return inv;
        }

        /// <summary>Drops every reference to BVE's objects so that a kept result cannot keep a closed scenario alive.</summary>
        public void ReleaseReferences()
        {
            foreach (ModelEntry m in Models) m.Source = null;
            foreach (BlockEntry b in Blocks) b.Source = null;
            foreach (TextureEntry t in Textures) t.Source = null;
            blockModels = null;
        }

        // ---------- models ----------
        private int Register(object source, string key, string origin)
        {
            int i = modelIndex.Find(source);
            if (i >= 0)
            {
                ModelEntry known = Models[i];
                if (key != null) { known.Keys++; if (known.Key == null) known.Key = key; }
                return i;
            }
            if (!modelIndex.TryAdd(source, Models.Count)) return -1;
            ModelFiles.Info file = ModelFiles.Find(source);
            Models.Add(new ModelEntry
            {
                Source = source, Key = key, Keys = key == null ? 0 : 1, Origin = origin, Path = file?.Path,
                LoadMs = file == null ? (double?)null : Math.Round(file.LoadMs, 2),
            });
            return Models.Count - 1;
        }

        private void ReadKeys(Map map)
        {
            foreach (KeyValuePair<string, Model> kv in map.StructureModels)
                if (kv.Value != null) Register(kv.Value.Src, kv.Key, "structure");
        }

        private void ReadTrains(Scenario scenario)
        {
            try
            {
                foreach (KeyValuePair<string, TrainInfo> kv in scenario.Map.TrainInfos)
                {
                    if (kv.Value?.Structures == null) continue;
                    foreach (Structure s in kv.Value.Structures)
                        if (s?.Model != null) Register(s.Model.Src, null, "train:" + kv.Key);
                }
            }
            catch (Exception ex) { Notes.Add("Train models not listed: " + ex.Message); }
        }

        private void ReadModel(ModelEntry entry)
        {
            Model model = Model.FromSource(entry.Source);
            Mesh mesh = model.Mesh;
            if (mesh != null && !mesh.Disposed)
            {
                entry.MeshPointer = mesh.ComPointer.ToInt64();
                entry.Vertices = mesh.VertexCount;
                entry.Faces = mesh.FaceCount;
                entry.Stride = mesh.BytesPerVertex;
                MeshFlags options = mesh.CreationOptions;
                entry.IndexSize = (options & MeshFlags.Use32Bit) != 0 ? 4 : 2;
                entry.MeshOptions = options.ToString();
                try { entry.AttributeRanges = mesh.GetAttributeTable()?.Length ?? 0; }
                catch (SlimDXException) { }
            }
            MaterialInfo[] materials;
            try { materials = model.Materials; }
            catch (NullReferenceException) { return; } // a model without a material list
            foreach (MaterialInfo info in materials)
            {
                if (info == null) continue;
                entry.Materials++;
                if (info.Material.Diffuse.Alpha < 1f) entry.Translucent++;
                Texture texture = info.Texture;
                if (texture == null || texture.Disposed) continue;
                entry.Textured++;
                long pointer = texture.ComPointer.ToInt64();
                entry.Textures.Add(pointer);
                if (textureIndex.TryGetValue(pointer, out int t) && ResourceSize.HasAlpha(Textures[t].FormatNumber)) entry.AlphaTextured++;
            }
        }

        // ---------- 25 m blocks ----------
        private List<int[]> blockModels = new List<int[]>();

        private void ReadBlocks(BveTypeSet types, StructureDrawer drawer)
        {
            if (drawer == null) { Notes.Add("No structure drawer"); return; }
            var blocks = FastAccess.Getter<object[]>(types.GetClassInfoOf<StructureDrawer>().GetSourcePropertyGetterOf(nameof(StructureDrawer.Blocks)).Source);
            var list = FastAccess.Getter<IList>(types.GetClassInfoOf<StructureBlock>().GetSourcePropertyGetterOf(nameof(StructureBlock.Models)).Source);
            var model = FastAccess.Field<object>(types.GetClassInfoOf<LocatableModel>().GetSourceFieldOf(nameof(LocatableModel.Model)).Source);
            var vertices = FastAccess.Field<Vector3[]>(types.GetClassInfoOf<LocatableModel>().GetSourceFieldOf(nameof(LocatableModel.Vertices)).Source);
            if (blocks == null || list == null || model == null) { Notes.Add("The 25 m blocks cannot be read in this BVE version"); return; }
            BlockMin = drawer.MinDrawBlockIndex;
            BlockMaxPlus1 = drawer.MaxDrawBlockIndexPlus1;
            object[] all = blocks(drawer.Src);
            for (int i = 0; all != null && i < all.Length; i++)
            {
                if (all[i] == null) continue;
                var entry = new BlockEntry { Source = all[i], Index = i, InRange = i >= BlockMin && i < BlockMaxPlus1 };
                Blocks.Add(entry);
                IList items = list(all[i]);
                int count = items?.Count ?? 0;
                var ids = new int[count];
                for (int k = 0; k < count; k++)
                {
                    ids[k] = -1;
                    object item = items[k];
                    object source = item == null ? null : model(item);
                    if (source == null) { entry.NoModel++; continue; } // e.g. signals choose their model while drawing
                    ids[k] = Register(source, null, "placed");
                    if (ids[k] < 0) continue;
                    entry.Models++;
                    ModelEntry m = Models[ids[k]];
                    m.Instances++;
                    if (entry.InRange) m.InRange++;
                    if (vertices != null && vertices(item) != null) { m.Deformed++; entry.Deformed++; }
                }
                blockModels.Add(ids);
            }
        }

        private void FinishBlocks()
        {
            var unique = new HashSet<int>();
            for (int b = 0; b < Blocks.Count; b++)
            {
                unique.Clear();
                foreach (int id in blockModels[b])
                {
                    if (id < 0) continue;
                    unique.Add(id);
                    Blocks[b].Triangles += Models[id].Faces;
                    Blocks[b].Vertices += Models[id].Vertices;
                    Blocks[b].Materials += Models[id].Materials;
                }
                Blocks[b].Unique = unique.Count;
            }
        }

        // ---------- textures and all other Direct3D objects ----------
        private readonly Dictionary<long, int> textureIndex = new Dictionary<long, int>();

        private static List<ComObject> LiveObjects()
        {
            lock (ObjectTable.SyncObject) return new List<ComObject>(ObjectTable.Objects);
        }

        /// <summary>Live SlimDX objects of the whole process by type. Cheap enough for automatic snapshots.</summary>
        public static Dictionary<string, object> CountObjects()
            => LiveObjects().GroupBy(o => o.GetType().Name).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)g.Count());

        private void ReadTextures()
        {
            List<ComObject> live = LiveObjects();
            D3DObjects = live.GroupBy(o => o.GetType().Name).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)g.Count());
            foreach (ComObject o in live)
            {
                if (!(o is Texture texture) || texture.Disposed) continue;
                long pointer = texture.ComPointer.ToInt64();
                if (textureIndex.ContainsKey(pointer)) continue;
                try
                {
                    SurfaceDescription d = texture.GetLevelDescription(0);
                    int levels = texture.LevelCount;
                    textureIndex[pointer] = Textures.Count;
                    Textures.Add(new TextureEntry
                    {
                        Source = texture, Pointer = pointer, Width = d.Width, Height = d.Height, Levels = levels, FormatNumber = (int)d.Format,
                        Format = d.Format.ToString(), Pool = d.Pool.ToString(), Usage = d.Usage.ToString(),
                        Bytes = ResourceSize.TextureBytes((int)d.Format, d.Width, d.Height, levels),
                    });
                }
                catch (SlimDXException ex) { Notes.Add("A texture could not be described: " + ex.Message); }
            }
        }

        private void FinishTextures()
        {
            for (int m = 0; m < Models.Count; m++)
                foreach (long pointer in Models[m].Textures)
                    if (textureIndex.TryGetValue(pointer, out int t)) { Textures[t].References++; Textures[t].Models.Add(m); }
            foreach (TextureEntry t in Textures)
                t.FirstModels = string.Join(" | ", t.Models.Take(5).Select(i => Name(Models[i])));
        }

        public static string Name(ModelEntry m) => m.Key ?? (m.Path == null ? "(" + m.Origin + ")" : System.IO.Path.GetFileName(m.Path));

        /// <summary>
        /// Compares the pixels of level 0 of textures that share size and format. Only pools with a system-memory copy are read,
        /// so the GPU is not involved. Stops when the time budget is used up and says how many were read.
        /// </summary>
        public unsafe Dictionary<string, object> FindSameContent(double budgetMs)
        {
            long start = Stopwatch.GetTimestamp();
            long limit = start + (long)(budgetMs * Stopwatch.Frequency / 1000);
            int read = 0, skipped = 0, left = 0;
            var candidates = Textures.GroupBy(t => new { t.Width, t.Height, t.FormatNumber }).Where(g => g.Count() > 1)
                .SelectMany(g => g).OrderByDescending(t => t.Bytes ?? 0).ToList();
            foreach (TextureEntry t in candidates)
            {
                if (Stopwatch.GetTimestamp() > limit) { left++; continue; }
                long? bytes = ResourceSize.LevelBytes(t.FormatNumber, t.Width, t.Height);
                if (bytes == null || t.Source == null || t.Source.Disposed || (t.Pool != "Managed" && t.Pool != "SystemMemory")) { skipped++; continue; }
                bool block = t.FormatNumber > 0xFFFF; // DXT: rows of 4 x 4 blocks
                int rows = block ? Math.Max(1, (t.Height + 3) / 4) : t.Height;
                int rowBytes = (int)(bytes.Value / rows);
                try
                {
                    DataRectangle locked = t.Source.LockRectangle(0, LockFlags.ReadOnly);
                    try { t.Hash = Hash((byte*)locked.Data.DataPointer, locked.Pitch, rows, rowBytes); read++; }
                    finally { t.Source.UnlockRectangle(0); locked.Data.Dispose(); }
                }
                catch (SlimDXException) { skipped++; }
            }
            var groups = Textures.Where(t => t.Hash != null).GroupBy(t => new { t.Width, t.Height, t.FormatNumber, t.Hash }).Where(g => g.Count() > 1).ToList();
            foreach (var g in groups) foreach (TextureEntry t in g) t.SameContent = g.Count();
            return new Dictionary<string, object>
            {
                { "compared", read }, { "not_readable", skipped }, { "not_reached_in_budget", left },
                { "groups", groups.Count }, { "extra_copies", groups.Sum(g => g.Count() - 1) },
                { "extra_copies_mb_estimated", Mb(groups.Sum(g => (g.Count() - 1) * (g.First().Bytes ?? 0))) },
                { "ms", Math.Round((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency, 1) },
            };
        }

        private static unsafe ulong Hash(byte* p, int pitch, int rows, int rowBytes)
        {
            ulong h = 14695981039346656037;
            for (int y = 0; y < rows; y++, p += pitch)
            {
                int x = 0;
                for (; x + 8 <= rowBytes; x += 8) { h = (h ^ *(ulong*)(p + x)) * 1099511628211; h ^= h >> 29; }
                for (; x < rowBytes; x++) h = (h ^ p[x]) * 1099511628211;
            }
            return h;
        }

        // ---------- output ----------
        public static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 2);

        public Dictionary<string, object> Summary()
        {
            var meshes = Models.Where(m => m.MeshPointer != 0).GroupBy(m => m.MeshPointer).Select(g => g.First()).ToList();
            var sameFile = Models.Where(m => m.Path != null).GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
            var used = Textures.Where(t => t.Models.Count > 0).ToList();
            return new Dictionary<string, object>
            {
                { "collect_ms", CollectMs },
                { "models", new Dictionary<string, object> {
                    { "unique", Models.Count }, { "structure_keys", Models.Sum(m => m.Keys) },
                    { "instances", Models.Sum(m => m.Instances) }, { "instances_put_between", Models.Sum(m => m.Deformed) },
                    { "never_placed", Models.Count(m => m.Instances == 0 && m.Origin == "structure") },
                    { "files_loaded_more_than_once", sameFile.Count }, { "extra_models_from_same_file", sameFile.Sum(g => g.Count() - 1) } } },
                { "meshes", new Dictionary<string, object> {
                    { "unique", meshes.Count }, { "vertices", meshes.Sum(m => (long)m.Vertices) }, { "triangles", meshes.Sum(m => (long)m.Faces) },
                    { "vertex_mb_estimated", Mb(meshes.Sum(m => m.VertexBytes)) }, { "index_mb_estimated", Mb(meshes.Sum(m => m.IndexBytes)) },
                    { "without_attribute_table", meshes.Count(m => m.AttributeRanges == 0) } } },
                { "textures", new Dictionary<string, object> {
                    { "live", Textures.Count }, { "used_by_models", used.Count },
                    { "mb_estimated", Mb(Textures.Sum(t => t.Bytes ?? 0)) }, { "used_by_models_mb_estimated", Mb(used.Sum(t => t.Bytes ?? 0)) },
                    { "unknown_format", Textures.Count(t => t.Bytes == null) },
                    { "pools", Textures.GroupBy(t => t.Pool).ToDictionary(g => g.Key, g => (object)new Dictionary<string, object> { { "count", g.Count() }, { "mb_estimated", Mb(g.Sum(t => t.Bytes ?? 0)) } }) },
                    { "formats", Textures.GroupBy(t => t.Format).ToDictionary(g => g.Key, g => (object)new Dictionary<string, object> { { "count", g.Count() }, { "mb_estimated", Mb(g.Sum(t => t.Bytes ?? 0)) } }) } } },
                { "blocks", new Dictionary<string, object> {
                    { "count", Blocks.Count }, { "draw_range_from", BlockMin }, { "draw_range_to_exclusive", BlockMaxPlus1 },
                    { "models_in_range", Blocks.Where(b => b.InRange).Sum(b => b.Models) }, { "triangles_in_range", Blocks.Where(b => b.InRange).Sum(b => b.Triangles) },
                    { "materials_in_range", Blocks.Where(b => b.InRange).Sum(b => b.Materials) } } },
                { "d3d_objects", D3DObjects },
                { "notes", Notes },
            };
        }

        public static readonly Table<ModelEntry> ModelTable = new Table<ModelEntry>()
            .Column("key", m => m.Key).Column("origin", m => m.Origin).Column("keys", m => m.Keys).Column("path", m => m.Path)
            .Column("instances", m => m.Instances).Column("instances_in_range", m => m.InRange).Column("put_between", m => m.Deformed)
            .Column("vertices", m => m.Vertices).Column("triangles", m => m.Faces).Column("triangles_placed", m => (long)m.Faces * m.Instances)
            .Column("materials", m => m.Materials).Column("materials_textured", m => m.Textured)
            .Column("materials_translucent", m => m.Translucent).Column("materials_alpha_texture", m => m.AlphaTextured)
            .Column("textures", m => m.Textures.Distinct().Count()).Column("attribute_ranges", m => m.AttributeRanges < 0 ? (object)null : m.AttributeRanges)
            .Column("vertex_bytes_estimated", m => m.VertexBytes).Column("index_bytes_estimated", m => m.IndexBytes)
            .Column("mesh_options", m => m.MeshOptions).Column("load_ms", m => m.LoadMs);

        public static readonly Table<BlockEntry> BlockTable = new Table<BlockEntry>()
            .Column("block", b => b.Index).Column("from_m", b => b.Index * 25).Column("in_draw_range", b => b.InRange)
            .Column("models", b => b.Models).Column("unique_models", b => b.Unique).Column("put_between", b => b.Deformed)
            .Column("without_model", b => b.NoModel).Column("triangles", b => b.Triangles).Column("vertices", b => b.Vertices)
            .Column("materials", b => b.Materials);

        public static readonly Table<TextureEntry> TextureTable = new Table<TextureEntry>()
            .Column("id", t => t.Pointer.ToString("x")).Column("width", t => t.Width).Column("height", t => t.Height)
            .Column("format", t => t.Format).Column("mip_levels", t => t.Levels).Column("pool", t => t.Pool).Column("usage", t => t.Usage)
            .Column("bytes_estimated", t => t.Bytes).Column("models", t => t.Models.Count).Column("materials", t => t.References)
            .Column("same_content", t => t.SameContent).Column("used_by", t => t.FirstModels);
    }
}
