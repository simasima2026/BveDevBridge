using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using BveDevBridge.Profiling;
using BveTypes.ClassWrappers;

namespace BveDevBridge
{
    /// <summary>Frame-time history from the MainForm.Draw hook (UI thread only).</summary>
    internal sealed class PerfMonitor
    {
        private readonly long[] stamps = new long[600];
        private readonly long[] objectTicks = new long[600];
        private readonly long[] mainTicks = new long[600];
        private readonly long[] renderTicks = new long[600]; // of the frame before: Render returns after OnFrame
        private readonly long[] uiCpu = new long[600];
        private readonly int[] gen2 = new int[600];
        private int count, next;
        private long objectsStart, objectsSum;
        private static long mainStart, renderSum;

        /// <summary>Static hooks, so that timing the frame all the time costs a few nanoseconds and no allocation.</summary>
        public static void InstallTimers(MethodBase mainDraw, MethodBase render)
        {
            var harmony = new HarmonyLib.Harmony("BveDevBridge.FrameTimer");
            harmony.Patch(mainDraw, new HarmonyLib.HarmonyMethod(typeof(PerfMonitor), nameof(MainBegin)) { priority = HarmonyLib.Priority.First });
            harmony.Patch(render, new HarmonyLib.HarmonyMethod(typeof(PerfMonitor), nameof(RenderBegin)), new HarmonyLib.HarmonyMethod(typeof(PerfMonitor), nameof(RenderEnd)));
        }

        private static void MainBegin() => mainStart = Stopwatch.GetTimestamp();
        private static void RenderBegin(out long __state) => __state = Stopwatch.GetTimestamp();
        private static void RenderEnd(long __state) => renderSum += Stopwatch.GetTimestamp() - __state;

        public void ObjectsBegin() => objectsStart = Stopwatch.GetTimestamp();

        public void ObjectsEnd()
        {
            if (objectsStart != 0) objectsSum += Stopwatch.GetTimestamp() - objectsStart;
            objectsStart = 0;
        }

        public void OnFrame()
        {
            stamps[next] = Stopwatch.GetTimestamp();
            objectTicks[next] = objectsSum;
            objectsSum = 0;
            mainTicks[next] = mainStart == 0 ? 0 : stamps[next] - mainStart;
            renderTicks[next] = renderSum;
            renderSum = 0;
            uiCpu[next] = CpuClock.UiThread;
            gen2[next] = GC.CollectionCount(2);
            next = (next + 1) % stamps.Length;
            if (count < stamps.Length) count++;
        }

        public Dictionary<string, object> Describe(double windowSeconds)
        {
            var intervals = new List<double>();
            var objects = new List<double>();
            var main = new List<double>();
            var render = new List<double>();
            long cpu = 0;
            int collections = 0;
            double slowestWithGen2 = 0;
            long now = Stopwatch.GetTimestamp();
            long limit = now - (long)(windowSeconds * Stopwatch.Frequency);
            for (int i = 1; i < count; i++)
            {
                int at = (next - i + stamps.Length) % stamps.Length, before = (next - i - 1 + stamps.Length) % stamps.Length;
                long a = stamps[at];
                long b = stamps[before];
                if (b < limit) break;
                double ms = (a - b) * 1000.0 / Stopwatch.Frequency;
                intervals.Add(ms);
                objects.Add(objectTicks[at] * 1000.0 / Stopwatch.Frequency);
                main.Add(mainTicks[at] * 1000.0 / Stopwatch.Frequency);
                render.Add(renderTicks[at] * 1000.0 / Stopwatch.Frequency);
                cpu += uiCpu[at] - uiCpu[before];
                if (gen2[at] != gen2[before])
                {
                    collections += gen2[at] - gen2[before];
                    slowestWithGen2 = Math.Max(slowestWithGen2, ms);
                }
            }
            var d = new Dictionary<string, object> { { "window_s", windowSeconds }, { "frames", intervals.Count } };
            if (intervals.Count == 0)
            {
                d["note"] = "No frames drawn in the window (BVE minimised or blocked?)";
                return d;
            }
            intervals.Sort();
            double mean = intervals.Average();
            d["fps"] = Math.Round(1000.0 / mean, 1);
            d["frame_ms_mean"] = Math.Round(mean, 2);
            d["frame_ms_p95"] = Math.Round(intervals[(int)Math.Min(intervals.Count - 1, Math.Floor(intervals.Count * 0.95))], 2);
            d["frame_ms_max"] = Math.Round(intervals[intervals.Count - 1], 2);
            double[] sorted = intervals.ToArray();
            d["frame_ms_median"] = Math.Round(Statistics.Percentile(sorted, 50), 2);
            d["frame_ms_p99"] = Math.Round(Statistics.Percentile(sorted, 99), 2);
            d["objects_ms_mean"] = Math.Round(objects.Average(), 2); // CPU side of ObjectDrawer.Draw, not GPU time
            d["main_draw_ms_mean"] = Math.Round(main.Average(), 2);
            d["main_draw_ms_max"] = Math.Round(main.Max(), 2);
            d["render_ms_mean"] = Math.Round(render.Average(), 2); // main_draw plus BeginScene, EndScene and Present
            d["render_ms_max"] = Math.Round(render.Max(), 2);
            d["ui_thread_cpu_percent"] = Math.Round(cpu / 1e4 / intervals.Sum() * 100, 1);
            d["gen2_collections"] = collections;
            if (collections > 0) d["frame_ms_max_with_gen2"] = Math.Round(slowestWithGen2, 2);
            d["last_frame_age_ms"] = Math.Round((now - stamps[(next - 1 + stamps.Length) % stamps.Length]) * 1000.0 / Stopwatch.Frequency, 1);
            return d;
        }
    }

