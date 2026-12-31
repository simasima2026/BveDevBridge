using System.Collections.Generic;
using System.Reflection;
using BveDevBridge.Profiling;
using HarmonyLib;

namespace BveDevBridge.Trial
{
    /// <summary>
    /// Draws another object in place of the one BVE asks for. BVE's own objects are neither changed nor released: only the
    /// drawing call is redirected, and without the hook everything is as before. The hook exists only while there is something
    /// to redirect.
    /// </summary>
    internal static class DrawSwap
    {
        private const string HarmonyId = "BveDevBridge.DrawSwap";
        private static Harmony harmony;
        private static IdentityIndex index = new IdentityIndex(1);
        private static object[] replacements = new object[0];

        /// <summary>False draws the originals without taking the hook out, to compare the two quickly.</summary>
        public static bool Visible = true;

        public static bool Installed => harmony != null;

        /// <param name="pairs">Original and what to draw instead; null draws nothing.</param>
        public static void Set(MethodBase draw, ICollection<KeyValuePair<object, object>> pairs)
        {
            if (pairs.Count == 0) { Clear(); return; }
            var newIndex = new IdentityIndex(pairs.Count);
            var values = new List<object>(pairs.Count);
            foreach (KeyValuePair<object, object> p in pairs)
                if (newIndex.TryAdd(p.Key, values.Count)) values.Add(p.Value);
            replacements = values.ToArray();
            index = newIndex;
            if (harmony != null) return;
            var h = new Harmony(HarmonyId);
            // First: every other hook, such as the profiler or shadows of another plugin, sees the object that is really drawn.
            h.Patch(draw, new HarmonyMethod(typeof(DrawSwap), nameof(Before)) { priority = Priority.First });
            harmony = h;
        }

        public static void Clear()
        {
            harmony?.UnpatchAll(HarmonyId);
            harmony = null;
            index = new IdentityIndex(1);
            replacements = new object[0];
            Visible = true;
        }

        private static bool Before(ref object __instance)
        {
            if (!Visible) return true;
            int i = index.Find(__instance);
            if (i < 0) return true;
            object other = replacements[i];
            if (other == null) return false;
            __instance = other;
            return true;
        }
    }
}
