using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BveTypes;
using BveTypes.ClassWrappers;
using HarmonyLib;
using SlimDX;

namespace BveDevBridge.Profiling
{
    internal enum ProfileDetail { Frame, Block, Model }

    /// <summary>Everything kept per frame. A struct in a preallocated array: recording a frame allocates nothing.</summary>
    internal struct FrameRecord
    {
        public long Start, Interval;
        public long MainDraw, Render, Scene, Objects, Structures, Trains, Background, Panel, Assistants, Plugins;
        public int ObjectDraws, StructureDraws, BlockDraws, ModelDraws, EmptyModelDraws;
        public long DrawCalls, UserPointerDraws, Triangles, VertexRange, SetTexture, TextureChange, SetMaterial, SetTransform, SetRenderState, SetStreamSource;
        public int Gc0, Gc1, Gc2;
        public long Allocated;
        public long UiCpu, ProcessCpu, PageFaults; // CPU times in 100 ns
        public double Location;
        public int BlockMin, BlockMaxPlus1;
    }

    /// <summary>
    /// Temporary rendering profiler. Nothing below is hooked until <see cref="Start"/>; <see cref="Stop"/> removes it all again.
    /// The hooks are static Harmony methods: no argument arrays, no wrappers, no boxing. UI thread only.
    ///   Frame: about ten timers per frame + the Direct3D counters.   Block: + each 25 m block.   Model: + every Model.Draw.
    /// All times are wall-clock time spent on the CPU side of a call. They are not GPU times.
    /// </summary>
    internal static class RenderProfiler
    {
        private const string HarmonyId = "BveDevBridge.RenderProfiler";
        private const int WarmupFrames = 3;

        // ---------- state read by the hooks ----------
        private static bool active;
        private static bool frameOpen;
        private static int warmup;
        private static FrameRecord f;
        private static FrameRecord baseline;             // running totals at the start of the current frame
        private static FrameRecord[] frames;
        private static int frameCount;
        private static int detailFrames; // frames whose draws are in the block and model totals: also the one that is still open at a stop
        private static long deadline;
        private static ProfileDetail detail;
        private static Func<object, double> readLocation;
        private static object locationSource;
        private static Func<object, int> readBlockMin, readBlockMax;
        private static object structureDrawer;
        private static Func<long> readAllocated;

        private static IdentityIndex modelIndex, blockIndex;
        private static List<object> unknownModels;
        private static long[] modelDraws, modelTicks, modelCalls, modelTriangles, modelEmpty; // [index * 2 + pass]
        private static long[] blockDraws, blockTicks, blockModels, blockCalls, blockTriangles;
        private static long callsBefore, trianglesBefore, blockCallsBefore, blockTrianglesBefore;
        private static int blockModelsBefore;

        // ---------- session ----------
        public static bool Running { get; private set; }
        public static bool StopRequested { get; private set; }
        public static string StopReason { get; private set; }
        public static ProfileResult Result { get; private set; }
        private static ResourceInventory inventory;
        private static Harmony harmony;
        private static Dictionary<string, object> hooks;
        private static string label;
        private static DateTime started;
        private static long threadStart, processStart, systemStart, wallStart;
        private static int cutFrom;
        private static long cutThread, cutProcess, cutSystem, cutWall;

        public static int Frames => frameCount;

        public static Dictionary<string, object> Start(BveTypeSet types, Scenario scenario, int generation, ProfileDetail level, string name, int maxFrames, double maxSeconds)
        {
            if (Running) throw new BridgeException("BUSY", "A profile is already running");
            long setup = Stopwatch.GetTimestamp();
            detail = level;
            label = name;
            hooks = new Dictionary<string, object>();
            frames = new FrameRecord[maxFrames];
            frameCount = detailFrames = 0; warmup = WarmupFrames; frameOpen = false; cutFrom = 0;
            f = default; baseline = default;
            StopRequested = false; StopReason = null;
            ObjectDrawer drawer = scenario.ObjectDrawer;

            readLocation = Reader("location", () => FastAccess.Field<double>(types.GetClassInfoOf<VehicleLocation>().GetSourceFieldOf(nameof(VehicleLocation.Location)).Source));
            locationSource = scenario.VehicleLocation?.Src;
            readBlockMin = Reader("draw_range_from", () => FastAccess.Field<int>(types.GetClassInfoOf<StructureDrawer>().GetSourceFieldOf(nameof(StructureDrawer.MinDrawBlockIndex)).Source));
            readBlockMax = Reader("draw_range_to", () => FastAccess.Field<int>(types.GetClassInfoOf<StructureDrawer>().GetSourceFieldOf(nameof(StructureDrawer.MaxDrawBlockIndexPlus1)).Source));
            structureDrawer = drawer?.StructureDrawer?.Src;
            readAllocated = AllocatedBytesReader();

            inventory = null;
            if (level != ProfileDetail.Frame)
            {
                inventory = ResourceInventory.Collect(types, scenario, generation);
                PrepareBlocks();
                if (level == ProfileDetail.Model) PrepareModels();
            }

            Running = true;
            try
            {
                Patch(types);
                string error = null;
                bool counted = false;
                try { counted = D3D9Counters.Install(Direct3DProvider.Instance?.Device, out error); }
                catch (Exception ex) { error = ex.Message; }
                hooks["direct3d_calls"] = counted ? "ok" : "unavailable: " + error;
            }
            catch
            {
                Running = false;
                Unpatch();
                Release();
                throw;
            }
            started = DateTime.Now;
            CpuClock.Bind();
            threadStart = cutThread = CpuClock.UiThread;
            processStart = cutProcess = CpuClock.Process;
            systemStart = cutSystem = CpuClock.System;
            wallStart = cutWall = Stopwatch.GetTimestamp();
            deadline = wallStart + (long)(maxSeconds * Stopwatch.Frequency);
            active = true;
            return new Dictionary<string, object>
            {
                { "detail", level.ToString().ToLowerInvariant() }, { "max_frames", maxFrames }, { "max_seconds", maxSeconds }, { "warmup_frames", WarmupFrames },
                { "setup_ms", Ms(Stopwatch.GetTimestamp() - setup) }, { "hooks", hooks }, { "inventory_ms", inventory?.CollectMs },
            };
        }