    /// <summary>Temporary override of the map's light (ambient / directional colour). Restored on reset or scenario change.</summary>
    internal sealed class LightControl
    {
        private object lightSrc;
        private Color? savedAmbient, savedDiffuse;
        public string Preset { get; private set; }

        private static readonly Dictionary<string, Color[]> Presets = new Dictionary<string, Color[]>
        {
            { "night", new[] { Color.FromArgb(38, 40, 58), Color.FromArgb(12, 12, 20) } },
            { "dusk", new[] { Color.FromArgb(110, 92, 92), Color.FromArgb(150, 110, 80) } },
            { "overcast", new[] { Color.FromArgb(150, 150, 155), Color.FromArgb(90, 90, 95) } },
            { "bright", new[] { Color.FromArgb(200, 200, 200), Color.FromArgb(200, 200, 200) } },
        };

        public static MapLight Find(Type lightType, Map map)
        {
            if (lightType == null || map == null) return null;
            foreach (MethodInfo m in map.Src.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.ReturnType == lightType && m.GetParameters().Length == 0)
                    return MapLight.FromSource(m.Invoke(map.Src, null));
            }
            return null;
        }

        public Dictionary<string, object> Apply(MapLight light, string preset, int[] ambient, int[] diffuse)
        {
            if (light == null) throw new BridgeException(BridgeException.Codes.Unsupported, "The map light could not be located in this BVE version");
            if (!ReferenceEquals(lightSrc, light.Src))
            {
                lightSrc = light.Src;
                savedAmbient = light.Ambient;
                savedDiffuse = light.Diffuse;
            }
            if (preset == "map")
            {
                Restore(light);
            }
            else
            {
                Color a, d;
                if (preset != null)
                {
                    if (!Presets.TryGetValue(preset, out Color[] p))
                        throw new BridgeException(BridgeException.Codes.BadRequest, "preset must be map, night, dusk, overcast or bright");
                    a = p[0]; d = p[1];
                }
                else
                {
                    a = ToColor(ambient, savedAmbient.Value);
                    d = ToColor(diffuse, savedDiffuse.Value);
                }
                light.Ambient = a;
                light.Diffuse = d;
                Preset = preset ?? "custom";
            }
            return Describe(light);
        }

        public void Restore(MapLight light)
        {
            if (light != null && ReferenceEquals(lightSrc, light.Src) && savedAmbient.HasValue)
            {
                light.Ambient = savedAmbient.Value;
                light.Diffuse = savedDiffuse.Value;
            }
            Preset = null;
        }

        public void Forget()
        {
            lightSrc = null; savedAmbient = savedDiffuse = null; Preset = null;
        }

        public Dictionary<string, object> Describe(MapLight light) => new Dictionary<string, object>
        {
            { "preset", Preset ?? "map" },
            { "ambient", light == null ? null : new[] { light.Ambient.R, light.Ambient.G, light.Ambient.B } },
            { "diffuse", light == null ? null : new[] { light.Diffuse.R, light.Diffuse.G, light.Diffuse.B } },
            { "map_ambient", savedAmbient.HasValue ? new[] { savedAmbient.Value.R, savedAmbient.Value.G, savedAmbient.Value.B } : null },
            { "map_diffuse", savedDiffuse.HasValue ? new[] { savedDiffuse.Value.R, savedDiffuse.Value.G, savedDiffuse.Value.B } : null },
        };

