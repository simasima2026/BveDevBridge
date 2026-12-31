using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace BveDevBridge.AutoRun
{
    /// <summary>
    /// Handle positions by distance, written down during a run (driven by a person or by the program) and played back later.
    /// Kept per stop: standing half a metre earlier than last time must not make the next departure wait forever.
    /// </summary>
    internal sealed class NotchTape
    {
        internal struct Row
        {
            public int Leg;          // index of the station the train is running to
            public double Location;
            public int Power, Brake;
        }

        public const string Header = "to_station,distance_m,power,brake";
        public readonly List<Row> Rows = new List<Row>();

        public void Add(int leg, double location, int power, int brake)
        {
            if (Rows.Count > 0)
            {
                Row last = Rows[Rows.Count - 1];
                if (last.Leg == leg && last.Power == power && last.Brake == brake) return;
            }
            Rows.Add(new Row { Leg = leg, Location = location, Power = power, Brake = brake });
        }

        /// <summary>The row that holds here, or -1. <paramref name="at"/> remembers the place in the list; -1 starts a leg.</summary>
        public int Find(int leg, double location, ref int at)
        {
            if (at < 0 || at >= Rows.Count || Rows[at].Leg != leg)
            {
                at = Rows.FindIndex(r => r.Leg == leg && r.Power > 0); // the brake that held the train at the station is not played back
                if (at < 0) return -1;
            }
            while (at + 1 < Rows.Count && Rows[at + 1].Leg == leg && Rows[at + 1].Location <= location) at++;
            return at;
        }

        public string Csv() => Profiling.ProfileFiles.Csv(Header.Split(','), Rows.Select(r => new object[] { r.Leg, Math.Round(r.Location, 2), r.Power, r.Brake }));

        public static NotchTape Parse(TextReader text)
        {
            var tape = new NotchTape();
            string line = text.ReadLine();
            if (line == null || line.TrimStart('\uFEFF').Trim() != Header) throw new BridgeException(BridgeException.Codes.BadRequest, "Not a notch file: the first line must be " + Header);
            for (int number = 2; (line = text.ReadLine()) != null; number++)
            {
                if (line.Trim().Length == 0) continue;
                string[] c = line.Split(',');
                if (c.Length != 4 || !int.TryParse(c[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int leg) || !double.TryParse(c[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double location)
                    || !int.TryParse(c[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int power) || !int.TryParse(c[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int brake) || power < 0 || brake < 0)
                    throw new BridgeException(BridgeException.Codes.BadRequest, "Line " + number + " of the notch file cannot be read: " + line);
                if (tape.Rows.Count >= 200000) throw new BridgeException(BridgeException.Codes.OutOfRange, "The notch file is too long");
                tape.Rows.Add(new Row { Leg = leg, Location = location, Power = power, Brake = brake });
            }
            if (tape.Rows.Count == 0) throw new BridgeException(BridgeException.Codes.BadRequest, "The notch file has no rows");
            return tape;
        }
    }
}
