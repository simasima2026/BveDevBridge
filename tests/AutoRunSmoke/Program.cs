using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BveDevBridge;
using BveDevBridge.AutoRun;

namespace System.Web.Script.Serialization
{
    /// <summary>Only .NET Framework has the real one.</summary>
    internal sealed class JavaScriptSerializer
    {
        public int MaxJsonLength { get; set; }
        public int RecursionLimit { get; set; }
        public string Serialize(object value) => System.Text.Json.JsonSerializer.Serialize(value);
    }
}

internal static class Program
{
    private static int checks;
    private static Queue<string> trace;
    private static Result last;
    private static double watch = -1000;

    private static void Check(bool condition, string message)
    {
        checks++;
        if (condition) return;
        if (trace != null) Report(true, last);
        foreach (string line in trace ?? new Queue<string>()) Console.WriteLine(line);
        throw new Exception("FAILED: " + message);
    }

    private static int Main(string[] args)
    {
        bool print = args.Contains("print");
        if (print) trace = new Queue<string>();
        if (args.Length == 2) watch = double.Parse(args[1]);
        foreach (var test in new Action<bool>[] { HighSpeed, TrainAhead, Conventional, Replay, OtherSteps, WeakBrakes, AirBrakeAtTheEnd, StopsOfManyTrains, SlowApproach, StartBetweenStations, Overrun, SignalNeverClears, Until, VehicleFile, TapeFile, LineLookups })
        {
            var clock = Stopwatch.StartNew();
            test(print);
            Console.WriteLine(test.Method.Name + ": ok (" + clock.ElapsedMilliseconds + " ms)");
        }
        Console.WriteLine(checks + " checks passed");
        return 0;
    }

    // ---------- lines ----------
    private static int At(int h, int m, int s = 0) => ((h * 60 + m) * 60 + s) * 1000;

    private static Line MakeLine(double length, IEnumerable<Stop> stops, double sectionLength, params double[][] limits)
    {
        var line = new Line { TrainLength = 200, Stops = stops.ToArray(), GradientFrom = 0 };
        for (int i = 0; i < line.Stops.Length; i++) { line.Stops[i].Index = i; line.Stops[i].Min = line.Stops[i].Location - 2; line.Stops[i].Max = line.Stops[i].Location + 2; }
        var sections = new SortedSet<double>();
        for (double s = 0; s < length; s += sectionLength) if (!line.Stops.Any(p => !p.Pass && Math.Abs(p.Location - s) < 350)) sections.Add(s);
        foreach (Stop p in line.Stops) if (!p.Pass) { sections.Add(Math.Max(0, p.Location - 300)); sections.Add(p.Location + 50); }
        line.Sections = sections.ToArray();
        line.LimitAt = limits.Select(l => l[0]).ToArray();
        line.Limit = limits.Select(l => l[1] <= 0 ? double.PositiveInfinity : l[1] / 3.6).ToArray();
        line.Gradient = new float[(int)(length / line.GradientStep) + 1];
        for (int i = 0; i < line.Gradient.Length; i++) // level near the stations, up to 25 permille between them
        {
            double at = i * line.GradientStep;
            bool near = line.Stops.Any(p => Math.Abs(p.Location - at) < 900);
            line.Gradient[i] = near ? 0 : (float)Math.Max(-25, Math.Min(25, 40 * Math.Sin(at / 3000)));
        }
        return line;
    }

    private static Line HighSpeedLine() => MakeLine(95000, new[]
    {
        new Stop { Name = "A", Location = 1000, Departure = At(10, 0), Dwell = 0 },
        new Stop { Name = "B", Location = 5000, Arrival = At(10, 4), Departure = At(10, 5), Dwell = 30000 },
        new Stop { Name = "C (pass)", Location = 30000, Pass = true, Departure = At(10, 14) },
        new Stop { Name = "D", Location = 48000, Arrival = At(10, 21), Departure = At(10, 22), Dwell = 30000 },
        new Stop { Name = "E", Location = 80000, Arrival = At(10, 35), Departure = At(10, 36), Dwell = 30000 },
        new Stop { Name = "Siding", Location = 83000, Arrival = At(10, 40), Departure = At(10, 42), Dwell = 0, HasDoors = false },
        new Stop { Name = "Depot", Location = 90000, Arrival = At(10, 52), Terminal = true, HasDoors = false },
    }, 1500, new double[] { 0, 260 }, new double[] { 700, 80 }, new double[] { 1500, 110 }, new double[] { 5600, 0 }, new double[] { 60000, 160 }, new double[] { 63000, 0 }, new double[] { 82000, 70 });

