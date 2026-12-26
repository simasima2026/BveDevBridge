using System;
using System.Collections.Generic;

namespace BveDevBridge.Profiling
{
    /// <summary>Order statistics (nearest rank). No dependency on BVE, so it is covered by the unit tests.</summary>
    internal static class Statistics
    {
        public static double Percentile(double[] sorted, double p)
        {
            if (sorted.Length == 0) return 0;
            int rank = (int)Math.Ceiling(p / 100.0 * sorted.Length);
            return sorted[Math.Max(0, Math.Min(sorted.Length - 1, rank - 1))];
        }

        public static double Mean(double[] values)
        {
            if (values.Length == 0) return 0;
            double sum = 0;
            foreach (double v in values) sum += v;
            return sum / values.Length;
        }

        /// <summary>mean / median / p95 / p99 / max, rounded. Sorts the array in place.</summary>
        public static Dictionary<string, object> Describe(double[] values, int digits = 3)
        {
            double mean = Mean(values);
            Array.Sort(values);
            return new Dictionary<string, object>
            {
                { "mean", Math.Round(mean, digits) },
                { "median", Math.Round(Percentile(values, 50), digits) },
                { "p95", Math.Round(Percentile(values, 95), digits) },
                { "p99", Math.Round(Percentile(values, 99), digits) },
                { "max", Math.Round(values.Length == 0 ? 0 : values[values.Length - 1], digits) },
            };
        }
    }

    /// <summary>Numeric difference of two nested dictionaries (same key path, both numbers).</summary>
    internal static class SnapshotDiff
    {
        public static Dictionary<string, object> Delta(IDictionary<string, object> before, IDictionary<string, object> after)
        {
            var result = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> kv in after)
            {
                if (!before.TryGetValue(kv.Key, out object old) || old == null || kv.Value == null) continue;
                if (kv.Value is IDictionary<string, object> b && old is IDictionary<string, object> a)
                {
                    Dictionary<string, object> inner = Delta(a, b);
                    if (inner.Count > 0) result[kv.Key] = inner;
                }
                else if (IsNumber(old) && IsNumber(kv.Value))
                {
                    result[kv.Key] = Math.Round(Convert.ToDouble(kv.Value) - Convert.ToDouble(old), 3);
                }
            }
            return result;
        }

        private static bool IsNumber(object o) => o is int || o is long || o is double || o is float || o is uint || o is ulong || o is short;
    }

    /// <summary>Size of Direct3D 9 resources computed from their description. An estimate: the driver may pad or duplicate them.</summary>
    internal static class ResourceSize
    {
        /// <summary>D3DFORMAT number to bytes of one mip level; null when the format is not in the table.</summary>
        public static long? LevelBytes(int d3dFormat, int width, int height)
        {
            switch (d3dFormat)
            {
                case 0x31545844: // DXT1
                    return Math.Max(1, (width + 3) / 4) * (long)Math.Max(1, (height + 3) / 4) * 8;
                case 0x32545844: case 0x33545844: case 0x34545844: case 0x35545844: // DXT2-5
                    return Math.Max(1, (width + 3) / 4) * (long)Math.Max(1, (height + 3) / 4) * 16;
            }
            int bits = BitsPerPixel(d3dFormat);
            return bits == 0 ? (long?)null : (long)width * height * bits / 8;
        }

        public static int BitsPerPixel(int d3dFormat)
        {
            switch (d3dFormat)
            {
                case 20: return 24;                                                   // R8G8B8
                case 21: case 22: case 31: case 32: case 33: case 34: case 35: return 32; // 8888, 2:10:10:10, G16R16
                case 23: case 24: case 25: case 26: case 29: case 30: return 16;      // 565, 1555, 4444, A8R3G3B2
                case 27: case 28: case 41: case 50: case 52: return 8;                // R3G3B2, A8, P8, L8, A4L4
                case 40: case 51: case 81: return 16;                                 // A8P8, A8L8, L16
                case 36: case 113: case 115: return 64;                               // A16B16G16R16(F), G32R32F
                case 111: return 16;                                                  // R16F
                case 112: case 114: return 32;                                        // G16R16F, R32F
                case 116: return 128;                                                 // A32B32G32R32F
                default: return 0;
            }
        }

        public static long? TextureBytes(int d3dFormat, int width, int height, int levels)
        {
            long total = 0;
            for (int i = 0; i < Math.Max(1, levels); i++)
            {
                long? level = LevelBytes(d3dFormat, Math.Max(1, width >> i), Math.Max(1, height >> i));
                if (level == null) return null;
                total += level.Value;
            }
            return total;
        }

        public static bool HasAlpha(int d3dFormat)
        {
            switch (d3dFormat)
            {
                case 21: case 25: case 26: case 28: case 29: case 31: case 32: case 35: case 36: case 40: case 51: case 52:
                case 113: case 116: case 0x32545844: case 0x33545844: case 0x34545844: case 0x35545844:
                    return true;
                default: // DXT1 may carry 1-bit alpha, which its format number does not tell
                    return false;
            }
        }
    }
}
