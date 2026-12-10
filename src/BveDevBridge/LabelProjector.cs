using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using SlimDX;
using Matrix = SlimDX.Matrix;
using BveTypes.ClassWrappers;

namespace BveDevBridge
{
    /// <summary>
    /// Projects Structure[].Put placements onto the captured frame and writes their keys next to them, so an AI can
    /// tell which ledger entry a building on screen is. Drawn only into screenshots; nothing is drawn in BVE itself
    /// and no map file is touched.
    /// </summary>
    internal sealed class LabelProjector
    {
        internal sealed class Options
        {
            public double RangeM = 250;
            public string Filter;
            public int MaxLabels = 80;
        }

        internal sealed class Label
        {
            public string Key;
            public double Location;
            public string Track;
            public double DistanceM;
            public float X, Y; // full-resolution pixels
        }

        private const float NearPlane = 1f;

        public static List<Label> Project(Map map, ViewControl view, Options options, int width, int height, double farDistance)
        {
            var labels = new List<Label>();
            if (map == null || !view.HasFrame) return labels;

            var names = new Dictionary<object, string>(MapQueries.ReferenceComparer);
            foreach (KeyValuePair<string, Model> kv in map.StructureModels)
                if (kv.Value != null && !names.ContainsKey(kv.Value.Src)) names[kv.Value.Src] = kv.Key;

            double blockStart = view.LastBlockIndex * 25.0;
            double center = view.LastCameraDistance;
            Matrix viewMatrix = view.LastView;
            Matrix inverseView = Matrix.Invert(viewMatrix);
            Vector3 cameraPos = new Vector3(inverseView.M41, inverseView.M42, inverseView.M43);
            RectangleF plane = view.LastPlane;
            Matrix projection = Matrix.PerspectiveOffCenterLH(plane.Left, plane.Right, plane.Bottom, plane.Top, NearPlane, (float)Math.Max(farDistance, 100));
            Matrix viewProjection = viewMatrix * projection;

            var poseCache = new Dictionary<double, Matrix>();
            var candidates = new List<Label>();
            SingleStructureList puts = map.Structures.Put;
            int start = Math.Max(0, MapQueries.LastBefore(puts, center - options.RangeM) + 1);
            for (int i = start; i < puts.Count; i++)
            {
                Structure s = Structure.FromSource(puts[i].Src);
                double loc = s.Location;
                if (loc > center + options.RangeM) break;
                string key = s.Model == null ? null : (names.TryGetValue(s.Model.Src, out string n) ? n : "?");
                if (key == null) continue;
                if (!string.IsNullOrEmpty(options.Filter) && key.IndexOf(options.Filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                if (!poseCache.TryGetValue(loc, out Matrix pose))
                {
                    pose = view.TrackPose(map, loc, blockStart);
                    poseCache[loc] = pose;
                }
                Matrix m = s.Matrix;
                double ox = 0, oy = 0;
                string track = string.IsNullOrEmpty(s.TrackKey) ? "0" : s.TrackKey;
                if (track != "0")
                {
                    try
                    {
                        Vector3 o = ViewControl.OtherTrackOffset(map, track, loc);
                        ox = o.X; oy = o.Y;
                    }
                    catch (BridgeException) { continue; }
                }
                Vector3 local = new Vector3((float)(m.M41 + ox), (float)(m.M42 + oy), m.M43);
                Vector3 world = Vector3.TransformCoordinate(local, pose);
                double dist = Vector3.Distance(world, cameraPos);
                if (dist > options.RangeM) continue;

                Vector4 clip = Vector4.Transform(new Vector4(world, 1f), viewProjection);
                if (clip.W < NearPlane) continue; // behind the camera
                float nx = clip.X / clip.W, ny = clip.Y / clip.W;
                if (nx < -1.05f || nx > 1.05f || ny < -1.05f || ny > 1.05f) continue;
                candidates.Add(new Label
                {
                    Key = key, Location = loc, Track = track, DistanceM = Math.Round(dist, 1),
                    X = (nx + 1f) * 0.5f * width, Y = (1f - ny) * 0.5f * height,
                });
            }

            // Nearest first; skip labels that would sit on top of an already placed one.
            foreach (Label c in candidates.OrderBy(c => c.DistanceM))
            {
                if (labels.Count >= options.MaxLabels) break;
                if (labels.Any(l => Math.Abs(l.X - c.X) < 60 && Math.Abs(l.Y - c.Y) < 16)) continue;
                labels.Add(c);
            }
            return labels;
        }

        public static void Draw(Bitmap bmp, List<Label> labels, float scale)
        {
            if (labels.Count == 0) return;
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Meiryo UI", Math.Max(9f, 11f * Math.Min(1f, scale * 1.4f)), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fill = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
            using (var dot = new SolidBrush(Color.FromArgb(255, 255, 220, 0)))
            using (var text = new SolidBrush(Color.White))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                int n = 1;
                foreach (Label l in labels)
                {
                    float x = l.X * scale, y = l.Y * scale;
                    string caption = n + " " + l.Key;
                    SizeF size = g.MeasureString(caption, font);
                    float bx = Math.Min(Math.Max(0, x + 4), bmp.Width - size.Width);
                    float by = Math.Min(Math.Max(0, y - size.Height - 2), bmp.Height - size.Height);
                    g.FillEllipse(dot, x - 3, y - 3, 6, 6);
                    g.FillRectangle(fill, bx, by, size.Width, size.Height);
                    g.DrawString(caption, font, text, bx, by);
                    n++;
                }
            }
        }

        public static List<Dictionary<string, object>> Describe(List<Label> labels, float scale)
        {
            int n = 1;
            return labels.Select(l => new Dictionary<string, object>
            {
                { "n", n++ }, { "key", l.Key }, { "location_m", l.Location }, { "track", l.Track },
                { "camera_distance_m", l.DistanceM },
                { "x_px", (int)Math.Round(l.X * scale) }, { "y_px", (int)Math.Round(l.Y * scale) },
            }).ToList();
        }
    }
}