    /// <summary>Speeds step down before every stop, 30 for the last section, as an older cab signal does.</summary>
    private static Func<int, double, int> StepsBeforeStops(Line line) => (section, seconds) =>
    {
        double at = line.Sections[section];
        Stop s = line.Stops.FirstOrDefault(p => !p.Pass && p.Location + 49 > at);
        if (s == null) return 0;
        double left = s.Location - at;
        return left < 310 ? 1 : left < 1600 ? 2 : left < 3100 ? 3 : left < 4700 ? 4 : left < 6300 ? 5 : left < 7900 ? 6 : 7;
    };

    // ---------- running ----------
    private sealed class Result
    {
        public RunLog Log; public Driver Driver; public NotchTape Tape = new NotchTape(); public VehicleModel Model; public SimulatedTrain Train; public SignalSpeeds Speeds;
        public int HurrySteps, Steps;
        public RunEvent[] Of(string kind) => Log.Events.Where(e => e.Kind == kind).ToArray();
    }

    private static Result Drive(SimulatedTrain train, RunOptions options = null, NotchTape tape = null, Func<int, int> stepMs = null, VehicleModel model = null, SignalSpeeds speeds = null, int until = 3 * 3600 * 1000, Func<TrainState, Driver, bool> goal = null)
    {
        Result r = last = new Result { Train = train, Log = new RunLog(train.Line), Model = model ?? new VehicleModel(train.PowerNotches, train.BrakeNotches, train.Holding + 1) };
        r.Speeds = speeds = speeds ?? new SignalSpeeds();
        r.Driver = new Driver(train.Line, r.Model, options ?? new RunOptions(), speeds, train.Signal, tape, x => goal != null && goal(x, r.Driver), r.Log.Planned);
        var recorder = new RunRecorder(train.Line, train.Signal, r.Log, r.Tape);
        int end = train.Time + until;
        double clock = 0;
        int brakeBefore = -1, changes = 0, window = train.Time;
        for (; r.Driver.Phase != RunPhase.Finished && train.Time < end; r.Steps++)
        {
            int ms = stepMs?.Invoke(r.Steps) ?? 16;
            if (train.Atc) speeds.Set(train.Signal(train.Section), train.AtcLimit);
            TrainState x = train.State;
            Command c = r.Driver.Step(x);
            recorder.Step(x, clock, r.Driver.Plan?.SpeedAt(x.Location) ?? double.NaN);
            recorder.Frame(ms, x);
            if (c.MayHurry) r.HurrySteps++;
            if (c.Power > 0 && c.Brake > 0) Check(false, "power and brake at the same time");
            int handles = c.Power * 100 + c.Brake;
            if (handles != brakeBefore) { changes++; brakeBefore = handles; trace?.Enqueue($"{train.Time / 1000.0:0.0} {train.Location:0} m {train.Speed * 3.6:0.0} km/h P{c.Power} B{c.Brake} sys {train.AtcBrake} {c.Why}"); if (trace?.Count > 60) trace.Dequeue(); if (Math.Abs(train.Location - watch) < 300) Console.WriteLine($"{train.Time / 1000.0:0.0} {train.Location:0.00} m {train.Speed * 3.6:0.0} km/h P{c.Power} B{c.Brake} sys {train.AtcBrake} {c.Why}"); }
            if (train.Time - window > 60000) { Check(changes < 70, "handles hunt: " + changes + " changes in a minute before " + train.Location.ToString("0") + " m"); changes = 0; window = train.Time; }
            train.Step(ms, c);
            clock += ms / 1000.0;
        }
        recorder.Finish(train.State, clock, double.NaN);
        return r;
    }

