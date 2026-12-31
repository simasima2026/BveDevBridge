using System;
using System.Collections.Generic;

namespace BveDevBridge.AutoRun
{
    /// <summary>What the driver sees at one step of the simulation.</summary>
    internal struct TrainState
    {
        public int Time;            // game clock [ms]
        public double Location;     // [m]
        public double Speed;        // [m/s]
        public int Power, Brake;    // where the handles are
        public int SystemBrake;     // what the ATS/ATC plugin passes on to the train
        public bool DoorsClosed;
        public int NextStation;     // BVE's index of the station that is not finished yet
        public bool Emergency;      // the plugin asks for the emergency brake
        public double AtcLimit;     // cab signal [m/s]; NaN = there is none
        public double AirShare;     // pressure in the brake cylinders, as a part of the full brake (0-1)
    }

    internal struct Command
    {
        public int Power, Brake;
        public bool Confirm;        // press the ATC confirmation key
        public bool MayHurry;       // nothing needs care for a while: fast-forward is fine
        public string Why;
    }

    internal enum RunPhase { Waiting, Running, Blocked, Finished }

    /// <summary>
    /// Drives the train. The plan gives the cruising speed for the timetable; braking comes from the distance that is really
    /// left, so differences between two runs (frame times, a changed signal) do not add up. Knows nothing about BVE.
    /// </summary>
    internal sealed class Driver
    {
        private const double Standing = 0.01;
        private readonly Line line;
        private readonly VehicleModel train;
        private readonly RunOptions options;
        private readonly Func<int, int> signalOf;   // section index -> signal index shown now
        private readonly SignalSpeeds speeds;
        private readonly NotchTape tape;            // null = drive by the plan
        private readonly Func<TrainState, bool> isGoal;
        private readonly Action<Stop, RunPlan, double> onPlan;

        private int power, brake, notchTime, standingSince, confirmAt, planAt, overSince = -1, tapeAt = -1, servedStation = -1;
        private bool started, planned, braking, holding, powering, slowingDown, doorsSeen;
        private double cap = double.PositiveInfinity, runaway = double.PositiveInfinity;
        private bool early;
        private int lastHandles = -1, handleTime;
        private double changeCost, fillCost;
        private int slowAt = -1;
        private double slowing, lastSpeed;          // how hard the train is really slowing down [m/s2]
        private readonly Queue<KeyValuePair<int, double>> history = new Queue<KeyValuePair<int, double>>();

        public RunPhase Phase { get; private set; } = RunPhase.Running;
        public string End { get; private set; }
        public RunPlan Plan { get; private set; }
        public Stop Target { get; private set; }
        public readonly List<string> DoorsStayedClosed = new List<string>();

        /// <param name="onPlan">Called with the first plan of every leg: the stop, the plan and the seconds that the timetable leaves.</param>
        public Driver(Line line, VehicleModel train, RunOptions options, SignalSpeeds speeds, Func<int, int> signalOf, NotchTape tape = null,
            Func<TrainState, bool> isGoal = null, Action<Stop, RunPlan, double> onPlan = null)
        {
            this.line = line; this.train = train; this.options = options; this.speeds = speeds; this.signalOf = signalOf; this.tape = tape;
            this.isGoal = isGoal ?? (_ => false);
            this.onPlan = onPlan;
        }

        public Command Step(in TrainState x)
        {
            Measure(x);
            Feel(x);
            if (!started)
            {
                started = true;
                power = x.Power; brake = x.Brake; notchTime = handleTime = standingSince = x.Time;
                bool standing = Math.Abs(x.Speed) < Standing;
                Stop here = standing ? line.StopAt(x.Location) : null;
                if (here != null) { Target = here; Phase = RunPhase.Waiting; standingSince -= here.Dwell; } // it may have stood here for long
                else
                {
                    Target = line.NextStop(-1, x.Location);
                    if (Target == null) Finish("no_more_stops");
                    else if (standing) Phase = RunPhase.Blocked;
                }
            }
            if (Phase != RunPhase.Finished && isGoal(x)) Finish("reached");
            switch (Phase)
            {
                case RunPhase.Finished: return Hold(false, End);
                case RunPhase.Waiting: return Wait(x);
                case RunPhase.Blocked:
                    if (!Clear(x))
                    {
                        if (x.Time - standingSince > options.LongestWait) Finish("stop_signal_did_not_clear");
                        return Hold(false, "stop signal");
                    }
                    BeginRun(x);
                    break;
            }
            return Run(x);
        }

