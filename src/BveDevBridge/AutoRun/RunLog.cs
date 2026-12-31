using System;
using System.Collections.Generic;
using System.Linq;
using BveDevBridge.Profiling;

namespace BveDevBridge.AutoRun
{
    internal struct RunSample
    {
        public double Location, Speed, AtcLimit, Planned, Gradient, SpeedUp;
        public int Time, Power, Brake, SystemBrake, Signal, Frames;
        public double Seconds, WorstMs; // real time since the sample before, longest frame in it
        public double Fps => Seconds > 0 ? Frames / Seconds : 0;
    }

    internal sealed class RunEvent
    {
        public string Kind, Station, Text;
        public double Location, Speed;
        public int Time;
        public double? Value;
    }

    internal sealed class StationRecord
    {
        public Stop Stop;
        public double? StopError;
        public int? Arrived, Departed, Passed;
        public double? PlannedSeconds, AvailableSeconds, PlannedTop;

        public double? ArrivalLate => Late(Arrived, Stop.Arrival);
        public double? DepartureLate => Late(Departed ?? Passed, Stop.Departure);
        private static double? Late(int? real, int timetable) => real.HasValue && timetable >= 0 ? (real.Value - timetable) / 1000.0 : (double?)null;
    }

    /// <summary>Everything a run leaves behind, by distance.</summary>
    internal sealed class RunLog
    {
        public const int MaxEvents = 5000;
        public readonly List<RunSample> Samples = new List<RunSample>();
        public readonly List<RunEvent> Events = new List<RunEvent>();
        public readonly List<StationRecord> Stations;
        public int DroppedEvents;

        public RunLog(Line line) => Stations = line.Stops.Select(s => new StationRecord { Stop = s }).ToList();

        public void Add(string kind, in TrainState x, Stop station, string text, double? value = null)
        {
            if (Events.Count >= MaxEvents) { DroppedEvents++; return; }
            Events.Add(new RunEvent { Kind = kind, Station = station?.Name, Text = text, Location = x.Location, Speed = x.Speed, Time = x.Time, Value = value });
        }

        public void Planned(Stop s, RunPlan plan, double available)
        {
            StationRecord r = Stations[s.Index];
            r.PlannedSeconds = plan.Duration;
            r.PlannedTop = plan.Top;
            r.AvailableSeconds = double.IsNaN(available) ? (double?)null : available;
        }

        /// <summary>Stretches drawn below <paramref name="fps"/>, neighbours joined, worst first.</summary>
        public List<Dictionary<string, object>> SlowStretches(double fps, int top)
        {
            var found = new List<Dictionary<string, object>>();
            for (int i = 1; i < Samples.Count; i++)
            {
                if (!(Samples[i].Frames > 0 && Samples[i].Fps < fps)) continue;
                int first = i, last = i, frames = 0; double seconds = 0, worst = 0, lowest = double.MaxValue;
                for (int gap = 0; i < Samples.Count && gap < 3; i++)
                {
                    RunSample s = Samples[i];
                    if (s.Frames > 0 && s.Fps < fps)
                    {
                        gap = 0; last = i; frames += s.Frames; seconds += s.Seconds;
                        worst = Math.Max(worst, s.WorstMs); lowest = Math.Min(lowest, s.Fps);
                    }
                    else gap++;
                }
                found.Add(new Dictionary<string, object>
                {
                    { "from_m", Math.Round(Samples[first - 1].Location) }, { "to_m", Math.Round(Samples[last].Location) }, { "fps", Math.Round(frames / seconds, 1) },
                    { "lowest_fps", Math.Round(lowest, 1) }, { "worst_frame_ms", Math.Round(worst, 1) }, { "seconds", Math.Round(seconds, 1) },
                });
            }
            return found.OrderBy(d => (double)d["fps"]).Take(top).ToList();
        }

        public static readonly Table<RunSample> SampleTable = new Table<RunSample>()
            .Column("distance_m", s => Math.Round(s.Location, 1)).Column("time_s", s => s.Time / 1000.0).Column("time", s => Clock(s.Time))
            .Column("speed_kmh", s => Math.Round(s.Speed * 3.6, 1)).Column("planned_kmh", s => Kmh(s.Planned)).Column("atc_kmh", s => Kmh(s.AtcLimit)).Column("signal", s => s.Signal)
            .Column("power", s => s.Power).Column("brake", s => s.Brake).Column("system_brake", s => s.SystemBrake).Column("gradient_permille", s => Math.Round(s.Gradient, 1))
            .Column("fps", s => Math.Round(s.Fps, 1)).Column("worst_frame_ms", s => Math.Round(s.WorstMs, 1)).Column("time_factor", s => Math.Round(s.SpeedUp, 2));

        public static readonly Table<RunEvent> EventTable = new Table<RunEvent>()
            .Column("event", e => e.Kind).Column("distance_m", e => Math.Round(e.Location, 2)).Column("time", e => Clock(e.Time)).Column("speed_kmh", e => Math.Round(e.Speed * 3.6, 1))
            .Column("station", e => e.Station).Column("value", e => e.Value.HasValue ? Math.Round(e.Value.Value, 2) : (object)null).Column("text", e => e.Text);

        public static readonly Table<StationRecord> StationTable = new Table<StationRecord>()
            .Column("index", r => r.Stop.Index).Column("station", r => r.Stop.Name).Column("stop_m", r => Math.Round(r.Stop.Location, 2)).Column("pass", r => r.Stop.Pass)
            .Column("arrival", r => Clock(r.Stop.Arrival)).Column("arrived", r => Clock(r.Arrived ?? -1)).Column("arrival_late_s", r => Round(r.ArrivalLate))
            .Column("departure", r => Clock(r.Stop.Departure)).Column("departed", r => Clock(r.Departed ?? r.Passed ?? -1)).Column("departure_late_s", r => Round(r.DepartureLate))
            .Column("stop_error_m", r => Round(r.StopError)).Column("within_tolerance", r => r.StopError.HasValue ? r.Stop.Holds(r.Stop.Location + r.StopError.Value) : (object)null)
            .Column("planned_run_s", r => Round(r.PlannedSeconds)).Column("available_s", r => Round(r.AvailableSeconds)).Column("planned_top_kmh", r => r.PlannedTop.HasValue ? Kmh(r.PlannedTop.Value) : null);

        public Dictionary<string, object> Summary()
        {
            List<StationRecord> stopped = Stations.Where(r => r.StopError.HasValue).ToList();
            return new Dictionary<string, object>
            {
                { "stations_stopped", stopped.Count },
                { "largest_stop_error_m", stopped.Count == 0 ? null : (object)Math.Round(stopped.Max(r => Math.Abs(r.StopError.Value)), 2) },
                { "largest_arrival_delay_s", Largest(stopped.Select(r => r.ArrivalLate)) }, { "largest_departure_delay_s", Largest(Stations.Select(r => r.DepartureLate)) },
                { "events", Events.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => (object)g.Count()) }, { "events_dropped", DroppedEvents }, { "samples", Samples.Count },
            };
        }

        private static object Largest(IEnumerable<double?> values)
        {
            List<double> v = values.Where(x => x.HasValue).Select(x => x.Value).ToList();
            return v.Count == 0 ? null : (object)Math.Round(v.Max(), 1);
        }

        private static object Round(double? v) => v.HasValue ? Math.Round(v.Value, 2) : (object)null;
        private static object Kmh(double v) => double.IsNaN(v) || double.IsInfinity(v) ? null : (object)Math.Round(v * 3.6, 1);
        internal static string Clock(int ms) => ms < 0 ? null : TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss");
    }
}
