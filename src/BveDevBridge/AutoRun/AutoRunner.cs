using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using BveDevBridge.Profiling;
using BveTypes;
using BveTypes.ClassWrappers;

namespace BveDevBridge.AutoRun
{
    internal enum RunMode { Plan, Record, Replay }

    /// <summary>What the user said about the change from the electric to the air brake.</summary>
    internal struct AirBrakeSetting
    {
        public double? Below;   // [m/s]
        public double? Fill;    // [s]
        public bool Forget;     // back to what the vehicle's data say
    }

    /// <summary>
    /// Connects the driver and the recorder to BVE: reads the train, the signals and the timetable, moves the handles, and
    /// writes the results. Everything runs on BVE's own thread, once per simulation step.
    /// </summary>
    internal sealed class AutoRunner
    {
        private readonly RunMode mode;
        private readonly RunOptions options;
        private readonly Line line;
        private readonly Section[] sections;
        private readonly VehicleModel train;
        private readonly SignalSpeeds speeds = new SignalSpeeds();
        private readonly Driver driver;
        private readonly RunRecorder recorder;
        private readonly RunLog log;
        private readonly NotchTape tape = new NotchTape();
        private readonly Handles handles;
        private readonly bool fastForward, plugin;
        private readonly int atcPanel, atcInUsePanel, emergencyNotch;
        private readonly string vehicleFile;
        private readonly BcValve motorBrake, trailerBrake;
        private double motorCars, trailerCars, fullPressure;
        private readonly Dictionary<string, object> settings;

        private readonly TimeManager time;
        private readonly VehicleLocation location;
        private readonly DoorSet doors;
        private readonly AtsPlugin ats;
        private readonly HandleSet atsHandles;
        private readonly SectionManager sectionManager;
        private readonly StationList stations;

        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly int startTime;
        private readonly double startLocation;
        private double lastFrame = double.NaN, lastStep, lastSave;
        private int savedEvents, steps, speedSince;
        private long speedKey = -1;
        private bool hurried;
        private TrainState now;
        private Command command;
        private readonly SortedDictionary<int, int> stepLengths = new SortedDictionary<int, int>();
        private readonly List<object[]> planRows = new List<object[]>();
        private readonly ConcurrentQueue<string> exceptions = new ConcurrentQueue<string>();
        private readonly ConcurrentDictionary<string, int> exceptionCounts = new ConcurrentDictionary<string, int>();
        private bool stalled;
        private volatile bool complete;

        public readonly string Folder;
        public bool Running { get; private set; } = true;
        public string End { get; private set; }