        // ---------- standing ----------
        private Command Hold(bool hurry, string why)
        {
            power = 0;
            brake = Math.Max(train.FirstBrake, (int)Math.Ceiling(train.BrakeNotches * 0.6));
            powering = false; braking = true;
            return new Command { Brake = brake, MayHurry = hurry, Why = why };
        }

        private Command Wait(in TrainState x)
        {
            Stop here = Target;
            if (here.Terminal) { Finish("terminal"); return Hold(false, End); }
            doorsSeen |= !x.DoorsClosed;
            int due = Math.Max(here.Departure, standingSince + here.Dwell);
            // The doors open a moment after the train has stopped, so closed doors alone do not mean that it may leave.
            bool served = doorsSeen || !here.HasDoors || x.NextStation > here.Index && x.Time - standingSince > 10000 || x.Time > due + 60000;
            bool early = x.Time < due;
            if (early || !served || !x.DoorsClosed || !Clear(x))
            {
                if (x.Time > due + options.LongestWait) Finish(x.DoorsClosed ? "stop_signal_did_not_clear" : "doors_did_not_close");
                return Hold(due - x.Time > 15000, early ? "waiting for the departure time" : !x.DoorsClosed || !served ? "doors" : "stop signal");
            }
            if (!doorsSeen && here.HasDoors) DoorsStayedClosed.Add(here.Name);
            servedStation = here.Index;
            Target = line.NextStop(servedStation, x.Location);
            if (Target == null) { Finish("no_more_stops"); return Hold(false, End); }
            BeginRun(x);
            return Run(x);
        }

        /// <summary>The section ahead does not show stop, and neither does the cab signal.</summary>
        private bool Clear(in TrainState x)
        {
            if (x.AtcLimit <= 0) return false;
            int i = Line.LastAtOrBefore(line.Sections, x.Location);
            return i + 1 >= line.Sections.Length || line.Sections[i + 1] - x.Location > options.SignalGap + 40 || signalOf(i + 1) != 0;
        }

        private void BeginRun(in TrainState x)
        {
            Phase = RunPhase.Running;
            braking = powering = slowingDown = false;
            brake = 0; notchTime = x.Time;
            planned = false;
            tapeAt = -1;
        }

        private void Finish(string reason)
        {
            Phase = RunPhase.Finished;
            End = reason;
        }