        public static void RequestStop(string reason)
        {
            if (!Running || StopRequested) return;
            active = false;
            StopRequested = true;
            StopReason = reason;
        }

        /// <summary>Removes the hooks and builds the result. Never called from inside a hook.</summary>
        public static ProfileResult Stop(string reason)
        {
            if (!Running) return Result;
            active = false;
            Dictionary<string, object> cpu = CpuUse(CpuClock.UiThread - threadStart, CpuClock.Process - processStart, CpuClock.System - systemStart, Stopwatch.GetTimestamp() - wallStart);
            int rehooked = D3D9Counters.Rehooked, foreign = D3D9Counters.Foreign;
            if (D3D9Counters.DeviceLost) hooks["direct3d_calls"] = "stopped: BVE released the Direct3D device";
            Running = false;
            StopRequested = false;
            Unpatch();
            ProfileResult result = null;
            try
            {
                Dictionary<string, object> summary = Summarize(0, frameCount, cpu);
                summary["label"] = label;
                summary["detail"] = detail.ToString().ToLowerInvariant();
                summary["started"] = started.ToString("yyyy-MM-dd HH:mm:ss");
                summary["stopped_by"] = StopReason ?? reason;
                summary["hooks"] = hooks;
                summary["direct3d_entries_hooked_again"] = rehooked;
                if (foreign > 0) summary["direct3d_entries_taken_by_another_program"] = foreign; // counts may then be incomplete
                result = new ProfileResult(summary, frames, frameCount, inventory, detail);
                if (detail != ProfileDetail.Frame) FillDetail(result);
            }
            finally
            {
                Release();
            }
            return Result = result;
        }

        /// <summary>Summary of the frames since the previous cut; lets one session measure many places.</summary>
        public static Dictionary<string, object> Cut()
        {
            if (!Running) throw new BridgeException(BridgeException.Codes.NotFound, "No profile is running");
            long wall = Stopwatch.GetTimestamp(), ui = CpuClock.UiThread, process = CpuClock.Process, system = CpuClock.System;
            Dictionary<string, object> summary = Summarize(cutFrom, frameCount, CpuUse(ui - cutThread, process - cutProcess, system - cutSystem, wall - cutWall));
            cutFrom = frameCount; cutThread = ui; cutProcess = process; cutSystem = system; cutWall = wall;
            return summary;
        }

        private static void Release()
        {
            inventory?.ReleaseReferences();
            inventory = null;
            modelIndex = blockIndex = null;
            unknownModels = null;
            frames = null;
            locationSource = structureDrawer = null;
            modelDraws = modelTicks = modelCalls = modelTriangles = modelEmpty = null;
            blockDraws = blockTicks = blockModels = blockCalls = blockTriangles = null;
        }