        public AutoRunner(BveTypeSet types, Scenario scenario, InputManager input, RunMode mode, RunOptions options, bool fastForward, int? atcSpeedPanel, NotchTape replay,
            Func<Line, Func<TrainState, Driver, bool>> goal, string vehiclePath, string label, Dictionary<string, object> settings, AirBrakeSetting air)
        {
            this.mode = mode; this.options = options; this.fastForward = fastForward; this.settings = settings;
            time = scenario.TimeManager;
            location = scenario.VehicleLocation;
            Vehicle vehicle = scenario.Vehicle;
            doors = vehicle.Doors;
            ats = vehicle.Instruments.AtsPlugin;
            atsHandles = ats?.AtsHandles;
            plugin = ats != null && ats.IsPluginLoaded;
            sectionManager = scenario.SectionManager;
            stations = scenario.Map.Stations;

            CabBase cab = vehicle.Instruments.Cab;
            NotchInfo notches = cab.Handles.NotchInfo;
            emergencyNotch = notches.EmergencyBrakeNotch;
            train = new VehicleModel(notches.PowerNotchCount, notches.BrakeNotchCount, notches.HasHoldingSpeedBrake ? 2 : 1);
            handles = new Handles(types, input, cab);
            line = ReadLine(scenario, vehicle, out sections);
            if (line.Stops.All(s => s.Pass)) throw new BridgeException(BridgeException.Codes.NotFound, "The map has no station where the train stops");

            if (atcSpeedPanel.HasValue) { atcPanel = atcSpeedPanel.Value; atcInUsePanel = -1; }
            else if (plugin && Modules().Any(m => m.IndexOf("atcfs", StringComparison.OrdinalIgnoreCase) >= 0)) { atcPanel = 19; atcInUsePanel = 14; }
            else atcPanel = -1;

            vehicleFile = VehicleFile(vehiclePath);
            if (vehicleFile != null && File.Exists(vehicleFile))
            {
                try { string text = File.ReadAllText(vehicleFile); if (train.Load(text, !air.Forget)) speeds.Load(text); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            train.SetAir(air.Below, air.Fill);
            motorBrake = vehicle.Instruments.BrakeSystem.MotorCarBrake.BcValve;
            trailerBrake = vehicle.Instruments.BrakeSystem.TrailerCarBrake.BcValve;
            ReadAirBrake(vehicle);

            Read();
            startTime = now.Time; startLocation = now.Location;
            log = new RunLog(line);
            recorder = new RunRecorder(line, SignalOf, log, tape);
            if (mode != RunMode.Record)
            {
                if (!handles.PutForward()) throw new BridgeException(BridgeException.Codes.StateUnchanged, "The reverser cannot be put forward");
                Func<TrainState, Driver, bool> reached = goal(line);
                Driver d = null;
                driver = d = new Driver(line, train, options, speeds, SignalOf, replay, x => reached != null && reached(x, d), OnPlan);
                handles.Accept();
            }
            Folder = ProfileFiles.NewFolder("autorun", label);
            AppDomain.CurrentDomain.FirstChanceException += OnException;
        }

        // ---------- reading BVE ----------
        private static Line ReadLine(Scenario scenario, Vehicle vehicle, out Section[] sections)
        {
            var line = new Line();
            Map map = scenario.Map;
            StationList stations = map.Stations;
            var stops = new List<Stop>();
            for (int i = 0; i < stations.Count; i++)
            {
                Station s = Station.FromSource(stations[i].Src);
                double at = s.Location;
                stops.Add(new Stop
                {
                    Index = i, Name = s.Name, Location = at, Min = at - Math.Abs(s.MarginMin), Max = at + Math.Abs(s.MarginMax), Pass = s.Pass, Terminal = s.IsTerminal,
                    HasDoors = s.DoorSideNumber != 0, Arrival = TimeOfDay(s.ArrivalTimeMilliseconds), Departure = TimeOfDay(s.DepartureTimeMilliseconds),
                    Dwell = Math.Max(0, Math.Min(3600000, s.StoppageTimeMilliseconds)),
                });
            }
            line.Stops = stops.ToArray();

            MapFunctionList list = scenario.SectionManager.Sections;
            sections = new Section[list.Count];
            for (int i = 0; i < sections.Length; i++) sections[i] = Section.FromSource(list[i].Src);
            line.Sections = sections.Select(s => s.Location).ToArray();

            SpeedLimitList limits = map.SpeedLimits;
            line.LimitAt = new double[limits.Count];
            line.Limit = new double[limits.Count];
            for (int i = 0; i < limits.Count; i++)
            {
                ValueNode<double> node = ValueNode<double>.FromSource(limits[i].Src);
                line.LimitAt[i] = node.Location;
                line.Limit[i] = node.Value > 0 && node.Value < 1000 ? node.Value : double.PositiveInfinity;
            }

            VehicleDynamics dynamics = vehicle.Dynamics;
            double length = dynamics.CarLength * (dynamics.MotorCar.Count + dynamics.TrailerCar.Count);
            line.TrainLength = length > 0 && length < 2000 ? length : 0;
            double end = Math.Min(scenario.VehicleLocation.LimitLocation, stops.Count == 0 ? 0 : stops.Max(s => s.Location) + 2000);
            line.GradientFrom = Math.Min(0, stops.Count == 0 ? 0 : stops.Min(s => s.Location) - 1000);
            line.Gradient = new float[Math.Max(1, (int)((end - line.GradientFrom) / line.GradientStep) + 1)];
            InterpolatableMapObjectList gradients = map.MyTrack.Gradients;
            for (int i = 0; i < line.Gradient.Length; i++) line.Gradient[i] = (float)(1000 * gradients.GetValueAt(line.GradientFrom + i * line.GradientStep)); // BVE keeps 12 permille as 0.012
            return line;
        }

        /// <summary>When the electric brake is switched off, and how long the brake cylinders take from empty to full.</summary>
        private void ReadAirBrake(Vehicle vehicle)
        {
            double below = -1, fill = -1, release = -1;
            try
            {
                CarInfo motors = vehicle.Dynamics.MotorCar, trailers = vehicle.Dynamics.TrailerCar;
                motorCars = Math.Max(0, motors.Count); trailerCars = Math.Max(0, trailers.Count);
                below = motorCars > 0 ? vehicle.Instruments.Electricity.Breaker.RegenerationLimit : 0;
                BrakeBlenderBase blender = vehicle.Instruments.BrakeSystem.BrakeBlender;
                double full = vehicle.Instruments.BrakeSystem.BrakeController.MaximumPressure;
                if (blender != null && blender.SapBcRatio > 0) full = (full - blender.SapBcOffset) * blender.SapBcRatio;
                // The valve lets air through in proportion to the root of the difference in pressure.
                double push = Math.Sqrt(Math.Max(full * 0.2, motorBrake.MrPressure.Value - full / 2));
                fill = full / (motorBrake.ApplySpeed * push) + 0.5; // and a moment until the valve and the pistons move
                release = motorBrake.ReleaseSpeed / Math.Sqrt(full);
                fullPressure = full;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // another kind of brake: the assumed values stay
            train.ReadAir(below, fill, release);
        }

        private double AirShare()
        {
            if (!(fullPressure > 0) || motorCars + trailerCars <= 0) return 0;
            double pressure = (motorBrake.Pressure.Value * motorCars + (trailerCars > 0 ? trailerBrake.Pressure.Value * trailerCars : 0)) / (motorCars + trailerCars);
            return Math.Max(0, Math.Min(1, pressure / fullPressure));
        }

        private static int TimeOfDay(int ms) => ms > 0 && ms < 2 * 86400000 ? ms : -1;

        private static IEnumerable<string> Modules()
        {
            using (Process p = Process.GetCurrentProcess())
                return p.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).ToList();
        }

        /// <summary>One small file per vehicle with what earlier runs have measured. The name says nothing about the vehicle's path.</summary>
        private static string VehicleFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
                return Path.Combine(ProfileFiles.Root, "vehicles", BitConverter.ToString(hash, 0, 8).Replace("-", "") + ".csv");
            }
        }