        // ---------- moving ----------
        private Command Run(in TrainState x)
        {
            Stop next = Target;
            double atc = x.AtcLimit;
            double v = Math.Abs(x.Speed), left = next.Location - x.Location;

            if (v >= Standing) standingSince = x.Time;
            else if (next.Holds(x.Location) && (left < 0.3 || x.Time - standingSince > 300))
            {
                doorsSeen = false;
                Phase = RunPhase.Waiting;
                if (next.Terminal) Finish("terminal");
                return Hold(false, "arrived");
            }
            else if (x.Location > next.Max + 0.01)
            {
                Finish("overrun");
                return Hold(false, End);
            }
            else if (x.Time - standingSince > 300 && !Clear(x))
            {
                Phase = RunPhase.Blocked;
                return Hold(false, "stop signal");
            }
            Replan(x);
            fillCost = FillCost(x, v);

            // Everything that needs braking: the station, stop signals, lower limits, and lower signals when no plugin brakes for them.
            double hard = Math.Min(options.Below(line.LimitHere(x.Location)), options.MaxSpeed);
            double signal = double.IsNaN(atc) ? SectionSpeed(Line.LastAtOrBefore(line.Sections, x.Location)) : atc;
            bool plugin = options.FollowAtc && !double.IsNaN(atc);
            double goal = Math.Min(hard, options.Below(signal));
            double need = Need(v, left, 0), pattern = Pattern(v, left, 0), lowerSignal = double.PositiveInfinity;
            double sight = v * v / 2 / options.Deceleration * 1.5 + 500 + v * 40;
            for (int i = Line.LastAtOrBefore(line.Sections, x.Location) + 1; i < line.Sections.Length && line.Sections[i] < Math.Min(x.Location + sight, next.Max); i++)
            {
                double s = SectionSpeed(i), d = line.Sections[i] - x.Location;
                if (s <= 0) { d -= options.SignalGap; Constrain(v, d, 0, ref need, ref pattern); }
                else if (!plugin) Constrain(v, d, options.Below(s), ref need, ref pattern);
                if (s < signal - 0.1) lowerSignal = Math.Min(lowerSignal, d);
            }
            for (int i = Line.LastAtOrBefore(line.LimitAt, x.Location) + 1; i < line.LimitAt.Length && line.LimitAt[i] < x.Location + sight; i++)
                Constrain(v, line.LimitAt[i] - x.Location, options.Below(line.Limit[i]), ref need, ref pattern);

            bool atcBrakes = x.SystemBrake > Math.Max(x.Brake, brake);
            var command = new Command { Why = braking ? "braking" : powering ? "powering" : "coasting" };

            double usual = options.Deceleration;
            // Once begun, braking for something ahead goes on more gently instead of letting go. Slowed down by the plugin or
            // for a limit here is not a beginning: the train would crawl to the next stop.
            slowingDown = need >= usual * 0.95 || slowingDown && need > usual * (v > 8 ? 0.65 : 0.3);
            double brakeNow = slowingDown ? need : 0; // wanted deceleration
            // Too fast although nothing ahead asks for it: running downhill, or a limit nobody else enforces.
            bool leaveToAtc = plugin && v > signal;
            if (leaveToAtc) { if (overSince < 0) overSince = x.Time; }
            else overSince = -1;
            bool downhill = train.Coast(v) + line.Slope(x.Location) < 0; // here the train would run away from the timetable by itself
            // Coming down from a higher speed the plan may be to let the train roll: hold what it had then, and brake it to the
            // cruising speed only when rolling on would still be too early.
            runaway = downhill && v > cap + 1 ? Math.Min(runaway, v) : double.PositiveInfinity;
            double keep = downhill ? Math.Min(goal, (early || double.IsInfinity(runaway) ? cap : Math.Max(cap, runaway - 1)) + 1) : goal;
            holding = v > (holding ? keep - 0.8 : keep + 0.35) && (!leaveToAtc || !atcBrakes && x.Time - overSince > 2500);
            if (holding)
            {
                double back = Math.Max(-0.05, Math.Min(v > goal ? usual * 1.2 : 0.1, (v - keep) / 4));
                brakeNow = brakeNow > 0 ? Math.Max(brakeNow, back) : back;
            }
            if (left < 1 && v < 1) brakeNow = Math.Min(brakeNow, usual); // the last centimetres: do not jerk
            if (left <= 0.05) brakeNow = Math.Max(brakeNow, usual);      // there, or past it: stand still

            int wantBrake = 0;
            if (brakeNow != 0)
            {
                wantBrake = train.BrakeFor(brakeNow - line.Slope(x.Location) - train.Coast(v), brake);
                if (brakeNow > train.Brake(train.BrakeNotches) * 1.02) wantBrake = train.BrakeNotches;
            }
            if (braking && left < 1 && v < 0.6) wantBrake = Math.Max(wantBrake, train.FirstBrake); // do not roll the last centimetres
            braking = (brakeNow > 0 || wantBrake > 0) && (!holding || wantBrake > 0);
            holding &= wantBrake > 0;
            if (braking && !holding && !atcBrakes && v < Math.Max(5, train.AirBelow * 1.5) && v > 0.05 && left > 0.05 && need <= Need(v, left, 0) + 1e-9) wantBrake = LastMetres(x, v, left);

            int wantPower = 0;
            if (wantBrake == 0 && !braking && !atcBrakes)
            {
                double aim = Math.Min(Math.Min(goal, cap), pattern);
                double room = (aim - v) * 3.6;
                double soon = Pattern(v, left - v * 5, 0);
                if (powering ? room > -0.8 : room > Math.Min(4, 0.8 + aim * 3.6 * 0.03) && soon > v + 0.5)
                {
                    double force = room / 3.6 / 5 + train.Coast(v) + line.Slope(x.Location);
                    // Up to speed with full power, then just enough to keep it: no saw-tooth of powering and coasting on a climb.
                    wantPower = room > 8 ? train.PowerNotches : Math.Max(0, Math.Min(train.PowerNotches, (int)Math.Ceiling(train.PowerNotches * force / Math.Max(0.02, train.Accel(v)))));
                    if (powering && Math.Abs(wantPower - power) == 1 && x.Time - notchTime < 3000) wantPower = power;
                }
            }

            if (tape != null && left > options.HandOver && !atcBrakes && need < train.Brake(train.BrakeNotches) * 0.9)
            {
                int i = tape.Find(next.Index, x.Location, ref tapeAt);
                if (i >= 0)
                {
                    wantPower = Math.Min(train.PowerNotches, tape.Rows[i].Power);
                    wantBrake = Math.Min(train.BrakeNotches, tape.Rows[i].Brake);
                    power = wantPower; brake = wantBrake;
                    braking = brake > 0;
                    command.Why = "replay";
                }
            }
            powering = wantPower > 0;
            Move(x, wantPower, wantBrake, brakeNow > usual * 1.4);
            command.Power = power; command.Brake = brake;

            // 30 km/h signal of the older ATC types: the plugin brakes until the driver has confirmed it.
            if (atcBrakes && atc > 0 && v <= Math.Min(atc, 30 / 3.6) && x.Time >= confirmAt)
            {
                command.Confirm = true;
                confirmAt = x.Time + 1000;
            }
            double quiet = v * 20 + 300;
            command.MayHurry = wantBrake == 0 && !atcBrakes && left - v * v / 2 / usual > quiet && lowerSignal > quiet;
            return command;
        }