        /// <summary>A column that cannot be read is reported and left out; it must not stop the measurement.</summary>
        private static Func<object, T> Reader<T>(string name, Func<Func<object, T>> build)
        {
            try
            {
                Func<object, T> reader = build();
                hooks[name] = reader != null ? "ok" : "unavailable: unexpected type";
                return reader;
            }
            catch (Exception ex)
            {
                hooks[name] = "unavailable: " + ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        // ---------- hooks ----------
        private static void Patch(BveTypeSet types)
        {
            harmony = new Harmony(HarmonyId);
            Add(types, "main_draw", typeof(MainForm), nameof(MainForm.Draw), nameof(MainBefore), nameof(MainAfter), required: true);
            Add(types, "render", typeof(Direct3DProvider), nameof(Direct3DProvider.Render), nameof(Before), nameof(RenderAfter));
            Add(types, "scene", typeof(Scenario), nameof(Scenario.Draw), nameof(Before), nameof(SceneAfter));
            Add(types, "objects", typeof(ObjectDrawer), nameof(ObjectDrawer.Draw), nameof(Before), nameof(ObjectsAfter));
            Add(types, "structures", typeof(StructureDrawer), nameof(StructureDrawer.Draw), nameof(Before), nameof(StructuresAfter));
            Add(types, "trains", typeof(Train), nameof(Train.DrawCars), nameof(Before), nameof(TrainsAfter));
            Add(types, "background", typeof(Background), nameof(Background.Draw), nameof(Before), nameof(BackgroundAfter));
            Add(types, "panel", typeof(VehiclePanel), nameof(VehiclePanel.Draw), nameof(Before), nameof(PanelAfter));
            Add(types, "assistants", typeof(AssistantSet), nameof(AssistantSet.Draw), nameof(Before), nameof(AssistantsAfter));
            if (detail == ProfileDetail.Frame) return;
            Add(types, "blocks", typeof(StructureBlock), nameof(StructureBlock.Draw), nameof(BlockBefore), nameof(BlockAfter));
            if (detail != ProfileDetail.Model) return;
            Add(types, "models", typeof(Model), nameof(Model.Draw), nameof(ModelBefore), nameof(ModelAfter));
            try
            {
                MethodInfo deformed = FindPutBetweenDraw(types);
                if (deformed == null) hooks["put_between"] = "unavailable: no such method";
                else { PatchOne(deformed, nameof(ModelBefore), nameof(ModelAfter)); hooks["put_between"] = "ok"; }
            }
            catch (Exception ex) { hooks["put_between"] = "unavailable: " + ex.Message; }
        }

        private static void Add(BveTypeSet types, string name, Type wrapper, string method, string before, string after, bool required = false)
        {
            try
            {
                PatchOne(((TypeWrapping.ClassMemberSet)types.GetTypeInfoOf(wrapper)).GetSourceMethodOf(method).Source, before, after);
                hooks[name] = "ok";
            }
            catch (Exception ex) when (!required)
            {
                hooks[name] = "unavailable: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static void PatchOne(MethodBase target, string before, string after)
            => harmony.Patch(target, new HarmonyMethod(typeof(RenderProfiler), before) { priority = Priority.Last }, new HarmonyMethod(typeof(RenderProfiler), after) { priority = Priority.First });

        /// <summary>
        /// Structure[].PutBetween is drawn by its own method of the model class (provider, bool, Vector3[]). BveTypes has no name for
        /// it; that it exists and how to recognise it is known from BveShadow (chitte-101, MIT).
        /// </summary>
        private static MethodInfo FindPutBetweenDraw(BveTypeSet types)
        {
            var model = types.GetClassInfoOf<Model>();
            Type provider = model.GetSourceMethodOf(nameof(Model.Draw)).Source.GetParameters()[0].ParameterType;
            return model.OriginalType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).FirstOrDefault(m =>
            {
                ParameterInfo[] p = m.GetParameters();
                return m.ReturnType == typeof(void) && p.Length == 3 && p[0].ParameterType == provider && p[1].ParameterType == typeof(bool) && p[2].ParameterType == typeof(Vector3[]);
            });
        }

        private static void Unpatch()
        {
            try { harmony?.UnpatchAll(HarmonyId); }
            catch (Exception ex) { hooks["remove"] = ex.GetType().Name + ": " + ex.Message; }
            harmony = null;
            D3D9Counters.Uninstall();
        }

        private static void Before(out long __state) => __state = Stopwatch.GetTimestamp();
        private static void RenderAfter(long __state) => f.Render += Stopwatch.GetTimestamp() - __state;
        private static void SceneAfter(long __state) => f.Scene += Stopwatch.GetTimestamp() - __state;
        private static void ObjectsAfter(long __state) { f.Objects += Stopwatch.GetTimestamp() - __state; f.ObjectDraws++; }
        private static void StructuresAfter(long __state) { f.Structures += Stopwatch.GetTimestamp() - __state; f.StructureDraws++; }
        private static void TrainsAfter(long __state) => f.Trains += Stopwatch.GetTimestamp() - __state;
        private static void BackgroundAfter(long __state) => f.Background += Stopwatch.GetTimestamp() - __state;
        private static void PanelAfter(long __state) => f.Panel += Stopwatch.GetTimestamp() - __state;
        private static void AssistantsAfter(long __state) => f.Assistants += Stopwatch.GetTimestamp() - __state;
        private static void MainAfter(long __state) => f.MainDraw += Stopwatch.GetTimestamp() - __state;

        private static long pluginsStart;
        public static void PluginsBefore() { if (active) pluginsStart = Stopwatch.GetTimestamp(); }
        public static void PluginsAfter()
        {
            if (active && pluginsStart != 0) f.Plugins += Stopwatch.GetTimestamp() - pluginsStart;
            pluginsStart = 0;
        }

        /// <summary>A frame runs from one MainForm.Draw to the next, so the simulation between them belongs to the earlier one.</summary>
        private static void MainBefore(out long __state)
        {
            long now = __state = Stopwatch.GetTimestamp();
            if (!active) return;
            D3D9Counters.Verify();
            FrameRecord total = Totals();
            if (frameOpen)
            {
                if (warmup > 0)
                {
                    if (--warmup == 0 && detail != ProfileDetail.Frame) ClearDetail();
                }
                else
                {
                    f.Interval = now - f.Start;
                    f.DrawCalls = total.DrawCalls - baseline.DrawCalls;
                    f.UserPointerDraws = total.UserPointerDraws - baseline.UserPointerDraws;
                    f.Triangles = total.Triangles - baseline.Triangles;
                    f.VertexRange = total.VertexRange - baseline.VertexRange;
                    f.SetTexture = total.SetTexture - baseline.SetTexture;
                    f.TextureChange = total.TextureChange - baseline.TextureChange;
                    f.SetMaterial = total.SetMaterial - baseline.SetMaterial;
                    f.SetTransform = total.SetTransform - baseline.SetTransform;
                    f.SetRenderState = total.SetRenderState - baseline.SetRenderState;
                    f.SetStreamSource = total.SetStreamSource - baseline.SetStreamSource;
                    f.Gc0 = total.Gc0 - baseline.Gc0; f.Gc1 = total.Gc1 - baseline.Gc1; f.Gc2 = total.Gc2 - baseline.Gc2;
                    f.Allocated = total.Allocated - baseline.Allocated;
                    f.UiCpu = total.UiCpu - baseline.UiCpu; f.ProcessCpu = total.ProcessCpu - baseline.ProcessCpu;
                    f.PageFaults = total.PageFaults - baseline.PageFaults;
                    frames[frameCount++] = f;
                    if (frameCount == frames.Length || now >= deadline)
                    {
                        RequestStop(frameCount == frames.Length ? "max_frames" : "max_seconds");
                        return;
                    }
                }
            }
            baseline = total;
            f = default;
            f.Start = now;
            if (readLocation != null && locationSource != null) f.Location = readLocation(locationSource);
            if (readBlockMin != null && readBlockMax != null && structureDrawer != null) { f.BlockMin = readBlockMin(structureDrawer); f.BlockMaxPlus1 = readBlockMax(structureDrawer); }
            frameOpen = true;
            if (warmup == 0) detailFrames++;
        }

        private static FrameRecord Totals()
        {
            FrameRecord t = default;
            t.DrawCalls = D3D9Counters.DrawCalls;
            t.UserPointerDraws = D3D9Counters.Read(D3D9Stubs.DrawPrimitiveUP) + D3D9Counters.Read(D3D9Stubs.DrawIndexedPrimitiveUP);
            t.Triangles = D3D9Counters.Triangles;
            t.VertexRange = D3D9Counters.Read(D3D9Stubs.VertexRange);
            t.SetTexture = D3D9Counters.Read(D3D9Stubs.SetTexture);
            t.TextureChange = D3D9Counters.Read(D3D9Stubs.TextureChange);
            t.SetMaterial = D3D9Counters.Read(D3D9Stubs.SetMaterial);
            t.SetTransform = D3D9Counters.Read(D3D9Stubs.SetTransform);
            t.SetRenderState = D3D9Counters.Read(D3D9Stubs.SetRenderState);
            t.SetStreamSource = D3D9Counters.Read(D3D9Stubs.SetStreamSource);
            t.Gc0 = GC.CollectionCount(0); t.Gc1 = GC.CollectionCount(1); t.Gc2 = GC.CollectionCount(2);
            if (readAllocated != null) t.Allocated = readAllocated();
            t.UiCpu = CpuClock.UiThread; t.ProcessCpu = CpuClock.Process; t.PageFaults = CpuClock.PageFaults;
            return t;
        }

        private static void BlockBefore(out long __state)
        {
            blockCallsBefore = D3D9Counters.DrawCalls;
            blockTrianglesBefore = D3D9Counters.Triangles;
            blockModelsBefore = f.ModelDraws;
            __state = Stopwatch.GetTimestamp();
        }

        private static void BlockAfter(object __instance, bool __2, long __state)
        {
            long ticks = Stopwatch.GetTimestamp() - __state;
            f.BlockDraws++;
            if (!active) return;
            int i = blockIndex.Find(__instance);
            if (i < 0) return;
            i = i * 2 + (__2 ? 1 : 0);
            blockDraws[i]++;
            blockTicks[i] += ticks;
            blockModels[i] += f.ModelDraws - blockModelsBefore;
            blockCalls[i] += D3D9Counters.DrawCalls - blockCallsBefore;
            blockTriangles[i] += D3D9Counters.Triangles - blockTrianglesBefore;
        }

        private static void ModelBefore(out long __state)
        {
            callsBefore = D3D9Counters.DrawCalls;
            trianglesBefore = D3D9Counters.Triangles;
            __state = Stopwatch.GetTimestamp();
        }

        private static void ModelAfter(object __instance, bool __1, long __state)
        {
            long ticks = Stopwatch.GetTimestamp() - __state;
            long calls = D3D9Counters.DrawCalls - callsBefore;
            f.ModelDraws++;
            if (calls == 0) f.EmptyModelDraws++;
            if (!active) return;
            int i = modelIndex.Find(__instance);
            if (i < 0)
            {
                i = modelIndex.Count;
                if (!modelIndex.TryAdd(__instance, i)) return;
                unknownModels.Add(__instance);
            }
            i = i * 2 + (__1 ? 1 : 0);
            modelDraws[i]++;
            modelTicks[i] += ticks;
            modelCalls[i] += calls;
            modelTriangles[i] += D3D9Counters.Triangles - trianglesBefore;
            if (calls == 0) modelEmpty[i]++;
        }

        private static void PrepareModels()
        {
            int capacity = inventory.Models.Count + 4096; // room for models that only appear while drawing (panel, plug-ins)
            modelIndex = new IdentityIndex(capacity);
            unknownModels = new List<object>(256);
            for (int i = 0; i < inventory.Models.Count; i++) modelIndex.TryAdd(inventory.Models[i].Source, i);
            modelDraws = new long[capacity * 2]; modelTicks = new long[capacity * 2]; modelCalls = new long[capacity * 2];
            modelTriangles = new long[capacity * 2]; modelEmpty = new long[capacity * 2];
        }

        private static void PrepareBlocks()
        {
            int n = inventory.Blocks.Count;
            blockIndex = new IdentityIndex(Math.Max(1, n));
            for (int i = 0; i < n; i++) blockIndex.TryAdd(inventory.Blocks[i].Source, i);
            blockDraws = new long[n * 2]; blockTicks = new long[n * 2]; blockModels = new long[n * 2]; blockCalls = new long[n * 2]; blockTriangles = new long[n * 2];
        }

        private static void ClearDetail()
        {
            foreach (long[] a in new[] { modelDraws, modelTicks, modelCalls, modelTriangles, modelEmpty, blockDraws, blockTicks, blockModels, blockCalls, blockTriangles })
                if (a != null) Array.Clear(a, 0, a.Length);
        }

        // ---------- results ----------
        private static void FillDetail(ProfileResult r)
        {
            for (int i = 0; i < inventory.Blocks.Count; i++)
                if (blockDraws[i * 2] + blockDraws[i * 2 + 1] > 0)
                    r.Blocks.Add(new ProfileResult.BlockRow
                    {
                        Block = inventory.Blocks[i], Frames = detailFrames, Draws = blockDraws[i * 2] + blockDraws[i * 2 + 1],
                        OpaqueTicks = blockTicks[i * 2], TranslucentTicks = blockTicks[i * 2 + 1], ModelDraws = blockModels[i * 2] + blockModels[i * 2 + 1],
                        Calls = blockCalls[i * 2] + blockCalls[i * 2 + 1], Triangles = blockTriangles[i * 2] + blockTriangles[i * 2 + 1],
                    });
            if (detail != ProfileDetail.Model) return;
            for (int i = 0; i < modelIndex.Count; i++)
            {
                if (modelDraws[i * 2] + modelDraws[i * 2 + 1] == 0) continue;
                ResourceInventory.ModelEntry m = i < inventory.Models.Count ? inventory.Models[i]
                    : new ResourceInventory.ModelEntry { Origin = "drawn only", Path = ModelFiles.Find(unknownModels[i - inventory.Models.Count])?.Path };
                r.Models.Add(new ProfileResult.ModelRow
                {
                    Model = m, Frames = detailFrames, OpaqueDraws = modelDraws[i * 2], TranslucentDraws = modelDraws[i * 2 + 1],
                    OpaqueTicks = modelTicks[i * 2], TranslucentTicks = modelTicks[i * 2 + 1], OpaqueCalls = modelCalls[i * 2], TranslucentCalls = modelCalls[i * 2 + 1],
                    Triangles = modelTriangles[i * 2] + modelTriangles[i * 2 + 1], EmptyDraws = modelEmpty[i * 2] + modelEmpty[i * 2 + 1],
                });
            }
        }

        public static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 3);

        private static Dictionary<string, object> Summarize(int from, int to, Dictionary<string, object> cpuUse)
        {
            int n = to - from;
            var d = new Dictionary<string, object> { { "frames", n } };
            if (n == 0) { d["note"] = "No complete frame was drawn (BVE minimised, or the time was too short)"; return d; }
            double[] Pick(Func<FrameRecord, double> read)
            {
                var a = new double[n];
                for (int i = 0; i < n; i++) a[i] = read(frames[from + i]);
                return a;
            }
            Dictionary<string, object> Time(Func<FrameRecord, long> read) => Statistics.Describe(Pick(r => read(r) * 1000.0 / Stopwatch.Frequency));
            Dictionary<string, object> Count(Func<FrameRecord, long> read)
            {
                double[] a = Pick(r => read(r));
                return new Dictionary<string, object> { { "mean", Math.Round(Statistics.Mean(a), 1) }, { "max", a.Max() } };
            }
            bool Hooked(string name) => hooks.TryGetValue(name, out object state) && (state as string) == "ok";

            double seconds = Pick(r => r.Interval).Sum() / Stopwatch.Frequency;
            d["seconds"] = Math.Round(seconds, 3);
            d["fps"] = Math.Round(n / seconds, 2);
            d["frame_ms"] = Time(r => r.Interval);
            // Direct3DProvider.Render calls MainForm.Draw between BeginScene and EndScene, then shows the picture (Present).
            var cpu = new Dictionary<string, object>();
            if (Hooked("render"))
            {
                cpu["render"] = Time(r => r.Render);
                cpu["render_outside_main_draw"] = Time(r => Math.Max(0, r.Render - r.MainDraw));
                cpu["outside_render"] = Time(r => Math.Max(0, r.Interval - r.Render));
            }
            cpu["main_draw"] = Time(r => r.MainDraw);
            if (Hooked("scene")) cpu["scene"] = Time(r => r.Scene);
            if (Hooked("objects")) cpu["objects"] = Time(r => r.Objects);
            if (Hooked("structures")) cpu["structures"] = Time(r => r.Structures);
            if (Hooked("trains")) cpu["trains"] = Time(r => r.Trains);
            if (Hooked("background")) cpu["background"] = Time(r => r.Background);
            if (Hooked("panel")) cpu["panel"] = Time(r => r.Panel);
            if (Hooked("assistants")) cpu["assistants"] = Time(r => r.Assistants);
            cpu["bveex_plugins"] = Time(r => r.Plugins);
            d["cpu_side_ms"] = cpu;

            var per = new Dictionary<string, object> { { "object_draws", Count(r => r.ObjectDraws) }, { "structure_draws", Count(r => r.StructureDraws) },
                { "blocks_in_range", Count(r => r.BlockMaxPlus1 - r.BlockMin) } };
            if (Hooked("blocks")) per["block_draws"] = Count(r => r.BlockDraws);
            if (Hooked("models"))
            {
                per["model_draws"] = Count(r => r.ModelDraws);
                per["model_draws_without_direct3d_draw"] = Count(r => r.EmptyModelDraws);
            }
            if (Hooked("direct3d_calls"))
            {
                per["direct3d_draw_calls"] = Count(r => r.DrawCalls);
                per["direct3d_draw_calls_from_user_memory"] = Count(r => r.UserPointerDraws);
                per["triangles"] = Count(r => r.Triangles);
                per["vertices_in_indexed_draws"] = Count(r => r.VertexRange);
                per["set_texture"] = Count(r => r.SetTexture);
                per["texture_changes_stage0"] = Count(r => r.TextureChange);
                per["set_material"] = Count(r => r.SetMaterial);
                per["set_transform"] = Count(r => r.SetTransform);
                per["set_render_state"] = Count(r => r.SetRenderState);
                per["set_stream_source"] = Count(r => r.SetStreamSource);
            }
            d["per_frame"] = per;

            double[] withGc = Pick(r => r.Gc2 > 0 ? r.Interval * 1000.0 / Stopwatch.Frequency : -1).Where(v => v >= 0).ToArray();
            double[] without = Pick(r => r.Gc2 == 0 ? r.Interval * 1000.0 / Stopwatch.Frequency : -1).Where(v => v >= 0).ToArray();
            var gc = new Dictionary<string, object>
            {
                { "gen0", Pick(r => r.Gc0).Sum() }, { "gen1", Pick(r => r.Gc1).Sum() }, { "gen2", Pick(r => r.Gc2).Sum() },
                { "frames_with_gen2", withGc.Length },
                { "frame_ms_mean_with_gen2", withGc.Length == 0 ? null : (object)Math.Round(Statistics.Mean(withGc), 2) },
                { "frame_ms_mean_without_gen2", without.Length == 0 ? null : (object)Math.Round(Statistics.Mean(without), 2) },
            };
            if (readAllocated != null)
            {
                double allocated = Pick(r => r.Allocated).Sum();
                gc["ui_thread_allocated_kb_per_frame"] = Math.Round(allocated / n / 1024, 1);
                gc["ui_thread_allocated_mb_per_s"] = Math.Round(allocated / seconds / 1048576, 2);
            }
            d["gc"] = gc;
            d["cpu_use"] = cpuUse;
            d["page_faults_per_frame"] = Math.Round(Statistics.Mean(Pick(r => r.PageFaults)), 1);
            d["location_m"] = new Dictionary<string, object> { { "from", Math.Round(frames[from].Location, 1) }, { "to", Math.Round(frames[to - 1].Location, 1) } };
            d["slowest_frames"] = Enumerable.Range(from, n).OrderByDescending(i => frames[i].Interval).Take(5).Select(i => new Dictionary<string, object>
            {
                { "frame", i }, { "ms", Ms(frames[i].Interval) }, { "main_draw_ms", Ms(frames[i].MainDraw) }, { "render_ms", Ms(frames[i].Render) }, { "scene_ms", Ms(frames[i].Scene) },
                { "bveex_plugins_ms", Ms(frames[i].Plugins) }, { "ui_thread_cpu_ms", frames[i].UiCpu / 10000.0 }, { "process_cpu_ms", frames[i].ProcessCpu / 10000.0 },
                { "page_faults", frames[i].PageFaults }, { "gen0", frames[i].Gc0 }, { "gen2", frames[i].Gc2 }, { "location_m", Math.Round(frames[i].Location, 1) },
            }).ToList();
            return d;
        }

        /// <summary>GC.GetAllocatedBytesForCurrentThread exists from .NET Framework 4.8; null on anything older.</summary>
        private static Func<long> AllocatedBytesReader()
        {
            MethodInfo m = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
            return m == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), m);
        }

