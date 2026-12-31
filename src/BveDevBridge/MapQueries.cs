using System;
using System.Collections.Generic;
using System.Linq;
using SlimDX;
using BveTypes.ClassWrappers;

namespace BveDevBridge
{
    /// <summary>Read-only queries on the loaded map. Never moves the lists' internal cursors (BVE uses them).</summary>
    internal static class MapQueries
    {
        private const double RadToDeg = 180 / Math.PI;

        // ---------- stations ----------
        public static List<Dictionary<string, object>> Stations(Map map)
        {
            var list = new List<Dictionary<string, object>>();
            var stations = map.Stations;
            for (int i = 0; i < stations.Count; i++)
            {
                Station s = Station.FromSource(stations[i].Src);
                list.Add(new Dictionary<string, object>
                {
                    { "index", i }, { "name", s.Name }, { "location_m", s.Location }, { "pass", s.Pass }, { "terminal", s.IsTerminal },
                });
            }
            return list;
        }

        public static Dictionary<string, object> FindStation(Map map, object query)
        {
            var all = Stations(map);
            if (all.Count == 0) throw new BridgeException(BridgeException.Codes.NotFound, "The map has no stations");
            if (query is int || query is long || query is decimal || query is double)
            {
                int index = Convert.ToInt32(query);
                if (index < 0 || index >= all.Count) throw new BridgeException(BridgeException.Codes.OutOfRange, "Station index must be 0.." + (all.Count - 1));
                return all[index];
            }
            string name = (query as string ?? "").Trim();
            if (name.Length == 0) throw new BridgeException(BridgeException.Codes.BadRequest, "station must be a name or an index");
            var exact = all.Where(s => string.Equals((string)s["name"], name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0];
            var partial = exact.Count > 1 ? exact : all.Where(s => ((string)s["name"] ?? "").IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) return partial[0];
            if (partial.Count == 0) throw new BridgeException(BridgeException.Codes.NotFound, "No station matches '" + name + "'");
            throw new BridgeException(BridgeException.Codes.Ambiguous, "Several stations match '" + name + "': "
                + string.Join(", ", partial.Select(s => s["index"] + ":" + s["name"] + "@" + Convert.ToDouble(s["location_m"]).ToString("0.###"))));
        }

        // ---------- track geometry ----------
        public static Dictionary<string, object> Track(Map map, double at, double current, double otherRange, int maxTracks = 40)
        {
            MyTrack my = map.MyTrack;
            var result = new Dictionary<string, object> { { "distance_m", at } };

            // Curvature: BVE interpolates between curve points (transition curves), so report both neighbours.
            var curves = my.Curves;
            int ci = LastAtOrBefore(curves, at);
            if (ci >= 0)
            {
                Curve c = Curve.FromSource(curves[ci].Src);
                result["curve"] = CurveInfo(c);
            }
            if (ci + 1 < curves.Count)
            {
                Curve n = Curve.FromSource(curves[ci + 1].Src);
                result["next_curve"] = CurveInfo(n);
            }

            result["gradient_permille"] = Math.Round(1000 * my.Gradients.GetValueAt(at), 3); // BVE keeps 12 permille as 0.012
            result["direction_deg"] = my.GetDirectionAt((int)Math.Floor(at)) * RadToDeg;
            Vector3 p = my.GetPosition(at, current);
            result["position_from_train_m"] = new Dictionary<string, object> { { "x", p.X }, { "y", p.Y }, { "z", p.Z } };

            var others = new List<Dictionary<string, object>>();
            foreach (KeyValuePair<string, OtherTrack> kv in map.OtherTracks)
            {
                if (kv.Value == null) continue;
                Vector3 o;
                try { o = kv.Value.GetPosition(at); }
                catch (Exception) { continue; }
                if (Math.Abs(o.X) > otherRange) continue;
                others.Add(new Dictionary<string, object> { { "key", kv.Key }, { "x_m", o.X }, { "y_m", o.Y } });
            }
            // Tracks sitting exactly on the own track (often keys not positioned here yet) are listed by key only.
            var onOwn = others.Where(t => Math.Abs(Convert.ToDouble(t["x_m"])) < 0.001 && Math.Abs(Convert.ToDouble(t["y_m"])) < 0.001)
                              .Select(t => (string)t["key"]).ToList();
            var sorted = others.Where(t => !(Math.Abs(Convert.ToDouble(t["x_m"])) < 0.001 && Math.Abs(Convert.ToDouble(t["y_m"])) < 0.001))
                               .OrderBy(t => Math.Abs(Convert.ToDouble(t["x_m"]))).ToList();
            result["other_tracks_total"] = sorted.Count;
            result["other_tracks"] = sorted.Count > maxTracks ? sorted.GetRange(0, maxTracks) : sorted;
            result["other_tracks_truncated"] = sorted.Count > maxTracks;
            result["on_own_track_keys"] = onOwn;
            result["other_track_range_m"] = otherRange;
            return result;
        }

        private static Dictionary<string, object> CurveInfo(Curve c)
        {
            double k = c.Curvature;
            return new Dictionary<string, object>
            {
                { "location_m", c.Location },
                { "curvature_per_m", k },
                { "radius_m", Math.Abs(k) < 1e-12 ? (object)null : 1 / k },
            };
        }

        // ---------- structures ----------
        public static Dictionary<string, object> Structures(Map map, double from, double to, int limit)
        {
            if (to < from) throw new BridgeException(BridgeException.Codes.BadRequest, "to_m must be >= from_m");
            if (to - from > 5000) throw new BridgeException(BridgeException.Codes.OutOfRange, "Range is limited to 5000 m");
            var names = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
            foreach (KeyValuePair<string, Model> kv in map.StructureModels)
                if (kv.Value != null && !names.ContainsKey(kv.Value.Src)) names[kv.Value.Src] = kv.Key;
            string NameOf(Model m) => m == null ? null : (names.TryGetValue(m.Src, out string n) ? n : "?");

            StructureSet set = map.Structures;
            var put = new List<Dictionary<string, object>>();
            bool truncated = false;
            SingleStructureList puts = set.Put;
            for (int i = Math.Max(0, LastBefore(puts, from) + 1); i < puts.Count; i++)
            {
                Structure s = Structure.FromSource(puts[i].Src);
                double loc = s.Location;
                if (loc > to) break;
                if (put.Count >= limit) { truncated = true; break; }
                var d = Placement(s);
                d["key"] = NameOf(s.Model);
                put.Add(d);
            }

            var repeaters = new List<Dictionary<string, object>>();
            foreach (KeyValuePair<string, MapObjectList> kv in set.Repeated)
            {
                MapObjectList items = kv.Value;
                int start = LastAtOrBefore(items, from);
                for (int i = Math.Max(0, start); i < items.Count; i++)
                {
                    RepeatedStructure r = RepeatedStructure.FromSource(items[i].Src);
                    if (r.Location > to) break;
                    bool begins = r.Models != null && r.Models.Count > 0;
                    if (i == start && !begins) continue; // ended before the range
                    if (repeaters.Count >= limit) { truncated = true; break; }
                    var d = Placement(r);
                    d["repeater"] = kv.Key;
                    d["begin"] = begins;
                    if (begins)
                    {
                        d["interval_m"] = r.Interval;
                        d["models"] = r.Models.Select(NameOf).ToList();
                    }
                    repeaters.Add(d);
                }
            }

            return new Dictionary<string, object>
            {
                { "from_m", from }, { "to_m", to }, { "put", put }, { "repeaters", repeaters }, { "truncated", truncated },
            };
        }

        private static Dictionary<string, object> Placement(Structure s)
        {
            Matrix m = s.Matrix;
            return new Dictionary<string, object>
            {
                { "location_m", s.Location },
                { "track", string.IsNullOrEmpty(s.TrackKey) ? "0" : s.TrackKey },
                { "x_m", m.M41 }, { "y_m", m.M42 }, { "z_m", m.M43 },
                { "yaw_deg", Math.Atan2(m.M31, m.M33) * RadToDeg },
                { "span_m", s.Span },
            };
        }

        // Lists are sorted by Location.
        internal static int LastAtOrBefore(System.Collections.IList list, double location) => Search(list, location, true);
        internal static int LastBefore(System.Collections.IList list, double location) => Search(list, location, false);

        private static int Search(System.Collections.IList list, double location, bool inclusive)
        {
            int lo = 0, hi = list.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                double l = ((MapObjectBase)list[mid]).Location;
                if (inclusive ? l <= location : l < location) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return found;
        }

        internal static readonly IEqualityComparer<object> ReferenceComparer = ReferenceEqualityComparer.Instance;

        internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
