using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BveDevBridge.AutoRun
{
    /// <summary>A station as the timetable and the map give it. Times are milliseconds of the day; -1 = not given.</summary>
    internal sealed class Stop
    {
        public int Index;
        public string Name;
        public double Location, Min, Max;
        public bool Pass, Terminal, HasDoors = true;
        public int Dwell;                                          // shortest standing time [ms]
        public int Arrival = -1, Departure = -1;

        public bool Holds(double location) => location >= Min - 0.01 && location <= Max + 0.01;
    }

    /// <summary>What the map says about the line, read once when a run starts. All in metres and metres per second.</summary>
    internal sealed class Line
    {
        public Stop[] Stops = new Stop[0];
        public double[] Sections = new double[0];                  // where each signal section begins
        public double[] LimitAt = new double[0], Limit = new double[0]; // Limit[i] holds from LimitAt[i]; infinity = none
        public double GradientFrom, GradientStep = 25;
        public float[] Gradient = new float[0];                    // permille, uphill positive
        public double TrainLength;

        public static int LastAtOrBefore(double[] sorted, double location)
        {
            int i = Array.BinarySearch(sorted, location);
            if (i < 0) return ~i - 1;
            while (i + 1 < sorted.Length && sorted[i + 1] <= location) i++;
            return i;
        }

        /// <summary>Gravity along the track under the middle of the train [m/s2]; positive slows the train down.</summary>
        public double Slope(double location)
        {
            if (Gradient.Length == 0) return 0;
            int i = (int)Math.Round((location - TrainLength / 2 - GradientFrom) / GradientStep);
            return VehicleModel.G * Gradient[Math.Max(0, Math.Min(Gradient.Length - 1, i))] / 1000;
        }

        /// <summary>The lowest limit anywhere under the train.</summary>
        public double LimitHere(double location)
        {
            double lowest = double.PositiveInfinity;
            for (int i = LastAtOrBefore(LimitAt, location); i >= 0; i--)
            {
                lowest = Math.Min(lowest, Limit[i]);
                if (LimitAt[i] <= location - TrainLength) break;
            }
            return lowest;
        }

        /// <summary>The first stop after station <paramref name="served"/> that is not already behind the train.</summary>
        public Stop NextStop(int served, double location)
        {
            foreach (Stop s in Stops) if (!s.Pass && s.Index > served && s.Max >= location) return s;
            return null;
        }

        public Stop StopAt(double location)
        {
            foreach (Stop s in Stops) if (!s.Pass && s.Holds(location)) return s;
            return null;
        }
    }

    /// <summary>
    /// Speeds that belong to the signal indexes. A cab-signal plugin shows the speed of the section the train is in, so the
    /// table completes itself while driving. A speed that was never seen is not guessed.
    /// </summary>
    internal sealed class SignalSpeeds
    {
        private readonly SortedDictionary<int, double> known = new SortedDictionary<int, double> { { 0, 0 } };

        public void Set(int index, double speed)
        {
            if (index >= 0 && speed >= 0) known[index] = speed;
        }

        /// <summary>Infinity when the speed of this index is not known.</summary>
        public double Of(int index) => known.TryGetValue(index, out double v) ? v : double.PositiveInfinity;

        /// <summary>One line per known index, for the file of the vehicle.</summary>
        public string Save() => string.Join("\n", known.Where(k => k.Key > 0).Select(k => "signal," + k.Key + "," + k.Value.ToString("0.#####", CultureInfo.InvariantCulture)));

        public void Load(string text)
        {
            foreach (string line in (text ?? "").Split('\n'))
            {
                string[] c = line.Trim().Split(',');
                if (c.Length == 3 && c[0] == "signal" && int.TryParse(c[1], out int index) && index > 0
                    && double.TryParse(c[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 && v < 200) known[index] = v;
            }
        }

        public Dictionary<string, object> Describe()
        {
            var d = new Dictionary<string, object>();
            foreach (KeyValuePair<int, double> kv in known) d[kv.Key.ToString()] = Math.Round(kv.Value * 3.6, 1);
            return d;
        }
    }
}