        private double SectionSpeed(int section) => section < 0 ? double.PositiveInfinity : speeds.Of(signalOf(section));

        /// <summary>The notch that ends nearest to the stop position, starting from how hard the train is really slowing down now.</summary>
        private int LastMetres(in TrainState x, double v, double left)
        {
            double own = line.Slope(x.Location) + train.Coast(v), bestError = double.PositiveInfinity;
            int best = brake;
            for (int n = 0; n <= train.BrakeNotches; n = n == 0 ? train.FirstBrake : n + 1)
            {
                double error = Math.Abs(StopIn(v, slowing, n == 0 ? 0 : train.Brake(n), own, x.AirShare * train.Brake(train.BrakeNotches), left + 5) - left);
                if (n == brake) error -= 0.03 + 0.02 * left; // no other notch for a few centimetres
                if (error < bestError) { bestError = error; best = n; }
            }
            return best;
        }

        /// <summary>Metres to standstill when the notch is set now.</summary>
        /// <param name="a">How hard the train is slowing down.</param>
        /// <param name="own">Slowing down without any brake: resistance and gradient.</param>
        /// <param name="kept">Brake that is left when the electric brake goes: cylinders that already have air.</param>
        private double StopIn(double v, double a, double target, double own, double kept, double enough)
        {
            const double dt = 0.05;
            bool air = v <= train.AirBelow || train.AirBelow <= 0;
            double s = 0, t = 0, b = Math.Max(0, a - own);
            while (v > 0 && s < enough && t < 60)
            {
                if (!air && v <= train.AirBelow) { air = true; b = Math.Min(b, kept); }
                b += Math.Max(-(air ? train.AirFall(b) : 0.6) * dt, Math.Min((air ? train.AirRise : 0.6) * dt, target - b));
                s += v * dt;
                v -= (b + own) * dt;
                t += dt;
            }
            return v > 0 ? enough + v : s;
        }

        /// <summary>Metres that the change to the air brake costs compared with braking on evenly.</summary>
        private double ChangeCost()
        {
            if (train.AirBelow <= 0) return 0;
            double v = train.AirBelow, a = options.Deceleration;
            return StopIn(v, 0, a, 0, 0, 200) - v * v / 2 / a;
        }

        /// <summary>The same when the train is so slow already that only the air brake is left, and nothing brakes yet.</summary>
        private double FillCost(in TrainState x, double v)
        {
            if (v > train.AirBelow || v < Standing || slowingDown) return 0;
            double a = options.Deceleration, own = line.Slope(x.Location) + train.Coast(v);
            return Math.Max(0, StopIn(v, Math.Max(slowing, own), Math.Max(0, a - own), own, x.AirShare * train.Brake(train.BrakeNotches), 200) - v * v / 2 / a);
        }