        private int SignalOf(int section) => section < 0 || section >= sections.Length ? 0 : sections[section].CurrentSignalIndex;

        private void Read()
        {
            int own = handles.Brake, system = plugin && atsHandles != null ? atsHandles.BrakeNotch : own;
            now = new TrainState
            {
                Time = time.TimeMilliseconds, Location = location.Location, Speed = location.Speed, Power = handles.Power, Brake = own, SystemBrake = Math.Max(own, system),
                Emergency = system >= emergencyNotch, DoorsClosed = doors.AreAllClosed, NextStation = stations.CurrentIndex + 1, AtcLimit = double.NaN,
            };
            if (driver != null && now.Brake > 0 && now.Speed > 0 && now.Speed < 20) now.AirShare = AirShare();
            int[] panel = atcPanel >= 0 ? ats.PanelArray : null;
            if (panel != null && atcPanel < panel.Length && (atcInUsePanel < 0 || panel[atcInUsePanel] != 0)) now.AtcLimit = panel[atcPanel] / 3.6;
        }

        /// <summary>The cab signal shows the speed of the section the train is in: remember which signal index that was.</summary>
        private void LearnSignalSpeed()
        {
            int section = Line.LastAtOrBefore(line.Sections, now.Location), index = SignalOf(section);
            double speed = now.AtcLimit;
            if (double.IsNaN(speed)) { speed = sectionManager.CurrentSectionSpeedLimit; if (!(speed > 0 && speed < 1000)) return; }
            long key = section * 1000000L + index * 1000L + (long)Math.Round(speed * 3.6);
            if (key != speedKey) { speedKey = key; speedSince = now.Time; }
            else if (index > 0 && speed > 0 && now.Time - speedSince > 1500) speeds.Set(index, speed);
        }

