using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BveDevBridge.AutoRun
{
    /// <summary>
    /// How strongly the train accelerates, coasts and brakes. Starts from rough values and corrects them with what the
    /// train really does. Only used to plan ahead: errors are taken out by looking at distance and speed at every step.
    /// </summary>
    internal sealed class VehicleModel
    {
        public const double G = 9.80665;
        private const double Bin = 5 / 3.6;

        public readonly int PowerNotches, BrakeNotches, FirstBrake;
        public double BrakeDelay = 1.0;             // from moving the handle to the train slowing down [s]

        // Most electric trains brake with the motors and hand over to the air brake shortly before they stop. BVE does that at
        // once: the electric brake is gone, and the brake cylinders still have to fill.
        /// <summary>Speed of the change to the air brake [m/s]; 0 = the brake stays the same down to the stop.</summary>
        public double AirBelow { get; private set; } = 10 / 3.6;
        /// <summary>From empty cylinders to the full brake [s].</summary>
        public double AirFill { get; private set; } = 5;
        /// <summary>How fast the air brake comes up [m/s2 per s].</summary>
        public double AirRise => Brake(BrakeNotches) / AirFill;
        /// <summary>How fast the air brake lets go [1/s]: slower and slower as the cylinders empty. Emptying the full brake takes 2 / this.</summary>
        public double AirRelease { get; private set; } = 0.3;
        public double AirFall(double brake) => AirRelease * Math.Sqrt(Math.Max(0.002, brake) * Brake(BrakeNotches));
        private string belowFrom = "assumed", fillFrom = "assumed";

        private readonly double[] brake;            // [notch] deceleration on level track without running resistance [m/s2]
        private readonly bool[] brakeSeen;
        private readonly double[] accel = new double[80];
        private readonly bool[] accelSeen = new bool[80];
        private double coastFactor = 1;

        /// <param name="firstBrake">Lowest notch that really brakes (a holding brake notch below it is not used).</param>
        public VehicleModel(int powerNotches, int brakeNotches, int firstBrake, double fullBrake = 0.72, double startAccel = 0.45)
        {
            if (powerNotches < 1 || brakeNotches < 1) throw new BridgeException(BridgeException.Codes.OutOfRange, "The vehicle has no power or brake notches");
            PowerNotches = powerNotches;
            BrakeNotches = brakeNotches;
            FirstBrake = Math.Max(1, Math.Min(firstBrake, brakeNotches));
            brake = new double[brakeNotches + 1];
            brakeSeen = new bool[brakeNotches + 1];
            for (int n = 1; n <= brakeNotches; n++) brake[n] = fullBrake * n / brakeNotches;
            for (int i = 0; i < accel.Length; i++) accel[i] = startAccel * Math.Min(1, 30 / Math.Max(1, i * Bin));
        }

        /// <summary>What BVE's data of the vehicle say. A value that makes no sense is left out.</summary>
        public void ReadAir(double below, double fill, double release)
        {
            if (release >= 0.1 && release <= 5) AirRelease = release;
            if (belowFrom != "setting" && below >= 0 && below <= 60 / 3.6) { AirBelow = below; belowFrom = "vehicle"; }
            if (fillFrom != "setting" && fill >= 0.2 && fill <= 15) { AirFill = fill; fillFrom = "vehicle"; }
        }

        /// <summary>What the user wants for this vehicle; kept in its file. Null = no wish.</summary>
        public void SetAir(double? below, double? fill)
        {
            if (below.HasValue) { AirBelow = below.Value; belowFrom = "setting"; }
            if (fill.HasValue) { AirFill = fill.Value; fillFrom = "setting"; }
        }

        public double Brake(int notch) => brake[Math.Max(0, Math.Min(BrakeNotches, notch))];

        /// <summary>Full power on level track, running resistance not yet taken off.</summary>
        public double Accel(double v)
        {
            double at = Math.Max(0, Math.Min(accel.Length - 1.001, Math.Abs(v) / Bin));
            int i = (int)at;
            return accel[i] + (accel[i + 1] - accel[i]) * (at - i);
        }

        public double Coast(double v)
        {
            double kmh = Math.Abs(v) * 3.6;
            return coastFactor * G / 1000 * (1.2 + 0.022 * kmh + 0.00013 * kmh * kmh);
        }

        /// <summary>The notch whose deceleration comes closest; keeps the present one unless another is clearly closer.</summary>
        public int BrakeFor(double deceleration, int present)
        {
            if (deceleration <= brake[FirstBrake] * (present > 0 ? 0.3 : 0.65)) return 0;
            int best = FirstBrake;
            for (int n = FirstBrake + 1; n <= BrakeNotches; n++)
                if (Math.Abs(brake[n] - deceleration) < Math.Abs(brake[best] - deceleration)) best = n;
            if (present >= FirstBrake && present <= BrakeNotches && Math.Abs(present - best) == 1)
            {
                double step = Math.Abs(brake[present] - brake[best]);
                if (Math.Abs(brake[present] - deceleration) < 0.7 * step) return present;
            }
            return best;
        }

        /// <summary>Called while neither handle has moved for a while. <paramref name="a"/> is the measured acceleration, slope the gravity part.</summary>
        public void Observe(double v, double a, double slope, int power, int brakeNotch)
        {
            if (v < 3) return;
            double own = a + slope; // what the train would do on level track
            if (power == 0 && brakeNotch == 0)
            {
                if (v < 10) return; // so little resistance that brakes still letting go would be taken for it
                double measured = -own * coastFactor / Coast(v);
                if (measured > 0.3 && measured < 3) coastFactor += 0.05 * (measured - coastFactor);
            }
            else if (brakeNotch > 0)
            {
                if (brakeNotch > BrakeNotches) return;
                double measured = -own - Coast(v);
                if (measured < 0.02 || measured > 3) return;
                double before = brake[brakeNotch];
                brake[brakeNotch] = brakeSeen[brakeNotch] ? before + 0.1 * (measured - before) : measured;
                brakeSeen[brakeNotch] = true;
                SpreadBrake();
            }
            else if (power == PowerNotches)
            {
                int i = (int)Math.Round(v / Bin);
                double measured = own + Coast(v);
                if (i >= accel.Length || measured < 0 || measured > 3) return;
                accel[i] = accelSeen[i] ? accel[i] + 0.2 * (measured - accel[i]) : measured;
                accelSeen[i] = true;
            }
        }

        /// <summary>Notches that were not used yet follow the ones that were.</summary>
        private void SpreadBrake()
        {
            double sum = 0; int count = 0;
            for (int n = 1; n <= BrakeNotches; n++) if (brakeSeen[n]) { sum += brake[n] / n; count++; }
            if (count == 0) return;
            for (int n = 1; n <= BrakeNotches; n++) if (!brakeSeen[n]) brake[n] = sum / count * n;
            for (int n = 2; n <= BrakeNotches; n++) brake[n] = Math.Max(brake[n], brake[n - 1]);
        }

        /// <summary>What was measured, one value per line, to start the next run of the same vehicle with.</summary>
        public string Save()
        {
            var lines = new List<string> { "notches," + PowerNotches + "," + BrakeNotches + "," + FirstBrake, "coast," + Text(coastFactor) };
            if (belowFrom == "setting") lines.Add("air_below," + Text(AirBelow));
            if (fillFrom == "setting") lines.Add("air_fill," + Text(AirFill));
            for (int n = 1; n <= BrakeNotches; n++) if (brakeSeen[n]) lines.Add("brake," + n + "," + Text(brake[n]));
            for (int i = 0; i < accel.Length; i++) if (accelSeen[i]) lines.Add("accel," + i + "," + Text(accel[i]));
            return string.Join("\n", lines);
        }

        /// <summary>False, with nothing changed, when the text belongs to another vehicle or cannot be read.</summary>
        /// <param name="ownAir">False: leave out what the user once set for the air brake.</param>
        public bool Load(string text, bool ownAir = true)
        {
            var values = new List<KeyValuePair<string[], double>>();
            double? below = null, fill = null;
            foreach (string line in (text ?? "").Split('\n'))
            {
                string[] c = line.Trim().Split(',');
                if (c[0] == "notches") { if (line.Trim() != "notches," + PowerNotches + "," + BrakeNotches + "," + FirstBrake) return false; continue; }
                if (c[0] == "air_below" || c[0] == "air_fill")
                {
                    bool isBelow = c[0] == "air_below";
                    if (!double.TryParse(c[c.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double set) || !(set >= (isBelow ? 0 : 0.1) && set <= 20)) return false;
                    if (isBelow) below = set; else fill = set;
                    continue;
                }
                if (c[0] != "coast" && c[0] != "brake" && c[0] != "accel") continue; // also signal speeds, read by somebody else
                if (!double.TryParse(c[c.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !(v > 0 && v < 10)) return false;
                int index = 0;
                if (c[0] != "coast" && (c.Length != 3 || !int.TryParse(c[1], out index) || index < 0 || index >= (c[0] == "brake" ? brake.Length : accel.Length))) return false;
                values.Add(new KeyValuePair<string[], double>(new[] { c[0], index.ToString(CultureInfo.InvariantCulture) }, v));
            }
            if (values.Count == 0 && below == null && fill == null) return false;
            if (ownAir) SetAir(below, fill);
            foreach (KeyValuePair<string[], double> kv in values)
            {
                int i = int.Parse(kv.Key[1], CultureInfo.InvariantCulture);
                if (kv.Key[0] == "coast") coastFactor = Math.Max(0.5, Math.Min(2, kv.Value)); // the first builds saved nonsense here
                else if (kv.Key[0] == "brake") { brake[i] = kv.Value; brakeSeen[i] = true; }
                else { accel[i] = kv.Value; accelSeen[i] = true; }
            }
            SpreadBrake();
            return true;
        }

        private static string Text(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            { "power_notches", PowerNotches }, { "brake_notches", BrakeNotches }, { "first_brake_notch", FirstBrake },
            { "brake_kmh_s", brake.Skip(1).Select(b => Math.Round(b * 3.6, 2)).ToArray() },
            { "brake_measured", brakeSeen.Skip(1).ToArray() },
            { "accel_points_measured", accelSeen.Count(s => s) }, { "coast_factor", Math.Round(coastFactor, 2) },
            { "air_brake", new Dictionary<string, object> { { "below_kmh", Math.Round(AirBelow * 3.6, 1) }, { "fill_s", Math.Round(AirFill, 1) }, { "below_from", belowFrom }, { "fill_from", fillFrom } } },
        };
    }
}