        /// <summary>From CPU times (100 ns) and elapsed time (Stopwatch ticks). System figures cover every program on the PC.</summary>
        private static Dictionary<string, object> CpuUse(long ui, long process, long system, long wall)
        {
            if (wall <= 0) return null;
            double elapsed = (double)wall / Stopwatch.Frequency * 1e7;
            return new Dictionary<string, object>
            {
                { "ui_thread_percent", Math.Round(100 * ui / elapsed, 1) }, { "bve_cores", Math.Round(process / elapsed, 2) },
                { "all_programs_cores", Math.Round(system / elapsed, 2) }, { "logical_processors", Environment.ProcessorCount },
            };
        }
    }

    /// <summary>What remains of a finished profile. Holds no reference to objects of BVE.</summary>
    internal sealed class ProfileResult
    {
        internal sealed class ModelRow
        {
            public ResourceInventory.ModelEntry Model;
            public int Frames;
            public long OpaqueDraws, TranslucentDraws, OpaqueTicks, TranslucentTicks, OpaqueCalls, TranslucentCalls, Triangles, EmptyDraws;
        }

        internal sealed class BlockRow
        {
            public ResourceInventory.BlockEntry Block;
            public int Frames;
            public long Draws, OpaqueTicks, TranslucentTicks, ModelDraws, Calls, Triangles;
        }

