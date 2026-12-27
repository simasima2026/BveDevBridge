using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Windows performance counters of this process: .NET CLR Memory (generations, large objects, time in GC) and the GPU
    /// counters of Windows 10 and later (memory really assigned to the process, engine utilisation), and the clock the
    /// processors really ran at. Opening them can take seconds, so sampling runs on a worker thread and the result is fetched later.
    /// </summary>
    internal static class SystemCounters
    {
        private static readonly object Gate = new object();
        private static Dictionary<string, object> last;
        private static DateTime lastUtc;
        private static bool running;

        public static bool Running { get { lock (Gate) return running; } }

        public static void Start(int windowMs)
        {
            lock (Gate)
            {
                if (running) return;
                running = true;
            }
            new Thread(() =>
            {
                Dictionary<string, object> result;
                try { result = Sample(windowMs); }
                catch (Exception ex) { result = new Dictionary<string, object> { { "error", ex.GetType().Name + ": " + ex.Message } }; }
                lock (Gate) { last = result; lastUtc = DateTime.UtcNow; running = false; }
            })
            { IsBackground = true, Name = "BveDevBridge counters", Priority = ThreadPriority.BelowNormal }.Start();
        }

        /// <summary>The finished sample, or null while a newer one is being taken.</summary>
        public static Dictionary<string, object> Last(double maxAgeSeconds)
        {
            lock (Gate) return !running && last != null && (DateTime.UtcNow - lastUtc).TotalSeconds <= maxAgeSeconds ? last : null;
        }

        private static Dictionary<string, object> Sample(int windowMs)
        {
            int pid = Process.GetCurrentProcess().Id;
            var result = new Dictionary<string, object> { { "sampled", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) }, { "window_ms", windowMs } };
            InstanceDataCollectionCollection clr1 = Read(".NET CLR Memory", result), gpu1 = Read("GPU Engine", result), cpu1 = Read("Processor Information", result);
            Thread.Sleep(windowMs);
            InstanceDataCollectionCollection clr2 = Read(".NET CLR Memory", result), gpu2 = Read("GPU Engine", result), mem = Read("GPU Process Memory", result), cpu2 = Read("Processor Information", result);

            string instance = ClrInstance(clr2, pid);
            if (instance != null)
            {
                var clr = new Dictionary<string, object>();
                void Raw(string name, string counter, bool mb = true)
                {
                    InstanceData d = clr2[counter]?[instance];
                    if (d != null) clr[name] = mb ? ResourceInventory.Mb(d.RawValue) : (object)d.RawValue;
                }
                Raw("gen0_budget_mb", "Gen 0 heap size"); // this counter is the budget of gen 0, not what is in it
                Raw("gen1_mb", "Gen 1 heap size");
                Raw("gen2_mb", "Gen 2 heap size");
                Raw("large_object_heap_mb", "Large Object Heap size");
                Raw("heaps_total_mb", "# Bytes in all Heaps");
                Raw("committed_mb", "# Total committed Bytes");
                Raw("reserved_mb", "# Total reserved Bytes");
                Raw("gc_handles", "# GC Handles", false);
                Raw("pinned_objects", "# of Pinned Objects", false);
                Raw("induced_gc", "# Induced GC", false);
                InstanceData time = clr2["% Time in GC"]?[instance];
                if (time != null) clr["time_in_gc_percent_at_last_gc"] = Math.Round(CounterSample.Calculate(time.Sample), 2);
                InstanceData a = clr1?["Allocated Bytes/sec"]?[instance], b = clr2["Allocated Bytes/sec"]?[instance];
                if (a != null && b != null) clr["allocated_mb_per_s"] = Math.Round(CounterSample.Calculate(a.Sample, b.Sample) / 1048576.0, 2);
                clr["note"] = "Updated by the CLR at each garbage collection, not continuously";
                result["clr"] = clr;
            }

            InstanceData clock1 = cpu1?["% Processor Performance"]?["_Total"], clock2 = cpu2?["% Processor Performance"]?["_Total"];
            InstanceData nominal = cpu2?["Processor Frequency"]?["_Total"];
            if (clock1 != null && clock2 != null)
            {
                double percent = CounterSample.Calculate(clock1.Sample, clock2.Sample);
                var clock = new Dictionary<string, object> { { "percent_of_nominal", Math.Round(percent, 1) } };
                if (nominal != null && nominal.RawValue > 0)
                {
                    clock["nominal_mhz"] = nominal.RawValue;
                    clock["average_mhz"] = Math.Round(nominal.RawValue * percent / 100);
                }
                clock["note"] = "Average over all busy processors; it falls when the CPU gets too hot or reaches its power limit, but also when little is running";
                result["cpu_clock"] = clock;
            }

            string prefix = "pid_" + pid.ToString(CultureInfo.InvariantCulture) + "_";
            if (mem != null)
                result["gpu_memory"] = new Dictionary<string, object>
                {
                    { "dedicated_mb", Sum(mem["Dedicated Usage"], prefix) }, { "shared_mb", Sum(mem["Shared Usage"], prefix) },
                    { "committed_mb", Sum(mem["Total Committed"], prefix) },
                };
            InstanceDataCollection u1 = gpu1?["Utilization Percentage"], u2 = gpu2?["Utilization Percentage"];
            if (u1 != null && u2 != null)
            {
                var engines = new Dictionary<string, object>();
                foreach (InstanceData d in u2.Values)
                {
                    if (!d.InstanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !u1.Contains(d.InstanceName)) continue;
                    double percent = CounterSample.Calculate(u1[d.InstanceName].Sample, d.Sample);
                    int at = d.InstanceName.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                    string type = at < 0 ? d.InstanceName : d.InstanceName.Substring(at + 8);
                    engines[type] = Math.Round((engines.TryGetValue(type, out object old) ? (double)old : 0) + percent, 1);
                }
                result["gpu_engine_percent"] = engines.Where(e => (double)e.Value > 0).ToDictionary(e => e.Key, e => e.Value);
            }
            return result;
        }

        private static string ClrInstance(InstanceDataCollectionCollection clr, int pid)
        {
            InstanceDataCollection ids = clr?["Process ID"];
            if (ids == null) return null;
            foreach (InstanceData d in ids.Values) if (d.RawValue == pid) return d.InstanceName;
            return null;
        }

        private static double Sum(InstanceDataCollection data, string prefix)
            => data == null ? 0 : ResourceInventory.Mb(data.Values.Cast<InstanceData>().Where(d => d.InstanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Sum(d => d.RawValue));

        private static InstanceDataCollectionCollection Read(string category, Dictionary<string, object> result)
        {
            try { return new PerformanceCounterCategory(category).ReadCategory(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception || ex is UnauthorizedAccessException || ex is FormatException)
            {
                result["unavailable: " + category] = ex.Message;
                return null;
            }
        }
    }
}
