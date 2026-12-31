using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Remembers which .x file each of BVE's models came from and how long it took to read. The hook runs once per
    /// model file while a scenario loads, never while driving. Entries vanish together with the models.
    /// </summary>
    internal static class ModelFiles
    {
        internal sealed class Info
        {
            public string Path;
            public double LoadMs;
            public DateTime LoadedUtc;    // when reading began: a file saved after that is newer than the model
        }

        private static readonly ConditionalWeakTable<object, Info> Table = new ConditionalWeakTable<object, Info>();
        private static readonly object Gate = new object();
        private static int files;
        private static double totalMs;

        public static string Error { get; private set; }

        public static void Install(MethodBase fromXFile)
        {
            try
            {
                new Harmony("BveDevBridge.ModelFiles").Patch(fromXFile,
                    new HarmonyMethod(typeof(ModelFiles), nameof(Before)), new HarmonyMethod(typeof(ModelFiles), nameof(After)));
            }
            catch (Exception ex)
            {
                Error = ex.GetType().Name + ": " + ex.Message;
            }
        }

        public static Info Find(object model) => model != null && Table.TryGetValue(model, out Info info) ? info : null;

        /// <summary>Starts counting a new load; returns nothing about the previous one.</summary>
        public static void ResetTotals()
        {
            lock (Gate) { files = 0; totalMs = 0; }
        }

        public static Dictionary<string, object> Totals()
        {
            lock (Gate) return new Dictionary<string, object> { { "x_files_read", files }, { "x_files_ms", Math.Round(totalMs, 1) } };
        }

        private static void Before(out long __state) => __state = Stopwatch.GetTimestamp();

        private static void After(object __result, string __0, long __state)
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            lock (Gate) { files++; totalMs += ms; }
            if (__result == null || __0 == null) return;
            try
            {
                Table.Remove(__result);
                Table.Add(__result, new Info { Path = __0, LoadMs = ms, LoadedUtc = DateTime.UtcNow.AddMilliseconds(-ms) });
            }
            catch (ArgumentException) { }
        }
    }
}
