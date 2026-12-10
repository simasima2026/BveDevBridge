using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace BveDevBridge
{
    /// <summary>Memory of the BVE process and a short history of scenario loads, to see an out-of-memory coming.</summary>
    internal sealed class ProcessStats
    {
        private readonly object gate = new object();
        private readonly Process process = Process.GetCurrentProcess();
        private readonly long addressLimitMb;
        private readonly bool largeAddressAware;
        private readonly List<Dictionary<string, object>> loads = new List<Dictionary<string, object>>();
        private Stopwatch loadTimer;
        private Dictionary<string, object> current;

        public ProcessStats()
        {
            largeAddressAware = Environment.Is64BitProcess || ReadLargeAddressAware();
            if (Environment.Is64BitProcess) addressLimitMb = 128L * 1024 * 1024; // effectively unlimited
            else addressLimitMb = largeAddressAware && Environment.Is64BitOperatingSystem ? 4096 : (largeAddressAware ? 3072 : 2048);
        }

        private bool ReadLargeAddressAware()
        {
            try
            {
                using (var fs = File.OpenRead(process.MainModule.FileName))
                using (var br = new BinaryReader(fs))
                {
                    fs.Position = 0x3C;
                    int pe = br.ReadInt32();
                    fs.Position = pe + 4 + 18; // IMAGE_FILE_HEADER.Characteristics
                    return (br.ReadUInt16() & 0x0020) != 0;
                }
            }
            catch (Exception) { return false; }
        }

        public Dictionary<string, object> Snapshot()
        {
            lock (gate)
            {
                process.Refresh();
                long virtualMb = process.VirtualMemorySize64 >> 20;
                long headroom = addressLimitMb - virtualMb;
                return new Dictionary<string, object>
                {
                    { "private_mb", process.PrivateMemorySize64 >> 20 },
                    { "working_set_mb", process.WorkingSet64 >> 20 },
                    { "virtual_mb", virtualMb },
                    { "address_limit_mb", Environment.Is64BitProcess ? (object)null : addressLimitMb },
                    { "headroom_mb", Environment.Is64BitProcess ? (object)null : headroom },
                    { "process_64bit", Environment.Is64BitProcess },
                    { "large_address_aware", largeAddressAware },
                    { "risk", Environment.Is64BitProcess ? "unknown" : headroom < 400 ? "high" : headroom < 900 ? "medium" : "low" },
                    { "gc_heap_mb", GC.GetTotalMemory(false) >> 20 },
                };
            }
        }

        public void LoadStarted(string scenario, bool isReload, bool structuresSkipped)
        {
            var before = Snapshot();
            lock (gate)
            {
                loadTimer = Stopwatch.StartNew();
                current = new Dictionary<string, object>
                {
                    { "started", DateTime.Now.ToString("HH:mm:ss") },
                    { "scenario", Path.GetFileName(scenario ?? "") },
                    { "reload", isReload }, { "structures_skipped", structuresSkipped },
                    { "virtual_mb_before", before["virtual_mb"] }, { "private_mb_before", before["private_mb"] },
                };
            }
        }

        public void LoadFinished(int errorCount)
        {
            var after = Snapshot();
            lock (gate)
            {
                if (current == null) return;
                current["seconds"] = Math.Round(loadTimer.Elapsed.TotalSeconds, 1);
                current["errors"] = errorCount;
                current["virtual_mb_after"] = after["virtual_mb"];
                current["private_mb_after"] = after["private_mb"];
                current["headroom_mb_after"] = after["headroom_mb"];
                loads.Add(current);
                if (loads.Count > 12) loads.RemoveAt(0);
                current = null;
            }
        }

        public List<Dictionary<string, object>> Loads()
        {
            lock (gate) return new List<Dictionary<string, object>>(loads);
        }
    }
}