        private double Need(double v, double distance, double to)
        {
            if (v <= to) return 0;
            double d = distance - (braking ? 0.25 : train.BrakeDelay) * v;
            if (to == 0) d -= v > train.AirBelow ? changeCost : fillCost;
            return (v * v - to * to) / 2 / Math.Max(0.05, d);
        }

        private double Pattern(double v, double distance, double to)
            => Math.Sqrt(to * to + 2 * options.Deceleration * Math.Max(0, distance - train.BrakeDelay * v - (to == 0 ? changeCost : 0)));

        private void Constrain(double v, double distance, double to, ref double need, ref double pattern)
        {
            need = Math.Max(need, Need(v, distance, to));
            pattern = Math.Min(pattern, Pattern(v, distance, to));
        }

        /// <summary>Moves the handles one notch at a time, like a person; quickly when it matters.</summary>
        private void Move(in TrainState x, int wantPower, int wantBrake, bool urgent)
        {
            if (wantBrake > 0) wantPower = 0;
            if (power > wantPower) { power = wantPower; notchTime = x.Time; }
            if (power == 0 && brake != wantBrake)
            {
                int wait = brake == 0 || wantBrake == 0 ? 100 : urgent ? 60 : 250;
                if (x.Time - notchTime >= wait)
                {
                    int jump = urgent ? 3 : 1;
                    brake = brake == 0 && wantBrake > 0 ? Math.Min(wantBrake, urgent ? wantBrake : train.FirstBrake)
                          : wantBrake == 0 && brake <= train.FirstBrake + 1 ? 0
                          : brake + Math.Max(-1, Math.Min(jump, wantBrake - brake));
                    if (brake < train.FirstBrake) brake = 0;
                    notchTime = x.Time;
                }
            }
            if (brake == 0 && power < wantPower && x.Time - notchTime >= 250) { power++; notchTime = x.Time; }
        }

        // ---------- plan ----------
        private void Replan(in TrainState x)
        {
            if (planned && x.Time >= planAt && x.Time - planAt < 10000) return;
            bool first = !planned;
            planned = true;
            planAt = x.Time;
            changeCost = ChangeCost();
            double left = Target.Location - x.Location;
            if (left < 50) return;
            double available = Target.Arrival >= 0 ? (Target.Arrival - options.ArriveEarly - x.Time) / 1000.0 : double.NaN;
            Plan = Planner.Build(line, train, options, SectionSpeed, x.Location, Math.Abs(x.Speed), Target.Location, available);
            cap = options.Punctual && Target.Arrival >= 0 ? Plan.Cap + 0.15 : double.PositiveInfinity;
            early = Plan.Duration < available - 10;
            if (first) onPlan?.Invoke(Target, Plan, available);
        }

        private void Feel(in TrainState x)
        {
            double v = Math.Abs(x.Speed);
            if (slowAt >= 0 && x.Time > slowAt)
            {
                double dt = (x.Time - slowAt) / 1000.0;
                slowing += ((lastSpeed - v) / dt - slowing) * Math.Min(1, dt / 0.2);
            }
            slowAt = x.Time;
            lastSpeed = v;
        }

        /// <summary>Learns what a notch does once the handles have been still long enough.</summary>
        private void Measure(in TrainState x)
        {
            int key = x.Power * 100 + Math.Max(x.Brake, x.SystemBrake);
            if (key != lastHandles) { lastHandles = key; handleTime = x.Time; history.Clear(); }
            while (history.Count > 0 && (x.Time - history.Peek().Key > 1000 || x.Time < history.Peek().Key)) history.Dequeue();
            if (history.Count > 0)
            {
                double span = (x.Time - history.Peek().Key) / 1000.0;
                if (span > 0.7 && x.Time - handleTime > 2500)
                    train.Observe(Math.Abs(x.Speed), (Math.Abs(x.Speed) - history.Peek().Value) / span, line.Slope(x.Location), x.Power, Math.Max(x.Brake, x.SystemBrake));
            }
            history.Enqueue(new KeyValuePair<int, double>(x.Time, Math.Abs(x.Speed)));
        }
    }
}