        private void OnPlan(Stop stop, RunPlan plan, double available)
        {
            log.Planned(stop, plan, available);
            planRows.AddRange(Planner.Table(plan, line, train, stop.Name, now.Time / 1000.0));
        }

        // ---------- steps ----------
        /// <summary>One simulation step. BVE's plugin interface calls it only while the game is not paused.</summary>
        public void Tick()
        {
            if (!Running) return;
            double seconds = clock.Elapsed.TotalSeconds;
            int before = now.Time;
            double at = now.Location;
            Read();
            if (stalled) { stalled = false; log.Add("resumed", now, null, null, seconds - lastStep); }
            lastStep = seconds;
            int ms = now.Time - before;
            if (steps++ > 0)
            {
                stepLengths.TryGetValue(ms, out int count);
                stepLengths[ms] = count + 1;
                if (Math.Abs(now.Location - at) > Math.Abs(now.Speed) * Math.Max(0, ms) / 1000.0 * 2 + 30) { Finish("train_was_moved"); return; }
            }
            while (exceptions.TryDequeue(out string text)) log.Add("exception", now, null, text);
            LearnSignalSpeed();
            if (driver == null) { recorder.Step(now, seconds, double.NaN); SaveNow(false); return; }
            if (steps > 1 && handles.TouchedByOthers)
            {
                log.Add("manual_input", now, null, "power " + handles.Power + ", brake " + handles.Brake);
                Finish("manual_input");
                return;
            }
            command = driver.Step(now);
            recorder.Step(now, seconds, driver.Plan?.SpeedAt(now.Location) ?? double.NaN);
            if (!handles.Move(command.Power, command.Brake)) { Finish("the_handles_do_not_follow"); return; }
            handles.Confirm(command.Confirm);
            if (driver.Phase == RunPhase.Finished) { Finish(driver.End); return; }
            if (fastForward) Hurry(command.MayHurry);
            SaveNow(false);
        }

        private void Hurry(bool wanted)
        {
            TimeManager.GameState state = time.State;
            if (state == TimeManager.GameState.Paused || wanted == hurried && (state == TimeManager.GameState.FastForward) == wanted) return;
            time.State = wanted ? TimeManager.GameState.FastForward : TimeManager.GameState.Forward;
            hurried = wanted;
        }

        /// <summary>One drawn frame. Frames while the game is paused or right after a pause do not count.</summary>
        public void OnFrame()
        {
            if (!Running) return;
            double seconds = clock.Elapsed.TotalSeconds;
            if (time.State == TimeManager.GameState.Paused) { lastFrame = double.NaN; return; }
            if (!double.IsNaN(lastFrame)) recorder.Frame((seconds - lastFrame) * 1000, now);
            lastFrame = seconds;
        }