        public readonly Dictionary<string, object> Summary;
        public readonly ProfileDetail Detail;
        public readonly List<ModelRow> Models = new List<ModelRow>();
        public readonly List<BlockRow> Blocks = new List<BlockRow>();
        public string Folder;
        private FrameRecord[] frames;
        private readonly int count;

        public ProfileResult(Dictionary<string, object> summary, FrameRecord[] frames, int count, ResourceInventory inventory, ProfileDetail detail)
        {
            Summary = summary;
            this.frames = frames;
            this.count = count;
            Detail = detail;
            if (inventory != null) summary["resources"] = inventory.Summary();
        }

        private static double PerFrame(long total, int frames) => frames == 0 ? 0 : Math.Round((double)total / frames, 3);
        private static double MsPerFrame(long ticks, int frames) => frames == 0 ? 0 : Math.Round(ticks * 1000.0 / Stopwatch.Frequency / frames, 5);

        public static readonly Table<ModelRow> ModelTable = new Table<ModelRow>()
            .Column("name", r => ResourceInventory.Name(r.Model)).Column("cpu_ms_per_frame", r => MsPerFrame(r.OpaqueTicks + r.TranslucentTicks, r.Frames))
            .Column("model_draws_per_frame", r => PerFrame(r.OpaqueDraws + r.TranslucentDraws, r.Frames))
            .Column("direct3d_draws_per_frame", r => PerFrame(r.OpaqueCalls + r.TranslucentCalls, r.Frames))
            .Column("triangles_per_frame", r => PerFrame(r.Triangles, r.Frames))
            .Column("draws_without_direct3d_per_frame", r => PerFrame(r.EmptyDraws, r.Frames))
            .Column("translucent_direct3d_draws_per_frame", r => PerFrame(r.TranslucentCalls, r.Frames))
            .Column("translucent_cpu_ms_per_frame", r => MsPerFrame(r.TranslucentTicks, r.Frames))
            .Column("instances", r => r.Model.Instances).Column("instances_in_range", r => r.Model.InRange).Column("vertices", r => r.Model.Vertices).Column("triangles", r => r.Model.Faces)
            .Column("materials", r => r.Model.Materials).Column("attribute_ranges", r => r.Model.AttributeRanges < 0 ? (object)null : r.Model.AttributeRanges)
            .Column("origin", r => r.Model.Origin).Column("path", r => r.Model.Path);

