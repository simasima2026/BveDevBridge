using System;

namespace BveDevBridge.AutoRun
{
    /// <summary>
    /// Watches a run and writes down what happened, whoever drives: samples by distance, arrivals and departures against the
    /// timetable, stops at signals, automatic braking, long frames.
    /// </summary>
    internal sealed class RunRecorder
    {
        private readonly Line line;
        private readonly Func<int, int> signalOf;
        private readonly RunLog log;
        private readonly NotchTape tape;
        private readonly double sampleEvery, hitchMs;

        private bool started, standing, atStation, overrun;
        private int served = -1, standingSince, sampleTime, frames, lastSection = int.MinValue, lastSignal, brakeKind;
        private double lastLocation, sampleAt, sampleClock, worst, frameSeconds;
        private Stop next, brakeStop;

        /// <param name="sampleEvery">Metres between two samples; the last 300 m before a stop are recorded every 5 m.</param>
        public RunRecorder(Line line, Func<int, int> signalOf, RunLog log, NotchTape tape, double sampleEvery = 100, double hitchMs = 500)
        {
            this.line = line; this.signalOf = signalOf; this.log = log; this.tape = tape; this.sampleEvery = sampleEvery; this.hitchMs = hitchMs;
        }

        /// <summary>One drawn frame.</summary>
        public void Frame(double ms, in TrainState x)
        {
            frames++;
            frameSeconds += ms / 1000;
            worst = Math.Max(worst, ms);
            if (ms >= hitchMs) log.Add("long_frame", x, next, null, ms);
        }

        /// <summary>One step of the simulation. <paramref name="clock"/> is real time in seconds.</summary>
        public void Step(in TrainState x, double clock, double planned)
        {
            bool still = Math.Abs(x.Speed) < 0.01;
            if (!started)
            {
                started = true;
                standing = still; standingSince = x.Time;
                Stop here = still ? line.StopAt(x.Location) : null;
                atStation = here != null;
                next = here ?? line.NextStop(-1, x.Location);
                foreach (Stop s in line.Stops) if (s.Location < x.Location - 0.01 && s != here) served = Math.Max(served, s.Index);
                lastLocation = x.Location;
                log.Add("start", x, next, still ? here != null ? "standing at the station" : "standing between stations" : "moving");
                Sample(x, clock, planned);
            }
            if (x.Location < lastLocation - 50 || x.Location > lastLocation + 500) // somebody moved the train
            {
                log.Add("jumped", x, null, null, x.Location - lastLocation);
                served = -1;
                foreach (Stop s in line.Stops) if (s.Max < x.Location) served = Math.Max(served, s.Index);
                next = line.NextStop(served, x.Location);
                standing = still; standingSince = x.Time; atStation = false; overrun = false;
                lastLocation = x.Location;
            }

            foreach (Stop s in line.Stops)
            {
                if (s.Location > x.Location) break;
                if (!s.Pass || s.Index <= served || s.Location <= lastLocation && s.Location < x.Location - 500) continue;
                served = s.Index;
                StationRecord r = log.Stations[s.Index];
                r.Passed = x.Time;
                log.Add("passed", x, s, null, r.DepartureLate);
            }

            if (still && !standing && x.Time - standingSince > 200) Stopped(x);
            else if (!still)
            {
                standingSince = x.Time;
                if (standing) Moved(x);
            }
            if (next != null && !atStation && !overrun && x.Location > next.Max + 0.01)
            {
                overrun = true;
                log.Add("overrun", x, next, still ? null : "still moving", x.Location - next.Location);
                if (x.Location > next.Max + 50) { served = next.Index; next = line.NextStop(served, x.Location); overrun = false; }
            }
            else if (overrun && x.Location > next.Max + 50) { served = next.Index; next = line.NextStop(served, x.Location); overrun = false; }

            int kind = x.SystemBrake <= x.Brake ? 0 : x.Emergency ? 2 : 1;
            if (kind > brakeKind) log.Add(kind == 2 ? "emergency_brake" : "atc_brake", x, brakeStop = next, null, double.IsNaN(x.AtcLimit) ? (double?)null : x.AtcLimit * 3.6);
            if (kind == 0 && brakeKind > 0) log.Add("atc_released", x, brakeStop, null, double.IsNaN(x.AtcLimit) ? (double?)null : x.AtcLimit * 3.6);
            brakeKind = kind;

            int section = Line.LastAtOrBefore(line.Sections, x.Location);
            int signal = section < 0 ? -1 : signalOf(section);
            if (section != lastSection || signal != lastSignal || Math.Abs(x.Location - sampleAt) >= (next != null && next.Location - x.Location < 300 ? Math.Min(5, sampleEvery) : sampleEvery) || x.Time - sampleTime >= 30000)
                Sample(x, clock, planned);
            lastSection = section; lastSignal = signal;
            if (tape != null && next != null) tape.Add(next.Index, x.Location, x.Power, x.Brake);
            lastLocation = x.Location;
        }

        /// <summary>The run is over: writes down an arrival that has only just happened, and the last sample.</summary>
        public void Finish(in TrainState x, double clock, double planned)
        {
            if (!started) return;
            if (!standing && Math.Abs(x.Speed) < 0.01) Stopped(x);
            Sample(x, clock, planned);
        }

        private void Stopped(in TrainState x)
        {
            standing = true;
            if (next != null && next.Holds(x.Location))
            {
                atStation = true;
                StationRecord r = log.Stations[next.Index];
                r.Arrived = standingSince;
                r.StopError = x.Location - next.Location;
                log.Add("arrived", x, next, null, r.StopError);
                return;
            }
            int ahead = Line.LastAtOrBefore(line.Sections, x.Location) + 1;
            bool red = x.AtcLimit <= 0 || ahead < line.Sections.Length && signalOf(ahead) == 0;
            log.Add(red ? "stopped_by_signal" : "stopped_between_stations", x, next, null, next == null ? (double?)null : x.Location - next.Location);
        }

        private void Moved(in TrainState x)
        {
            standing = false;
            if (!atStation) { log.Add("moving_again", x, next, null); return; }
            atStation = false;
            StationRecord r = log.Stations[next.Index];
            r.Departed = x.Time;
            log.Add("departed", x, next, null, r.DepartureLate);
            served = next.Index;
            next = line.NextStop(served, x.Location);
        }

        private void Sample(in TrainState x, double clock, double planned)
        {
            double real = clock - sampleClock;
            int section = Line.LastAtOrBefore(line.Sections, x.Location);
            log.Samples.Add(new RunSample
            {
                Location = x.Location, Speed = x.Speed, AtcLimit = x.AtcLimit, Planned = planned, Time = x.Time, Power = x.Power, Brake = x.Brake, SystemBrake = x.SystemBrake,
                Signal = section < 0 ? -1 : signalOf(section), Gradient = line.Slope(x.Location) / VehicleModel.G * 1000, Frames = frames, Seconds = frameSeconds, WorstMs = worst,
                SpeedUp = log.Samples.Count == 0 || real <= 0 ? 0 : (x.Time - sampleTime) / 1000.0 / real,
            });
            sampleAt = x.Location; sampleTime = x.Time; sampleClock = clock;
            frames = 0; frameSeconds = 0; worst = 0;
        }
    }
}