        /// <summary>Runs even while a message box keeps BVE from going on, so that the box is written down.</summary>
        public void Watch(Func<string> dialog)
        {
            if (!Running || stalled) return;
            double seconds = clock.Elapsed.TotalSeconds;
            if (time.State == TimeManager.GameState.Paused) lastStep = seconds;
            if (seconds - lastStep < 3) return;
            stalled = true;
            while (exceptions.TryDequeue(out string text)) log.Add("exception", now, null, text);
            log.Add("stalled", now, null, dialog() ?? "no simulation step for 3 s");
            SaveNow(true);
        }

        private void OnException(object sender, FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is BridgeException) return; // an answer to a wrong command, not a fault of the scenario
            try
            {
                string text = e.Exception.GetType().Name + ": " + e.Exception.Message;
                if (exceptionCounts.Count < 50 && exceptionCounts.AddOrUpdate(text, 1, (_, n) => n + 1) == 1) exceptions.Enqueue(text);
            }
            catch (Exception) { }
        }

        public void Finish(string reason)
        {
            if (!Running) return;
            Running = false;
            End = reason;
            AppDomain.CurrentDomain.FirstChanceException -= OnException;
            try
            {
                handles.Confirm(false);
                if (hurried && time.State == TimeManager.GameState.FastForward) time.State = TimeManager.GameState.Forward;
                // The train must not run on by itself, unless a person has just taken over.
                if (driver != null && reason != "manual_input" && reason != "scenario_closed") handles.Move(0, Math.Max(handles.Brake, (int)Math.Ceiling(train.BrakeNotches * 0.6)));
            }
            catch (Exception ex) { log.Add("exception", now, null, "while ending the run: " + ex.Message); }
            log.Add("end", now, null, reason);
            recorder.Finish(now, clock.Elapsed.TotalSeconds, double.NaN);
            SaveAll(reason == "bve_closing");
        }

        // ---------- results ----------
        /// <summary>Keeps the events on disk while the run goes on: a run that ends in a crash is the one worth reading.</summary>
        private void SaveNow(bool force)
        {
            double seconds = clock.Elapsed.TotalSeconds;
            if (!force && (seconds - lastSave < 60 || log.Events.Count == savedEvents)) return;
            lastSave = seconds;
            savedEvents = log.Events.Count;
            RunEvent[] events = log.Events.ToArray();
            ProfileFiles.WriteInBackground(Folder, new Dictionary<string, Func<string>> { { "events.csv", () => RunLog.EventTable.Csv(complete ? log.Events : (IEnumerable<RunEvent>)events) } }); // may run after the final write
        }

        private void SaveAll(bool now)
        {
            complete = true;
            Dictionary<string, object> summary = Summary();
            string vehicle = train.Save() + "\n" + speeds.Save();
            Action<string, IDictionary<string, Func<string>>> write = now ? ProfileFiles.Write : ProfileFiles.WriteInBackground; // no time left for a worker thread
            write(Folder, new Dictionary<string, Func<string>>
            {
                { "events.csv", () => RunLog.EventTable.Csv(log.Events) },
                { "stations.csv", () => RunLog.StationTable.Csv(log.Stations) },
                { "run.csv", () => RunLog.SampleTable.Csv(log.Samples) },
                { "plan.csv", () => ProfileFiles.Csv(new[] { "to_station", "distance_m", "action", "speed_kmh", "time_s" }, planRows) },
                { "notches.csv", () => tape.Csv() },
                { "summary.json", () => ProfileFiles.Json(summary) },
            });
            if (vehicleFile != null) write(Path.GetDirectoryName(vehicleFile), new Dictionary<string, Func<string>> { { Path.GetFileName(vehicleFile), () => vehicle } });
        }

        private Dictionary<string, object> summaryAtEnd;