        public static readonly Table<BlockRow> BlockTable = new Table<BlockRow>()
            .Column("block", r => r.Block.Index).Column("from_m", r => r.Block.Index * 25)
            .Column("cpu_ms_per_frame", r => MsPerFrame(r.OpaqueTicks + r.TranslucentTicks, r.Frames)).Column("translucent_cpu_ms_per_frame", r => MsPerFrame(r.TranslucentTicks, r.Frames))
            .Column("model_draws_per_frame", r => PerFrame(r.ModelDraws, r.Frames)).Column("direct3d_draws_per_frame", r => PerFrame(r.Calls, r.Frames))
            .Column("triangles_per_frame", r => PerFrame(r.Triangles, r.Frames)).Column("block_draws_per_frame", r => PerFrame(r.Draws, r.Frames))
            .Column("models", r => r.Block.Models).Column("unique_models", r => r.Block.Unique).Column("put_between", r => r.Block.Deformed)
            .Column("triangles", r => r.Block.Triangles).Column("vertices", r => r.Block.Vertices).Column("materials", r => r.Block.Materials);

        private static readonly Table<KeyValuePair<int, FrameRecord>> FrameTable = new Table<KeyValuePair<int, FrameRecord>>()
            .Column("frame", r => r.Key).Column("location_m", r => Math.Round(r.Value.Location, 2)).Column("interval_ms", r => RenderProfiler.Ms(r.Value.Interval))
            .Column("main_draw_ms", r => RenderProfiler.Ms(r.Value.MainDraw)).Column("render_ms", r => RenderProfiler.Ms(r.Value.Render)).Column("scene_ms", r => RenderProfiler.Ms(r.Value.Scene))
            .Column("objects_ms", r => RenderProfiler.Ms(r.Value.Objects)).Column("structures_ms", r => RenderProfiler.Ms(r.Value.Structures)).Column("trains_ms", r => RenderProfiler.Ms(r.Value.Trains))
            .Column("background_ms", r => RenderProfiler.Ms(r.Value.Background)).Column("panel_ms", r => RenderProfiler.Ms(r.Value.Panel)).Column("assistants_ms", r => RenderProfiler.Ms(r.Value.Assistants))
            .Column("bveex_plugins_ms", r => RenderProfiler.Ms(r.Value.Plugins)).Column("block_draws", r => r.Value.BlockDraws).Column("model_draws", r => r.Value.ModelDraws)
            .Column("model_draws_without_direct3d_draw", r => r.Value.EmptyModelDraws).Column("direct3d_draw_calls", r => r.Value.DrawCalls).Column("triangles", r => r.Value.Triangles)
            .Column("vertices_in_indexed_draws", r => r.Value.VertexRange).Column("set_texture", r => r.Value.SetTexture).Column("texture_changes_stage0", r => r.Value.TextureChange)
            .Column("set_material", r => r.Value.SetMaterial).Column("set_transform", r => r.Value.SetTransform).Column("set_render_state", r => r.Value.SetRenderState)
            .Column("gen0", r => r.Value.Gc0).Column("gen1", r => r.Value.Gc1).Column("gen2", r => r.Value.Gc2).Column("ui_thread_allocated_bytes", r => r.Value.Allocated)
            .Column("ui_thread_cpu_ms", r => r.Value.UiCpu / 10000.0).Column("process_cpu_ms", r => r.Value.ProcessCpu / 10000.0).Column("page_faults", r => r.Value.PageFaults)
            .Column("block_from", r => r.Value.BlockMin).Column("block_to_exclusive", r => r.Value.BlockMaxPlus1);

        /// <summary>Queues the files and lets go of the frame records. Returns the final paths.</summary>
        public Dictionary<string, object> Export(string label)
        {
            Folder = ProfileFiles.NewFolder("render", label);
            FrameRecord[] kept = frames;
            frames = null;
            var files = new Dictionary<string, Func<string>> { { "frames.csv", () => FrameTable.Csv(Enumerable.Range(0, count).Select(i => new KeyValuePair<int, FrameRecord>(i, kept[i]))) } };
            if (Detail != ProfileDetail.Frame) files["blocks.csv"] = () => BlockTable.Csv(Blocks.OrderBy(b => b.Block.Index));
            if (Detail == ProfileDetail.Model) files["models.csv"] = () => ModelTable.Csv(Models.OrderByDescending(m => m.OpaqueTicks + m.TranslucentTicks));
            files["summary.json"] = () => ProfileFiles.Json(Summary); // last: its appearance means that all files are complete
            ProfileFiles.WriteInBackground(Folder, files);
            return files.Keys.ToDictionary(k => k, k => (object)System.IO.Path.Combine(Folder, k));
        }
    }
}