    private static void Report(bool print, Result r)
    {
        if (!print) return;
        Console.WriteLine(RunLog.StationTable.Csv(r.Log.Stations));
        Console.WriteLine(RunLog.EventTable.Csv(r.Log.Events));
        Console.WriteLine("end: " + r.Driver.End + " tape rows " + r.Tape.Rows.Count + " hurry " + 100 * r.HurrySteps / Math.Max(1, r.Steps) + "% hardest brake " + r.Train.HardestBrake.ToString("0.00") + " excess " + (r.Train.LargestExcess * 3.6).ToString("0.0"));
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(r.Model.Describe()));
    }

    private static void StoppedEverywhere(Result r, double error, double late)
    {
        foreach (StationRecord s in r.Log.Stations.Skip(1).Where(s => !s.Stop.Pass))
        {
            Check(s.StopError.HasValue, "did not stop at " + s.Stop.Name + " (end: " + r.Driver.End + " at " + r.Train.Location.ToString("0") + " m)");
            Check(Math.Abs(s.StopError.Value) <= error, s.Stop.Name + " stopped " + s.StopError.Value.ToString("0.00") + " m off");
            if (s.ArrivalLate.HasValue) Check(s.ArrivalLate.Value <= late, s.Stop.Name + " reached " + s.ArrivalLate.Value.ToString("0") + " s late");
        }
    }

    // ---------- tests ----------
    private static void HighSpeed(bool print)
    {
        Line line = HighSpeedLine();
        SimulatedTrain NewTrain()
        {
            var t = new SimulatedTrain(line);
            t.SignalAt = StepsBeforeStops(line);
            t.StandAt(0, 40000);
            return t;
        }
        Result first = Drive(NewTrain()); // knows neither the train nor the signal speeds
        Report(print, first);
        StoppedEverywhere(first, 0.6, 120);
        Result r = Drive(NewTrain(), model: first.Model, speeds: first.Speeds);
        Report(print, r);
        Check(r.Driver.End == "terminal", "end is " + r.Driver.End);
        StoppedEverywhere(r, 0.6, 15);
        Check(r.Train.LargestExcess * 3.6 < 0.5, "exceeded a fixed limit by " + r.Train.LargestExcess * 3.6);
        Check(r.Of("emergency_brake").Length == 0 && r.Of("stopped_by_signal").Length == 0 && r.Of("overrun").Length == 0, "ran into a stop signal");
        Check(r.Of("atc_brake").Length > 0, "the cab signal never braked");
        Check(r.Of("passed").Length == 1 && r.Of("arrived").Length == 5 && r.Of("departed").Length == 5, "events: " + string.Join(" ", r.Log.Events.Select(e => e.Kind)));
        Check(r.Log.Stations.Where(s => s.Departed.HasValue).All(s => s.DepartureLate >= 0 && s.DepartureLate < 5), "departures: " + string.Join(" ", r.Log.Stations.Select(s => s.DepartureLate)));
        Check(r.HurrySteps > r.Steps / 4, "fast-forward would hardly ever be used");
        Check(r.Log.Samples.Count > 890 && r.Log.Samples.Count < 2000, "samples " + r.Log.Samples.Count);
        Check(Math.Abs(r.Model.Brake(5) - 0.75 * 5 / 8) < 0.06, "learned brake " + r.Model.Brake(5));
        Check(r.Driver.DoorsStayedClosed.Count == 0, "doors");
    }

    private static void TrainAhead(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line);
        Func<int, double, int> steps = StepsBeforeStops(line);
        // A train ahead stands at 20 km until 10:16.
        train.SignalAt = (i, t) =>
        {
            if (t * 1000 > At(10, 16)) return steps(i, t);
            double left = 20000 - line.Sections[i];
            return Math.Min(steps(i, t), left < 100 ? 0 : left < 1700 ? 1 : left < 3200 ? 2 : left < 4800 ? 3 : left < 6400 ? 4 : left < 8000 ? 5 : 7);
        };
        train.StandAt(0, 5000);
        Result r = Drive(train);
        Report(print, r);
        Check(r.Driver.End == "terminal", "end is " + r.Driver.End);
        StoppedEverywhere(r, 0.6, 600);
        Check(r.Of("stopped_by_signal").Length == 1, "stopped by signal " + r.Of("stopped_by_signal").Length + " times");
        Check(r.Of("emergency_brake").Length == 0, "ran past a stop signal");
        Check(r.Of("moving_again").Length == 1, "did not go on");
    }

    private static Line ConventionalLine()
    {
        var stops = new List<Stop>();
        int time = At(7, 0);
        for (int i = 0; i < 12; i++)
        {
            stops.Add(new Stop { Name = "S" + i, Location = 500 + i * 2300 + i % 3 * 200, Arrival = i == 0 ? -1 : time, Departure = i == 11 ? -1 : time + 30000, Dwell = 20000, Terminal = i == 11 });
            time += 30000 + 155000;
        }
        stops[0].Departure = At(7, 0) + 30000;
        return MakeLine(28000, stops, 500, new double[] { 0, 100 }, new double[] { 3000, 75 }, new double[] { 3400, 100 }, new double[] { 9000, 60 }, new double[] { 9300, 95 });
    }

    private static void Conventional(bool print)
    {
        Line line = ConventionalLine();
        var train = new SimulatedTrain(line) { Atc = false, FullBrake = 0.95, StartAccel = 0.75, ConstantPowerFrom = 40 / 3.6, SpeedOf = new double[] { 0, 45, 65, 110 } };
        train.SignalAt = (i, t) => 3;
        train.StandAt(0, 10000);
        var speeds = new SignalSpeeds();
        for (int i = 0; i < 4; i++) speeds.Set(i, train.SpeedOf[i] / 3.6);
        Result r = Drive(train, new RunOptions { Deceleration = 2.2 / 3.6 }, speeds: speeds);
        Report(print, r);
        Check(r.Driver.End == "terminal", "end is " + r.Driver.End);
        StoppedEverywhere(r, 0.6, 15);
        Check(r.Train.LargestExcess * 3.6 < 0.5, "exceeded a fixed limit by " + r.Train.LargestExcess * 3.6);
    }

    private static void Replay(bool print)
    {
        Line line = HighSpeedLine();
        SimulatedTrain NewTrain()
        {
            var t = new SimulatedTrain(line);
            t.SignalAt = StepsBeforeStops(line);
            t.StandAt(0, 20000);
            return t;
        }
        Result first = Drive(NewTrain());
        NotchTape tape = NotchTape.Parse(new StringReader(first.Tape.Csv()));
        Check(tape.Rows.Count == first.Tape.Rows.Count && tape.Rows.Count > 50, "tape rows");
        int phase = 0;
        Result again = Drive(NewTrain(), tape: tape, stepMs: _ => 12 + phase++ % 9); // other frame times than the first run
        Report(print, again);
        Check(again.Driver.End == "terminal", "end is " + again.Driver.End);
        StoppedEverywhere(again, 0.6, 25);
        for (int i = 1; i < line.Stops.Length; i++)
            if (!line.Stops[i].Pass) Check(Math.Abs(first.Log.Stations[i].Arrived.Value - again.Log.Stations[i].Arrived.Value) < 12000, "replay arrives at " + line.Stops[i].Name + " " + (again.Log.Stations[i].Arrived - first.Log.Stations[i].Arrived) + " ms apart");
    }

    private static void OtherSteps(bool print)
    {
        foreach (int ms in new[] { 5, 33, 66, 100 }) // a fast PC, a dense place, fast-forward
        {
            Line line = HighSpeedLine();
            var train = new SimulatedTrain(line) { FullBrake = 0.68, Resistance = 1.3 };
            train.SignalAt = StepsBeforeStops(line);
            train.StandAt(0, 5000);
            Result r = Drive(train, stepMs: i => i % 997 == 0 ? 900 : ms); // and a hitch now and then
            if (print) Console.WriteLine("step " + ms + " ms");
            Report(print, r);
            Check(r.Driver.End == "terminal", ms + " ms: end is " + r.Driver.End);
            StoppedEverywhere(r, ms > 50 ? 1.5 : 1.0, 20);
            Check(r.Of("long_frame").Length > 5, "hitches were not recorded");
        }
    }

    private static void WeakBrakes(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line) { FullBrake = 0.55, StartAccel = 0.35, Resistance = 1.6, Lag = 1.0 };
        train.SignalAt = StepsBeforeStops(line);
        train.StandAt(0, 5000);
        Result r = Drive(train);
        Report(print, r);
        Check(r.Driver.End == "terminal", "end is " + r.Driver.End);
        StoppedEverywhere(r, 0.6, 600) /* too weak for this timetable */;
    }

    /// <summary>As seen on BVE 6: the electric brake fades out at 11 km/h and the air brake needs seconds to take over.</summary>
    private static void AirBrakeAtTheEnd(bool print)
    {
        foreach (double fill in new[] { 0.8, 2, 3.4, 5, 7 })
        {
            Line line = HighSpeedLine();
            var train = new SimulatedTrain(line) { FullBrake = 0.7, AirBelow = 10 / 3.6, AirFillSeconds = fill };
            train.SignalAt = StepsBeforeStops(line);
            train.StandAt(0, 5000);
            Result r = Drive(train);
            if (print) Console.WriteLine("air brake fills in " + fill + " s");
            Report(print, r);
            Check(r.Driver.End == "terminal", "end is " + r.Driver.End);
            StoppedEverywhere(r, 0.6, 30);
        }
    }

    private static double StopFrom(double from, double far, double full, double fill, double part, bool told, out string end, double grade = 0)
    {
        double below = fill > 0 ? 10 / 3.6 : 0;
        var line = new Line
        {
            TrainLength = 200, Sections = new double[] { 0, 6100 }, LimitAt = new double[0], Limit = new double[0],
            Stops = new[] { new Stop { Name = "X", Location = 6000, Min = 5980, Max = 6020, Arrival = -1, Departure = -1, Terminal = true, HasDoors = false } },
            Gradient = Enumerable.Repeat((float)grade, 400).ToArray(),
        };
        var train = new SimulatedTrain(line) { FullBrake = full, AirBelow = below, AirFillSeconds = Math.Max(0.1, fill), AirPart = part, Location = 6000 - far, Speed = from / 3.6, Time = At(10, 0), Atc = false };
        var model = new VehicleModel(10, 8, 1);
        if (told) model.ReadAir(below, Math.Max(0.5, fill), 0.3);
        var driver = new Driver(line, model, new RunOptions { MaxSpeed = from / 3.6 }, new SignalSpeeds(), train.Signal);
        for (int n = 0; n < 30000 && driver.Phase != RunPhase.Finished; n++) train.Step(16, driver.Step(train.State));
        end = driver.End;
        return train.Location - 6000;
    }

    /// <summary>One stop each of trains with weak and strong, quick and slow brakes, on the level and on a grade.</summary>
    private static void StopsOfManyTrains(bool print)
    {
        foreach (bool told in new[] { true, false }) // told = the vehicle's data say when and how the air brake takes over
            foreach (double full in new[] { 0.55, 0.7, 0.9, 1.1 })
                foreach (double fill in new[] { 0, 2, 3.5, 5, 6.5 })
                    foreach (double part in new[] { 0, 0.5 })
                        foreach (double from in new[] { 60, 110, 160.0 })
                            foreach (double grade in new[] { -12, 0, 12.0 })
                            {
                                if (full + grade * 0.0098 < 0.51) continue; // cannot keep to the planned braking
                                if (!told && (fill > 5 || grade < 0)) continue;
                                double error = StopFrom(from, 3000, full, fill, part, told, out string end, grade);
                                string what = $"told {told} full {full} fill {fill} air part {part} from {from} grade {grade}: {error:0.00} m";
                                if (print) Console.WriteLine(what);
                                Check(end == "terminal" && Math.Abs(error) <= 0.35, what + " " + end);
                            }
    }

    /// <summary>Arriving so slowly that the stop is made with the air brake alone, or nearly so.</summary>
    private static void SlowApproach(bool print)
    {
        foreach (double full in new[] { 0.7, 0.9, 1.1 })
            foreach (double fill in new[] { 3.5, 5 })
                foreach (double part in new[] { 0, 0.5 })
                    foreach (double from in new[] { 7, 10, 12, 14, 16, 18, 22, 30.0 })
                    {
                        double error = StopFrom(from, 180, full, fill, part, true, out string end);
                        string what = $"slow: full {full} fill {fill} air part {part} from {from}: {error:0.00} m";
                        if (print) Console.WriteLine(what);
                        Check(end == "terminal" && Math.Abs(error) <= 0.35, what + " " + end);
                    }
    }

    private static void StartBetweenStations(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line) { Location = 36000, Time = At(10, 14), Station = 3, Brake = 5 };
        train.SignalAt = StepsBeforeStops(line);
        Result r = Drive(train, until: 1200000);
        Report(print, r);
        Check(r.Log.Stations[3].StopError.HasValue && r.Log.Stations[1].StopError == null && r.Of("passed").Length == 0, "start between stations");
        Check(r.Log.Events[0].Kind == "start" && r.Log.Events[0].Text == "standing between stations", "start event");
    }

    private static void Overrun(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line) { Atc = false, Location = 47500, Speed = 150 / 3.6, Time = At(10, 19), Station = 3 };
        Result r = Drive(train, until: 300000);
        Report(print, r);
        Check(r.Driver.End == "overrun" && r.Of("overrun").Length == 1, "overrun not noticed: " + r.Driver.End);
    }

    private static void SignalNeverClears(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line);
        train.SignalAt = (i, t) => line.Sections[i] > 12000 ? 0 : line.Sections[i] > 10400 ? 1 : 3;
        train.StandAt(1, 5000);
        Result r = Drive(train);
        Report(print, r);
        Check(r.Driver.End == "stop_signal_did_not_clear" && r.Of("stopped_by_signal").Length == 1 && r.Of("emergency_brake").Length == 0, "end is " + r.Driver.End);
        double red = line.Sections.First(s => s > 12000);
        Check(train.Location < red && train.Location > red - 60, "stopped " + (red - train.Location).ToString("0.0") + " m before the signal");
    }

    private static void Until(bool print)
    {
        Line line = HighSpeedLine();
        var train = new SimulatedTrain(line);
        train.SignalAt = StepsBeforeStops(line);
        train.StandAt(0, 5000);
        Result r = Drive(train, goal: (x, d) => d.Phase == RunPhase.Waiting && d.Target.Index == 3);
        Report(print, r);
        Check(r.Driver.End == "reached" && r.Log.Stations[3].StopError.HasValue && r.Log.Stations[4].StopError == null, "end is " + r.Driver.End);
    }

    private static void VehicleFile(bool print)
    {
        var a = new VehicleModel(10, 8, 2);
        for (int i = 0; i < 200; i++)
        {
            a.Observe(50, -0.6 - a.Coast(50), 0, 0, 6);
            a.Observe(50, 0.2 - a.Coast(50), 0, 10, 0);
            a.Observe(50, -2 * new VehicleModel(10, 8, 2).Coast(50), 0, 0, 0);
        }
        var b = new VehicleModel(10, 8, 2);
        var speeds = new SignalSpeeds();
        speeds.Set(3, 30.5);
        string text = a.Save() + "\n" + speeds.Save();
        Check(b.Load(text), "own file refused");
        Check(Math.Abs(b.Brake(6) - 0.6) < 0.01 && Math.Abs(b.Brake(3) - 0.3) < 0.01 && Math.Abs(b.Accel(50) - 0.2) < 0.01 && Math.Abs(b.Coast(50) - a.Coast(50)) < 0.001, "values changed: " + text);
        var again = new SignalSpeeds();
        again.Load(text);
        Check(again.Of(3) == 30.5 && double.IsInfinity(again.Of(4)) && again.Of(0) == 0, "signal speeds");
        foreach (string bad in new[] { null, "", "signal,3,20", "notches,5,8,2\ncoast,1", "notches,10,8,2\nbrake,9,0.5", "notches,10,8,2\nbrake,3,-1", "notches,10,8,2\naccel,x,1", "notches,10,8,2\ncoast,NaN" })
            Check(!new VehicleModel(10, 8, 2).Load(bad), "accepted: " + bad);

        // The change to the air brake: what the user set stays, what the vehicle's data say is read again every time.
        b.ReadAir(12 / 3.6, 4, 0.4);
        Check(Math.Abs(b.AirBelow - 12 / 3.6) < 1e-9 && b.AirFill == 4 && !b.Save().Contains("air_"), "air brake of the vehicle");
        b.ReadAir(-1, double.NaN, double.NaN); b.ReadAir(90 / 3.6, 100, 50);
        Check(Math.Abs(b.AirBelow - 12 / 3.6) < 1e-9 && b.AirFill == 4 && b.AirRelease == 0.4, "senseless air brake values taken");
        b.SetAir(0, null);
        var c = new VehicleModel(10, 8, 2);
        Check(c.Load(b.Save()), "file with a setting refused");
        c.ReadAir(12 / 3.6, 3, -1);
        Check(c.AirBelow == 0 && c.AirFill == 3, "setting for the air brake lost: " + b.Save());
        var d = new VehicleModel(10, 8, 2);
        Check(d.Load(b.Save(), false), "file refused");
        d.ReadAir(12 / 3.6, 3, -1);
        Check(d.AirBelow > 3 && Math.Abs(d.Brake(6) - 0.6) < 0.01, "setting not forgotten, or more than it");
        Check(!new VehicleModel(10, 8, 2).Load("notches,10,8,2\nair_below,-1") && !new VehicleModel(10, 8, 2).Load("notches,10,8,2\nair_fill,x"), "accepted a bad air brake value");
    }

    private static void TapeFile(bool print)
    {
        foreach (string bad in new[] { "", "distance,power\n1,2", NotchTape.Header, NotchTape.Header + "\n1,2,3", NotchTape.Header + "\n1,2,-3,0", NotchTape.Header + "\n1,x,3,0" })
        {
            bool refused = false;
            try { NotchTape.Parse(new StringReader(bad)); } catch (BridgeException) { refused = true; }
            Check(refused, "accepted: " + bad);
        }
        NotchTape tape = NotchTape.Parse(new StringReader("\uFEFF" + NotchTape.Header + "\r\n1,10,0,5\r\n1,10.5,1,0\r\n1,20,2,0\r\n2,90,0,0\r\n2,95,3,0\r\n"));
        int at = -1;
        Check(tape.Find(1, 10, ref at) == 1 && tape.Find(1, 25, ref at) == 2 && tape.Find(1, 96, ref at) == 2 && tape.Find(2, 91, ref at) == 4 && tape.Find(3, 0, ref at) == -1, "tape lookup");
    }

    private static void LineLookups(bool print)
    {
        var line = new Line { TrainLength = 200, LimitAt = new double[] { 0, 1000, 1100 }, Limit = new double[] { 30, 10, 20 }, Stops = new[] { new Stop { Index = 0, Location = 5, Min = 3, Max = 7 }, new Stop { Index = 1, Location = 50, Min = 48, Max = 52, Pass = true }, new Stop { Index = 2, Location = 90, Min = 88, Max = 92 } } };
        Check(line.LimitHere(999) == 30 && line.LimitHere(1000) == 10 && line.LimitHere(1250) == 10 && line.LimitHere(1300.1) == 20 && double.IsInfinity(line.LimitHere(-5)), "limits under the train");
        Check(line.NextStop(-1, 8).Index == 2 && line.NextStop(-1, 6).Index == 0 && line.NextStop(0, 6).Index == 2 && line.NextStop(2, 0) == null, "next stop");
        Check(Line.LastAtOrBefore(new double[] { 1, 2, 2, 3 }, 2) == 2 && Line.LastAtOrBefore(new double[] { 1, 2 }, 0.5) == -1, "lookup");
    }
}