        public Dictionary<string, object> Summary()
        {
            if (summaryAtEnd != null) return summaryAtEnd;
            Dictionary<string, object> d = log.Summary();
            d["mode"] = mode.ToString().ToLowerInvariant();
            d["settings"] = settings;
            d["end"] = End;
            d["from_m"] = Math.Round(startLocation, 1); d["to_m"] = Math.Round(now.Location, 1);
            d["game_seconds"] = Math.Round((now.Time - startTime) / 1000.0); d["real_seconds"] = Math.Round(clock.Elapsed.TotalSeconds);
            d["slow_stretches_below_30_fps"] = log.SlowStretches(30, 10);
            d["exceptions"] = exceptionCounts.ToDictionary(k => k.Key, k => (object)k.Value);
            if (stepLengths.Count > 0)
            {
                int total = stepLengths.Values.Sum(), half = 0;
                d["simulation_step_ms"] = new Dictionary<string, object> { { "median", stepLengths.First(k => (half += k.Value) * 2 >= total).Key }, { "longest", stepLengths.Keys.Last() }, { "steps", total } };
            }
            if (driver != null)
            {
                d["handles"] = new Dictionary<string, object> { { "moved_by", handles.Direct ? "setting BVE's handle values" : "BVE's input events" }, { "moves", handles.Moves } };
                d["vehicle_measured"] = train.Describe();
                if (driver.DoorsStayedClosed.Count > 0) d["doors_stayed_closed_at"] = driver.DoorsStayedClosed;
            }
            d["signal_speeds_kmh"] = speeds.Describe();
            d["cab_signal"] = atcPanel < 0 ? (object)null : "ats_panel[" + atcPanel + "]";
            d["folder"] = Folder;
            if (!Running) summaryAtEnd = d;
            return d;
        }

        public Dictionary<string, object> Status(int events)
        {
            Stop target = driver?.Target;
            var d = new Dictionary<string, object>
            {
                { "running", Running }, { "mode", mode.ToString().ToLowerInvariant() }, { "end", End }, { "stalled", stalled }, { "folder", Folder },
                { "distance_m", Math.Round(now.Location, 1) }, { "speed_kmh", Math.Round(now.Speed * 3.6, 1) }, { "time", RunLog.Clock(now.Time) },
                { "real_seconds", Math.Round(clock.Elapsed.TotalSeconds) }, { "game_seconds", Math.Round((now.Time - startTime) / 1000.0) },
                { "power", now.Power }, { "brake", now.Brake }, { "system_brake", now.SystemBrake }, { "atc_kmh", double.IsNaN(now.AtcLimit) ? null : (object)Math.Round(now.AtcLimit * 3.6) },
                { "last_events", log.Events.Skip(Math.Max(0, log.Events.Count - events)).Select(RunLog.EventTable.Row).ToList() },
            };
            if (driver != null)
            {
                d["phase"] = driver.Phase.ToString().ToLowerInvariant();
                d["doing"] = command.Why;
                d["next_stop"] = target?.Name;
                d["next_stop_in_m"] = target == null ? null : (object)Math.Round(target.Location - now.Location, 1);
                d["planned_top_kmh"] = driver.Plan == null ? null : (object)Math.Round(driver.Plan.Top * 3.6, 1);
                d["fast_forward"] = hurried;
            }
            return d;
        }

        public List<Dictionary<string, object>> StationRows() => log.Stations.Where(r => r.Arrived.HasValue || r.Departed.HasValue || r.Passed.HasValue).Select(RunLog.StationTable.Row).ToList();

        /// <summary>The samples of a stretch, thinned out evenly when there are more than <paramref name="count"/>.</summary>
        public List<Dictionary<string, object>> SampleRows(double from, double to, int count)
        {
            List<RunSample> found = log.Samples.Where(s => s.Location >= from && s.Location <= to).ToList();
            int step = Math.Max(1, (found.Count + count - 1) / count);
            return found.Where((_, i) => i % step == 0 || i == found.Count - 1).Select(RunLog.SampleTable.Row).ToList();
        }

        public List<Dictionary<string, object>> EventRows(int from, int count, string kind)
            => log.Events.Where(e => kind == null || e.Kind == kind).Skip(from).Take(count).Select(RunLog.EventTable.Row).ToList();
    }
}