        private static Color ToColor(int[] rgb, Color fallback)
        {
            if (rgb == null) return fallback;
            if (rgb.Length != 3 || rgb.Any(v => v < 0 || v > 255)) throw new BridgeException(BridgeException.Codes.BadRequest, "colours are [r, g, b] with 0-255");
            return Color.FromArgb(rgb[0], rgb[1], rgb[2]);
        }
    }

    /// <summary>Lets inspection see further than BVE's usual block range (e.g. looking back from the free camera).
    /// BVE resets the per-direction distances every frame, so the override is re-applied before each 3D draw.
    /// The far clipping plane stays at BVE's draw distance.</summary>
    internal sealed class DrawRangeControl
    {
        public double? Front, Back;
        private bool refreshAfterReset;

        public bool Active => Front.HasValue || Back.HasValue;

        public void Set(double? front, double? back)
        {
            Front = front; Back = back;
            if (!Active) refreshAfterReset = true;
        }

        public void Reset()
        {
            if (Active) refreshAfterReset = true;
            Front = Back = null;
        }

        public void BeforeDraw(ObjectDrawer drawer)
        {
            DrawDistanceManager ddm = drawer.DrawDistanceManager;
            StructureDrawer sd = drawer.StructureDrawer;
            if (ddm == null || sd == null) return;
            if (Active)
            {
                double limit = ddm.DrawDistance;
                double front = Math.Min(limit, Math.Max(ddm.FrontDrawDistance, Front ?? 0));
                double back = Math.Min(limit, Math.Max(ddm.BackDrawDistance, Back ?? 0));
                if (front != ddm.FrontDrawDistance || back != ddm.BackDrawDistance)
                {
                    ddm.FrontDrawDistance = front;
                    ddm.BackDrawDistance = back;
                    sd.OnDrawLocationRangeUpdated(null, EventArgs.Empty);
                }
            }
            else if (refreshAfterReset)
            {
                refreshAfterReset = false;
                sd.OnDrawLocationRangeUpdated(null, EventArgs.Empty);
            }
        }

        public Dictionary<string, object> Describe(ObjectDrawer drawer)
        {
            var d = new Dictionary<string, object> { { "override_front_m", Front }, { "override_back_m", Back } };
            DrawDistanceManager ddm = drawer?.DrawDistanceManager;
            if (ddm != null)
            {
                d["draw_distance_m"] = ddm.DrawDistance;
                d["front_m"] = ddm.FrontDrawDistance;
                d["back_m"] = ddm.BackDrawDistance;
                d["facing"] = ddm.FacingDirection == 0 ? "front" : ddm.FacingDirection == 2 ? "back" : "side";
            }
            return d;
        }
    }

    internal static class SignalQuery
    {
        public static Dictionary<string, object> Describe(Scenario scenario, VehicleLocation loc, int ahead, int[] panelIndexes)
        {
            var d = new Dictionary<string, object>();
            SectionManager sm = scenario.SectionManager;
            if (sm != null)
            {
                d["current_signal_index"] = sm.CurrentSectionSignalIndex;
                d["current_limit_kmh"] = Kmh(sm.CurrentSectionSpeedLimit);
                d["forward_limit_kmh"] = Kmh(sm.ForwardSectionSpeedLimit);
                var sections = sm.Sections;
                int current = MapQueries.LastAtOrBefore(sections, loc.Location);
                d["section_index"] = current;
                var list = new List<Dictionary<string, object>>();
                for (int i = Math.Max(0, current); i < sections.Count && list.Count < ahead + 1; i++)
                {
                    Section s = Section.FromSource(sections[i].Src);
                    list.Add(new Dictionary<string, object>
                    {
                        { "index", i }, { "location_m", s.Location }, { "signal_index", s.CurrentSignalIndex },
                        { "distance_ahead_m", Math.Round(s.Location - loc.Location, 1) },
                    });
                }
                d["sections"] = list;
                try { d["stop_signal_sections"] = sm.StopSignalSectionIndexes; } catch (Exception) { }
                try { d["pretrain_location_m"] = sm.PreTrainLocation; } catch (Exception) { }
            }
            try
            {
                AtsPlugin ats = scenario.Vehicle?.Instruments?.AtsPlugin;
                int[] panel = ats?.PanelArray;
                if (panel != null)
                {
                    var values = new Dictionary<string, object>();
                    IEnumerable<int> idx = panelIndexes ?? Enumerable.Range(0, Math.Min(panel.Length, 256)).Where(i => panel[i] != 0);
                    foreach (int i in idx)
                        if (i >= 0 && i < panel.Length) values[i.ToString()] = panel[i];
                    d["ats_panel"] = values;
                    d["ats_panel_length"] = panel.Length;
                }
            }
            catch (Exception e)
            {
                d["ats_panel_error"] = e.GetType().Name + ": " + e.Message;
            }
            return d;
        }

        private static object Kmh(double mps) => double.IsInfinity(mps) || double.IsNaN(mps) || mps > 1e6 ? (object)null : Math.Round(mps * 3.6, 1);
    }

    /// <summary>Pixel difference between two captures of the same view (before/after a reload).</summary>
    internal static class ImageDiff
    {
        public static Dictionary<string, object> Compare(string before, string after, string outPath, int threshold)
        {
            long remaining = ImageSafety.MaxSheetInputPixels;
            Bitmap a0 = ImageSafety.Read(before, ref remaining), b0;
            try { b0 = ImageSafety.Read(after, ref remaining); }
            catch { a0.Dispose(); throw; }
            // Shots of the same window taken at different max_width: scale the larger one down to the smaller.
            if (a0.Width != b0.Width || a0.Height != b0.Height)
            {
                double ra = (double)a0.Width / a0.Height, rb = (double)b0.Width / b0.Height;
                if (Math.Abs(ra - rb) > 0.01)
                {
                    string msg = "Images differ in shape (" + a0.Width + "x" + a0.Height + " vs " + b0.Width + "x" + b0.Height + ")";
                    a0.Dispose(); b0.Dispose();
                    throw new BridgeException(BridgeException.Codes.BadRequest, msg);
                }
                if (a0.Width > b0.Width) { Bitmap t = Scale(a0, b0.Width, b0.Height); a0.Dispose(); a0 = t; }
                else { Bitmap t = Scale(b0, a0.Width, a0.Height); b0.Dispose(); b0 = t; }
            }
            using (Bitmap a = a0)
            using (Bitmap b = b0)
            {
                int w = a.Width, h = a.Height;
                byte[] pa = Pixels(a), pb = Pixels(b);
                using var output = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                byte[] po = new byte[w * h * 3];
                int changed = 0, minX = w, minY = h, maxX = -1, maxY = -1;
                const int cell = 32;
                int gx = (w + cell - 1) / cell, gy = (h + cell - 1) / cell;
                int[] grid = new int[gx * gy];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w + x) * 3;
                        int diff = Math.Max(Math.Abs(pa[i] - pb[i]), Math.Max(Math.Abs(pa[i + 1] - pb[i + 1]), Math.Abs(pa[i + 2] - pb[i + 2])));
                        // dimmed "after" image as background, changed pixels in red
                        int grey = (pb[i] + pb[i + 1] + pb[i + 2]) / 9 + 20;
                        if (diff > threshold)
                        {
                            changed++;
                            grid[(y / cell) * gx + x / cell]++;
                            if (x < minX) minX = x; if (y < minY) minY = y; if (x > maxX) maxX = x; if (y > maxY) maxY = y;
                            po[i] = 0; po[i + 1] = 0; po[i + 2] = (byte)Math.Min(255, 120 + diff);
                        }
                        else
                        {
                            po[i] = po[i + 1] = po[i + 2] = (byte)grey;
                        }
                    }
                }
                SetPixels(output, po);
                var regions = new List<Dictionary<string, object>>();
                for (int cy = 0; cy < gy; cy++)
                    for (int cx = 0; cx < gx; cx++)
                        if (grid[cy * gx + cx] > cell * cell / 10)
                            regions.Add(new Dictionary<string, object> { { "x", cx * cell }, { "y", cy * cell }, { "w", cell }, { "h", cell }, { "changed_px", grid[cy * gx + cx] } });
                using (Graphics g = Graphics.FromImage(output))
                using (var pen = new Pen(Color.Yellow, 2))
                {
                    if (maxX >= 0) g.DrawRectangle(pen, minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
                }
                ImageSafety.Save(output, outPath, !outPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
                return new Dictionary<string, object>
                {
                    { "path", outPath }, { "width", w }, { "height", h }, { "threshold", threshold },
                    { "changed_pixels", changed }, { "changed_percent", Math.Round(100.0 * changed / (w * h), 3) },
                    { "bounding_box", maxX < 0 ? null : new Dictionary<string, object> { { "x", minX }, { "y", minY }, { "w", maxX - minX + 1 }, { "h", maxY - minY + 1 } } },
                    { "changed_cells", regions.Count }, { "cells", regions.Take(50).ToList() },
                };
            }
        }

        private static Bitmap Scale(Bitmap src, int w, int h)
        {
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(src, 0, 0, w, h);
            }
            return dst;
        }

        private static byte[] Pixels(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var result = new byte[bmp.Width * bmp.Height * 3];
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(bd.Scan0 + y * bd.Stride, result, y * bmp.Width * 3, bmp.Width * 3);
                return result;
            }
            finally { bmp.UnlockBits(bd); }
        }

        private static void SetPixels(Bitmap bmp, byte[] data)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData bd = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(data, y * bmp.Width * 3, bd.Scan0 + y * bd.Stride, bmp.Width * 3);
            }
            finally { bmp.UnlockBits(bd); }
        }
    }

}
